using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using MicroShader.ContextEngine;
using MicroShader.ObservabilityEngine;

namespace MicroShader.DiagnosticEngine.Native;

/// <summary>
/// 主进程侧的 DXC Worker 宿主：按需拉起同二进制子进程（<c>--dxc-worker --pipe &lt;id&gt;</c>），
/// 通过 NamedPipe 二进制帧转发编译请求。主进程永不加载 dxcompiler.dll。
/// </summary>
/// <remarks>
/// 生命周期：构造不启动进程；首次 <see cref="TryStart"/> / <see cref="Compile"/> 才懒启动。
/// Worker 空闲 2.5 秒自行退出释放 LLVM 原生堆；主机侧下一次编译会重新拉起。
/// 容错：连接断开/编译超时自动重启并重试 1 次；连续失败返回 InvocationFailed 结果（由上层
/// 映射为明确的降级诊断），不会无限重启。
/// </remarks>
public sealed class DxcWorkerHost : ICompilerGateway
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CompileTimeout = TimeSpan.FromSeconds(120);

    private readonly string _dxcDirectory;
    private readonly Func<string, VfsIndex?>? _indexProvider;
    private readonly Lock _startGate = new();
    private readonly EventHandler _processExitHandler;

    private WorkerConnection? _connection;
    private Version _version = new(0, 0);
    private int _nextRequestId;
    private int _disposed;

    /// <summary>降级告警是否已发过（同一轮故障只向客户端提示一条；下次编译成功后复位）。</summary>
    private int _degradedNotified;

    /// <summary>Worker 连接结束（空闲自动退出或异常断开）时触发；宿主据此回收主进程内存。</summary>
    public event Action? WorkerExited;

    /// <summary>
    /// Worker 连续失败 2 次切降级时触发，参数是给用户看的告警文本。
    /// 宿主据此向客户端发一条可见的 Warning/Log，不静默吞掉。
    /// </summary>
    public event Action<string>? Degraded;

    private DxcWorkerHost(string dxcDirectory, int maxThreads, Func<string, VfsIndex?>? indexProvider)
    {
        _dxcDirectory = dxcDirectory;
        MaxThreads = maxThreads;
        _indexProvider = indexProvider;
        _processExitHandler = (_, _) => KillCurrentWorker();
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
    }

    public int MaxThreads { get; }

    public Version DxcVersion => Volatile.Read(ref _connection)?.Version ?? _version;

    public int LiveSlotCount => Volatile.Read(ref _connection) is null ? 0 : 1;

    public static bool TryCreate(
        string dxcDirectory,
        out DxcWorkerHost? host,
        out string error,
        int maxThreads = 0,
        Func<string, VfsIndex?>? indexProvider = null)
    {
        host = null;
        error = string.Empty;
        if (string.IsNullOrEmpty(dxcDirectory))
        {
            error = "未指定 dxcompiler.dll 所在目录";
            return false;
        }

        var compilerPath = Path.Combine(dxcDirectory, "dxcompiler.dll");
        if (!File.Exists(compilerPath))
        {
            error = "未找到 " + compilerPath;
            return false;
        }

        if (maxThreads <= 0)
        {
            maxThreads = Math.Clamp(Environment.ProcessorCount, 2, 8);
        }

        host = new DxcWorkerHost(dxcDirectory, maxThreads, indexProvider);
        return true;
    }

    /// <summary>后台预热 Worker（不阻塞调用线程；失败留待首次编译按重试策略处理）。</summary>
    public void StartInBackground()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            if (TryStart(out var error))
            {
                Log.Info(LogCategories.Compiler, "DXC Worker 已就绪：版本 " + DxcVersion + "（进程外隔离）");
            }
            else
            {
                Log.Warn(LogCategories.Compiler, "DXC Worker 后台启动失败（首次编译会再试）：" + error);
            }
        });
    }

    /// <summary>启动 Worker 并完成握手（加载 dxcompiler.dll 成功后才返回 true）。</summary>
    public bool TryStart(out string error)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_startGate)
        {
            var current = Volatile.Read(ref _connection);
            if (current is { Version: not null })
            {
                error = string.Empty;
                return true;
            }

            try
            {
                StopLocked();
                StartLocked();
                error = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                StopLocked();
                error = ex.Message;
                return false;
            }
        }
    }

    public DxcCompileResult Compile(ReadOnlySpan<char> source, IReadOnlyList<string> arguments, bool useIncludeHandler = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(arguments);
        _ = useIncludeHandler;   // Worker 恒挂 VFS include 处理器（与生产路径一致）

        Exception? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var result = CompileOnce(source, arguments);
                Volatile.Write(ref _degradedNotified, 0);
                return result;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                last = ex;
                if (attempt == 0)
                {
                    Log.Warn(LogCategories.Compiler, "DXC Worker 异常，重启并重试一次：" + ex.Message);
                    ResetWorker();
                }
            }
        }

        var detail = last?.Message ?? "未知错误";
        var degradeMessage = "DXC Worker 连续失败 2 次，已降级（HLSL 编译诊断暂不可用，GLSL 不受影响）：" + detail;
        Log.Error(LogCategories.Compiler, degradeMessage);
        // 同一轮故障只发一条客户端可见的 Warning（下次编译成功后复位），避免逐次编辑刷屏。
        if (Interlocked.Exchange(ref _degradedNotified, 1) == 0)
        {
            NotifyDegraded(degradeMessage);
        }
        ResetWorker();
        return new DxcCompileResult
        {
            Status = -1,
            CompileHr = DxcApi.HrFail,
            DiagnosticText = degradeMessage,
            ObjectSize = 0,
            ElapsedMicroseconds = 0,
            InvocationFailed = true,
        };
    }

    private void NotifyDegraded(string message)
    {
        try
        {
            Degraded?.Invoke(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 告警通道自身异常绝不能把编译调用带崩。
            Log.Warn(LogCategories.Compiler, "DXC 降级告警回调异常：" + ex.Message);
        }
    }

    public int TrimIdleSlots(int keepAtLeast)
    {
        if (keepAtLeast > 0)
        {
            return 0;
        }

        lock (_startGate)
        {
            var had = Volatile.Read(ref _connection) is not null;
            StopLocked();
            return had ? 1 : 0;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        lock (_startGate)
        {
            StopLocked();
        }
    }

    private DxcCompileResult CompileOnce(ReadOnlySpan<char> source, IReadOnlyList<string> arguments)
    {
        var connection = EnsureConnection();
        var index = _indexProvider is not null && arguments.Count > 0
            ? _indexProvider(arguments[0])
            : null;
        if (index is not null && ReferenceEquals(index, VfsIndex.Empty))
        {
            index = null;
        }

        var frameLength = DxcWorkerFraming.ComputeCompileRequestFrameLength(source, arguments);
        if (frameLength - DxcWorkerProtocol.PrefixBytes > DxcWorkerProtocol.MaxFrameBytes)
        {
            throw new InvalidDataException("DXC 编译请求超过最大帧长：" + frameLength);
        }

        var requestId = Interlocked.Increment(ref _nextRequestId);
        var pending = new TaskCompletionSource<DxcWorkerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var buffer = ArrayPool<byte>.Shared.Rent(frameLength);
        try
        {
            var written = DxcWorkerFraming.WriteCompileRequestFrame(buffer.AsSpan(0, frameLength), requestId, source, arguments);
            lock (connection.PendingGate)
            {
                connection.Pending[requestId] = pending;
            }

            connection.WriteGate.Wait();
            try
            {
                if (index is not null)
                {
                    var root = index.Layout.ProjectRoot;
                    var sendContext = false;
                    lock (connection.ContextGate)
                    {
                        sendContext = !connection.SentContexts.TryGetValue(root, out var sent)
                            || !ReferenceEquals(sent, index);
                    }

                    if (sendContext)
                    {
                        var contextFrame = DxcWorkerFraming.BuildContextFrame(index);
                        connection.Stream.WriteAsync(contextFrame).AsTask().GetAwaiter().GetResult();
                        connection.Stream.FlushAsync().GetAwaiter().GetResult();
                        lock (connection.ContextGate)
                        {
                            connection.SentContexts[root] = index;
                        }
                    }
                }

                connection.Stream.WriteAsync(buffer.AsMemory(0, written)).AsTask().GetAwaiter().GetResult();
                connection.Stream.FlushAsync().GetAwaiter().GetResult();
            }
            finally
            {
                connection.WriteGate.Release();
            }

            if (!pending.Task.Wait(CompileTimeout))
            {
                lock (connection.PendingGate)
                {
                    connection.Pending.Remove(requestId);
                }

                throw new TimeoutException("DXC Worker 编译超时（" + CompileTimeout.TotalSeconds + " 秒）");
            }

            var response = pending.Task.GetAwaiter().GetResult();
            return new DxcCompileResult
            {
                Status = response.Status,
                CompileHr = response.CompileHr,
                DiagnosticText = response.DiagnosticText,
                Diagnostics = response.Diagnostics,
                ObjectSize = response.ObjectSize,
                ElapsedMicroseconds = response.ElapsedMicroseconds,
                InvocationFailed = response.InvocationFailed,
            };
        }
        catch
        {
            lock (connection.PendingGate)
            {
                connection.Pending.Remove(requestId);
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private WorkerConnection EnsureConnection()
    {
        var connection = Volatile.Read(ref _connection);
        if (connection is { IsDead: false, Version: not null })
        {
            return connection;
        }

        lock (_startGate)
        {
            connection = Volatile.Read(ref _connection);
            if (connection is { IsDead: false, Version: not null })
            {
                return connection;
            }

            StopLocked();
            StartLocked();
            return Volatile.Read(ref _connection)!;
        }
    }

    private void StartLocked()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            throw new InvalidOperationException("无法确定当前进程可执行文件路径，不能启动 DXC Worker");
        }

        var pipeName = "microshader-dxc-" + Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        Process? process = null;
        WorkerConnection? connection = null;
        try
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("--dxc-worker");
            info.ArgumentList.Add("--pipe");
            info.ArgumentList.Add(pipeName);
            info.ArgumentList.Add("--dxc");
            info.ArgumentList.Add(_dxcDirectory);
            info.ArgumentList.Add("--max-compile-threads");
            info.ArgumentList.Add(MaxThreads.ToString(CultureInfo.InvariantCulture));
            info.Environment["MICROSHADER_PARENT_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

            process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 DXC Worker 进程");

            var connectTask = pipe.WaitForConnectionAsync();
            if (!connectTask.Wait(ConnectTimeout))
            {
                throw new TimeoutException("DXC Worker 连接超时（" + ConnectTimeout.TotalSeconds + " 秒）");
            }

            connectTask.GetAwaiter().GetResult();
            connection = new WorkerConnection(process, pipe);
            process = null;   // 所有权移交给 connection
            Volatile.Write(ref _connection, connection);
            connection.ReaderTask = Task.Run(() => ReadLoopAsync(connection));

            if (!connection.Hello.Task.Wait(HelloTimeout))
            {
                throw new TimeoutException("DXC Worker 握手超时（" + HelloTimeout.TotalSeconds + " 秒）");
            }

            var hello = connection.Hello.Task.GetAwaiter().GetResult();
            if (hello.Status != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(hello.Error) ? "DXC Worker 加载 dxcompiler.dll 失败" : hello.Error);
            }

            connection.Version = new Version(hello.Major, hello.Minor);
            _version = connection.Version;
            Log.Info(
                LogCategories.Compiler,
                "DXC Worker 已启动：pid=" + connection.ProcessId + "，版本 " + connection.Version);
        }
        catch
        {
            if (connection is not null)
            {
                if (ReferenceEquals(Volatile.Read(ref _connection), connection))
                {
                    Volatile.Write(ref _connection, null);
                }

                connection.DisposeQuietly();
            }

            if (process is not null)
            {
                KillProcess(process);
            }

            try
            {
                pipe.Dispose();
            }
            catch (Exception)
            {
            }

            throw;
        }
    }

    private async Task ReadLoopAsync(WorkerConnection connection)
    {
        try
        {
            while (true)
            {
                var payload = await DxcWorkerFraming.ReadFrameAsync(connection.Stream, CancellationToken.None).ConfigureAwait(false);
                if (payload is null)
                {
                    connection.Fail(new IOException("DXC Worker 已退出"));
                    break;
                }

                if (!DxcWorkerProtocol.TryReadHeader(payload, out var kind, out var requestId))
                {
                    throw new IOException("DXC Worker 协议头非法");
                }

                if (kind == DxcWorkerProtocol.KindHello)
                {
                    if (!DxcWorkerFraming.TryReadHello(payload, out var status, out var major, out var minor, out var error))
                    {
                        throw new IOException("DXC Worker 握手帧损坏");
                    }

                    connection.Hello.TrySetResult(new HelloInfo(status, major, minor, error));
                    continue;
                }

                if (kind == DxcWorkerProtocol.KindCompileResponse)
                {
                    if (!DxcWorkerFraming.TryReadCompileResponse(payload, out requestId, out var response) || response is null)
                    {
                        throw new IOException("DXC Worker 编译响应损坏");
                    }

                    TaskCompletionSource<DxcWorkerResponse>? pending = null;
                    lock (connection.PendingGate)
                    {
                        if (connection.Pending.Remove(requestId, out var found))
                        {
                            pending = found;
                        }
                    }

                    pending?.TrySetResult(response);
                    continue;
                }

                throw new IOException("DXC Worker 未知帧类型：" + kind);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            connection.Fail(ex);
        }
        finally
        {
            if (ReferenceEquals(Volatile.Read(ref _connection), connection))
            {
                Volatile.Write(ref _connection, null);
            }

            connection.DisposeQuietly();
            if (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    WorkerExited?.Invoke();
                }
                catch (Exception)
                {
                    // 退出回调绝不能带崩读循环。
                }
            }
        }
    }

    private void ResetWorker()
    {
        lock (_startGate)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        var connection = Volatile.Read(ref _connection);
        Volatile.Write(ref _connection, null);
        connection?.DisposeQuietly();
    }

    private void KillCurrentWorker()
    {
        try
        {
            Volatile.Read(ref _connection)?.KillProcessOnly();
        }
        catch (Exception)
        {
        }
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private readonly record struct HelloInfo(int Status, int Major, int Minor, string Error);

    private sealed class WorkerConnection
    {
        public WorkerConnection(Process process, NamedPipeServerStream stream)
        {
            Process = process;
            Stream = stream;
        }

        public Process Process { get; }

        public NamedPipeServerStream Stream { get; }

        public SemaphoreSlim WriteGate { get; } = new(1, 1);

        public Dictionary<int, TaskCompletionSource<DxcWorkerResponse>> Pending { get; } = new();

        public Lock PendingGate { get; } = new();

        public Lock ContextGate { get; } = new();

        public Dictionary<string, VfsIndex> SentContexts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public TaskCompletionSource<HelloInfo> Hello { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReaderTask { get; set; } = Task.CompletedTask;

        public Version? Version { get; set; }

        public int ProcessId => Process.Id;

        private int _dead;
        private int _disposedQuietly;

        public bool IsDead => Volatile.Read(ref _dead) != 0;

        public void Fail(Exception exception)
        {
            Volatile.Write(ref _dead, 1);
            Hello.TrySetException(exception);
            List<TaskCompletionSource<DxcWorkerResponse>> pending;
            lock (PendingGate)
            {
                pending = new List<TaskCompletionSource<DxcWorkerResponse>>(Pending.Values);
                Pending.Clear();
            }

            foreach (var waiter in pending)
            {
                waiter.TrySetException(exception);
            }
        }

        public void KillProcessOnly()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }
        }

        public void DisposeQuietly()
        {
            Fail(new IOException("DXC Worker 连接已关闭"));
            if (Interlocked.Exchange(ref _disposedQuietly, 1) != 0)
            {
                return;
            }

            try
            {
                Stream.Dispose();
            }
            catch (Exception)
            {
            }

            KillProcess(Process);
            WriteGate.Dispose();
        }
    }
}
