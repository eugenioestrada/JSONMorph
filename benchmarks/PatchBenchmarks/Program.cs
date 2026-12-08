using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: PatchBenchmarks <absolute path to JSONMorph.dll>");
    return 1;
}

Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
Type type = assembly.GetType("JSONMorph.JsonMorph", throwOnError: true)!;
var generate = type.GetMethod("GeneratePatch", [typeof(string), typeof(string), typeof(bool)])!
    .CreateDelegate<Func<string, string, bool, string>>();
var apply = type.GetMethod("ApplyPatch", [typeof(string), typeof(string), typeof(bool)])!
    .CreateDelegate<Func<string, string, bool, string>>();

string[] values = Enumerable.Range(0, 20).Select(i => $"{i:D2}-{new string('x', 80)}").ToArray();
string rotated = JsonSerializer.Serialize(values.Skip(1).Append(values[0]));
string repeated = new('c', 120);
string objectsBefore = """[{"id":1,"body":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},{"id":2,"body":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]""";
string objectsAfter = """[{"body":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","id":2},{"body":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","id":1}]""";
string Wide(int size, bool changed) => JsonSerializer.Serialize(
    Enumerable.Range(0, size).ToDictionary(i => $"k{i}", i => changed && i == 0 ? 1 : 0));
var cases = new (string Name, string Before, string After)[]
{
    ("small-object", """{"a":0,"b":0}""", """{"a":1,"b":0}"""),
    ("wide-4000", Wide(4000, false), Wide(4000, true)),
    ("wide-16000", Wide(16000, false), Wide(16000, true)),
    ("rotation", JsonSerializer.Serialize(values), rotated),
    ("copy-opportunity", JsonSerializer.Serialize(new { source = repeated }), JsonSerializer.Serialize(new { source = repeated, copy = repeated })),
    ("structural-order", objectsBefore, objectsAfter),
    ("append-20000", JsonSerializer.Serialize(new int[20000]), JsonSerializer.Serialize(new int[20000].Append(1)))
};

Console.WriteLine("case,format,bytes,median-ms,allocated-bytes");
foreach ((string name, string before, string after) in cases)
foreach (bool indented in new[] { false, true })
{
    string patch = generate(before, after, indented);
    if (!JsonNode.DeepEquals(JsonNode.Parse(after), JsonNode.Parse(apply(before, patch, false))))
        throw new InvalidOperationException($"Round-trip failed: {name}");
    for (int i = 0; i < 2; i++) generate(before, after, indented);
    var elapsed = new double[5];
    var allocated = new long[5];
    for (int i = 0; i < elapsed.Length; i++)
    {
        long startBytes = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        generate(before, after, indented);
        elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocated[i] = GC.GetAllocatedBytesForCurrentThread() - startBytes;
    }
    Array.Sort(elapsed);
    Array.Sort(allocated);
    Console.WriteLine(FormattableString.Invariant($"{name},{(indented ? "indented" : "compact")},{Encoding.UTF8.GetByteCount(patch)},{elapsed[2]:F3},{allocated[2]}"));
}
return 0;
