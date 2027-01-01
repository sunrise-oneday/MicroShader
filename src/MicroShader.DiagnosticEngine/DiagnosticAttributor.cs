using MicroShader.Domain;
using MicroShader.ObservabilityEngine;

namespace MicroShader.DiagnosticEngine;

/// <summary>本编译单元参与编译的一条 "#include"：源文件里的位置 + 解析出的物理路径。</summary>
public readonly record struct IncludeBinding(int Line, int Column, string IncludePath, string? PhysicalPath);

public sealed class DiagnosticAttributionOptions
{
    /// <summary>是否保留 note 级诊断（默认丢弃：note 基本指向头文件内部声明，对 ShaderLab 作者是噪声）。</summary>
    public bool IncludeNotes { get; init; }

    /// <summary>是否过滤 "#pragma message" 产生的 warning（默认过滤；按源码行文本判定，不靠消息文案猜）。</summary>
    public bool FilterPragmaMessages { get; init; } = true;

    /// <summary>是否把外部头文件位置放进 relatedInformation。</summary>
    public bool AttachRelatedInformation { get; init; } = true;
}

/// <summary>一次归属映射的统计（用于黄金测试与排障，不面向用户）。</summary>
public sealed class DiagnosticAttribution
{
    public List<ShaderDiagnosticItem> Items { get; } = new();

    public int RawCount { get; internal set; }

    public int DroppedNotes { get; internal set; }

    public int DroppedPragmaMessages { get; internal set; }

    /// <summary>诊断落在装配注入段里 —— 说明宏矩阵/装配自身有缺陷，必须当工具缺陷暴露。</summary>
    public int InternalErrors { get; internal set; }

    /// <summary>既不属于主文件也不属于任何已知 include 的诊断，只能挂到单元起始行。</summary>
    public int Unmapped { get; internal set; }

    public int DegradedColumns { get; internal set; }
}

/// <summary>
/// 诊断归属映射器：把 DXC 的原始诊断（渲染文本坐标 + UTF-8 字节列）映射回源文件坐标。
///
/// 坐标链路（三段，各自只做一件事）：
///   ① DXC 列 = 渲染行内的 1-based UTF-8 字节偏移 → UTF-16 列（<see cref="Utf8Column"/>）；
///   ② 若渲染行被重写（include 路径改写 / with_pragmas 降级）→ 按公共前缀分段映射回源列（<see cref="LineRewrite"/>）；
///   ③ 渲染行 → 源行（<see cref="RenderedLineMap.SourceLineOf"/>，由 "#line" 锚定保证）。
///
/// 外部头文件（含深层依赖）不走 "#line" 锚定，而是按「谁 #include 了它」反查归属：
///   直接包含 → 红线挂在主文件的那条 "#include" 行；
///   深层包含 → 挂在主文件包含其祖先目录的那条 "#include" 行，消息里带真实文件与行。
/// </summary>
public sealed class DiagnosticAttributor
{
    private readonly DiagnosticAttributionOptions _options;

    public DiagnosticAttributor(DiagnosticAttributionOptions? options = null)
        => _options = options ?? new DiagnosticAttributionOptions();

