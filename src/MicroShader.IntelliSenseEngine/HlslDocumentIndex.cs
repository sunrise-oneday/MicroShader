using System.Buffers;
using System.Collections.Frozen;
using System.Text;

namespace MicroShader.IntelliSenseEngine;

/// <summary>一个结构体字段。</summary>
/// <remarks>
/// 名字偏移以「索引所属的那段块正文」为基准（与 HlslDecl 同一口径），不是相对结构体花括号。
/// 消费侧要用块起点加它来换算行列，基准一旦不统一，字段会整体前移到块首之前的位置上。
/// </remarks>
public readonly record struct HlslField(string Type, string Name, int Offset = 0);

/// <summary>一个结构体成员函数。</summary>
/// <remarks>
/// 只用于成员补全的签名展示，不参与导航：方法名与形参都不需要落点。
/// Parameters 是规范化后的形参列表（续行折成单行、限长），不是原始切片 ——
/// 索引会被缓存跨请求复用，原始文本里的换行与缩进留在候选里只会把列表撑乱。
/// </remarks>
public readonly record struct HlslMethod(string ReturnType, string Name, string Parameters);

/// <summary>一个结构体声明。</summary>
public sealed class HlslStruct
{
    public required string Name { get; init; }

    /// <summary>结构体名在原文中的字符偏移（用于导航定位）。</summary>
    public int NameOffset { get; init; }

    /// <summary>字段（按出现顺序，已去重）。</summary>
    public List<HlslField> Fields { get; } = new(8);

    /// <summary>成员函数（按出现顺序，已去重）。</summary>
    /// <remarks>
    /// 与字段分开存而不是给 HlslField 加一个种类标记：字段带名字偏移、要参与
    /// F12 与成员写入点匹配，方法只有名字与签名，两者的消费路径完全不同。
    /// </remarks>
    public List<HlslMethod> Methods { get; } = new(2);
}

