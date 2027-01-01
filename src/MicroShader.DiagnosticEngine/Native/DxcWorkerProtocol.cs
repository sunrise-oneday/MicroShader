using System.Buffers.Binary;
using System.Text;
using MicroShader.ContextEngine;
using MicroShader.Domain;

namespace MicroShader.DiagnosticEngine.Native;

/// <summary>DXC Worker 二进制 IPC 协议常量（长度前缀帧，不走 JSON）。</summary>
internal static class DxcWorkerProtocol
{
    /// <summary>协议版本：版本不符直接判协议错误，避免新旧二进制混跑。</summary>
    public const byte Version = 1;

    public const byte KindHello = 1;
    public const byte KindCompileRequest = 2;
    public const byte KindCompileResponse = 3;
    public const byte KindContext = 4;

    public const int PrefixBytes = 4;

    /// <summary>version(1) + kind(1) + requestId(4)。</summary>
    public const int HeaderBytes = 6;

    /// <summary>单帧最大长度（防损坏/恶意长度导致巨额分配）。</summary>
    public const int MaxFrameBytes = 64 * 1024 * 1024;

    /// <summary>Worker 空闲退出时间（2.5 秒，落在 2–3 秒要求区间）。</summary>
    public const int IdleExitMilliseconds = 2500;

    public static void WriteHeader(Span<byte> payload, byte kind, int requestId)
    {
        payload[0] = Version;
        payload[1] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(2, 4), requestId);
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> payload, out byte kind, out int requestId)
    {
        kind = 0;
        requestId = 0;
        if (payload.Length < HeaderBytes || payload[0] != Version)
        {
            return false;
        }

        kind = payload[1];
        requestId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(2, 4));
        return true;
    }
}

/// <summary>Worker 回传的紧凑诊断：行/列/严重度 + 文件与消息。</summary>
public readonly struct CompactDiag
{
    public required int Line { get; init; }

    public required int Column { get; init; }

    public required DiagnosticSeverity Severity { get; init; }

    public required string File { get; init; }

    public required string Message { get; init; }
}

/// <summary>主机侧解码后的 Worker 编译响应。</summary>
internal sealed class DxcWorkerResponse
{
    public required int Status { get; init; }

    public required int CompileHr { get; init; }

    public required int ObjectSize { get; init; }

    public required int ElapsedMicroseconds { get; init; }

    public required bool InvocationFailed { get; init; }

    public required string DiagnosticText { get; init; }

    public required DxcDiagnostic[] Diagnostics { get; init; }
}

/// <summary>长度前缀二进制帧读写与载荷编解码。</summary>
internal static class DxcWorkerFraming
{
    private readonly struct WireDiag
    {
        public required int Line { get; init; }
        public required int Column { get; init; }
        public required byte Severity { get; init; }
        public required int FileOffset { get; init; }
        public required int FileLength { get; init; }
        public required int MessageOffset { get; init; }
        public required int MessageLength { get; init; }
    }

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var prefix = new byte[DxcWorkerProtocol.PrefixBytes];
        var got = await ReadExactAsync(stream, prefix, cancellationToken).ConfigureAwait(false);
        if (got == 0)
        {
            return null;
        }

        if (got < prefix.Length)
        {
            throw new IOException("DXC Worker 帧长度前缀不完整");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length < DxcWorkerProtocol.HeaderBytes || length > DxcWorkerProtocol.MaxFrameBytes)
        {
            throw new IOException("DXC Worker 帧长度非法：" + length);
        }

        var payload = new byte[length];
        var received = await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        if (received < length)
        {
            throw new IOException("DXC Worker 帧体不完整");
        }

