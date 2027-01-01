namespace MicroShader.CoordinationEngine.Scheduling;

/// <summary>变更事件的来源，决定是否旁路防抖。</summary>
public enum ChangeTrigger
{
    /// <summary>didOpen：首次全量诊断，"不加任何延迟"（v2.0 第 11 条硬约束）。</summary>
    Open,

    /// <summary>didChange：走防抖合并。</summary>
    Edit,

    /// <summary>didSave(reason = Manual)：立即穿透并抢占在途任务。</summary>
    Save,
}

/// <summary>
/// 响应式调度仲裁器：消灭打字并发竞争，仲裁「防抖 / 保存穿透」的时序。
/// </summary>
/// <remarks>
/// "与设计文档的重大偏离（已记入 README）"：原文要求用 "Cysharp/R3"。
/// 本实现用 BCL 的 <see cref="ITimer"/> + <see cref="SemaphoreSlim"/> + <see cref="CancellationTokenSource"/>
/// 自行实现同等语义，理由三条，全部来自项目级约束：
///
///   本仓库 "NuGet.config" 清空了包源 ——「零第三方依赖、构建机可完全离线」是硬约束，
///         R3 根本拉不下来（模块 2 放弃 MemoryPack、模块 7 放弃 ZString 是同一条约束的同一后果）；
///   v2.0 修正清单第 10 条自己写明：R3 的 "R3.csproj" 既没有 "IsAotCompatible"
///         也没有 "IsTrimmable"，README 全文 0 次提到 AOT —— 而本项目 "IsAotCompatible=true"
///         且 ADR-030 要求第三方库走三步 AOT 验收。把一条未声明 AOT 支持的响应式框架放在全系统
///         最热的调度路径上，正是这个项目反复拒绝的那类风险；
///   R3 的能力里我们真正用到的只有「可重置的延迟 + 取消」，几十行 BCL 代码即可等价实现，
///         而语义可以 100% 被无头自检覆盖（R3 的 "AwaitOperation" 有 6 个值且默认
///         "Sequential"，反而更容易踩坑）。
///
/// "防抖时长"：v2.0 第 11 条把原文的 2.5 秒判为离群值（clangd 自适配硬顶 500ms、
/// rust-analyzer 事件合并 50ms、Sublime LSP 立即发 + 取消旧请求）→ 默认 "300ms"，
/// 合法区间 [200ms, 5000ms]（2026-09-30 由 500ms 放宽，见 MaximumDebounce），构造时自动夹取。
/// "版本栅栏"：每个文档维护一个只增不减的 generation。事件到达即 ++；
/// 分析前后各校验一次，任何时刻发现 generation 变了就放弃 —— 这就是 v2.0 第 2 / 9 条要求的
/// 「保存与防抖死斗」结局：迟到的防抖结果一律进垃圾桶，编辑器只会看到全量保存的结果。
/// </remarks>
public sealed class CoordinationScheduler : IDisposable
{
    /// <summary>默认防抖时长。</summary>
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>允许的最短防抖时长。</summary>
    public static readonly TimeSpan MinimumDebounce = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// 自适应快窗口：didChange 未触及 #include / 宏定义时收敛到 110ms（落在 100–120ms 目标区间）。
    /// 涉及 include / 宏变更时仍使用构造时的基础窗口（默认 300ms）。
    /// 可用构造参数 <c>adaptiveDebounce</c>（服务端 --adaptive-debounce / MICROSHADER_ADAPTIVE_DEBOUNCE）
    /// 关闭；关闭后所有编辑一律回退构造时的基础窗口（默认 300ms），不再走这条快路径。
    /// </summary>
    public static readonly TimeSpan AdaptiveDebounce = TimeSpan.FromMilliseconds(110);

