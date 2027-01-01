using System.IO;
using MicroShader.Domain;
using MicroShader.ShaderLab;

namespace MicroShader.DiagnosticEngine;

/// <summary>
/// 纯托管 GLSL 词法与结构校验器：单遍扫描大括号、预处理条件、入口函数签名、
/// #iChannel 路径与按 Pass 的 ShaderToy 内建 uniform 作用域。
/// </summary>
public static class GlslValidator
{
    private readonly record struct EntryDefinition(string Name, int Offset, int Line, int Column, bool Valid);

    public static List<ShaderDiagnosticItem> Validate(
        string filePath,
        string text,
        ShaderLabParseResult parse,
        IGlslExternalValidator? externalValidator = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(parse);

        var targetUri = string.IsNullOrEmpty(filePath) ? string.Empty : FileUri.FromPath(filePath);
        var items = new List<ShaderDiagnosticItem>();
        var entries = new List<EntryDefinition>();

        var isShadertoy = false;
        foreach (var snippet in parse.Passes)
        {
            if (snippet.Kind == ShaderBlockKind.GlslShadertoy)
            {
                isShadertoy = true;
                break;
            }
        }

        ScanCore(text, filePath, targetUri, isShadertoy, parse.Passes, items, entries);

        if (isShadertoy)
        {
            ValidateEntryPresence(parse, entries, items, targetUri);
        }

        if (externalValidator is not null)
        {
            var produced = externalValidator.Validate(new GlslValidationContext
            {
                FilePath = filePath,
                Text = text,
                IsShadertoy = isShadertoy,
                Passes = parse.Passes,
            });
            if (produced is not null)
            {
                items.AddRange(produced);
            }
        }

        items.Sort(static (left, right) =>
        {
            var byLine = left.Line.CompareTo(right.Line);
            if (byLine != 0)
            {
                return byLine;
            }

            var byColumn = left.Column.CompareTo(right.Column);
            return byColumn != 0 ? byColumn : string.CompareOrdinal(left.Code, right.Code);
        });
        return items;
    }

