using System.Collections.Frozen;

namespace MicroShader.IntelliSenseEngine;

/// <summary>GLSL 语言内建类型、函数与关键字的静态知识表（不外置任何 ShaderToy 或引擎源码）。</summary>
public static class GlslBuiltins
{
    public static readonly BuiltinSymbol[] Types =
    [
        new("void", 22, "void", "无返回值类型"),
        new("bool", 22, "内建类型", "布尔标量"),
        new("int", 22, "内建类型", "32 位有符号整数标量"),
        new("uint", 22, "内建类型", "32 位无符号整数标量"),
        new("float", 22, "内建类型", "32 位浮点标量"),
        new("double", 22, "内建类型", "64 位浮点标量"),
        new("vec2", 22, "内建类型", "二维浮点向量"),
        new("vec3", 22, "内建类型", "三维浮点向量"),
        new("vec4", 22, "内建类型", "四维浮点向量"),
        new("bvec2", 22, "内建类型", "二维布尔向量"),
        new("bvec3", 22, "内建类型", "三维布尔向量"),
        new("bvec4", 22, "内建类型", "四维布尔向量"),
        new("ivec2", 22, "内建类型", "二维整数向量"),
        new("ivec3", 22, "内建类型", "三维整数向量"),
        new("ivec4", 22, "内建类型", "四维整数向量"),
        new("uvec2", 22, "内建类型", "二维无符号整数向量"),
        new("uvec3", 22, "内建类型", "三维无符号整数向量"),
        new("uvec4", 22, "内建类型", "四维无符号整数向量"),
        new("dvec2", 22, "内建类型", "二维双精度向量"),
        new("dvec3", 22, "内建类型", "三维双精度向量"),
        new("dvec4", 22, "内建类型", "四维双精度向量"),
        new("mat2", 22, "内建类型", "2x2 浮点矩阵"),
        new("mat3", 22, "内建类型", "3x3 浮点矩阵"),
        new("mat4", 22, "内建类型", "4x4 浮点矩阵"),
        new("mat2x2", 22, "内建类型", "2 列 2 行浮点矩阵"),
        new("mat2x3", 22, "内建类型", "2 列 3 行浮点矩阵"),
        new("mat2x4", 22, "内建类型", "2 列 4 行浮点矩阵"),
        new("mat3x2", 22, "内建类型", "3 列 2 行浮点矩阵"),
        new("mat3x3", 22, "内建类型", "3 列 3 行浮点矩阵"),
        new("mat3x4", 22, "内建类型", "3 列 4 行浮点矩阵"),
        new("mat4x2", 22, "内建类型", "4 列 2 行浮点矩阵"),
        new("mat4x3", 22, "内建类型", "4 列 3 行浮点矩阵"),
        new("mat4x4", 22, "内建类型", "4 列 4 行浮点矩阵"),
        new("sampler2D", 22, "内建类型", "二维纹理采样器"),
        new("sampler3D", 22, "内建类型", "三维纹理采样器"),
        new("samplerCube", 22, "内建类型", "立方体纹理采样器"),
        new("sampler2DShadow", 22, "内建类型", "二维阴影采样器"),
        new("samplerCubeShadow", 22, "内建类型", "立方体阴影采样器"),
        new("sampler2DArray", 22, "内建类型", "二维纹理数组采样器"),
        new("sampler2DArrayShadow", 22, "内建类型", "二维纹理数组阴影采样器"),
        new("isampler2D", 22, "内建类型", "二维整数纹理采样器"),
        new("isampler3D", 22, "内建类型", "三维整数纹理采样器"),
        new("isamplerCube", 22, "内建类型", "立方体整数纹理采样器"),
        new("usampler2D", 22, "内建类型", "二维无符号整数纹理采样器"),
        new("usampler3D", 22, "内建类型", "三维无符号整数纹理采样器"),
        new("usamplerCube", 22, "内建类型", "立方体无符号整数纹理采样器"),
        new("image2D", 22, "内建类型", "二维图像类型（GLSL 4.60）"),
        new("image3D", 22, "内建类型", "三维图像类型（GLSL 4.60）"),
        new("imageCube", 22, "内建类型", "立方体图像类型（GLSL 4.60）"),
        new("atomic_uint", 22, "内建类型", "原子计数器类型（GLSL 4.60）"),
    ];