/// <summary>
/// 单篇文档的 HLSL 符号索引：结构体定义 + 「变量/参数/字段 → 类型」声明表。
/// </summary>
/// <remarks>
/// "为什么不做 AST"：补全必须能在「代码正写到一半」时给出结果（缺分号、括号不配对、
/// 结构体改到一半）。完整 AST 在这时只会整体失败。<see cref="Build"/> 因此是"容错分词"。
/// "2026-09-26 真实语料回归后的规则重写"：旧实现只认「相邻的 类型 token + 标识符」这一条，
/// 于是把"函数/宏调用的实参"也登记成了变量（"GetAdditionalLight(i, positionWS)" 让
/// "i → GetAdditionalLight"）。用户真实手写 shader 实测：79 条登记里只有 2 条是真结构体字段，
/// 41 条是这类误登记 —— 扁平表又是 last-write-wins，真实声明被整体覆盖，成员补全几乎全归零。
/// 现在改为一个"极小的声明状态机"，四条关键规则：
///
/// "类型后面紧跟左括号 → 那是函数定义或调用，不是变量声明"（R1）。
/// "冒号语义标注整段跳过"（": SV_POSITION" / ": register(t0)"）。
/// 旧实现会把标注里的 "SV_POSITION" 当成类型、把紧随其后的 "half3" 当成字段名（R3）。
/// "尖括号模板实参算类型的一部分"："StructuredBuffer&lt;Varyings&gt; gBuf;"
/// 登记成 "gBuf → StructuredBuffer"，且 "Varyings" 不再被登记成变量（R5）。
/// "声明符列表"："T a, b, c;" 三个都登记（旧实现只登记第一个）。
///
/// "唯一刻意保留的「宏声明式」例外"：Unity 的 "TEXTURE2D(_BaseTexture);" /
/// "SAMPLER(sampler_BaseTexture);" 在语法上就是一次宏调用。规则 1 会把它们一并丢掉，
/// 而这两个名字是作者天天要补全的。因此额外识别一种窄形态：
/// "全大写宏名 + 括号内恰好一个纯标识符 + 右括号后紧跟分号或逗号"
/// → 登记「实参 → 宏名」。多实参的宏（"SAMPLE_TEXTURE2D_LOD(...)"）不会被误判。
/// "已知边界（如实标注）"：这是 "AST-less 启发式"（详设 v2.0 第 10 条）——
/// 类型定义在 include 的头文件里时，本索引看不到该结构体，此时成员补全会返回「无结果」而不是猜。
/// 检索 include 依赖树的成本远超 5ms 配额，故明确降级。
/// </remarks>
public sealed class HlslDocumentIndex
{
    /// <summary>HLSL 关键字与声明修饰符：既不是类型名，也不是变量名。</summary>
    /// <remarks>
    /// "static" / "const" / "uniform" / "in" / "out" / "inout" 等修饰符
    /// 必须在这里，否则 "out TOutput output" 这种形参会因为 "out" 被当成类型而解错。
    /// </remarks>
    private static readonly FrozenSet<string> Keywords = new[]
    {
        "if", "else", "for", "while", "do", "switch", "case", "default", "break", "continue",
        "return", "discard", "goto", "struct", "class", "enum", "namespace", "typedef", "using",
        "static", "const", "uniform", "volatile", "inline", "precise", "groupshared", "shared",
        "extern", "export", "in", "out", "inout", "linear", "centroid", "nointerpolation",
        "noperspective", "sample", "snorm", "unorm", "row_major", "column_major",
        "true", "false", "new", "delete", "this", "sizeof", "cbuffer", "tbuffer",

        // Unity 的 cbuffer 宏：它们是宏而不是类型。若被当成类型，紧随其后的
        // StructuredBuffer<float3> _Xxx; 会被吃成「名字」，整条声明就丢了（实测过）。
        "CBUFFER_START", "CBUFFER_END",

        // GLSL 关键字与限定符：复用同一套 C 系声明扫描时不能被误当成类型或变量名。
        "layout", "precision", "highp", "mediump", "lowp", "attribute", "varying",
        "invariant", "flat", "smooth", "coherent", "restrict", "readonly", "writeonly",
        "subroutine", "atomic_uint", "common", "partition", "active",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>关键字的「替身查找」：用 span 直接查，避免对每个 token 都 ToString 分配。</summary>
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KeywordLookup =
        Keywords.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>
    /// Unity 的「声明式宏」白名单："TEXTURE2D(_Tex);" / "SAMPLER(sampler_Tex);" 这类
    /// 语法上是宏调用、语义上却是声明的写法。
    /// </summary>
    /// <remarks>
    /// "刻意用白名单而不是「全大写即声明宏」"：URP 里 "UNITY_SETUP_INSTANCE_ID(input);" /
    /// "UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);" 同样是「全大写 + 单个标识符实参 + 分号」的形态，
    /// 一旦按形态匹配就会把形参 "input" 覆盖成 "UNITY_SETUP_INSTANCE_ID" ——
    /// 正是本轮要修的那一类误登记。白名单之外一律不猜。
    /// </remarks>
    private static readonly FrozenSet<string> DeclarationMacros = new[]
    {
        "TEXTURE2D", "TEXTURE2D_ARRAY", "TEXTURE2DMS", "TEXTURE2DMS_ARRAY",
        "TEXTURE3D", "TEXTURECUBE", "TEXTURECUBE_ARRAY",
        "TEXTURE2D_X", "TEXTURE2D_X_FLOAT", "SAMPLER", "SAMPLER_X",
        "UNITY_BARE_SAMPLER",
        "UNITY_DECLARE_TEX2D", "UNITY_DECLARE_TEX2DARRAY", "UNITY_DECLARE_TEXCUBE",
        "UNITY_DECLARE_TEX2D_NOSAMPLER",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> DeclarationMacroLookup =
        DeclarationMacros.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>标识符正文允许的字符：ASCII 字母、数字与下划线。</summary>
    /// <remarks>
    /// 与 <see cref="IsIdentifierChar"/> 同一口径（只认 ASCII），但用 SearchValues 做向量化查找：
    /// 整篇 HLSL 要切几万个 token，逐个字符比较是这条扫描的主开销。
    /// </remarks>
    internal static readonly SearchValues<char> IdentifierChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");

    /// <summary>行内空白：空格与制表符。pragma 行、宏指令行的前导与中间空白都只含这两个。</summary>
    internal static readonly SearchValues<char> Spaces =
        SearchValues.Create(" \t");

    /// <summary>换行符：统一按 '\n' 切行，'\r' 留在行内不单独处理。</summary>
    internal static readonly SearchValues<char> LineBreak =
        SearchValues.Create("\n");

    private readonly Dictionary<string, HlslStruct> _structs = new(4, StringComparer.Ordinal);
    private readonly Dictionary<string, string> _variablesToType = new(96, StringComparer.Ordinal);

    // 「标识符 → 类型」声明连同作用域区间，按声明出现顺序追加。
    // 与 _variablesToType 并存是刻意的：后者是「跨块并集 + last-write-wins」，
    // 供补全在作用域解析未命中时兜底（HLSLINCLUDE 里的全局量要跨块可见）；
    // 前者解决「同名形参在不同 Pass 里类型不同」——按光标所在作用域选最内层的那条。
    private readonly List<HlslVariableScope> _variableScopes = new(64);

    // 名字 → 全部声明，1 对多。HLSL/URP 的重载与同名极多（实测函数名跨文件重复 41/984、宏名 177/1162），
    // 若压成 1 对 1，F12 必然跳错重载，所以这里保留全部候选，由导航侧按距离与 include 顺序排序。
    private readonly Dictionary<string, List<HlslDecl>> _declarations = new(128, StringComparer.Ordinal);

    // 类型名字符串池：同一 Build 调用内避免为重复类型名（float4/half3 等）创建多个 string 对象。
    private readonly Dictionary<string, string> _typePool = new(16, StringComparer.Ordinal);

    // 宏可见性事件流：#define 与 #undef 按出现顺序记录。跨文件合并必须按 include 顺序连 #undef 一起求值，
    // 不能只存每个文件的最终状态——同一文件里可能是 定义A、取消A、再定义A。
    private readonly List<HlslMacroOp> _macroOps = new(48);

    public IReadOnlyDictionary<string, HlslStruct> Structs => _structs;

    public IReadOnlyDictionary<string, string> VariablesToType => _variablesToType;

    /// <summary>补全热路径用的具体字典视图（避免接口枚举器装箱）。</summary>
    internal Dictionary<string, HlslStruct> StructsMap => _structs;

    /// <summary>补全热路径用的具体字典视图（避免接口枚举器装箱）。</summary>
    internal Dictionary<string, string> VariablesToTypeMap => _variablesToType;

    /// <summary>
    /// 带作用域的「标识符 → 类型」声明（按出现顺序）。成员补全优先用它解析基变量类型。
    /// </summary>
    public IReadOnlyList<HlslVariableScope> VariableScopes => _variableScopes;

    /// <summary>
    /// 名字 → 全部声明。补全不消费它，F12 导航与文档大纲消费。
    /// </summary>
    public IReadOnlyDictionary<string, List<HlslDecl>> Declarations => _declarations;

    /// <summary>补全热路径用的具体字典视图（避免接口枚举器装箱）。</summary>
    internal Dictionary<string, List<HlslDecl>> DeclarationsMap => _declarations;

    /// <summary>宏可见性事件流（#define / #undef，按出现顺序）。</summary>
    public IReadOnlyList<HlslMacroOp> MacroOps => _macroOps;

    /// <summary>登记一条符号声明（1 对多追加）。</summary>
    internal void AddDeclaration(HlslDecl decl)
    {
        if (!_declarations.TryGetValue(decl.Name, out var list))
        {
            list = [];
            _declarations[decl.Name] = list;
        }

        list.Add(decl);
    }

    /// <summary>登记一条宏事件（#define 或 #undef）。</summary>
    internal void AddMacroOp(HlslMacroOp op) => _macroOps.Add(op);

    /// <summary>合并用：把一个文件的宏事件流按顺序并入本索引。</summary>
    internal void ApplyMacroOps(IReadOnlyList<HlslMacroOp> ops)
    {
        foreach (var op in ops)
        {
            _macroOps.Add(op);
        }
    }

    /// <summary>合并用：写入/覆盖一条「标识符 → 类型」。</summary>
    internal void SetVariable(string name, string type) => _variablesToType[name] = type;

    /// <summary>合并用：追加一条带作用域的声明（偏移已由调用方换算成文档绝对坐标）。</summary>
    internal void AddVariableScope(HlslVariableScope scope) => _variableScopes.Add(scope);

    /// <summary>合并用：取或新建一个结构体条目；后到的带位置条目负责补齐偏移。</summary>
    internal HlslStruct GetOrAddStruct(string name, int nameOffset = 0)
    {
        if (!_structs.TryGetValue(name, out var found))
        {
            found = new HlslStruct { Name = name, NameOffset = nameOffset };
            _structs[name] = found;
        }
        else if (found.NameOffset == 0 && nameOffset > 0)
        {
            // 跨文件合并时先到的可能是没带位置的合并副本，这里把位置补上。
            var merged = new HlslStruct { Name = found.Name, NameOffset = nameOffset };
            merged.Fields.AddRange(found.Fields);
            merged.Methods.AddRange(found.Methods);
            _structs[name] = merged;
        }

        return _structs[name];
    }

    /// <summary>解析 HLSL 片段里的结构体与变量声明。</summary>
    /// <param name="hlsl">待扫描的 HLSL 片段。</param>
    /// <param name="interner">
    /// 缓存作用域的字符串去重表（由 <see cref="HlslBlockIndexCache"/> 注入）。
    /// 传入后，标识符（name/detail）只保留一个 <see cref="string"/> 实例，
    /// 256 个块索引里重复的 "positionCS" 等不再各存一份（实测省 ~774 KB 驻留）。
    /// 传 null 退化为不去重（独立调用路径：探针、测试）。
    /// </param>
    public static HlslDocumentIndex Build(ReadOnlySpan<char> hlsl, StringInterner? interner = null)
    {
        var index = new HlslDocumentIndex();
        var sink = new DocumentSink(index, interner);
        ScanDeclarations(hlsl, 0, 0, ref sink);
        index.BuildVariableScopes(hlsl);
        index.Trim();
        return index;
    }

    /// <summary>
    /// 构建/合并完成后收紧所有容器到实际条目数，释放预分配的空槽。
    /// </summary>
    /// <remarks>
    /// "为什么在 Build 末尾调"：构造函数为了减少 Dictionary 扩容抖动预分配了较大容量
    /// （_variablesToType cap=96、_declarations cap=128 等）。构建完成后这些空槽会一直驻留
    /// 在缓存里——实测每索引预分配 9,324 B，256 条缓存就占 2.3 MB 纯空槽。
    /// TrimExcess 把内部数组缩到恰好容纳实际条目数，驻留减半且不影响构建速度。
    /// </remarks>
    internal void Trim()
    {
        // 先收紧内层 List，再收紧外层 Dictionary。
        foreach (var list in _declarations.Values)
            list.TrimExcess();
        _declarations.TrimExcess();

        foreach (var s in _structs.Values)
            s.Fields.TrimExcess();
        _structs.TrimExcess();

        _variablesToType.TrimExcess();
        _variableScopes.TrimExcess();
        _typePool.TrimExcess();
        _macroOps.TrimExcess();
    }

    // ───────────────────────── 变量作用域解析 ─────────────────────────

    /// <summary>
    /// 给每条变量声明回填作用域区间。
    /// </summary>
    /// <remarks>
    /// "为什么必须单独一趟"：<see cref="ScanDeclarations"/> 是单趟线性状态机，只上报「depth 数字」，
    /// 不上报「哪一对花括号」。而作用域解析要的是后者 —— 同一个 depth 在不同位置可以属于不同的块
    /// （两个相邻函数体都是 depth==1）。
    /// "未被任何花括号包含"的声明（全局量，以及所有函数形参 —— 形参写在函数体的 '{' 之前）
    /// 一律记为全局作用域。形参靠 <see cref="TryResolveVariableType"/> 的「取 Offset 最大者」
    /// tie-break 选中：函数体内的查询位置一定晚于该形参的声明位置。
    /// "未闭合的 '{'"视为延伸到片段末尾 —— 代码正写到一半时这是常态，
    /// 不这么处理会让最后半个函数体里的变量全部掉进全局作用域。
    /// </remarks>
    private void BuildVariableScopes(ReadOnlySpan<char> hlsl)
    {
        if (_variableScopes.Count == 0)
        {
            return;
        }

        var pairs = BuildBracePairs(hlsl);
        for (var i = 0; i < _variableScopes.Count; i++)
        {
            var scope = _variableScopes[i];
            var (start, end) = EnclosingScope(pairs, scope.Offset);
            _variableScopes[i] = scope with { ScopeStart = start, ScopeEnd = end };
        }
    }

    /// <summary>花括号配对表：按左括号位置升序。跳过注释、字符串与预处理指令行（与 TrySkipTrivia 同口径）。</summary>
    private static List<(int Open, int Close)> BuildBracePairs(ReadOnlySpan<char> hlsl)
    {
        var pairs = new List<(int Open, int Close)>(32);
        if (hlsl.IsEmpty)
        {
            return pairs;
        }

        var opens = new List<int>(32);
        var atLineStart = true;
        var i = 0;

        while (i < hlsl.Length)
        {
            var c = hlsl[i];

            if (c == (char)10)
            {
                atLineStart = true;
                i++;
                continue;
            }

            if (atLineStart)
            {
                if (c == ' ' || c == (char)9 || c == (char)13)
                {
                    i++;
                    continue;
                }

                atLineStart = false;

                // '#' 只可能是指令：宏体里可能出现 '{' '}'（如 "#define FOO {1,2}"），
                // 不整行跳过会把宏体里的花括号算进配对表，让作用域整体错位。
                if (c == '#')
                {
                    i = SkipDirectiveLine(hlsl, i);
                    continue;
                }
            }

            switch (c)
            {
                case '/':
                    if (i + 1 < hlsl.Length && hlsl[i + 1] == '/')
                    {
                        var nl = hlsl[i..].IndexOfAny(LineBreak);
                        i = nl < 0 ? hlsl.Length : i + nl;
                        break;
                    }

                    if (i + 1 < hlsl.Length && hlsl[i + 1] == '*')
                    {
                        i += 2;
                        while (i + 1 < hlsl.Length && !(hlsl[i] == '*' && hlsl[i + 1] == '/'))
                        {
                            i++;
                        }

                        i = Math.Min(hlsl.Length, i + 2);
                        break;
                    }

                    i++;
                    break;

                case '"':
                    i++;
                    while (i < hlsl.Length && hlsl[i] != '"')
                    {
                        i += hlsl[i] == (char)92 ? 2 : 1;
                    }

                    i = Math.Min(hlsl.Length, i + 1);
                    break;

                case '{':
                    opens.Add(i);
                    i++;
                    break;

                case '}':
                    if (opens.Count > 0)
                    {
                        var open = opens[^1];
                        opens.RemoveAt(opens.Count - 1);
                        pairs.Add((open, i));
                    }

                    i++;
                    break;

                default:
                    i++;
                    break;
            }
        }

        // 未闭合的 '{' 延伸到片段末尾。
        for (var k = opens.Count - 1; k >= 0; k--)
        {
            pairs.Add((opens[k], hlsl.Length));
        }

        pairs.Sort(static (left, right) => left.Open.CompareTo(right.Open));
        return pairs;
    }

    /// <summary>跳过一条预处理指令（含反斜杠续行），返回行尾 '\n' 的位置或片段长度。</summary>
    private static int SkipDirectiveLine(ReadOnlySpan<char> hlsl, int head)
    {
        var end = head;

        while (true)
        {
            var nl = hlsl[end..].IndexOf((char)10);
            if (nl < 0)
            {
                return hlsl.Length;
            }

            var lineEnd = end + nl;

            // 续行判定：行尾（忽略尾随空白与 '\r'）是反斜杠。
            var back = lineEnd;
            while (back > head && (hlsl[back - 1] == ' ' || hlsl[back - 1] == (char)9 || hlsl[back - 1] == (char)13))
            {
                back--;
            }

            if (back > head && hlsl[back - 1] == (char)92)
            {
                end = lineEnd + 1;
                continue;
            }

            return lineEnd;
        }
    }

    /// <summary>取包含 offset 的最内层花括号配对；没有则返回全局作用域哨兵。</summary>
    private static (int Start, int End) EnclosingScope(List<(int Open, int Close)> pairs, int offset)
    {
        // pairs 按 Open 升序 → 倒序找到的第一个「包含 offset」就是 Open 最大者，即最内层。
        for (var i = pairs.Count - 1; i >= 0; i--)
        {
            if (pairs[i].Open <= offset && offset <= pairs[i].Close)
            {
                return (pairs[i].Open, pairs[i].Close);
            }
        }

        return (HlslVariableScope.GlobalScopeStart, HlslVariableScope.GlobalScopeEnd);
    }

    /// <summary>
    /// 按「光标位置」解析标识符的类型：取作用域包含该位置、且最内层的那条声明。
    /// </summary>
    /// <param name="position">光标在文档里的绝对字符偏移（UTF-16 code unit，与 LSP 出口同口径）。</param>
    /// <returns>命中返回 true 并给出类型名；没有任何作用域包含该位置时返回 false，交给扁平表兜底。</returns>
    /// <remarks>
    /// "两条硬约束"：① 声明必须先于使用（Offset &lt;= position）—— 否则同块里后面函数的形参
    /// 会盖住当前函数的形参；② 作用域必须包含查询位置 —— 否则别的 Pass 里的同名局部量会串进来。
    /// "tie-break"：同一作用域内取 Offset 最大者（最近声明）。函数形参被记为全局作用域，
    /// 但「函数体内查询位置一定晚于该形参声明」，靠这条就能选中正确的形参。
    /// </remarks>
    public bool TryResolveVariableType(string name, int position, out string type)
    {
        type = string.Empty;

        var best = -1;
        var bestScopeStart = int.MinValue;
        var bestOffset = int.MinValue;

        for (var i = 0; i < _variableScopes.Count; i++)
        {
            var scope = _variableScopes[i];
            if (!string.Equals(scope.Name, name, StringComparison.Ordinal))
            {
                continue;
            }

            if (scope.Offset > position || position < scope.ScopeStart || position > scope.ScopeEnd)
            {
                continue;
            }

            if (scope.ScopeStart < bestScopeStart
                || (scope.ScopeStart == bestScopeStart && scope.Offset <= bestOffset))
            {
                continue;
            }

            best = i;
            bestScopeStart = scope.ScopeStart;
            bestOffset = scope.Offset;
        }

        if (best < 0)
        {
            return false;
        }

        type = _variableScopes[best].Type;
        return true;
    }

    // ───────────────────────────── 声明接收端 ─────────────────────────────

    /// <summary>声明扫描器的输出端。两种消费者：整篇文档索引、单个结构体的字段表。</summary>
    private interface IDeclarationSink
    {
        /// <summary>缓存作用域的字符串去重表；无缓存时为 null（独立调用路径）。</summary>
        StringInterner? Interner { get; }

        /// <summary>该 token 是否可以充当类型名（内建类型，或本文件已声明的结构体名）。</summary>
        bool IsTypeName(ReadOnlySpan<char> token);

        /// <summary>在指定深度层登记一条声明。nameOffset 是名字 token 在文本里的绝对偏移。</summary>
        void OnDeclaration(int depth, ReadOnlySpan<char> type, ReadOnlySpan<char> name, int nameOffset);

        /// <summary>
        /// 登记一个函数定义（类型名后紧跟左括号且不是调用）。
        /// arity 为形参个数；parameters 是括号内的原始切片，供结构体方法展示签名用。
        /// </summary>
        void OnFunction(
            int depth,
            ReadOnlySpan<char> returnType,
            ReadOnlySpan<char> name,
            int nameOffset,
            int arity,
            ReadOnlySpan<char> parameters);

        /// <summary>
        /// 发现一个结构体定义，给出其名、名偏移与花括号内正文。
        /// </summary>
        /// <param name="bodyOffset">正文在文档中的绝对起点：正文是子切片，递归扫描时必须以它续接偏移基准。</param>
        void OnStructBody(ReadOnlySpan<char> name, int nameOffset, ReadOnlySpan<char> body, int bodyOffset);

        /// <summary>发现一条 #define 宏（只由整篇文档接收端收集）。</summary>
        void OnMacro(HlslMacro macro);

        /// <summary>发现一条宏可见性事件（#define 或 #undef）。</summary>
        void OnMacroOp(HlslMacroOp op);
    }

    /// <summary>整篇文档的接收端：变量表 + 结构体表（结构体正文单独递归扫描）。</summary>
    private struct DocumentSink(HlslDocumentIndex index, StringInterner? interner) : IDeclarationSink
    {
        private readonly HlslDocumentIndex _index = index;
        private readonly StringInterner? _interner = interner;

        private readonly Dictionary<string, HlslStruct>.AlternateLookup<ReadOnlySpan<char>> _structs =
            index._structs.GetAlternateLookup<ReadOnlySpan<char>>();

        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _typePool =
            index._typePool.GetAlternateLookup<ReadOnlySpan<char>>();

        /// <summary>去重一个标识符：有 interner 走缓存作用域表，否则退化为 ToString。</summary>
        private string InternName(ReadOnlySpan<char> token) => _interner is { } t ? t.Intern(token) : token.ToString();

        public StringInterner? Interner => _interner;

        public bool IsTypeName(ReadOnlySpan<char> token)
        {
            if (HlslTypes.LooksLikeType(token))
            {
                return true;
            }

            // 小写开头的自定义结构体（v2f / appdata / fragOutput）。用替身查找避免逐 token 分配字符串。
            return _index._structs.Count > 0 && _structs.ContainsKey(token);
        }

        public void OnDeclaration(int depth, ReadOnlySpan<char> type, ReadOnlySpan<char> name, int nameOffset)
        {
            var nameText = InternName(name);
            if (!_typePool.TryGetValue(type, out var typeText))
            {
                typeText = _interner is { } t ? t.Intern(type) : type.ToString();
                _index._typePool[typeText] = typeText;
            }

            _index._variablesToType[nameText] = typeText;
            _index.AddDeclaration(new HlslDecl(HlslDeclKind.Variable, nameText, typeText, nameOffset, name.Length));

            // 作用域区间此刻还拿不到（要等整段扫完建花括号配对表），先占位、末尾统一回填。
            _index._variableScopes.Add(new HlslVariableScope(nameText, typeText, nameOffset, 0, 0));
        }

        // 函数定义只进声明表，绝不进变量表——那是 R1 修掉的那类误登记
        // （GetAdditionalLight(i, ...) 曾让形参 i 的类型绑定被函数名覆盖）。
        public void OnFunction(
            int depth,
            ReadOnlySpan<char> returnType,
            ReadOnlySpan<char> name,
            int nameOffset,
            int arity,
            ReadOnlySpan<char> parameters)
        {
            if (!_typePool.TryGetValue(returnType, out var retType))
            {
                retType = _interner is { } t ? t.Intern(returnType) : returnType.ToString();
                _index._typePool[retType] = retType;
            }

            // 参数列表供签名帮助用：与结构体方法同一套归一化与去重。
            var rawParameters = NormalizeParameters(parameters);
            var parametersText = _interner is { } ti ? ti.Intern(rawParameters) : rawParameters;

            _index.AddDeclaration(new HlslDecl(
                HlslDeclKind.Function,
                InternName(name),
                retType,
                nameOffset,
                name.Length,
                arity,
                parametersText));
        }

        public void OnStructBody(ReadOnlySpan<char> name, int nameOffset, ReadOnlySpan<char> body, int bodyOffset)
        {
            if (name.IsEmpty)
            {
                return;
            }

            var structName = InternName(name);
            var declared = _index.GetOrAddStruct(structName, nameOffset);
            _index.AddDeclaration(new HlslDecl(HlslDeclKind.Struct, structName, "struct", nameOffset, name.Length));

            var fieldSink = new FieldSink(declared, _index, _interner);

            // 正文从结构体自己的第一层开始：字段永远出现在 depth == 1。
            // 正文是子切片，偏移基准必须续接正文的绝对起点，否则字段位置会整体前移到块首。
            ScanDeclarations(body, 1, bodyOffset, ref fieldSink);
        }

        public void OnMacro(HlslMacro macro)
        {
            _index.AddDeclaration(new HlslDecl(
                HlslDeclKind.Macro, macro.Name, macro.Body, macro.Offset, macro.Length, macro.Arity));
        }

        public void OnMacroOp(HlslMacroOp op) => _index.AddMacroOp(op);
    }

    /// <summary>单个结构体正文的接收端：只收 depth == 1 的字段。</summary>
    private struct FieldSink(HlslStruct target, HlslDocumentIndex index, StringInterner? interner) : IDeclarationSink
    {
        private readonly HlslStruct _target = target;
        private readonly HlslDocumentIndex _index = index;
        private readonly StringInterner? _interner = interner;

        /// 结构体正文里的函数声明，形参会以同样的「类型 + 名字」形态逐个报进来。
        /// OnFunction 已经给出形参个数，这里按个数把它们跳掉，否则 uv、lod、dpdx 这类
        /// 形参会混进字段表，补全时给出根本不存在的成员。
        private int _pendingParameterDeclarations;

        private readonly Dictionary<string, HlslStruct>.AlternateLookup<ReadOnlySpan<char>> _structs =
            index._structs.GetAlternateLookup<ReadOnlySpan<char>>();

        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _typePool =
            index._typePool.GetAlternateLookup<ReadOnlySpan<char>>();

        /// <summary>去重一个标识符：有 interner 走缓存作用域表，否则退化为 ToString。</summary>
        private string InternName(ReadOnlySpan<char> token) => _interner is { } t ? t.Intern(token) : token.ToString();

        public StringInterner? Interner => _interner;

        public bool IsTypeName(ReadOnlySpan<char> token)
        {
            if (HlslTypes.LooksLikeType(token))
            {
                return true;
            }

            return _index._structs.Count > 0 && _structs.ContainsKey(token);
        }

        public void OnDeclaration(int depth, ReadOnlySpan<char> type, ReadOnlySpan<char> name, int nameOffset)
        {
            if (depth != 1)
            {
                return;
            }

            // 紧跟在函数名之后的这几个声明是形参，不是字段。
            if (_pendingParameterDeclarations > 0)
            {
                _pendingParameterDeclarations--;
                return;
            }

            var fieldName = InternName(name);
            foreach (var existing in _target.Fields)
            {
                if (existing.Name.Equals(fieldName, StringComparison.Ordinal))
                {
                    return;
                }
            }

            if (!_typePool.TryGetValue(type, out var fieldType))
            {
                fieldType = _interner is { } t ? t.Intern(type) : type.ToString();
                _index._typePool[fieldType] = fieldType;
            }
            var field = new HlslField(fieldType, fieldName, nameOffset);
            _target.Fields.Add(field);
            _index.AddDeclaration(new HlslDecl(HlslDeclKind.Field, fieldName, field.Type, nameOffset, name.Length));
        }

        // 结构体正文里的函数不进变量表，但它是成员补全要展示的方法：名字与签名都要收。
        // 同时记住形参个数：接下来报进来的那几个声明是形参，必须跳掉。
        public void OnFunction(
            int depth,
            ReadOnlySpan<char> returnType,
            ReadOnlySpan<char> name,
            int nameOffset,
            int arity,
            ReadOnlySpan<char> parameters)
        {
            if (depth != 1)
            {
                return;
            }

            _pendingParameterDeclarations = arity;

            var methodName = InternName(name);
            foreach (var existing in _target.Methods)
            {
                if (existing.Name.Equals(methodName, StringComparison.Ordinal))
                {
                    return;
                }
            }

            if (!_typePool.TryGetValue(returnType, out var returnTypeText))
            {
                returnTypeText = _interner is { } t ? t.Intern(returnType) : returnType.ToString();
                _index._typePool[returnTypeText] = returnTypeText;
            }

            // 参数列表可能带换行与缩进（多行签名），统一压成单行紧凑形态；
            // 同一个签名在包里高度重复，走 interner 只留一份。
            var rawParameters = NormalizeParameters(parameters);
            var parametersText = _interner is { } ti ? ti.Intern(rawParameters) : rawParameters;

            _target.Methods.Add(new HlslMethod(returnTypeText, methodName, parametersText));
        }

        /// <summary>结构体正文里的嵌套结构体不参与字段收集（与旧实现一致）。</summary>
        public void OnStructBody(ReadOnlySpan<char> name, int nameOffset, ReadOnlySpan<char> body, int bodyOffset)
        {
        }

        // 宏不可能定义在结构体体内，这里不收集。
        public void OnMacro(HlslMacro macro)
        {
        }

        public void OnMacroOp(HlslMacroOp op)
        {
        }
    }

// ───────────────────────────── 声明扫描器 ─────────────────────────────

    private enum DeclState
    {
        /// <summary>不在声明中。</summary>
        Idle = 0,

        /// <summary>刚读到类型名，下一个标识符就是被声明的名字。</summary>
        AfterType = 1,

        /// <summary>刚登记完一个名字，可能出现「语义标注 / 数组 / 初值 / 下一个声明符」。</summary>
        AfterName = 2,

        /// <summary>刚读到声明符列表里的逗号：下一个标识符可能是新类型，也可能是同类型的下一个名字。</summary>
        AfterComma = 3,
    }

    /// <summary>
    /// 容错声明扫描：单趟线性推进，遇到任何无法理解的字符都跳过并继续。
    /// </summary>
    /// <param name="hlsl">待扫描的 HLSL 片段。</param>
    /// <param name="baseDepth">起始花括号深度（结构体正文从 1 开始）。</param>
    /// <param name="baseOffset">
    /// 传入片段在所属文档里的绝对起点。上报给接收端的偏移必须是文档内绝对偏移，
    /// 因为消费侧（F12 / 大纲）拿到的是整块文本的行首表；结构体正文是子切片，基准不续接就会整体前移。
    /// </param>
    /// <param name="sink">声明接收端。</param>
    private static void ScanDeclarations<TSink>(ReadOnlySpan<char> hlsl, int baseDepth, int baseOffset, ref TSink sink)
        where TSink : IDeclarationSink
    {
        var i = 0;
        var depth = baseDepth;
        var state = DeclState.Idle;
        ReadOnlySpan<char> pendingType = default;

        while (i < hlsl.Length)
        {
            if (!TrySkipTrivia(hlsl, ref i) || i >= hlsl.Length)
            {
                return;
            }

            var c = hlsl[i];

            // 预处理指令整行跳过：否则 #define / #pragma 的正文会被当成声明。
            if (c == '#')
            {
                // #define / #undef 采集成宏事件流（F12 的宏别名解包依赖它）；其余指令整行跳过，
                // 否则 #define / #pragma 的正文会被当成声明。
                ScanPreprocessorDirective(hlsl, baseOffset, ref i, ref sink);
                continue;
            }

            if (IsIdentifierStart(c))
            {
                var start = i;

                // 从起点扫到第一个非标识符字符。起点本身必定在集合内，所以只有两种收尾：
                // 命中某个确定位置，或 -1 表示余下全是标识符（直接吃到片段末尾）。
                var stop = hlsl[start..].IndexOfAnyExcept(IdentifierChars);
                i = stop < 0 ? hlsl.Length : start + stop;

                var token = hlsl[start..i];

                if (token.SequenceEqual("struct") || token.SequenceEqual("class"))
                {
                    ScanStructDefinition(hlsl, baseOffset, ref i, ref sink);
                    state = DeclState.Idle;
                    pendingType = default;
                    continue;
                }

                if (KeywordLookup.Contains(token))
                {
                    state = DeclState.Idle;
                    pendingType = default;
                    continue;
                }

                switch (state)
                {
                    case DeclState.AfterType:
                        // 规则 1：类型后面直接跟左括号 → 函数定义或调用，不是变量声明。
                        // 调用（GetAdditionalLight(i, ...)）走的是下面左括号分支：那里的 token 是函数名本身，
                        // 而这里 token 是类型名之后紧跟括号的名字，即真正的函数定义。
                        var following = PeekNonTrivia(hlsl, i);
                        if (following >= 0 && hlsl[following] == '(')
                        {
                            // 形参区间要一并交给接收端：结构体的成员函数要用它拼签名。
                            // 括号配对只算一次，计数与切片共用同一个终点。
                            var close = Math.Min(MatchParen(hlsl, following), hlsl.Length);
                            var parametersStart = following + 1;
                            var parametersEnd = Math.Max(parametersStart, close);

                            // 只进声明表供 F12 用，绝不进变量表。
                            sink.OnFunction(
                                depth,
                                pendingType,
                                token,
                                baseOffset + start,
                                CountParameters(hlsl, following, close),
                                hlsl[parametersStart..Math.Min(parametersEnd, hlsl.Length)]);

                            state = DeclState.Idle;
                            pendingType = default;
                            continue;
                        }

                        // 类型名后面跟点号 → 这是表达式里的成员访问（如 OutMinMax.x），不是声明。
                        // 没有这条时，像 float Remap(float In, float2 InMinMax, ...) 这种
                        // 大写形参会让 InMinMax.x 里的 x 被登记成类型 InMinMax 的变量。
                        if (following >= 0 && hlsl[following] == '.')
                        {
                            state = DeclState.Idle;
                            pendingType = default;
                            continue;
                        }

                        sink.OnDeclaration(depth, pendingType, token, baseOffset + start);
                        state = DeclState.AfterName;
                        continue;

                    case DeclState.AfterName:
                        // 表达式里又冒出一个标识符（如相邻两个名字）→ 与声明无关。
                        state = DeclState.Idle;
                        pendingType = default;
                        continue;

                    case DeclState.AfterComma:
                        // 逗号后的标识符：后面还跟着一个标识符 → 它是新类型；否则是同类型的下一个名字。
                        if (sink.IsTypeName(token) && NextIsIdentifier(hlsl, i))
                        {
                            pendingType = token;
                            state = DeclState.AfterType;
                            continue;
                        }

                        sink.OnDeclaration(depth, pendingType, token, baseOffset + start);
                        state = DeclState.AfterName;
                        continue;

                    default:
                        if (sink.IsTypeName(token))
                        {
                            pendingType = token;
                            state = DeclState.AfterType;
                        }
                        else
                        {
                            state = DeclState.Idle;
                            pendingType = default;
                        }

                        continue;
                }
            }

            switch (c)
            {
                case '{':
                    depth++;
                    state = DeclState.Idle;
                    pendingType = default;
                    i++;
                    continue;

                case '}':
                    depth--;
                    state = DeclState.Idle;
                    pendingType = default;
                    i++;
                    continue;

                case '(':
                    // 类型名紧跟左括号：可能是 Unity 的声明式宏（TEXTURE2D(_Tex); / SAMPLER(sampler_Tex);），
                    // 也可能是普通调用（GetAdditionalLight(i, …) 的实参一律不登记）。
                    if (state == DeclState.AfterType)
                    {
                        var macroOpen = i;
                        if (TryRegisterMacroDeclaration(hlsl, depth, baseOffset, pendingType, ref macroOpen, ref sink))
                        {
                            i = macroOpen;
                            state = DeclState.Idle;
                            pendingType = default;
                            continue;
                        }
                    }

                    // 进入形参/实参列表：内部按普通声明继续扫（形参本身就是变量）。
                    state = DeclState.Idle;
                    pendingType = default;
                    i++;
                    continue;

                case ')':
                case ']':
                case '>':
                    state = DeclState.Idle;
                    pendingType = default;
                    i++;
                    continue;

                case ',':
                    state = state == DeclState.AfterName ? DeclState.AfterComma : DeclState.Idle;
                    i++;
                    continue;

                case ';':
                    state = DeclState.Idle;
                    pendingType = default;
                    i++;
                    continue;

                case ':':
                    // 规则 2：语义标注整段跳过（SV_POSITION / COLOR / register(t0)）。
                    state = SkipSemanticAnnotation(hlsl, ref i) == ','
                        ? DeclState.AfterComma
                        : DeclState.Idle;
                    pendingType = default;
                    continue;

                case '=':
                    // 类型名后面直接跟等号，说明前一个标识符其实是变量或表达式（OutAlpha = …），
                    // 不是类型。必须在这里清掉待定类型，否则右侧的调用会被当成「类型 + 函数名」
                    // 登记成一条假声明 —— 表现为 F12 把调用点也列成定义。
                    if (state == DeclState.AfterType)
                    {
                        state = DeclState.Idle;
                        pendingType = default;
                        i++;
                        continue;
                    }

                    if (state is DeclState.AfterName or DeclState.AfterComma)
                    {
                        state = SkipInitializer(hlsl, ref i) == ','
                            ? DeclState.AfterComma
                            : DeclState.Idle;
                        continue;
                    }

                    i++;
                    continue;

                case '<':
                    if (state == DeclState.AfterType)
                    {
                        // 规则 3：模板实参属于类型的一部分，pendingType 保持外层类型名。
                        i = SkipTemplateArguments(hlsl, i);
                        continue;
                    }

                    i++;
                    continue;

                case '[':
                    i = SkipBrackets(hlsl, i);
                    continue;

                case '.':
                    // 点号终结任何进行中的声明：名字后面跟点号一定是成员访问，不再是被声明的名字。
                    // 少这一条时，大写开头的变量会被当成类型名继续往后登记 ——
                    // 片元里的 CalculateComplementaryDitherFade(IN.positionWS, …) 让
                    // positionWS 被登记成「类型 IN 的变量」，F12 于是在这一行自己身上给一个候选。
                    state = DeclState.Idle;
                    pendingType = default;
                    i++;
                    continue;

                case '*':
                case '&':
                    i++;   // 指针/引用修饰：不改变当前状态
                    continue;

                default:
                    i++;
                    continue;
            }
        }
    }

/// <summary>扫描结构体定义：交出名字与正文，并把游标推到定义之后。</summary>
    private static void ScanStructDefinition<TSink>(ReadOnlySpan<char> hlsl, int baseOffset, ref int i, ref TSink sink)
        where TSink : IDeclarationSink
    {
        var p = PeekNonTrivia(hlsl, i);
        ReadOnlySpan<char> name = default;
        var nameOffset = 0;

        if (p >= 0 && IsIdentifierStart(hlsl[p]))
        {
            var end = p;
            var stop = hlsl[end..].IndexOfAnyExcept(IdentifierChars);
            end = stop < 0 ? hlsl.Length : end + stop;

            name = hlsl[p..end];
            nameOffset = baseOffset + p;
            i = end;
        }

        // 跳过继承列表与语义标注，找花括号
        var q = i;
        while (true)
        {
            if (!TrySkipTrivia(hlsl, ref q) || q >= hlsl.Length)
            {
                i = hlsl.Length;
                return;
            }

            if (hlsl[q] == '{')
            {
                break;
            }

            if (hlsl[q] == ';')
            {
                i = q + 1;   // 前置声明：无正文
                return;
            }

            q++;
        }

        var bodyStart = q + 1;
        var bodyEnd = MatchBrace(hlsl, q);
        sink.OnStructBody(
            name,
            nameOffset,
            hlsl[bodyStart..Math.Min(bodyEnd, hlsl.Length)],
            baseOffset + bodyStart);
        i = Math.Min(hlsl.Length, bodyEnd + 1);
    }

    /// <summary>
    /// 规则 1 的窄例外：识别 "TEXTURE2D(_BaseTexture);" / "SAMPLER(sampler_BaseTexture);"
    /// 这种「宏名 + 单个标识符实参 + 后随分号或逗号」的 Unity 声明式写法。
    /// </summary>
    /// <param name="open">入参为左括号位置，命中时被推到右括号之后。</param>
    /// <returns>是否命中并已登记。</returns>
    private static bool TryRegisterMacroDeclaration<TSink>(
        ReadOnlySpan<char> hlsl,
        int depth,
        int baseOffset,
        ReadOnlySpan<char> macroName,
        ref int open,
        ref TSink sink)
        where TSink : IDeclarationSink
    {
        // 只有白名单里的宏才按「声明」处理，形态匹配（全大写 + 单实参 + 分号）不足以判定。
        if (!DeclarationMacroLookup.Contains(macroName))
        {
            return false;
        }

        var close = MatchParen(hlsl, open);
        if (close >= hlsl.Length)
        {
            return false;
        }

        var after = PeekNonTrivia(hlsl, close + 1);
        if (after < 0 || (hlsl[after] != ';' && hlsl[after] != ','))
        {
            return false;
        }

        // 括号内必须恰好是一个纯标识符
        var argStart = PeekNonTrivia(hlsl, open + 1);
        if (argStart < 0 || argStart >= close || !IsIdentifierStart(hlsl[argStart]))
        {
            return false;
        }

        var argEnd = argStart;
        var argStop = hlsl[argEnd..].IndexOfAnyExcept(IdentifierChars);
        argEnd = argStop < 0 ? hlsl.Length : argEnd + argStop;

        if (PeekNonTrivia(hlsl, argEnd) != close)
        {
            return false;
        }

        sink.OnDeclaration(depth, macroName, hlsl[argStart..argEnd], baseOffset + argStart);
        open = close + 1;
        return true;
    }

    /// <summary>跳过冒号语义标注，返回把它终止掉的那个定界符。</summary>
    private static char SkipSemanticAnnotation(ReadOnlySpan<char> hlsl, ref int i)
    {
        i++;   // 吃掉冒号
        var paren = 0;
        var bracket = 0;

        while (i < hlsl.Length)
        {
            var c = hlsl[i];

            if (c == '(')
            {
                paren++;
            }
            else if (c == ')')
            {
                if (paren == 0)
                {
                    return ')';
                }

                paren--;
            }
            else if (c == '[')
            {
                bracket++;
            }
            else if (c == ']')
            {
                if (bracket == 0)
                {
                    return ']';
                }

                bracket--;
            }
            else if (paren == 0 && bracket == 0 && (c == ';' || c == ',' || c == '{' || c == '}'))
            {
                return c;
            }

            i++;
        }

        return (char)0;
    }

    /// <summary>跳过初值表达式，返回把它终止掉的那个定界符（逗号/分号/收尾括号）。</summary>
    private static char SkipInitializer(ReadOnlySpan<char> hlsl, ref int i)
    {
        i++;   // 吃掉等号
        var depth = 0;

        while (i < hlsl.Length)
        {
            var c = hlsl[i];

            if (c is '(' or '[' or '{')
            {
                depth++;
                i++;
                continue;
            }

            if (c is ')' or ']' or '}')
            {
                if (depth == 0)
                {
                    return c;
                }

                depth--;
                i++;
                continue;
            }

            if (depth == 0 && (c == ';' || c == ','))
            {
                return c;
            }

            i++;
        }

        return (char)0;
    }

/// <summary>跳过尖括号模板实参，返回右尖括号之后的位置。</summary>
    private static int SkipTemplateArguments(ReadOnlySpan<char> hlsl, int i)
    {
        var depth = 0;

        while (i < hlsl.Length)
        {
            var c = hlsl[i];

            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                depth--;
                i++;
                if (depth == 0)
                {
                    return i;
                }

                continue;
            }

            i++;
        }

        return hlsl.Length;
    }

    /// <summary>跳过方括号下标，返回右方括号之后的位置。</summary>
    private static int SkipBrackets(ReadOnlySpan<char> hlsl, int i)
    {
        var depth = 0;

        while (i < hlsl.Length)
        {
            var c = hlsl[i];

            if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
                i++;
                if (depth == 0)
                {
                    return i;
                }

                continue;
            }

            i++;
        }

        return hlsl.Length;
    }