    /// <summary>
    /// 允许的最长防抖时长。2026-09-30 由 500ms 放宽到 5000ms：**默认值仍是 <see cref="DefaultDebounce"/>（300ms）**，
    /// 放宽只是把「更激进地合并打字突发」变成宿主/用户可选的旋钮
    /// （见服务端 --debounce / MICROSHADER_ANALYSIS_DEBOUNCE_MS）。
    /// </summary>
    public static readonly TimeSpan MaximumDebounce = TimeSpan.FromMilliseconds(5000);

    private sealed class DocState
    {
        public long Generation;

        public ITimer? Timer;

        /// <summary>当前正排队等防抖的那一轮；计时器一触发就置空（从此不可再被改写）。</summary>
        public PendingRun? Pending;

        public CancellationTokenSource? InFlight;

        /// <summary>在途那一轮的代际号（0 表示还没跑过任何一轮）。</summary>
        public long InFlightGeneration;

        /// <summary>已经交给发布器的代际号：有了它才能区分「在途」与「在途但结果已经发出去」。</summary>
        public long HandedOffGeneration;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private sealed class PendingRun
    {
        public required CoordinationScheduler Scheduler { get; init; }

        public required DocState State { get; init; }

        /// <summary>可写：trivia 编辑在排队期间把这一轮重挂到最新快照上（见 TryPreserveInFlightRound）。</summary>
        public long Generation { get; set; }

        /// <summary>可写：同上，请求里的版本号/文本一起换成最新快照。</summary>
        public AnalysisRequest Request { get; set; }
    }

    private readonly DocumentAnalyzer _analyze;
    private readonly OutcomePublisher _publish;
    private readonly TimeSpan _debounce;
    private readonly bool _adaptiveDebounce;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, DocState> _states = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();

    private long _analysesStarted;
    private long _analysesPublished;
    private long _analysesDiscarded;
    private long _changesCoalesced;
    private int _disposed;

