using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class AdditionalImprovementTests
{
    [TestMethod]
    public void NullValuesCanBeCopiedOrMovedWithoutTreatingThemAsMissing()
    {
        Assert.AreEqual("""{"a":null,"b":null}""", JsonMorph.ApplyPatch("""{"a":null}""",
            """[{"op":"cp","f":"/a","p":"/b"}]""", false));
        Assert.AreEqual("null", JsonMorph.ApplyPatch("""{"a":null}""",
            """[{"op":"mv","f":"/a","p":""}]""", false));
        Assert.AreEqual("null", JsonMorph.ApplyPatches("null", Array.Empty<string>(), false));
        Assert.AreEqual("""{"a":null,"b":[null]}""", JsonMorph.ApplyPatch("""{"a":null,"b":[]}""",
            """[{"op":"cp","f":"/a","p":"/b"}]""", false));
        Assert.AreEqual("[null,null]", JsonMorph.ApplyPatch("[null]",
            """[{"op":"cp","f":"/0","p":"/1"}]""", false));
        Assert.AreEqual("null", JsonMorph.ApplyPatch("[1,null]",
            """[{"op":"mv","f":"/1","p":""}]""", false));
        Assert.AreEqual("null", JsonMorph.ApplyPatch("null", "[]", expectedBaseJson: "null"));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("""{"a":null}""",
            """[{"op":"cp","f":"/missing","p":"/b"}]"""));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("""{"a":null}""",
            """[{"op":"cp","f":"/a/b","p":"/c"}]"""));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("""{"a":null}""",
            """[{"op":"cp","f":"","p":"/b"}]"""));
    }

    [TestMethod]
    public void SingleForwardMovePreservesDuplicatesAndBaseGuard()
    {
        string[] values = Enumerable.Range(0, 20).Select(i => $"{i:D2}-{new string('x', 80)}").ToArray();
        string original = JsonSerializer.Serialize(values);
        string modified = JsonSerializer.Serialize(values.Skip(1).Append(values[0]));
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.AreEqual(1, operations.Count);
            Assert.AreEqual("mv", operations[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/0", operations[0]!["f"]!.GetValue<string>());
            Assert.AreEqual("/19", operations[0]!["p"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
            Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("[]", patch, original));
        }
    }

    [TestMethod]
    public void RotationHandlesStructuralEqualityAndRepeatedValues()
    {
        const string original = """[{"id":1,"body":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},{"id":2,"body":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]""";
        const string modified = """[{"body":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","id":2},{"body":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","id":1}]""";
        string patch = JsonMorph.GeneratePatch(original, modified, false);
        Assert.AreEqual("mv", PatchTestHelpers.ParseOperations(patch)[0]!["op"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
    }

    [TestMethod]
    public void WideObjectLookupKeepsLastDuplicateAndOrder()
    {
        string suffix = string.Concat(Enumerable.Range(0, 40).Select(i => $",\"k{i}\":0")) + "}";
        string original = """{"x":0,"x":1""" + suffix;
        string modified = """{"x":2""" + suffix;
        string patch = JsonMorph.GeneratePatch(original, modified, false);
        Assert.AreEqual("""[{"op":"rp","p":"/x","v":2}]""", patch);
    }

    [TestMethod]
    public void ErrorAndHistoricalMoveContractsAreUnchanged()
    {
        Assert.Throws<JsonException>(() => JsonMorph.ApplyPatch("{}", "["));
        Assert.ThrowsExactly<ArgumentException>(() => JsonMorph.GeneratePatch("{", "{}"));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("[]", """[{"op":"cp","f":"/","p":"/-"}]"""));
        Assert.AreEqual("[0,1,2]", JsonMorph.ApplyPatch("[0,1,2]",
            """[{"op":"ld","p":"","v":{"m":[{"f":0,"t":1}]}}]""", false));
    }

    [TestMethod]
    public void HistoricalListDiffMatchesMoveWithAdjustedForwardTarget()
    {
        const string original = "[0,1,2,3]";
        for (int from = 0; from < 4; from++)
        for (int destination = 0; destination < 4; destination++)
        {
            int listTarget = from < destination ? destination + 1 : destination;
            string listPatch = $$$"""[{"op":"ld","p":"","v":{"m":[{"f":{{{from}}},"t":{{{listTarget}}}}]}}]""";
            string movePatch = $$$"""[{"op":"mv","f":"/{{{from}}}","p":"/{{{destination}}}"}]""";
            Assert.AreEqual(JsonMorph.ApplyPatch(original, movePatch, false),
                JsonMorph.ApplyPatch(original, listPatch, false), $"{from} to {destination}");
        }
    }
}