    /// <summary>匹配左花括号；返回配对右花括号的位置，未闭合时返回片段长度。</summary>
    private static int MatchBrace(ReadOnlySpan<char> hlsl, int open)
    {
        var i = open + 1;
        var depth = 1;

        while (i < hlsl.Length)
        {
            if (!TrySkipTrivia(hlsl, ref i) || i >= hlsl.Length)
            {
                break;
            }

            if (hlsl[i] == '{')
            {
                depth++;
            }
            else if (hlsl[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }

            i++;
        }

        return hlsl.Length;
    }

    /// <summary>匹配左圆括号；返回配对右圆括号的位置，未闭合时返回片段长度。</summary>
    private static int MatchParen(ReadOnlySpan<char> hlsl, int open)
    {
        var i = open;
        var depth = 0;

        while (i < hlsl.Length)
        {
            var c = hlsl[i];

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }

            i++;
        }

        return hlsl.Length;
    }

    /// <summary>跳过空白与注释；返回下一个有效字符位置，到末尾返回 -1。</summary>
    private static int PeekNonTrivia(ReadOnlySpan<char> hlsl, int from)
    {
        var p = from;
        return TrySkipTrivia(hlsl, ref p) && p < hlsl.Length ? p : -1;
    }

    /// <summary>指定位置之后是否存在「一个标识符」且它不是关键字。</summary>
    private static bool NextIsIdentifier(ReadOnlySpan<char> hlsl, int from)
    {
        var p = PeekNonTrivia(hlsl, from);
        if (p < 0 || !IsIdentifierStart(hlsl[p]))
        {
            return false;
        }

        var end = p;
        var stop = hlsl[end..].IndexOfAnyExcept(IdentifierChars);
        end = stop < 0 ? hlsl.Length : end + stop;

        return !KeywordLookup.Contains(hlsl[p..end]);
    }