    public DiagnosticAttribution Attribute(
        DxcCompileResult result,
        AssembledShaderText? text,
        IReadOnlyList<IncludeBinding> includes,
        string targetUri,
        int unitStartSourceLine,
        string? entryPoint = null)
    {
        var attribution = new DiagnosticAttribution();

        // DXC 根本没跑起来（HRESULT 非 0 / 结果对象为空）：网关给的只是一句说明文字，
        // 解析后必然是 0 条。若就这样返回，上层会把「0 条」当成「干净」——红线永远不出现。
        // 因此这里合成一条归属于本单元的硬错误，复用工具自身缺陷码 MS0005。
        if (result.InvocationFailed)
        {
            attribution.Items.Add(new ShaderDiagnosticItem
            {
                Severity = DiagnosticSeverity.Error,
                Line = Math.Max(1, unitStartSourceLine),
                Column = 0,
                Message = "编译器调用失败，本单元诊断不可用（下次编辑或保存会自动重试）：" + result.DiagnosticText,
                TargetUri = targetUri,
                Code = DiagnosticEngineCodes.InvariantViolation,
            });
            return attribution;
        }

        IReadOnlyList<DxcDiagnostic>? parsed = result.Diagnostics;
        if (parsed is null)
        {
            if (result.DiagnosticText.Length == 0)
            {
                return attribution;
            }

            parsed = DxcDiagnosticParser.Parse(result.DiagnosticText);
        }

        if (parsed.Count == 0)
        {
            return attribution;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);

        // include 归属索引：本单元内所有外部诊断共用一份（惰性构建）。
        // 原实现是「每条外部诊断都对整个 include 列表做线性反查，且每个 binding 每次都要 Normalize 一次」，
        // 即 O(诊断数 x include 数) 次字符串分配。
        IncludeIndex? includeIndex = null;

        foreach (var raw in parsed)
        {
            attribution.RawCount++;

            if (raw.Severity == DiagnosticSeverity.Information && !_options.IncludeNotes)
            {
                attribution.DroppedNotes++;
                continue;
            }

            // 过滤 pragma message 必须先确认这条诊断属于主文件：raw.Line 是「诊断所在文件」的行号，
            // 拿它去查主文件的源行，等于把外部头文件的第 N 行当成主文件第 N 行来读。
            // 修复前就是这样 —— 头文件里一条 warning 只要撞上主文件某个 #pragma message 行，
            // 就会被静默吞掉（warning 消失，且结算为 DroppedPragmaMessages）。
            // 归属优先、过滤其次：只有真属于主文件、且那一行确实是 #pragma message 才丢。
            if (_options.FilterPragmaMessages
                && raw.Severity == DiagnosticSeverity.Warning
                && text is not null
                && IsSamePath(raw.File, text.VirtualPath)
                && raw.Line >= 1
                && text.LineMap.TryMapSourceLineToRendered(raw.Line, out var pragmaRenderedLine)
                && IsPragmaMessageLine(text.GetLine(pragmaRenderedLine)))
            {
                attribution.DroppedPragmaMessages++;
                // 丢弃本身是策略，但必须留痕：排障时要能回答「这条 warning 去哪了」。
                DiagTrace.Mark("过滤 pragma message：" + raw.File + ":" + raw.Line + " " + raw.Message);
                continue;
            }

            ShaderDiagnosticItem item;
            if (text is not null && IsSamePath(raw.File, text.VirtualPath))
            {
                item = MapMainFile(raw, text, targetUri, unitStartSourceLine, attribution);
            }
            else if (text is null || raw.File.Length == 0 || IsSamePath(raw.File, text.PhysicalPath) || IsDxcPlaceholderName(raw.File))
            {
                // 入口函数缺失是用户代码问题（#pragma vertex/fragment 指向的函数没定义），
                // 不是装配注入段缺陷：单独归属并改写成人能看懂的说明，不计入内部错误。
                if (raw.Message.Contains("missing entry point", StringComparison.OrdinalIgnoreCase))
                {
                    var isCompute = text is not null && text.Stage.Stage == ShaderStage.Compute;
                    item = new ShaderDiagnosticItem
                    {
                        Severity = DiagnosticSeverity.Error,
                        Line = Math.Max(1, unitStartSourceLine),
                        Column = 0,
                        Message = isCompute
                            ? "找不到计算入口：`#pragma kernel` 声明的 kernel"
                                + (string.IsNullOrEmpty(entryPoint) ? string.Empty : "「" + entryPoint + "」")
                                + "在当前编译单元里没有定义（名称拼错、被 #if 条件编译排除，或定义在未 include 的头文件里）。"
                            : "找不到入口函数：`#pragma vertex` / `#pragma fragment` 声明的函数在当前编译单元里没有定义"
                                + "（函数名拼错、被 #if 条件编译排除，或函数定义在未 include 的头文件里）。",
                        TargetUri = targetUri,
                        Code = DiagnosticEngineCodes.MissingEntryPoint,
                    };
                }
                else
                {
                    // 头部注入段（宏矩阵）发生在第一条 #line 之前，DXC 只能拿源名/默认名报出来。
                    attribution.InternalErrors++;
                    item = new ShaderDiagnosticItem
                    {
                        Severity = raw.Severity,
                        Line = unitStartSourceLine,
                        Column = 0,
                        Message = "装配注入段报错（工具内部缺陷）: " + raw.Message,
                        TargetUri = targetUri,
                        Code = DiagnosticEngineCodes.AssemblyPrologue,
                    };
                }
            }
            else
            {
                item = MapExternalFile(raw, includeIndex ??= new IncludeIndex(includes), targetUri, unitStartSourceLine, attribution);
            }

            // 共享采样器是最常见的「看着是内置、其实没 include」：在这里补一句环境说明，
            // 免得用户只看到 DXC 的 undeclared identifier 却不知道该加哪一行。
            item = AddSharedSamplerHint(item, includes);

            // Varyings 不是 ShaderLab/HLSL 内置类型：缺失时按常见约定降级为警告并附修复建议。
            item = RefineUnknownVaryings(item);

            var key = item.Line + ":" + item.Column + ":" + (int)item.Severity + ":" + item.Message;
            if (seen.Add(key))
            {
                attribution.Items.Add(item);
            }
        }

        return attribution;
    }

