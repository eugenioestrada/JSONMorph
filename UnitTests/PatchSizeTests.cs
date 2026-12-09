using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class PatchSizeTests
{
    [TestMethod]
    public void SeparatedTextEditsUseSmallerExistingOperationsInReverseOrder()
    {
        string shared = string.Concat(Enumerable.Range(0, 256).Select(i => $"segment-{i:D3}-😀-\\-\";"));
        string before = "prefix-A-" + shared + "-suffix-B";
        string after = "prefix-CHANGED-" + shared + "-suffix-UPDATED";
        string original = JsonSerializer.Serialize(before);
        string modified = JsonSerializer.Serialize(after);

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = JsonNode.Parse(patch)!.AsArray();
            Assert.HasCount(2, operations);
            Assert.IsTrue(operations.All(op => op!["op"]!.GetValue<string>() == "td"));
            Assert.IsTrue(operations[0]!["v"]!["s"]!.GetValue<int>() > operations[1]!["v"]!["s"]!.GetValue<int>());
            Assert.AreEqual(after, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))!.GetValue<string>());

            var replacement = new JsonArray(new JsonObject { ["op"] = "rp", ["p"] = "", ["v"] = after });
            var singleDiff = new JsonArray(new JsonObject
            {
                ["op"] = "td", ["p"] = "", ["v"] = new JsonObject { ["s"] = 7, ["dl"] = before.Length - 7, ["it"] = after[7..] }
            });
            var options = new JsonSerializerOptions { WriteIndented = indented };
            Assert.IsTrue(Encoding.UTF8.GetByteCount(patch) < Encoding.UTF8.GetByteCount(replacement.ToJsonString(options)));
            Assert.IsTrue(Encoding.UTF8.GetByteCount(patch) < Encoding.UTF8.GetByteCount(singleDiff.ToJsonString(options)));
        }
    }

    [TestMethod]
    public void SplitTextEditsRoundTripSurrogatesEscapesAndVaryingLengths()
    {
        string[] middles =
        [
            string.Concat(Enumerable.Repeat("😀\\\"abc", 100)),
            new string('x', 1000),
            string.Concat(Enumerable.Range(0, 100).Select(i => $"{i:D3}🙂"))
        ];
        foreach (string middle in middles)
        foreach ((string leftBefore, string leftAfter, string rightBefore, string rightAfter) in new[]
        {
            ("😀old", "😁a longer left", "😀old", "😁"),
            ("a", "longer", "remove me", ""),
            ("longer", "", "x", "inserted")
        })
        foreach (bool indented in new[] { false, true })
        {
            string original = JsonSerializer.Serialize(new Dictionary<string, string> { ["a/b~c"] = leftBefore + middle + rightBefore });
            string modified = JsonSerializer.Serialize(new Dictionary<string, string> { ["a/b~c"] = leftAfter + middle + rightAfter });
            foreach ((string from, string to) in new[] { (original, modified), (modified, original) })
            {
                string patch = JsonMorph.GeneratePatch(from, to, indented);
                Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(to), JsonNode.Parse(JsonMorph.ApplyPatch(from, patch))));
                foreach (JsonNode? operation in JsonNode.Parse(patch)!.AsArray().Where(o => o!["op"]!.GetValue<string>() == "td"))
                {
                    string current = JsonNode.Parse(from)!["a/b~c"]!.GetValue<string>();
                    int start = operation!["v"]!["s"]!.GetValue<int>();
                    int end = start + operation["v"]!["dl"]!.GetValue<int>();
                    Assert.IsFalse(start > 0 && start < current.Length && char.IsHighSurrogate(current[start - 1]) && char.IsLowSurrogate(current[start]));
                    Assert.IsFalse(end > 0 && end < current.Length && char.IsHighSurrogate(current[end - 1]) && char.IsLowSurrogate(current[end]));
                }
            }
        }
    }

    [TestMethod]
    public void ShortCommonInteriorAndOversizedRegionFallBack()
    {
        foreach ((string before, string after) in new[]
        {
            (new string('a', 8000) + new string('x', 64) + new string('c', 8000),
             new string('b', 8000) + new string('x', 64) + new string('d', 8000)),
            ("A" + new string('x', 20000) + "B", "C" + new string('x', 20000) + "D")
        })
        foreach (bool indented in new[] { false, true })
        {
            string original = JsonSerializer.Serialize(before);
            string modified = JsonSerializer.Serialize(after);
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.HasCount(1, JsonNode.Parse(patch)!.AsArray());
            Assert.AreEqual(after, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))!.GetValue<string>());
        }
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