    // 扫描一条预处理指令：#define / #undef 进宏事件流，其余整行跳过。
    // 只采对象式宏的宏体：函数式宏（#define F(x) ...）的宏体不能当别名解包（详设 v2.0 第 6 条）。
    // 判定按 C 的规则：名字后紧跟左括号才算函数式，#define FOO (x) 是对象式。
    // 行尾反斜杠续行照 C 规则拼接，否则多行宏的宏体会被截断成半句。
    // 已知边界：不做条件编译求值，#if 分支内的 #define 一律照收——
    // 后果是可能把不可见的宏当可见，只影响 F12 的候选排序，不影响补全与诊断。
    private static void ScanPreprocessorDirective<TSink>(ReadOnlySpan<char> hlsl, int baseOffset, ref int i, ref TSink sink)
        where TSink : IDeclarationSink
    {
        var head = i;

        // 找指令行的逻辑终点（处理反斜杠续行）
        var end = head;
        while (true)
        {
            var nl = hlsl[end..].IndexOf((char)10);
            if (nl < 0)
            {
                end = hlsl.Length;
                break;
            }

            var lineEnd = end + nl;
            var back = lineEnd;
            while (back > head && (hlsl[back - 1] == ' ' || hlsl[back - 1] == (char)9 || hlsl[back - 1] == (char)13))
            {
                back--;
            }

            if (back > head && hlsl[back - 1] == (char)92)
            {
                end = lineEnd + 1;
                continue;
            }

            end = lineEnd;
            break;
        }

        i = end;

        var line = hlsl[head..end];

        var p = 1;
        var skipStop = line[p..].IndexOfAnyExcept(Spaces);
        p = skipStop < 0 ? line.Length : p + skipStop;

        if (StartsWithKeyword(line, p, "define"))
        {
            p += 6;
            ScanDefine(hlsl, baseOffset, head, line, p, ref sink);
        }
        else if (StartsWithKeyword(line, p, "undef"))
        {
            p += 5;
            var undefStop = line[p..].IndexOfAnyExcept(Spaces);
            p = undefStop < 0 ? line.Length : p + undefStop;

            if (p < line.Length && IsIdentifierStart(line[p]))
            {
                var start = p;
                var idStop = line[p..].IndexOfAnyExcept(IdentifierChars);
                p = idStop < 0 ? line.Length : p + idStop;

                var nameText = sink.Interner is { } t ? t.Intern(line[start..p]) : line[start..p].ToString();
                var macro = new HlslMacro(nameText, string.Empty, baseOffset + head + start, p - start, false, 0);
                sink.OnMacro(macro);
                sink.OnMacroOp(new HlslMacroOp(true, macro));
            }
        }
    }

