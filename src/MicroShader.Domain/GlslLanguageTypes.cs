namespace MicroShader.Domain;

/// <summary>GLSL 文档的方言分类。</summary>
public enum GlslDialect : byte
{
    /// <summary>不是 GLSL 文档（ShaderLab / HLSL / compute 等既有方言）。</summary>
    None = 0,

    /// <summary>普通 GLSL 文件。</summary>
    Glsl = 1,

    /// <summary>ShaderToy 风格的 GLSL 文件（含多 Pass 或 ShaderToy 内建名）。</summary>
    Shadertoy = 2,
}

/// <summary>ShaderToy 单文件或同目录 Pass 文件对应的 Pass 种类。</summary>
public enum ShadertoyPassKind : byte
{
    None = 0,
    Common = 1,
    BufferA = 2,
    BufferB = 3,
    BufferC = 4,
    BufferD = 5,
    Image = 6,
    Sound = 7,
}

/// <summary>内容嗅探命中的 ShaderToy 特征标识符集合。</summary>
[Flags]
public enum ShadertoyMarker : byte
{
    None = 0,
    MainImage = 1,
    MainSound = 2,
    IResolution = 4,
    ITime = 8,
    IFrame = 16,
    IChannel = 32,
}

/// <summary>
/// 单文件多 Pass 切片描述。ByteOffset 与 ByteLength 是源文本的 UTF-16 字符偏移与长度，
/// 切片的 RawHlslBlock 直接引用源文本，不复制正文。
/// </summary>
public readonly record struct ShadertoyPassSlice(
    string FileId,
    int ByteOffset,
    int ByteLength,
    ShadertoyPassKind PassKind);