    private static void ScanCore(
        string text,
        string filePath,
        string targetUri,
        bool isShadertoy,
        List<ShaderPassSnippet> passes,
        List<ShaderDiagnosticItem> items,
        List<EntryDefinition> entries)
    {
        var braces = new List<(int Line, int Column)>();
        var preprocessorIfs = new List<(int Line, int Column)>();

        void Add(DiagnosticSeverity severity, int line, int column, string code, string message)
            => items.Add(new ShaderDiagnosticItem
            {
                Severity = severity,
                Line = line,
                Column = column,
                Message = message,
                TargetUri = targetUri,
                Code = code,
            });

        var i = 0;
        var line = 1;
        var column = 1;
        var atLineStart = true;
        var length = text.Length;

        while (i < length)
        {
            var c = text[i];

            if (c == '\n')
            {
                Step(text, ref i, ref line, ref column);
                atLineStart = true;
                continue;
            }

            if (c == ' ' || c == '\t' || c == '\r')
            {
                Step(text, ref i, ref line, ref column);
                continue;
            }

            if (atLineStart && c == '#')
            {
                atLineStart = false;
                var directiveLine = line;
                var directiveColumn = column;

                Step(text, ref i, ref line, ref column);
                while (i < length && (text[i] == ' ' || text[i] == '\t'))
                {
                    Step(text, ref i, ref line, ref column);
                }

                var wordStart = i;
                while (i < length && IsIdentPart(text[i]))
                {
                    Step(text, ref i, ref line, ref column);
                }

                var word = text.AsSpan(wordStart, i - wordStart);
                if (word.SequenceEqual("if") || word.SequenceEqual("ifdef") || word.SequenceEqual("ifndef"))
                {
                    preprocessorIfs.Add((directiveLine, directiveColumn));
                }
                else if (word.SequenceEqual("endif"))
                {
                    if (preprocessorIfs.Count == 0)
                    {
                        Add(DiagnosticSeverity.Error, directiveLine, directiveColumn,
                            GlslDiagnosticCodes.UnexpectedPreprocessorDirective, "多余的 #endif：没有对应的 #if。");
                    }
                    else
                    {
                        preprocessorIfs.RemoveAt(preprocessorIfs.Count - 1);
                    }
                }
                else if (word.SequenceEqual("else") || word.SequenceEqual("elif"))
                {
                    if (preprocessorIfs.Count == 0)
                    {
                        Add(DiagnosticSeverity.Error, directiveLine, directiveColumn,
                            GlslDiagnosticCodes.UnexpectedPreprocessorDirective,
                            "#" + word.ToString() + " 没有对应的 #if。");
                    }
                }
                else if (word.StartsWith("iChannel", StringComparison.Ordinal))
                {
                    ValidateChannelDirective(
                        word, text, i, directiveLine, directiveColumn, filePath, items, targetUri);
                }

                while (i < length && text[i] != '\n')
                {
                    Step(text, ref i, ref line, ref column);
                }

                continue;
            }

            atLineStart = false;

            if (c == '/' && i + 1 < length && text[i + 1] == '/')
            {
                Step(text, ref i, ref line, ref column);
                Step(text, ref i, ref line, ref column);
                while (i < length && text[i] != '\n')
                {
                    Step(text, ref i, ref line, ref column);
                }

                continue;
            }

            if (c == '/' && i + 1 < length && text[i + 1] == '*')
            {
                var startLine = line;
                var startColumn = column;
                Step(text, ref i, ref line, ref column);
                Step(text, ref i, ref line, ref column);
                var closed = false;
                while (i < length)
                {
                    if (text[i] == '*' && i + 1 < length && text[i + 1] == '/')
                    {
                        Step(text, ref i, ref line, ref column);
                        Step(text, ref i, ref line, ref column);
                        closed = true;
                        break;
                    }

                    Step(text, ref i, ref line, ref column);
                }

                if (!closed)
                {
                    Add(DiagnosticSeverity.Error, startLine, startColumn,
                        GlslDiagnosticCodes.UnterminatedBlockComment, "块注释未闭合：文件末尾缺少 */。");
                }

                continue;
            }

            if (c == '"')
            {
                var startLine = line;
                var startColumn = column;
                Step(text, ref i, ref line, ref column);
                var closed = false;
                while (i < length)
                {
                    var inner = text[i];
                    if (inner == '\\')
                    {
                        Step(text, ref i, ref line, ref column);
                        if (i < length)
                        {
                            Step(text, ref i, ref line, ref column);
                        }

                        continue;
                    }

                    if (inner == '"')
                    {
                        Step(text, ref i, ref line, ref column);
                        closed = true;
                        break;
                    }

                    if (inner == '\n')
                    {
                        break;
                    }

                    Step(text, ref i, ref line, ref column);
                }

                if (!closed)
                {
                    Add(DiagnosticSeverity.Error, startLine, startColumn,
                        GlslDiagnosticCodes.UnterminatedString, "字符串字面量未闭合。");
                }

                continue;
            }

            if (c == '{')
            {
                braces.Add((line, column));
                Step(text, ref i, ref line, ref column);
                continue;
            }

            if (c == '}')
            {
                if (braces.Count == 0)
                {
                    Add(DiagnosticSeverity.Error, line, column,
                        GlslDiagnosticCodes.UnexpectedCloseBrace, "多余的右大括号 }：没有对应的左大括号。");
                }
                else
                {
                    braces.RemoveAt(braces.Count - 1);
                }

                Step(text, ref i, ref line, ref column);
                continue;
            }

            if (IsIdentStart(c))
            {
                var tokenStart = i;
                var tokenLine = line;
                var tokenColumn = column;
                Step(text, ref i, ref line, ref column);
                while (i < length && IsIdentPart(text[i]))
                {
                    Step(text, ref i, ref line, ref column);
                }

                var token = text.AsSpan(tokenStart, i - tokenStart);
                var tokenEnd = i;

                if (isShadertoy && (token.SequenceEqual("mainImage") || token.SequenceEqual("mainSound")))
                {
                    if (IsPrecededByWord(text, tokenStart, "void") && NextNonSpace(text, tokenEnd) == '(')
                    {
                        var name = token.SequenceEqual("mainImage") ? "mainImage" : "mainSound";
                        var valid = TryValidateEntrySignature(text, tokenEnd, name, out var expected);
                        entries.Add(new EntryDefinition(name, tokenStart, tokenLine, tokenColumn, valid));
                        if (!valid)
                        {
                            Add(DiagnosticSeverity.Error, tokenLine, tokenColumn,
                                GlslDiagnosticCodes.InvalidEntrySignature,
                                name + " 签名不符合 ShaderToy 约定，应为 " + expected + "。");
                        }
                    }

                    continue;
                }

                if (isShadertoy && ShadertoyUniforms.TryGet(token, out _) && !IsDeclarationContext(text, tokenStart))
                {
                    var passKind = PassKindAt(passes, tokenStart);
                    if (!ShadertoyUniforms.IsAllowed(passKind, token))
                    {
                        Add(DiagnosticSeverity.Warning, tokenLine, tokenColumn,
                            GlslDiagnosticCodes.PassScopedBuiltinMisuse,
                            ShadertoyPassSlicer.DisplayName(passKind) + " Pass 不可使用 " + token.ToString()
                            + "（Sound 只提供 iTime、iTimeDelta、iSampleRate、iChannel0 到 iChannel3、iChannelResolution）。");
                    }
                }

                continue;
            }

            Step(text, ref i, ref line, ref column);
        }

        if (braces.Count > 0)
        {
            var deepest = braces[^1];
            var message = braces.Count == 1
                ? "大括号未闭合：缺少对应的 }。"
                : "大括号未闭合：还有 " + braces.Count + " 个 { 缺少对应的 }。";
            Add(DiagnosticSeverity.Error, deepest.Line, deepest.Column, GlslDiagnosticCodes.UnclosedBrace, message);
        }

        foreach (var open in preprocessorIfs)
        {
            Add(DiagnosticSeverity.Error, open.Line, open.Column,
                GlslDiagnosticCodes.UnterminatedPreprocessorIf, "条件编译块未闭合：缺少对应的 #endif。");
        }
    }

