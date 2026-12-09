using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

const int Seed = 20261209;
const int Warmups = 2;
const int Iterations = 7;

if (args.Length is < 2 or > 4)
{
    Console.Error.WriteLine("Usage: PatchBenchmarks <baseline JSONMorph.dll> <candidate JSONMorph.dll> [historical fixture JSON or directory] [legacy JSONMorph.dll]");
    return 1;
}

string fixturePath = args.Length >= 3
    ? Path.GetFullPath(args[2])
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "UnitTests", "Fixtures"));
string[] fixturePaths = Directory.Exists(fixturePath)
    ? Directory.GetFiles(fixturePath, "historical-*.json").Order(StringComparer.Ordinal).ToArray()
    : File.Exists(fixturePath) ? [fixturePath] : [];
if (fixturePaths.Length == 0)
{
    Console.Error.WriteLine($"Historical fixture file not found: {fixturePath}");
    return 1;
}

using var baseline = new JsonMorphVersion("baseline", args[0]);
using var candidate = new JsonMorphVersion("candidate", args[1]);
JsonMorphVersion[] versions = [baseline, candidate];
EvaluationCase[] cases = CreateCases(Seed);
var measurements = new List<Measurement>();
var generatedPatches = new Dictionary<(string Version, string Case, bool Indented), string[]>();

for (int caseIndex = 0; caseIndex < cases.Length; caseIndex++)
foreach (bool indented in new[] { false, true })
foreach (JsonMorphVersion version in (caseIndex + (indented ? 1 : 0)) % 2 == 0
    ? versions
    : versions.Reverse())
{
    EvaluationCase evaluationCase = cases[caseIndex];
    string[]? patches = null;
    string? generationError = null;
    try
    {
        patches = GenerateSequence(version, evaluationCase, indented);
        generatedPatches.Add((version.Label, evaluationCase.Name, indented), patches);
    }
    catch (Exception exception)
    {
        generationError = Describe(exception);
    }

    bool? roundTrip = null;
    string? applyError = null;
    if (patches is not null)
    {
        try
        {
            string result = version.ApplyPatches(evaluationCase.Before, patches, indented);
            roundTrip = JsonNode.DeepEquals(JsonNode.Parse(evaluationCase.After), JsonNode.Parse(result));
            if (roundTrip == false)
                applyError = "Applied output differs from the intended document.";
        }
        catch (Exception exception)
        {
            applyError = Describe(exception);
        }
    }

    double? generateMedianMs = null;
    long? generateMedianAllocatedBytes = null;
    string? generateMeasureError = null;
    if (patches is not null)
    {
        try
        {
            (generateMedianMs, generateMedianAllocatedBytes) =
                Measure(() => GenerateSequence(version, evaluationCase, indented));
        }
        catch (Exception exception)
        {
            generateMeasureError = Describe(exception);
        }
    }

    double? applyMedianMs = null;
    long? applyMedianAllocatedBytes = null;
    string? applyMeasureError = null;
    if (patches is not null)
    {
        try
        {
            (applyMedianMs, applyMedianAllocatedBytes) =
                Measure(() => version.ApplyPatches(evaluationCase.Before, patches, indented));
        }
        catch (Exception exception)
        {
            applyMeasureError = Describe(exception);
        }
    }

    measurements.Add(new Measurement(
        version.Label,
        evaluationCase.Name,
        indented ? "indented" : "compact",
        patches?.Sum(patch => Encoding.UTF8.GetByteCount(patch)),
        Encoding.UTF8.GetByteCount(evaluationCase.After),
        patches?.Length,
        roundTrip,
        generateMedianMs,
        generateMedianAllocatedBytes,
        applyMedianMs,
        applyMedianAllocatedBytes,
        generationError,
        applyError,
        generateMeasureError,
        applyMeasureError));
}

var compatibility = new List<object>();
foreach (EvaluationCase evaluationCase in cases)
foreach (bool indented in new[] { false, true })
foreach (JsonMorphVersion producer in versions)
foreach (JsonMorphVersion reader in versions)
{
    string? error = null;
    bool compatible = false;
    if (generatedPatches.TryGetValue((producer.Label, evaluationCase.Name, indented), out string[]? patches))
    {
        try
        {
            string result = reader.ApplyPatches(evaluationCase.Before, patches, writeIndented: false);
            compatible = JsonNode.DeepEquals(JsonNode.Parse(evaluationCase.After), JsonNode.Parse(result));
            if (!compatible)
                error = "Reader output differs from the intended document.";
        }
        catch (Exception exception)
        {
            error = Describe(exception);
        }
    }
    else
    {
        error = "Producer did not generate a patch sequence.";
    }

    compatibility.Add(new
    {
        producer = producer.Label,
        reader = reader.Label,
        @case = evaluationCase.Name,
        format = indented ? "indented" : "compact",
        appliedToIntendedDocument = compatible,
        error
    });
}

var historical = new List<object>();
foreach (JsonMorphVersion reader in versions)
{
    foreach (string historicalFixturePath in fixturePaths)
    {
        JsonArray fixtures = JsonNode.Parse(File.ReadAllText(historicalFixturePath))!.AsArray();
        foreach (JsonObject fixture in fixtures.Cast<JsonObject>())
        {
            string name = fixture["name"]!.GetValue<string>();
            string baseJson = fixture["base"]!.GetValue<string>();
            string[] patches = fixture["patches"]!.AsArray().Select(patch => patch!.GetValue<string>()).ToArray();
            string expectedIndented = fixture["expected"]!.GetValue<string>()
                .Replace("\n", Environment.NewLine, StringComparison.Ordinal);
            string expectedCompact = fixture["expectedCompact"]!.GetValue<string>();
            bool indentedMatched = false;
            bool compactMatched = false;
            bool patchByPatchMatched = false;
            string? error = null;
            try
            {
                indentedMatched = reader.ApplyPatches(baseJson, patches, writeIndented: true) == expectedIndented;
                compactMatched = reader.ApplyPatches(baseJson, patches, writeIndented: false) == expectedCompact;
                string replayed = baseJson;
                foreach (string patch in patches)
                    replayed = reader.ApplyPatch(replayed, patch, writeIndented: false);
                patchByPatchMatched = replayed == expectedCompact;
            }
            catch (Exception exception)
            {
                error = Describe(exception);
            }

            historical.Add(new
            {
                reader = reader.Label,
                fixtureFile = Path.GetFileName(historicalFixturePath),
                name,
                reachesIntendedDocument = fixture["reachesIntendedDocument"]?.GetValue<bool>(),
                indentedMatched,
                compactMatched,
                patchByPatchMatched,
                error
            });
        }
    }
}

