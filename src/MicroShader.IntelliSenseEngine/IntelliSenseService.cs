using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using MicroShader.Domain;
using MicroShader.ShaderLab;

namespace MicroShader.IntelliSenseEngine;

/// <summary>
/// IntelliSense 服务：把补全/悬停请求变成写进 LSP 响应 writer 的 JSON。
/// </summary>
/// <remarks>
/// "零 DTO、零反射序列化"（ADR-026）：结果直接写进调用方给的 "Utf8JsonWriter"，
/// 因此 Native AOT 下不存在「缺序列化元数据」的失败模式。
/// "isIncomplete 取 false 的理由"（详设 v2.0 第 2 条）：该条要求
/// 「一旦返回 isIncomplete:true，就必须配套按前缀过滤的重入分支，否则会退化成每次按键返回全量的往返风暴」。
/// 本服务候选集很小（内建约 90 条 + 本文件符号数十条），因此直接返回
/// "完整候选集 + isIncomplete:false"，由客户端本地过滤。若候选集将来涨到上千条，
/// 必须改为服务端前缀过滤 + isIncomplete:true 并补重入分支。
/// "降级路径"（详设 v2.0 第 10 条）：逆向作用域推导是 AST-less 启发式。
/// 变量或类型定义在 include 头文件里时本服务看不到，此时返回 "false"（→ 协议层写 null）
/// 而不是猜 —— 宁可没有候选，也不给错误候选。
/// "无结果路径零分配"：先计数，命中 0 条直接返回；只有真的要产出候选时才写 JSON。
/// </remarks>
public sealed class IntelliSenseService
{
    // LSP CompletionItemKind
    private const int KindMethod = 2;
    private const int KindFunction = 3;
    private const int KindField = 5;
    private const int KindVariable = 6;
    private const int KindKeyword = 14;
    private const int KindEnumMember = 20;
    private const int KindStruct = 22;
    private const int KindConstant = 21;

    private readonly IntelliSenseOptions _options;
    private readonly ShaderLabParseResult _parseResult = new();
    private readonly ShaderLabStateMachine _machine = new();
    private readonly List<BlockSpan> _blockBuffer = [];
    private readonly List<HlslDocumentIndex> _indexBuffer = [];
    private readonly HlslBlockIndexCache _blockIndexCache;
    private readonly List<string> _nameBuffer = [];

    /// <summary>本次请求要给出的宏候选（本文件 + include 闭包，已去重排序前）。</summary>
    private readonly List<string> _macroNames = [];

    /// <summary>宏名去重（同一个宏可能在本文件与多个头文件里都出现）。</summary>
    private readonly HashSet<string> _macroSeen = new(StringComparer.Ordinal);

    /// 本次请求是否处于 ShaderGraph 的隐式上下文（缓存里已经预热出预置头的类型）。
    /// 只影响「语言内建的宏条目要不要让位给现场解析的同名宏」，不改变其他候选。
    private bool _preludeActive;

    /// <summary>本次请求的「推导候选」：闭包函数/结构体、纹理 _ST/_TexelSize、宏实参特有名单。</summary>
    private readonly List<DerivedSymbol> _derivedSymbols = [];

    /// <summary>推导候选去重（同名符号出现在多个头文件、或多个推导来源撞名时靠它挡）。</summary>
    private readonly HashSet<string> _derivedSeen = new(StringComparer.Ordinal);

    /// <summary>签名帮助的临时缓冲：签名数量通常个位数，按请求复用避免每次分配。</summary>
    private readonly List<SignatureInfo> _signatureBuffer = [];

    /// <summary>上次 Parse 的全文哈希与文本长度——命中则跳过 ShaderLabStateMachine.Parse。</summary>
    /// <remarks>
    /// "为什么有效"：用户打字时每次 didChange 都把整份文档送进来，但绝大多数编辑只改了一个块，
    /// ShaderLab 状态机的全文行扫描（O(文档行数)）是重复劳动。按全文哈希缓存结果，
    /// 文本不变时（hover 后紧接补全、Ctrl+Space 连按）直接跳过 Parse。
    /// 文本变了时必须重 Parse（块的偏移/数量可能变），但块内容缓存（R6）会挡住未变块的重建。
    /// </remarks>
    private long _parsedTextHash;
    private int _parsedTextLength = -1;    /// <summary>上次 Parse 使用的物理路径（同文本换文档时也要重判方言）。</summary>
    private string? _parsedPath;    /// <summary>当前文档解析出的 GLSL 方言；ShaderLab/HLSL 文档为 None。</summary>
    private GlslDialect _documentDialect;

    /// <summary>上次 Parse 时那份文本的字符串实例，用于免哈希的内容同一性判定。</summary>
    /// <remarks>
    /// 字符串不可变，所以「同一实例」蕴含「同一内容」。同一个文档版本上的连续请求
    /// （补全去抖连发、光标移动后重问）因此完全跳过整篇哈希。
    /// 只持有一个引用：文档全文本来就驻留在会话快照里，这里不新增内容副本。
    /// </remarks>
    private string? _parsedText;

    /// <summary>
    /// 上次「块索引实例序列 → 合并结果」的记忆。命中即可跳过逐块合并。
    /// 由于单块索引是按内容缓存的，实例引用相等等价于内容与顺序都未变 —— 精确，不会误命中。
    /// </summary>
    private HlslDocumentIndex[] _memoBlocks = [];
    private HlslDocumentIndex? _memoMerged;

    /// 上一次 DXC 探测对应的文本哈希与长度。调用方保证先对同一文本执行过 EnsureParsed，
    /// 这里直接复用它的哈希做结果缓存，避免同一份文本被反复扫全文。
    private bool _dxcKnown;
    private long _dxcTextHash;
    private int _dxcTextLength = -1;
    private bool _dxcValue;

    /// 属性档位的排序前缀，下标与 AttributeRank 的整数值一一对应。
    private static readonly string[] AttributeRankPrefixes = ["0_", "1_", "2_"];

    /// <summary>include 链符号能力；"null" = 不启用（默认，行为与注入前完全一致）。</summary>
    private readonly IncludeSymbolProvider? _includeSymbols;

    /// <summary>ShaderLab 标签语义表；"null" = 不启用标签值补全（默认，行为与注入前完全一致）。</summary>
    /// <remarks>
    /// 表早已由 "ShaderTagSchemaBuilder" 在启动时建好，此前只喂诊断（SL0103）。
    /// 注入此处后，标签值补全（"Tags { "LightMode" = "…" }" 里敲值）才接上同一份权威数据。
    /// </remarks>
    private readonly ShaderTagSchema? _tagSchema;

    /// <summary>按文档解析标签表（多工程窗口用）；为 null 时一律用 <see cref="_tagSchema"/>。</summary>
    private readonly Func<string, ShaderTagSchema>? _tagSchemaFor;

    public IntelliSenseService(
        IntelliSenseOptions? options = null,
        IncludeSymbolProvider? includeSymbols = null,
        HlslBlockIndexCache? blockIndexCache = null,
        ShaderTagSchema? tagSchema = null,
        Func<string, ShaderTagSchema>? tagSchemaFor = null)
    {
        _options = options ?? new IntelliSenseOptions();
        _includeSymbols = includeSymbols;
        _blockIndexCache = blockIndexCache ?? new HlslBlockIndexCache();
        _tagSchema = tagSchema;
        _tagSchemaFor = tagSchemaFor;
    }

    /// <summary>本文件该用哪张标签表：宿主给了「按文档解析」的委托就用它，否则用构造时注入的那张。</summary>
    private ShaderTagSchema? ResolveTagSchema(string? documentPhysicalPath)
        => _tagSchemaFor is { } provider && !string.IsNullOrEmpty(documentPhysicalPath)
            ? provider(documentPhysicalPath)
            : _tagSchema;

    /// <summary>当前请求对应的文档物理路径（拿不到则退回伪文档路径）。</summary>
    private string DocumentPathOf(PositionRequest request)
    {
        var provider = _includeSymbols?.PathFromUri;
        if (provider is null)
        {
            return _options.DocumentPath;
        }

        var uri = request.Uri;
        if (string.Equals(uri, _lastPathUri, StringComparison.Ordinal))
        {
            return _lastPathValue ?? _options.DocumentPath;
        }

        var value = provider(uri);
        _lastPathUri = uri;
        _lastPathValue = value;
        return value;
    }

    /// <summary>最近一次 URI → 物理路径的单槽备忘（同一文档连发请求时零分配）。</summary>
    private string? _lastPathUri;
    private string? _lastPathValue;

    private bool IsGlslDocument => _documentDialect != GlslDialect.None;

    private bool IsShadertoyDocument => _documentDialect == GlslDialect.Shadertoy;

    private ShadertoyPassKind PassKindAtCursor(int cursorOffset)
    {
        for (var i = 0; i < _parseResult.Passes.Count; i++)
        {
            var snippet = _parseResult.Passes[i];
            if (cursorOffset >= snippet.ContentStartOffset && cursorOffset < snippet.ContentEndOffset)
            {
                return snippet.PassKind;
            }
        }

        return _parseResult.Passes.Count > 0 ? _parseResult.Passes[^1].PassKind : ShadertoyPassKind.None;
    }

    /// <summary>"textDocument/completion" 的实现。</summary>
    public bool ProvideCompletions(PositionRequest request, Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        // ShaderLab 标签值补全（"Tags { "LightMode" = "Uni" }" 里敲值）：必须先于通用触发判定，
        // 因为标签值天生住在字符串字面量里，TriggerContext.InCommentOrString 会一律判 None。
        // 表未注入时整条路径关闭（null → 跳过），行为与注入前逐字节一致。
        var documentPath = DocumentPathOf(request);
        if (ResolveTagSchema(documentPath) is not null && TryProvideTagCompletions(request, documentPath, writer))
        {
            return true;
        }

        // "#pragma vertex/fragment/kernel " 后的函数名：这位置的候选只能是本文件已定义的函数，
        // 而 TriggerContext 在这里必然返回 None（前缀为空或含 '#'），所以必须先于触发判定。
        if (TryProvidePragmaEntryCompletions(request, writer))
        {
            return true;
        }

        // ShaderLab 渲染状态命令与枚举值（ZTest Always / ZWrite Off / Cull Off 等）：
        // 值写在命令后的空白处，TriggerContext 在前缀为空时返回 None，所以必须在这里接住。
        if (TryProvideShaderLabCompletions(request, writer))
        {
            return true;
        }

        var trigger = TriggerContext.Detect(request.Text, request.Line, request.Character);
        if (trigger.Kind == TriggerKind.None)
        {
            return false;
        }

        if (trigger.Kind == TriggerKind.MemberAccess)
        {
            return ProvideMemberCompletions(request, trigger, writer);
        }

        if (trigger.Kind == TriggerKind.Attribute)
        {
            return ProvideAttributeCompletions(request, trigger, writer);
        }

        return ProvidePrefixCompletions(request, trigger, writer);
    }