    private static void ValidateChannelDirective(
        ReadOnlySpan<char> word,
        string text,
        int restStart,
        int line,
        int column,
        string filePath,
        List<ShaderDiagnosticItem> items,
        string targetUri)
    {
        void Add(string message)
            => items.Add(new ShaderDiagnosticItem
            {
                Severity = DiagnosticSeverity.Error,
                Line = line,
                Column = column,
                Message = message,
                TargetUri = targetUri,
                Code = GlslDiagnosticCodes.InvalidChannelPath,
            });

        if (word.Length != 9 || word[8] is < '0' or > '3')
        {
            Add("无效的 #iChannel 指令：通道号必须是 0 到 3。");
            return;
        }

        var lineEnd = text.IndexOf('\n', restStart);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        var rest = text.AsSpan(restStart, lineEnd - restStart);
        var firstQuote = -1;
        var secondQuote = -1;
        for (var j = 0; j < rest.Length; j++)
        {
            if (rest[j] == '"')
            {
                if (firstQuote < 0)
                {
                    firstQuote = j;
                }
                else
                {
                    secondQuote = j;
                    break;
                }
            }
        }

        if (firstQuote < 0 || secondQuote <= firstQuote + 1)
        {
            Add("#iChannel" + word[8] + " 需要给出非空的引号路径。");
            return;
        }

        var path = rest[(firstQuote + 1)..secondQuote];
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || path.Equals("self", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            path = path[7..];
            if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
            {
                path = path[1..];
            }
        }

        string resolved;
        try
        {
            var local = path.ToString();
            if (!Path.IsPathRooted(local))
            {
                var directory = Path.GetDirectoryName(filePath);
                if (string.IsNullOrEmpty(directory))
                {
                    return;
                }

                local = Path.Combine(directory, local);
            }

            resolved = local;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Add("#iChannel" + word[8] + " 的路径无效：" + path.ToString());
            return;
        }

        if (!File.Exists(resolved))
        {
            Add("找不到 #iChannel" + word[8] + " 引用的文件：" + path.ToString());
        }
    }

