using System.Text;
using System.Text.Json;

namespace MicroShaderAwaBridge;

// MicroShader AwA Code 原生扩展桥：只负责在激活时把扩展包内置的 UnityShaderLsp.exe
// 通过 AwA 原生 LSP 托管注册进去，从而摆脱外部 Node.js 与 JS 扩展宿主依赖。
// 协议：AwA Extension Host Native Protocol v2（stdin/stdout UTF-8 NDJSON，stdout 只写协议帧）。
internal static class Program
{
    private static readonly object WriteGate = new();
    private static readonly TextWriter Stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 4096) { AutoFlush = true };
    private static long generation;
    private static string extensionDir = string.Empty;
    private static int callbackSeq;
    private static bool lspRegistered;

    public static int Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        // AwA 原生桥不依赖命令行参数，所有配置由宿主经 initialize 帧下发。

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string kind = GetString(root, "kind") ?? string.Empty;
                switch (kind)
                {
                    case "request":
                        HandleRequest(root);
                        break;
                    case "notification":
                    case "callbackResponse":
                    case "cancel":
                        // 当前桥不发起长任务、不订阅宿主通知，callbackResponse 到达即证明注册完成。
                        break;
                }
            }
            catch (Exception ex)
            {
                Log("parse/dispatch error: " + ex.Message);
            }
        }
        return 0;
    }

    private static void HandleRequest(JsonElement root)
    {
        int id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number
            ? idEl.GetInt32()
            : 0;
        string method = GetString(root, "method") ?? string.Empty;
        var p = root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? pEl : default;

        switch (method)
        {
            case "initialize":
            {
                if (p.ValueKind == JsonValueKind.Object)
                {
                    if (p.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number)
                        generation = g.GetInt64();
                    if (p.TryGetProperty("extensionPaths", out var paths) && paths.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in paths.EnumerateArray())
                        {
                            var s = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(s)) { extensionDir = Path.GetFullPath(s); break; }
                        }
                    }
                    if (extensionDir.Length == 0 &&
                        p.TryGetProperty("developmentExtensionPaths", out var devPaths) && devPaths.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in devPaths.EnumerateArray())
                        {
                            var s = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(s)) { extensionDir = Path.GetFullPath(s); break; }
                        }
                    }
                }

                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("kind", "response");
                    w.WriteNumber("generation", generation);
                    w.WriteNumber("id", id);
                    w.WriteBoolean("ok", true);
                    w.WriteStartObject("result");
                    w.WriteNumber("protocolVersion", 2);
                    w.WriteNumber("generation", generation);
                    w.WriteString("hostKind", "native");
                    w.WriteString("sdkVersion", "0.1.0");
                    w.WriteString("documentSync", "none");
                    w.WriteStartArray("capabilities");
                    w.WriteStringValue("bidirectionalCallbacks");
                    w.WriteStringValue("commandLifecycleEvents");
                    w.WriteStringValue("requestCancellation");
                    w.WriteStringValue("explicitActivation");
                    w.WriteEndArray();
                    w.WriteNumber("hostPid", Environment.ProcessId);
                    w.WriteNumber("bridgePid", Environment.ProcessId);
                    w.WriteString("commit", "");
                    w.WriteString("version", "0.1.45");
                    w.WriteString("nodeVersion", "");
                    w.WriteString("nodeModulesAbi", "");
                    w.WriteNumber("proxyIdentifierCount", 0);
                    w.WriteStartArray("observedMainThreadCalls"); w.WriteEndArray();
                    w.WriteStartArray("unsupportedMainThreadCalls"); w.WriteEndArray();
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
                WriteRaw(ms.ToArray());
                break;
            }
            case "activate":
            {
                WriteEmptyOk(id);
                TryRegisterLsp();
                break;
            }
            case "shutdown":
            {
                WriteEmptyOk(id);
                Environment.Exit(0);
                break;
            }
            default:
            {
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("kind", "response");
                    w.WriteNumber("generation", generation);
                    w.WriteNumber("id", id);
                    w.WriteBoolean("ok", true);
                    w.WriteStartObject("result"); w.WriteEndObject();
                    w.WriteEndObject();
                }
                WriteRaw(ms.ToArray());
                break;
            }
        }
    }

    private static void TryRegisterLsp()
    {
        if (lspRegistered || extensionDir.Length == 0) return;

        string exe = Path.Combine(extensionDir, "bin", "UnityShaderLsp.exe");
        if (!File.Exists(exe))
        {
            Log("UnityShaderLsp.exe not found beside native bridge: " + exe);
            return;
        }

        int cbId = Interlocked.Increment(ref callbackSeq);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("kind", "callback");
            w.WriteNumber("generation", generation);
            w.WriteNumber("id", cbId);
            w.WriteString("method", "registerLanguageServer");
            w.WriteStartObject("params");
            w.WriteString("id", "microshader");
            w.WriteStartArray("languages");
            w.WriteStringValue("shaderlab");
            w.WriteStringValue("UnityShader");
            w.WriteStringValue("hlsl");
            w.WriteStringValue("glsl");
            w.WriteEndArray();
            w.WriteString("command", exe);
            w.WriteStartArray("args"); w.WriteEndArray();
            w.WriteStartArray("rootMarkers");
            w.WriteStringValue("ProjectSettings/ProjectVersion.txt");
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        WriteRaw(ms.ToArray());
        lspRegistered = true;
        Log("registered native LSP for languages shaderlab/UnityShader/hlsl/glsl -> " + exe);
    }

    private static void WriteEmptyOk(int id)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("kind", "response");
            w.WriteNumber("generation", generation);
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", true);
            w.WriteStartObject("result"); w.WriteEndObject();
            w.WriteEndObject();
        }
        WriteRaw(ms.ToArray());
    }

    private static void WriteRaw(byte[] bytes)
    {
        lock (WriteGate)
        {
            Stdout.Write(Encoding.UTF8.GetString(bytes));
            Stdout.Write('\n');
            Stdout.Flush();
        }
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void Log(string message)
    {
        try { Console.Error.WriteLine("[microshader-awa-bridge] " + message); Console.Error.Flush(); } catch { }
    }
}