    /// <summary>
    /// ShaderLab 渲染状态命令与枚举值补全（ZTest Always / ZWrite Off / Cull Off 等）。
    /// </summary>
    /// <remarks>
    /// 只在 ShaderLab 的 SubShader / Pass / Stencil 块内生效；HLSL 程序块交给通用补全，
    /// 纯 HLSL 文件整篇都走通用补全。命令后敲空格或继续敲值时给出该命令的合法值，
    /// 这样 ZTest 之后能直接选 Always / LEqual，而不必手背枚举名。
    /// 返回 false 表示「不是 ShaderLab 渲染状态位置」，交回后续补全路径。
    /// </remarks>
    private bool TryProvideShaderLabCompletions(PositionRequest request, Utf8JsonWriter writer)
    {
        var text = request.Text;
        if (text is null || request.Line < 0 || request.Character < 0)
        {
            return false;
        }

        var lineStart = LineStart(text, request.Line, out var lineEnd);
        var cursor = Math.Min(lineEnd, lineStart + request.Character);

        // 当前正在输入的标识符前缀。
        var prefixStart = cursor;
        while (prefixStart > lineStart && IsIdentifierChar(text[prefixStart - 1]))
        {
            prefixStart--;
        }

        var prefix = text.AsSpan(prefixStart, cursor - prefixStart);

        // 先只读当前行做廉价判断。空格已是全局 trigger；若一上来就 InCommentOrString +
        // IsInHlslProgram，每次普通空格都要扫全文甚至 EnsureParsed。HLSL 普通语句的
        // 首词几乎不可能命中渲染状态命令名，因此此预检能把绝大多数空格挡在全文扫描之前。
        // 同一行有 "Pass { ZTest " / "Stencil { Comp " 时，'{' 之后的词才是命令，遇 '{' / ';' / '}' 重置。
        // 只记录 token 的区间（栈上最多 8 个）：常见 HLSL/GLSL 行在预检阶段就返回，
        // 不再为每个词 ToString 分配字符串与 List。
        Span<(int Start, int Length)> tokens = stackalloc (int, int)[8];
        var tokenCount = 0;
        var scan = lineStart;
        while (scan < prefixStart)
        {
            while (scan < prefixStart && (char.IsWhiteSpace(text[scan]) || text[scan] == ','))
            {
                scan++;
            }

            if (scan >= prefixStart)
            {
                break;
            }

            if (text[scan] == '/' && scan + 1 < prefixStart && text[scan + 1] == '*')
            {
                var close = text.IndexOf("*/", scan + 2, StringComparison.Ordinal);
                if (close < 0 || close + 2 > prefixStart)
                {
                    return false;
                }

                scan = close + 2;
                continue;
            }

            if (text[scan] == '/' && scan + 1 < prefixStart && text[scan + 1] == '/')
            {
                break;
            }

            if (text[scan] is '{' or ';' or '}')
            {
                tokenCount = 0;
                scan++;
                continue;
            }

            var tokenStart = scan;
            while (scan < prefixStart && !char.IsWhiteSpace(text[scan]) && text[scan] != ','
                && text[scan] is not ('{' or ';' or '}'))
            {
                scan++;
            }

            var token = text.AsSpan(tokenStart, scan - tokenStart);
            if (!IsWordToken(token))
            {
                return false;
            }

            if (tokenCount >= tokens.Length)
            {
                return false;
            }

            tokens[tokenCount++] = (tokenStart, scan - tokenStart);
        }

        if (tokenCount == 0)
        {
            if (!ShaderLabBuiltins.CouldBeCommand(prefix))
            {
                return false;
            }
        }
        else if (!ShaderLabBuiltins.IsKnownCommand(TokenAt(text, tokens[0])))
        {
            return false;
        }

        if (cursor < lineStart || TriggerContext.InCommentOrString(text, cursor))
        {
            return false;
        }

        // 纯 HLSL 文件与着色器程序块内不走 ShaderLab 命令表。
        if (IsInHlslProgram(text, cursor))
        {
            return false;
        }

        var enclosing = EnclosingBlockKeyword(text, cursor);
        if (enclosing is null)
        {
            return false;
        }

        var isStencil = string.Equals(enclosing, "Stencil", StringComparison.OrdinalIgnoreCase);
        if (!isStencil
            && !string.Equals(enclosing, "SubShader", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(enclosing, "Pass", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 情况一：行首尚无命令，只输入了命令前缀（如 ZT）。不允许空前缀，避免空格触发
        // 时在每一处空白都弹整张命令表；显式 Ctrl+Space 时可配合首个字母使用。
        if (tokenCount == 0)
        {
            if (prefix.Length == 0)
            {
                return false;
            }

            var commands = ShaderLabBuiltins.CommandsFor(enclosing);
            var commandMatches = 0;
            foreach (var command in commands)
            {
                if (MatchesSpan(command.Name.AsSpan(), prefix))
                {
                    commandMatches++;
                }
            }

            if (commandMatches == 0)
            {
                return false;
            }

            writer.WriteStartObject();
            writer.WriteBoolean("isIncomplete", false);
            writer.WritePropertyName("items");
            writer.WriteStartArray();
            foreach (var command in commands)
            {
                if (!MatchesSpan(command.Name.AsSpan(), prefix))
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("label", command.Name);
                writer.WriteNumber("kind", KindKeyword);
                writer.WriteString("detail", command.Signature);
                writer.WriteString("documentation", command.Description);
                writer.WriteString("insertText", command.InsertText);
                writer.WriteString("sortText", "0_" + command.Name);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            return true;
        }

        // 情况二：命令已写完，当前在值位置（含刚敲完命令后的空格、或值的前缀）。
        var found = ShaderLabBuiltins.Find(enclosing, TokenAt(text, tokens[0]));
        if (found is null)
        {
            return false;
        }

        if (string.Equals(found.Name, "Blend", StringComparison.OrdinalIgnoreCase))
        {
            return TryProvideBlendValueCompletions(found, text, tokens[..tokenCount], prefix, writer);
        }

        if (!ShaderLabBuiltins.AllowsValues(found))
        {
            return false;
        }

        var valueCount = tokenCount - 1;
        var maxValues = found.MaxValues;

        if (valueCount >= maxValues)
        {
            return false;
        }

        for (var i = 1; i < tokenCount; i++)
        {
            if (!ContainsValue(found.Values, TokenAt(text, tokens[i])))
            {
                return false;
            }
        }

        return WriteValueCompletions(found, prefix, skipOff: false, writer);
    }

    /// <summary>Blend 有可选的 render-target 数字前缀、独立的 Off 状态与 2/4 个因子，不能共用一张扁平表验证。</summary>
    private static bool TryProvideBlendValueCompletions(
        ShaderLabCommand found,
        string text,
        ReadOnlySpan<(int Start, int Length)> tokens,
        ReadOnlySpan<char> prefix,
        Utf8JsonWriter writer)
    {
        var index = 1;
        if (index < tokens.Length && IsAllDigits(TokenAt(text, tokens[index])))
        {
            index++;   // 可选 render-target 编号
        }

        var factorCount = 0;
        if (index < tokens.Length)
        {
            if (TokenAt(text, tokens[index]).Equals("Off", StringComparison.OrdinalIgnoreCase))
            {
                return false;   // Blend Off / Blend 1 Off 已是完整写法，后面不能再接因子
            }

            for (; index < tokens.Length; index++)
            {
                var token = TokenAt(text, tokens[index]);
                if (!ContainsValue(found.Values, token)
                    || token.Equals("Off", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                factorCount++;
                if (factorCount > 4)
                {
                    return false;
                }
            }
        }

        if (factorCount >= 4)
        {
            return false;
        }

        return WriteValueCompletions(found, prefix, skipOff: factorCount > 0, writer);
    }

    private static bool WriteValueCompletions(
        ShaderLabCommand found, ReadOnlySpan<char> prefix, bool skipOff, Utf8JsonWriter writer)
    {
        var valueMatches = 0;
        foreach (var value in found.Values)
        {
            if (skipOff && string.Equals(value.Name, "Off", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (MatchesSpan(value.Name.AsSpan(), prefix))
            {
                valueMatches++;
            }
        }

        if (valueMatches == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();
        for (var i = 0; i < found.Values.Length; i++)
        {
            var value = found.Values[i];
            if ((skipOff && string.Equals(value.Name, "Off", StringComparison.OrdinalIgnoreCase))
                || !MatchesSpan(value.Name.AsSpan(), prefix))
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("label", value.Name);
            writer.WriteNumber("kind", KindEnumMember);
            writer.WriteString("detail", found.Name + " " + value.Name);
            writer.WriteString("documentation", value.Description);
            var suffix = i < 9 ? "0" + (i + 1) : (i + 1).ToString();
            writer.WriteString("sortText", suffix + "_" + value.Name);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    private static bool IsAllDigits(ReadOnlySpan<char> token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        foreach (var c in token)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static ReadOnlySpan<char> TokenAt(string text, (int Start, int Length) range)
        => text.AsSpan(range.Start, range.Length);

    private static bool ContainsValue(ShaderLabValue[] values, ReadOnlySpan<char> candidate)
    {
        foreach (var value in values)
        {
            if (value.Name.AsSpan().Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWordToken(ReadOnlySpan<char> token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        foreach (var c in token)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 取光标处最内层花括号块的引导词（SubShader / Pass / Stencil / Properties / Tags 等）。
    /// </summary>
    /// <remarks>
    /// 跳过注释与字符串；花括号来自 ShaderLab 结构，不参与 HLSL 程序块（那类位置已提前排除）。
    /// 取不到或位于顶层时返回 null。
    /// </remarks>
    private static string? EnclosingBlockKeyword(string text, int cursor)
    {
        var limit = Math.Min(cursor, text.Length);
        var stack = new List<string>(8);
        // 记住最近一个有效标识符，而不是遇到 '{' 再向原文倒扫单词：
        // "Pass // why\n {" / "Stencil /* c */ { " 里的注释会让倒扫拾到注释词。
        var lastWord = string.Empty;
        var i = 0;
        while (i < limit)
        {
            var c = text[i];

            if (c == '/' && i + 1 < limit && text[i + 1] == '/')
            {
                var nl = text.IndexOf('\n', i);
                if (nl < 0 || nl >= limit)
                {
                    break;
                }

                i = nl + 1;
                continue;
            }

            if (c == '/' && i + 1 < limit && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0 || close + 2 > limit)
                {
                    break;
                }

                i = close + 2;
                continue;
            }

            if (c == '"')
            {
                i++;
                while (i < limit)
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

                    i++;
                }

                continue;
            }

            if (c == '{')
            {
                stack.Add(lastWord);
                lastWord = string.Empty;
                i++;
                continue;
            }

            if (c == '}')
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                lastWord = string.Empty;
                i++;
                continue;
            }

            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                var start = i;
                i++;
                while (i < limit && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                lastWord = text[start..i];
                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                lastWord = string.Empty;
            }

            i++;
        }

        return stack.Count > 0 && stack[^1].Length > 0 ? stack[^1] : null;
    }

    /// <summary>
    /// "#pragma vertex/fragment/kernel <fn>" 后的入口函数名补全。
    /// </summary>
    /// <remarks>
    /// "为什么要单独一条路径"：TriggerContext 判定的是「标识符前缀」，而 pragma 行的光标位置
    /// 要么在空白后（前缀为空 → None），要么左侧含 '#'；两者都拿不到候选。而 #pragma kernel
    /// 后面能写的只有本文件已定义的函数，候选集极小且确定 —— 这正是补全最该发力的位置。
    /// "为什么只认三个指令"：vertex / fragment / kernel 是 Unity 的入口点声明；
    /// 其余 pragma（target、multi_compile 等）的实参不是函数名，不适用。
    /// "为什么先于 TriggerContext"：本方法自己做了行首到光标的严格形态校验，
    /// 不依赖 TriggerContext 的注释/字符串判定。
    /// </remarks>
    private bool TryProvidePragmaEntryCompletions(PositionRequest request, Utf8JsonWriter writer)
    {
        var text = request.Text;
        if (text is null || request.Line < 0 || request.Character < 0)
        {
            return false;
        }

        var lineStart = 0;
        var currentLine = 0;
        while (currentLine < request.Line)
        {
            var nl = text.IndexOf('\n', lineStart);
            if (nl < 0)
            {
                return false;
            }

            lineStart = nl + 1;
            currentLine++;
        }

        var lineEnd = text.IndexOf('\n', lineStart);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        var cursor = Math.Min(lineEnd, lineStart + request.Character);
        while (cursor > lineStart && text[cursor - 1] == '\r')
        {
            cursor--;
        }

        var i = SkipSpaces(text, lineStart, cursor);
        if (i >= cursor || text[i] != '#')
        {
            return false;
        }

        i = SkipSpaces(text, i + 1, cursor);
        var wordStart = i;
        while (i < cursor && IsIdentifierChar(text[i]))
        {
            i++;
        }

        if (!text.AsSpan(wordStart, i - wordStart).SequenceEqual("pragma"))
        {
            return false;
        }

        i = SkipSpaces(text, i, cursor);
        var directiveStart = i;
        while (i < cursor && IsIdentifierChar(text[i]))
        {
            i++;
        }

        var directive = text.AsSpan(directiveStart, i - directiveStart);
        if (!directive.SequenceEqual("vertex") && !directive.SequenceEqual("fragment") && !directive.SequenceEqual("kernel"))
        {
            return false;
        }

        i = SkipSpaces(text, i, cursor);
        var prefixStart = i;
        while (i < cursor && IsIdentifierChar(text[i]))
        {
            i++;
        }

        if (i != cursor)
        {
            return false;   // 前缀之后还有别的字符：不是「正在输入入口名」的位置
        }

        var prefix = text[prefixStart..cursor];

        var index = BuildIndex(text, DocumentPathOf(request));
        var names = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in index.Declarations)
        {
            if (!Matches(pair.Key, prefix))
            {
                continue;
            }

            var isFunction = false;
            foreach (var decl in pair.Value)
            {
                if (decl.Kind == HlslDeclKind.Function)
                {
                    isFunction = true;
                    break;
                }
            }

            if (isFunction && seen.Add(pair.Key))
            {
                names.Add(pair.Key);
            }
        }

        if (names.Count == 0)
        {
            return false;
        }

        names.Sort(StringComparer.Ordinal);

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();
        foreach (var name in names)
        {
            writer.WriteStartObject();
            writer.WriteString("label", name);
            writer.WriteNumber("kind", KindFunction);
            writer.WriteString("detail", "本文件函数（#pragma " + directive.ToString() + " 入口）");
            writer.WriteString("sortText", "0_" + name);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    private static int SkipSpaces(string text, int i, int limit)
    {
        while (i < limit && (text[i] == ' ' || text[i] == '\t'))
        {
            i++;
        }

        return i;
    }

    /// <summary>成员补全："base." → 本文件结构体的字段，或内建向量/矩阵的分量。</summary>
    /// <remarks>
    /// "R7（2026-09-26）"：此前只查结构体表，"float4 slope;" 的 "slope." 直接降级为空 ——
    /// 而分量摆弄（"slope.r" / "pivot.xz" / "i.color.rgb"）恰恰是 shader 里最高频的成员访问。
    /// 现在结构体未命中时再试内建向量/矩阵，仍未命中才降级。
    /// </remarks>
    private bool ProvideMemberCompletions(PositionRequest request, TriggerContext trigger, Utf8JsonWriter writer)
    {
        var index = BuildIndex(request.Text, DocumentPathOf(request));

        // 基变量的类型来源：① 本文件声明 ② 引擎内置 uniform 表。
        // ② 是真实语料验收暴露的缺口：_Time / _WorldSpaceCameraPos / unity_ObjectToWorld
        // 这类变量既不在本文件、也不在任何 include 链里（引擎注入），只能靠内置表。
        // 嵌套链优先（"v.posOS." → v 的类型 → posOS 字段类型）；链解析失败再退回旧的单级判定，
        // 保证旧行为（字段名也登记在声明表里）不回退。
        if (trigger.MemberChain.Length > 1
            && TryResolveChainType(request, index, trigger.MemberChain, trigger.CursorOffset, out var chainType))
        {
            return WriteTypeMembers(request, index, chainType, trigger.Prefix, writer);
        }

        // 基变量的类型来源：① 作用域感知的本文件声明（同名形参按光标所在块选）
        // ② 扁平表兜底（HLSLINCLUDE 全局量跨块可见）③ 引擎内置 uniform 表。
        // ② 是真实语料验收暴露的缺口：_Time / _WorldSpaceCameraPos / unity_ObjectToWorld
        // 这类变量既不在本文件、也不在任何 include 链里（引擎注入），只能靠内置表。
        string? resolvedType = null;
        if (!index.TryResolveVariableType(trigger.MemberBase, trigger.CursorOffset, out resolvedType)
            && !index.VariablesToType.TryGetValue(trigger.MemberBase, out resolvedType)
            && !HlslBuiltinUniforms.TryGetType(trigger.MemberBase, out resolvedType))
        {
            if (!IsShadertoyDocument || !ShadertoyUniforms.TryGet(trigger.MemberBase, out var shadertoyUniform))
            {
                return false;   // 既不在本文件，也不是引擎或 ShaderToy 内置 uniform → 降级
            }

            resolvedType = shadertoyUniform.Type;
        }

        return WriteTypeMembers(request, index, resolvedType!, trigger.Prefix, writer);
    }

    /// <summary>按类型名写成员候选：本文件结构体 → 现场包缓存 → 同步兜底 → 内建向量族。</summary>
    private bool WriteTypeMembers(PositionRequest request, HlslDocumentIndex index, string typeName, string prefix, Utf8JsonWriter writer)
    {
        if (TryFindStruct(request, index, typeName, out var structDecl)
            && WriteStructMembers(structDecl, prefix, writer))
        {
            return true;
        }

        // 结构体与现场包都没有时，只有内建向量族还能给候选。
        return WriteBuiltinMembers(typeName, prefix, writer);
    }

    /// <summary>结构体查找的三个来源，顺序与成本递增一致。</summary>
    private bool TryFindStruct(PositionRequest request, HlslDocumentIndex index, string typeName, out HlslStruct found)
    {
        if (index.Structs.TryGetValue(typeName, out found!))
        {
            return true;
        }

        // ① 后台预热好的现场包符号（只读缓存，不碰磁盘）
        if (_includeSymbols is not null && _includeSymbols.Cache.TryGet(request.Uri, typeName, out found!))
        {
            return true;
        }

        // ② B 兜底：同步扫有限个直连 include 再试一次（仅当宿主给了文件源）
        return _includeSymbols?.Files is not null
            && _includeSymbols.Options.SyncFallbackFiles > 0
            && TrySyncIncludeFallback(request, typeName, out found);
    }

    /// <summary>沿点号链逐级推导类型："v.posOS" → typeof(v) 的 posOS 字段类型。</summary>
    /// <remarks>链深上限 8，防病态输入；任一级解析不到即返回 false（交给单级旧逻辑）。</remarks>
    private bool TryResolveChainType(
        PositionRequest request,
        HlslDocumentIndex index,
        string[] chain,
        int position,
        out string typeName)
    {
        typeName = string.Empty;
        if (chain.Length > 8)
        {
            return false;
        }

        // 链首同样走作用域感知解析：URP 的 "IN.positionWS" 里 IN 是 Pass 内形参，
        // 不同 Pass 同名形参的字段集不同，扁平表会解析到别的 Pass 的那一个。
        if (!index.TryResolveVariableType(chain[0], position, out var current)
            && !index.VariablesToType.TryGetValue(chain[0], out current)
            && !HlslBuiltinUniforms.TryGetType(chain[0], out current))
        {
            return false;
        }

        for (var i = 1; i < chain.Length; i++)
        {
            if (!TryFindStruct(request, index, current!, out var decl))
            {
                return false;
            }

            string? next = null;
            foreach (var field in decl.Fields)
            {
                if (string.Equals(field.Name, chain[i], StringComparison.Ordinal))
                {
                    next = field.Type;
                    break;
                }
            }

            if (next is null)
            {
                return false;
            }

            current = next;
        }

        typeName = current!;
        return true;
    }

    /// <summary>
    /// B 兜底：同步扫描"有限个"「当前块的直连 include」，命中即返回。
    /// </summary>
    /// <remarks>
    /// 存在的理由：预热是离线的，文档打开后用户可能刚敲下一个新的 "#include"，
    /// 在防抖分析把它送进预热队列之前，缓存里没有它。这里同步补一个文件（默认上限 2 个），
    /// 代价是几十微秒到几毫秒，仍在 5 ms 配额的量级内；扫到的文件同时写回缓存，后续请求不必再扫。
    /// </remarks>
    private bool TrySyncIncludeFallback(PositionRequest request, string typeName, out HlslStruct found)
    {
        found = null!;

        var provider = _includeSymbols!;
        var files = provider.Files!;
        var budget = provider.Options.SyncFallbackFiles;
        var scanned = 0;

        // 虚拟路径要按「本文件所属工程」解析：宿主注入的 URI→路径换算给出真实文档路径，
        // 拿不到时退回伪路径（退化为按主工程解析，即修复前的行为）。
        var documentPath = DocumentPathOf(request);

        foreach (var target in EnumerateIncludes())
        {
            if (scanned >= budget)
            {
                break;
            }

            if (!files.TryResolve(documentPath, target, out var physical)
                && !files.TryResolveRelative(documentPath, target, out physical))
            {
                continue;
            }

            scanned++;
            var stamp = files.GetStamp(physical);

            if (!provider.Cache.TryGetFile(physical, stamp, out var structs))
            {
                if (!files.TryRead(physical, out var text))
                {
                    continue;
                }

                var built = HlslDocumentIndex.Build(text.AsSpan(), _blockIndexCache.Interner);
                structs = new Dictionary<string, HlslStruct>(StringComparer.Ordinal);
                foreach (var pair in built.Structs)
                {
                    structs[pair.Key] = pair.Value;
                }

                provider.Cache.PutFile(physical, stamp, structs);
            }

            if (structs.TryGetValue(typeName, out var hit))
            {
                found = hit;
                return true;
            }
        }

        return false;
    }

    /// <summary>枚举当前文档所有程序块（含共享块）的 include 目标。</summary>
    private IEnumerable<string> EnumerateIncludes()
    {
        foreach (var snippet in _parseResult.Passes)
        {
            foreach (var include in snippet.Includes)
            {
                yield return include.Path;
            }
        }

        foreach (var snippet in _parseResult.SharedSnippets)
        {
            foreach (var include in snippet.Includes)
            {
                yield return include.Path;
            }
        }
    }

    /// <summary>写出结构体字段与方法候选。</summary>
    /// <remarks>
    /// 字段排在方法前面（sortText 0_ 与 1_）：成员访问里字段更常用，而方法名往往
    /// 和字段名共享前缀（UnityTexture2D 的 tex 与 Sample 都算成员）。
    /// 方法的 detail 用完整签名 —— 用户按点号要的就是参数顺序，只给名字等于没回答。
    /// </remarks>
    private static bool WriteStructMembers(HlslStruct structDecl, string prefix, Utf8JsonWriter writer)
    {
        var matched = 0;
        foreach (var field in structDecl.Fields)
        {
            if (Matches(field.Name, prefix))
            {
                matched++;
            }
        }

        foreach (var method in structDecl.Methods)
        {
            if (Matches(method.Name, prefix))
            {
                matched++;
            }
        }

        if (matched == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();

        foreach (var field in structDecl.Fields)
        {
            if (!Matches(field.Name, prefix))
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("label", field.Name);
            writer.WriteNumber("kind", KindField);
            writer.WriteString("detail", field.Type);
            writer.WriteString("sortText", "0_" + field.Name);
            writer.WriteEndObject();
        }

        foreach (var method in structDecl.Methods)
        {
            if (!Matches(method.Name, prefix))
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("label", method.Name);
            writer.WriteNumber("kind", KindMethod);
            writer.WriteString(
                "detail",
                method.ReturnType + " " + method.Name + "(" + method.Parameters + ")");
            writer.WriteString("sortText", "1_" + method.Name);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    /// <summary>
    /// 写出内建标量/向量/矩阵的分量候选；类型不是内建向量族时返回 false（继续走降级）。
    /// </summary>
    /// <remarks>
    /// 向量给 swizzle（"r/g/b/a" + "x/y/z/w" + 高频组合），矩阵给 "_mRC" 分量
    /// （DXC 与 Unity 的通用写法，如 "UNITY_MATRIX_M._m00"）。
    /// 矩阵名用栈上缓冲拼出，两次扫描（先计数后写出）保持「无结果路径零分配」与「结果集小才写 JSON」两条既有约束。
    /// </remarks>
    private static bool WriteBuiltinMembers(string typeName, string prefix, Utf8JsonWriter writer)
    {
        if (!HlslTypes.TryParseShape(typeName, out var scalar, out var rows, out var cols))
        {
            return false;
        }

        if (cols > 1)
        {
            return WriteMatrixMembers(scalar, rows, cols, prefix, writer);
        }

        var swizzles = HlslSwizzles.ForArity(rows);

        var matched = 0;
        foreach (var name in swizzles)
        {
            if (MatchesSpan(name, prefix))
            {
                matched++;
            }
        }

        if (matched == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();

        foreach (var name in swizzles)
        {
            if (!MatchesSpan(name, prefix))
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("label", name);
            writer.WriteNumber("kind", KindField);
            WriteScalarDetail(writer, scalar, name.Length);
            WriteSortText(writer, "0_", name);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    /// <summary>矩阵分量："_mRC"，按行列展开（如 "float4x4" → "_m00".."_m33"）。</summary>
    private static bool WriteMatrixMembers(string scalar, int rows, int cols, string prefix, Utf8JsonWriter writer)
    {
        Span<char> member = stackalloc char[4];
        member[0] = '_';
        member[1] = 'm';

        var matched = 0;
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                member[2] = (char)('0' + r);
                member[3] = (char)('0' + c);
                if (MatchesSpan(member, prefix))
                {
                    matched++;
                }
            }
        }

        if (matched == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                member[2] = (char)('0' + r);
                member[3] = (char)('0' + c);
                if (!MatchesSpan(member, prefix))
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("label", member);
                writer.WriteNumber("kind", KindField);
                writer.WriteString("detail", scalar);
                WriteSortText(writer, "0_", member);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    /// <summary>不分配地写出向量分量候选的 detail（ScalarOfLength 的 span 版）。</summary>
    private static void WriteScalarDetail(Utf8JsonWriter writer, string scalar, int length)
    {
        if (length == 1)
        {
            if (scalar is "vec" or "ivec" or "uvec" or "bvec" or "dvec")
            {
                writer.WriteString("detail", scalar switch
                {
                    "ivec" => "int",
                    "uvec" => "uint",
                    "bvec" => "bool",
                    "dvec" => "double",
                    _ => "float",
                });
            }
            else
            {
                writer.WriteString("detail", scalar);
            }

            return;
        }

        Span<char> buffer = stackalloc char[32];
        var scalarSpan = scalar.AsSpan();
        scalarSpan.CopyTo(buffer);
        buffer[scalarSpan.Length] = (char)('0' + length);
        writer.WritePropertyName("detail");
        writer.WriteStringValue(buffer[..(scalarSpan.Length + 1)]);
    }

    /// <summary>不分配地写出 "prefix + name" 形式的 sortText（长名回退字符串拼接）。</summary>
    private static void WriteSortText(Utf8JsonWriter writer, ReadOnlySpan<char> prefix, ReadOnlySpan<char> name)
    {
        var total = prefix.Length + name.Length;
        if (total <= 128)
        {
            Span<char> buffer = stackalloc char[128];
            prefix.CopyTo(buffer);
            name.CopyTo(buffer[prefix.Length..]);
            writer.WritePropertyName("sortText");
            writer.WriteStringValue(buffer[..total]);
            return;
        }

        writer.WriteString("sortText", prefix.ToString() + name.ToString());
    }

    private static void WriteSortText(Utf8JsonWriter writer, ReadOnlySpan<char> prefix, string name)
        => WriteSortText(writer, prefix, name.AsSpan());

    /// <summary>span 形态的前缀匹配（矩阵分量名用栈上缓冲拼出，避免逐候选分配字符串）。</summary>
    private static bool MatchesSpan(ReadOnlySpan<char> candidate, ReadOnlySpan<char> prefix)
        => prefix.Length == 0
        || (candidate.Length >= prefix.Length
            && candidate[..prefix.Length].Equals(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 标识符前缀补全："本文件登记的符号" + HLSL 内建函数 / ShaderLab 关键字。
    /// </summary>
    /// <remarks>
    /// "2026-09-26 修正（R4）"：旧实现只查 <see cref="HlslBuiltins"/> 的约 90 条内建，
    /// 真实语料实测「输入 "_Grass" → 0 候选」，而这一个文件里就有 20 多个 "_Grass*" / "_Wind*"。
    /// 现在把本文件登记的变量与结构体一并给出（变量 kind=Variable、结构体 kind=Struct），
    /// sortText 用 "0_" 前缀排在内建之前 —— 自己文件里的符号永远比内建更可能被用到。
    /// 候选集仍然很小，故保持 isIncomplete:false（见类型注释）。
    /// </remarks>
    private bool ProvidePrefixCompletions(PositionRequest request, TriggerContext trigger, Utf8JsonWriter writer)
    {
        var index = BuildIndex(request.Text, DocumentPathOf(request));
        var isGlsl = _documentDialect != GlslDialect.None;
        var isShadertoy = _documentDialect == GlslDialect.Shadertoy;
        var passKind = isShadertoy ? PassKindAtCursor(trigger.CursorOffset) : ShadertoyPassKind.None;

        // ShaderGraph 的隐式上下文一旦预热生效，缓存里就有 UnityTexture2D 这个类型。
        // 用它当探针判断本请求要不要与语言内建表去重：同一个宏名在两条路径上都会给出候选，
        // 不去重就会出现两条一模一样的 label。
        _preludeActive = _includeSymbols?.Cache.TryGet(request.Uri, ShaderGraphPrelude.ProbeTypeName, out _) == true;

        // 宏实参（"CBUFFER_START(" / "SAMPLER(" 括号内）走独立路径：只给该位置的语义候选。
        if (trigger.Kind == TriggerKind.MacroArgument)
        {
            return ProvideMacroArgumentCompletions(index, trigger, writer);
        }

        // 先计数，命中 0 条直接返回（无结果路径零分配）
        var documentMatches = 0;
        foreach (var name in index.VariablesToTypeMap.Keys)
        {
            if (Matches(name, trigger.Prefix))
            {
                documentMatches++;
            }
        }

        foreach (var name in index.StructsMap.Keys)
        {
            if (Matches(name, trigger.Prefix))
            {
                documentMatches++;
            }
        }

        var builtinMatches = 0;
        if (isGlsl)
        {
            foreach (var item in PreEncodedCompletionCatalog.GlslItems)
            {
                if (MatchesSpan(item.Name.AsSpan(), trigger.Prefix))
                {
                    builtinMatches++;
                }
            }
        }
        else
        {
            foreach (var builtin in HlslBuiltins.All())
            {
                if (Matches(builtin.Name, trigger.Prefix)
                    && IsShaderLabKeywordAllowedHere(builtin.Name, request.Text, trigger.CursorOffset))
                {
                    builtinMatches++;
                }
            }
        }

        // 引擎内置 uniform 也参与前缀补全（输入 _Ti → _Time / _TimeParameters）。
        // 本文件已声明同名变量时跳过，避免与「文档内符号」重复给出。
        var uniformMatches = 0;
        if (!isGlsl)
        {
            foreach (var name in HlslBuiltinUniforms.SortedAll())
            {
                if (!index.VariablesToType.ContainsKey(name) && Matches(name, trigger.Prefix))
                {
                    uniformMatches++;
                }
            }
        }
        else if (isShadertoy)
        {
            foreach (var item in PreEncodedCompletionCatalog.ShadertoyItems)
            {
                if (ShadertoyUniforms.IsAllowed(passKind, item.Name)
                    && !index.VariablesToType.ContainsKey(item.Name)
                    && MatchesSpan(item.Name.AsSpan(), trigger.Prefix))
                {
                    uniformMatches++;
                }
            }
        }

        // 宏候选在这里一次性收集（本文件 + include 闭包），下面直接用它计数与输出。
        CollectMacros(request.Uri, index, trigger.Prefix);

        // 推导候选：闭包函数/结构体（URP 转换函数等）、纹理 _ST/_TexelSize、宏实参特有名单。
        // 与宏同属「本请求一次性收集」的形态，计数与输出都共用 _derivedSymbols。
        CollectDerivedSymbols(request, index, trigger);

        var derivedMatches = 0;
        foreach (var symbol in _derivedSymbols)
        {
            if (Matches(symbol.Label, trigger.Prefix))
            {
                derivedMatches++;
            }
        }

        if (documentMatches + builtinMatches + uniformMatches + _macroNames.Count + derivedMatches == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();

        // ① 本文件变量
        WriteDocumentNames(index.VariablesToTypeMap.Keys, trigger.Prefix, KindVariable, isStruct: false, index, writer);

        // ② 本文件结构体
        WriteDocumentNames(index.StructsMap.Keys, trigger.Prefix, KindStruct, isStruct: true, index, writer);

        // ③ 宏（#define）—— 排在内建之前：它们与文档符号同属「工程/语言环境」，
        //    而且这正是「UNITY_REVERSED_Z 这类名字得手敲」的直接对症项。
        WriteMacros(writer);

        // ③.5 推导候选（闭包函数/结构体、_ST/_TexelSize、宏实参名单）—— 与宏同档（0_）：
        //     它们和宏一样是「工程环境符号」，比语言内建更贴近作者当前意图。
        WriteDerivedSymbols(writer);

        // ④ 内建
        if (isGlsl)
        {
            foreach (var item in PreEncodedCompletionCatalog.GlslItems)
            {
                if (!MatchesSpan(item.Name.AsSpan(), trigger.Prefix))
                {
                    continue;
                }

                writer.WriteRawValue(item.Json.Span, skipInputValidation: true);
            }
        }
        else
        {
            foreach (var builtin in HlslBuiltins.All())
            {
                if (!Matches(builtin.Name, trigger.Prefix)
                    || !IsShaderLabKeywordAllowedHere(builtin.Name, request.Text, trigger.CursorOffset))
                {
                    continue;
                }

                // 隐式上下文已经把同名宏扫进来了（SAMPLE_TEXTURE2D、TEXTURE2D、SAMPLER 这些）。
                // 内建条目只是「拿不到工程上下文」时的兜底，这里让位给现场解析的宏，
                // 避免同一个 label 出现两条候选。
                if (_preludeActive && _macroSeen.Contains(builtin.Name))
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("label", builtin.Name);
                writer.WriteNumber("kind", builtin.LspKind);
                writer.WriteString("detail", builtin.Signature);

                // 内建类型排进「工程环境符号」档（0_）：输入 "float" 时，float4 这类类型若留在内建
                // 函数档（1_），会被同前缀的 URP 宏（0_ 档，如 FRAMEBUFFER_INPUT_FLOAT）整批压到
                // 列表后面 —— 而类型恰恰是这个前缀下最想要的候选。
                writer.WriteString(
                    "sortText",
                    (HlslBuiltins.IsTypeName(builtin.Name) ? "0_" : "1_") + builtin.Name);
                writer.WriteEndObject();
            }
        }

        // ⑤ 引擎内置 uniform（同样排在内建函数一档：它们是引擎符号，不是作者写的符号）
        if (!isGlsl)
        {
            foreach (var name in HlslBuiltinUniforms.SortedAll())
            {
                if (index.VariablesToType.ContainsKey(name) || !Matches(name, trigger.Prefix))
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("label", name);
                writer.WriteNumber("kind", KindVariable);
                writer.WriteString("detail", HlslBuiltinUniforms.TypeOf(name) + "（引擎内置）");
                writer.WriteString("sortText", "1_" + name);
                writer.WriteEndObject();
            }
        }
        else if (isShadertoy)
        {
            foreach (var item in PreEncodedCompletionCatalog.ShadertoyItems)
            {
                if (!ShadertoyUniforms.IsAllowed(passKind, item.Name)
                    || index.VariablesToType.ContainsKey(item.Name)
                    || !MatchesSpan(item.Name.AsSpan(), trigger.Prefix))
                {
                    continue;
                }

                writer.WriteRawValue(item.Json.Span, skipInputValidation: true);
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    /// <summary>ShaderLab 结构词只在其真正合法的语法作用域作为通用关键字候选，避免 Pass 里补出 Shader。</summary>
    private bool IsShaderLabKeywordAllowedHere(string name, string text, int cursorOffset)
    {
        if (!IsShaderLabStructuralKeyword(name))
        {
            return true;
        }

        // 纯 HLSL 文件没有 SubShader 时 IsInHlslProgram 恒为 true；这种半成品不能据此
        // 把 Shader 块里的 SubShader 结构候选过滤掉。只有确实解析出了 ShaderLab 结构、
        // 且光标在 HLSL 程序块内容里时才按程序块处理。
        if (IsInHlslProgram(text, cursorOffset) && _parseResult.SubShaderCount > 0)
        {
            return false;
        }

        var enclosing = EnclosingBlockKeyword(text, cursorOffset);
        return name switch
        {
            "Shader" => enclosing is null,
            "SubShader" or "Properties" => enclosing == "Shader",
            "Pass" => enclosing is "Shader" or "SubShader",
            "Tags" => enclosing is "Shader" or "SubShader" or "Pass",
            "LOD" => enclosing == "SubShader",
            "FallBack" => enclosing is null or "Shader",
            "Name" => enclosing == "Pass",
            "HLSLPROGRAM" or "CGPROGRAM" => enclosing == "Pass",
            "HLSLINCLUDE" or "CGINCLUDE" or "ENDHLSL" or "ENDCG" => enclosing is "Shader" or "SubShader" or "Pass",
            _ => true,
        };
    }

    private static bool IsShaderLabStructuralKeyword(string name)
        => name is "Shader" or "SubShader" or "Pass" or "Tags" or "Properties"
            or "HLSLPROGRAM" or "ENDHLSL" or "CGPROGRAM" or "ENDCG" or "HLSLINCLUDE" or "CGINCLUDE"
            or "FallBack" or "Name" or "LOD";

    /// 方括号属性标注补全：在 HLSL 代码块里敲下 "[" 或 "[lo" 时给出 HLSL 属性候选。
    /// 只在 HLSL 代码块内给出，ShaderLab 的 Properties 等区段里保持原有的不补全行为。
    private bool ProvideAttributeCompletions(PositionRequest request, TriggerContext trigger, Utf8JsonWriter writer)
    {
        var text = request.Text;
        var lineStart = LineStart(text, request.Line, out var lineEnd);
        var cursor = Math.Min(lineEnd, lineStart + request.Character);
        if (!IsInHlslProgram(text, cursor, DocumentPathOf(request)))
        {
            return false;
        }

        var appendBracket = !HasClosingBracket(text, cursor, lineEnd);

        // 只有前缀能匹配到 DXC 专属属性时才值得扫全文找 pragma use_dxc。
        var useDxc = HasDxcPrefix(trigger.Prefix) && UsesDxc(text);

        var matched = 0;
        foreach (var attribute in HlslAttributes.All)
        {
            if (Matches(attribute.Label, trigger.Prefix) && (!attribute.RequiresDxc || useDxc))
            {
                matched++;
            }
        }

        if (matched == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();
        foreach (var attribute in HlslAttributes.All)
        {
            if (!Matches(attribute.Label, trigger.Prefix) || (attribute.RequiresDxc && !useDxc))
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("label", attribute.Label);
            writer.WriteNumber("kind", KindKeyword);
            writer.WriteString("detail", attribute.Detail);
            writer.WriteString("documentation", attribute.Description);
            writer.WriteString("insertText", attribute.InsertBody + (appendBracket ? "]" : string.Empty));
            if (attribute.IsSnippet)
            {
                writer.WriteNumber("insertTextFormat", 2);
            }

            writer.WriteString("sortText", AttributeRankPrefixes[(int)attribute.Rank] + attribute.Label);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    /// 光标是否落在 HLSL 代码块里。纯 HLSL 文件没有 ShaderLab 结构，整篇都算。
    /// 直接遍历切片产出的程序块区间，与先后顺序无关，所以不重建块的排序列表。
    private bool IsInHlslProgram(string text, int cursorOffset, string? filePath = null)
    {
        EnsureParsed(text, filePath);
        if (_parseResult.SubShaderCount == 0)
        {
            return true;
        }

        foreach (var snippet in _parseResult.Passes)
        {
            if (cursorOffset >= snippet.ContentStartOffset && cursorOffset < snippet.ContentEndOffset)
            {
                return true;
            }
        }

        foreach (var snippet in _parseResult.SharedSnippets)
        {
            if (cursorOffset >= snippet.ContentStartOffset && cursorOffset < snippet.ContentEndOffset)
            {
                return true;
            }
        }

        return false;
    }

    /// 光标右侧同一行是否已经有右方括号。编辑器通常已经自动配对出 "[]"，
    /// 这时插入正文不能再补 "]"；没有自动配对时补一个，让属性标注闭合。
    private static bool HasClosingBracket(string text, int cursor, int lineEnd)
    {
        var i = SkipSpaces(text, cursor, lineEnd);
        return i < lineEnd && text[i] == ']';
    }

    /// 前缀是否能匹配到任何只在 DXC 下才给出的候选。不能匹配就完全不必扫全文。
    private static bool HasDxcPrefix(string prefix)
    {
        foreach (var attribute in HlslAttributes.All)
        {
            if (attribute.RequiresDxc && Matches(attribute.Label, prefix))
            {
                return true;
            }
        }

        return false;
    }

    /// 文档里是否显式启用了 DXC。逐行认 pragma 指令，never_use_dxc 会覆盖 use_dxc。
    /// 不能只做子串查找：never_use_dxc 里也含 use_dxc 这几个字符。
    /// 调用前必须已对同一文本执行过 EnsureParsed，这里复用它的全文哈希缓存结果。
    private bool UsesDxc(string text)
    {
        if (_dxcKnown && _dxcTextHash == _parsedTextHash && _dxcTextLength == _parsedTextLength)
        {
            return _dxcValue;
        }

        _dxcValue = ScanUsesDxc(text);
        _dxcTextHash = _parsedTextHash;
        _dxcTextLength = _parsedTextLength;
        _dxcKnown = true;
        return _dxcValue;
    }

    private static bool ScanUsesDxc(string text)
    {
        var useDxc = false;
        var lineStart = 0;
        while (lineStart < text.Length)
        {
            var lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
            }

            var span = text.AsSpan(lineStart, lineEnd - lineStart);
            var i = 0;
            while (i < span.Length && (span[i] == ' ' || span[i] == '\t' || span[i] == '\r'))
            {
                i++;
            }

            if (i < span.Length && span[i] == '#')
            {
                i++;
                while (i < span.Length && (span[i] == ' ' || span[i] == '\t'))
                {
                    i++;
                }

                var wordStart = i;
                while (i < span.Length && IsIdentifierChar(span[i]))
                {
                    i++;
                }

                if (span[wordStart..i].SequenceEqual("pragma"))
                {
                    while (i < span.Length && (span[i] == ' ' || span[i] == '\t'))
                    {
                        i++;
                    }

                    var directiveStart = i;
                    while (i < span.Length && IsIdentifierChar(span[i]))
                    {
                        i++;
                    }

                    var directive = span[directiveStart..i];
                    if (directive.SequenceEqual("use_dxc"))
                    {
                        useDxc = true;
                    }
                    else if (directive.SequenceEqual("never_use_dxc"))
                    {
                        useDxc = false;
                    }
                }
            }

            lineStart = lineEnd + 1;
        }

        return useDxc;
    }

    /// <summary>
    /// ShaderLab 标签值补全：光标落在 "Tags { "Name" = "value" }" 的值字符串里时，
    /// 按标签名给出合法值候选。返回 false 表示「不是标签值位置」，交回通用补全。
    /// </summary>
    /// <remarks>
    /// "为什么先做便宜预判"（守住「无结果路径零分配」）：先只看当前行，判断光标是否
    /// 处于引号内、且该引号左边是 '='。不满足直接返回 false，绝不碰解析结果、不分配。
    /// 满足才查 "_parseResult.TagEntries"（复用 BuildIndex 里的全文哈希缓存解析），
    /// 按 "ValueLine/ValueColumn/ValueLength" 做 0-based↔1-based 位置匹配，取出标签名与已输入前缀。
    ///
    /// "为什么用 TagEntries 而不是回扫原文"：Scanner 是行级容错的，未闭合引号
    /// （"Tags { "LightMode" = "Uni" 在打字中途）也照样产出条目（valueEnd=行尾），
    /// 而且回避注释/转义 —— 比手写一遍回扫更准、更小。
    ///
    /// "为什么 TriggerContext 一行不改"：它判 "字符串内不补全" 是给 HLSL 代码防噪音用的，
    /// 规则本身没错；标签值是个例外，在本方法里显式接住即可，爆炸半径最小。
    /// </remarks>
    private bool TryProvideTagCompletions(PositionRequest request, string documentPath, Utf8JsonWriter writer)
    {
        var text = request.Text;
        var line = request.Line;
        var character = request.Character;

        // ── 第 0 步：便宜预判（无分配）──
        // 定位当前行在全文中的起止。
        var lineStart = LineStart(text, line, out var lineEnd);
        if (character < 0 || character > lineEnd - lineStart)
        {
            return false;
        }

        // 从光标向左数未转义的 '"'，判断光标是否处于字符串内；并记录最近的开启引号位置。
        // 同时要求：该开启引号左侧（跳过空白）是 '=' —— 这把普通的 Name 字符串、
        // #include 路径字符串、HLSL 里的字符串都挡在外面，只放行标签值。
        if (!IsInsideTagValueString(text, lineStart, character, out var valueQuoteIndex))
        {
            return false;
        }

        // ── 第 1 步：解析（命中哈希缓存则跳过，成本与普通补全同级）──
        EnsureParsed(text);

        // ── 第 2 步：在 TagEntries 里找光标所属的那一条 ──
        // TagEntry 的坐标是 1-based（NameColumn/ValueColumn = 起始列+1）。
        var lineOneBased = line + 1;
        var charOneBased = character + 1;
        ShaderTagEntry? hit = null;
        foreach (var entry in _parseResult.TagEntries)
        {
            if (entry.ValueLine != lineOneBased)
            {
                continue;
            }

            var valueStartCol = entry.ValueColumn; // value 第一个字符的 1-based 列
            var valueEndCol = valueStartCol + entry.ValueLength; // 末字符下一个（开区间）
            if (charOneBased >= valueStartCol && charOneBased <= valueEndCol)
            {
                hit = entry;
                break;
            }
        }

        if (hit is null)
        {
            return false; // 光标在引号里，但不属于任何已采集的标签值（如 Name="…"）
        }

        // ── 第 3 步：按标签名选候选来源 ──（表按本文件所属工程取）
        if (ResolveTagSchema(documentPath) is not { } schema)
        {
            return false;
        }
        FrozenSet<string> values;
        string detailSuffix;
        bool isLightMode = string.Equals(hit.Name, ShaderTagNames.LightMode, StringComparison.Ordinal);
        if (isLightMode)
        {
            values = schema.LightModeValues;
            detailSuffix = "LightMode 合法值";
        }
        else if (schema.ClosedSets.TryGetValue(hit.Name, out var closed))
        {
            values = closed;
            detailSuffix = hit.Name + " 取值";
        }
        else
        {
            return false; // Queue / RenderType / 未知自定义名 —— 自由文本，不猜
        }

        if (values.Count == 0)
        {
            return false; // 表为空（无 Unity 工程时整体沉默，与诊断口径一致）
        }

        // ── 第 4 步：取已输入前缀 ──
        var valueStart0 = hit.ValueColumn - 1; // 0-based 行内列
        var prefixLen = character - valueStart0;
        if (prefixLen < 0)
        {
            prefixLen = 0;
        }
        // entry.Value 是解析时存的值全文；前缀 = 其前 prefixLen 个字符。
        // （光标可能越过 ValueLength —— 未闭合引号时 ValueLength 已含到行尾，仍成立。）
        var entryValue = hit.Value;
        if (prefixLen > entryValue.Length)
        {
            prefixLen = entryValue.Length;
        }
        var prefix = prefixLen == 0 ? string.Empty : entryValue[..prefixLen];

        // ── 第 5 步：输出候选 ──
        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WriteStartArray("items");

        var customValues = isLightMode ? schema.LightModeCustomValues : null;
        foreach (var value in values)
        {
            if (!Matches(value, prefix))
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("label", value);
            writer.WriteNumber("kind", KindEnumMember);
            writer.WriteString(
                "detail",
                (customValues is not null && customValues.Contains(value)
                    ? detailSuffix + "（自定义 · 工程 C# ShaderTagId）"
                    : detailSuffix + "（管线包采集）"));
            writer.WriteString("sortText", "0_" + value);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    /// <summary>当前行起始的 0-based 偏移；"lineEnd" 为行末（不含换行）的 0-based 偏移。</summary>
    private static int LineStart(string text, int line, out int lineEnd)
    {
        var start = 0;
        for (var i = 0; i < line && start < text.Length; i++)
        {
            var next = text.IndexOf('\n', start);
            if (next < 0)
            {
                start = text.Length;
                break;
            }
            start = next + 1;
        }

        var nl = text.IndexOf('\n', start);
        lineEnd = nl < 0 ? text.Length : nl;
        if (lineEnd > start && text[lineEnd - 1] == '\r')
        {
            lineEnd--;
        }
        return start;
    }

    /// <summary>
    /// 判断光标是否处于一个标签值字符串内：从光标向左数未转义 '"'，最近的开启引号左边
    /// （跳过空白）必须是 '='。是则记下该引号的行内 0-based 偏移并返回 true。
    /// </summary>
    private static bool IsInsideTagValueString(string text, int lineStart, int character, out int valueQuoteIndex)
    {
        valueQuoteIndex = -1;
        var quoteCount = 0;
        var lastOpenQuote = -1;
        for (var i = 0; i < character; i++)
        {
            var c = text[lineStart + i];
            if (c == '\\' && i + 1 < character)
            {
                i++; // 跳过转义
                continue;
            }
            if (c == '"')
            {
                quoteCount++;
                if ((quoteCount & 1) == 1)
                {
                    lastOpenQuote = i; // 开启引号
                }
            }
        }

        if (lastOpenQuote < 0 || (quoteCount & 1) == 0)
        {
            return false; // 光标不在字符串内
        }

        valueQuoteIndex = lastOpenQuote;

        // 该开启引号左边（跳过空白）必须是 '='。
        var j = lastOpenQuote - 1;
        while (j >= 0 && (text[lineStart + j] == ' ' || text[lineStart + j] == '\t'))
        {
            j--;
        }
        return j >= 0 && text[lineStart + j] == '=';
    }

    /// <summary>确保 "_parseResult" 对应当前文本（命中哈希则跳过 Parse）。</summary>
    private void EnsureParsed(string text, string? filePath = null)
    {
        var path = filePath ?? _parsedPath ?? _options.DocumentPath;

        // 字符串不可变，同一实例必然同内容：宿主对同一文档版本连发请求时
        // （补全去抖连发、敲括号后连着问补全与签名），整篇哈希可以直接省掉。
        if (ReferenceEquals(text, _parsedText) && string.Equals(path, _parsedPath, StringComparison.Ordinal))
        {
            return;
        }

        var textHash = HlslBlockIndexCache.HashOf(text.AsSpan());
        if (textHash != _parsedTextHash || text.Length != _parsedTextLength
            || !string.Equals(path, _parsedPath, StringComparison.Ordinal))
        {
            _machine.Parse(path, text, _parseResult);
            _parsedTextHash = textHash;
            _parsedTextLength = text.Length;
            _parsedPath = path;
            _documentDialect = _parseResult.Passes.Count == 0
                ? GlslDialect.None
                : _parseResult.Passes[0].Kind switch
                {
                    ShaderBlockKind.Glsl => GlslDialect.Glsl,
                    ShaderBlockKind.GlslShadertoy => GlslDialect.Shadertoy,
                    _ => GlslDialect.None,
                };
        }

        _parsedText = text;
    }

    /// <summary>按名字字典序写出一批「本文件符号」，保证输出稳定（字典本身无序）。</summary>
    /// <summary>收集宏候选：本文件 + include 闭包。</summary>
    /// <remarks>
    /// **为什么宏要单独一条路径**：它不是变量也不是结构体，WriteDocumentNames 只认
    /// 「名字 → 类型」两张表；宏在 Declarations 里与变量/结构体混在一起，得按
    /// HlslDeclKind.Macro 过滤。
    ///
    /// **为什么必须带 include 闭包**：Unity/URP 的宏（UNITY_REVERSED_Z、
    /// SAMPLE_TEXTURE2D_SHADOW …）几乎全定义在包内头文件里。只给本文件的宏
    /// 等于没解决「宏补不出来」。闭包数据直接取自 include 符号缓存（预热器与本地兜底
    /// 共用的那一份），本路径不额外读盘；缓存还没预热好时闭包为空，下次请求就有了。
    ///
    /// **本版不做宏可见性求值**（#undef、条件编译一律忽略）。真值需要按 include 顺序
    /// 对 #define/#undef 事件流求值（详设 v2.0 第 6、7 条），是独立的一块；
    /// 这里宁可多给也不漏给 —— 漏给的症状正是「宏得手敲」。
    /// </remarks>
    private void CollectMacros(string uri, HlslDocumentIndex index, string prefix)
    {
        _macroNames.Clear();
        _macroSeen.Clear();

        CollectMacrosFrom(index.DeclarationsMap, index, prefix);

        if (_includeSymbols?.Cache is { } cache && cache.TryGetDocumentFiles(uri, out var files))
        {
            foreach (var file in files)
            {
                if (!cache.TryGetFileByPath(file, out var symbols))
                {
                    continue;
                }

                CollectMacrosFrom(symbols.Declarations, index, prefix);
            }
        }
    }

    private void CollectMacrosFrom(
        Dictionary<string, List<HlslDecl>> declarations,
        HlslDocumentIndex index,
        string prefix)
    {
        // 判定顺序按成本从低到高排。前缀过滤必须先做：闭包里有四千多个名字，
        // 用户敲的每个前缀通常只留下个位数，先挡掉再谈其余判定，
        // 整趟从「四千多次声明列表扫描」降到「四千次字符比较」。
        foreach (var pair in declarations)
        {
            if (!Matches(pair.Key, prefix))
            {
                continue;
            }

            if (!IsMacroDeclaration(pair.Value))
            {
                continue;
            }

            // 与文档变量/结构体同名的宏跳过，避免同一个 label 出现两次。
            if (index.VariablesToType.ContainsKey(pair.Key) || index.Structs.ContainsKey(pair.Key))
            {
                continue;
            }

            if (_macroSeen.Add(pair.Key))
            {
                _macroNames.Add(pair.Key);
            }
        }
    }

    /// <summary>该名字是否存在宏声明（同名可能同时有函数/变量声明，需要逐个看）。</summary>
    private static bool IsMacroDeclaration(List<HlslDecl> declarations)
    {
        for (var i = 0; i < declarations.Count; i++)
        {
            if (declarations[i].Kind == HlslDeclKind.Macro)
            {
                return true;
            }
        }

        return false;
    }

    private void WriteMacros(Utf8JsonWriter writer)
    {
        if (_macroNames.Count == 0)
        {
            return;
        }

        _macroNames.Sort(StringComparer.Ordinal);

        foreach (var name in _macroNames)
        {
            writer.WriteStartObject();
            writer.WriteString("label", name);
            writer.WriteNumber("kind", KindConstant);
            writer.WriteString("detail", "宏（#define）");
            WriteSortText(writer, "0_", name);
            writer.WriteEndObject();
        }
    }

    /// <summary>一条「推导候选」：由已有信息推出「存在但还没被写下的名字」。</summary>
    private readonly record struct DerivedSymbol(string Label, int Kind, string Detail, string SortText);

    /// <summary>一条可展示的签名：返回类型、名字与归一化后的参数列表。</summary>
    private readonly record struct SignatureInfo(string ReturnType, string Name, string Parameters);

    /// <summary>收集推导候选：纹理派生的 _ST/_TexelSize + include 闭包里的函数与结构体。</summary>
    /// <remarks>
    /// "为什么不并进既有三条路径"：本文件符号来自声明表、宏来自宏事件流、内建是语言知识；
    /// 推导候选既不在本文件声明里、也不是内建，而是「从已经写下的信息推出必然存在的名字」——
    /// 例如 TEXTURE2D(_MainTex) 写下的那一刻，_MainTex_ST 就是 Unity 必然提供的名字。
    /// "法律边界"：闭包函数/结构体来自用户工程的 Packages/ 现场解析（与宏路径同源），不内置。
    /// </remarks>
    private void CollectDerivedSymbols(PositionRequest request, HlslDocumentIndex index, TriggerContext trigger)
    {
        _derivedSymbols.Clear();
        _derivedSeen.Clear();

        // ① 纹理派生的 _ST / _TexelSize（Unity 对纹理属性自动提供的数据）。
        CollectTextureDerived(index, trigger.Prefix);

        // ② 本文件函数：与 include 函数同档展示，但排在前面（同名时以本文件为准）。
        CollectLocalFunctions(index, trigger.Prefix);

        // ③ include 闭包里的函数与结构体（URP 的 TransformObjectToHClip 之类）。
        CollectIncludeFunctionsAndStructs(request.Uri, index, trigger.Prefix);
    }

    /// <summary>宏实参补全："CBUFFER_START(" / "SAMPLER(" 括号内只给该位置的语义候选。</summary>
    /// <remarks>
    /// "为什么只给语义候选、不掺常规档"：括号里的位置语义是单一的 —— CBUFFER 名或
    /// 采样器名；把常规档（文档变量 + 上千条 URP 宏 + 内建）一并倒出来，在这个位置
    /// 只是噪音，Ctrl+Space 时还会产出百 KB 级的响应。
    /// </remarks>
    private bool ProvideMacroArgumentCompletions(HlslDocumentIndex index, TriggerContext trigger, Utf8JsonWriter writer)
    {
        _derivedSymbols.Clear();
        _derivedSeen.Clear();

        // 上一请求的宏名残留会误伤 AddDerived 的去重判定，这里显式清空。
        _macroSeen.Clear();

        if (trigger.CallName.Equals("CBUFFER_START", StringComparison.Ordinal))
        {
            // "UnityPerMaterial 必须排第一位"：sortText 前缀用 '!'（码位 0x21，
            // 低于数字与下划线），因此它排在任何 "0_"/"1_" 条目之前。
            // 其余名字是 Unity 文档化的引擎缓冲区约定名，手写 shader 里合法可用的就这几个。
            AddDerived(index, "UnityPerMaterial", KindConstant, "SRP Batcher 约定的材质数据缓冲区", "0!");
            AddDerived(index, "UnityPerDraw", KindConstant, "引擎内置：每个绘制对象的缓冲区", "0_");
            AddDerived(index, "UnityPerFrame", KindConstant, "引擎内置：每帧数据缓冲区", "0_");
            AddDerived(index, "UnityPerCamera", KindConstant, "引擎内置：每相机数据缓冲区", "0_");
            AddDerived(index, "UnityPerCameraRare", KindConstant, "引擎内置：低频相机数据缓冲区", "0_");
        }
        else if (trigger.CallName.Equals("SAMPLER", StringComparison.Ordinal))
        {
            CollectSamplerDerived(index, trigger.Prefix);
        }

        var matches = 0;
        foreach (var symbol in _derivedSymbols)
        {
            if (Matches(symbol.Label, trigger.Prefix))
            {
                matches++;
            }
        }

        if (matches == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteBoolean("isIncomplete", false);
        writer.WritePropertyName("items");
        writer.WriteStartArray();
        WriteDerivedSymbols(writer);
        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    /// <summary>SAMPLER( 括号内：已声明的采样器名 + 由纹理推导的约定名。</summary>
    private void CollectSamplerDerived(HlslDocumentIndex index, string prefix)
    {
        foreach (var pair in index.VariablesToTypeMap)
        {
            if (pair.Value is "SAMPLER" or "SAMPLER_CMP")
            {
                // 已经写过的 SAMPLER(sampler_X)：它本身就是本文件变量，不适用 AddDerived
                // 的「本文件已有同名则跳过」判定，这里直接登记（_derivedSeen 防重复）。
                if (MatchesSpan(pair.Key.AsSpan(), prefix) && _derivedSeen.Add(pair.Key))
                {
                    _derivedSymbols.Add(new DerivedSymbol(pair.Key, KindVariable, "采样器（本文件）", "0_"));
                }

                continue;
            }

            if (IsTextureType(pair.Value))
            {
                if (!MatchesConcat("sampler", pair.Key, prefix))
                {
                    continue;
                }

                // Unity 命名约定：sampler + 纹理名（TEXTURE2D(_MainTex) → SAMPLER(sampler_MainTex)）。
                // 已经写过 SAMPLER(sampler_X) 的话，上面那条分支已把该名字给出，这里的推导会被
                // AddDerived 的「本文件已有同名符号」判定跳过，不会重复。
                AddDerived(index, "sampler" + pair.Key, KindVariable, pair.Key + " 的采样器（约定名）", "0_");
            }
        }
    }

    /// <summary>
    /// 纹理派生：2D 纹理给 _ST + _TexelSize；Cube 只给 _ST；3D / Array 不给
    /// （Unity 对它们的材质属性面板没有 tiling/offset 语义，推导出来只会是错误候选）。
    /// </summary>
    private void CollectTextureDerived(HlslDocumentIndex index, string prefix)
    {
        foreach (var pair in index.VariablesToTypeMap)
        {
            if (IsTexture2DType(pair.Value))
            {
                if (MatchesConcat(pair.Key, "_ST", prefix))
                {
                    AddDerived(index, pair.Key + "_ST", KindVariable, "float4（" + pair.Key + " 的缩放与偏移）", "0_");
                }

                if (MatchesConcat(pair.Key, "_TexelSize", prefix))
                {
                    AddDerived(index, pair.Key + "_TexelSize", KindVariable, "float4（" + pair.Key + " 的纹素尺寸）", "0_");
                }
            }
            else if (IsTextureCubeType(pair.Value))
            {
                if (MatchesConcat(pair.Key, "_ST", prefix))
                {
                    AddDerived(index, pair.Key + "_ST", KindVariable, "float4（" + pair.Key + " 的缩放与偏移）", "0_");
                }
            }
        }
    }

    /// <summary>不分配地判断「head + tail」是否以 prefix 开头（OrdinalIgnoreCase，与 Matches 同口径）。</summary>
    private static bool MatchesConcat(string head, string tail, ReadOnlySpan<char> prefix)
    {
        var total = head.Length + tail.Length;
        if (prefix.Length > total)
        {
            return false;
        }

        if (prefix.Length <= head.Length)
        {
            return head.AsSpan(0, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase);
        }

        if (!head.AsSpan().Equals(prefix[..head.Length], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return tail.AsSpan().StartsWith(prefix[head.Length..], StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTexture2DType(string type) =>
        type is "TEXTURE2D" or "TEXTURE2D_X" or "sampler2D" or "Texture2D"
            or "UNITY_DECLARE_TEX2D" or "UNITY_DECLARE_TEX2D_NOSAMPLER";

    private static bool IsTextureCubeType(string type) =>
        type is "TEXTURECUBE" or "samplerCUBE" or "TextureCube";

    private static bool IsTextureType(string type) => IsTexture2DType(type) || IsTextureCubeType(type);

    /// <summary>本文件 HLSLPROGRAM 里定义的函数：签名帮助已经能查到它们，补全此前漏掉了这一路。</summary>
    /// <remarks>
    /// 函数定义进的是声明表（不是变量表），所以普通前缀补全的三条来源都覆盖不到它。
    /// 这里按前缀从声明表里取函数，交给 AddDerived 与宏、include 函数、内建统一去重；
    /// 放在 include 收集之前，保证同名函数以本文件定义为准。
    /// </remarks>
    private void CollectLocalFunctions(HlslDocumentIndex index, string prefix)
    {
        foreach (var pair in index.DeclarationsMap)
        {
            if (!Matches(pair.Key, prefix))
            {
                continue;
            }

            foreach (var decl in pair.Value)
            {
                if (decl.Kind != HlslDeclKind.Function)
                {
                    continue;
                }

                var detail = decl.Detail.Length == 0
                    ? "函数（本文件）"
                    : decl.Detail + "（本文件函数）";
                AddDerived(index, pair.Key, KindFunction, detail, "0_");
                break;
            }
        }
    }

    /// <summary>include 闭包的函数与结构体：URP 的 TransformObjectToHClip / VertexPositionInputs 等。</summary>
    private void CollectIncludeFunctionsAndStructs(string uri, HlslDocumentIndex index, string prefix)
    {
        if (_includeSymbols?.Cache is not { } cache || !cache.TryGetDocumentFiles(uri, out var files))
        {
            return;
        }

        // 文件列表末尾是引擎补上的隐式上下文，来源与用户写的 include 不同，
        // 候选说明要分开写，否则会让人以为这份文件真的 include 过那些头。
        cache.TryGetPreludeStart(uri, out var preludeStart);

        for (var fileIndex = 0; fileIndex < files.Length; fileIndex++)
        {
            if (!cache.TryGetFileByPath(files[fileIndex], out var symbols))
            {
                continue;
            }

            var origin = fileIndex >= preludeStart ? "ShaderGraph 注入" : "include 链";

            foreach (var pair in symbols.Declarations)
            {
                if (!Matches(pair.Key, prefix))
                {
                    continue;
                }

                HlslDecl? function = null;
                foreach (var decl in pair.Value)
                {
                    if (decl.Kind == HlslDeclKind.Function)
                    {
                        function = decl;
                        break;
                    }
                }

                if (function is { } found)
                {
                    var returnType = found.Detail;
                    AddDerived(
                        index,
                        pair.Key,
                        KindFunction,
                        (returnType.Length == 0 ? "函数" : returnType) + "（" + origin + "）",
                        "0_");
                }
            }

            foreach (var pair in symbols.Structs)
            {
                if (Matches(pair.Key, prefix))
                {
                    AddDerived(index, pair.Key, KindStruct, "struct（" + origin + "）", "0_");
                }
            }

            // ShaderToy 的同目录 common.glsl 会自动并入文档文件列表；其中的常量与全局变量
            // 在 GLSL 侧同样需要成为前缀候选（HLSL 侧不改动既有候选集）。
            if (IsShadertoyDocument)
            {
                foreach (var pair in symbols.Declarations)
                {
                    if (!Matches(pair.Key, prefix))
                    {
                        continue;
                    }

                    foreach (var decl in pair.Value)
                    {
                        if (decl.Kind == HlslDeclKind.Variable)
                        {
                            var detail = (decl.Detail.Length == 0 ? "常量" : decl.Detail) + "（Common）";
                            AddDerived(index, pair.Key, KindConstant, detail, "0_");
                            break;
                        }
                    }
                }
            }
        }
    }

    /// <summary>推导候选的统一入口：与已有三档（本文件符号 / 宏 / 内建）去重后才登记。</summary>
    private void AddDerived(HlslDocumentIndex index, string label, int kind, string detail, string sortText)
    {
        if (index.VariablesToType.ContainsKey(label) || index.Structs.ContainsKey(label))
        {
            return;   // 本文件已有同名符号：以它为准，不给重复候选。
        }

        if (_macroSeen.Contains(label) || HlslBuiltins.ContainsName(label)
            || (IsGlslDocument && (GlslBuiltins.ContainsName(label)
                || (IsShadertoyDocument && ShadertoyUniforms.TryGet(label, out _)))))
        {
            return;   // 宏路径 / 内建路径已经给过这个名字。
        }

        if (!_derivedSeen.Add(label))
        {
            return;   // 本次推导内跨来源重复（例如同名函数出现在多个头文件）。
        }

        _derivedSymbols.Add(new DerivedSymbol(label, kind, detail, sortText));
    }

    private void WriteDerivedSymbols(Utf8JsonWriter writer)
    {
        if (_derivedSymbols.Count == 0)
        {
            return;
        }

        // 排序让输出确定：先按 sortText 前缀（"0!" 的 UnityPerMaterial 排最前），同档按名字。
        _derivedSymbols.Sort(static (a, b) =>
        {
            var bySort = string.CompareOrdinal(a.SortText, b.SortText);
            return bySort != 0 ? bySort : string.CompareOrdinal(a.Label, b.Label);
        });

        foreach (var symbol in _derivedSymbols)
        {
            writer.WriteStartObject();
            writer.WriteString("label", symbol.Label);
            writer.WriteNumber("kind", symbol.Kind);
            writer.WriteString("detail", symbol.Detail);
            WriteSortText(writer, symbol.SortText.AsSpan(), symbol.Label);
            writer.WriteEndObject();
        }
    }

    private void WriteDocumentNames<TValue>(
        Dictionary<string, TValue>.KeyCollection names,
        string prefix,
        int kind,
        bool isStruct,
        HlslDocumentIndex index,
        Utf8JsonWriter writer)
    {
        _nameBuffer.Clear();
        foreach (var name in names)
        {
            if (Matches(name, prefix))
            {
                _nameBuffer.Add(name);
            }
        }

        if (_nameBuffer.Count == 0)
        {
            return;
        }

        _nameBuffer.Sort(StringComparer.Ordinal);

        foreach (var name in _nameBuffer)
        {
            writer.WriteStartObject();
            writer.WriteString("label", name);
            writer.WriteNumber("kind", kind);
            writer.WriteString(
                "detail",
                isStruct
                    ? "struct（本文件）"
                    : index.VariablesToType.TryGetValue(name, out var type) ? type : "本文件");
            WriteSortText(writer, "0_", name);
            writer.WriteEndObject();
        }
    }

    /// 签名帮助："textDocument/signatureHelp" 的实现。
    /// 只对函数与结构体成员方法给签名。宏不参与：宏的参数名要靠解析宏体才能拿到，
    /// 而宏体往往只是转发给平台宏（PLATFORM_SAMPLE_TEXTURE2D_GRAD），给出的名字与
    /// 真实语义对不上，宁可不说。
    /// 参数标签用「相对签名文本的起止偏移」而不是字符串：只有偏移才能让编辑器
    /// 准确高亮当前那一个参数，字符串匹配遇到 float2 uv 与 float2 uv2 会串。
    public bool ProvideSignatureHelp(PositionRequest request, Utf8JsonWriter writer)
    {
        var text = request.Text;
        var lineStart = LineStart(text, request.Line, out var lineEnd);
        var cursor = Math.Min(lineEnd, lineStart + Math.Max(request.Character, 0));

        if (!SignatureContext.TryFind(text, cursor, out var context))
        {
            return false;
        }

        var index = BuildIndex(text, DocumentPathOf(request));
        _signatureBuffer.Clear();
        CollectSignatures(request, index, context.Callee, cursor);

        if (_signatureBuffer.Count == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WritePropertyName("signatures");
        writer.WriteStartArray();

        // 重载匹配要看每条的形参个数，而 JSON 只能往前走、不能回退。
        // activeSignature 与 activeParameter 恰好排在 signatures 之后，所以边写边记个数、
        // 写完再决定指向哪一条。栈上放 8 个：真实重载很少超过这个数，超出的不参与匹配。
        Span<int> counts = stackalloc int[8];
        var signatureCount = 0;

        foreach (var signature in _signatureBuffer)
        {
            var count = WriteSignature(writer, signature);
            if (signatureCount < counts.Length)
            {
                counts[signatureCount] = count;
            }

            signatureCount++;
        }

        writer.WriteEndArray();

        var active = SelectActiveSignature(counts, signatureCount, context.ActiveParameter);
        writer.WriteNumber("activeSignature", active);

        // 夹取用选中那一条的形参个数，而不是全部签名的最大值：
        // 重载里既有 1 个形参也有 19 个形参时，用最大值会让单参版本的高亮落到不存在的第 5 个参数上。
        var activeCount = active < counts.Length ? counts[active] : 0;
        writer.WriteNumber(
            "activeParameter",
            Math.Min(context.ActiveParameter, Math.Max(0, activeCount - 1)));

        writer.WriteEndObject();
        return true;
    }

    /// 按 callee 形态收集候选签名：成员调用查结构体方法，单级名查本文件函数。
    private void CollectSignatures(
        PositionRequest request,
        HlslDocumentIndex index,
        string callee,
        int cursorOffset)
    {
        var dot = callee.LastIndexOf('.');

        if (dot > 0)
        {
            var baseName = callee[..dot];
            var methodName = callee[(dot + 1)..];

            if (TryResolveTypeOf(baseName, cursorOffset, index, out var typeName)
                && TryFindStruct(request, index, typeName, out var structDecl))
            {
                foreach (var method in structDecl.Methods)
                {
                    if (method.Name.Equals(methodName, StringComparison.Ordinal))
                    {
                        _signatureBuffer.Add(new SignatureInfo(method.ReturnType, method.Name, method.Parameters));
                    }
                }
            }

            return;
        }

        AddFunctionSignatures(index.Declarations, callee);

        // include 闭包里的函数（TransformObjectToHClip 这类）。与补全共用同一份预热缓存：
        // 请求路径只读内存，不读盘。文件顺序就是 include 的近到远，签名列表因此天然由近及远。
        if (_includeSymbols?.Cache is { } cache && cache.TryGetDocumentFiles(request.Uri, out var files))
        {
            foreach (var file in files)
            {
                if (cache.TryGetFileByPath(file, out var symbols))
                {
                    AddFunctionSignatures(symbols.Declarations, callee);
                }
            }
        }
    }

    /// 把一组声明里同名、同种类（函数）的签名补进缓冲，完全相同的签名只留一条。
    private void AddFunctionSignatures(
        IReadOnlyDictionary<string, List<HlslDecl>> declarations,
        string callee)
    {
        if (!declarations.TryGetValue(callee, out var list))
        {
            return;
        }

        foreach (var declaration in list)
        {
            if (declaration.Kind != HlslDeclKind.Function)
            {
                continue;
            }

            // 同一个函数可能同时出现在本文件与多个头文件里（或被重复 include），
            // 按返回类型加参数列表去重，避免签名列表里出现多条一模一样的。
            var candidate = new SignatureInfo(
                declaration.Detail,
                declaration.Name,
                declaration.Parameters);

            if (!_signatureBuffer.Contains(candidate))
            {
                _signatureBuffer.Add(candidate);
            }
        }
    }

    /// 变量名的类型：作用域感知的本文件声明 → 扁平表 → 引擎内置 uniform，与成员补全同一口径。
    private static bool TryResolveTypeOf(
        string name,
        int cursorOffset,
        HlslDocumentIndex index,
        out string typeName)
    {
        if (index.TryResolveVariableType(name, cursorOffset, out typeName))
        {
            return true;
        }

        if (index.VariablesToType.TryGetValue(name, out var known) && known is not null)
        {
            typeName = known;
            return true;
        }

        return HlslBuiltinUniforms.TryGetType(name, out typeName);
    }

    /// 写一条签名，返回它的形参个数（调用方据此夹取 activeParameter）。
    private static int WriteSignature(Utf8JsonWriter writer, SignatureInfo signature)
    {
        var open = signature.ReturnType.Length + 1 + signature.Name.Length + 1;

        writer.WriteStartObject();
        writer.WriteString(
            "label",
            signature.ReturnType + " " + signature.Name + "(" + signature.Parameters + ")");

        writer.WritePropertyName("parameters");
        writer.WriteStartArray();

        var count = 0;
        var start = 0;
        var depth = 0;

        for (var i = 0; i <= signature.Parameters.Length; i++)
        {
            var atEnd = i == signature.Parameters.Length;

            if (!atEnd)
            {
                var c = signature.Parameters[i];

                if (c is '(' or '<' or '[')
                {
                    depth++;
                    continue;
                }

                if (c is ')' or '>' or ']')
                {
                    depth--;
                    continue;
                }

                if (c != ',' || depth != 0)
                {
                    continue;
                }
            }

            var segmentStart = start;
            var segmentEnd = i;

            while (segmentStart < segmentEnd && signature.Parameters[segmentStart] == ' ')
            {
                segmentStart++;
            }

            while (segmentEnd > segmentStart && signature.Parameters[segmentEnd - 1] == ' ')
            {
                segmentEnd--;
            }

            if (segmentEnd > segmentStart)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("label");
                writer.WriteStartArray();
                writer.WriteNumberValue(open + segmentStart);
                writer.WriteNumberValue(open + segmentEnd);
                writer.WriteEndArray();
                writer.WriteEndObject();
                count++;
            }

            start = i + 1;
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        return count;
    }

    /// 按当前实参位置挑一条最贴近的重载。
    /// 规则：在「形参个数够容纳当前实参位」的签名里取形参最少的 —— 最贴近用户已经写出来的那些实参，
    /// 也是重载解析里最常见的那一条；一条都不够（多敲了逗号）时退回形参最多的那一条，
    /// 至少让高亮位置是有效的，而不是指到一条更短的签名上。
    private static int SelectActiveSignature(ReadOnlySpan<int> counts, int count, int activeParameter)
    {
        var limit = Math.Min(count, counts.Length);
        var best = -1;
        var bestCount = int.MaxValue;

        for (var i = 0; i < limit; i++)
        {
            var size = counts[i];
            if (size > activeParameter && size < bestCount)
            {
                bestCount = size;
                best = i;
            }
        }

        if (best >= 0)
        {
            return best;
        }

        best = 0;
        bestCount = -1;

        for (var i = 0; i < limit; i++)
        {
            if (counts[i] > bestCount)
            {
                bestCount = counts[i];
                best = i;
            }
        }

        return best;
    }

    /// <summary>"textDocument/hover" 的实现。</summary>
    public bool ProvideHover(PositionRequest request, Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        var word = WordAt(request.Text, request.Line, request.Character);
        if (word.Length == 0)
        {
            return false;
        }

        var markdown = Describe(request, word);
        if (markdown is null)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WritePropertyName("contents");
        writer.WriteStartObject();
        writer.WriteString("kind", "markdown");
        writer.WriteString("value", markdown);
        writer.WriteEndObject();
        writer.WriteEndObject();
        return true;
    }

    /// <summary>Markdown 代码围栏（三个反引号）。用 (char)96 拼出，避免源码里出现反引号带来的转义风险。</summary>
    private static readonly string Fence = new string((char)96, 3);

    private static readonly string NewLine = ((char)10).ToString();

    private string? Describe(PositionRequest request, string word)
    {
        var text = request.Text;
        var path = DocumentPathOf(request);
        var index = BuildIndex(text, path);
        var fenceLang = IsGlslDocument ? "glsl" : "hlsl";

        if (index.Structs.TryGetValue(word, out var structDecl))
        {
            var sb = new StringBuilder();
            sb.Append(Fence).Append(fenceLang).Append(NewLine).Append("struct ").Append(word).Append(NewLine).Append('{').Append(NewLine);
            foreach (var field in structDecl.Fields)
            {
                sb.Append("    ").Append(field.Type).Append(' ').Append(field.Name).Append(';').Append(NewLine);
            }

            sb.Append('}').Append(';').Append(NewLine).Append(Fence);
            return sb.ToString();
        }

        if (index.VariablesToType.TryGetValue(word, out var typeName))
        {
            return Fence + fenceLang + NewLine + typeName + " " + word + NewLine + Fence;
        }

        if (IsGlslDocument)
        {
            foreach (var builtin in GlslBuiltins.All())
            {
                if (builtin.Name.Equals(word, StringComparison.Ordinal))
                {
                    return Fence + "glsl" + NewLine + builtin.Signature + NewLine + Fence
                        + NewLine + NewLine + builtin.Description;
                }
            }

            if (IsShadertoyDocument && ShadertoyUniforms.TryGet(word, out var uniform))
            {
                return Fence + "glsl" + NewLine + uniform.Signature + NewLine + Fence
                    + NewLine + NewLine + uniform.Description;
            }

            var cached = DescribeCachedDeclaration(request.Uri, word);
            if (cached is not null)
            {
                return cached;
            }

            return null;
        }

        foreach (var builtin in HlslBuiltins.All())
        {
            if (builtin.Name.Equals(word, StringComparison.Ordinal))
            {
                return Fence + "hlsl" + NewLine + builtin.Signature + NewLine + Fence + NewLine + NewLine + builtin.Description;
            }
        }

        return null;
    }

    // 从 include 缓存（含 ShaderToy 自动注入的 Common）里取一条声明生成悬停内容。
    private string? DescribeCachedDeclaration(string uri, string word)
    {
        if (_includeSymbols?.Cache is not { } cache || !cache.TryGetDocumentFiles(uri, out var files))
        {
            return null;
        }

        foreach (var file in files)
        {
            if (!cache.TryGetFileByPath(file, out var symbols)
                || !symbols.Declarations.TryGetValue(word, out var declarations))
            {
                continue;
            }

            foreach (var decl in declarations)
            {
                if (decl.Kind == HlslDeclKind.Variable)
                {
                    return Fence + "glsl" + NewLine + (decl.Detail.Length == 0 ? "常量" : decl.Detail)
                        + " " + word + NewLine + Fence;
                }

                if (decl.Kind == HlslDeclKind.Function)
                {
                    return Fence + "glsl" + NewLine + (decl.Detail.Length == 0 ? "void" : decl.Detail)
                        + " " + word + "(" + decl.Parameters + ")" + NewLine + Fence;
                }

                if (decl.Kind == HlslDeclKind.Macro)
                {
                    return Fence + "glsl" + NewLine + "#define " + word + " " + decl.Detail + NewLine + Fence;
                }
            }
        }

        return null;
    }

    /// <summary>取光标处的完整标识符（悬停目标）。</summary>
    private static string WordAt(string text, int line, int character)
    {
        var lineStart = 0;
        var currentLine = 0;
        while (currentLine < line && lineStart < text.Length)
        {
            var nl = text.IndexOf((char)10, lineStart);
            if (nl < 0)
            {
                return string.Empty;
            }

            lineStart = nl + 1;
            currentLine++;
        }

        if (currentLine != line)
        {
            return string.Empty;
        }

        var cursor = Math.Min(text.Length, lineStart + character);
        var start = cursor;
        var end = cursor;
        while (start > lineStart && IsIdentifierChar(text[start - 1]))
        {
            start--;
        }

        var idStop = text.AsSpan(end).IndexOfAnyExcept(HlslDocumentIndex.IdentifierChars);
        end = idStop < 0 ? text.Length : end + idStop;

        return text[start..end];
    }

/// <summary>一个代码块在源文本中的位置与内容切片。</summary>
    private readonly struct BlockSpan(int offset, ReadOnlyMemory<char> text)
    {
        public int Offset { get; } = offset;

        public ReadOnlyMemory<char> Text { get; } = text;
    }

    /// <summary>按全文构造 HLSL 符号索引（只覆盖本文件的代码块）。</summary>
    /// <remarks>
    /// "R2 · 合并顺序必须等于文本顺序"：HLSLINCLUDE 写在文件里 Pass "之前"，而扁平表是
    /// last-write-wins，因此必须按 "ContentStartOffset" 升序合并。旧实现写死「先 Pass 后 Shared」，
    /// 于是文本上更早的 HLSLINCLUDE 声明反而覆盖了更晚的 Pass 内声明 —— 真实语料实测：
    /// frag 形参 "i"（应为 VertexOutput）被 HLSLINCLUDE 里的 "GetAdditionalLight(i, …)"
    /// 覆盖成 "i → GetAdditionalLight"，成员补全直接归零。
    /// "R6 · 两级缓存"：① 单块索引按"内容"缓存（哈希 + 逐字符精确比对，绝不误命中）；
    /// ② 若本次的块索引"实例序列"与上次完全一致（引用相等），直接复用上次的合并结果，
    /// 跳过 O(声明总数) 的逐块合并。含义：改 "Properties" 不动 HLSL 块、或同一文本上重复请求
    /// （hover 后紧接补全、Ctrl+Space 连按）都不再重建索引。改 HLSL 块本身仍需重建该块。
    /// "净效果"：450 KB 单块的 "Build" 约 8.2 ms / 7.2 MB 分配，
    /// 缓存命中后只剩哈希比对（Parse + 块构建全跳过）。
    /// "三层缓存"：① 全文哈希缓存跳过 Parse；② 单块内容哈希缓存跳过 HlslDocumentIndex.Build；
    /// ③ 块索引实例序列引用相等跳过 Merge。
    /// </remarks>
    private HlslDocumentIndex BuildIndex(string text, string? filePath = null)
    {
        EnsureParsed(text, filePath);
        CollectBlocksInTextOrder();

        if (_blockBuffer.Count == 0 && _parseResult.SubShaderCount == 0)
        {
            // 纯 HLSL / Cg 文件（.hlsl、.cginc、被 include 的头文件）里没有任何 ShaderLab 标记，
            // 切片器不会产出 Pass 或共享块。不兜底的话索引就是空的 —— 表现为
            // 「文件里明明声明过的变量，一条补全都不出」，而且看起来像工具没生效。
            // 把整篇当单块：BuildIndex 收到的就是原文，偏移 0 与文档坐标一致。
            //
            // 为什么用 SubShaderCount == 0 而不是只判 Count == 0：真实的 .shader 文件
            // 即使没有 program block、甚至块未闭合，也一定检测得到 SubShader。那些文件
            // 不该按 HLSL 索引 —— 否则会把 ShaderLab 关键字当成 HLSL 符号喂给补全与跳转。
            _blockBuffer.Add(new BlockSpan(0, text.AsMemory()));
        }

        _indexBuffer.Clear();

        // 纯 HLSL 文件只有一块，且这一块就是整篇文本：解析阶段刚算过的整篇哈希
        // 对这块同样成立，直接传下去，省掉对同一段字符的第二次全量扫描。
        var wholeTextBlock = _blockBuffer.Count == 1
            && _blockBuffer[0].Offset == 0
            && _blockBuffer[0].Text.Length == text.Length;

        foreach (var block in _blockBuffer)
        {
            _indexBuffer.Add(wholeTextBlock
                ? _blockIndexCache.GetOrBuild(block.Text, _parsedTextHash)
                : GetOrBuildBlockIndex(block.Text));
        }

        if (TryReuseMerged())
        {
            return _memoMerged!;
        }

        var merged = new HlslDocumentIndex();
        for (var i = 0; i < _indexBuffer.Count; i++)
        {
            // baseOffset 是「块正文在文档里的起点」：块索引内的偏移全是块内相对的，
            // 而作用域解析要拿光标的文档绝对偏移来比，必须逐块换算。
            Merge(merged, _indexBuffer[i], _blockBuffer[i].Offset);
        }

        merged.Trim();

        _memoMerged = merged;
        _memoBlocks = _indexBuffer.ToArray();
        return merged;
    }

    /// <summary>把 Pass 块与共享块按文件内出现顺序排好（R2）。</summary>
    private void CollectBlocksInTextOrder()
    {
        _blockBuffer.Clear();

        foreach (var snippet in _parseResult.Passes)
        {
            _blockBuffer.Add(new BlockSpan(snippet.ContentStartOffset, snippet.RawHlslBlock));
        }

        foreach (var shared in _parseResult.SharedSnippets)
        {
            _blockBuffer.Add(new BlockSpan(shared.ContentStartOffset, shared.RawHlslBlock));
        }

        _blockBuffer.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));
    }

    /// <summary>按内容取单块索引：命中缓存直接返回，否则构建并缓存（R6）。</summary>
    /// <remarks>
    /// "哈希桶查找"：旧实现 foreach 遍历最多 16 个条目做哈希比对 + 逐字符 SequenceEqual。
    /// 改为按哈希值分桶的字典查找——O(1) 命中，省掉线性遍历。碰撞仍由逐字符比对兜底。
    /// </remarks>
    /// <summary>按内容取单块索引：命中共享缓存直接返回，否则构建并缓存。</summary>
    /// <remarks>
    /// 缓存本体已提升为共享组件（HlslBlockIndexCache）：补全、大纲、F12 共用一份 ——
    /// 大纲每次请求都要遍历全部块，若各自重建，代价是 O(块数 × 单块构建)。
    /// </remarks>
    private HlslDocumentIndex GetOrBuildBlockIndex(ReadOnlyMemory<char> block)
        => _blockIndexCache.GetOrBuild(block);

    /// <summary>上一次的块索引实例序列是否与本次完全一致（引用相等 ⇒ 内容与顺序均一致）。</summary>
    private bool TryReuseMerged()
    {
        if (_memoMerged is null || _memoBlocks.Length != _indexBuffer.Count)
        {
            return false;
        }

        for (var i = 0; i < _memoBlocks.Length; i++)
        {
            if (!ReferenceEquals(_memoBlocks[i], _indexBuffer[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 把多个代码块（HLSLPROGRAM / CGPROGRAM / 共享块）各自的索引合成一份。
    /// </summary>
    /// <remarks>
    /// 详设 §六.4 要求「CGPROGRAM 与 HLSLPROGRAM 之间存在符号隔离墙」。扁平表这一层
    /// "刻意不做隔离"：同一文件里两块同时存在的场景极罕见，而隔离需要为每个块维护独立作用域
    /// 与 BlockScopeId（并把补全请求映射到所属块），成本远大于收益 —— 它是补全未命中时的兜底，
    /// 保持「并集 + last-write-wins」以维持 HLSLINCLUDE 全局量跨块可见的既有行为。
    /// 但**同名形参的歧义不能靠这张表**（实测：DepthOnly 与 DepthNormalsOnly 的 "input"
    /// 字段集不同，并集让 4 个函数的 "input." 全部补出同一组字段），所以另外合并
    /// <see cref="HlslDocumentIndex.VariableScopes"/>：把每条的偏移按 baseOffset 换算成
    /// 文档绝对坐标，让补全能按光标所在作用域选中最内层的那条声明。
    /// </remarks>
    private static void Merge(HlslDocumentIndex into, HlslDocumentIndex from, int baseOffset)
    {
        foreach (var pair in from.VariablesToType)
        {
            into.SetVariable(pair.Key, pair.Value);
        }

        foreach (var scope in from.VariableScopes)
        {
            // baseOffset == 0（整篇兜底块）时原样并入，省掉一次逐条 with 表达式。
            if (baseOffset == 0)
            {
                into.AddVariableScope(scope);
                continue;
            }

            into.AddVariableScope(scope with
            {
                Offset = scope.Offset + baseOffset,
                // 全局作用域哨兵不参与换算（-1 / int.MaxValue 加基址会溢出或失去全局语义）。
                ScopeStart = scope.ScopeStart < 0 ? scope.ScopeStart : scope.ScopeStart + baseOffset,
                ScopeEnd = scope.ScopeEnd == int.MaxValue ? scope.ScopeEnd : scope.ScopeEnd + baseOffset,
            });
        }

        foreach (var pair in from.Structs)
        {
            var existing = into.GetOrAddStruct(pair.Key);
            foreach (var field in pair.Value.Fields)
            {
                if (!existing.Fields.Contains(field))
                {
                    existing.Fields.Add(field);
                }
            }

            // 方法也要合并：它与字段走的是同一条「多块拼成整篇」的路径，
            // 只并字段会让整篇索引里的结构体方法凭空消失（成员补全只剩字段）。
            foreach (var method in pair.Value.Methods)
            {
                if (!existing.Methods.Contains(method))
                {
                    existing.Methods.Add(method);
                }
            }
        }

        // 声明表也必须合并：宏只存在于这张表里（VariablesToType 与 Structs 都不含它），
        // 不合并的话「整篇文档索引」里一个宏都没有 —— 本文件写的 #define 永远补不出来。
        // 逐条去重：同名声明本就允许 1→N（重载），但重复项会让 F12 候选与文档大纲出现重条。
        foreach (var pair in from.Declarations)
        {
            if (!into.Declarations.TryGetValue(pair.Key, out var target))
            {
                foreach (var decl in pair.Value)
                {
                    into.AddDeclaration(decl);
                }

                continue;
            }

            foreach (var decl in pair.Value)
            {
                if (!target.Contains(decl))
                {
                    into.AddDeclaration(decl);
                }
            }
        }
    }

    /// <summary>
    /// 前缀匹配。走 span 形态而不是 string.StartsWith：后者每次调用都要过一次
    /// 参数校验与比较器分派，而闭包候选每次请求要滤上千个名字，这点开销会累积成
    /// 主要成本。span 版本能被 JIT 内联，实测快一倍多。
    /// </summary>
    private static bool Matches(string candidate, string prefix) => MatchesSpan(candidate, prefix);

    private static bool IsIdentifierChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
}

/// <summary>IntelliSense 可调参数。</summary>
public sealed class IntelliSenseOptions
{
    /// <summary>伪文档路径（模块 1 切片器要求一个路径才能生成 TargetUri）。</summary>
    public string DocumentPath { get; init; } = "<intellisense>";
}