    private ShaderDiagnosticItem MapMainFile(
        DxcDiagnostic raw,
        AssembledShaderText text,
        string targetUri,
        int unitStartSourceLine,
        DiagnosticAttribution attribution)
    {
        var map = text.LineMap;

        // 关键：DXC 报出的行号已经是"源文件"行号 —— 那正是我们下发 #line 的目的。
        // 因此这里绝不能再去查 SourceLineOf（那是二次映射，会把坐标顶回去）。
        // 渲染行只用于一件事：把 DXC 的 UTF-8 字节列换算成字符列。
        if (!map.TryMapSourceLineToRendered(raw.Line, out var renderedLine))
        {
            attribution.InternalErrors++;
            return new ShaderDiagnosticItem
            {
                Severity = raw.Severity,
                Line = unitStartSourceLine,
                Column = 0,
                Message = "装配注入段报错（工具内部缺陷）: " + raw.Message,
                TargetUri = targetUri,
                Code = DiagnosticEngineCodes.AssemblyPrologue,
            };
        }

        var sourceLine = raw.Line;
        if (raw.Column <= 0)
        {
            return new ShaderDiagnosticItem
            {
                Severity = raw.Severity,
                Line = sourceLine,
                Column = 0,
                Message = raw.Message,
                TargetUri = targetUri,
            };
        }

        var utf16 = Utf8Column.ToUtf16Column(text.GetLine(renderedLine), raw.Column, out var exact);
        if (!exact)
        {
            attribution.DegradedColumns++;
        }
        else if (map.TryGetRewrite(renderedLine, out var rewrite))
        {
            utf16 = rewrite.MapRenderedColumnToSource(utf16);
        }

        return new ShaderDiagnosticItem
        {
            Severity = raw.Severity,
            Line = sourceLine,
            Column = exact ? utf16 : 0,
            Message = raw.Message,
            TargetUri = targetUri,
            Code = exact ? null : DiagnosticEngineCodes.ColumnDegraded,
        };
    }

    private ShaderDiagnosticItem MapExternalFile(
        DxcDiagnostic raw,
        IncludeIndex includes,
        string targetUri,
        int unitStartSourceLine,
        DiagnosticAttribution attribution)
    {
        var exact = includes.TryMatchExact(raw.File, out var exactBinding) ? exactBinding : (IncludeBinding?)null;
        var line = unitStartSourceLine;
        var column = 0;
        var message = raw.Message;

        if (exact is { } binding)
        {
            line = binding.Line;
            column = binding.Column;
            // 位置挪到 #include 行列之后，消息必须自己带上来源 —— 否则读者只看到一条
            // 纯 DXC 文案挂在自己的 #include 上，会以为这行 include 有问题。
            // 与下面「深层依赖」「未匹配」两个分支保持同一形式。
            message = $"头文件错误: [{FileName(raw.File)}:{raw.Line}] {raw.Message}";
        }
        else
        {
            var ancestor = includes.TryMatchAncestor(raw.File, out var ancestorBinding) ? ancestorBinding : (IncludeBinding?)null;
            if (ancestor is { } deep)
            {
                line = deep.Line;
                column = deep.Column;
                message = $"深层依赖错误: [{FileName(raw.File)}:{raw.Line}] {raw.Message} (通过 {FileName(deep.PhysicalPath!)} 引入)";
            }
            else
            {
                attribution.Unmapped++;
                // 归属不了也不能静默：诊断本身仍会挂到单元起始行，但「谁没被 include 绑定表覆盖」
                // 只有日志答得上来 —— 这是判断绑定表漏项的唯一线索。
                DiagTrace.Mark("诊断无法归属到任何 include：" + raw.File + ":" + raw.Line + " " + raw.Message);
                message = $"外部头文件错误: [{raw.File}:{raw.Line}] {raw.Message}";
            }
        }

        return new ShaderDiagnosticItem
        {
            Severity = raw.Severity,
            Line = line,
            Column = column,
            Message = message,
            TargetUri = targetUri,
            RelatedFilePath = _options.AttachRelatedInformation ? Normalize(raw.File) : null,
            RelatedLine = _options.AttachRelatedInformation ? raw.Line : null,
        };
    }