    /// <summary>建立一个调度器。</summary>
    /// <remarks>
    /// timeProvider 只用于创建防抖定时器：注入假时钟后，防抖窗口就能被用例精确推进，
    /// 不必靠 sleep 去赌机器快慢。不传时用系统时钟，行为与改造前一致。
    /// </remarks>
    /// <param name="analyze">分析器（宿主提供）。</param>
    /// <param name="publish">结果发布器。</param>
    /// <param name="debounce">防抖时长，超出区间会被夹取。</param>
    /// <param name="timeProvider">时间来源，默认系统时钟。</param>
    /// <param name="adaptiveDebounce">
    /// 是否启用 110ms 自适应快窗口（默认开）。关闭后编辑一律使用基础防抖窗口（默认 300ms）。
    /// </param>
    public CoordinationScheduler(
        DocumentAnalyzer analyze,
        OutcomePublisher publish,
        TimeSpan? debounce = null,
        TimeProvider? timeProvider = null,
        bool adaptiveDebounce = true)
    {
        ArgumentNullException.ThrowIfNull(analyze);
        ArgumentNullException.ThrowIfNull(publish);

        var value = debounce ?? DefaultDebounce;
        if (value < MinimumDebounce) value = MinimumDebounce;
        if (value > MaximumDebounce) value = MaximumDebounce;

        _analyze = analyze;
        _publish = publish;
        _debounce = value;
        _adaptiveDebounce = adaptiveDebounce;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>实际生效的防抖时长。</summary>
    public TimeSpan Debounce => _debounce;

    /// <summary>自适应快窗口是否启用（关闭后编辑统一回退 <see cref="Debounce"/>）。</summary>
    public bool AdaptiveDebounceEnabled => _adaptiveDebounce;

    /// <summary>已启动的分析次数。</summary>
    public long AnalysesStarted => Interlocked.Read(ref _analysesStarted);

    /// <summary>真正推送出去的分析次数。</summary>
    public long AnalysesPublished => Interlocked.Read(ref _analysesPublished);

    /// <summary>被版本栅栏丢弃的迟到结果数。</summary>
    public long AnalysesDiscarded => Interlocked.Read(ref _analysesDiscarded);

    /// <summary>被防抖合并掉（计时器被新事件顶替，从未单独派发）的变更数。</summary>
    public long ChangesCoalesced => Interlocked.Read(ref _changesCoalesced);

    /// <summary>
    /// 当前是否空闲：所有文档都没有在飞的分析，也没有排队等防抖的一轮。
    /// </summary>
    /// <remarks>
    /// 只回答状态，不决定做什么 —— 什么时候回收、回收几次由宿主（组合根）定。
    /// 判断在 _gate 锁内做：在飞与排队这两个字段都是在锁内改的，锁外读会看到
    /// 「刚派发完但 InFlight 还没挂上」这种中间态，把忙判成闲。
    /// </remarks>
    public bool IsIdle
    {
        get
        {
            lock (_gate)
            {
                foreach (var state in _states.Values)
                {
                    if (state.InFlight is not null || state.Pending is not null) return false;
                }

                return true;
            }
        }
    }

    /// <summary>分析器抛异常时的回调（诊断链路自身故障不能杀死会话）。</summary>
    public event Action<string, Exception>? AnalysisFailed;

    /// <summary>派发一次分析。</summary>
    public void Dispatch(AnalysisRequest request, ChangeTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(request.Uri);

        DocState state;
        long generation;
        lock (_gate)
        {
            if (!_states.TryGetValue(request.Uri, out var found))
            {
                found = new DocState();
                _states[request.Uri] = found;
            }

            state = found;
            state.Generation++;
            generation = state.Generation;

            if (state.Timer is not null)
            {
                // 计时器被顶替 = 这次变更被合并掉了，永远不会单独分析。
                state.Timer.Dispose();
                state.Timer = null;
                state.Pending = null;
                Interlocked.Increment(ref _changesCoalesced);
            }

            // 抢占在途任务是「保存」独有的政治权利（契约：Save = 立即穿透并抢占）。
            // 编辑不能抢：didOpen 的全量基线还没跑完时用户往往已经开始打字，
            // 若每次击键都把它取消掉，那份全量结果就永远发布不出来 ——
            // 用户会看到「打开文件后有些 Pass 一直没红线，直到保存才出现」。
            // 不取消也不会白做：版本栅栏（RunAsync 开头的 generation 判定）已经在管陈旧结果。
            if (trigger == ChangeTrigger.Save)
            {
                state.InFlight?.Cancel();
            }
        }

        if (trigger == ChangeTrigger.Edit)
        {
            var window = _adaptiveDebounce && request.FastDebounce ? AdaptiveDebounce : _debounce;
            var pending = new PendingRun
            {
                Scheduler = this,
                State = state,
                Generation = generation,
                Request = request,
            };

            lock (_gate)
            {
                state.Pending = pending;
                state.Timer = _timeProvider.CreateTimer(
                    static captured =>
                    {
                        var run = (PendingRun)captured!;
                        AnalysisRequest queued;
                        long queuedGeneration;

                        lock (run.Scheduler._gate)
                        {
                            // 计时器已被新事件顶替 / 被取消：旧回调不得再启动分析或触发新防抖。
                            if (!ReferenceEquals(run.State.Pending, run)) return;

                            // 出队即脱离可改写状态；在锁内取字段，避免与 TryPreserveInFlightRound 的改写交错
                            // 出现「代际号已换新、请求还是旧的」这种半新半旧的一轮。
                            run.State.Pending = null;
                            run.State.Timer = null;
                            queued = run.Request;
                            queuedGeneration = run.Generation;
                        }

                        _ = run.Scheduler.RunAsync(run.State, queuedGeneration, queued, ChangeTrigger.Edit);
                    },
                    pending,
                    window,
                    Timeout.InfiniteTimeSpan);
            }

            return;
        }

        _ = RunAsync(state, generation, request, trigger);
    }

    /// <summary>
    /// 「仅空白/注释」的编辑不分析，但要保证手上那一轮的结果仍然可用（早退专用）。
    /// </summary>
    /// <remarks>
    /// 早退不能把在途那一轮作废：影子文档已经推进到新版本，而排队中的请求还带着旧版本号，
    /// 出队时会被「出队即校验版本」判为过期丢掉，之后再没有新请求 —— 最新文本就永远不会
    /// 被分析。分两种情形：
    ///
    ///   还有一轮在防抖里排队：把代际号与请求版本一起推到最新快照，防抖计时器不重启
    ///         （窗口保持原样），出队后照常发布新版本的结果 —— 既不丢结果，也不多算一次；
    ///   那一轮已经开跑（请求已交给分析器，版本改不了）：它的结果注定过期，
    ///         返回 "false" 让调用方补派发一轮；
    ///   压根没有会过期的轮次（没派发过 / 结果已经交给发布器）：返回 "true"，
    ///         保持「trivia 编辑不触发分析」这个优化。
    ///
    /// </remarks>
    public bool TryPreserveInFlightRound(AnalysisRequest request)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(request.Uri, out var state)) return true;

