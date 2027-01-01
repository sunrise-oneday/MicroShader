using MicroShader.DiagnosticEngine;
using MicroShader.Domain;

namespace MicroShader.DiagnosticEngine;

/// <summary>外部 GLSL 校验器（可选扩展点）接收的上下文。</summary>
public sealed class GlslValidationContext
{
    public required string FilePath { get; init; }

    public required string Text { get; init; }

    public required bool IsShadertoy { get; init; }

    public required IReadOnlyList<ShaderPassSnippet> Passes { get; init; }
}

/// <summary>
/// 可选的外部 GLSL 校验器接口。当前实现不内置任何外部编译器，留作后续接入
/// glslang 或其它外部校验器时的扩展点；默认路径全部由纯托管校验器完成。
/// </summary>
public interface IGlslExternalValidator
{
    IReadOnlyList<ShaderDiagnosticItem> Validate(GlslValidationContext context);
}
