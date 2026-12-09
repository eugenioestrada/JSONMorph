using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

/// <summary>
/// Replays patches stored by earlier releases and requires byte-identical output.
/// Fixtures were generated with the c041499 (1.1.0) and fd3fb1b (1.3.0) generators, and the expected
/// outputs were produced by those releases' appliers. Indented expectations are stored with '\n' because
/// indented output has always used <see cref="Environment.NewLine"/>.
/// </summary>
[TestClass]
public sealed class HistoricalPatchReplayTests
{
    private static readonly Lazy<JsonArray> AllFixtures = new(() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "historical-patches.json")))!.AsArray());

    public static IEnumerable<object[]> Fixtures()
    {
        foreach (JsonNode? fixture in AllFixtures.Value)
        {
            yield return new object[] { fixture!["name"]!.GetValue<string>() };
        }
    }

    [TestMethod]
    [DynamicData(nameof(Fixtures))]
    public void HistoricalPatchesReplayByteForByte(string name)
    {
        JsonObject fixture = Load(name);
        string baseJson = fixture["base"]!.GetValue<string>();
        string[] patches = fixture["patches"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray();
        string expected = fixture["expected"]!.GetValue<string>().Replace("\n", Environment.NewLine, StringComparison.Ordinal);
        string expectedCompact = fixture["expectedCompact"]!.GetValue<string>();

        string actual = patches.Length == 1
            ? JsonMorph.ApplyPatch(baseJson, patches[0])
            : JsonMorph.ApplyPatches(baseJson, patches);

        Assert.AreEqual(expected, actual);
        Assert.AreEqual(expectedCompact, JsonMorph.ApplyPatches(baseJson, patches, writeIndented: false));
    }

    private static JsonObject Load(string name) =>
        AllFixtures.Value.Single(f => f!["name"]!.GetValue<string>() == name)!.AsObject();
}
