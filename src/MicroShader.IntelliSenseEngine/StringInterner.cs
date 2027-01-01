using System.Collections.Concurrent;

namespace MicroShader.IntelliSenseEngine;

/// <summary>
/// 缓存作用域的字符串去重表：让同一标识符（如 "positionCS"）在多个块索引里
/// 只保留一个 <see cref="string"/> 实例，而不是每个索引各存一份。
/// </summary>
/// <remarks>
/// "为什么不用 string.Intern"：intern 池是 AppDomain 级、永久驻留、永不清除的。
/// LSP 服务进程长期运行，每个打开过的 shader 的标识符都会永久钉在 intern 池里 → 无界增长。
/// 本类型随所属缓存一起回收：缓存释放时整表失去引用，GC 正常回收。
///
/// "显式上限"：条目数上限与近似字节上限双封顶（默认 32,768 条 / 4 MB）。
/// 表满后新字符串不再登记，Intern 原样返回传入内容（或新建的等值字符串）——功能不受影响，
/// 只是失去实例复用；不会清空整表，也不会把已登记的旧实例挤掉。
///
/// "线程约定：任何线程都可以并发调用，跨线程安全"。实际有两类调用方：会话线程（块索引
/// 构建，也就是补全 / 大纲 / F12 的那条路，以及 include 缓存的同步兜底）和后台预热线程
/// （IncludeSymbolWarmer 扫头文件）。两边在冷启动阶段都会写表，之后基本只读，所以这里
/// 用并发字典而不是一把全局锁 —— 命中是无锁读（热路径上每个 token 都要过一次），
/// 只有第一次登记某个标识符时才写表。
///
/// "身份保证"：同一个值在表里只有一个实例。并发登记同一个标识符时先插入者胜出，
/// 后到者拿回先插入的那个实例，因此返回的引用可能与传入的字符串不是同一个对象
/// （内容一定相等），调用方不得依赖 ReferenceEquals(返回值, 入参)。表满后返回的实例
/// 不再保证是表中唯一实例，但内容始终相等。
/// </remarks>
public sealed class StringInterner
{
    /// <summary>默认最多登记的条目数。</summary>
    public const int DefaultMaxEntries = 32768;

    /// <summary>默认近似字节上限（按每个条目的字符串对象与字典开销粗估）。</summary>
    public const int DefaultMaxBytes = 4 * 1024 * 1024;

    // 初始容量按实测词表量级预留（约 1.5 K 项），避免预热期反复扩容；
    // 并发级别跟随核数，未命中时只锁其中一个桶。
    private readonly ConcurrentDictionary<string, string> _table =
        new(Environment.ProcessorCount, 1024, StringComparer.Ordinal);

    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private int _entryCount;
    private long _approxBytes;

    public StringInterner()
        : this(DefaultMaxEntries, DefaultMaxBytes)
    {
    }

    public StringInterner(int maxEntries, int maxBytes)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _maxBytes = Math.Max(1024, maxBytes);
    }

    /// <summary>条目数上限。</summary>
    public int MaxEntries => _maxEntries;

    /// <summary>近似字节上限。</summary>
    public long MaxBytes => _maxBytes;

    /// <summary>当前已登记的近似字节数。</summary>
    public long ApproximateBytes => Interlocked.Read(ref _approxBytes);

    /// <summary>
    /// 取或登记一个字符串的规范实例。传入的 <paramref name="value"/> 若已存在，
    /// 返回既有实例；否则在预算内以 <paramref name="value"/> 本身登记并返回，超限时原样返回。
    /// </summary>
    /// <param name="value">待去重的字符串（非 null）。</param>
    /// <returns>该字符串的规范实例（预算超限时可能是传入的临时实例，内容相等）。</returns>
    public string Intern(string value)
    {
        // 命中走无锁读（热路径几乎都是命中）。
        if (_table.TryGetValue(value, out var existing))
        {
            return existing;
        }

        if (!HasBudgetFor(value))
        {
            return value;
        }

        // TryAdd 只在本次真正插入时返回 true，计数因此精确；并发登记同一个值时由先插入者胜出，
        // 后到者回读既有实例。预算检查与插入之间存在极窄窗口，允许并发写入轻微超出上限。
        if (_table.TryAdd(value, value))
        {
            Interlocked.Increment(ref _entryCount);
            Interlocked.Add(ref _approxBytes, ApproxBytes(value));
            return value;
        }

        return _table.TryGetValue(value, out var raced) ? raced : value;
    }

    /// <summary>
    /// 从 <see cref="ReadOnlySpan{T}"/> 取或登记一个字符串的规范实例。
    /// 避免调用方先 ToString 再查表的双重分配。
    /// </summary>
    /// <param name="value">待去重的字符片段。</param>
    /// <returns>该片段对应的唯一规范 <see cref="string"/> 实例。</returns>
    public string Intern(ReadOnlySpan<char> value)
    {
        // 用 AlternateLookup 走 span 查找，命中时不分配；未命中才 ToString 一次。
        var lookup = _table.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(value, out var existing))
        {
            return existing;
        }

        var s = value.ToString();
        if (!HasBudgetFor(s))
        {
            return s;
        }

        if (_table.TryAdd(s, s))
        {
            Interlocked.Increment(ref _entryCount);
            Interlocked.Add(ref _approxBytes, ApproxBytes(s));
            return s;
        }

        return _table.TryGetValue(s, out var raced) ? raced : s;
    }

    /// <summary>当前去重表中的唯一字符串数（诊断/排障用；并发写入期间是一次近似快照）。</summary>
    public int Count => _table.Count;

    private bool HasBudgetFor(string value)
    {
        if (Volatile.Read(ref _entryCount) >= _maxEntries)
        {
            return false;
        }

        return Interlocked.Read(ref _approxBytes) + ApproxBytes(value) <= _maxBytes;
    }

    // 粗略估算：字符串对象头约 24 字节 + 每个 UTF-16 字符 2 字节 + 字典条目约 8 字节。
    private static long ApproxBytes(string value) => 32L + ((long)value.Length * 2L);
}