    private static void ValidateEntryPresence(
        ShaderLabParseResult parse,
        List<EntryDefinition> entries,
        List<ShaderDiagnosticItem> items,
        string targetUri)
    {
        foreach (var snippet in parse.Passes)
        {
            if (snippet.Kind != ShaderBlockKind.GlslShadertoy)
            {
                continue;
            }

            string? expected = snippet.PassKind switch
            {
                ShadertoyPassKind.BufferA or ShadertoyPassKind.BufferB
                    or ShadertoyPassKind.BufferC or ShadertoyPassKind.BufferD
                    or ShadertoyPassKind.Image => "mainImage",
                ShadertoyPassKind.Sound => "mainSound",
                _ => null,
            };

            if (expected is null)
            {
                continue;
            }

            var found = false;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.Name == expected
                    && entry.Offset >= snippet.ContentStartOffset
                    && entry.Offset < snippet.ContentEndOffset)
                {
                    found = true;
                    break;
                }
            }

            if (found)
            {
                continue;
            }

            var signature = expected == "mainImage"
                ? "void mainImage(out vec4 fragColor, in vec2 fragCoord)"
                : "void mainSound(in vec2 fragCoord, out vec2 sample)";
            items.Add(new ShaderDiagnosticItem
            {
                Severity = DiagnosticSeverity.Error,
                Line = Math.Max(1, snippet.StartLineNumber),
                Column = 1,
                Message = ShadertoyPassSlicer.DisplayName(snippet.PassKind) + " Pass 缺少 "
                    + expected + " 函数定义，应为 " + signature + "。",
                TargetUri = targetUri,
                Code = GlslDiagnosticCodes.MissingEntryPoint,
            });
        }
    }

    private static ShadertoyPassKind PassKindAt(List<ShaderPassSnippet> passes, int offset)
    {
        for (var i = 0; i < passes.Count; i++)
        {
            var snippet = passes[i];
            if (offset >= snippet.ContentStartOffset && offset < snippet.ContentEndOffset)
            {
                return snippet.PassKind;
            }
        }

        return ShadertoyPassKind.None;
    }

    private static bool TryValidateEntrySignature(string text, int tokenEnd, string name, out string expected)
    {
        expected = name == "mainImage"
            ? "void mainImage(out vec4 fragColor, in vec2 fragCoord)"
            : "void mainSound(in vec2 fragCoord, out vec2 sample)";

        var p = tokenEnd;
        while (p < text.Length && char.IsWhiteSpace(text[p]))
        {
            p++;
        }

        if (p >= text.Length || text[p] != '(')
        {
            return false;
        }

        var open = p + 1;
        var depth = 1;
        var q = open;
        while (q < text.Length && depth > 0)
        {
            var ch = text[q];
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth == 0)
                {
                    break;
                }
            }

            q++;
        }

        if (depth != 0)
        {
            return false;
        }

        var parameters = text.AsSpan(open, q - open);
        var comma = -1;
        var nested = 0;
        for (var k = 0; k < parameters.Length; k++)
        {
            var ch = parameters[k];
            if (ch == '(' || ch == '[')
            {
                nested++;
            }
            else if (ch == ')' || ch == ']')
            {
                nested--;
            }
            else if (ch == ',' && nested == 0)
            {
                if (comma >= 0)
                {
                    return false;
                }

                comma = k;
            }
        }

        if (comma < 0)
        {
            return false;
        }

        var first = parameters[..comma];
        var second = parameters[(comma + 1)..];
        AnalyzeParameter(first, out var firstType, out var firstOut, out _);
        AnalyzeParameter(second, out var secondType, out var secondOut, out _);

        if (name == "mainImage")
        {
            return firstOut && firstType == "vec4" && !secondOut && secondType == "vec2";
        }

        return !firstOut && firstType == "vec2" && secondOut && secondType == "vec2";
    }

    private static void AnalyzeParameter(
        ReadOnlySpan<char> parameter,
        out string type,
        out bool hasOut,
        out bool hasIn)
    {
        type = string.Empty;
        hasOut = false;
        hasIn = false;
        var sawType = false;
        var i = 0;

        while (i < parameter.Length)
        {
            while (i < parameter.Length && char.IsWhiteSpace(parameter[i]))
            {
                i++;
            }

            if (i >= parameter.Length)
            {
                break;
            }

            var start = i;
            while (i < parameter.Length && !char.IsWhiteSpace(parameter[i]))
            {
                i++;
            }

            var word = parameter[start..i];
            if (!sawType)
            {
                if (word.SequenceEqual("out") || word.SequenceEqual("inout"))
                {
                    hasOut = true;
                    continue;
                }

                if (word.SequenceEqual("in"))
                {
                    hasIn = true;
                    continue;
                }

                if (word.SequenceEqual("const") || word.SequenceEqual("highp")
                    || word.SequenceEqual("mediump") || word.SequenceEqual("lowp")
                    || word.SequenceEqual("flat") || word.SequenceEqual("smooth")
                    || word.SequenceEqual("centroid") || word.SequenceEqual("sample"))
                {
                    continue;
                }

                type = word.ToString();
                sawType = true;
            }
        }
    }

    private static void Step(string text, ref int i, ref int line, ref int column)
    {
        if (text[i] == '\n')
        {
            line++;
            column = 1;
        }
        else
        {
            column++;
        }

        i++;
    }

    private static bool IsIdentStart(char c) => char.IsAsciiLetter(c) || c == '_';

    private static bool IsIdentPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static char NextNonSpace(string text, int index)
    {
        var i = index;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        return i < text.Length ? text[i] : '\0';
    }

    private static bool IsPrecededByWord(string text, int tokenStart, string word)
    {
        var p = tokenStart - 1;
        while (p >= 0 && char.IsWhiteSpace(text[p]))
        {
            p--;
        }

        var end = p + 1;
        while (p >= 0 && IsIdentPart(text[p]))
        {
            p--;
        }

        var start = p + 1;
        return end > start && text.AsSpan(start, end - start).SequenceEqual(word);
    }

    private static bool IsDeclarationContext(string text, int tokenStart)
    {
        var p = tokenStart - 1;
        while (p >= 0 && char.IsWhiteSpace(text[p]))
        {
            p--;
        }

        var end = p + 1;
        while (p >= 0 && IsIdentPart(text[p]))
        {
            p--;
        }

        var start = p + 1;
        if (end <= start)
        {
            return false;
        }

        var word = text.AsSpan(start, end - start);
        if (word.SequenceEqual("uniform") || word.SequenceEqual("const")
            || word.SequenceEqual("in") || word.SequenceEqual("out") || word.SequenceEqual("inout")
            || word.SequenceEqual("precision") || word.SequenceEqual("highp")
            || word.SequenceEqual("mediump") || word.SequenceEqual("lowp"))
        {
            return true;
        }

        return word.StartsWith("vec", StringComparison.Ordinal)
            || word.StartsWith("ivec", StringComparison.Ordinal)
            || word.StartsWith("uvec", StringComparison.Ordinal)
            || word.StartsWith("bvec", StringComparison.Ordinal)
            || word.StartsWith("dvec", StringComparison.Ordinal)
            || word.StartsWith("mat", StringComparison.Ordinal)
            || word.StartsWith("sampler", StringComparison.Ordinal)
            || word.SequenceEqual("float") || word.SequenceEqual("int")
            || word.SequenceEqual("uint") || word.SequenceEqual("bool") || word.SequenceEqual("double");
    }
}