    // 识别 #define 的名字与宏体，p 指向 define 之后。
    private static void ScanDefine<TSink>(ReadOnlySpan<char> hlsl, int baseOffset, int head, ReadOnlySpan<char> line, int p, ref TSink sink)
        where TSink : IDeclarationSink
    {
        var defSkip = line[p..].IndexOfAnyExcept(Spaces);
        p = defSkip < 0 ? line.Length : p + defSkip;

        if (p >= line.Length || !IsIdentifierStart(line[p]))
        {
            return;
        }

        var start = p;
        var idStop = line[p..].IndexOfAnyExcept(IdentifierChars);
        p = idStop < 0 ? line.Length : p + idStop;

        var name = sink.Interner is { } t ? t.Intern(line[start..p]) : line[start..p].ToString();
        var nameOffset = baseOffset + head + start;

        // 名字后紧跟左括号，即函数式宏：只记名字与形参个数，宏体留空。
        var functionLike = p < line.Length && line[p] == '(';

        var arity = 0;
        var body = string.Empty;

        if (functionLike)
        {
            var close = MatchParen(line, p);
            arity = CountParameters(line, p);
            p = Math.Min(line.Length, close + 1);
        }
        else
        {
            var bodyStart = p;
            var bodySkip = line[bodyStart..].IndexOfAnyExcept(Spaces);
            bodyStart = bodySkip < 0 ? line.Length : bodyStart + bodySkip;

            // 宏体也去重：常用宏体（"1" / "0" / "(x)" 等）同样高度重复。
            var rawBody = NormalizeMacroBody(line[bodyStart..]);
            body = sink.Interner is { } ti ? ti.Intern(rawBody) : rawBody;
        }

        var macro = new HlslMacro(name, body, nameOffset, name.Length, functionLike, arity);
        sink.OnMacro(macro);
        sink.OnMacroOp(new HlslMacroOp(false, macro));
    }

