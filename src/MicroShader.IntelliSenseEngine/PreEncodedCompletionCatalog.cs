using System.Buffers;
using System.Text.Json;
using MicroShader.ShaderLab;

namespace MicroShader.IntelliSenseEngine;

/// <summary>预编码后的单条补全候选项：名字用于前缀匹配，JSON 片段直接写进响应。</summary>
public readonly struct PreEncodedCompletionItem
{
    public PreEncodedCompletionItem(string name, ReadOnlyMemory<byte> json)
    {
        Name = name;
        Json = json;
    }

    /// <summary>候选标签（同时用于不分配的前缀匹配）。</summary>
    public string Name { get; }

    /// <summary>完整 JSON 对象片段的 UTF-8 字节（只读，静态初始化后不再变化）。</summary>
    public ReadOnlyMemory<byte> Json { get; }
}

/// <summary>
/// GLSL 内建表与 ShaderToy 内建 uniform 的预编码补全目录。
/// </summary>
/// <remarks>
/// "为什么在静态初始化编码"：这两张表都是编译期固定知识，热路径每次补全都要为每条命中项
/// 逐字段调用 Utf8JsonWriter（并拼接 sortText/detail）。预编码成只读 UTF-8 JSON 片段后，
/// 热路径只需做前缀匹配再 <c>WriteRawValue</c>，不再分配字符串、不再逐项建对象。
/// "匹配口径"：与 <see cref="IntelliSenseService"/> 既有口径一致 ——
/// 大小写不敏感的 OrdinalIgnoreCase 前缀匹配（空前缀匹配全部）；不改变候选顺序与内容。
/// </remarks>
public static class PreEncodedCompletionCatalog
{
    private const int KindVariable = 6;

    /// <summary>GLSL 内建（类型 → 函数 → 关键字），顺序与 <see cref="GlslBuiltins.All"/> 一致。</summary>
    public static readonly PreEncodedCompletionItem[] GlslItems = BuildGlslItems();

    /// <summary>ShaderToy 内建 uniform，顺序与 <see cref="ShadertoyUniforms.All"/> 一致。</summary>
    public static readonly PreEncodedCompletionItem[] ShadertoyItems = BuildShadertoyItems();

    /// <summary>预编码目录的常驻字节预算（对齐 Phase 1 有界预算 256 KB；超出即静态初始化断言失败）。</summary>
    /// <remarks>
    /// 目录是静态常驻的：扩词表时必须同时看到“预算还剩多少”，否则热路径的零分配优化会
    /// 把内存无界地推给宿主。超过预算只改名/删冗余词，不得上调这个上限。
    /// </remarks>
    public const int MaxCatalogBytes = 256 * 1024;

    /// <summary>两张预编码表合计占用的货转 UTF-8 字节数（静态初始化时算好并做上限断言）。</summary>
    public static readonly int TotalBytes = ValidateBudget();

    private static int ValidateBudget()
    {
        var total = 0;
        foreach (var item in GlslItems)
        {
            total += item.Json.Length;
        }

        foreach (var item in ShadertoyItems)
        {
            total += item.Json.Length;
        }

        if (total > MaxCatalogBytes)
        {
            throw new InvalidOperationException(
                "预编码补全目录超出字节预算：" + total + " > " + MaxCatalogBytes + " 字节（请压缩词表后再提交）");
        }

        return total;
    }

    private static PreEncodedCompletionItem[] BuildGlslItems()
    {
        var items = new List<PreEncodedCompletionItem>(
            GlslBuiltins.Types.Length + GlslBuiltins.Functions.Length + GlslBuiltins.Keywords.Length);

        foreach (var builtin in GlslBuiltins.All())
        {
            var isType = GlslBuiltins.IsTypeName(builtin.Name);
            var json = Encode(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("label", builtin.Name);
                writer.WriteNumber("kind", builtin.LspKind);
                writer.WriteString("detail", builtin.Signature);
                writer.WriteString("sortText", (isType ? "0_" : "1_") + builtin.Name);
                writer.WriteEndObject();
            });

            items.Add(new PreEncodedCompletionItem(builtin.Name, json));
        }

        return items.ToArray();
    }

    private static PreEncodedCompletionItem[] BuildShadertoyItems()
    {
        var source = ShadertoyUniforms.All;
        var items = new List<PreEncodedCompletionItem>(source.Length);

        foreach (var uniform in source)
        {
            var json = Encode(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("label", uniform.Name);
                writer.WriteNumber("kind", KindVariable);
                writer.WriteString("detail", uniform.Type + "（ShaderToy 内置）");
                writer.WriteString("sortText", "1_" + uniform.Name);
                writer.WriteEndObject();
            });

            items.Add(new PreEncodedCompletionItem(uniform.Name, json));
        }

        return items.ToArray();
    }

    private static byte[] Encode(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true }))
        {
            write(writer);
            writer.Flush();
        }

        return buffer.WrittenSpan.ToArray();
    }
}
