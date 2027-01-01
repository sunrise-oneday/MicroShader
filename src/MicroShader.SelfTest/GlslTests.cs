using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MicroShader.DiagnosticEngine;
using MicroShader.Domain;
using MicroShader.IntelliSenseEngine;
using MicroShader.ShaderLab;

namespace MicroShader.SelfTest;

/// <summary>
/// GLSL 与 ShaderToy 多 Pass 支持：方言嗅探、切片、托管校验、补全/悬停与 DXC 绕过。
/// </summary>
internal static class GlslTests
{
    private const string Suite = "Glsl";

    public static void Register()
    {
        TestSuite.Add(Suite, "SniffAndSlice", SniffAndSlice);
        TestSuite.Add(Suite, "PlainGlsl", PlainGlsl);
        TestSuite.Add(Suite, "ShadertoySingleFile", ShadertoySingleFile);
        TestSuite.Add(Suite, "ShadertoySiblingCommon", ShadertoySiblingCommon);
        TestSuite.Add(Suite, "Validation", Validation);
        TestSuite.Add(Suite, "ServerSkipsDxc", ServerSkipsDxc);
        TestSuite.Add(Suite, "PreEncodedCatalog", PreEncodedCatalog);
    }

    private static void PreEncodedCatalog()
    {
        var expectedGlsl = GlslBuiltins.Types.Length + GlslBuiltins.Functions.Length + GlslBuiltins.Keywords.Length;
        Check.Equal(expectedGlsl, PreEncodedCompletionCatalog.GlslItems.Length, "GLSL 内建预编码目录规模必须与内建表一致");
        var vec3 = Array.Find(PreEncodedCompletionCatalog.GlslItems, static item => item.Name == "vec3");
        Check.True(vec3.Name == "vec3", "必须预编码 vec3 类型");
        var vec3Json = Encoding.UTF8.GetString(vec3.Json.Span);
        Check.True(vec3Json.Contains("\"label\":\"vec3\"", StringComparison.Ordinal), "vec3 片段必须带 label");
        Check.True(vec3Json.Contains("\"sortText\":\"0_vec3\"", StringComparison.Ordinal), "类型候选必须排 0_ 档");

        Check.Equal(ShadertoyUniforms.All.Length, PreEncodedCompletionCatalog.ShadertoyItems.Length, "ShaderToy uniform 预编码条目数必须一致");
        var iTime = Array.Find(PreEncodedCompletionCatalog.ShadertoyItems, static item => item.Name == "iTime");
        Check.True(iTime.Name == "iTime", "必须预编码 iTime uniform");
        var iTimeJson = Encoding.UTF8.GetString(iTime.Json.Span);
        Check.True(iTimeJson.Contains("\"kind\":6", StringComparison.Ordinal), "uniform 候选 kind 必须是 Variable(6)");
        Check.True(iTimeJson.Contains("\"sortText\":\"1_iTime\"", StringComparison.Ordinal), "uniform 候选必须排 1_ 档");

        Check.True(
            PreEncodedCompletionCatalog.TotalBytes > 0 &&
            PreEncodedCompletionCatalog.TotalBytes <= PreEncodedCompletionCatalog.MaxCatalogBytes,
            "预编码目录常驻字节必须不超预算（实际 " + PreEncodedCompletionCatalog.TotalBytes
            + " / " + PreEncodedCompletionCatalog.MaxCatalogBytes + "）");
        TestCaseHelpers.Report(
            "预编码目录字节：" + PreEncodedCompletionCatalog.TotalBytes + " / "
            + PreEncodedCompletionCatalog.MaxCatalogBytes);
    }

