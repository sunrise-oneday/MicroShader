using MicroShader.ContextEngine;
using MicroShader.CoordinationEngine.Scheduling;
using MicroShader.DiagnosticEngine;
using MicroShader.DiagnosticEngine.Native;
using MicroShader.Domain;
using MicroShader.ObservabilityEngine;
using MicroShader.ShaderLab;

namespace MicroShader.Server;

/// <summary>
/// 把 <see cref="ShaderDiagnosticEngine"/> 适配成协商层的分析器契约（模块 8 → 模块 3/4/9 的组合根）。
/// </summary>
/// <remarks>
/// "为什么适配器属于宿主而不属于任何一个引擎"：协商层（模块 8）不能反向引用
/// "MicroShader.DiagnosticEngine"，而诊断引擎也不该知道 LSP 的 "AnalysisOutcome"。
/// 两者的合流是"组合根"的职责，所以它落在服务端宿主工程里。
///
/// "为什么必须把「切片诊断」与「编译器诊断」合流"："ShaderDiagnosticEngine.Analyze"
/// 返回的 "Items" 只含编译器侧诊断（SL0001..SL0005 由模块 1 产出、标签诊断 SL01xx 由模块 9 产出），
/// 而 ADR-024 要求「按 Pass 维护诊断集合、发布时整份替换」。宿主负责把切片诊断归到文件级槽位
/// "-1"，其余按行号归到所在 Pass —— 否则「修好了错误但红线不消失」。
///
/// "串行化的理由（必须承认的取舍）"："ShaderDiagnosticEngine" 内部持有的
/// "ShaderLabStateMachine" 在其自身文档里明确声明「有状态且非线程安全，每个文档分析线程必须
/// 持有自己的实例」。当前宿主只建"一个"引擎实例，因此这里用信号量把分析串行化以保证正确性。
/// 调度层的防抖 + 版本栅栏已经把打字突发大幅合并，实测串行不构成瓶颈；
/// 若将来要吃掉多核，正解是「每线程一个引擎实例」的 PerThread 池（与 ADR-019 同构），而不是去掉这把锁。
/// </remarks>
internal sealed class ShaderDocumentAnalyzer : IDisposable
{
    private readonly ShaderContextRegistry _registry;
    private readonly string _dxcDirectory;
    private readonly DiagnosticEngineOptions _options;
    private readonly Action<ShaderDocumentAnalyzer>? _onWorkerIdle;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ShaderDiagnosticEngine? _engine;
    private string? _engineError;

    [ThreadStatic]
    private static ShaderLabStateMachine? t_machine;

    [ThreadStatic]
    private static ShaderLabParseResult? t_result;

    /// <summary>DXC Worker 连续失败降级时触发（宿主转发给客户端 Warning/Log）。</summary>
    public event Action<string>? WorkerDegraded;

    public ShaderDocumentAnalyzer(
        ShaderContextRegistry registry,
        string dxcDirectory,
        DiagnosticEngineOptions options,
        Action<ShaderDocumentAnalyzer>? onWorkerIdle = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);

