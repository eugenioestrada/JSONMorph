using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class InteriorArrayTests
{
    private static (object?[] Before, object?[] After) Arrays(int count = 24)
    {
        object?[] middle = Enumerable.Range(0, count)
            .Select(i => (object?)new { id = i, data = new string((char)('a' + i % 20), 120) }).ToArray();
        middle[5] = null;
        middle[8] = middle[7];
        return (new object?[] { "old-0", "old-1", "old-2", "old-3", "old-4" }
                .Concat(middle).Concat(new object?[] { "old-end-0", "old-end-1", "old-end-2", "old-end-3", "old-end-4" }).ToArray(),
            new object?[] { "new-0", "new-1", "new-2", "new-3", "new-4", "new-5" }
                .Concat(middle).Concat(new object?[] { "new-end-0", "new-end-1", "new-end-2", "new-end-3", "new-end-4", "new-end-5" }).ToArray());
    }

    [TestMethod]
    public void PreservesShiftedInteriorAtRootAndEscapedPath()
    {
        var (before, after) = Arrays();
        foreach (bool nested in new[] { false, true })
        foreach (bool indented in new[] { false, true })
        {
            string original = nested ? JsonSerializer.Serialize(new Dictionary<string, object?> { ["a/~"] = before }) : JsonSerializer.Serialize(before);
            string target = nested ? JsonSerializer.Serialize(new Dictionary<string, object?> { ["a/~"] = after }) : JsonSerializer.Serialize(after);
            string patch = JsonMorph.GeneratePatch(original, target, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.IsTrue(operations.Any(op => op!["op"]!.GetValue<string>() == "rm"));
            Assert.IsTrue(operations.Any(op => op!["op"]!.GetValue<string>() == "a"));
            Assert.IsTrue(operations.All(op => op!["op"]!.GetValue<string>() is "rm" or "a"));
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(target), Encoding.UTF8.GetByteCount(patch));
            Assert.AreEqual(target, JsonMorph.ApplyPatch(original, patch, false));
        }
    }

    [TestMethod]
    public void InteractsWithCopyBeforeOverwrite()
    {
        var (before, after) = Arrays();
        before = before.Skip(2).Take(before.Length - 4).ToArray();
        after = after.Skip(2).Take(after.Length - 5).ToArray();
        string payload = new('x', 2048);
        string original = JsonSerializer.Serialize(new { source = (object)payload, items = before, destination = (object)0 });
        string target = JsonSerializer.Serialize(new { source = (object)false, items = after, destination = (object)payload });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, target, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.IsTrue(operations.Any(op => op!["op"]!.GetValue<string>() == "cp" && op["f"]!.GetValue<string>() == "/source"));
            Assert.IsTrue(operations.Any(op => op!["op"]!.GetValue<string>() == "rm" && op["p"]!.GetValue<string>().StartsWith("/items/", StringComparison.Ordinal)));
            Assert.AreEqual(target, JsonMorph.ApplyPatch(original, patch, false));
        }
    }

    [TestMethod]
    public void HandlesNullExtremesAndSearchLimits()
    {
        foreach (int count in new[] { 24, 246, 247, 503 })
        {
            var (before, after) = Arrays(count);
            after[0] = null;
            foreach (bool indented in new[] { false, true })
            {
                string original = JsonSerializer.Serialize(before);
                string target = JsonSerializer.Serialize(after);
                string patch = JsonMorph.GeneratePatch(original, target, indented);
                Assert.AreEqual(target, JsonMorph.ApplyPatch(original, patch, false), $"count={count}");
            }
        }
    }

    [TestMethod]
    public void CellLimitKeepsLargeShiftedRunsApplicable()
    {
        foreach (int total in new[] { 256, 257 })
        {
            var (before, after) = Arrays(total - 10);
            after = after.SkipLast(2).ToArray();
            string original = JsonSerializer.Serialize(before), target = JsonSerializer.Serialize(after);
            foreach (bool indented in new[] { false, true })
            {
                string patch = JsonMorph.GeneratePatch(original, target, indented);
                Assert.AreEqual(target, JsonMorph.ApplyPatch(original, patch, false), $"total={total}");
                if (total == 256)
                    Assert.IsTrue(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "rm"));
            }
        }
    }

    [TestMethod]
    public void FingerprintBudgetBoundaryKeepsResultApplicable()
    {
        foreach (int length in new[] { 130_000, 132_000 })
        {
            string value = new('x', length);
            string original = JsonSerializer.Serialize(new[] { "old", value, "old-tail" });
            string target = JsonSerializer.Serialize(new[] { "new", "extra", value, "new-tail" });
            string patch = JsonMorph.GeneratePatch(original, target, false);
            Assert.AreEqual(target, JsonMorph.ApplyPatch(original, patch, false), $"length={length}");
        }
    }

    [TestMethod]
    public void RandomizedShiftedRunsRoundTrip()
    {
        var random = new Random(20261209);
        for (int iteration = 0; iteration < 100; iteration++)
        {
            object?[] middle = Enumerable.Range(0, 20).Select(i =>
                i == 7 ? null : (object?)new string((char)('a' + random.Next(4)), 80)).ToArray();
            object?[] before = Enumerable.Range(0, random.Next(2, 8)).Select(i => (object?)$"old-{i}")
                .Concat(middle).Concat(new object?[] { "old-tail", "old-tail-2" }).ToArray();
            object?[] after = Enumerable.Range(0, random.Next(2, 8)).Select(i => (object?)$"new-{i}")
                .Concat(middle).Concat(new object?[] { "new-tail", "new-tail-2", "new-tail-3" }).ToArray();
            string original = JsonSerializer.Serialize(before), target = JsonSerializer.Serialize(after);
            foreach (bool indented in new[] { false, true })
                Assert.AreEqual(target, JsonMorph.ApplyPatch(original, JsonMorph.GeneratePatch(original, target, indented), false),
                    $"iteration={iteration}, indented={indented}");
        }
    }
}
