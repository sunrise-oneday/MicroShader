using System.Diagnostics;
using System.IO.Pipes;
using MicroShader.ContextEngine;

namespace MicroShader.DiagnosticEngine.Native;

/// <summary>
/// 子进程侧的 DXC Worker 循环：连接 NamedPipe，加载 dxcompiler.dll，按二进制长度前缀帧
/// 接收编译请求并回传紧凑诊断。空闲 2.5 秒或父进程消失后自动退出，由 OS 回收 LLVM 原生堆。
/// </summary>
public static class DxcWorkerLoop
{
    private const int MaxCachedProjects = 4;

    public static int Run(string pipeName, string dxcDirectory, int maxThreads = 0)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(dxcDirectory))
        {
            return 2;
        }

        NamedPipeClientStream pipe;
        try
        {
            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(10_000);
        }
        catch (Exception)
        {
            return 2;
        }

        using (pipe)
        {
            if (!NativeCompilerGateway.TryCreate(dxcDirectory, out var gateway, out var error, maxThreads: maxThreads)
                || gateway is null)
            {
                TryWriteFrame(pipe, DxcWorkerFraming.BuildHelloFrame(1, 0, 0, "DXC Worker 加载 dxcompiler.dll 失败：" + error));
                return 1;
            }

            using (gateway)
            {
                var version = gateway.DxcVersion;
                if (!TryWriteFrame(pipe, DxcWorkerFraming.BuildHelloFrame(0, version.Major, version.Minor, null)))
                {
                    return 0;
                }

                return Serve(pipe, gateway);
            }
        }
    }

    private static int Serve(NamedPipeClientStream pipe, NativeCompilerGateway gateway)
    {
        var writeGate = new Lock();
        var indexGate = new Lock();
        var indexCache = new Dictionary<string, VfsIndex>(StringComparer.OrdinalIgnoreCase);
        var lastActivity = Environment.TickCount64;
        var active = 0;
        var exiting = 0;
        var stateGate = new Lock();

        var parentPid = int.TryParse(Environment.GetEnvironmentVariable("MICROSHADER_PARENT_PID"), out var parsedPid)
            ? parsedPid
            : 0;

        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(200).ConfigureAwait(false);
                if (Volatile.Read(ref exiting) != 0)
                {
                    return;
                }

                if (parentPid > 0 && !IsProcessAlive(parentPid))
                {
                    Environment.Exit(0);
                    return;
                }

                lock (stateGate)
                {
                    if (Volatile.Read(ref active) == 0
                        && Environment.TickCount64 - Volatile.Read(ref lastActivity) >= DxcWorkerProtocol.IdleExitMilliseconds)
                    {
                        Volatile.Write(ref exiting, 1);
                        Environment.Exit(0);
                    }
                }
            }
        });

        try
        {
            while (Volatile.Read(ref exiting) == 0)
            {
                var payload = DxcWorkerFraming.ReadFrameAsync(pipe, CancellationToken.None).GetAwaiter().GetResult();
                if (payload is null)
                {
                    break;
                }

                if (!DxcWorkerProtocol.TryReadHeader(payload, out var kind, out var requestId))
                {
                    break;
                }

                if (kind == DxcWorkerProtocol.KindContext)
                {
                    if (!DxcWorkerFraming.TryReadContextFrame(payload, out var snapshot) || snapshot is null)
                    {
                        break;
                    }

                    lock (indexGate)
                    {
                        if (indexCache.Count >= MaxCachedProjects)
                        {
                            indexCache.Clear();
                        }

                        indexCache[snapshot.Layout.ProjectRoot] = snapshot;
                    }

                    Volatile.Write(ref lastActivity, Environment.TickCount64);
                    continue;
                }

                if (kind != DxcWorkerProtocol.KindCompileRequest)
                {
                    break;
                }

                if (!DxcWorkerFraming.TryReadCompileRequest(payload, out var source, out var arguments))
                {
                    var broken = new DxcCompileResult
                    {
                        Status = -1,
                        CompileHr = DxcApi.HrFail,
                        DiagnosticText = "DXC Worker 请求帧损坏",
                        ObjectSize = 0,
                        ElapsedMicroseconds = 0,
                        InvocationFailed = true,
                    };
                    TryWriteLocked(pipe, writeGate, DxcWorkerFraming.BuildCompileResponseFrame(requestId, broken));
                    continue;
                }

                Interlocked.Increment(ref active);
                Volatile.Write(ref lastActivity, Environment.TickCount64);

                var capturedSource = source;
                var capturedArguments = arguments;
                var capturedId = requestId;
                _ = Task.Run(() =>
                {
                    var result = Compile(gateway, indexCache, indexGate, capturedSource, capturedArguments);
                    try
                    {
                        TryWriteLocked(pipe, writeGate, DxcWorkerFraming.BuildCompileResponseFrame(capturedId, result));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref active);
                        Volatile.Write(ref lastActivity, Environment.TickCount64);
                    }
                });
            }
        }
        catch (Exception)
        {
            // 管道断开或协议错误：正常收尾退出，由宿主按需重启。
        }

        Volatile.Write(ref exiting, 1);
        return 0;
    }

    private static DxcCompileResult Compile(
        NativeCompilerGateway gateway,
        Dictionary<string, VfsIndex> indexCache,
        Lock indexGate,
        string source,
        List<string> arguments)
    {
        try
        {
            var index = ResolveIndex(indexCache, indexGate, arguments);
            DxcIncludeHandlerBridge.Index = index;
            return gateway.Compile(source.AsSpan(), arguments);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new DxcCompileResult
            {
                Status = -1,
                CompileHr = DxcApi.HrFail,
                DiagnosticText = "DXC Worker 编译异常：" + ex.GetType().Name + ": " + ex.Message,
                ObjectSize = 0,
                ElapsedMicroseconds = 0,
                InvocationFailed = true,
            };
        }
    }

    private static VfsIndex ResolveIndex(
        Dictionary<string, VfsIndex> cache,
        Lock gate,
        List<string> arguments)
    {
        var physicalPath = arguments.Count > 0 ? arguments[0] : string.Empty;
        if (string.IsNullOrEmpty(physicalPath))
        {
            return VfsIndex.Empty;
        }

        var normalizedPath = physicalPath.Replace('\\', '/');
        lock (gate)
        {
            foreach (var pair in cache)
            {
                if (normalizedPath.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase)
                    && normalizedPath.Length > pair.Key.Length
                    && normalizedPath[pair.Key.Length] == '/')
                {
                    return pair.Value;
                }
            }
        }

        string? root = null;
        try
        {
            if (UnityProjectLayout.TryLocate(physicalPath, out var layout, out _) && layout is not null)
            {
                root = layout.ProjectRoot;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return VfsIndex.Empty;
        }

        if (string.IsNullOrEmpty(root))
        {
            return VfsIndex.Empty;
        }

        lock (gate)
        {
            if (cache.TryGetValue(root, out var cached))
            {
                return cached;
            }
        }

        VfsIndex built;
        try
        {
            built = VfsIndexBuilder.Build(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            built = VfsIndex.Empty;
        }

        lock (gate)
        {
            if (cache.Count >= MaxCachedProjects)
            {
                cache.Clear();
            }

            cache[root] = built;
        }

        return built;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryWriteLocked(NamedPipeClientStream pipe, Lock writeGate, byte[] frame)
    {
        lock (writeGate)
        {
            try
            {
                pipe.WriteAsync(frame).AsTask().GetAwaiter().GetResult();
                pipe.FlushAsync().GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // 对端已关闭：忽略，主循环会随读取失败退出。
            }
        }
    }

    private static bool TryWriteFrame(NamedPipeClientStream pipe, byte[] frame)
    {
        try
        {
            pipe.WriteAsync(frame).AsTask().GetAwaiter().GetResult();
            pipe.FlushAsync().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
