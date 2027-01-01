using System.Buffers;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading.Channels;

namespace MicroShader.CoordinationEngine.Transport;

/// <summary>一帧待发送的出站数据（池化缓冲，由汇聚线程负责归还）。</summary>
public readonly struct OutboundFrame
{
    public OutboundFrame(byte[]? buffer, int offset, int length)
    {
        Buffer = buffer;
        Offset = offset;
        Length = length;
    }

    public byte[]? Buffer { get; }

    /// <summary>帧在池化数组里的起始偏移（帧头预留区右对齐后帧不一定从 0 开始）。</summary>
    public int Offset { get; }

    public int Length { get; }

    public ReadOnlySpan<byte> Span => Buffer is null ? default : Buffer.AsSpan(Offset, Length);

    /// <summary>归还池化缓冲。</summary>
    public void Return()
    {
        if (Buffer is not null) PooledJsonFrameWriter.ReturnBuffer(Buffer);
    }
}

/// <summary>
/// 输出端单写者汇聚池：所有要发给编辑器的 JSON-RPC 数据包都投进这里，
/// 由"唯一一个"长任务顺序写入标准输出，物理隔绝报文交错。
/// </summary>
/// <remarks>
/// "原子提交"（v2.0 第 6 条）：每帧用一次 "Write" + 一次 "FlushAsync"，
/// 头部与报文体不可能被拆到两次 flush 里。
/// "必须消费 FlushResult"（v2.0 第 7 条）："IsCompleted" 为真即对端已断开 ——
/// 这比「等写 Stdout 抛 ERROR_BROKEN_PIPE(109)」可靠得多（缓冲区写得下时对端已死也不一定抛）。
/// 因此 "IOException" 只作补充信号。
/// "背压策略"：有界队列 + "TryWrite"。队列满意味着对端已经停止读取，
/// 此时"绝不静默丢帧"（丢一个响应会让客户端永远等下去），而是判定为断开并终止会话。
/// "stdout 协议专线"（v2.0 第 15 条）：日志一律走 "window/logMessage"，
/// 绝不直接写这个通道。
/// </remarks>
public sealed class OutboundDrainSink : IAsyncDisposable
{
    /// <summary>
    /// 默认队列容量：诊断发布被合并、日志被限流，1024 帧足够吸收合法突发。
    /// 队列槽加上面两块 8KB 初始缓冲合计约 32KB 固定开销；需要更深队列时构造参数可调大。
    /// </summary>
    public const int DefaultCapacity = 1024;

    private readonly Channel<OutboundFrame> _channel;
    private readonly PipeWriter _writer;
    private readonly PooledJsonFrameWriter _frameWriter = new(8192);
    private readonly Lock _gate = new();

    private int _disconnected;
    private int _disposed;
    private long _framesWritten;
    private long _bytesWritten;

