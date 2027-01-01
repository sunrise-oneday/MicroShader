namespace MicroShader.DiagnosticEngine;

/// <summary>
/// 原生编译器网关契约：进程内直连（<see cref="NativeCompilerGateway"/>）与进程外 Worker
/// （<see cref="Native.DxcWorkerHost"/>）共用同一套调用面，诊断引擎不感知隔离形态。
/// </summary>
public interface ICompilerGateway : IDisposable
{
    /// <summary>并行编译线程上限。</summary>
    int MaxThreads { get; }

    /// <summary>DXC 版本（进程外网关在 Worker 握手后可得）。</summary>
    Version DxcVersion { get; }

    /// <summary>当前已创建的原生实例槽数量（用于诊断泄漏）。</summary>
    int LiveSlotCount { get; }

    /// <summary>编译一段 HLSL 源码。</summary>
    DxcCompileResult Compile(ReadOnlySpan<char> source, IReadOnlyList<string> arguments, bool useIncludeHandler = true);

    /// <summary>回收空闲原生实例，只保留 keepAtLeast 个。</summary>
    int TrimIdleSlots(int keepAtLeast);
}