    private static void SniffAndSlice()
    {
        const string sniffText = "// mainImage iResolution\nvoid main() { float iTime = 0.0; }\n/* iFrame */\nfloat s = 1.0; // iChannel0\n";
        var markers = GlslDialectSniffer.SniffMarkers(sniffText.AsSpan());
        Check.True((markers & ShadertoyMarker.ITime) != 0, "正文里的 iTime 必须被嗅探到");
        Check.True((markers & ShadertoyMarker.ITime) == markers, "注释与字符串里的特征词不得计入");

        Check.Equal(GlslDialect.None, GlslDialectSniffer.Detect("plain.hlsl", null, "void main() {}".AsSpan()),
            "非 .glsl 扩展且非 glsl 语言不得判为 GLSL");
        Check.Equal(GlslDialect.Glsl, GlslDialectSniffer.Detect("plain.glsl", null, "void main() {}".AsSpan()),
            "无 ShaderToy 特征的 .glsl 判为普通 GLSL");
        Check.Equal(GlslDialect.Glsl,
            GlslDialectSniffer.Detect("plain.txt", "glsl", "void main() {}".AsSpan()),
            "glsl 语言 ID 也进入 GLSL 方言");
        Check.Equal(GlslDialect.Shadertoy,
            GlslDialectSniffer.Detect("x.glsl", null, "void mainImage(out vec4 c, in vec2 p) { c = vec4(iTime); }".AsSpan()),
            "正文含 ShaderToy 特征时判为 Shadertoy");

        var tempDir = Path.Combine(Path.GetTempPath(), "microshader-glsl-sniff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "common.glsl"), "const float K = 1.0;\n");
            Check.Equal(GlslDialect.Shadertoy,
                GlslDialectSniffer.Detect(Path.Combine(tempDir, "helper.glsl"), null, "void main() {}".AsSpan()),
                "同目录存在 Pass 文件时判为 Shadertoy");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        const string multi = "// Common\nconst float K = 1.0;\n// Buffer A\nvoid mainImage(out vec4 c, in vec2 p) { c = vec4(K); }\n// Image\nvoid mainImage(out vec4 c, in vec2 p) { c = vec4(K); }\n// Sound\nvoid mainSound(in vec2 p, out vec2 s) { s = vec2(0.0); }\n";
        var slices = ShadertoyPassSlicer.ScanSingleFile("multi.glsl", multi.AsSpan());
        Check.Equal(4, slices.Count, "单文件多 Pass 必须切出 4 段");
        var expectedKinds = new[] { ShadertoyPassKind.Common, ShadertoyPassKind.BufferA, ShadertoyPassKind.Image, ShadertoyPassKind.Sound };
        for (var i = 0; i < expectedKinds.Length; i++)
        {
            Check.Equal(expectedKinds[i], slices[i].PassKind, "切片顺序与 Pass 种类");
        }
        Check.Equal(0, slices[0].ByteOffset, "首段从偏移 0 开始");
        Check.Equal(multi.IndexOf("// Buffer A", StringComparison.Ordinal), slices[1].ByteOffset, "Buffer A 偏移必须指向分节注释行首");
        Check.Equal(multi.Length, slices.Sum(static s => s.ByteLength), "切片长度之和必须覆盖全文");
        foreach (var slice in slices)
        {
            Check.True(slice.ByteLength > 0, "切片长度必须为正");
            Check.Equal(slice.FileId, "multi.glsl", "FileId 保留来源文件名");
        }

        var parse = new ShaderLabStateMachine().Parse("multi.glsl", multi);
        Check.Equal(4, parse.Passes.Count, "切片器必须为单文件多 Pass 产出 4 个伪块");
        for (var i = 0; i < slices.Count; i++)
        {
            var snippet = parse.Passes[i];
            Check.Equal(ShaderBlockKind.GlslShadertoy, snippet.Kind, "单文件多 Pass 块类型必须是 GlslShadertoy");
            Check.Equal(slices[i].PassKind, snippet.PassKind, "伪块保留 Pass 种类");
            Check.Equal(slices[i].ByteOffset, snippet.ContentStartOffset, "伪块起始偏移与切片一致");
            Check.Equal(slices[i].ByteLength, snippet.ContentEndOffset - snippet.ContentStartOffset, "伪块长度与切片一致");
            Check.Equal(slices[i].ByteLength, snippet.RawHlslBlock.Length, "RawHlslBlock 必须直接引用源文本切片");
        }

        const string plain = "#version 330 core\nvoid main() {}\n";
        var plainParse = new ShaderLabStateMachine().Parse("plain.glsl", plain);
        Check.Equal(1, plainParse.Passes.Count, "普通 GLSL 整篇一个伪块");
        Check.Equal(ShaderBlockKind.Glsl, plainParse.Passes[0].Kind, "普通 GLSL 块类型必须是 Glsl");
        Check.Equal(ShadertoyPassKind.None, plainParse.Passes[0].PassKind, "普通 GLSL 没有 Pass 种类");
        Check.Equal(0, plainParse.Passes[0].ContentStartOffset, "普通 GLSL 覆盖偏移 0");
        Check.Equal(plain.Length, plainParse.Passes[0].ContentEndOffset, "普通 GLSL 覆盖全文");

        TestCaseHelpers.Report("方言嗅探与 4 段单文件切片通过");
    }

    private static void PlainGlsl()
    {
        const string text = "#version 330 core\nlayout(location = 0) out vec4 fragColor;\nfloat luminance(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }\nvoid main() {\n    float n = length(vec3(1.0));\n    fragColor = vec4(vec3(n));\n}\n";
        var parse = new ShaderLabStateMachine().Parse("plain.glsl", text);
        var diagnostics = GlslValidator.Validate("plain.glsl", text, parse);
        Check.Equal(0, diagnostics.Count, "合法普通 GLSL 不应有诊断");

        var service = new IntelliSenseService(new IntelliSenseOptions { DocumentPath = "C:/shadertoy/plain.glsl" });
        var prefixJson = Complete(service, "vec", "file:///C:/shadertoy/plain.glsl", 0, 3);
        Check.NotNull(prefixJson, "GLSL 前缀补全必须有结果");
        var prefixLabels = Labels(prefixJson!);
        Check.Contains(prefixLabels, "vec3", "必须补出 GLSL 内建类型 vec3");
        Check.True(!prefixLabels.Contains("float4"), "GLSL 文档不得混入 HLSL 类型 float4");
        Check.True(!prefixLabels.Contains("_Time"), "GLSL 文档不得混入 Unity 内建 uniform");

        var textureJson = Complete(service, "tex", "file:///C:/shadertoy/plain.glsl", 0, 3);
        Check.NotNull(textureJson, "GLSL 内建函数前缀补全必须有结果");
        Check.Contains(Labels(textureJson!), "texture", "必须补出 GLSL 内建函数 texture");

        var hoverLine = Array.FindIndex(text.Split('\n'), static l => l.Contains("length", StringComparison.Ordinal));
        var hoverColumn = text.Split('\n')[hoverLine].IndexOf("length", StringComparison.Ordinal) + 2;
        var hoverJson = Hover(service, text, "file:///C:/shadertoy/plain.glsl", hoverLine, hoverColumn);
        Check.NotNull(hoverJson, "GLSL 内建函数悬停必须有内容");
        Check.True(hoverJson!.Contains("length", StringComparison.Ordinal), "悬停必须含 length 签名");
        Check.True(hoverJson.Contains("glsl", StringComparison.Ordinal), "GLSL 悬停围栏使用 glsl");

        var badBrace = GlslValidator.Validate("plain.glsl", "void main() {\n", new ShaderLabStateMachine().Parse("plain.glsl", "void main() {\n"));
        Check.True(badBrace.Any(static d => d.Code == GlslDiagnosticCodes.UnclosedBrace), "未闭合大括号必须报 GL0001");
        var extraBrace = GlslValidator.Validate("plain.glsl", "void main() {} }\n", new ShaderLabStateMachine().Parse("plain.glsl", "void main() {} }\n"));
        Check.True(extraBrace.Any(static d => d.Code == GlslDiagnosticCodes.UnexpectedCloseBrace), "多余右大括号必须报 GL0002");
        var badIf = GlslValidator.Validate("plain.glsl", "#if defined(X)\nvoid main() {}\n", new ShaderLabStateMachine().Parse("plain.glsl", "#if defined(X)\nvoid main() {}\n"));
        Check.True(badIf.Any(static d => d.Code == GlslDiagnosticCodes.UnterminatedPreprocessorIf), "#if 未闭合必须报 GL0004");
        var badEndif = GlslValidator.Validate("plain.glsl", "#endif\nvoid main() {}\n", new ShaderLabStateMachine().Parse("plain.glsl", "#endif\nvoid main() {}\n"));
        Check.True(badEndif.Any(static d => d.Code == GlslDiagnosticCodes.UnexpectedPreprocessorDirective), "多余 #endif 必须报 GL0005");

        TestCaseHelpers.Report("普通 GLSL 补全/悬停/结构校验通过");
    }

    private static void ShadertoySingleFile()
    {
        const string text =
            "// Common\n" +
            "#define commonScale 2.0\n" +
            "const float commonBias = 0.25;\n" +
            "float commonFn(float x) { return x * commonScale + commonBias; }\n" +
            "\n" +
            "// Buffer A\n" +
            "void mainImage(out vec4 fragColor, in vec2 fragCoord) {\n" +
            "    float b = commonFn(fragCoord.x);\n" +
            "    fragColor = vec4(float(iFrame), b, 0.0, 1.0);\n" +
            "}\n" +
            "\n" +
            "// Image\n" +
            "void mainImage(out vec4 fragColor, in vec2 fragCoord) {\n" +
            "    fragColor = vec4(commonFn(fragCoord.x));\n" +
            "}\n" +
            "\n" +
            "// Sound\n" +
            "void mainSound(in vec2 fragCoord, out vec2 sample) {\n" +
            "    float s = float(iFrame);\n" +
            "    sample = vec2(iF, s);\n" +
            "}\n";

        var parse = new ShaderLabStateMachine().Parse("single.glsl", text);
        var diagnostics = GlslValidator.Validate("single.glsl", text, parse);
        var misuse = diagnostics.Where(static d => d.Code == GlslDiagnosticCodes.PassScopedBuiltinMisuse).ToList();
        Check.Equal(1, misuse.Count, "只有 Sound Pass 的 iFrame 需要报警");
        Check.Equal(DiagnosticSeverity.Warning, misuse[0].Severity, "跨 Pass 误用必须是 Warning");
        Check.True(misuse[0].Message.Contains("Sound", StringComparison.Ordinal), "提示必须指明 Sound Pass");
        Check.True(!diagnostics.Any(static d => d.Code == GlslDiagnosticCodes.MissingEntryPoint), "四个 Pass 的入口函数都齐全");

        var service = new IntelliSenseService(new IntelliSenseOptions { DocumentPath = "C:/shadertoy/single.glsl" });
        var lines = text.Split('\n');
        var bufferLine = Array.FindIndex(lines, static l => l.Contains("float b = commonFn", StringComparison.Ordinal));
        var prefixColumn = lines[bufferLine].IndexOf("commonFn", StringComparison.Ordinal) + 4;
        var commonJson = Complete(service, text, "file:///C:/shadertoy/single.glsl", bufferLine, prefixColumn);
        Check.NotNull(commonJson, "单文件多 Pass 下 Common 符号必须可补全");
        var commonLabels = Labels(commonJson!);
        Check.Contains(commonLabels, "commonScale", "Common 宏必须进入 Buffer A 补全");
        Check.Contains(commonLabels, "commonBias", "Common 常量必须进入 Buffer A 补全");
        Check.Contains(commonLabels, "commonFn", "Common 函数必须进入 Buffer A 补全");

        var bufferIfLine = Array.FindIndex(lines, static l => l.Contains("float(iFrame)", StringComparison.Ordinal) && l.Contains("fragColor =", StringComparison.Ordinal));
        var bufferIfColumn = lines[bufferIfLine].IndexOf("iF", StringComparison.Ordinal) + 2;
        var bufferIfJson = Complete(service, text, "file:///C:/shadertoy/single.glsl", bufferIfLine, bufferIfColumn);
        Check.NotNull(bufferIfJson, "Buffer A 的 iFrame 前缀补全必须有结果");
        Check.Contains(Labels(bufferIfJson!), "iFrame", "Buffer A 必须能补出 iFrame");

        var soundIfLine = Array.FindIndex(lines, static l => l.Contains("vec2(iF, s)", StringComparison.Ordinal));
        var soundIfColumn = lines[soundIfLine].IndexOf("iF", StringComparison.Ordinal) + 2;
        var soundIfJson = Complete(service, text, "file:///C:/shadertoy/single.glsl", soundIfLine, soundIfColumn);
        Check.NotNull(soundIfJson, "Sound 的 iF 前缀补全必须有结果");
        Check.True(!Labels(soundIfJson!).Contains("iFrame"), "Sound Pass 不得补出 iFrame");

        TestCaseHelpers.Report("单文件多 Pass 作用域与 Common 符号补全通过");
    }

    private static void ShadertoySiblingCommon()
    {
        var dir = Path.Combine(Path.GetTempPath(), "microshader-shadertoy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var commonPath = Path.Combine(dir, "common.glsl");
            var bufferPath = Path.Combine(dir, "bufferA.glsl");
            var soundPath = Path.Combine(dir, "sound.glsl");

            const string common = "#define sharedScale 2.0\nconst float sharedBias = 0.25;\nfloat sharedFunc(float x) { return x * sharedScale + sharedBias; }\n";
            const string buffer =
                "void mainImage(out vec4 fragColor, in vec2 fragCoord) {\n" +
                "    float v = shared;\n" +
                "    float h = float(iFrame);\n" +
                "    fragColor = vec4(v, h, 0.0, 1.0);\n" +
                "}\n";
            const string sound =
                "void mainSound(in vec2 fragCoord, out vec2 sample) {\n" +
                "    float s = float(iFrame);\n" +
                "    sample = vec2(s, 0.0);\n" +
                "}\n";
            File.WriteAllText(commonPath, common);
            File.WriteAllText(bufferPath, buffer);
            File.WriteAllText(soundPath, sound);

            Check.Equal(GlslDialect.Shadertoy, GlslDialectSniffer.Detect(bufferPath, null, buffer.AsSpan()), "同目录 Pass 文件判为 Shadertoy");
            var bufferParse = new ShaderLabStateMachine().Parse(bufferPath, buffer);
            Check.Equal(1, bufferParse.Passes.Count, "同目录 Pass 文件整篇一个块");
            Check.Equal(ShaderBlockKind.GlslShadertoy, bufferParse.Passes[0].Kind, "同目录 Pass 文件块类型");
            Check.Equal(ShadertoyPassKind.BufferA, bufferParse.Passes[0].PassKind, "bufferA.glsl 识别为 BufferA");
            Check.Equal(0, GlslValidator.Validate(bufferPath, buffer, bufferParse).Count, "Buffer A 中 iFrame 合法且入口齐全");

            var soundParse = new ShaderLabStateMachine().Parse(soundPath, sound);
            Check.Equal(ShadertoyPassKind.Sound, soundParse.Passes[0].PassKind, "sound.glsl 识别为 Sound");
            var soundDiagnostics = GlslValidator.Validate(soundPath, sound, soundParse);
            Check.True(soundDiagnostics.Any(static d => d.Code == GlslDiagnosticCodes.PassScopedBuiltinMisuse),
                "Sound 文件里的 iFrame 必须报警");

            var source = new DiskFileSource();
            var cache = new IncludeSymbolCache();
            using (var warmer = new IncludeSymbolWarmer(source, cache, new IncludeSymbolOptions { RunWorker = false }))
            {
                var uri = FileUri.FromPath(bufferPath);
                warmer.Enqueue(uri, bufferPath, buffer);
                warmer.Drain();
            }

            var service = new IntelliSenseService(
                new IntelliSenseOptions { DocumentPath = bufferPath },
                new IncludeSymbolProvider
                {
                    Cache = cache,
                    Files = source,
                    PathFromUri = _ => bufferPath,
                });
            var uri2 = FileUri.FromPath(bufferPath);
            var line = 1;
            var column = buffer.Split('\n')[line].IndexOf("shared;", StringComparison.Ordinal) + "shared".Length;
            var json = Complete(service, buffer, uri2, line, column);
            Check.NotNull(json, "同目录 Common 隐式注入后必须能补全 shared 前缀");
            var labels = Labels(json!);
            Check.Contains(labels, "sharedScale", "Common 宏必须进入同目录 Buffer 补全");
            Check.Contains(labels, "sharedBias", "Common 常量必须进入同目录 Buffer 补全");
            Check.Contains(labels, "sharedFunc", "Common 函数必须进入同目录 Buffer 补全");

            TestCaseHelpers.Report("同目录 common.glsl 隐式注入与 Sound 作用域通过");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void Validation()
    {
        const string missingEntry = "void main() {\n}\n";
        var missingParse = new ShaderLabStateMachine().Parse("temp/bufferA.glsl", missingEntry);
        var missingDiags = GlslValidator.Validate("temp/bufferA.glsl", missingEntry, missingParse);
        Check.True(missingDiags.Any(static d => d.Code == GlslDiagnosticCodes.MissingEntryPoint), "Buffer/Image 缺少 mainImage 必须报 GL0006");

        const string badSig = "void mainImage(float x, vec2 y) { }\n";
        var badSigParse = new ShaderLabStateMachine().Parse("temp/image.glsl", badSig);
        var badSigDiags = GlslValidator.Validate("temp/image.glsl", badSig, badSigParse);
        Check.True(badSigDiags.Any(static d => d.Code == GlslDiagnosticCodes.InvalidEntrySignature), "mainImage 签名不符合约定必须报 GL0007");

        var dir = Path.Combine(Path.GetTempPath(), "microshader-glsl-channel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "shader.glsl");
            const string channelText = "#iChannel0 \"missing.png\"\nvoid mainImage(out vec4 c, in vec2 p) { c = texture(iChannel0, p); }\n";
            var channelParse = new ShaderLabStateMachine().Parse(file, channelText);
            var channelDiags = GlslValidator.Validate(file, channelText, channelParse);
            var channelError = channelDiags.FirstOrDefault(static d => d.Code == GlslDiagnosticCodes.InvalidChannelPath);
            Check.True(channelError is not null, "#iChannel 指向不存在的本地文件必须报 GL0008");

            var existing = Path.Combine(dir, "ok.png");
            File.WriteAllBytes(existing, []);
            var okText = "#iChannel0 \"ok.png\"\nvoid mainImage(out vec4 c, in vec2 p) { c = texture(iChannel0, p); }\n";
            var okParse = new ShaderLabStateMachine().Parse(file, okText);
            var okDiags = GlslValidator.Validate(file, okText, okParse);
            Check.True(!okDiags.Any(static d => d.Code == GlslDiagnosticCodes.InvalidChannelPath), "存在的 #iChannel 本地文件不得误报");

            const string soundText = "// Sound\nvoid mainSound(in vec2 p, out vec2 s) {\n    float v = float(iFrame);\n    s = vec2(v);\n}\n";
            var soundParse = new ShaderLabStateMachine().Parse("single.glsl", soundText);
            var soundDiags = GlslValidator.Validate("single.glsl", soundText, soundParse);
            Check.True(soundDiags.Any(static d => d.Code == GlslDiagnosticCodes.PassScopedBuiltinMisuse), "Sound 中 iFrame 必须报 GL0009");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        TestCaseHelpers.Report("GLSL 结构、入口签名、#iChannel 与跨 Pass 校验通过");
    }

    private static void ServerSkipsDxc()
    {
        var exe = TryFindJitExe() ?? throw new SkipException("找不到 JIT 形态的 UnityShaderLsp.exe");
        var root = Path.Combine(Path.GetTempPath(), "microshader-glsl-dxc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dxcDir = Path.Combine(root, "dxc");
            Directory.CreateDirectory(dxcDir);
            File.WriteAllText(Path.Combine(dxcDir, "dxcompiler.dll"), "not a real dll");

            var glslPath = Path.Combine(root, "sound.glsl");
            const string glslText =
                "// Sound\nvoid mainSound(in vec2 fragCoord, out vec2 sample) {\n    float s = float(iFrame);\n    sample = vec2(s);\n}\n";
            File.WriteAllText(glslPath, glslText);
            var glslUri = FileUri.FromPath(glslPath);
            var langIdUri = "file:///virtual-language-id.txt";

            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("--dxc");
            info.ArgumentList.Add(dxcDir);
            info.ArgumentList.Add("--no-unity-bridge");

            var stderr = new StringBuilder();
            using var process = Process.Start(info) ?? throw new AssertionException("无法启动服务端");
            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is not null)
                {
                    lock (stderr)
                    {
                        stderr.AppendLine(args.Data);
                    }
                }
            };
            process.BeginErrorReadLine();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();

            Send(process, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"processId\":1,\"rootUri\":null,\"capabilities\":{}}}");
            Send(process, "{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}");
            Thread.Sleep(300);
            Send(process, "{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/didOpen\",\"params\":{\"textDocument\":{\"uri\":\""
                + JsonQuote(glslUri) + "\",\"languageId\":\"glsl\",\"version\":1,\"text\":\"" + JsonQuote(glslText) + "\"}}}");
            Send(process, "{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/didOpen\",\"params\":{\"textDocument\":{\"uri\":\""
                + JsonQuote(langIdUri) + "\",\"languageId\":\"glsl\",\"version\":1,\"text\":\"" + JsonQuote("void main() {}\n") + "\"}}}");
            Thread.Sleep(1500);
            Send(process, "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"shutdown\",\"params\":null}");
            Send(process, "{\"jsonrpc\":\"2.0\",\"method\":\"exit\"}");

            if (!process.WaitForExit(30_000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new AssertionException("GLSL 服务端会话未在 30 秒内结束");
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            var detail = "退出码=" + process.ExitCode + "；stderr=" + stderr + "；stdout="
                + stdout[..Math.Min(stdout.Length, 5000)];
            Check.True(
                stdout.Contains("GL0009", StringComparison.Ordinal),
                ".glsl 的 Sound iFrame 警告必须由托管校验器给出：路径绕过 DXC；" + detail);
            Check.True(!stdout.Contains("MS0012", StringComparison.Ordinal),
                "打开 GLSL 不得初始化 DXC（伪 dxcompiler.dll 不应被加载）；" + detail);
            var publishCount = 0;
            var at = 0;
            while ((at = stdout.IndexOf("textDocument/publishDiagnostics", at, StringComparison.Ordinal)) >= 0)
            {
                publishCount++;
                at += 10;
            }

            Check.True(publishCount >= 2, "两个 GLSL 文档都应收到 publishDiagnostics，实际 " + publishCount + "；" + detail);
            TestCaseHelpers.Report("GLSL 经扩展名与语言 ID 均绕过 DXC 初始化");
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void Send(Process process, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes("Content-Length: " + bytes.Length + "\r\n\r\n");
        process.StandardInput.BaseStream.Write(header, 0, header.Length);
        process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
        process.StandardInput.BaseStream.Flush();
    }

    private static string? TryFindJitExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MicroShader.sln")))
            {
                var candidate = Path.Combine(dir.FullName, "src", "MicroShader.Server", "bin", "Release", "net10.0", "UnityShaderLsp.exe");
                return File.Exists(candidate) ? candidate : null;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static string JsonQuote(string value)
    {
        var sb = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    private static string? Complete(IntelliSenseService service, string text, string uri, int line, int character)
    {
        var writer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(writer))
        {
            if (!service.ProvideCompletions(new PositionRequest(uri, text, line, character), json))
            {
                return null;
            }
        }

        return Encoding.UTF8.GetString(writer.WrittenSpan);
    }

    private static string? Hover(IntelliSenseService service, string text, string uri, int line, int character)
    {
        var writer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(writer))
        {
            if (!service.ProvideHover(new PositionRequest(uri, text, line, character), json))
            {
                return null;
            }
        }

        return Encoding.UTF8.GetString(writer.WrittenSpan);
    }

    private static List<string> Labels(string json)
    {
        var labels = new List<string>();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("items", out var items))
        {
            return labels;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("label", out var value) && value.ValueKind == JsonValueKind.String)
            {
                labels.Add(value.GetString()!);
            }
        }

        return labels;
    }

    private sealed class DiskFileSource : IIncludeFileSource
    {
        public bool TryResolve(string currentPhysicalPath, string virtualPath, out string physicalPath)
        {
            physicalPath = string.Empty;
            return false;
        }

        public bool TryResolveRelative(string currentPhysicalPath, string target, out string physicalPath)
        {
            physicalPath = string.Empty;
            return false;
        }

        public bool TryRead(string physicalPath, out string text)
        {
            if (File.Exists(physicalPath))
            {
                text = File.ReadAllText(physicalPath);
                return true;
            }

            text = string.Empty;
            return false;
        }

        public long GetStamp(string physicalPath)
        {
            try
            {
                return File.Exists(physicalPath) ? File.GetLastWriteTimeUtc(physicalPath).Ticks : 0;
            }
            catch (IOException)
            {
                return 0;
            }
        }
    }
}