    public static readonly BuiltinSymbol[] Functions =
    [
        new("abs", 3, "genType abs(genType x)", "绝对值"),
        new("acos", 3, "genType acos(genType x)", "反余弦"),
        new("all", 3, "bool all(bvec x)", "所有分量为真"),
        new("any", 3, "bool any(bvec x)", "任一分量为真"),
        new("asin", 3, "genType asin(genType x)", "反正弦"),
        new("atan", 3, "genType atan(genType y, genType x)", "反正切"),
        new("ceil", 3, "genType ceil(genType x)", "向上取整"),
        new("clamp", 3, "genType clamp(genType x, genType minVal, genType maxVal)", "夹取到区间"),
        new("cos", 3, "genType cos(genType x)", "余弦"),
        new("cross", 3, "vec3 cross(vec3 x, vec3 y)", "三维叉积"),
        new("dFdx", 3, "genType dFdx(genType p)", "屏幕空间 x 偏导"),
        new("dFdy", 3, "genType dFdy(genType p)", "屏幕空间 y 偏导"),
        new("distance", 3, "float distance(genType p0, genType p1)", "欧氏距离"),
        new("dot", 3, "float dot(genType x, genType y)", "点积"),
        new("equal", 3, "bvec equal(vec x, vec y)", "逐分量相等比较"),
        new("exp", 3, "genType exp(genType x)", "自然指数"),
        new("exp2", 3, "genType exp2(genType x)", "以 2 为底的指数"),
        new("floor", 3, "genType floor(genType x)", "向下取整"),
        new("fract", 3, "genType fract(genType x)", "取小数部分"),
        new("fwidth", 3, "genType fwidth(genType p)", "屏幕空间导数绝对值和"),
        new("greaterThan", 3, "bvec greaterThan(vec x, vec y)", "逐分量大于比较"),
        new("inverse", 3, "mat inverse(mat m)", "矩阵求逆"),
        new("inversesqrt", 3, "genType inversesqrt(genType x)", "平方根倒数"),
        new("length", 3, "float length(genType x)", "向量长度"),
        new("lessThan", 3, "bvec lessThan(vec x, vec y)", "逐分量小于比较"),
        new("log", 3, "genType log(genType x)", "自然对数"),
        new("log2", 3, "genType log2(genType x)", "以 2 为底对数"),
        new("matrixCompMult", 3, "mat matrixCompMult(mat x, mat y)", "逐分量矩阵乘法"),
        new("max", 3, "genType max(genType x, genType y)", "较大者"),
        new("min", 3, "genType min(genType x, genType y)", "较小者"),
        new("mix", 3, "genType mix(genType x, genType y, float a)", "线性插值"),
        new("mod", 3, "genType mod(genType x, float y)", "取模"),
        new("normalize", 3, "genType normalize(genType x)", "向量单位化"),
        new("not", 3, "bvec not(bvec x)", "布尔取反"),
        new("notEqual", 3, "bvec notEqual(vec x, vec y)", "逐分量不等比较"),
        new("pow", 3, "genType pow(genType x, genType y)", "幂运算"),
        new("reflect", 3, "genType reflect(genType I, genType N)", "反射向量"),
        new("refract", 3, "genType refract(genType I, genType N, float eta)", "折射向量"),
        new("round", 3, "genType round(genType x)", "四舍五入"),
        new("sign", 3, "genType sign(genType x)", "符号函数"),
        new("sin", 3, "genType sin(genType x)", "正弦"),
        new("smoothstep", 3, "genType smoothstep(genType edge0, genType edge1, genType x)", "平滑阶跃插值"),
        new("sqrt", 3, "genType sqrt(genType x)", "平方根"),
        new("step", 3, "genType step(genType edge, genType x)", "阶跃函数"),
        new("tan", 3, "genType tan(genType x)", "正切"),
        new("texelFetch", 3, "gvec4 texelFetch(gsampler2D sampler, ivec2 P, int lod)", "按纹理坐标读取单个纹素"),
        new("texture", 3, "vec4 texture(sampler2D sampler, vec2 P)", "采样二维纹理"),
        new("textureGrad", 3, "vec4 textureGrad(sampler2D sampler, vec2 P, vec2 dPdx, vec2 dPdy)", "带显式梯度的纹理采样"),
        new("textureLod", 3, "vec4 textureLod(sampler2D sampler, vec2 P, float lod)", "指定 mip 层级的纹理采样"),
        new("textureSize", 3, "ivec2 textureSize(gsampler2D sampler, int lod)", "查询纹理尺寸"),
        new("transpose", 3, "mat transpose(mat m)", "矩阵转置"),
    ];

    public static readonly BuiltinSymbol[] Keywords =
    [
        new("uniform", 14, "关键字", "只读 uniform 声明"),
        new("const", 14, "关键字", "编译期常量"),
        new("in", 14, "关键字", "函数输入参数方向"),
        new("out", 14, "关键字", "函数输出参数方向"),
        new("inout", 14, "关键字", "输入输出参数"),
        new("layout", 14, "关键字", "接口布局限定符"),
        new("precision", 14, "关键字", "默认精度声明"),
        new("highp", 14, "关键字", "高精度限定符"),
        new("mediump", 14, "关键字", "中精度限定符"),
        new("lowp", 14, "关键字", "低精度限定符"),
        new("attribute", 14, "关键字", "顶点属性（GLSL ES 1.00）"),
        new("varying", 14, "关键字", "阶段间变量（GLSL ES 1.00）"),
        new("struct", 14, "关键字", "结构体声明"),
        new("discard", 14, "关键字", "丢弃片元"),
        new("return", 14, "关键字", "返回值"),
        new("if", 14, "关键字", "条件分支"),
        new("else", 14, "关键字", "条件分支否则"),
        new("for", 14, "关键字", "循环"),
        new("while", 14, "关键字", "循环"),
        new("break", 14, "关键字", "跳出循环或 switch"),
        new("continue", 14, "关键字", "继续下一轮循环"),
    ];

    private static readonly FrozenSet<string> Names = BuildNames();

    private static readonly FrozenSet<string> TypeNames =
        Types.Select(static b => b.Name).ToFrozenSet(StringComparer.Ordinal);

    private static FrozenSet<string> BuildNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Types)
        {
            names.Add(item.Name);
        }

        foreach (var item in Functions)
        {
            names.Add(item.Name);
        }

        foreach (var item in Keywords)
        {
            names.Add(item.Name);
        }

        return names.ToFrozenSet(StringComparer.Ordinal);
    }

    public static IEnumerable<BuiltinSymbol> All()
    {
        foreach (var item in Types)
        {
            yield return item;
        }

        foreach (var item in Functions)
        {
            yield return item;
        }

        foreach (var item in Keywords)
        {
            yield return item;
        }
    }

    public static bool ContainsName(string name) => Names.Contains(name);

    public static bool IsTypeName(string name) => TypeNames.Contains(name);
}
