namespace MicroShader.DiagnosticEngine;

/// <summary>
/// 纯托管 GLSL 结构校验产出的稳定诊断码。沿用既有的内部码段划分，不复用或改动既有码含义。
/// </summary>
public static class GlslDiagnosticCodes
{
    /// <summary>大括号未闭合。</summary>
    public const string UnclosedBrace = "GL0001";

    /// <summary>出现多余的右大括号。</summary>
    public const string UnexpectedCloseBrace = "GL0002";

    /// <summary>块注释到文件末尾仍未闭合。</summary>
    public const string UnterminatedBlockComment = "GL0003";

    /// <summary>#if / #ifdef / #ifndef 到文件末尾仍未闭合。</summary>
    public const string UnterminatedPreprocessorIf = "GL0004";

    /// <summary>多余的 #endif / #else / #elif。</summary>
    public const string UnexpectedPreprocessorDirective = "GL0005";

    /// <summary>ShaderToy Pass 缺少入口函数定义。</summary>
    public const string MissingEntryPoint = "GL0006";

    /// <summary>mainImage / mainSound 的签名不符合 ShaderToy 约定。</summary>
    public const string InvalidEntrySignature = "GL0007";

    /// <summary>#iChannel 指令格式错误或引用的本地路径不存在。</summary>
    public const string InvalidChannelPath = "GL0008";

    /// <summary>在某个 Pass 中使用了该 Pass 不可用的 ShaderToy 内建 uniform。</summary>
    public const string PassScopedBuiltinMisuse = "GL0009";

    /// <summary>字符串字面量在行末或文件末尾未闭合。</summary>
    public const string UnterminatedString = "GL0010";
}