var legacyCompatibility = new List<object>();
var legacyHistorical = new List<object>();
if (args.Length == 4)
{
    using var legacy = new LegacyReader(args[3]);
    foreach (EvaluationCase evaluationCase in cases)
    foreach (bool indented in new[] { false, true })
    {
        string? error = null;
        bool compatible = false;
        bool containsCopy = false;
        if (generatedPatches.TryGetValue((candidate.Label, evaluationCase.Name, indented), out string[]? patches))
        {
            containsCopy = patches.Any(patch => JsonNode.Parse(patch)!.AsArray()
                .Any(op => op!["op"]!.GetValue<string>() == "cp"));
            try
            {
                string result = legacy.ApplyPatches(evaluationCase.Before, patches);
                compatible = JsonNode.DeepEquals(JsonNode.Parse(evaluationCase.After), JsonNode.Parse(result));
                if (!compatible)
                    error = "Reader output differs from the intended document.";
            }
            catch (Exception exception)
            {
                error = Describe(exception);
            }
        }
        else
            error = "Producer did not generate a patch sequence.";

        legacyCompatibility.Add(new { @case = evaluationCase.Name, format = indented ? "indented" : "compact",
            containsCopy, appliedToIntendedDocument = compatible, error });
    }

    foreach (string historicalFixturePath in fixturePaths)
    {
        JsonArray fixtures = JsonNode.Parse(File.ReadAllText(historicalFixturePath))!.AsArray();
        foreach (JsonObject fixture in fixtures.Cast<JsonObject>())
        {
            string name = fixture["name"]!.GetValue<string>();
            string current = fixture["base"]!.GetValue<string>();
            string[] patches = fixture["patches"]!.AsArray().Select(patch => patch!.GetValue<string>()).ToArray();
            string expected = fixture["expected"]!.GetValue<string>()
                .Replace("\n", Environment.NewLine, StringComparison.Ordinal);
            string? error = null;
            bool matched = false;
            try
            {
                foreach (string patch in patches)
                    current = legacy.ApplyPatches(current, [patch]);
                matched = current == expected;
                if (!matched)
                    error = "Reader output differs from the historical expected document.";
            }
            catch (Exception exception)
            {
                error = Describe(exception);
            }

            legacyHistorical.Add(new
            {
                reader = "legacy",
                fixtureFile = Path.GetFileName(historicalFixturePath),
                name,
                matched,
                error
            });
        }
    }
}

var summary = new List<object>();
foreach (string format in new[] { "compact", "indented" })
{
    Measurement[] baselineRows = measurements.Where(row => row.Version == baseline.Label && row.Format == format).ToArray();
    Measurement[] candidateRows = measurements.Where(row => row.Version == candidate.Label && row.Format == format).ToArray();
    summary.Add(Summarize(baseline.Label, format, baselineRows));
    summary.Add(Summarize(candidate.Label, format, candidateRows));

    var baselineSizes = baselineRows.Where(row => row.PatchBytes.HasValue)
        .ToDictionary(row => row.Case, row => row.PatchBytes!.Value, StringComparer.Ordinal);
    var candidateSizes = candidateRows.Where(row => row.PatchBytes.HasValue)
        .Where(row => baselineSizes.ContainsKey(row.Case)).ToArray();
    summary.Add(new
    {
        comparison = $"{candidate.Label} vs {baseline.Label}",
        format,
        comparableCases = candidateSizes.Length,
        sizeRegressions = candidateSizes.Count(row => row.PatchBytes!.Value > baselineSizes[row.Case]),
        sizeImprovements = candidateSizes.Count(row => row.PatchBytes!.Value < baselineSizes[row.Case]),
        unchangedSizes = candidateSizes.Count(row => row.PatchBytes!.Value == baselineSizes[row.Case])
    });
}

var report = new
{
    seed = Seed,
    runtime = Environment.Version.ToString(),
    framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
    operatingSystem = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
    baselineAssembly = baseline.AssemblyPath,
    candidateAssembly = candidate.AssemblyPath,
    iterations = Iterations,
    warmups = Warmups,
    memoryMethod = "GC.GetAllocatedBytesForCurrentThread; per-operation managed allocations, not peak memory",
    documentReference = "UTF-8 byte length of the final full JSON document",
    historicalFixtureFiles = fixturePaths.Select(Path.GetFileName).ToArray(),
    measurements,
    summary,
    compatibility,
    legacyCompatibility,
    legacyHistorical,
    historical
};
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

bool syntheticFailure = measurements.Any(row => row.GenerationError is not null
    || row.ApplyError is not null
    || row.GenerateMeasureError is not null
    || row.ApplyMeasureError is not null
    || row.RoundTrip != true);
bool historicalFailure = historical.Any(result =>
{
    JsonElement item = JsonSerializer.SerializeToElement(result);
    return item.GetProperty("error").ValueKind != JsonValueKind.Null
        || !item.GetProperty("indentedMatched").GetBoolean()
        || !item.GetProperty("compactMatched").GetBoolean()
        || !item.GetProperty("patchByPatchMatched").GetBoolean();
});
bool legacyHistoricalFailure = legacyHistorical.Any(result =>
{
    JsonElement item = JsonSerializer.SerializeToElement(result);
    return item.GetProperty("error").ValueKind != JsonValueKind.Null
        || !item.GetProperty("matched").GetBoolean();
});
return syntheticFailure || historicalFailure || legacyHistoricalFailure ? 1 : 0;

static string[] GenerateSequence(JsonMorphVersion version, EvaluationCase evaluationCase, bool indented)
{
    string[] patches = new string[evaluationCase.Documents.Length - 1];
    for (int i = 0; i < patches.Length; i++)
        patches[i] = version.GeneratePatch(evaluationCase.Documents[i], evaluationCase.Documents[i + 1], indented);
    return patches;
}

