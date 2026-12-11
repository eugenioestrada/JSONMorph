using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class CopyBeforeOverwriteTests
{
    [TestMethod]
    public void CopiesEscapedSourceBeforeOverwriteInBothFormats()
    {
        string payload = new('x', 2048);
        string before = JsonSerializer.Serialize(new Dictionary<string, object> { ["a/~"] = payload, ["destination"] = 0 });
        string after = JsonSerializer.Serialize(new Dictionary<string, object> { ["a/~"] = false, ["destination"] = payload });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.AreEqual("cp", operations[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/a~1~0", operations[0]!["f"]!.GetValue<string>());
            Assert.AreEqual("/destination", operations[0]!["p"]!.GetValue<string>());
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new[] { new { op = "rp", p = "/destination", v = payload } })),
                Encoding.UTF8.GetByteCount(patch));
            Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
        }
    }

    [TestMethod]
    public void ArrayReplacementUsesAdjacentCopyAndRemove()
    {
        string payload = new('x', 2048);
        string keep = new('k', 2048);
        string before = JsonSerializer.Serialize(new { source = payload, items = new object[] { 0, keep } });
        string after = JsonSerializer.Serialize(new { source = false, items = new object[] { payload, keep } });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            int copy = operations.Select((op, index) => (op, index)).Single(x =>
                x.op!["op"]!.GetValue<string>() == "cp" && x.op["p"]!.GetValue<string>() == "/items/0").index;
            Assert.AreEqual("rm", operations[copy + 1]!["op"]!.GetValue<string>());
            Assert.AreEqual("/items/1", operations[copy + 1]!["p"]!.GetValue<string>());
            Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
        }
    }

    [TestMethod]
    public void CyclicCopiesKeepALiteralAndProduceExactOutput()
    {
        string a = new('a', 1000), b = new('b', 1000);
        string before = JsonSerializer.Serialize(new { a, b });
        string after = JsonSerializer.Serialize(new { a = b, b = a });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.IsTrue(operations.Any(op => op!["op"]!.GetValue<string>() == "cp"));
            Assert.IsTrue(operations.Any(op => op!["v"] is not null));
            Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
        }
    }

    [TestMethod]
    public void ExistingArrayPropertyIsNotAppendedInsteadOfReplaced()
    {
        string payload = JsonSerializer.SerializeToNode(Enumerable.Range(0, 100).Select(i => new string((char)('a' + i % 20), 30)))!.ToJsonString();
        string before = $$"""{"source":{{payload}},"destination":[0]}""";
        string after = $$"""{"source":false,"destination":{{payload}}}""";
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op =>
                op!["op"]!.GetValue<string>() == "cp" && op["p"]!.GetValue<string>() == "/destination"));
        }
    }

    [TestMethod]
    public void ShiftedArraySourceIsNotCopiedAcrossIndexChange()
    {
        string payload = new('x', 2048);
        string before = JsonSerializer.Serialize(new { items = new[] { payload, "tail" }, copy = 0 });
        string after = JsonSerializer.Serialize(new { items = new[] { "new", payload, "tail" }, copy = (object)payload });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op =>
                op!["op"]!.GetValue<string>() == "cp" && op["f"]!.GetValue<string>() == "/items/0"));
        }
    }

    [TestMethod]
    public void DoesNotChangePropertyInsertionOrder()
    {
        string payload = new('x', 2048);
        string before = JsonSerializer.Serialize(new { source = payload, keep = 0 });
        string after = JsonSerializer.Serialize(new { source = false, keep = 0, first = 1, copy = payload });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op =>
                op!["op"]!.GetValue<string>() == "cp" && op["p"]!.GetValue<string>() == "/copy"));
        }
    }

    [TestMethod]
    public void OverlappingSourceAndDestinationAreNotCopied()
    {
        string payload = new('x', 2048);
        string before = JsonSerializer.Serialize(new { box = new { source = payload }, keep = true });
        string after = JsonSerializer.Serialize(new { box = payload, keep = true });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
        }
    }

    [TestMethod]
    public void DeterministicMixedCopyAndArrayEditsRoundTrip()
    {
        var random = new Random(20261209);
        string[] values = Enumerable.Range(0, 5).Select(i => new string((char)('a' + i), 300)).ToArray();
        for (int iteration = 0; iteration < 120; iteration++)
        {
            var before = new JsonObject
            {
                ["a/~"] = values[random.Next(values.Length)],
                ["b"] = values[random.Next(values.Length)],
                ["items"] = new JsonArray(values[random.Next(values.Length)], values[random.Next(values.Length)], "tail")
            };
            JsonObject after = before.DeepClone().AsObject();
            after["a/~"] = random.Next(2) == 0 ? values[random.Next(values.Length)] : "changed";
            after["b"] = before["a/~"]!.DeepClone();
            JsonArray items = after["items"]!.AsArray();
            if (random.Next(2) == 0)
                items.Insert(random.Next(items.Count + 1), values[random.Next(values.Length)]);
            else
                items[random.Next(items.Count)] = before["a/~"]!.DeepClone();
            foreach (bool indented in new[] { false, true })
            {
                string patch = JsonMorph.GeneratePatch(before.ToJsonString(), after.ToJsonString(), indented);
                Assert.IsTrue(JsonNode.DeepEquals(after, JsonNode.Parse(JsonMorph.ApplyPatch(before.ToJsonString(), patch, false))),
                    $"Iteration {iteration}, indented={indented}");
            }
        }
    }
}