    /// <summary>SRP core 包里的全局共享采样器名（URP 14 四个，URP 17 起六个）。</summary>
    private static readonly HashSet<string> SrpSharedSamplers = new(StringComparer.Ordinal)
    {
        "sampler_PointClamp",
        "sampler_LinearClamp",
        "sampler_TrilinearClamp",
        "sampler_PointRepeat",
        "sampler_LinearRepeat",
        "sampler_TrilinearRepeat",
    };

    /// <summary>
    /// 给「共享采样器未声明」这条错误补一句可执行的说明。
    /// </summary>
    /// <remarks>
    /// 这几支采样器不是语言内建，而是 core 包 ShaderLibrary/GlobalSamplers.hlsl 里的全局声明：
    /// URP 17（Unity 6）的 Core.hlsl 会自动 include 它，URP 14（Unity 2022.3）不会。
    /// 同一个名字在两个版本里一个能过、一个报错，只给 DXC 原文用户无从判断。
    /// 本单元的 include 链里已经有 GlobalSamplers.hlsl 还报未声明（例如 URP 14 的 Trilinear），
    /// 说明是版本没提供该采样器，接线提示会误导，所以改成提示手动声明。
    /// </remarks>
    private static ShaderDiagnosticItem AddSharedSamplerHint(ShaderDiagnosticItem item, IReadOnlyList<IncludeBinding> includes)
    {
        if (item.Severity != DiagnosticSeverity.Error || !TryGetUndeclaredIdentifier(item.Message, out var name)
            || !SrpSharedSamplers.Contains(name))
        {
            return item;
        }

        // 非 URP 工程里这里只是普通的未声明错误，不能凭空给 URP 包的修复建议。
        if (!HasUrpIncludeContext(includes))
        {
            return item;
        }

        var hint = BuildSharedSamplerHint(name, HasGlobalSamplersInclude(includes));

        return new ShaderDiagnosticItem
        {
            Severity = item.Severity,
            Line = item.Line,
            Column = item.Column,
            Message = item.Message + "\n" + hint,
            TargetUri = item.TargetUri,
            RelatedFilePath = item.RelatedFilePath,
            RelatedLine = item.RelatedLine,
            Code = item.Code,
        };
    }

