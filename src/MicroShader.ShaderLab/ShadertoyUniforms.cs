using System.Collections.Frozen;
using MicroShader.Domain;

namespace MicroShader.ShaderLab;

/// <summary>一条 ShaderToy 内建 uniform 的名字、类型与展示信息。</summary>
public readonly record struct ShadertoyUniformInfo(
    string Name,
    string Type,
    string Signature,
    string Description);

/// <summary>
/// ShaderToy 内建 uniform 表与按 Pass 的作用域规则。
/// </summary>
/// <remarks>
/// Buffer A 到 Buffer D 与 Image 可以使用全部 uniform；Sound Pass 没有 iResolution、iFrame、iMouse、iDate。
/// Common 作为共享代码片段，与未知 Pass 一样不对 uniform 做限制。
/// </remarks>
public static class ShadertoyUniforms
{
    public static readonly ShadertoyUniformInfo[] All =
    [
        new("iResolution", "vec3", "uniform vec3 iResolution", "画布分辨率（像素）"),
        new("iTime", "float", "uniform float iTime", "运行时间（秒）"),
        new("iTimeDelta", "float", "uniform float iTimeDelta", "相邻两帧的时间差（秒）"),
        new("iFrame", "int", "uniform int iFrame", "当前帧序号"),
        new("iMouse", "vec4", "uniform vec4 iMouse", "鼠标位置与按键状态（xy 当前位置，zw 点击位置）"),
        new("iDate", "vec4", "uniform vec4 iDate", "日期时间（年、月、日、秒）"),
        new("iSampleRate", "float", "uniform float iSampleRate", "音频采样率（Sound Pass 常用）"),
        new("iChannel0", "sampler2D", "uniform sampler2D iChannel0", "输入通道 0"),
        new("iChannel1", "sampler2D", "uniform sampler2D iChannel1", "输入通道 1"),
        new("iChannel2", "sampler2D", "uniform sampler2D iChannel2", "输入通道 2"),
        new("iChannel3", "sampler2D", "uniform sampler2D iChannel3", "输入通道 3"),
        new("iChannelResolution", "vec3[4]", "uniform vec3 iChannelResolution[4]", "四个输入通道的分辨率"),
    ];

    private static readonly FrozenDictionary<string, ShadertoyUniformInfo> ByName =
        All.ToFrozenDictionary(static u => u.Name, StringComparer.Ordinal);

    public static bool TryGet(string name, out ShadertoyUniformInfo info)
        => ByName.TryGetValue(name, out info);

    public static bool TryGet(ReadOnlySpan<char> name, out ShadertoyUniformInfo info)
    {
        foreach (var item in All)
        {
            if (item.Name.AsSpan().SequenceEqual(name))
            {
                info = item;
                return true;
            }
        }

        info = default;
        return false;
    }

    /// <summary>该 uniform 是否允许在当前 Pass 中使用。</summary>
    public static bool IsAllowed(ShadertoyPassKind kind, string name)
        => kind != ShadertoyPassKind.Sound || IsAllowedInSound(name.AsSpan());

    /// <summary>该 uniform 是否允许在当前 Pass 中使用（span 版本，校验器热路径不分配）。</summary>
    public static bool IsAllowed(ShadertoyPassKind kind, ReadOnlySpan<char> name)
        => kind != ShadertoyPassKind.Sound || IsAllowedInSound(name);

    private static bool IsAllowedInSound(ReadOnlySpan<char> name)
    {
        if (name.SequenceEqual("iTime") || name.SequenceEqual("iTimeDelta")
            || name.SequenceEqual("iSampleRate") || name.SequenceEqual("iChannelResolution"))
        {
            return true;
        }

        return name.StartsWith("iChannel", StringComparison.Ordinal)
            && name.Length == 9 && name[8] is >= '0' and <= '3';
    }
}
