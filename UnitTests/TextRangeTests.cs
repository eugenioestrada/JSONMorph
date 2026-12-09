using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class TextRangeTests
{
    [TestMethod]
    public void OptInSelectsSmallerCompletePatchAndDefaultsRemainUnchanged()
    {
        string a = Block(1);
        string b = Block(2);
        string c = Block(3);
        string before = JsonSerializer.Serialize(new { nested = new[] { a + b + c }, unchanged = "value" });
        string after = JsonSerializer.Serialize(new { nested = new[] { c + a + b + a }, unchanged = "value" });

        foreach (bool indented in new[] { false, true })
        {
            string baseline = JsonMorph.GeneratePatch(before, after, indented);
            string patch = JsonMorph.GeneratePatch(before, after, indented, useExperimentalTextRanges: true);
            Assert.AreEqual(baseline, JsonMorph.GeneratePatch(before, after, indented, useExperimentalTextRanges: false));
            Assert.IsTrue(patch.Contains("\"h5\"", StringComparison.Ordinal), patch);
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(baseline), Encoding.UTF8.GetByteCount(patch));
            Assert.AreEqual(JsonMorph.ApplyPatch(before, baseline, indented), JsonMorph.ApplyPatch(before, patch, indented));
        }
        Assert.AreEqual(JsonMorph.GeneratePatch(before, after, true), JsonMorph.GeneratePatch(before, after));
        string localBefore = JsonSerializer.Serialize(new { text = a });
        string localAfter = JsonSerializer.Serialize(new { text = a + "!" });
        Assert.AreEqual(JsonMorph.GeneratePatch(localBefore, localAfter, false),
            JsonMorph.GeneratePatch(localBefore, localAfter, false, true));
    }

    [TestMethod]
    public void HandlesRootsEscapedPathsSequencesAndUnicode()
    {
        const string rootPatch = """[{"op":"h5","p":"","v":{"version":1,"parts":[{"r":[3,2]},{"t":"!"},{"r":[0,3]}]}}]""";
        Assert.AreEqual("\"bc!a\\uD83D\\uDE00\"", JsonMorph.ApplyPatch("\"a\\uD83D\\uDE00bc\"", rootPatch, false));
        const string pathPatch = """[{"op":"h5","p":"/a~1b/~0x/0","v":{"version":1,"parts":[{"r":[1,2]},{"t":"!"}]}}]""";
        const string legacy = """[{"op":"td","p":"/a~1b/~0x/0","v":{"s":2,"dl":1,"it":"?"}}]""";
        string original = """{"a/b":{"~x":["a😀b"]}}""";
        Assert.AreEqual("""{"a/b":{"~x":["\uD83D\uDE00?"]}}""",
            JsonMorph.ApplyPatches(original, new[] { pathPatch, legacy }, false));
    }

    [TestMethod]
    public void RejectsInvalidPayloadRangesAndTargets()
    {
        string[] payloads =
        [
            """{"version":2,"parts":[]}""", """{"version":1,"parts":[],"extra":0}""",
            """{"version":1,"parts":[{"r":[-1,1]}]}""", """{"version":1,"parts":[{"r":[0,0]}]}""",
            """{"version":1,"parts":[{"r":[2147483647,2147483647]}]}""",
            """{"version":1,"parts":[{"r":[0,2]}]}""", """{"version":1,"parts":[{"r":[2,1]}]}""",
            """{"version":1,"parts":[{"r":[0,1,2]}]}""", """{"version":1,"parts":[{"r":[0,1],"t":"x"}]}""",
            """{"version":1,"parts":[{"t":null}]}""", """{"version":1,"parts":[{"x":"x"}]}""",
            """{"version":1,"parts":[{"r":[0.5,1]}]}"""
        ];
        foreach (string payload in payloads)
        {
            string patch = $$"""[{"op":"h5","p":"","v":{{payload}}}]""";
            Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("\"a\\uD83D\\uDE00b\"", patch), payload);
        }
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatch("""{"x":4}""", """[{"op":"h5","p":"/x","v":{"version":1,"parts":[]}}]"""));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatch("""{}""", """[{"op":"h5","p":"/missing","v":{"version":1,"parts":[]}}]"""));
    }

    [TestMethod]
    public void BoundsInputOutputSegmentsAndSequenceWork()
    {
        string huge = JsonSerializer.Serialize(new string('x', 65537));
        const string empty = """[{"op":"h5","p":"","v":{"version":1,"parts":[]}}]""";
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch(huge, empty));
        string tooMany = MakePatch(Enumerable.Repeat("""{"t":"x"}""", 257));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("\"x\"", tooMany));
        string tooLong = MakePatch([JsonSerializer.Serialize(new { t = new string('x', 65537) })]);
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("\"x\"", tooLong));
        string repeat = MakePatch(Enumerable.Repeat("""{"r":[0,65536]}""", 2));
        string big = JsonSerializer.Serialize(new string('x', 65536));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch(big, repeat));
        string same = MakePatch(["""{"r":[0,65536]}"""]);
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatches(big, Enumerable.Repeat(same, 9), false));
        string changed = JsonSerializer.Serialize(new string('x', 65536) + "z");
        Assert.AreEqual(JsonMorph.GeneratePatch(big, changed, false), JsonMorph.GeneratePatch(big, changed, false, true));
    }

    [TestMethod]
    public void GeneratorFallsBackWhenSegmentOrWorkBudgetIsExhausted()
    {
        string[] blocks = Enumerable.Range(0, 130).Select(i => Block(i)[..24]).ToArray();
        string before = JsonSerializer.Serialize(string.Concat(blocks));
        string after = JsonSerializer.Serialize(string.Join("|", blocks.Reverse()));
        Assert.AreEqual(JsonMorph.GeneratePatch(before, after, false), JsonMorph.GeneratePatch(before, after, false, true));

        string longBefore = JsonSerializer.Serialize(LongBlock(100, 64000));
        string longAfter = JsonSerializer.Serialize(LongBlock(200, 64000));
        Assert.AreEqual(JsonMorph.GeneratePatch(longBefore, longAfter, false),
            JsonMorph.GeneratePatch(longBefore, longAfter, false, true));
    }

    [TestMethod]
    public void GeneratorPreservesUnicodeAndLiteralBoundaries()
    {
        string a = Block(10);
        string b = Block(11);
        string before = JsonSerializer.Serialize(a + "😀" + b);
        string after = JsonSerializer.Serialize(b + "🍀" + a + "😀" + b);
        string patch = JsonMorph.GeneratePatch(before, after, false, true);
        Assert.IsTrue(patch.Contains("\"h5\"", StringComparison.Ordinal));
        Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
    }

    private static string MakePatch(IEnumerable<string> parts) =>
        """[{"op":"h5","p":"","v":{"version":1,"parts":[""" + string.Join(",", parts) + " ]}}]";

    private static string Block(int seed)
        => LongBlock(seed, 700);

    private static string LongBlock(int seed, int length)
    {
        var random = new Random(seed);
        return new string(Enumerable.Range(0, length).Select(_ => (char)('a' + random.Next(26))).ToArray());
    }
}
