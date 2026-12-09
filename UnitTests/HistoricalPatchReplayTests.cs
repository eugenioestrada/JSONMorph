using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

/// <summary>
/// Replays patches stored by earlier releases and requires byte-identical output.
/// Fixtures were generated with the c041499 (1.1.0) and fd3fb1b (1.3.0) generators, and the expected
/// outputs were produced by those releases' appliers. Indented expectations are stored with '\n' because
/// indented output has always used <see cref="Environment.NewLine"/>.
/// </summary>
/// <remarks>
/// <c>historical-patches.json</c> holds small randomized and hand-written legacy cases.
/// <c>historical-complex-patches.json</c> holds realistic nested documents (orders, configuration trees, CMS pages,
/// graphs, root arrays) with large structural changes and multi-patch sequences.
/// </remarks>
[TestClass]
public sealed class HistoricalPatchReplayTests
{
    private const string SimpleFixtureFile = "historical-patches.json";
    private const string ComplexFixtureFile = "historical-complex-patches.json";

    private static readonly Dictionary<string, Lazy<JsonArray>> FixtureFiles = new()
    {
        [SimpleFixtureFile] = new(() => LoadFile(SimpleFixtureFile)),
        [ComplexFixtureFile] = new(() => LoadFile(ComplexFixtureFile)),
    };

    public static IEnumerable<object[]> Fixtures()
    {
        foreach ((string file, Lazy<JsonArray> fixtures) in FixtureFiles)
        {
            foreach (JsonNode? fixture in fixtures.Value)
            {
                yield return new object[] { file, fixture!["name"]!.GetValue<string>() };
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(Fixtures))]
    public void HistoricalPatchesReplayByteForByte(string file, string name)
    {
        JsonObject fixture = Load(file, name);
        string baseJson = fixture["base"]!.GetValue<string>();
        string[] patches = fixture["patches"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray();
        string expected = fixture["expected"]!.GetValue<string>().Replace("\n", Environment.NewLine, StringComparison.Ordinal);
        string expectedCompact = fixture["expectedCompact"]!.GetValue<string>();

        string actual = patches.Length == 1
            ? JsonMorph.ApplyPatch(baseJson, patches[0])
            : JsonMorph.ApplyPatches(baseJson, patches);

        Assert.AreEqual(expected, actual);
        Assert.AreEqual(expected, JsonMorph.ApplyPatches(baseJson, patches, writeIndented: true));
        Assert.AreEqual(expectedCompact, JsonMorph.ApplyPatches(baseJson, patches, writeIndented: false));
    }

    [TestMethod]
    public void HistoricalPatchSequencesReplayPatchByPatch()
    {
        foreach (JsonNode? node in FixtureFiles[ComplexFixtureFile].Value.Where(f => f!["patches"]!.AsArray().Count > 1))
        {
            string current = node!["base"]!.GetValue<string>();
            foreach (JsonNode? patch in node["patches"]!.AsArray())
            {
                current = JsonMorph.ApplyPatch(current, patch!.GetValue<string>(), writeIndented: false);
            }

            Assert.AreEqual(node["expectedCompact"]!.GetValue<string>(), current, node["name"]!.GetValue<string>());
        }
    }

    [TestMethod]
    public void ComplexFixturesCoverHistoricalGeneratorOutput()
    {
        JsonArray fixtures = FixtureFiles[ComplexFixtureFile].Value;
        var operations = new HashSet<string>(StringComparer.Ordinal);
        bool forwardListDiff = false;
        foreach (JsonNode? fixture in fixtures)
        {
            foreach (JsonNode? patch in fixture!["patches"]!.AsArray())
            {
                foreach (JsonNode? operation in JsonNode.Parse(patch!.GetValue<string>())!.AsArray())
                {
                    string op = operation!["op"]!.GetValue<string>();
                    operations.Add(op);
                    forwardListDiff |= op == "ld" && operation["v"]!["m"]!.AsArray()
                        .Any(m => m!["f"]!.GetValue<int>() < m["t"]!.GetValue<int>());
                }
            }
        }

        CollectionAssert.IsSubsetOf(new[] { "rp", "a", "rm", "td", "mv", "ld" }, operations.ToArray());
        Assert.IsTrue(forwardListDiff, "Expected legacy list diffs with forward moves (f < t).");
        Assert.IsTrue(fixtures.Any(f => f!["generator"]!.GetValue<string>() == "c041499"));
        Assert.IsTrue(fixtures.Any(f => f!["generator"]!.GetValue<string>() == "fd3fb1b"));
        Assert.IsTrue(fixtures.Any(f => f!["generatorFormat"]!.GetValue<string>() == "compact"));
        Assert.IsTrue(fixtures.Any(f => f!["patches"]!.AsArray().Count > 2));
        Assert.IsTrue(fixtures.Any(f => !f!["reachesIntendedDocument"]!.GetValue<bool>()),
            "Legacy patches that never reached their intended document must still replay identically.");
    }

    private static JsonArray LoadFile(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)))!.AsArray();

    private static JsonObject Load(string file, string name) =>
        FixtureFiles[file].Value.Single(f => f!["name"]!.GetValue<string>() == name)!.AsObject();
}
