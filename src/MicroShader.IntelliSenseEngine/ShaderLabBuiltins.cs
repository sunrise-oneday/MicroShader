namespace MicroShader.IntelliSenseEngine;

/// <summary>ShaderLab 枚举值候选：名称 + 中文说明。</summary>
public readonly record struct ShaderLabValue(string Name, string Description);

/// <summary>
/// 一条 ShaderLab 命令：名称、完整写法、说明与可选的值候选。
/// </summary>
/// <remarks>
/// 只收录 Unity 公开文档里的 ShaderLab 命令与枚举值，不包含任何渲染管线包的源码符号。
/// MaxValues 表示这条命令后最多接几个值（0 = 不接值；Blend 可接 2~4 个因子）。
/// </remarks>
public sealed record ShaderLabCommand(
    string Name,
    string Signature,
    string Description,
    ShaderLabValue[] Values,
    int MaxValues = 0)
{
    /// <summary>选中命令后插入的文本：带值的命令补一个空格，方便紧接着弹值候选。</summary>
    public string InsertText => Values.Length > 0 || MaxValues > 0 ? Name + " " : Name;
}

/// <summary>
/// ShaderLab 渲染状态命令与合法值表。
/// </summary>
/// <remarks>
/// 这张表只服务 ShaderLab 区段（Properties / SubShader / Pass / Stencil）的补全：
/// 命令写在 SubShader 或 Pass 里，值用枚举词（ZTest Always、ZWrite Off、Cull Off 等）。
/// HLSL 程序块里的补全继续走 HlslBuiltins，两者互不干扰。
/// </remarks>
public static class ShaderLabBuiltins
{
    // ------------------------------------------------------------ 共享值表

    public static readonly ShaderLabValue[] ZTestOperations =
    [
        new("Disabled", "禁用深度测试（等价于 Always）"),
        new("Never", "永不通过深度测试，不绘制任何片元"),
        new("Less", "只绘制比已有深度更近的片元"),
        new("Equal", "只绘制与已有深度相等的片元"),
        new("LEqual", "绘制比已有深度更近或相等的片元（最常见）"),
        new("Greater", "只绘制比已有深度更远的片元"),
        new("NotEqual", "绘制与已有深度不等的片元"),
        new("GEqual", "绘制比已有深度更远或相等的片元"),
        new("Always", "始终通过深度测试（不遮挡，常用于全屏后期）"),
    ];

    public static readonly ShaderLabValue[] StencilCompareOperations =
    [
        new("Never", "永不通过模板测试"),
        new("Less", "参考值小于缓冲值时通过"),
        new("Equal", "参考值等于缓冲值时通过"),
        new("LEqual", "参考值小于或等于缓冲值时通过"),
        new("Greater", "参考值大于缓冲值时通过"),
        new("NotEqual", "参考值不等于缓冲值时通过"),
        new("GEqual", "参考值大于或等于缓冲值时通过"),
        new("Always", "始终通过模板测试（默认）"),
    ];

    public static readonly ShaderLabValue[] StencilOperations =
    [
        new("Keep", "保持模板缓冲当前值（默认）"),
        new("Zero", "把模板缓冲写成 0"),
        new("Replace", "把模板缓冲写成参考值"),
        new("IncrSat", "加一并钳到最大值"),
        new("DecrSat", "减一并钳到最小值"),
        new("Invert", "按位取反"),
        new("IncrWrap", "加一，溢出后回绕"),
        new("DecrWrap", "减一，下溢后回绕"),
    ];

    public static readonly ShaderLabValue[] OnOff =
    [
        new("On", "开启"),
        new("Off", "关闭"),
    ];

    public static readonly ShaderLabValue[] CullModes =
    [
        new("Back", "剔除背面（默认，最常见的实体渲染）"),
        new("Front", "剔除正面"),
        new("Off", "关闭剔除，正反面都绘制（双面材质）"),
    ];

    public static readonly ShaderLabValue[] BlendFactors =
    [
        new("Off", "关闭混合"),
        new("One", "因子 1"),
        new("Zero", "因子 0"),
        new("SrcColor", "源颜色"),
        new("SrcAlpha", "源 Alpha"),
        new("SrcAlphaSaturate", "源饱和 Alpha（min(srcA, 1-dstA)）"),
        new("DstColor", "目标颜色"),
        new("DstAlpha", "目标 Alpha"),
        new("OneMinusSrcColor", "1 - 源颜色"),
        new("OneMinusSrcAlpha", "1 - 源 Alpha"),
        new("OneMinusDstColor", "1 - 目标颜色"),
        new("OneMinusDstAlpha", "1 - 目标 Alpha"),
    ];

    public static readonly ShaderLabValue[] BlendOperations =
    [
        new("Add", "源 + 目标（默认）"),
        new("Sub", "源 - 目标"),
        new("RevSub", "目标 - 源"),
        new("Min", "取两者较小值"),
        new("Max", "取两者较大值"),
    ];

    public static readonly ShaderLabValue[] ColorMasks =
    [
        new("RGB", "写入 R、G、B 通道"),
        new("RGBA", "写入全部通道"),
        new("R", "只写 R 通道"),
        new("G", "只写 G 通道"),
        new("B", "只写 B 通道"),
        new("A", "只写 A 通道"),
        new("0", "不写入任何颜色通道"),
    ];