    public OutboundDrainSink(PipeWriter writer, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
        _channel = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>对端是否已断开（FlushResult.IsCompleted、IOException 或队列溢出）。</summary>
    public bool IsDisconnected => Volatile.Read(ref _disconnected) != 0;

    /// <summary>断开原因（首次触发的那个）。</summary>
    public string? DisconnectReason { get; private set; }

    /// <summary>已成功提交的帧数与字节数。</summary>
    public long FramesWritten => Interlocked.Read(ref _framesWritten);

    public long BytesWritten => Interlocked.Read(ref _bytesWritten);

    /// <summary>断开通知（会话据此终止读循环）。</summary>
    public event Action<string>? Disconnected;

    /// <summary>
    /// 构造并投递一帧。"非线程安全"的构造缓冲被内部串行化，
    /// 因此可以从任意线程调用（出站帧的顺序由入队顺序决定）。
    /// </summary>
    public bool SendNotification(string method, Action<Utf8JsonWriter>? writeParams)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            var writer = _frameWriter.Begin();
            var detached = false;
            try
            {
                LspFrame.WriteNotificationBody(writer, method, writeParams);
                writer.Flush();
                _frameWriter.CompleteFrame();
                var buffer = _frameWriter.DetachFrame(out var offset, out var length);
                detached = true;
                return EnqueueFrame(buffer, offset, length);
            }
            finally
            {
                if (!detached) _frameWriter.ReleaseBuffer();
            }
        }
    }

    /// <summary>构造并投递一条成功响应。</summary>
    public bool SendResult(in ReadOnlySequence<byte> id, Action<Utf8JsonWriter>? writeResult)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            var writer = _frameWriter.Begin();
            var detached = false;
            try
            {
                LspFrame.WriteResultBody(writer, id, writeResult);
                writer.Flush();
                _frameWriter.CompleteFrame();
                var buffer = _frameWriter.DetachFrame(out var offset, out var length);
                detached = true;
                return EnqueueFrame(buffer, offset, length);
            }
            finally
            {
                if (!detached) _frameWriter.ReleaseBuffer();
            }
        }
    }

    /// <summary>构造并投递一条错误响应。</summary>
    public bool SendError(in ReadOnlySequence<byte> id, int code, string message)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            var writer = _frameWriter.Begin();
            var detached = false;
            try
            {
                LspFrame.WriteErrorBody(writer, id, code, message);
                writer.Flush();
                _frameWriter.CompleteFrame();
                var buffer = _frameWriter.DetachFrame(out var offset, out var length);
                detached = true;
                return EnqueueFrame(buffer, offset, length);
            }
            finally
            {
                if (!detached) _frameWriter.ReleaseBuffer();
            }
        }
    }

    /// <summary>单写者排空循环。持久运行，直到取消或对端断开。</summary>
    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (IsDisconnected) continue;

                    // 一次 Write + 一次 Flush = 一帧原子提交。
                    _writer.Write(frame.Span);
                    var flush = await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);

                    Interlocked.Increment(ref _framesWritten);
                    Interlocked.Add(ref _bytesWritten, frame.Length);

                    if (flush.IsCompleted)
                    {
                        MarkDisconnected("对端已关闭标准输出（FlushResult.IsCompleted）");
                    }
                }
                catch (IOException ex)
                {
                    MarkDisconnected("写入标准输出失败: " + ex.Message);
                }
                catch (ObjectDisposedException)
                {
                    MarkDisconnected("标准输出管道已被释放");
                }
                catch (Exception ex)
                {
                    MarkDisconnected("写入标准输出时未预期异常: " + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    frame.Return();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机路径：把队列里剩下的帧归还掉。
        }
        finally
        {
            while (_channel.Reader.TryRead(out var leftover)) leftover.Return();
        }
    }

    /// <summary>停止接收新帧（进程退出前调用，随后 DrainAsync 会自然结束）。</summary>
    public void CompleteInput() => _channel.Writer.TryComplete();

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            Interlocked.Exchange(ref _disposed, 1);
        }

        CompleteInput();
        if (_writer is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            _writer.Complete();
        }

        lock (_gate)
        {
            _frameWriter.Dispose();
        }
    }

    /// <summary>把已经写好的池化帧所有权交给排空队列（零拷贝）。</summary>
    private bool EnqueueFrame(byte[]? buffer, int offset, int length)
    {
        if (buffer is null)
        {
            return false;
        }

        if (IsDisconnected)
        {
            PooledJsonFrameWriter.ReturnBuffer(buffer);
            return false;
        }

        if (_channel.Writer.TryWrite(new OutboundFrame(buffer, offset, length))) return true;

        // 队列满 = 对端已经停止读取；丢帧比死等更危险（客户端会永远挂着），
        // 因此判定为断开并让会话退出。
        PooledJsonFrameWriter.ReturnBuffer(buffer);
        MarkDisconnected("出站队列已满，对端停止读取标准输出");
        return false;
    }

    private void MarkDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0) return;
        DisconnectReason = reason;
        Disconnected?.Invoke(reason);
    }
}
