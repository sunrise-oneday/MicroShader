using System.IO;
using MicroShader.Domain;

namespace MicroShader.ShaderLab;

/// <summary>
/// ShaderToy 多 Pass 的范围切片与同目录 Pass 文件识别。
/// </summary>
/// <remarks>
/// 单文件多 Pass 用行首注释作为分节标记：// Common、// Buffer A 到 // Buffer D、// Image、// Sound。
/// 切片只记录源文本偏移与长度，RawHlslBlock 直接引用原字符串，不复制正文。
/// 同目录 Pass 文件识别只按文件名判断，不读取文件内容。
/// </remarks>
public static class ShadertoyPassSlicer
{
    private const string CommonFileName = "common.glsl";
    private const string ImageFileName = "image.glsl";
    private const string SoundFileName = "sound.glsl";

    private static readonly string[] PassFileNames =
    [
        "common.glsl", "bufferA.glsl", "bufferB.glsl", "bufferC.glsl", "bufferD.glsl",
        "image.glsl", "sound.glsl",
    ];

    /// <summary>按文件名判断 Pass 种类（common.glsl、bufferA-D.glsl、image.glsl、sound.glsl）。</summary>
    public static bool TryGetPassKindFromFileName(string? filePath, out ShadertoyPassKind kind)
    {
        kind = ShadertoyPassKind.None;
        if (string.IsNullOrEmpty(filePath))
        {
            return false;
        }

        var span = filePath.AsSpan();
        var slash = span.LastIndexOfAny('\\', '/');
        if (slash >= 0)
        {
            span = span[(slash + 1)..];
        }

        if (!span.EndsWith(".glsl", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        span = span[..^5];

        if (span.Equals("common", StringComparison.OrdinalIgnoreCase))
        {
            kind = ShadertoyPassKind.Common;
            return true;
        }

        if (span.Equals("image", StringComparison.OrdinalIgnoreCase))
        {
            kind = ShadertoyPassKind.Image;
            return true;
        }

        if (span.Equals("sound", StringComparison.OrdinalIgnoreCase))
        {
            kind = ShadertoyPassKind.Sound;
            return true;
        }

        if (span.Length == 7 && span.StartsWith("buffer", StringComparison.OrdinalIgnoreCase)
            && span[6] is >= 'A' and <= 'D' or (>= 'a' and <= 'd'))
        {
            kind = span[6] switch
            {
                'A' or 'a' => ShadertoyPassKind.BufferA,
                'B' or 'b' => ShadertoyPassKind.BufferB,
                'C' or 'c' => ShadertoyPassKind.BufferC,
                _ => ShadertoyPassKind.BufferD,
            };
            return true;
        }

        return false;
    }

    /// <summary>同目录是否存在任一 ShaderToy Pass 文件名（common/bufferA-D/image/sound）。</summary>
    public static bool HasAnySiblingPassFile(string? filePath)
    {
        var directory = DirectoryOf(filePath);
        if (directory is null)
        {
            return false;
        }

        foreach (var name in PassFileNames)
        {
            if (File.Exists(Path.Combine(directory, name)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>当前文件是同目录 Pass 文件之一且同目录存在 common.glsl 时返回其物理路径，否则返回 null。</summary>
    public static string? ResolveCommonSiblingPath(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath)
            || !TryGetPassKindFromFileName(filePath, out var kind)
            || kind is not (ShadertoyPassKind.BufferA or ShadertoyPassKind.BufferB
                or ShadertoyPassKind.BufferC or ShadertoyPassKind.BufferD
                or ShadertoyPassKind.Image or ShadertoyPassKind.Sound))
        {
            return null;
        }

        var directory = DirectoryOf(filePath);
        if (directory is null)
        {
            return null;
        }

        var common = Path.Combine(directory, CommonFileName);
        return File.Exists(common) ? common : null;
    }

    /// <summary>文本里是否出现单文件多 Pass 分节标记（零分配扫描）。</summary>
    public static bool HasSectionHeader(ReadOnlySpan<char> text)
    {
        var pos = 0;
        while (pos <= text.Length)
        {
            var lineEnd = text[pos..].IndexOf('\n');
            var end = lineEnd < 0 ? text.Length : pos + lineEnd;
            var line = text[pos..end];
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            if (TryParseHeaderLine(line, out _))
            {
                return true;
            }

            if (lineEnd < 0)
            {
                break;
            }

            pos = end + 1;
        }

        return false;
    }

    /// <summary>
    /// 扫描单文件多 Pass 分节标记，返回按出现顺序排列的切片。
    /// ByteOffset 指向分节注释行的行首，ByteLength 延伸到下一个分节行之前或文本末尾。
    /// </summary>
    public static List<ShadertoyPassSlice> ScanSingleFile(string fileId, ReadOnlySpan<char> text)
    {
        var slices = new List<ShadertoyPassSlice>();
        var pos = 0;
        var currentStart = -1;
        var currentKind = ShadertoyPassKind.None;

        while (pos <= text.Length)
        {
            var lineEnd = text[pos..].IndexOf('\n');
            var end = lineEnd < 0 ? text.Length : pos + lineEnd;
            var line = text[pos..end];
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            if (TryParseHeaderLine(line, out var kind))
            {
                if (currentStart >= 0 && pos > currentStart)
                {
                    slices.Add(new ShadertoyPassSlice(fileId, currentStart, pos - currentStart, currentKind));
                }

                currentStart = pos;
                currentKind = kind;
            }

            if (lineEnd < 0)
            {
                break;
            }

            pos = end + 1;
        }

        if (currentStart >= 0 && text.Length > currentStart)
        {
            slices.Add(new ShadertoyPassSlice(fileId, currentStart, text.Length - currentStart, currentKind));
        }

        return slices;
    }

    /// <summary>Pass 种类的展示名（也用于文档大纲里的程序块名）。</summary>
    public static string DisplayName(ShadertoyPassKind kind) => kind switch
    {
        ShadertoyPassKind.Common => "Common",
        ShadertoyPassKind.BufferA => "Buffer A",
        ShadertoyPassKind.BufferB => "Buffer B",
        ShadertoyPassKind.BufferC => "Buffer C",
        ShadertoyPassKind.BufferD => "Buffer D",
        ShadertoyPassKind.Image => "Image",
        ShadertoyPassKind.Sound => "Sound",
        _ => string.Empty,
    };

    private static bool TryParseHeaderLine(ReadOnlySpan<char> line, out ShadertoyPassKind kind)
    {
        kind = ShadertoyPassKind.None;
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var label = trimmed[2..].Trim();
        if (label.IsEmpty)
        {
            return false;
        }

        if (label.Equals("Common", StringComparison.OrdinalIgnoreCase))
        {
            kind = ShadertoyPassKind.Common;
            return true;
        }

        if (label.Equals("Image", StringComparison.OrdinalIgnoreCase))
        {
            kind = ShadertoyPassKind.Image;
            return true;
        }

        if (label.Equals("Sound", StringComparison.OrdinalIgnoreCase))
        {
            kind = ShadertoyPassKind.Sound;
            return true;
        }

        if (label.StartsWith("Buffer", StringComparison.OrdinalIgnoreCase))
        {
            var rest = label[6..].TrimStart();
            if (rest.Length == 1 && rest[0] is (>= 'A' and <= 'D') or (>= 'a' and <= 'd'))
            {
                kind = rest[0] switch
                {
                    'A' or 'a' => ShadertoyPassKind.BufferA,
                    'B' or 'b' => ShadertoyPassKind.BufferB,
                    'C' or 'c' => ShadertoyPassKind.BufferC,
                    _ => ShadertoyPassKind.BufferD,
                };
                return true;
            }
        }

        return false;
    }

    private static string? DirectoryOf(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return null;
        }

        var directory = Path.GetDirectoryName(filePath);
        return string.IsNullOrEmpty(directory) ? null : directory;
    }
}
