using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class PatchSizeTests
{
    [TestMethod]
    public void StableSourceCopiesLargeValuesWithEscapedPathsAndPriorEdits()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["a/~source"] = new { text, data = new object?[] { null, 2 } },
            ["before"] = 0,
            ["items"] = new[] { 1, 2 }
        });
        JsonObject modified = JsonNode.Parse(original)!.AsObject();
        modified["before"] = 1;
        modified["items"]!.AsArray().Insert(0, modified["a/~source"]!.DeepClone());
        modified["copy"] = modified["a/~source"]!.DeepClone();

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified.ToJsonString(), indented);
            JsonArray operations = JsonNode.Parse(patch)!.AsArray();
            JsonObject[] copies = operations.Select(node => node!.AsObject())
                .Where(op => op["op"]!.GetValue<string>() == "cp").ToArray();
            Assert.HasCount(2, copies);
            Assert.IsTrue(copies.All(op => op["f"]!.GetValue<string>() == "/a~1~0source"));
            Assert.IsTrue(JsonNode.DeepEquals(modified, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void ModifiedSourceAndArrayReplacementAreNotUsedAsCopies()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { source = text, items = new[] { "old" } });
        string modified = JsonSerializer.Serialize(new { source = "changed", items = new[] { text }, copy = text });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsFalse(JsonNode.Parse(patch)!.AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void NullIsNotUsedAsCopySource()
    {
        const string original = """{"source":null,"other":0}""";
        const string modified = """{"source":null,"other":1}""";
        string patch = JsonMorph.GeneratePatch(original, modified, false);
        Assert.IsFalse(JsonNode.Parse(patch)!.AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
    }

    [TestMethod]
    public void ReplacingClearedArrayIsSmallerThanHistoricalPatch()
    {
        const string original = """{"Section":["slug1","slug2","slug3"],"Tag":["unchanged"]}""";
        const string modified = """{"Section":[],"Tag":["unchanged"]}""";
        const string historical = """[{"op":"rm","p":"/Section/0"},{"op":"rm","p":"/Section/0"},{"op":"rm","p":"/Section/0"}]""";

        foreach (bool indented in new[] { false, true })
        {
            string previousPatch = JsonNode.Parse(historical)!.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            int previousBytes = Encoding.UTF8.GetByteCount(previousPatch);
            int bytes = Encoding.UTF8.GetByteCount(patch);
            Console.WriteLine($"clear, indented={indented}: {previousBytes} -> {bytes} bytes");
            Assert.IsTrue(bytes < previousBytes);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, previousPatch))));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
            Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("""{"Section":["other"],"Tag":["unchanged"]}""", patch, original));
        }
    }

    [TestMethod]
    public void MiddleInsertionsAndRemovalsPreserveLongSuffix()
    {
        string[] values = Enumerable.Range(0, 6).Select(i => $"{i}-{new string('x', 80)}").ToArray();
        string original = JsonSerializer.Serialize(new { items = values });
        string modified = JsonSerializer.Serialize(new { items = values.Take(1).Concat(new[] { "new1", "new2" }).Concat(values.Skip(1)) });
        JsonArray historicalInsert =
        [
            new JsonObject { ["op"] = "rp", ["p"] = "/items/1", ["v"] = "new1" },
            new JsonObject { ["op"] = "rp", ["p"] = "/items/2", ["v"] = "new2" },
            TextDiff(3, "1"), TextDiff(4, "2"), TextDiff(5, "3"),
            new JsonObject { ["op"] = "a", ["p"] = "/items/6", ["v"] = values[4] },
            new JsonObject { ["op"] = "a", ["p"] = "/items/7", ["v"] = values[5] }
        ];
        JsonArray historicalRemoval =
        [
            new JsonObject { ["op"] = "rp", ["p"] = "/items/1", ["v"] = values[1] },
            new JsonObject { ["op"] = "rp", ["p"] = "/items/2", ["v"] = values[2] },
            TextDiff(3, "3"), TextDiff(4, "4"), TextDiff(5, "5"),
            new JsonObject { ["op"] = "rm", ["p"] = "/items/6" },
            new JsonObject { ["op"] = "rm", ["p"] = "/items/6" }
        ];

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            string oldPatch = historicalInsert.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            Console.WriteLine($"insert, indented={indented}: {Encoding.UTF8.GetByteCount(oldPatch)} -> {Encoding.UTF8.GetByteCount(patch)} bytes");
            Assert.IsTrue(Encoding.UTF8.GetByteCount(patch) < Encoding.UTF8.GetByteCount(oldPatch));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, oldPatch))));
            JsonArray operations = JsonNode.Parse(patch)!.AsArray();
            Assert.AreEqual(2, operations.Count);
            Assert.AreEqual("a", operations[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/items/1", operations[0]!["p"]!.GetValue<string>());
            Assert.AreEqual("/items/2", operations[1]!["p"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));

            string reverse = JsonMorph.GeneratePatch(modified, original, indented);
            string oldReverse = historicalRemoval.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            Console.WriteLine($"remove, indented={indented}: {Encoding.UTF8.GetByteCount(oldReverse)} -> {Encoding.UTF8.GetByteCount(reverse)} bytes");
            Assert.IsTrue(Encoding.UTF8.GetByteCount(reverse) < Encoding.UTF8.GetByteCount(oldReverse));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(JsonMorph.ApplyPatch(modified, oldReverse))));
            JsonArray removals = JsonNode.Parse(reverse)!.AsArray();
            Assert.AreEqual(2, removals.Count);
            Assert.AreEqual("rm", removals[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/items/1", removals[0]!["p"]!.GetValue<string>());
            Assert.AreEqual("/items/1", removals[1]!["p"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(JsonMorph.ApplyPatch(modified, reverse))));
        }
    }

    private static JsonObject TextDiff(int index, string text) => new()
    {
        ["op"] = "td",
        ["p"] = $"/items/{index}",
        ["v"] = new JsonObject { ["s"] = 0, ["dl"] = 1, ["it"] = text }
    };

    [TestMethod]
    public void FormattingControlsActualSerializedChoice()
    {
        string[] values = Enumerable.Range(0, 4).Select(i => $"{i}-{new string('x', 80)}").ToArray();
        string original = JsonSerializer.Serialize(new { items = values });
        string modified = JsonSerializer.Serialize(new { items = new[] { values[2], values[3], values[0], values[1] } });

        string compact = JsonMorph.GeneratePatch(original, modified, false);
        string indented = JsonMorph.GeneratePatch(original, modified, true);
        Assert.AreEqual("ld", JsonNode.Parse(compact)![0]!["op"]!.GetValue<string>());
        Assert.AreEqual("mv", JsonNode.Parse(indented)![0]!["op"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, compact))));
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, indented))));
    }

    [TestMethod]
    [DataRow("""{"~\/":[[1,2,3],[4,5]]}""", """{"~\/":[[1,3],[4,5,6,7]]}""")]
    [DataRow("""[1,1,2,2,3]""", """[1,7,8,1,2,2,3]""")]
    [DataRow("""{"items":["\u00e9","😀","quote\""]}""", """{"items":["😀","quote\"","\u00e9"]}""")]
    [DataRow("""{"items":[null,1,null,2]}""", """{"items":[null,2]}""")]
    public void GeneratedAlternativesRoundTrip(string original, string modified)
    {
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
            string reverse = JsonMorph.GeneratePatch(modified, original, indented);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(JsonMorph.ApplyPatch(modified, reverse, modified))));
        }
    }

    [TestMethod]
    public void MultiPatchSequenceRoundTripsNestedChangesAndDuplicateArrayValues()
    {
        string[] documents =
        [
            """{"account":{"name":"A","flags":[]},"events":["same","same","old"]}""",
            """{"account":{"name":"A.","flags":["beta"]},"events":["same","old","same"]}""",
            """{"account":{"name":"A.","flags":["beta","ready"]},"events":["same","new","old","same"]}"""
        ];

        foreach (bool indented in new[] { false, true })
        {
            string[] patches = Enumerable.Range(0, documents.Length - 1)
                .Select(index => JsonMorph.GeneratePatch(documents[index], documents[index + 1], indented))
                .ToArray();

            Assert.HasCount(2, patches);
            Assert.IsTrue(JsonNode.DeepEquals(
                JsonNode.Parse(documents[^1]),
                JsonNode.Parse(JsonMorph.ApplyPatches(documents[0], patches, indented))));

            string replayed = documents[0];
            foreach (string patch in patches)
                replayed = JsonMorph.ApplyPatch(replayed, patch, writeIndented: false);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(documents[^1]), JsonNode.Parse(replayed)));
        }
    }
}