            if (state.Pending is { } pending)
            {
                state.Generation++;
                pending.Generation = state.Generation;
                pending.Request = request;
                return true;
            }

            // 在途那一轮还没交给发布器 → 它的结果会被版本栅栏丢掉，需要补一轮。
            return state.InFlight is null || state.InFlightGeneration == state.HandedOffGeneration;
        }
    }

    /// <summary>文档关闭：丢弃其调度状态。</summary>
    public void Forget(string uri)
    {
        lock (_gate)
        {
            if (!_states.Remove(uri, out var state)) return;
            state.Timer?.Dispose();
            state.InFlight?.Cancel();
        }
    }

    /// <summary>停止一切在途与排队任务（shutdown 路径）。</summary>
    public void Shutdown()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();

        lock (_gate)
        {
            foreach (var state in _states.Values)
            {
                state.Timer?.Dispose();
                state.Timer = null;
                state.InFlight?.Cancel();
            }
            _states.Clear();
        }
    }

    public void Dispose()
    {
        Shutdown();
        _shutdown.Dispose();
    }

    private async Task RunAsync(DocState state, long generation, AnalysisRequest request, ChangeTrigger trigger)
    {
        _ = trigger;

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (state.Generation != generation) return;
            cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            state.InFlight = cts;
            state.InFlightGeneration = generation;
        }

        var gateTaken = false;
        try
        {
            // 文档级互斥：同一文档任何时刻只允许一个分析在跑（规格书四组线程的 Thread 3 约束）。
            await state.Gate.WaitAsync(cts.Token).ConfigureAwait(false);
            gateTaken = true;

            // 拿到互斥后再判一次：等待期间可能已有更新的保存事件把我们作废。
            lock (_gate)
            {
                if (state.Generation != generation) return;
            }

            Interlocked.Increment(ref _analysesStarted);
            var outcome = await _analyze(request, cts.Token).ConfigureAwait(false);

            // 分析后最后一次校验 —— 版本栅栏的落点。
            lock (_gate)
            {
                if (state.Generation != generation)
                {
                    Interlocked.Increment(ref _analysesDiscarded);
                    return;
                }

                // 记账必须发生在 _publish 之前：它一旦把结果交给发布器，客户端就可能已经收到，
                // 此时再来的 trivia 编辑不该把这一轮当成「还没出结果」而要求补算。
                state.HandedOffGeneration = generation;
            }

            if (await _publish(outcome, cts.Token).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _analysesPublished);
            }
            else
            {
                Interlocked.Increment(ref _analysesDiscarded);
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _analysesDiscarded);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AnalysisFailed?.Invoke(request.Uri, ex);
        }
        finally
        {
            if (gateTaken) state.Gate.Release();

            lock (_gate)
            {
                if (ReferenceEquals(state.InFlight, cts)) state.InFlight = null;
            }

            cts.Dispose();
        }
    }
}
