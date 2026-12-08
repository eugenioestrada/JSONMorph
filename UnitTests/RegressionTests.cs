using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class RegressionTests
{
    [TestMethod]
    [DataRow("""{" ":0,"":[1,2,3]}""", """{" ":0,"":[]}""")]
    [DataRow("""{"a":{"":[1,2,3]},"keep":1}""", """{"a":{"":[]},"keep":1}""")]
    [DataRow("""{"":0,"keep":1}""", """{"":1,"keep":1}""")]
    [DataRow("""{"a":{"":0},"keep":1}""", """{"a":{"":1},"keep":1}""")]
    public void EmptyPropertyNamesRoundTripWithoutChangingRootSemantics(string original, string modified)
    {
        AssertRoundTrip(original, modified);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse("[]"),
            JsonNode.Parse(JsonMorph.ApplyPatch(original, """[{"op":"rp","p":"/","v":[]}]"""))));
    }

    [TestMethod]
    public void AstralCharactersRoundTripWithoutSplittingSurrogatePairs()
    {
        string a = new string('a', 80) + "😀";
        string b = new string('a', 80) + "😁";
        string[] middle = Enumerable.Range(1, 7).Select(i => new string('x', 80) + i).ToArray();
        AssertRoundTrip(JsonSerializer.Serialize(a), JsonSerializer.Serialize(b));
        string suffix = new string('z', 80);
        AssertRoundTrip(JsonSerializer.Serialize(new string('a', 80) + char.ConvertFromUtf32(0x1F600) + suffix),
            JsonSerializer.Serialize(new string('a', 80) + char.ConvertFromUtf32(0x1FA00) + suffix));
        AssertRoundTrip(JsonSerializer.Serialize(new[] { a }.Concat(middle).Append(b)),
            JsonSerializer.Serialize(new[] { b }.Concat(middle).Append(a)));
        Assert.AreEqual("a😁b", JsonSerializer.Deserialize<string>(JsonMorph.ApplyPatch(
            JsonSerializer.Serialize("a😀b"), """[{"op":"td","p":"","v":{"s":1,"dl":2,"it":"😁"}}]""")));
    }

    [TestMethod]
    public void ReorderingNullDoesNotEmitUnapplicableReplacement()
    {
        string[] middle = Enumerable.Range(1, 7).Select(i => new string('x', 80) + i).ToArray();
        string original = JsonSerializer.Serialize(new object?[] { null }.Concat(middle.Cast<object?>()).Append(0));
        string modified = JsonSerializer.Serialize(new object?[] { 0 }.Concat(middle.Cast<object?>()).Append(null));
        AssertRoundTrip(original, modified);
        AssertRoundTrip("[0]", "[null]");
        AssertRoundTrip("""{"keep":1}""", """{"keep":1,"added":null}""");
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("[0]", """[{"op":"rp","p":"/0","v":null}]"""));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.GeneratePatch("0", "null", false));
    }

    [TestMethod]
    public void DeepDocumentsDoNotProduceUnparseablePatch()
    {
        string deep = new string('[', 63) + "0" + new string(']', 63);
        string original = "[" + deep + string.Concat(Enumerable.Repeat(",0", 20)) + "]";
        string modified = "[" + deep + string.Concat(Enumerable.Repeat(",1", 20)) + "]";
        AssertRoundTrip(original, modified);

        string nested = new string('[', 62) + "0" + new string(']', 62);
        AssertRoundTrip("""{"items":[""" + nested + string.Concat(Enumerable.Repeat(",0", 20)) + "]}",
            """{"items":[""" + nested + string.Concat(Enumerable.Repeat(",1", 20)) + "]}");
    }

    [TestMethod]
    public void ReordersPreserveMultiplicity()
    {
        object[] choices = [new string('x', 80), 1, 2];
        foreach (bool indented in new[] { false, true })
        for (int first = 0; first < 27; first++)
        for (int second = 0; second < 27; second++)
        {
            string original = SerializeTriple(choices, first);
            string modified = SerializeTriple(choices, second);
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified),
                JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))), $"case {first} → {second}, indented={indented}: {patch}");
        }
    }

    [TestMethod]
    public void ExpectedBaseRejectsAmbiguousDuplicateProperties()
    {
        const string patch = """[{"op":"rp","p":"/x","v":3}]""";
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatch("""{"x":1,"y":2}""", patch, """{"x":1,"x":1}"""));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatch("""{"nested":{"x":1,"x":1}}""", "[]", """{"nested":{"x":1,"x":1}}"""));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatch("""{"nested":{"x":1,"x":1}}""", "[]", """{"nested":{"x":1}}"""));
    }

    [TestMethod]
    public void PersistedListDiffRetainsForwardMoveSemantics()
    {
        const string original = "[0,1,2]";
        Assert.AreEqual(original, JsonMorph.ApplyPatch(original,
            """[{"op":"ld","p":"","v":{"m":[{"f":0,"t":1}]}}]""", false));
        Assert.AreEqual("[1,0,2]", JsonMorph.ApplyPatch(original,
            """[{"op":"mv","f":"/0","p":"/1"}]""", false));
    }

    private static string SerializeTriple(object[] choices, int index) =>
        JsonSerializer.Serialize(new[] { choices[index / 9], choices[(index / 3) % 3], choices[index % 3] });

    private static void AssertRoundTrip(string original, string modified)
    {
        foreach (bool indented in new[] { false, true })
        {
            foreach ((string before, string after) in new[] { (original, modified), (modified, original) })
            {
                string patch = JsonMorph.GeneratePatch(before, after, indented);
                string actual = JsonMorph.ApplyPatch(before, patch, before);
                Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(after), JsonNode.Parse(actual)), $"Patch: {patch}");
            }
        }
    }
}
