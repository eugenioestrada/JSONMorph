using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using JSONMorph;

const int warmups = 5;
const int iterations = 100;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string a = Block(1, 1500);
string b = Block(2, 1500);
string c = Block(3, 1500);
var cases = new (string Name, string Before, string After)[]
{
    ("local", a + b, a + "changed" + b),
    ("reordered", a + b + c, c + a + b + a),
    ("unicode", a + "😀" + b + "🍀" + c, c + "🍀" + a + "😀" + b + a),
    ("unrelated", a + b, Block(4, 3000))
};

Console.WriteLine("case,format,mode,bytes,generate_p50_ms,generate_p95_ms,generate_p50_alloc,apply_p50_ms,apply_p95_ms,apply_p50_alloc");
foreach (var item in cases)
foreach (bool indented in new[] { false, true })
foreach (bool ranges in new[] { false, true })
{
    string before = JsonSerializer.Serialize(new { text = item.Before });
    string after = JsonSerializer.Serialize(new { text = item.After });
    string patch = JsonMorph.GeneratePatch(before, after, indented, ranges);
    string result = JsonMorph.ApplyPatch(before, patch, false);
    if (result != after)
        throw new InvalidOperationException($"Round-trip failed: {item.Name}");
    var generation = Measure(() => JsonMorph.GeneratePatch(before, after, indented, ranges));
    var application = Measure(() => JsonMorph.ApplyPatch(before, patch, false));
    Console.WriteLine($"{item.Name},{(indented ? "indented" : "compact")},{(ranges ? "opt-in" : "default")}," +
        $"{Encoding.UTF8.GetByteCount(patch)},{generation.P50:F3},{generation.P95:F3},{generation.Allocated}," +
        $"{application.P50:F3},{application.P95:F3},{application.Allocated}");
}

static (double P50, double P95, long Allocated) Measure(Action action)
{
    for (int i = 0; i < warmups; i++)
        action();
    var times = new double[iterations];
    var allocations = new long[iterations];
    for (int i = 0; i < iterations; i++)
    {
        long startAllocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        action();
        times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocations[i] = GC.GetAllocatedBytesForCurrentThread() - startAllocated;
    }
    Array.Sort(times);
    Array.Sort(allocations);
    return (times[iterations / 2], times[(int)(iterations * 0.95)], allocations[iterations / 2]);
}

static string Block(int seed, int length)
{
    var random = new Random(seed);
    return new string(Enumerable.Range(0, length).Select(_ => (char)('a' + random.Next(26))).ToArray());
}