static (double MedianMilliseconds, long MedianAllocatedBytes) Measure(Action action)
{
    for (int i = 0; i < Warmups; i++)
        action();

    var times = new double[Iterations];
    var allocations = new long[Iterations];
    for (int i = 0; i < Iterations; i++)
    {
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        action();
        times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocations[i] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }
    Array.Sort(times);
    Array.Sort(allocations);
    return (times[Iterations / 2], allocations[Iterations / 2]);
}

static object Summarize(string version, string format, Measurement[] rows)
{
    Measurement[] successful = rows.Where(row => row.PatchBytes.HasValue).ToArray();
    long totalPatchBytes = successful.Sum(row => row.PatchBytes!.Value);
    long totalDocumentBytes = successful.Sum(row => row.DocumentBytes);
    long[] caseSizes = successful.Select(row => (long)row.PatchBytes!.Value).Order().ToArray();
    return new
    {
        version,
        format,
        generatedCases = successful.Length,
        roundTripsPassed = successful.Count(row => row.RoundTrip == true),
        totalPatchBytes,
        totalFinalDocumentBytes = totalDocumentBytes,
        totalSavingsPercent = totalDocumentBytes == 0 ? (double?)null : 100d * (1d - (double)totalPatchBytes / totalDocumentBytes),
        medianPatchBytes = caseSizes.Length == 0
            ? (double?)null
            : caseSizes.Length % 2 == 0
                ? (caseSizes[caseSizes.Length / 2 - 1] + caseSizes[caseSizes.Length / 2]) / 2d
                : caseSizes[caseSizes.Length / 2],
        generationFailures = rows.Count(row => row.GenerationError is not null),
        roundTripFailures = rows.Count(row => row.RoundTrip == false)
    };
}

static string Describe(Exception exception)
{
    Exception actual = exception is TargetInvocationException invocation
        && invocation.InnerException is Exception inner
        ? inner
        : exception;
    return $"{actual.GetType().Name}: {actual.Message}";
}

