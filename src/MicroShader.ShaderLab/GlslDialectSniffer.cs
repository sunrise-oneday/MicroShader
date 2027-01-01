using MicroShader.Domain;

namespace MicroShader.ShaderLab;

/// <summary>
/// 双层方言嗅探：第一层对正文做零分配单遍标识符扫描，第二层检查同目录 Pass 文件名。
/// </summary>
public static class GlslDialectSniffer
{
    public static bool IsGlslExtension(string? filePath)
        => !string.IsNullOrEmpty(filePath)
            && filePath.EndsWith(".glsl", StringComparison.OrdinalIgnoreCase);

    public static bool IsGlslLanguageId(string? languageId)
        => !string.IsNullOrEmpty(languageId)
            && languageId.AsSpan().Trim().Equals("glsl".AsSpan(), StringComparison.OrdinalIgnoreCase);

    public static bool IsGlslRequest(string? filePath, string? languageId)
        => IsGlslExtension(filePath) || IsGlslLanguageId(languageId);

    /// <summary>
    /// 单遍、零分配扫描正文里的 ShaderToy 特征标识符，跳过注释与字符串字面量。
    /// </summary>
    public static ShadertoyMarker SniffMarkers(ReadOnlySpan<char> text)
    {
        var markers = ShadertoyMarker.None;
        var i = 0;
        var n = text.Length;

        while (i < n)
        {
            var c = text[i];

            if (c == '/' && i + 1 < n && text[i + 1] == '/')
            {
                i += 2;
                while (i < n && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < n && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(text[i] == '*' && text[i + 1] == '/'))
                {
                    i++;
                }

                i = i + 1 < n ? i + 2 : n;
                continue;
            }

            if (c == '"')
            {
                i++;
                while (i < n)
                {
                    if (text[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (text[i] == '"')
                    {
                        i++;
                        break;
                    }

                    if (text[i] == '\n')
                    {
                        break;
                    }

                    i++;
                }

                continue;
            }

            if (IsIdentStart(c))
            {
                var start = i;
                i++;
                while (i < n && IsIdentPart(text[i]))
                {
                    i++;
                }

                var token = text[start..i];
                if (token.SequenceEqual("mainImage"))
                {
                    markers |= ShadertoyMarker.MainImage;
                }
                else if (token.SequenceEqual("mainSound"))
                {
                    markers |= ShadertoyMarker.MainSound;
                }
                else if (token.SequenceEqual("iResolution"))
                {
                    markers |= ShadertoyMarker.IResolution;
                }
                else if (token.SequenceEqual("iTime"))
                {
                    markers |= ShadertoyMarker.ITime;
                }
                else if (token.SequenceEqual("iFrame"))
                {
                    markers |= ShadertoyMarker.IFrame;
                }
                else if (token.StartsWith("iChannel", StringComparison.Ordinal)
                    && (token.Length == 8 || (token.Length == 9 && char.IsAsciiDigit(token[8]))))
                {
                    markers |= ShadertoyMarker.IChannel;
                }

                continue;
            }

            i++;
        }

        return markers;
    }

    /// <summary>
    /// 判定文档方言。非 .glsl 扩展名且未显式声明 glsl 语言时返回 None。
    /// 内容命中 ShaderToy 特征、出现单文件分节标记、文件名属于 Pass 文件或同目录存在 Pass 文件时判为 Shadertoy。
    /// </summary>
    public static GlslDialect Detect(string? filePath, string? languageId, ReadOnlySpan<char> text)
    {
        if (!IsGlslRequest(filePath, languageId))
        {
            return GlslDialect.None;
        }

        if (SniffMarkers(text) != ShadertoyMarker.None)
        {
            return GlslDialect.Shadertoy;
        }

        if (ShadertoyPassSlicer.HasSectionHeader(text))
        {
            return GlslDialect.Shadertoy;
        }

        if (ShadertoyPassSlicer.TryGetPassKindFromFileName(filePath, out var kind) && kind != ShadertoyPassKind.None)
        {
            return GlslDialect.Shadertoy;
        }

        if (ShadertoyPassSlicer.HasAnySiblingPassFile(filePath))
        {
            return GlslDialect.Shadertoy;
        }

        return GlslDialect.Glsl;
    }

    /// <summary>
    /// 同目录隐式 Common 注入：仅 ShaderToy 的 Buffer/Image/Sound 文件且同目录存在 common.glsl 时返回其路径。
    /// 单文件多 Pass 已经含 // Common 分节，不再重复注入同目录文件。
    /// </summary>
    public static string? ResolveImplicitCommon(string? filePath, ReadOnlySpan<char> text)
    {
        if (!IsGlslExtension(filePath) || ShadertoyPassSlicer.HasSectionHeader(text))
        {
            return null;
        }

        if (!ShadertoyPassSlicer.TryGetPassKindFromFileName(filePath, out var kind)
            || kind is not (ShadertoyPassKind.BufferA or ShadertoyPassKind.BufferB
                or ShadertoyPassKind.BufferC or ShadertoyPassKind.BufferD
                or ShadertoyPassKind.Image or ShadertoyPassKind.Sound))
        {
            return null;
        }

        return ShadertoyPassSlicer.ResolveCommonSiblingPath(filePath);
    }

    internal static bool IsIdentStart(char c)
        => char.IsAsciiLetter(c) || c == '_';

    internal static bool IsIdentPart(char c)
        => char.IsAsciiLetterOrDigit(c) || c == '_';
}
