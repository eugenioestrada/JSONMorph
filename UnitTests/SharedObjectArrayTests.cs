using System.Text;
using System.Text.Json;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class SharedObjectArrayTests
{
    [TestMethod]
    public void OptInRoundTripsOrderedValuesAndUsesSmallerCompletePatch()
    {
        string after = JsonSerializer.Serialize(Enumerable.Range(0, 20).Select(i =>
            new { longPropertyName = i, anotherLongProperty = (string?)null, nestedPropertyName = new object[] { i, true, new { z = "x" } } }));
        foreach (bool indented in new[] { false, true })
        {
            string baseline = JsonMorph.GeneratePatch("{}", after, indented);
            string patch = JsonMorph.GeneratePatch("{}", after, indented, false, true);
            Assert.IsTrue(patch.Contains("\"ar\"", StringComparison.Ordinal));
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(baseline), Encoding.UTF8.GetByteCount(patch));
            Assert.AreEqual(JsonMorph.ApplyPatch("{}", baseline, false), JsonMorph.ApplyPatch("{}", patch, false));
            Assert.AreEqual(baseline, JsonMorph.GeneratePatch("{}", after, indented, false, false));
        }
    }

    [TestMethod]
    public void DistinctPropertyOrderFallsBackAndLegacyOperationsStillApply()
    {
        const string after = """[{"longName":1,"otherName":2},{"otherName":3,"longName":4}]""";
        Assert.AreEqual(JsonMorph.GeneratePatch("{}", after, false), JsonMorph.GeneratePatch("{}", after, false, false, true));
        const string historical = """[{"op":"a","p":"/items","v":[1,2]}]""";
        Assert.AreEqual("""{"items":[0,[1,2]]}""", JsonMorph.ApplyPatch("""{"items":[0]}""", historical, false));
    }

    [TestMethod]
    public void RejectsMalformedPayloadsAndExhaustedWorkBudget()
    {
        string[] payloads =
        [
            """{"version":2,"keys":["a"],"values":[1]}""",
            """{"version":1,"keys":["a","a"],"values":[1,2]}""",
            """{"version":1,"keys":["a","b"],"values":[1]}""",
            """{"version":1,"keys":[null],"values":[1]}""",
            """{"version":1,"keys":["a"],"values":[1],"extra":1}""",
            """{"version":1,"keys":[],"values":[]}""",
            """{"version":1,"keys":["a"],"values":[]}"""
        ];
        foreach (string payload in payloads)
            Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", $$"""[{"op":"ar","p":"","v":{{payload}}}]"""));

        string key = new('k', 1000);
        string patch = JsonSerializer.Serialize(new[] { new { op = "ar", p = "", v = new { version = 1, keys = new[] { key }, values = Enumerable.Repeat(1, 1000) } } });
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", patch));
    }

    [TestMethod]
    public void AppliesNestedPathsAndRejectsBadTargets()
    {
        const string patch = """[{"op":"ar","p":"/a~1b/0","v":{"version":1,"keys":["x","y"],"values":[1,null,{"z":[true,1.20]},false]}}]""";
        Assert.AreEqual("""{"a/b":[[{"x":1,"y":null},{"x":{"z":[true,1.20]},"y":false}]]}""",
            JsonMorph.ApplyPatch("""{"a/b":[0]}""", patch, false));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", """[{"op":"ar","p":"/missing/0","v":{"version":1,"keys":["a"],"values":[1]}}]"""));
    }

    [TestMethod]
    public void OptInPreservesPropertyOrderWhenLegacyPlanDoesNot()
    {
        const string before = """{"a":1,"b":2}""";
        const string after = """{"b":2,"a":1}""";
        string patch = JsonMorph.GeneratePatch(before, after, false, false, true);
        Assert.AreEqual(after, JsonMorph.ApplyPatch(before, patch, false));
        Assert.IsFalse(patch.Contains("\"ar\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void HandlesNestedOrderRepairsAndAmbiguousEmptyPaths()
    {
        string[] before =
        [
            """{"outer":[{"a":1,"b":2}],"keep":true}""",
            """{"":{"a":1,"b":2},"keep":true}"""
        ];
        string[] after =
        [
            """{"outer":[{"b":2,"a":1}],"keep":true}""",
            """{"":{"b":2,"a":1},"keep":true}"""
        ];
        for (int i = 0; i < before.Length; i++)
        {
            string patch = JsonMorph.GeneratePatch(before[i], after[i], false, false, true);
            Assert.AreEqual(after[i], JsonMorph.ApplyPatch(before[i], patch, false));
        }
    }

    [TestMethod]
    public void BoundsSharedWorkAcrossPatchSequences()
    {
        string key = new('k', 999);
        string patch = JsonSerializer.Serialize(new[] { new { op = "ar", p = "", v = new { version = 1, keys = new[] { key }, values = Enumerable.Repeat(1, 998) } } });
        JsonMorph.ApplyPatch("{}", patch, false);
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatches("{}", new[] { patch, patch }, false));
    }

    [TestMethod]
    public void RoundTripsSharedArraysWithEscapedAndEmptyKeys()
    {
        var rows = Enumerable.Range(0, 25).Select(i => new Dictionary<string, object?>
        {
            [""] = i % 2 == 0 ? null : i,
            ["~long/name 😀"] = new object?[] { i, null, new Dictionary<string, bool> { ["flag"] = true } },
            ["a-long-string-key"] = i.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
        string after = JsonSerializer.Serialize(rows);
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch("{}", after, indented, true, true);
            Assert.IsTrue(patch.Contains("\"ar\"", StringComparison.Ordinal));
            Assert.AreEqual(after, JsonMorph.ApplyPatch("{}", patch, false));
        }
    }
}
