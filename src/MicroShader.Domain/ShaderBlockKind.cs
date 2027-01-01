namespace MicroShader.Domain;

/// <summary>
/// ShaderLab 程序块方言。ShadeLab 允许两类互不交叉的程序块：
/// 现代 "HLSLPROGRAM/ENDHLSL" 与遗留 "CGPROGRAM/ENDCG"。
/// </summary>
public enum ShaderBlockKind : byte
{
    /// <summary>不在任何程序块内。</summary>
    None = 0,

    /// <summary>"HLSLPROGRAM ... ENDHLSL"（含 "HLSLINCLUDE ... ENDHLSL"）。</summary>
    Hlsl = 1,

    /// <summary>"CGPROGRAM ... ENDCG"（含 "CGINCLUDE ... ENDCG"）。</summary>
    Cg = 2,

    /// <summary>裸 HLSL 文件（.compute），整篇当单个编译单元。</summary>
    ComputeFile = 3,

    /// <summary>普通 GLSL 文件，整篇作为一个受管校验单元，不走 DXC。</summary>
    Glsl = 4,

    /// <summary>ShaderToy 风格 GLSL（含多 Pass 或 ShaderToy 内建名），整篇或按 Pass 切片受管校验。</summary>
    GlslShadertoy = 5,
}