        // DXC 引擎延迟到首次 HLSL 分析时才创建：打开 .glsl 文件不得加载 dxcompiler.dll。
        _registry = registry;
        _dxcDirectory = dxcDirectory;
        _options = options;
        _onWorkerIdle = onWorkerIdle;
    }

    /// <summary>当前进程内是否已经初始化过 DXC 引擎（自检用来确认 GLSL 路径未加载 dxcompiler.dll）。</summary>
    public bool DxcInitialized => _engine is not null;

    /// <summary>已初始化时返回 DXC 版本，尚未初始化时返回 null。</summary>
    public Version? DxcVersion => _engine?.DxcVersion;

    private ShaderDiagnosticEngine? EnsureEngine()
    {
        if (_engine is not null)
        {
            return _engine;
        }

        if (_engineError is not null)
        {
            return null;
        }

        if (string.IsNullOrEmpty(_dxcDirectory))
        {
            _engineError = "未定位到 dxcompiler.dll";
            return null;
        }

        var maxThreads = _options.MaxCompileThreads > 0 ? _options.MaxCompileThreads : 4;
        if (DxcWorkerHost.TryCreate(
                _dxcDirectory,
                out var host,
                out var error,
                maxThreads,
                path => _registry.IndexForDocument(path)) && host is not null)
        {
            var engine = new ShaderDiagnosticEngine(_registry, host, _options);
            _engine = engine;
            if (_onWorkerIdle is not null)
            {
                host.WorkerExited += () => _onWorkerIdle(this);
            }
            host.Degraded += message => WorkerDegraded?.Invoke(message);

            host.StartInBackground();
            Log.Info(LogCategories.Compiler, "DXC Worker 按需初始化（后台启动，进程外隔离）");
            return engine;
        }

        _engineError = error;
        Log.Error(LogCategories.Compiler, "DXC 按需初始化失败：" + error);
        return null;
    }

    public async Task<AnalysisOutcome> AnalyzeAsync(AnalysisRequest request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Analyze(request), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 回收空闲的 DXC 实例（宿主的空闲回收线程调用，只留 keepAtLeast 个热实例）。
    /// </summary>
    /// <remarks>
    /// 刻意不取 _gate：回收只动实例池里的空闲槽，不碰诊断缓存和引擎状态机，
    /// 拿这把锁反而会让一次后台回收把正在排队的分析挡住。
    /// 这里再包一层 try/catch 是最后一道兜底 —— 空闲回收跑在后台线程上，
    /// 任何异常都不该冒到宿主，最坏结果只是这一轮没省到内存。
    /// </remarks>
    public void TrimIdleCompilers(int keepAtLeast)
    {
        if (_engine is null)
        {
            return;
        }

        try
        {
            _engine.TrimIdleCompilers(keepAtLeast);
        }
        catch (Exception ex)
        {
            Log.Warn(LogCategories.Compiler, "空闲回收 DXC 实例失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    public void Dispose()
    {
        _engine?.Dispose();
        _gate.Dispose();
    }

    private AnalysisOutcome Analyze(AnalysisRequest request)
    {
        // GLSL（扩展名 .glsl 或 didOpen 的 glsl 语言 ID）走纯托管路径，不触碰 DXC 引擎。
        var dialect = GlslDialectSniffer.Detect(request.FilePath, request.LanguageId, request.Text.AsSpan());
        if (dialect != GlslDialect.None)
        {
            return AnalyzeGlsl(request);
        }

        var document = new SourceShaderDocument
        {
            FileUri = request.Uri,
            FilePath = request.FilePath,
            Version = request.Version,
            FullText = request.Text,
        };

        // 先建引擎并后台预热 Worker，让进程启动与下面的切片/装配并行。
        var engine = EnsureEngine();
        if (engine is null)
        {
            return BuildCompilerUnavailableOutcome(request, _engineError ?? "DXC 不可用");
        }

        // 线程级复用的切片器与结果对象：本方法在信号量内串行执行，但换线程时仍需各自的实例。
        var machine = t_machine ??= new ShaderLabStateMachine();
        var parse = t_result ??= new ShaderLabParseResult();
        machine.Parse(request.FilePath, request.Text, parse, request.LanguageId);

        if (request.ForceRecompile)
        {
            // 被 include 的文件在磁盘上变了（workspace/didChangeWatchedFiles）。
            // 放在这里而不是会话里清，是因为本方法在 _gate 内串行执行 —— 会话侧直接清缓存
            // 会和正在读它的分析线程撞车。
            engine.InvalidateCache();
            Log.Info(LogCategories.Compiler, "ForceRecompile：已清空单元缓存");
        }

        // 切片结果直接交给引擎复用：上面已经切过一次，不要再切第二遍。
        var report = engine.Analyze(document, parse, request.ProbeLine, request.IsFullScan);

        // 本次因单次分析上限根本没检查的 Pass。它们既不是「干净」也不是「有错」，
        // 所以两条约束必须同时满足：仍然留在 covered 里（不能被 RetainOnly 当已消失的 Pass 删掉），
        // 但绝不写空诊断集（那会把上一次的红线擦掉 —— 大文件改一处、后半段红线自己消失就是这个）。
        var skipped = new HashSet<int>(report.SkippedPassIndices);

        var slots = new Dictionary<int, List<ShaderDiagnosticItem>>();

        void Add(int slot, ShaderDiagnosticItem item)
        {
            // 落在「本次没检查的 Pass」槽位上的新诊断，改挂文件级槽位：
            // 直接写进去会让该槽位被整体覆盖成「只剩这条新诊断」，上次的红线照样丢。
            if (slot >= 0 && skipped.Contains(slot))
            {
                slot = -1;
            }

            if (!slots.TryGetValue(slot, out var list))
            {
                list = [];
                slots[slot] = list;
            }

            list.Add(item);
        }

        // 切片阶段诊断（UnterminatedBlock / 标签语义等）没有 Pass 归属，落到文件级槽位 -1。
        foreach (var item in parse.Diagnostics)
        {
            Add(-1, item);
        }

        foreach (var item in report.Items)
        {
            Add(SlotOf(parse, item.Line), item);
        }

        // 全量扫描必须覆盖文档当前的全部 Pass 槽位，否则「已消失的 Pass 的旧红线」不会被清掉。
        // 非全量扫描也必须覆盖被编译的 Pass——即使零诊断，否则旧诊断留在槽位里永不消失
        // （用户修好错误后红线不消失的根因）。
        var covered = request.IsFullScan
            ? parse.Passes.Select(static p => p.PassIndex).Distinct().OrderBy(static i => i).ToList()
            : slots.Keys.OrderBy(static i => i).ToList();

        if (request.IsFullScan && parse.SharedSnippets.Count > 0 && !covered.Contains(-1))
        {
            covered.Insert(0, -1);
        }

        // covered 里的每个槽位都必须有条目（零诊断 = 空列表），否则 PublishAsync 的 SetPass
        // 不会碰到它，旧红线永久残留。下面的非全量分支只处理「探针行所在 Pass」，
        // 而全量扫描此前完全没做这件事 —— 于是「修好错误后走一次全量重算，红线不消失」。
        // 触发全量重算的路径包括 didSave 与 workspace/didChangeWatchedFiles。
        foreach (var index in covered)
        {
            if (skipped.Contains(index))
            {
                continue;
            }

            if (!slots.ContainsKey(index))
            {
                slots[index] = [];
            }
        }

        // 非全量扫描：把被编译但零诊断的 Pass 也塞进 PassDiagnostics（空列表），
        // 让 PublishAsync 的 SetPass 用空列表覆盖旧诊断。
        if (!request.IsFullScan)
        {
            // report.Items 按行号归属到 Pass；零诊断的 Pass 不在 slots 里。
            // 但 Analyze 知道编译了哪些 Pass——从 report 的 CompiledUnitCount 等无法反推 PassIndex。
            // 正解：SlotOf 能把诊断行号映射到 PassIndex；被编译的 Pass 的行范围是已知的。
            // 这里用 slots 里已有的 Pass 加上被编译但零诊断的 Pass。
            // 被编译的 Pass = 探针行所在的 Pass。
            foreach (var snippet in parse.Passes)
            {
                if (request.ProbeLine >= snippet.StartLineNumber && request.ProbeLine <= snippet.EndLineNumber)
                {
                    if (!skipped.Contains(snippet.PassIndex) && !slots.ContainsKey(snippet.PassIndex))
                    {
                        slots[snippet.PassIndex] = [];
                    }
                    if (!covered.Contains(snippet.PassIndex))
                    {
                        covered.Add(snippet.PassIndex);
                        covered.Sort();
                    }
                }
            }
        }

        return new AnalysisOutcome
        {
            Uri = request.Uri,
            Version = request.Version,
            Epoch = request.Epoch,
            IsFullScan = request.IsFullScan,
            PassDiagnostics = slots.ToDictionary(static kv => kv.Key, static kv => (IReadOnlyList<ShaderDiagnosticItem>)kv.Value),
            CoveredPasses = covered,
        };
    }

    private AnalysisOutcome AnalyzeGlsl(AnalysisRequest request)
    {
        var machine = t_machine ??= new ShaderLabStateMachine();
        var parse = t_result ??= new ShaderLabParseResult();
        machine.Parse(request.FilePath, request.Text, parse, request.LanguageId);

        var diagnostics = GlslValidator.Validate(request.FilePath, request.Text, parse, _options.GlslExternalValidator);

        var covered = parse.Passes.Select(static p => p.PassIndex).Distinct().ToList();
        if (!covered.Contains(-1))
        {
            covered.Add(-1);
        }

        covered.Sort();
        var slots = new Dictionary<int, List<ShaderDiagnosticItem>>();
        foreach (var slot in covered)
        {
            slots[slot] = [];
        }

        foreach (var item in diagnostics)
        {
            var slot = SlotOf(parse, item.Line);
            if (!slots.TryGetValue(slot, out var list))
            {
                list = [];
                slots[slot] = list;
            }

            list.Add(item);
        }

        // GLSL 受管校验没有编译缓存，每次按键都按全量结果发布，保证旧红线能随文本变化消失。
        return new AnalysisOutcome
        {
            Uri = request.Uri,
            Version = request.Version,
            Epoch = request.Epoch,
            IsFullScan = true,
            PassDiagnostics = slots.ToDictionary(
                static pair => pair.Key,
                static pair => (IReadOnlyList<ShaderDiagnosticItem>)pair.Value),
            CoveredPasses = covered,
        };
    }

    private static AnalysisOutcome BuildCompilerUnavailableOutcome(AnalysisRequest request, string error)
    {
        var item = new ShaderDiagnosticItem
        {
            Severity = DiagnosticSeverity.Error,
            Line = 1,
            Column = 0,
            Message = "无法初始化 DXC 编译器：" + error,
            TargetUri = request.Uri,
            Code = DiagnosticEngineCodes.CompilerUnavailable,
        };

        return new AnalysisOutcome
        {
            Uri = request.Uri,
            Version = request.Version,
            Epoch = request.Epoch,
            IsFullScan = true,
            PassDiagnostics = new Dictionary<int, IReadOnlyList<ShaderDiagnosticItem>>
            {
                [-1] = [item],
            },
            CoveredPasses = [-1],
        };
    }

    private static int SlotOf(ShaderLabParseResult parse, int line)
    {
        foreach (var snippet in parse.Passes)
        {
            if (line >= snippet.StartLineNumber && line <= snippet.EndLineNumber)
            {
                return snippet.PassIndex;
            }
        }

        return -1;
    }
}