static EvaluationCase[] CreateCases(int seed)
{
    var random = new Random(seed);
    string wideBefore = JsonSerializer.Serialize(Enumerable.Range(0, 96)
        .ToDictionary(index => $"field-{index:D3}", index => $"value-{random.Next(10_000):D4}"));
    var wideAfterObject = JsonNode.Parse(wideBefore)!.AsObject();
    wideAfterObject["field-047"] = "changed";

    string[] repeatedValues = Enumerable.Range(0, 24)
        .Select(index => index % 5 == 0 ? "duplicate-value" : $"item-{index:D2}-{random.Next(10_000):D4}")
        .ToArray();
    string arrayBefore = JsonSerializer.Serialize(new { items = repeatedValues });
    string arrayAfter = JsonSerializer.Serialize(new
    {
        items = repeatedValues.Skip(8).Take(8).Concat(new[] { "inserted-α", repeatedValues[3] })
            .Concat(repeatedValues.Take(8)).ToArray()
    });

    string deepBefore = """{"root":{"branch":{"section":{"leaf":{"value":1,"keep":"same"}}}}}""";
    string deepAfter = """{"root":{"branch":{"section":{"leaf":{"value":2,"keep":"same"}}}}}""";
    string unicodeBefore = """{"title":"café 😀","path":"a/b~c","text":"mañana"}""";
    string unicodeAfter = """{"title":"😀 café","path":"a/b~c","text":"mañana — 日本語"}""";
    string sparseBefore = """{"users":[{"id":1,"name":"Ada","roles":["admin","editor"]},{"id":2,"name":"Lin","roles":["reader"]}],"active":true}""";
    string sparseAfter = """{"users":[{"id":1,"name":"Ada","roles":["admin","editor"]},{"id":2,"name":"Lin Q.","roles":["reader","reviewer"]}],"active":true}""";

    string sequenceStart = """{"account":{"name":"A","flags":[]},"events":["same","same","old"]}""";
    string sequenceMiddle = """{"account":{"name":"A.","flags":["beta"]},"events":["same","old","same"]}""";
    string sequenceEnd = """{"account":{"name":"A.","flags":["beta","ready"]},"events":["same","new","old","same"]}""";

    string large = string.Concat(Enumerable.Range(0, 256).Select(i => $"segment-{i:D4}-"));
    string repeatedBefore = JsonSerializer.Serialize(new { source = large, other = 1 });
    string repeatedAfter = JsonSerializer.Serialize(new { source = large, other = 2, copy = large, second = large });
    string renamePayload = new string('x', 4096);
    string modifiedRenameObjectBefore = JsonSerializer.Serialize(new
    {
        oldName = new { id = 1, payload = renamePayload, stable = true }
    });
    string modifiedRenameObjectAfter = JsonSerializer.Serialize(new
    {
        newName = new { id = 2, payload = renamePayload, stable = true, added = "yes" }
    });
    string[] modifiedRenameArray = Enumerable.Range(0, 12)
        .Select(index => $"{index:D2}-{renamePayload}").ToArray();
    string[] modifiedRenameArrayAfter = modifiedRenameArray.ToArray();
    modifiedRenameArrayAfter[7] = "changed-" + renamePayload;
    string modifiedRenameStringBefore = JsonSerializer.Serialize(new { oldName = renamePayload });
    string modifiedRenameStringAfter = JsonSerializer.Serialize(new
    {
        newName = renamePayload[..2048] + "changed" + renamePayload[2055..]
    });
    string crossMoveValue = JsonSerializer.Serialize(new
    {
        payload = new string('m', 2048),
        metadata = new { version = 3, tags = new[] { "stable", "large" } }
    });
    string crossMoveBefore = $$$"""{"left":{"moved":{{{crossMoveValue}}},"keep":1},"right":{"keep":2}}""";
    string crossMoveAfter = $$$"""{"left":{"keep":1},"right":{"keep":2,"moved":{{{crossMoveValue}}}}}""";
    string crossArrayValue = JsonSerializer.Serialize(Enumerable.Range(0, 80)
        .Select(index => $"array-item-{index:D3}-{new string('a', 24)}").ToArray());
    JsonObject crossArrayBeforeNode = new()
    {
        ["left"] = new JsonObject { ["payload"] = JsonNode.Parse(crossArrayValue), ["keep"] = new string('k', 512) },
        ["right"] = new JsonObject { ["keep"] = true }
    };
    JsonObject crossArrayAfterNode = crossArrayBeforeNode.DeepClone().AsObject();
    crossArrayAfterNode["left"]!.AsObject().Remove("payload");
    crossArrayAfterNode["right"]!["payload"] = JsonNode.Parse(crossArrayValue);
    string crossArrayBefore = crossArrayBeforeNode.ToJsonString();
    string crossArrayAfter = crossArrayAfterNode.ToJsonString();
    string escapedBefore = JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["a/~source"] = new { text = large, values = new object?[] { null, 2, "x" } },
        ["items"] = new object[] { 1, 2 }
    });
    var escapedAfter = JsonNode.Parse(escapedBefore)!.AsObject();
    escapedAfter["items"]!.AsArray().Insert(0, escapedAfter["a/~source"]!.DeepClone());
    string changedSourceBefore = JsonSerializer.Serialize(new { source = large, earlier = 0 });
    string changedSourceAfter = JsonSerializer.Serialize(new { source = "changed", earlier = 1, copy = large });
    string nestedBefore = JsonSerializer.Serialize(new { container = new { branch = new { source = large, other = 0 } }, keep = true });
    string nestedAfter = JsonSerializer.Serialize(new { container = new { branch = new { source = large, other = 1 } }, keep = true, copy = large, second = large });
    string nestedArrayBefore = JsonSerializer.Serialize(new { container = new { items = new[] { large, "small" } }, keep = true });
    string nestedArrayAfter = JsonSerializer.Serialize(new { container = new { items = new[] { large, "small" } }, keep = true, copy = large });
    string nestedObjectBefore = JsonSerializer.Serialize(new { container = new Dictionary<string, object?> { ["a/~"] = new { text = large, nil = (string?)null, items = new[] { 1, 2 } } }, keep = true });
    var nestedObjectAfter = JsonNode.Parse(nestedObjectBefore)!.AsObject();
    nestedObjectAfter["copy"] = nestedObjectAfter["container"]!["a/~"]!.DeepClone();
    string shiftedArrayAfter = JsonSerializer.Serialize(new { container = new { items = new[] { "new", large, "small" } }, keep = true, copy = large });
    string nestedUniqueBefore = JsonSerializer.Serialize(new { container = Enumerable.Range(0, 100).ToDictionary(i => $"key-{i}", i => large + i), keep = true });
    string nestedUniqueAfter = JsonSerializer.Serialize(new { container = Enumerable.Range(0, 100).ToDictionary(i => $"key-{i}", i => large + i), keep = true, copy = large + "unmatched" });
    string nestedBoundedBefore = JsonSerializer.Serialize(new { container = Enumerable.Range(0, 12).ToDictionary(i => $"key-{i}", i => large + i), keep = true });
    string nestedBoundedAfter = JsonSerializer.Serialize(new { container = Enumerable.Range(0, 12).ToDictionary(i => $"key-{i}", i => large + i), keep = true, copy = large + "unmatched" });
    string uniqueBefore = JsonSerializer.Serialize(Enumerable.Range(0, 48)
        .ToDictionary(i => $"source-{i:D2}", i => large + i));
    var uniqueAfter = JsonNode.Parse(uniqueBefore)!.AsObject();
    for (int i = 0; i < 16; i++)
        uniqueAfter[$"new-{i:D2}"] = large + "unique" + i;
    string boundedBefore = JsonSerializer.Serialize(Enumerable.Range(0, 12)
        .ToDictionary(i => $"source-{i:D2}", i => large + i));
    var boundedAfter = JsonNode.Parse(boundedBefore)!.AsObject();
    for (int i = 0; i < 8; i++)
        boundedAfter[$"new-{i:D2}"] = large + "unique" + i;
    string middle = string.Concat(Enumerable.Range(0, 256).Select(i => $"segment-{i:D3}-😀-\\-\";"));
    string textBefore = "prefix-A-" + middle + "-suffix-B";
    string textAfter = "prefix-CHANGED-" + middle + "-suffix-UPDATED";
    string[] regions = Enumerable.Range(0, 3)
        .Select(region => string.Concat(Enumerable.Range(0, 120).Select(i => $"r{region}-{i:D3}-😀-\\-\";"))).ToArray();
    string multiBefore = "old-😀" + regions[0] + "remove-this" + regions[1] + "old-middle" + regions[2] + "old-end";
    string multiAfter = "new-😁-long" + regions[0] + "" + regions[1] + "new" + regions[2] + "new-end";
    string repetitiveMultiBefore = "A" + new string('x', 500) + "B" + new string('x', 500) + "C" + new string('x', 500) + "D";
    string repetitiveMultiAfter = "E" + new string('x', 500) + "F" + new string('x', 500) + "G" + new string('x', 500) + "H";
    string shortRegionsBefore = "A" + new string('x', 130) + "B" + new string('y', 130) + "C" + new string('z', 130) + "D";
    string shortRegionsAfter = "E" + new string('x', 130) + "F" + new string('y', 130) + "G" + new string('z', 130) + "H";
    string manySeparatedBefore = JsonSerializer.Serialize(Enumerable.Range(0, 20)
        .ToDictionary(i => $"field-{i:D2}", i => $"A{i}" + middle + $"B{i}"));
    string manySeparatedAfter = JsonSerializer.Serialize(Enumerable.Range(0, 20)
        .ToDictionary(i => $"field-{i:D2}", i => $"C{i}" + middle + $"D{i}"));
    string adversarialBefore = "A" + new string('x', 16000) + "B";
    string adversarialAfter = "C" + new string('x', 16000) + "D";
    string unrelatedBefore = new string('a', 16000);
    string unrelatedAfter = new string('b', 16000);
    string shortCommonBefore = new string('a', 8000) + new string('x', 64) + new string('c', 8000);
    string shortCommonAfter = new string('b', 8000) + new string('x', 64) + new string('d', 8000);
    string manySmallBefore = JsonSerializer.Serialize(Enumerable.Range(0, 100).Select(i => $"before-{i}").ToArray());
    string manySmallAfter = JsonSerializer.Serialize(Enumerable.Range(0, 100).Select(i => $"after-{i}").ToArray());
    string[] alignmentValues = Enumerable.Range(0, 28)
        .Select(index => $"item-{index:D2}-{new string((char)('a' + index % 26), 80)}").ToArray();
    string[] dispersed = alignmentValues.Take(4).Concat(["insert-one"]).Concat(alignmentValues.Skip(4).Take(9))
        .Concat(["insert-two"]).Concat(alignmentValues.Skip(13)).ToArray();
    string[] mixed = alignmentValues.Take(4).Concat(["new-value"]).Concat(alignmentValues.Skip(6).Take(8))
        .Concat(["another-value"]).Concat(alignmentValues.Skip(14)).ToArray();
    string[] adversarial = Enumerable.Range(0, 32).Select(index => $"unmatched-{index:D2}").ToArray();
    string[] oversized = Enumerable.Range(0, 80).Select(index => $"large-{index:D2}-{new string('x', 40)}").ToArray();
    string[] reorder = Enumerable.Range(0, 40).Select(i => $"item-{i:D3}-" + new string('x', 64)).ToArray();
    string[] duplicates = reorder.Take(12).Select((value, i) => i % 3 == 0 ? reorder[0] : value).ToArray();
    string[] boundary = Enumerable.Range(0, 257).Select(i => $"item-{i:D3}-" + new string('x', 64)).ToArray();
    string[] anchors = Enumerable.Range(0, 160).Select(i => $"anchor-{i:D3}-" + new string('q', 80)).ToArray();
    string[] anchorInsert = anchors.Take(10).Concat(["insert-one"]).Concat(anchors.Skip(10).Take(100))
        .Concat(["insert-two"]).Concat(anchors.Skip(110)).ToArray();
    string[] anchorMixed = anchors.Take(10).Concat(["insert-one"]).Concat(anchors.Skip(10).Take(80))
        .Concat(anchors.Skip(91).Take(19)).Concat(["insert-two"]).Concat(anchors.Skip(110)).ToArray();
    string[] anchorDuplicates = anchors.Select((x, i) => i % 4 == 0 ? "duplicate" : x).ToArray();
    string[] anchorDuplicateEdits = anchorDuplicates.Take(10).Concat(["insert-one"])
        .Concat(anchorDuplicates.Skip(10).Take(100)).Concat(["insert-two"]).Concat(anchorDuplicates.Skip(110)).ToArray();
    string[] anchorUnmatched = Enumerable.Range(0, 160).Select(i => $"unmatched-{i:D3}-" + new string('z', 80)).ToArray();
    string[] anchorOverLimit = Enumerable.Range(0, 600).Select(i => $"over-{i:D3}-" + new string('z', 80)).ToArray();
    string[] anchorAllDuplicates = Enumerable.Repeat("duplicate", 160).ToArray();
    string[] anchorBoundary = Enumerable.Range(0, 520).Select(i => $"boundary-{i:D3}-" + new string('b', 60)).ToArray();
    string[] anchorLargeValues = Enumerable.Range(0, 50).Select(i => $"large-{i:D2}-" + new string('L', 6000)).ToArray();
    static IEnumerable<string> Dispersed(IEnumerable<string> source, int secondIndex)
    {
        string[] values = source.ToArray();
        return values.Take(1).Concat(["new"]).Concat(values.Skip(1).Take(secondIndex - 1))
            .Concat(["new2"]).Concat(values.Skip(secondIndex));
    }
    static string Wrap(IEnumerable<string> items) => JsonSerializer.Serialize(new { items });

    static (string Before, string After) ReorderAndEditRecords(
        int count, int rotation, int editEvery, int duplicateGroups = 0, bool removeAnchors = false)
    {
        JsonObject[] original = Enumerable.Range(0, count).Select(index =>
        {
            int label = duplicateGroups == 0 ? index : index % duplicateGroups;
            return new JsonObject
            {
                ["label"] = removeAnchors ? "shared" : $"record-{label:D3}",
                ["details"] = removeAnchors
                    ? new string('x', 160)
                    : $"details-{label:D3}-" + new string((char)('a' + label % 26), 160),
                ["revision"] = 0,
                ["enabled"] = true
            };
        }).ToArray();
        JsonObject[] modified = Enumerable.Range(0, count)
            .Select(index => (JsonObject)original[(index + rotation) % count].DeepClone())
            .ToArray();
        for (int index = 0; index < count; index += editEvery)
        {
            modified[index]["revision"] = 1;
            if (removeAnchors)
            {
                modified[index]["details"] = new string((char)('A' + index % 26), 160);
                modified[index]["enabled"] = false;
            }
        }

        return (JsonSerializer.Serialize(new { items = original }), JsonSerializer.Serialize(new { items = modified }));
    }

    (string Before, string After) reorderedEditedBlock = ReorderAndEditRecords(32, 8, 1);
    (string Before, string After) reorderedEditedSmall = ReorderAndEditRecords(12, 3, 1);
    (string Before, string After) reorderedEditedDuplicates = ReorderAndEditRecords(24, 5, 2, duplicateGroups: 6);
    (string Before, string After) reorderedEditedAmbiguous = ReorderAndEditRecords(24, 6, 1, removeAnchors: true);
    (string Before, string After) reorderedEditedOverLimit = ReorderAndEditRecords(257, 16, 1);
    object?[] interior = Enumerable.Range(0, 24)
        .Select(i => i == 5 ? null : (object?)new { id = i, data = new string((char)('a' + i % 20), 120) }).ToArray();
    object?[] interiorBefore = Enumerable.Range(0, 5).Select(i => (object?)$"old-{i}")
        .Concat(interior).Concat(Enumerable.Range(0, 5).Select(i => (object?)$"old-end-{i}")).ToArray();
    object?[] interiorAfter = Enumerable.Range(0, 6).Select(i => (object?)$"new-{i}")
        .Concat(interior).Concat(Enumerable.Range(0, 6).Select(i => (object?)$"new-end-{i}")).ToArray();
    string h1Value = new('x', 2048);

    return
    [
        new("h2-interior-root", [JsonSerializer.Serialize(interiorBefore), JsonSerializer.Serialize(interiorAfter)]),
        new("h2-h1-copy", [
            JsonSerializer.Serialize(new { source = (object)h1Value, items = interiorBefore.Skip(2).SkipLast(2).ToArray(), destination = (object)0 }),
            JsonSerializer.Serialize(new { source = (object)false, items = interiorAfter.Skip(2).SkipLast(3).ToArray(), destination = (object)h1Value })]),
        new("text-separated-escaped-utf16", [JsonSerializer.Serialize(textBefore), JsonSerializer.Serialize(textAfter)]),
        new("text-four-edits-escaped-utf16", [JsonSerializer.Serialize(multiBefore), JsonSerializer.Serialize(multiAfter)]),
        new("text-four-edits-reverse", [JsonSerializer.Serialize(multiAfter), JsonSerializer.Serialize(multiBefore)]),
        new("text-four-edits-repetitive", [JsonSerializer.Serialize(repetitiveMultiBefore), JsonSerializer.Serialize(repetitiveMultiAfter)]),
        new("text-four-edits-short-regions", [JsonSerializer.Serialize(shortRegionsBefore), JsonSerializer.Serialize(shortRegionsAfter)]),
        new("text-many-separated-two-edits", [manySeparatedBefore, manySeparatedAfter]),
        new("text-repeated-16000", [JsonSerializer.Serialize(adversarialBefore), JsonSerializer.Serialize(adversarialAfter)]),
        new("text-unrelated-16000", [JsonSerializer.Serialize(unrelatedBefore), JsonSerializer.Serialize(unrelatedAfter)]),
        new("text-short-common-16064", [JsonSerializer.Serialize(shortCommonBefore), JsonSerializer.Serialize(shortCommonAfter)]),
        new("text-over-limit-20000", [JsonSerializer.Serialize("A" + new string('x', 20000) + "B"), JsonSerializer.Serialize("C" + new string('x', 20000) + "D")]),
        new("text-many-small", [manySmallBefore, manySmallAfter]),
        new("small-nested", ["""{"a":{"b":0},"keep":true}""", """{"a":{"b":1},"keep":true}"""]),
        new("wide-sparse-96", [wideBefore, wideAfterObject.ToJsonString()]),
        new("deep-nested", [deepBefore, deepAfter]),
        new("array-move-insert-duplicates", [arrayBefore, arrayAfter]),
        new("unicode-and-escaped-paths", [unicodeBefore, unicodeAfter]),
        new("sparse-nested-edits", [sparseBefore, sparseAfter]),
        new("patch-sequence", [sequenceStart, sequenceMiddle, sequenceEnd]),
        new("copy-large-repeated", [repeatedBefore, repeatedAfter]),
        new("copy-escaped-object-array", [escapedBefore, escapedAfter.ToJsonString()]),
        new("copy-source-modified-before-add", [changedSourceBefore, changedSourceAfter]),
        new("h1-overwrite-existing", [
            JsonSerializer.Serialize(new { source = large, destination = 0 }),
            JsonSerializer.Serialize(new { source = false, destination = (object)large })]),
        new("h1-array-replacement", [
            JsonSerializer.Serialize(new { source = large, items = new object[] { 0, large + "keep" } }),
            JsonSerializer.Serialize(new { source = false, items = new object[] { large, large + "keep" } })]),
        new("h1-cycle", [
            JsonSerializer.Serialize(new { a = large, b = new string('b', 4096) }),
            JsonSerializer.Serialize(new { a = new string('b', 4096), b = large })]),
        new("h1-shifted-array-barrier", [
            JsonSerializer.Serialize(new { items = new[] { large, "tail" }, copy = 0 }),
            JsonSerializer.Serialize(new { items = new[] { "new", large, "tail" }, copy = (object)large })]),
        new("copy-adversarial-unique", [uniqueBefore, uniqueAfter.ToJsonString()]),
        new("copy-adversarial-bounded", [boundedBefore, boundedAfter.ToJsonString()]),
        new("copy-small", ["""{"source":"abc"}""", """{"source":"abc","copy":"abc"}"""]),
        new("cross-object-move-large-object", [crossMoveBefore, crossMoveAfter]),
        new("cross-object-move-large-array-subtree", [crossArrayBefore, crossArrayAfter]),
        new("cross-object-move-small", ["""{"left":{"old":1},"right":{}}""", """{"left":{},"right":{"new":1}}"""]),
        new("cross-object-move-duplicate-values", [
            """{"left":{"old-a":{"value":"same"},"old-b":{"value":"same"}},"right":{}}""",
            """{"left":{},"right":{"new-a":{"value":"same"},"new-b":{"value":"same"}}}"""]),
        new("cross-object-move-array-element", [
            """{"left":{"items":[{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}]},"right":{}}""",
            """{"left":{"items":[]},"right":{"moved":{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}}}"""]),
        new("cross-object-move-existing-destination", [
            """{"left":{"old":{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}},"right":{"new":{"keep":true}}}""",
            """{"left":{},"right":{"new":{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}}}"""]),
        new("nested-copy-sibling-edit", [nestedBefore, nestedAfter]),
        new("nested-copy-array-source", [nestedArrayBefore, nestedArrayAfter]),
        new("nested-copy-escaped-object-null", [nestedObjectBefore, nestedObjectAfter.ToJsonString()]),
        new("nested-copy-shifted-array", [nestedArrayBefore, shiftedArrayAfter]),
        new("nested-copy-unique-wide", [nestedUniqueBefore, nestedUniqueAfter]),
        new("nested-copy-unique-bounded", [nestedBoundedBefore, nestedBoundedAfter]),
        new("nested-copy-changed-source", [nestedBefore, JsonSerializer.Serialize(new { container = new { branch = new { source = "changed", other = 1 } }, keep = true, copy = large })]),
        new("new-copy-properties", ["{}", JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["new/~source"] = large, ["second"] = large, ["third"] = large
        })]),
        new("new-copy-object", ["{}", JsonSerializer.Serialize(new
        {
            first = new { text = large, items = new[] { 1, 2 } },
            second = new { text = large, items = new[] { 1, 2 } }
        })]),
        new("new-copy-small", ["{}", """{"first":"small","second":"small"}"""]),
        new("new-copy-unique", ["{}", JsonSerializer.Serialize(Enumerable.Range(0, 12)
            .ToDictionary(i => $"new-{i}", i => large + i))]),
        new("new-copy-over-operation-limit", ["{}", JsonSerializer.Serialize(Enumerable.Range(0, 18)
            .ToDictionary(i => $"new-{i}", i => large))]),
        new("new-copy-array-insertions", [
            JsonSerializer.Serialize(new { items = Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}") }),
            JsonSerializer.Serialize(new { items = new[] { large, large }.Concat(Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}")) })]),
        new("new-copy-source-then-array", [
            JsonSerializer.Serialize(new { items = Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}") }),
            JsonSerializer.Serialize(new Dictionary<string, object> { ["new/~source"] = large,
                ["items"] = new[] { large, large }.Concat(Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}")) })]),
        new("new-copy-unique-bounded", ["{}", JsonSerializer.Serialize(Enumerable.Range(0, 8)
            .ToDictionary(i => $"new-{i}", i => large + i))]),
        new("rename-large", [JsonSerializer.Serialize(new { oldName = new string('x', 4096), keep = true }),
            JsonSerializer.Serialize(new { newName = new string('x', 4096), keep = true })]),
        new("rename-small", ["""{"old":1,"keep":true}""", """{"new":1,"keep":true}"""]),
        new("rename-modified-object", [modifiedRenameObjectBefore, modifiedRenameObjectAfter]),
        new("rename-modified-array", [
            JsonSerializer.Serialize(new { oldName = modifiedRenameArray }),
            JsonSerializer.Serialize(new { newName = modifiedRenameArrayAfter })]),
        new("rename-modified-string", [modifiedRenameStringBefore, modifiedRenameStringAfter]),
        new("rename-modified-ambiguous", [
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["old-a"] = new { id = 1, payload = renamePayload },
                ["old-b"] = new { id = 2, payload = renamePayload }
            }),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["new-a"] = new { id = 3, payload = renamePayload },
                ["new-b"] = new { id = 4, payload = renamePayload }
            })]),
        new("rename-modified-unrelated", [
            JsonSerializer.Serialize(new { oldName = new string('a', 2048) }),
            JsonSerializer.Serialize(new { newName = new string('b', 2048) })]),
        new("rename-modified-existing-destination", [
            JsonSerializer.Serialize(new { oldName = new { id = 1, payload = renamePayload }, destination = new { id = 9 } }),
            JsonSerializer.Serialize(new { destination = new { id = 2, payload = renamePayload } })]),
        new("rename-nested-escaped-duplicates", [
            JsonSerializer.Serialize(new { box = new Dictionary<string, object?> { ["old/~"] = new string('y', 512), ["duplicate"] = new string('y', 512), ["nil"] = null, [""] = "keep" }, keep = true }),
            JsonSerializer.Serialize(new { box = new Dictionary<string, object?> { ["new/~"] = new string('y', 512), ["duplicate"] = new string('y', 512), ["nil"] = null, [""] = "keep" }, keep = true })]),
        new("rename-existing-destination", ["""{"old":[1,2],"destination":[3],"keep":true}""",
            """{"destination":[1,2],"keep":true}"""]),
        new("rename-null", ["""{"old":null,"keep":true}""", """{"new":null,"keep":true}"""]),
        new("rename-empty-name", ["""{"":"value","keep":true}""", """{"new":"value","keep":true}"""]),
        new("rename-many-unmatched", [
            JsonSerializer.Serialize(Enumerable.Range(0, 32).ToDictionary(i => $"old-{i}", i => new string((char)('a' + i % 26), 200) + i)),
            JsonSerializer.Serialize(Enumerable.Range(0, 32).ToDictionary(i => $"new-{i}", i => new string((char)('A' + i % 26), 200) + i))]),
        new("rename-many-unmatched-objects", [
            JsonSerializer.Serialize(Enumerable.Range(0, 32).ToDictionary(i => $"old-{i}", i => new { value = new string('x', 200) + i })),
            JsonSerializer.Serialize(Enumerable.Range(0, 32).ToDictionary(i => $"new-{i}", i => new { value = new string('x', 200) + (i + 32) }))]),
        new("whole-document-replacement", ["""{"before":[1,2,3]}""", """["entirely","different",{"shape":true}]"""]),
        new("array-dispersed-insert", [JsonSerializer.Serialize(alignmentValues), JsonSerializer.Serialize(dispersed)]),
        new("array-dispersed-remove", [JsonSerializer.Serialize(dispersed), JsonSerializer.Serialize(alignmentValues)]),
        new("array-mixed-edits", [JsonSerializer.Serialize(alignmentValues), JsonSerializer.Serialize(mixed)]),
        new("array-adversarial-unmatched", [JsonSerializer.Serialize(alignmentValues), JsonSerializer.Serialize(adversarial)]),
        new("array-above-alignment-limit", [JsonSerializer.Serialize(oversized), JsonSerializer.Serialize(oversized.Reverse())]),
        new("anchor-dispersed-insert-160", [Wrap(anchors), Wrap(anchorInsert)]),
        new("anchor-dispersed-remove-160", [Wrap(anchorInsert), Wrap(anchors)]),
        new("anchor-mixed-160", [Wrap(anchors), Wrap(anchorMixed)]),
        new("anchor-duplicates-160", [Wrap(anchorDuplicates), Wrap(anchorDuplicateEdits)]),
        new("anchor-unmatched-160", [Wrap(anchors), Wrap(anchorUnmatched)]),
        new("anchor-reverse-160", [Wrap(anchors), Wrap(anchors.Reverse())]),
        new("anchor-all-duplicates-160", [Wrap(anchorAllDuplicates), Wrap(anchorAllDuplicates.Take(10).Concat(["new"]).Concat(anchorAllDuplicates.Skip(10).Take(100)).Concat(["new2"]).Concat(anchorAllDuplicates.Skip(110)))]),
        new("anchor-region-512", [Wrap(anchorBoundary.Take(512)), Wrap(Dispersed(anchorBoundary.Take(512), 511))]),
        new("anchor-region-514", [Wrap(anchorBoundary.Take(514)), Wrap(Dispersed(anchorBoundary.Take(514), 513))]),
        new("anchor-fingerprint-budget", [Wrap(anchorLargeValues), Wrap(Dispersed(anchorLargeValues, 49))]),
        new("anchor-over-limit-600", [Wrap(anchorOverLimit), Wrap(anchorOverLimit.Take(10).Concat(["new"]).Concat(anchorOverLimit.Skip(10).Take(500)).Concat(["new2"]).Concat(anchorOverLimit.Skip(510)))]),
        new("array-small-duplicates-null", ["""[null,"same","same","old",null]""", """["same",null,"new","same",null]"""]),
        new("reorder-forward-block", [Wrap(reorder), Wrap(reorder.Skip(4).Concat(reorder.Take(4)))]),
        new("reorder-backward-block", [Wrap(reorder), Wrap(reorder.TakeLast(4).Concat(reorder.SkipLast(4)))]),
        new("reorder-reverse", [Wrap(reorder), Wrap(reorder.Reverse())]),
        new("reorder-duplicates", [Wrap(duplicates), Wrap(duplicates.Skip(3).Concat(duplicates.Take(3)))]),
        new("reorder-small", [Wrap(reorder.Take(3)), Wrap(reorder.Take(3).Reverse())]),
        new("reorder-boundary-256", [Wrap(boundary.Take(256)), Wrap(boundary.Take(256).Skip(4).Concat(boundary.Take(4)))]),
        new("reorder-boundary-257", [Wrap(boundary), Wrap(boundary.Skip(4).Concat(boundary.Take(4)))]),
        new("reorder-swap", [Wrap(reorder), Wrap(reorder.Take(19).Concat(new[] { reorder[20], reorder[19] }).Concat(reorder.Skip(21)))]),
        new("reorder-edit-block-32", [reorderedEditedBlock.Before, reorderedEditedBlock.After]),
        new("reorder-edit-small-12", [reorderedEditedSmall.Before, reorderedEditedSmall.After]),
        new("reorder-edit-duplicates-24", [reorderedEditedDuplicates.Before, reorderedEditedDuplicates.After]),
        new("reorder-edit-ambiguous-24", [reorderedEditedAmbiguous.Before, reorderedEditedAmbiguous.After]),
        new("reorder-edit-over-limit-257", [reorderedEditedOverLimit.Before, reorderedEditedOverLimit.After])
    ];
}

sealed record EvaluationCase(string Name, string[] Documents)
{
    public string Before => Documents[0];
    public string After => Documents[^1];
}

sealed record Measurement(
    string Version,
    string Case,
    string Format,
    int? PatchBytes,
    int DocumentBytes,
    int? PatchCount,
    bool? RoundTrip,
    double? GenerateMedianMs,
    long? GenerateMedianAllocatedBytes,
    double? ApplyMedianMs,
    long? ApplyMedianAllocatedBytes,
    string? GenerationError,
    string? ApplyError,
    string? GenerateMeasureError,
    string? ApplyMeasureError);

sealed class JsonMorphVersion : IDisposable
{
    private readonly IsolatedAssemblyLoadContext _loadContext;
    private readonly Func<string, string, bool, string> _generate;
    private readonly Func<string, string, bool, string> _apply;
    private readonly Func<string, IEnumerable<string>, bool, string> _applyPatches;

    public JsonMorphVersion(string label, string assemblyPath)
    {
        Label = label;
        AssemblyPath = Path.GetFullPath(assemblyPath);
        if (!File.Exists(AssemblyPath))
            throw new FileNotFoundException($"Could not find {label} assembly.", AssemblyPath);
        _loadContext = new IsolatedAssemblyLoadContext(label);
        Assembly assembly = _loadContext.LoadFromAssemblyPath(AssemblyPath);
        Type type = assembly.GetType("JSONMorph.JsonMorph", throwOnError: true)!;
        _generate = type.GetMethod("GeneratePatch", [typeof(string), typeof(string), typeof(bool)])!
            .CreateDelegate<Func<string, string, bool, string>>();
        _apply = type.GetMethod("ApplyPatch", [typeof(string), typeof(string), typeof(bool)])!
            .CreateDelegate<Func<string, string, bool, string>>();
        _applyPatches = type.GetMethod("ApplyPatches", [typeof(string), typeof(IEnumerable<string>), typeof(bool)])!
            .CreateDelegate<Func<string, IEnumerable<string>, bool, string>>();
    }

    public string Label { get; }
    public string AssemblyPath { get; }
    public string GeneratePatch(string before, string after, bool indented) => _generate(before, after, indented);
    public string ApplyPatch(string before, string patch, bool writeIndented) => _apply(before, patch, writeIndented);
    public string ApplyPatches(string before, IEnumerable<string> patches, bool writeIndented) =>
        _applyPatches(before, patches, writeIndented);

    public void Dispose()
    {
        _loadContext.Unload();
    }
}

sealed class IsolatedAssemblyLoadContext(string name) : AssemblyLoadContext(name, isCollectible: true)
{
    protected override Assembly? Load(AssemblyName assemblyName) => null;
}

sealed class LegacyReader : IDisposable
{
    private readonly IsolatedAssemblyLoadContext _loadContext = new("legacy");
    private readonly Func<string, string, string> _apply;

    public LegacyReader(string path)
    {
        Assembly assembly = _loadContext.LoadFromAssemblyPath(Path.GetFullPath(path));
        Type type = assembly.GetType("JSONMorph.JsonMorph", throwOnError: true)!;
        _apply = type.GetMethod("ApplyPatch", [typeof(string), typeof(string)])!
            .CreateDelegate<Func<string, string, string>>();
    }

    public string ApplyPatches(string before, IEnumerable<string> patches)
    {
        foreach (string patch in patches)
            before = _apply(before, patch);
        return before;
    }

    public void Dispose() => _loadContext.Unload();
}