    public static readonly ShaderLabValue[] FogModes =
    [
        new("Off", "关闭雾效"),
        new("Linear", "线性雾"),
        new("Exp", "指数雾"),
        new("Exp2", "指数平方雾"),
    ];

    // ------------------------------------------------------------ 命令表

    private static readonly ShaderLabCommand[] TopLevelCommands =
    [
        // 渲染状态（SubShader / Pass 内）
        new("ZTest", "ZTest <operation>", "深度测试比较函数。例：ZTest Always", ZTestOperations, 1),
        new("ZWrite", "ZWrite <state>", "是否写入深度缓冲。例：ZWrite Off", OnOff, 1),
        new("Cull", "Cull <mode>", "背面剔除模式。例：Cull Off", CullModes, 1),
        new("Blend", "Blend <src> <dst>[, <srcA> <dstA>]", "设置混合因子。例：Blend SrcAlpha OneMinusSrcAlpha", BlendFactors, 4),
        new("BlendOp", "BlendOp <operation>", "混合运算方式，需配合 Blend 使用。", BlendOperations, 1),
        new("BlendOpAlpha", "BlendOpAlpha <operation>", "仅 Alpha 通道的混合运算方式。", BlendOperations, 1),
        new("ColorMask", "ColorMask <mask>", "允许写入的颜色通道。例：ColorMask RGB", ColorMasks, 1),
        new("Offset", "Offset <factor>, <units>", "多边形深度偏移，用于缓解 Z-fighting。", [], 2),
        new("AlphaToMask", "AlphaToMask <state>", "是否把 Alpha 转成覆盖掩码。", OnOff, 1),
        new("ZClip", "ZClip <state>", "是否裁剪近平面外的片元（Unity 6 / 新管线）。", OnOff, 1),
        new("Stencil", "Stencil { ... }", "模板测试配置块（Ref / Comp / Pass / Fail / ZFail 等）。", []),
        new("Lighting", "Lighting <mode>", "旧版内置管线的光照模式（URP 请用内置光照函数）。", [
            new("Off", "关闭光照"), new("Vertex", "逐顶点光照"), new("Pixel", "逐像素光照")], 1),
        new("Fog", "Fog <mode>", "旧版内置管线的雾效模式。", FogModes, 1),
    ];

    private static readonly ShaderLabCommand[] StencilCommands =
    [
        new("Ref", "Ref <value>", "模板参考值（0-255）。", [], 1),
        new("ReadMask", "ReadMask <value>", "读取模板缓冲时使用的位掩码。", [], 1),
        new("WriteMask", "WriteMask <value>", "写入模板缓冲时使用的位掩码。", [], 1),
        new("Comp", "Comp <operation>", "模板比较函数（同时作用于正反面）。", StencilCompareOperations, 1),
        new("CompBack", "CompBack <operation>", "背面模板比较函数。", StencilCompareOperations, 1),
        new("CompFront", "CompFront <operation>", "正面模板比较函数。", StencilCompareOperations, 1),
        new("Pass", "Pass <operation>", "模板与深度测试都通过时的操作。", StencilOperations, 1),
        new("Fail", "Fail <operation>", "模板测试失败时的操作。", StencilOperations, 1),
        new("ZFail", "ZFail <operation>", "模板通过但深度测试失败时的操作。", StencilOperations, 1),
        new("PassBack", "PassBack <operation>", "背面通过时的操作。", StencilOperations, 1),
        new("FailBack", "FailBack <operation>", "背面失败时的操作。", StencilOperations, 1),
        new("ZFailBack", "ZFailBack <operation>", "背面深度失败时的操作。", StencilOperations, 1),
        new("PassFront", "PassFront <operation>", "正面通过时的操作。", StencilOperations, 1),
        new("FailFront", "FailFront <operation>", "正面失败时的操作。", StencilOperations, 1),
        new("ZFailFront", "ZFailFront <operation>", "正面深度失败时的操作。", StencilOperations, 1),
    ];

    /// <summary>按外层块挑选命令表：Stencil 块内给模板子命令，其它渲染块给顶层命令。</summary>
    public static ShaderLabCommand[] CommandsFor(string? enclosingBlock)
        => string.Equals(enclosingBlock, "Stencil", StringComparison.OrdinalIgnoreCase)
            ? StencilCommands
            : TopLevelCommands;

    /// <summary>按名称查找命令（大小写不敏感）；找不到返回 null。</summary>
    public static ShaderLabCommand? Find(string? enclosingBlock, ReadOnlySpan<char> name)
    {
        foreach (var command in CommandsFor(enclosingBlock))
        {
            if (name.Equals(command.Name.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return command;
            }
        }

        return null;
    }

    /// <summary>廉价预检：该前缀是否可能匹配任一作用域里的命令名。</summary>
    internal static bool CouldBeCommand(ReadOnlySpan<char> prefix)
    {
        if (prefix.IsEmpty)
        {
            return false;
        }

        foreach (var command in TopLevelCommands)
        {
            if (command.Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var command in StencilCommands)
        {
            if (command.Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>廉价预检：该完整词是否可能是某个作用域里的命令名。</summary>
    internal static bool IsKnownCommand(ReadOnlySpan<char> name)
    {
        foreach (var command in TopLevelCommands)
        {
            if (name.Equals(command.Name.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var command in StencilCommands)
        {
            if (name.Equals(command.Name.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>该命令后最多允许几个值。</summary>
    public static bool AllowsValues(ShaderLabCommand command) => command.MaxValues > 0 && command.Values.Length > 0;
}
