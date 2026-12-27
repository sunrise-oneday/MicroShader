using System.Diagnostics;

namespace MicroShader.SelfTest;

/// <summary>一个自检用例。</summary>
internal sealed class TestCase
{
    public TestCase(string suite, string name, Action body)
    {
        Suite = suite;
        Name = name;
        Body = body;
    }

    public string Suite { get; }

    public string Name { get; }

    public Action Body { get; }

    public string FullName => Suite + "." + Name;
}

/// <summary>用例登记与执行。</summary>
internal static class TestSuite
{
    private static readonly List<TestCase> Cases = new();

    public static void Add(string suite, string name, Action body) => Cases.Add(new TestCase(suite, name, body));

    public static IReadOnlyList<TestCase> All => Cases;

    public static int Run(string? filter, bool verbose)
    {
        var selected = Cases
            .Where(c => filter is null || c.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var pass = 0;
        var fail = 0;
        var skip = 0;
        var currentSuite = string.Empty;
        var timings = new List<(string Name, double Ms)>(selected.Length);
        foreach (var testCase in selected)
        {
            if (!string.Equals(currentSuite, testCase.Suite, StringComparison.Ordinal))
            {
                currentSuite = testCase.Suite;
                Console.WriteLine();
                Console.WriteLine($"── {currentSuite} " + new string('─', Math.Max(0, 56 - currentSuite.Length)));
            }

            var watch = Stopwatch.StartNew();
            try
            {
                testCase.Body();
                pass++;
                if (verbose)
                {
                    Console.WriteLine($"  PASS  {testCase.Name}  ({watch.Elapsed.TotalMilliseconds:F0} ms)");
                }
                else
                {
                    Console.Write('.');
                }
            }
            catch (SkipException skipException)
            {
                skip++;
                Console.WriteLine();
                Console.WriteLine($"  SKIP  {testCase.Name}  ({skipException.Message})");
            }
            catch (AssertionException assertion)
            {
                fail++;
                Console.WriteLine();
                Console.WriteLine($"  FAIL  {testCase.Name}");
                Console.WriteLine("        " + assertion.Message.Replace("\n", "\n        ", StringComparison.Ordinal));
            }
            catch (Exception unexpected)
            {
                fail++;
                Console.WriteLine();
                Console.WriteLine($"  FAIL  {testCase.Name}  (意外异常)");
                Console.WriteLine("        " + unexpected);
            }
            finally
            {
                watch.Stop();
                timings.Add((testCase.FullName, watch.Elapsed.TotalMilliseconds));
            }

        }

        // 耗时榜：让回归时一眼看出哪条用例拖慢了全量（≥100 ms 才上榜，避免噪声）。
        var slow = timings.Where(t => t.Ms >= 100).OrderByDescending(t => t.Ms).Take(5).ToArray();
        if (slow.Length > 0)
        {
            Console.WriteLine();
            Console.WriteLine("耗时最长（≥100 ms）：" + string.Join("；", slow.Select(t => $"{t.Name} {t.Ms:F0} ms")));
        }

        Console.WriteLine();
        Console.WriteLine();
        Console.WriteLine($"合计: {selected.Length}  通过: {pass}  失败: {fail}  跳过: {skip}");
        return fail == 0 ? 0 : 1;
    }
}

/// <summary>跳过用例（环境缺失），不算失败。</summary>
internal sealed class SkipException : Exception
{
    public SkipException(string message) : base(message)
    {
    }
}