    /// <summary>判一个 include 绑定是否落在 URP/Core 包路径上下文。</summary>
    internal static bool HasUrpIncludeContext(IReadOnlyList<IncludeBinding> includes)
    {
        foreach (var binding in includes)
        {
            if (IsUrpPath(binding.IncludePath) || IsUrpPath(binding.PhysicalPath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUrpPath(string? path)
        => !string.IsNullOrEmpty(path)
            && (path.Contains("com.unity.render-pipelines.universal", StringComparison.OrdinalIgnoreCase)
                || path.Contains("com.unity.render-pipelines.core", StringComparison.OrdinalIgnoreCase));

    internal static bool HasGlobalSamplersInclude(IReadOnlyList<IncludeBinding> includes)
    {
        foreach (var binding in includes)
        {
            if (binding.PhysicalPath is { Length: > 0 } physical
                && physical.Replace('\\', '/').EndsWith("/GlobalSamplers.hlsl", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildSharedSamplerHint(string name, bool globalSamplersIncluded)
    {
        if (name.Contains("Trilinear", StringComparison.Ordinal))
        {
            return "（" + name + " 是 URP 17 起才加入 GlobalSamplers.hlsl 的采样器；URP 14（Unity 2022.3）的"
                + " GlobalSamplers.hlsl 不声明它，需要在首次使用前手写 SAMPLER(" + name + "); 并按需要的滤波与寻址方式命名。）";
        }

        if (globalSamplersIncluded)
        {
            return "（本单元已包含 GlobalSamplers.hlsl，但 " + name + " 仍未声明：请确认该 #include 位于首次使用之前；"
                + "也可以直接在首次使用前写 SAMPLER(" + name + ");。）";
        }

        return "（" + name + " 由 core 包 ShaderLibrary/GlobalSamplers.hlsl 声明：URP 17 的 Core.hlsl 会自动包含它，"
                + "URP 14（Unity 2022.3）需要在 HLSLPROGRAM 里加 #include \"Packages/com.unity.render-pipelines.core/ShaderLibrary/GlobalSamplers.hlsl\"，"
                + "或者直接写 SAMPLER(" + name + ");）";
    }
    /// <summary>
    /// 把 DXC 的 "unknown type name 'Varyings'" 从错误降级为警告，并附上两种常见成因与写法。
    /// </summary>
    /// <remarks>
    /// Varyings 只是 URP 的 Blit 工具与教程里的习惯命名，不是 HLSL 或 ShaderLab 的内置类型；
    /// 真正缺失定义时 Unity 自己也会报同一句。用户明确要求这里不要用 error 吓人，
    /// 改用 warning 保留提示，同时把修复路径写清楚。
    /// </remarks>
    private static ShaderDiagnosticItem RefineUnknownVaryings(ShaderDiagnosticItem item)
    {
        if (item.Severity != DiagnosticSeverity.Error
            || !item.Message.Contains("unknown type name 'Varyings'", StringComparison.Ordinal))
        {
            return item;
        }

        const string hint =
            "（Varyings 不是内置类型，只是教程里的习惯命名：在 HLSLPROGRAM / Pass 里自定义 struct Varyings { ... }；"
            + "或用 Blit 工具时 #include \"Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl\"。"
            + "如果使用 Varyings 的函数写在 HLSLINCLUDE 里，include 也必须放进 HLSLINCLUDE 并写在函数之前。"
            + "Unity 自身也会报同样的错，这里降级为警告方便你对照。）";

        return new ShaderDiagnosticItem
        {
            Severity = DiagnosticSeverity.Warning,
            Line = item.Line,
            Column = item.Column,
            Message = item.Message + "\n" + hint,
            TargetUri = item.TargetUri,
            RelatedFilePath = item.RelatedFilePath,
            RelatedLine = item.RelatedLine,
            Code = DiagnosticEngineCodes.UnknownVaryings,
        };
    }


    /// <summary>从 DXC 的 "use of undeclared identifier 'x'" 里取出 x。</summary>
    private static bool TryGetUndeclaredIdentifier(string message, out string name)
    {
        const string anchor = "undeclared identifier '";
        name = string.Empty;
        var at = message.IndexOf(anchor, StringComparison.Ordinal);
        if (at < 0)
        {
            return false;
        }

        var start = at + anchor.Length;
        var end = message.IndexOf('\'', start);
        if (end <= start)
        {
            return false;
        }

        name = message[start..end];
        return true;
    }

    private sealed class IncludeIndex
    {
        private readonly Dictionary<string, IncludeBinding> _byPhysicalPath;
        private readonly (string Prefix, IncludeBinding Binding)[] _ancestorPrefixes;

        public IncludeIndex(IReadOnlyList<IncludeBinding> includes)
        {
            _byPhysicalPath = new Dictionary<string, IncludeBinding>(includes.Count, StringComparer.OrdinalIgnoreCase);
            var ancestors = new List<(string, IncludeBinding)>(includes.Count);

            foreach (var binding in includes)
            {
                if (binding.PhysicalPath is not { Length: > 0 } physical)
                {
                    continue;
                }

                // 归一化只在构建期做一次（原实现是每条外部诊断 x 每条 include 都做）。
                var normalized = Normalize(physical);
                _byPhysicalPath[normalized] = binding;

                var slash = normalized.LastIndexOf('/');
                if (slash > 0)
                {
                    ancestors.Add((normalized[..(slash + 1)], binding));
                }
            }

            // 目录前缀长度降序：首个命中即最长前缀，与原来的 bestLength 扫描语义等价，但不做任何分配。
            ancestors.Sort(static (a, b) => b.Item1.Length.CompareTo(a.Item1.Length));
            _ancestorPrefixes = ancestors.ToArray();
        }

        /// <summary>精确命中：某条直接 include 解析出的物理路径就是报到诊断的那个文件。</summary>
        public bool TryMatchExact(string file, out IncludeBinding binding)
            => _byPhysicalPath.TryGetValue(Normalize(file), out binding);

        /// <summary>深层依赖：诊断文件位于某条直接 include 所在目录之下，取最长的那个目录前缀。</summary>
        public bool TryMatchAncestor(string file, out IncludeBinding binding)
        {
            var target = Normalize(file);
            foreach (var (prefix, candidate) in _ancestorPrefixes)
            {
                if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    binding = candidate;
                    return true;
                }
            }

            binding = default;
            return false;
        }
    }

    private static bool IsPragmaMessageLine(ReadOnlySpan<char> line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("#pragma", StringComparison.Ordinal)
            && trimmed["#pragma".Length..].TrimStart().StartsWith("message", StringComparison.Ordinal);
    }

    private static bool IsDxcPlaceholderName(string file)
        => file.Equals("hlsl.hlsl", StringComparison.OrdinalIgnoreCase);

    internal static string Normalize(string path) => path.Replace('\\', '/');

    internal static bool IsSamePath(string a, string b)
        => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string FileName(string path)
    {
        var slash = path.LastIndexOfAny(['/', '\\']);
        return slash >= 0 && slash < path.Length - 1 ? path[(slash + 1)..] : path;
    }
}
