using System.Buffers;
using System.Text.Json;

namespace MicroShader.CoordinationEngine.Transport;

/// <summary>
/// 单连接作用域的 LSP 出站帧构造器：池化缓冲 + 复用 <see cref="Utf8JsonWriter"/>。
/// </summary>
/// <remarks>
/// "为什么不是每帧 new 一个 writer 再拷一遍"：出站热路径（补全/诊断）每帧都要构造 JSON。
/// 旧实现每帧 new <see cref="Utf8JsonWriter"/>、写进 body 缓冲、再拷进另一个 frame 缓冲、
/// 最后又拷进 ArrayPool 租来的数组。这里把「帧头预留 + 报文体写入 + 租借所有权转移」合并成
/// 一次写入：缓冲直接来自 <see cref="ArrayPool{T}.Shared"/>，帧头右对齐写在正文前的保留区，
/// 完成后把整块数组交给出站队列，不再发生任何 byte[] 拷贝。
/// "作用域"：实例由 <see cref="OutboundDrainSink"/> 在连接内串行持有（lock 内同步调用），
/// 禁止跨异步上下文并发复用；<see cref="Dispose"/> 与异常路径都会把缓冲归还池。
/// "大帧边界"：单帧超过 <see cref="MaxRetainedBufferBytes"/>（1 MB）时不再放回共享池，
/// 避免超大缓冲常驻；写入过程中正常扩容，不设人为截断。
/// </remarks>
public sealed class PooledJsonFrameWriter : IBufferWriter<byte>, IDisposable
{
    /// <summary>帧头预留区大小：容纳最长的 "Content-Length: 2147483647\r\n\r\n"（30 字节）。</summary>
    private const int HeaderReserve = 32;

    /// <summary>默认初始容量（与旧出站缓冲一致，覆盖常见补全/诊断帧）。</summary>
    public const int DefaultInitialCapacity = 8192;

    /// <summary>超过该字节数的缓冲不再归还共享池（避免常驻超大缓冲）。</summary>
    public const int MaxRetainedBufferBytes = 1024 * 1024;

    private static ReadOnlySpan<byte> HeaderPrefix => "Content-Length: "u8;

    private static ReadOnlySpan<byte> HeaderTerminator => "\r\n\r\n"u8;

    private readonly int _initialCapacity;
    private readonly Utf8JsonWriter _writer;

    private byte[]? _buffer;
    private int _written;
    private int _frameOffset;
    private int _frameLength;
    private bool _disposed;

    public PooledJsonFrameWriter(int initialCapacity = DefaultInitialCapacity)
    {
        _initialCapacity = Math.Max(HeaderReserve + 64, initialCapacity);
        _writer = new Utf8JsonWriter(this, new JsonWriterOptions { SkipValidation = true });
    }

    /// <summary>开始一帧：重置写入游标并返回可复用的 writer。</summary>
    public Utf8JsonWriter Begin()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _buffer ??= Rent(_initialCapacity);
        _written = 0;
        _frameOffset = 0;
        _frameLength = 0;
        _writer.Reset(this);
        return _writer;
    }

    /// <summary>
    /// 报文体写完后调用：在预留区右对齐写入 Content-Length 帧头，返回完整帧切片。
    /// </summary>
    public ReadOnlySpan<byte> CompleteFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_buffer is null)
        {
            throw new InvalidOperationException("尚未调用 Begin()。");
        }

        Span<byte> digits = stackalloc byte[16];
        var count = FormatInt(_written, digits);
        var headerLength = HeaderPrefix.Length + count + HeaderTerminator.Length;
        var start = HeaderReserve - headerLength;

        var span = _buffer.AsSpan(start);
        HeaderPrefix.CopyTo(span);
        digits[..count].CopyTo(span[HeaderPrefix.Length..]);
        HeaderTerminator.CopyTo(span[(HeaderPrefix.Length + count)..]);

        _frameOffset = start;
        _frameLength = headerLength + _written;
        return _buffer.AsSpan(start, _frameLength);
    }

    /// <summary>
    /// 把当前帧缓冲的所有权移交给调用方（出站队列），本实例随后不再持有它。
    /// 下一次 <see cref="Begin"/> 会重新租借。
    /// </summary>
    public byte[]? DetachFrame(out int offset, out int length)
    {
        offset = _frameOffset;
        length = _frameLength;
        var buffer = _buffer;
        _buffer = null;
        _written = 0;
        _frameOffset = 0;
        _frameLength = 0;
        return buffer;
    }

    /// <summary>归还当前缓冲（异常、取消或未投递路径调用）。</summary>
    public void ReleaseBuffer()
    {
        var buffer = _buffer;
        _buffer = null;
        _written = 0;
        _frameOffset = 0;
        _frameLength = 0;
        if (buffer is not null)
        {
            ReturnBuffer(buffer);
        }
    }

    /// <summary>把池化缓冲归还共享池；超过上限的缓冲直接丢弃，避免常驻。</summary>
    public static void ReturnBuffer(byte[] buffer)
    {
        if (buffer.Length <= MaxRetainedBufferBytes)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer!.AsSpan(HeaderReserve + _written);
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer!.AsMemory(HeaderReserve + _written);
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_buffer is null || HeaderReserve + _written + count > _buffer.Length)
        {
            throw new InvalidOperationException("Advance 超出已确保的缓冲容量。");
        }

        _written += count;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writer.Dispose();
        ReleaseBuffer();
    }

    private void Ensure(int sizeHint)
    {
        if (sizeHint < 1)
        {
            sizeHint = 1;
        }

        if (_buffer is null)
        {
            _buffer = Rent(Math.Max(_initialCapacity, HeaderReserve + sizeHint));
            return;
        }

        var needed = HeaderReserve + _written + sizeHint;
        if (needed <= _buffer.Length)
        {
            return;
        }

        var next = Rent(Math.Max(_buffer.Length * 2, needed));
        _buffer.AsSpan(HeaderReserve, _written).CopyTo(next.AsSpan(HeaderReserve));
        ReturnBuffer(_buffer);
        _buffer = next;
    }

    private static byte[] Rent(int minimumLength)
        => ArrayPool<byte>.Shared.Rent(Math.Max(HeaderReserve + 64, minimumLength));

    private static int FormatInt(int value, Span<byte> destination)
    {
        if (value == 0)
        {
            destination[0] = (byte)'0';
            return 1;
        }

        var index = 0;
        Span<byte> reversed = stackalloc byte[16];
        while (value > 0)
        {
            reversed[index++] = (byte)('0' + (value % 10));
            value /= 10;
        }

        for (var i = 0; i < index; i++)
        {
            destination[i] = reversed[index - 1 - i];
        }

        return index;
    }
}