    // 参数列表归一化：换行折成空格、连续空白压成一个、去掉首尾空白、限长 1024。
    // 结构体方法常写成多行签名，直接把原始切片放进候选会把缩进一起带出来
    // （"float a,            float b"）。宏体不走这里，那条路径有自己的续行处理。
    // 上限比宏体宽：签名帮助要把参数逐个列出来，截断会让"第 N 个参数"的高亮与实际错位，
    // 而真实工程里长参数表的函数并不罕见（用户自己那个 EvaluateAlphaCore 就有 19 个形参）。
    private static string NormalizeParameters(ReadOnlySpan<char> raw)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, 256));
        var pendingSpace = false;

        for (var k = 0; k < raw.Length; k++)
        {
            var c = raw[k];
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
            if (sb.Length >= 1024)
            {
                break;
            }
        }

        return sb.ToString();
    }

    // 宏体归一化：续行折成单行、去掉续行反斜杠、限长，避免长宏体占内存。
    private static string NormalizeMacroBody(ReadOnlySpan<char> raw)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, 128));

        for (var k = 0; k < raw.Length; k++)
        {
            var c = raw[k];
            if (c == (char)92 && k + 1 < raw.Length && (raw[k + 1] == (char)10 || raw[k + 1] == (char)13))
            {
                k++;
                if (k + 1 < raw.Length && raw[k + 1] == (char)10)
                {
                    k++;
                }

                sb.Append(' ');
                continue;
            }

            if (c is (char)10 or (char)13)
            {
                sb.Append(' ');
                continue;
            }

            sb.Append(c);
            if (sb.Length >= 256)
            {
                break;
            }
        }

        var result = sb.ToString();
        var s = 0;
        var e = result.Length;
        while (s < e && char.IsWhiteSpace(result[s])) s++;
        while (e > s && char.IsWhiteSpace(result[e - 1])) e--;
        return s == 0 && e == result.Length ? result : result.Substring(s, e - s);
    }

    // 判断 line 从 at 起是否是关键字本身（后面不能紧跟标识符字符，避免 defineX 误命中）。
    private static bool StartsWithKeyword(ReadOnlySpan<char> line, int at, string keyword)
        => at + keyword.Length <= line.Length
        && line.Slice(at, keyword.Length).SequenceEqual(keyword)
        && (at + keyword.Length >= line.Length || !IsIdentifierChar(line[at + keyword.Length]));

    // 数形参个数：open 指向左括号；空表返回 0，否则顶层逗号数加 1。
    private static int CountParameters(ReadOnlySpan<char> text, int open)
        => CountParameters(text, open, MatchParen(text, open));

    // 重载：调用方已经算过配对右括号时直接传进来，同一段不必再扫一遍。
    private static int CountParameters(ReadOnlySpan<char> text, int open, int close)
    {
        var end = Math.Min(close, text.Length);

        var depth = 0;
        var commas = 0;
        var any = false;

        for (var k = open + 1; k < end; k++)
        {
            var c = text[k];

            if (c is '(' or '[' or '<')
            {
                depth++;
            }
            else if (c is ')' or ']' or '>')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                commas++;
            }
            else if (!char.IsWhiteSpace(c))
            {
                any = true;
            }
        }

        return !any && commas == 0 ? 0 : commas + 1;
    }

    private static void SkipToLineEnd(ReadOnlySpan<char> hlsl, ref int i)
    {
        var nl = hlsl[i..].IndexOfAny(LineBreak);
        i = nl < 0 ? hlsl.Length : i + nl;
    }

    /// <summary>跳过空白与注释（注释与字符串感知，与模块 1 同一口径）。到片段末尾返回 false。</summary>
    private static bool TrySkipTrivia(ReadOnlySpan<char> hlsl, ref int i)
    {
        while (i < hlsl.Length)
        {
            var c = hlsl[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < hlsl.Length && hlsl[i + 1] == '/')
            {
                var nl = hlsl[i..].IndexOfAny(LineBreak);
                i = nl < 0 ? hlsl.Length : i + nl;
                continue;
            }

            if (c == '/' && i + 1 < hlsl.Length && hlsl[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < hlsl.Length && !(hlsl[i] == '*' && hlsl[i + 1] == '/'))
                {
                    i++;
                }

                i = Math.Min(hlsl.Length, i + 2);
                continue;
            }

            if (c == '"')
            {
                i++;
                while (i < hlsl.Length && hlsl[i] != '"')
                {
                    i += hlsl[i] == (char)92 ? 2 : 1;
                }

                i = Math.Min(hlsl.Length, i + 1);
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsIdentifierStart(char c) => char.IsAsciiLetter(c) || c == '_';

    private static bool IsIdentifierChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
}