        return payload;
    }

    public static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        if (frame.Length < DxcWorkerProtocol.PrefixBytes)
        {
            throw new InvalidOperationException("帧长度不足");
        }

        var payloadLength = frame.Length - DxcWorkerProtocol.PrefixBytes;
        if (payloadLength > DxcWorkerProtocol.MaxFrameBytes)
        {
            throw new InvalidOperationException("DXC Worker 帧超过最大长度：" + payloadLength);
        }

        var prefix = new byte[DxcWorkerProtocol.PrefixBytes];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payloadLength);
        await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(frame[DxcWorkerProtocol.PrefixBytes..], cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return total;
            }

            total += read;
        }

        return total;
    }

    public static int ComputeCompileRequestFrameLength(ReadOnlySpan<char> source, IReadOnlyList<string> arguments)
    {
        var payload = DxcWorkerProtocol.HeaderBytes + 4 + Encoding.UTF8.GetByteCount(source) + 4;
        for (var i = 0; i < arguments.Count; i++)
        {
            payload += 4 + Encoding.UTF8.GetByteCount(arguments[i]);
        }

        return DxcWorkerProtocol.PrefixBytes + payload;
    }

    public static int WriteCompileRequestFrame(
        Span<byte> destination,
        int requestId,
        ReadOnlySpan<char> source,
        IReadOnlyList<string> arguments)
    {
        var payload = destination[DxcWorkerProtocol.PrefixBytes..];
        DxcWorkerProtocol.WriteHeader(payload, DxcWorkerProtocol.KindCompileRequest, requestId);
        var offset = DxcWorkerProtocol.HeaderBytes;

        var sourceBytes = Encoding.UTF8.GetBytes(source, payload[(offset + 4)..]);
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(offset, 4), sourceBytes);
        offset += 4 + sourceBytes;

        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(offset, 4), arguments.Count);
        offset += 4;
        for (var i = 0; i < arguments.Count; i++)
        {
            var written = Encoding.UTF8.GetBytes(arguments[i], payload[(offset + 4)..]);
            BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(offset, 4), written);
            offset += 4 + written;
        }

        BinaryPrimitives.WriteInt32LittleEndian(destination, offset);
        return DxcWorkerProtocol.PrefixBytes + offset;
    }

    public static bool TryReadCompileRequest(
        ReadOnlySpan<byte> payload,
        out string source,
        out List<string> arguments)
    {
        source = string.Empty;
        arguments = [];
        if (!DxcWorkerProtocol.TryReadHeader(payload, out var kind, out _)
            || kind != DxcWorkerProtocol.KindCompileRequest)
        {
            return false;
        }

        var offset = DxcWorkerProtocol.HeaderBytes;
        if (!TryReadString(payload, ref offset, out source))
        {
            return false;
        }

        if (payload.Length - offset < 4)
        {
            return false;
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (count < 0 || count > 4096)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!TryReadString(payload, ref offset, out var argument))
            {
                return false;
            }

            arguments.Add(argument);
        }

        return offset == payload.Length;
    }

    private static bool TryReadString(ReadOnlySpan<byte> payload, ref int offset, out string value)
    {
        value = string.Empty;
        if (payload.Length - offset < 4)
        {
            return false;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (length < 0 || length > payload.Length - offset)
        {
            return false;
        }

        value = length == 0 ? string.Empty : Encoding.UTF8.GetString(payload.Slice(offset, length));
        offset += length;
        return true;
    }

    public static byte[] BuildHelloFrame(int status, int major, int minor, string? error)
    {
        var errorBytes = string.IsNullOrEmpty(error) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(error);
        var payload = new byte[DxcWorkerProtocol.HeaderBytes + 4 + 4 + 4 + 4 + errorBytes.Length];
        DxcWorkerProtocol.WriteHeader(payload, DxcWorkerProtocol.KindHello, 0);
        var offset = DxcWorkerProtocol.HeaderBytes;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), status);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), major);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), minor);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), errorBytes.Length);
        offset += 4;
        errorBytes.CopyTo(payload.AsSpan(offset));

        var frame = new byte[DxcWorkerProtocol.PrefixBytes + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame.AsSpan(DxcWorkerProtocol.PrefixBytes));
        return frame;
    }

    public static byte[] BuildContextFrame(VfsIndex index)
    {
        var projectRoot = index.Layout.ProjectRoot;
        var cgRoot = index.Installation is { HasCGIncludes: true } install
            ? install.CGIncludesRoot
            : string.Empty;
        var packages = index.Packages;
        var cgNames = index.CGIncludeFileNames;

        static int StringSize(string value) => 4 + Encoding.UTF8.GetByteCount(value);

        var payloadSize = DxcWorkerProtocol.HeaderBytes
            + StringSize(projectRoot)
            + StringSize(cgRoot)
            + 4;
        foreach (var pair in packages)
        {
            payloadSize += StringSize(pair.Key) + StringSize(pair.Value.PhysicalRoot);
        }

        payloadSize += 4;
        foreach (var name in cgNames)
        {
            payloadSize += StringSize(name);
        }

        var payload = new byte[payloadSize];
        DxcWorkerProtocol.WriteHeader(payload, DxcWorkerProtocol.KindContext, 0);
        var offset = DxcWorkerProtocol.HeaderBytes;

        static void WriteString(Span<byte> destination, ref int position, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value, destination[(position + 4)..]);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(position, 4), bytes);
            position += 4 + bytes;
        }

        WriteString(payload, ref offset, projectRoot);
        WriteString(payload, ref offset, cgRoot);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), packages.Count);
        offset += 4;
        foreach (var pair in packages)
        {
            WriteString(payload, ref offset, pair.Key);
            WriteString(payload, ref offset, pair.Value.PhysicalRoot);
        }

        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), cgNames.Count);
        offset += 4;
        foreach (var name in cgNames)
        {
            WriteString(payload, ref offset, name);
        }

        var frame = new byte[DxcWorkerProtocol.PrefixBytes + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame.AsSpan(DxcWorkerProtocol.PrefixBytes));
        return frame;
    }

    public static bool TryReadContextFrame(ReadOnlySpan<byte> payload, out VfsIndex? index)
    {
        index = null;
        if (!DxcWorkerProtocol.TryReadHeader(payload, out var kind, out _)
            || kind != DxcWorkerProtocol.KindContext)
        {
            return false;
        }

        var offset = DxcWorkerProtocol.HeaderBytes;
        if (!TryReadString(payload, ref offset, out var projectRoot)
            || !TryReadString(payload, ref offset, out var cgRoot))
        {
            return false;
        }

        if (payload.Length - offset < 4)
        {
            return false;
        }

        var packageCount = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (packageCount < 0 || packageCount > 10000)
        {
            return false;
        }

        var packages = new Dictionary<string, string>(packageCount, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < packageCount; i++)
        {
            if (!TryReadString(payload, ref offset, out var name)
                || !TryReadString(payload, ref offset, out var root))
            {
                return false;
            }

            packages[name] = root;
        }

        if (payload.Length - offset < 4)
        {
            return false;
        }

        var cgCount = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (cgCount < 0 || cgCount > 10000)
        {
            return false;
        }

        var cgNames = new List<string>(cgCount);
        for (var i = 0; i < cgCount; i++)
        {
            if (!TryReadString(payload, ref offset, out var name))
            {
                return false;
            }

            cgNames.Add(name);
        }

        if (offset != payload.Length || string.IsNullOrEmpty(projectRoot))
        {
            return false;
        }

        index = VfsIndex.CreateSnapshot(projectRoot, cgRoot, packages, cgNames);
        return true;
    }

    public static bool TryReadHello(
        ReadOnlySpan<byte> payload,
        out int status,
        out int major,
        out int minor,
        out string error)
    {
        status = -1;
        major = 0;
        minor = 0;
        error = string.Empty;
        if (!DxcWorkerProtocol.TryReadHeader(payload, out var kind, out _)
            || kind != DxcWorkerProtocol.KindHello
            || payload.Length < DxcWorkerProtocol.HeaderBytes + 16)
        {
            return false;
        }

        var offset = DxcWorkerProtocol.HeaderBytes;
        status = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        major = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        minor = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        var errorLength = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (errorLength < 0 || errorLength != payload.Length - offset)
        {
            return false;
        }

        error = errorLength == 0 ? string.Empty : Encoding.UTF8.GetString(payload.Slice(offset, errorLength));
        return true;
    }

    public static byte[] BuildCompileResponseFrame(int requestId, DxcCompileResult result)
    {
        var diagnostics = result.Diagnostics ?? DxcDiagnosticParser.Parse(result.DiagnosticText);

        using var blob = new MemoryStream();
        var wire = new WireDiag[diagnostics.Count];
        for (var i = 0; i < diagnostics.Count; i++)
        {
            var d = diagnostics[i];
            var fileBytes = Encoding.UTF8.GetBytes(d.File);
            var fileOffset = (int)blob.Position;
            blob.Write(fileBytes, 0, fileBytes.Length);

            var messageBytes = Encoding.UTF8.GetBytes(d.Message);
            var messageOffset = (int)blob.Position;
            blob.Write(messageBytes, 0, messageBytes.Length);

            wire[i] = new WireDiag
            {
                Line = d.Line,
                Column = d.Column,
                Severity = (byte)d.Severity,
                FileOffset = fileOffset,
                FileLength = fileBytes.Length,
                MessageOffset = messageOffset,
                MessageLength = messageBytes.Length,
            };
        }

        var invocationMessage = result.InvocationFailed && !string.IsNullOrEmpty(result.DiagnosticText)
            ? Encoding.UTF8.GetBytes(result.DiagnosticText)
            : Array.Empty<byte>();
        var invocationOffset = (int)blob.Position;
        if (invocationMessage.Length > 0)
        {
            blob.Write(invocationMessage, 0, invocationMessage.Length);
        }

        var blobBytes = blob.ToArray();
        const int diagBytes = 4 + 4 + 1 + 4 + 4 + 4 + 4;
        var payload = new byte[
            DxcWorkerProtocol.HeaderBytes
            + 4 + 4 + 4 + 4
            + 1
            + 4 + 4
            + 4
            + (wire.Length * diagBytes)
            + 4 + blobBytes.Length];

        DxcWorkerProtocol.WriteHeader(payload, DxcWorkerProtocol.KindCompileResponse, requestId);
        var offset = DxcWorkerProtocol.HeaderBytes;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), result.Status);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), result.CompileHr);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), result.ObjectSize);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), result.ElapsedMicroseconds);
        offset += 4;
        payload[offset++] = result.InvocationFailed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), invocationOffset);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), invocationMessage.Length);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), wire.Length);
        offset += 4;

        for (var i = 0; i < wire.Length; i++)
        {
            var d = wire[i];
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), d.Line);
            offset += 4;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), d.Column);
            offset += 4;
            payload[offset++] = d.Severity;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), d.FileOffset);
            offset += 4;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), d.FileLength);
            offset += 4;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), d.MessageOffset);
            offset += 4;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), d.MessageLength);
            offset += 4;
        }

        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), blobBytes.Length);
        offset += 4;
        blobBytes.CopyTo(payload.AsSpan(offset));

        var frame = new byte[DxcWorkerProtocol.PrefixBytes + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame.AsSpan(DxcWorkerProtocol.PrefixBytes));
        return frame;
    }

    public static bool TryReadCompileResponse(
        ReadOnlySpan<byte> payload,
        out int requestId,
        out DxcWorkerResponse? response)
    {
        requestId = 0;
        response = null;
        if (!DxcWorkerProtocol.TryReadHeader(payload, out var kind, out requestId)
            || kind != DxcWorkerProtocol.KindCompileResponse)
        {
            return false;
        }

        var minimum = DxcWorkerProtocol.HeaderBytes + 4 + 4 + 4 + 4 + 1 + 4 + 4 + 4 + 4;
        if (payload.Length < minimum)
        {
            return false;
        }

        var offset = DxcWorkerProtocol.HeaderBytes;
        var status = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        var compileHr = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        var objectSize = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        var elapsed = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        var flags = payload[offset++];
        var invocationOffset = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        var invocationLength = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        var diagCount = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (diagCount < 0 || diagCount > 65536)
        {
            return false;
        }

        const int diagBytes = 4 + 4 + 1 + 4 + 4 + 4 + 4;
        if (payload.Length - offset < diagCount * diagBytes + 4)
        {
            return false;
        }

        var rawDiags = new WireDiag[diagCount];
        for (var i = 0; i < diagCount; i++)
        {
            var line = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;
            var column = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;
            var severity = payload[offset++];
            var fileOffset = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;
            var fileLength = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;
            var messageOffset = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;
            var messageLength = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;

            rawDiags[i] = new WireDiag
            {
                Line = line,
                Column = column,
                Severity = severity,
                FileOffset = fileOffset,
                FileLength = fileLength,
                MessageOffset = messageOffset,
                MessageLength = messageLength,
            };
        }

        var blobLength = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (blobLength < 0 || blobLength != payload.Length - offset)
        {
            return false;
        }

        var blob = payload.Slice(offset, blobLength);
        if (!TrySlice(blob, invocationOffset, invocationLength, out var invocationSlice))
        {
            return false;
        }

        var diagnostics = new DxcDiagnostic[diagCount];
        for (var i = 0; i < diagCount; i++)
        {
            var d = rawDiags[i];
            if (!TrySlice(blob, d.FileOffset, d.FileLength, out var fileSlice)
                || !TrySlice(blob, d.MessageOffset, d.MessageLength, out var messageSlice))
            {
                return false;
            }

            var severity = d.Severity switch
            {
                2 => DiagnosticSeverity.Warning,
                3 => DiagnosticSeverity.Information,
                4 => DiagnosticSeverity.Hint,
                _ => DiagnosticSeverity.Error,
            };

            diagnostics[i] = new DxcDiagnostic(
                severity,
                fileSlice.Length == 0 ? string.Empty : Encoding.UTF8.GetString(fileSlice),
                d.Line,
                d.Column,
                messageSlice.Length == 0 ? string.Empty : Encoding.UTF8.GetString(messageSlice));
        }

        response = new DxcWorkerResponse
        {
            Status = status,
            CompileHr = compileHr,
            ObjectSize = objectSize,
            ElapsedMicroseconds = elapsed,
            InvocationFailed = (flags & 1) != 0,
            DiagnosticText = invocationSlice.Length == 0 ? string.Empty : Encoding.UTF8.GetString(invocationSlice),
            Diagnostics = diagnostics,
        };
        return true;
    }

    private static bool TrySlice(ReadOnlySpan<byte> blob, int offset, int length, out ReadOnlySpan<byte> slice)
    {
        slice = default;
        if (offset < 0 || length < 0 || offset > blob.Length || length > blob.Length - offset)
        {
            return false;
        }

        slice = blob.Slice(offset, length);
        return true;
    }
}
