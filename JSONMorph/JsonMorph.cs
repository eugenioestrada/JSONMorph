using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace JSONMorph;

/// <summary>
/// Provides helpers for generating and applying JSONMorph patches using the library's compact operation codes.
/// </summary>
/// <remarks>
/// The supported operations are add (<c>a</c>), remove (<c>rm</c>), replace (<c>rp</c>), and text diff (<c>td</c>). Text diff
/// operations target string values and encode start index, delete length, and replacement text instead of replacing the
/// entire value. The API parses and emits JSON text using <see cref="JsonNode"/> semantics so formatting is preserved only
/// where possible. All JSON parsing and serialization uses invariant culture formatting to keep patches stable across environments.
/// </remarks>
public static class JsonMorph
{
    private const string ReplaceOperationCode = "rp";
    private const string AddOperationCode = "a";
    private const string RemoveOperationCode = "rm";
    private const string TextDiffOperationCode = "td";
    private const string TextRangeOperationCode = "h5";
    private const string SharedArrayOperationCode = "ar";
    private const string MoveOperationCode = "mv";
    private const string CopyOperationCode = "cp";
    private const string ListDiffOperationCode = "ld";

    private const string OpPropertyName = "op";
    private const string PathPropertyName = "p";
    private const string ValuePropertyName = "v";
    private const string FromPropertyName = "f";
    private const string TextDiffStartPropertyName = "s";
    private const string TextDiffDeleteLengthPropertyName = "dl";
    private const string TextDiffInsertTextPropertyName = "it";
    private const string ListDiffMovesPropertyName = "m";
    private const string ListDiffMoveToPropertyName = "t";

    private const int MaxReorderAnalysisLength = 256;
    private const int MaxRenameCandidates = 32;
    private const int MaxCompositeRenameCandidates = 8;
    private const int MaxArrayAlignmentCells = 1024;
    private const int MaxUnalignedArrayItems = 8;
    private const int MaxPartialReorderAnalysisLength = 32;
    private const int MaxPartialReorderObjectProperties = 16;
    private const int MaxPartialReorderObjectCharacters = 4096;
    private const int MaxAnchorArrayItems = 512;
    private const int MaxAnchorFingerprintCharacters = 262144;
    private const int MaxInteriorArrayCells = 65536;
    // JsonNode.Parse uses the default System.Text.Json depth limit.
    private const int MaxPatchDepth = 64;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions UnicodeSerializerOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private static readonly JsonSerializerOptions UnicodeIndentedSerializerOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = true
    };

    private enum PatchOperationKind
    {
        Replace,
        Add,
        Remove,
        TextDiff,
        TextRange,
        SharedArray,
        Move,
        Copy,
        ListDiff
    }

    private sealed record class PatchOperation(PatchOperationKind Kind, string Path, JsonNode? Value, string? FromPath);

    /// <summary>
    /// Applies a JSON patch document to a JSON payload and returns the transformed JSON.
    /// </summary>
    /// <param name="jsonDocument">The JSON document that will receive the patch.</param>
    /// <param name="jsonPatch">The JSON patch to apply. The document must be an array of operations encoded with <c>op</c>, <c>p</c>, and optional <c>v</c> members. Text diff (<c>td</c>) operations expect an object payload with <c>s</c>, <c>dl</c>, and <c>it</c>.</param>
    /// <returns>The patched JSON document serialized with indented formatting.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="jsonDocument"/> or <paramref name="jsonPatch"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when the JSON payload or patch cannot be parsed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the patch contains unsupported or invalid operations.</exception>
    public static string ApplyPatch(string jsonDocument, string jsonPatch)
        => ApplyPatch(jsonDocument, jsonPatch, writeIndented: true);

    /// <summary>
    /// Applies a patch with explicit output formatting.
    /// </summary>
    /// <param name="jsonDocument">The JSON document that will receive the patch.</param>
    /// <param name="jsonPatch">The JSON patch array or supported compressed envelope to apply.</param>
    /// <param name="writeIndented">Whether to indent the resulting document.</param>
    /// <returns>The patched JSON document.</returns>
    public static string ApplyPatch(string jsonDocument, string jsonPatch, bool writeIndented)
    {
        ArgumentNullException.ThrowIfNull(jsonPatch);
        return ApplyPatches(jsonDocument, new[] { jsonPatch }, writeIndented);
    }

    /// <summary>
    /// Applies a patch only if the current document matches the original base used to generate it.
    /// </summary>
    /// <param name="jsonDocument">The current JSON document.</param>
    /// <param name="jsonPatch">The JSON patch array or supported compressed envelope to apply.</param>
    /// <param name="expectedBaseJson">The original base used to generate the patch.</param>
    /// <returns>The patched JSON document with indented formatting.</returns>
    /// <exception cref="ArgumentNullException">Thrown when any argument is null.</exception>
    /// <exception cref="ArgumentException">Thrown when a base document cannot be parsed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the current document differs from the expected base, or the patch is invalid.</exception>
    /// <remarks>
    /// This is a conservative whole-document check, not a merge. Whitespace and object property order are ignored;
    /// array order and numeric JSON representations must match. Documents with duplicate property names are rejected.
    /// Existing two-argument calls retain legacy semantics.
    /// </remarks>
    public static string ApplyPatch(string jsonDocument, string jsonPatch, string expectedBaseJson)
    {
        ArgumentNullException.ThrowIfNull(jsonDocument);
        ArgumentNullException.ThrowIfNull(jsonPatch);
        ArgumentNullException.ThrowIfNull(expectedBaseJson);

        using JsonDocument current = ParseJsonDocument(jsonDocument, nameof(jsonDocument));
        using JsonDocument expected = ParseJsonDocument(expectedBaseJson, nameof(expectedBaseJson));
        if (HasDuplicateProperties(current.RootElement) || HasDuplicateProperties(expected.RootElement) ||
            !ElementsEqual(current.RootElement, expected.RootElement))
        {
            throw new InvalidOperationException("Patch base conflict: documents differ or contain duplicate property names.");
        }

        return ApplyPatch(jsonDocument, jsonPatch);
    }

    /// <summary>
    /// Applies a sequence of JSON patch documents to a JSON payload and returns the transformed JSON.
    /// </summary>
    /// <param name="jsonDocument">The JSON document that will receive the patches.</param>
    /// <param name="jsonPatches">The ordered collection of JSON patches to apply. Each entry must be a JSON array containing operations.</param>
    /// <returns>The patched JSON document serialized with indented formatting.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="jsonDocument"/> or <paramref name="jsonPatches"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when the sequence contains a <see langword="null"/> patch.</exception>
    /// <exception cref="InvalidOperationException">Thrown when any patch contains unsupported or invalid operations.</exception>
    public static string ApplyPatches(string jsonDocument, IEnumerable<string> jsonPatches)
        => ApplyPatches(jsonDocument, jsonPatches, writeIndented: true);

    /// <summary>
    /// Applies a sequence of patches with explicit output formatting.
    /// </summary>
    /// <param name="jsonDocument">The JSON document that will receive the patches.</param>
    /// <param name="jsonPatches">The ordered collection of JSON patch arrays or supported compressed envelopes.</param>
    /// <param name="writeIndented">Whether to indent the resulting document.</param>
    /// <returns>The patched JSON document.</returns>
    public static string ApplyPatches(string jsonDocument, IEnumerable<string> jsonPatches, bool writeIndented)
    {
        ArgumentNullException.ThrowIfNull(jsonDocument);
        ArgumentNullException.ThrowIfNull(jsonPatches);

        JsonNode? root = JsonNode.Parse(jsonDocument);
        if (root is null && !string.Equals(jsonDocument.Trim(), "null", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid JSON document.", nameof(jsonDocument));
        }

        var rangeBudget = new TextRangeBudget();
        var compressedPatchBudget = new PatchCompression.Budget();
        var arrayBudget = new SharedArrayBudget();
        foreach (string jsonPatch in jsonPatches)
        {
            if (jsonPatch is null)
            {
                throw new ArgumentException("Patch sequence cannot contain null entries.", nameof(jsonPatches));
            }

            JsonArray operationsArray = ParsePatchArray(PatchCompression.Decode(jsonPatch, ref compressedPatchBudget));
            ApplyPatchOperations(ref root, operationsArray, rangeBudget, arrayBudget);
        }

        return root?.ToJsonString(writeIndented ? SerializerOptions : null) ?? "null";
    }

    /// <summary>
    /// Applies a sequence of JSON patch documents to a JSON payload and returns the transformed JSON.
    /// </summary>
    /// <param name="jsonDocument">The JSON document that will receive the patches.</param>
    /// <param name="jsonPatches">The ordered collection of JSON patches to apply. Each entry must be a JSON array containing operations.</param>
    /// <returns>The patched JSON document serialized with indented formatting.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="jsonPatches"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when any patch contains unsupported or invalid operations.</exception>
    public static string ApplyPatches(string jsonDocument, params string[] jsonPatches)
    {
        ArgumentNullException.ThrowIfNull(jsonPatches);
        return ApplyPatches(jsonDocument, (IEnumerable<string>)jsonPatches);
    }

    private static void ApplyPatchOperations(ref JsonNode? root, JsonArray operationsArray, TextRangeBudget? rangeBudget = null, SharedArrayBudget? arrayBudget = null)
    {
        rangeBudget ??= new TextRangeBudget();
        arrayBudget ??= new SharedArrayBudget();
        foreach (PatchOperation operation in ToPatchOperations(operationsArray))
        {
            ApplyOperation(ref root, operation, rangeBudget, arrayBudget);
        }
    }

    /// <summary>
    /// Generates a JSON patch that transforms one JSON document into another. String differences are encoded using text diff operations.
    /// </summary>
    /// <param name="originalJson">The baseline JSON document.</param>
    /// <param name="modifiedJson">The updated JSON document to compare against the baseline.</param>
    /// <returns>A JSON patch array containing operations that transform the original document.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="originalJson"/> or <paramref name="modifiedJson"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when either JSON document cannot be parsed.</exception>
    public static string GeneratePatch(string originalJson, string modifiedJson)
        => GeneratePatch(originalJson, modifiedJson, writeIndented: true);

    /// <summary>
    /// Generates a patch with explicit output formatting.
    /// </summary>
    /// <param name="originalJson">The baseline JSON document.</param>
    /// <param name="modifiedJson">The updated JSON document.</param>
    /// <param name="writeIndented">Whether to indent the generated patch.</param>
    /// <returns>A JSON patch array.</returns>
    public static string GeneratePatch(string originalJson, string modifiedJson, bool writeIndented)
        => GeneratePatch(originalJson, modifiedJson, writeIndented, useExperimentalTextRanges: false);

    /// <summary>Generates a patch, optionally allowing experimental versioned UTF-16 text ranges.</summary>
    /// <param name="originalJson">The baseline JSON document.</param>
    /// <param name="modifiedJson">The updated JSON document.</param>
    /// <param name="writeIndented">Whether to indent the generated patch.</param>
    /// <param name="useExperimentalTextRanges">Allow H5 only when the complete patch is smaller and replays identically.</param>
    /// <returns>A JSON patch array.</returns>
    public static string GeneratePatch(string originalJson, string modifiedJson, bool writeIndented, bool useExperimentalTextRanges)
        => GeneratePatch(originalJson, modifiedJson, writeIndented, useExperimentalTextRanges, useUnicodeEncoding: false);

    /// <summary>Generates a patch with optional Unicode output encoding.</summary>
    /// <param name="originalJson">The baseline JSON document.</param>
    /// <param name="modifiedJson">The updated JSON document.</param>
    /// <param name="writeIndented">Whether to indent the generated patch.</param>
    /// <param name="useExperimentalTextRanges">Allow H5 only when the complete patch is smaller and replays identically.</param>
    /// <param name="useUnicodeEncoding">Allow supported Unicode characters to appear unescaped in the final JSON patch.</param>
    /// <returns>A JSON patch array.</returns>
    /// <remarks>Candidate sizes are evaluated using the default encoder. Unicode output remains JSON, not HTML or script encoding.</remarks>
    public static string GeneratePatch(string originalJson, string modifiedJson, bool writeIndented, bool useExperimentalTextRanges, bool useUnicodeEncoding)
        => GeneratePatch(originalJson, modifiedJson, writeIndented, useExperimentalTextRanges, useUnicodeEncoding, useExperimentalSharedArrays: false);

    /// <summary>Generates a patch, optionally allowing experimental shared-key array replacements.</summary>
    /// <param name="originalJson">The baseline JSON document.</param>
    /// <param name="modifiedJson">The updated JSON document.</param>
    /// <param name="writeIndented">Whether to indent the generated patch.</param>
    /// <param name="useExperimentalTextRanges">Allow experimental text ranges.</param>
    /// <param name="useUnicodeEncoding">Allow supported Unicode characters to appear unescaped in the final patch.</param>
    /// <param name="useExperimentalSharedArrays">Allow versioned shared-key array replacements when the complete patch is smaller.</param>
    /// <returns>A JSON patch array.</returns>
    public static string GeneratePatch(string originalJson, string modifiedJson, bool writeIndented, bool useExperimentalTextRanges, bool useUnicodeEncoding, bool useExperimentalSharedArrays)
    {
        ArgumentNullException.ThrowIfNull(originalJson);
        ArgumentNullException.ThrowIfNull(modifiedJson);

        using JsonDocument originalDocument = ParseJsonDocument(originalJson, nameof(originalJson));
        using JsonDocument modifiedDocument = ParseJsonDocument(modifiedJson, nameof(modifiedJson));

        List<JsonObject> collectedOperations = GenerateBestOperations(originalDocument.RootElement, modifiedDocument.RootElement,
            originalJson, modifiedJson.Length, writeIndented, false);
        if (useExperimentalTextRanges)
        {
            List<JsonObject> candidate = GenerateBestOperations(originalDocument.RootElement, modifiedDocument.RootElement,
                originalJson, modifiedJson.Length, writeIndented, true);
            if (CalculatePatchSize(candidate, writeIndented) < CalculatePatchSize(collectedOperations, writeIndented) &&
                TryReplayGeneratedPlan(originalJson, collectedOperations, out string? expected) &&
                TryReplayGeneratedPlan(originalJson, candidate, out string? actual) &&
                string.Equals(expected, actual, StringComparison.Ordinal))
                collectedOperations = candidate;
        }
        if (useExperimentalSharedArrays)
        {
            int baselineSize = CalculatePatchSize(collectedOperations, writeIndented, useUnicodeEncoding);
            string target = JsonNode.Parse(modifiedJson)?.ToJsonString() ?? "null";
            if (!TryReplayGeneratedPlan(originalJson, collectedOperations, out string? baselineResult) ||
                !string.Equals(baselineResult, target, StringComparison.Ordinal))
            {
                var repairs = new List<JsonObject>();
                int work = 0;
                bool repaired = false;
                if (baselineResult is not null)
                {
                    using JsonDocument baselineDocument = JsonDocument.Parse(baselineResult);
                    if (TryCollectOrderRepairs(baselineDocument.RootElement, modifiedDocument.RootElement, "", repairs, ref work))
                    {
                        var plan = collectedOperations.Select(op => (JsonObject)op.DeepClone()).Concat(repairs).ToList();
                        if (CalculatePatchSize(plan, writeIndented) != int.MaxValue &&
                            TryReplayGeneratedPlan(originalJson, plan, out string? result) && result == target)
                        {
                            collectedOperations = plan;
                            repaired = true;
                        }
                    }
                }
                if (!repaired)
                {
                    var replacement = new List<JsonObject>
                    {
                        new() { [OpPropertyName] = ReplaceOperationCode, [PathPropertyName] = string.Empty,
                            [ValuePropertyName] = ElementToNode(modifiedDocument.RootElement) }
                    };
                    if (CalculatePatchSize(replacement, writeIndented) == int.MaxValue ||
                        !TryReplayGeneratedPlan(originalJson, replacement, out string? replacementResult) ||
                        !string.Equals(replacementResult, target, StringComparison.Ordinal))
                        throw new InvalidOperationException("Cannot generate an order-preserving patch for these documents.");
                    collectedOperations = replacement;
                }
            }
            var budget = new SharedArrayBudget();
            var candidate = new List<JsonObject>(collectedOperations.Count);
            bool changed = false;
            foreach (JsonObject operation in collectedOperations)
            {
                JsonObject? encoded = operation[OpPropertyName]!.GetValue<string>() == ReplaceOperationCode
                    ? SharedObjectArrays.TryEncode(operation, budget) : null;
                if (encoded is not null && CalculatePatchSize([encoded], writeIndented, useUnicodeEncoding) < CalculatePatchSize([operation], writeIndented, useUnicodeEncoding))
                {
                    candidate.Add(encoded);
                    changed = true;
                }
                else
                    candidate.Add((JsonObject)operation.DeepClone());
            }
            if (changed && CalculatePatchSize(candidate, writeIndented, useUnicodeEncoding) < Math.Min(baselineSize, CalculatePatchSize(collectedOperations, writeIndented, useUnicodeEncoding)) &&
                TryReplayGeneratedPlan(originalJson, collectedOperations, out string? expected) &&
                TryReplayGeneratedPlan(originalJson, candidate, out string? actual) &&
                string.Equals(expected, actual, StringComparison.Ordinal))
                collectedOperations = candidate;
        }
        if (CalculatePatchSize(collectedOperations, writeIndented) == int.MaxValue)
        {
            throw new InvalidOperationException("Cannot generate an applicable patch for these documents.");
        }

        var operationsArray = new JsonArray();
        foreach (JsonObject operation in collectedOperations)
        {
            operationsArray.Add(operation);
        }

        JsonSerializerOptions? options = useUnicodeEncoding
            ? (writeIndented ? UnicodeIndentedSerializerOptions : UnicodeSerializerOptions)
            : (writeIndented ? SerializerOptions : null);
        return operationsArray.ToJsonString(options);
    }

    /// <summary>Generates a patch with optional versioned per-patch Brotli compression.</summary>
    /// <param name="originalJson">The baseline JSON document.</param>
    /// <param name="modifiedJson">The updated JSON document.</param>
    /// <param name="writeIndented">Whether to indent the patch, including its envelope.</param>
    /// <param name="useExperimentalTextRanges">Allow experimental UTF-16 ranges.</param>
    /// <param name="useUnicodeEncoding">Allow supported Unicode characters unescaped before comparing envelope size.</param>
    /// <param name="useExperimentalSharedArrays">Allow experimental shared-key arrays before comparing envelope size.</param>
    /// <param name="useCompression">Allow a compressed envelope only when its complete UTF-8 representation is smaller.</param>
    /// <returns>A legacy patch array or a versioned compressed envelope. Older readers cannot read envelopes.</returns>
    public static string GeneratePatch(string originalJson, string modifiedJson, bool writeIndented,
        bool useExperimentalTextRanges, bool useUnicodeEncoding, bool useExperimentalSharedArrays, bool useCompression)
    {
        string patch = GeneratePatch(originalJson, modifiedJson, writeIndented, useExperimentalTextRanges,
            useUnicodeEncoding, useExperimentalSharedArrays);
        return useCompression ? PatchCompression.EncodeIfSmaller(patch, writeIndented) : patch;
    }

    private static bool TryCollectOrderRepairs(JsonElement actual, JsonElement target, string path,
        List<JsonObject> repairs, ref int work)
    {
        if (++work > 100_000 || actual.ValueKind != target.ValueKind)
            return false;
        if (target.ValueKind == JsonValueKind.Object)
        {
            JsonProperty[] left = actual.EnumerateObject().ToArray();
            JsonProperty[] right = target.EnumerateObject().ToArray();
            if (!left.Select(p => p.Name).SequenceEqual(right.Select(p => p.Name), StringComparer.Ordinal))
            {
                if (path.EndsWith("/", StringComparison.Ordinal) || repairs.Count >= 256)
                    return false;
                repairs.Add(new JsonObject { [OpPropertyName] = ReplaceOperationCode, [PathPropertyName] = path,
                    [ValuePropertyName] = ElementToNode(target) });
                return true;
            }
            for (int i = 0; i < right.Length; i++)
                if (!TryCollectOrderRepairs(left[i].Value, right[i].Value, AppendPath(path, right[i].Name), repairs, ref work))
                    return false;
            return true;
        }
        if (target.ValueKind == JsonValueKind.Array)
        {
            if (actual.GetArrayLength() != target.GetArrayLength())
                return false;
            for (int i = 0; i < target.GetArrayLength(); i++)
                if (!TryCollectOrderRepairs(actual[i], target[i], AppendPath(path, i.ToString(CultureInfo.InvariantCulture)), repairs, ref work))
                    return false;
            return true;
        }
        return actual.GetRawText() == target.GetRawText();
    }

    private static List<JsonObject> GenerateBestOperations(JsonElement original, JsonElement modified,
        string originalJson, int modifiedLength, bool writeIndented, bool enableTextRanges)
    {
        var context = new DiffContext(true, enableTextRanges);
        List<JsonObject> collectedOperations = GenerateOperations(original, modified,
            originalJson, modifiedLength, writeIndented, context);
        if (context.UsedInterior)
        {
            List<JsonObject> baseline = GenerateOperations(original, modified,
                originalJson, modifiedLength, writeIndented, new DiffContext(false, enableTextRanges, context.RangeGenerationBudget));
            if (CalculatePatchSize(collectedOperations, writeIndented) >= CalculatePatchSize(baseline, writeIndented) ||
                !TryReplayGeneratedPlan(originalJson, baseline, out string? expected) ||
                !TryReplayGeneratedPlan(originalJson, collectedOperations, out string? actual) ||
                !string.Equals(expected, actual, StringComparison.Ordinal))
                collectedOperations = baseline;
        }
        return collectedOperations;
    }

    private sealed class DiffContext(bool enableInterior, bool enableTextRanges = false, TextRangeBudget? rangeGenerationBudget = null)
    {
        public bool EnableInterior { get; } = enableInterior;
        public bool EnableTextRanges { get; } = enableTextRanges;
        public TextRangeBudget RangeGenerationBudget { get; } = rangeGenerationBudget ?? new TextRangeBudget();
        public bool UsedInterior { get; set; }
    }

    private static List<JsonObject> GenerateOperations(JsonElement original, JsonElement modified,
        string originalJson, int modifiedLength, bool writeIndented, DiffContext context)
    {
        var collectedOperations = new List<JsonObject>();
        CollectDifferences(original, modified, string.Empty, collectedOperations, writeIndented, context);
        UseStableCopies(original, collectedOperations, writeIndented, originalJson.Length <= 65536);
        UseNewStableCopies(original, collectedOperations, writeIndented);
        UseCrossObjectMoves(original, modified, collectedOperations, writeIndented);
        UseCopiesBeforeOverwrite(original, originalJson, modifiedLength, collectedOperations, writeIndented);
        return collectedOperations;
    }

    private static void UseStableCopies(JsonElement original, List<JsonObject> operations, bool writeIndented, bool searchNested)
    {
        const int maxSources = 16;
        const int maxOperations = 16;
        const int maxSourceCharacters = 65536;
        const int minimumValueLength = 128;
        if (original.ValueKind != JsonValueKind.Object || original.GetPropertyCount() > maxSources ||
            operations.Count > maxOperations || !operations.Any(op => op[OpPropertyName]!.GetValue<string>() == AddOperationCode))
        {
            return;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<(string Path, string RawValue)>();
        int sourceCharacters = 0;
        foreach (JsonProperty property in original.EnumerateObject())
        {
            if (!names.Add(property.Name))
                return;
            if (property.Name.Length == 0 || property.Value.ValueKind == JsonValueKind.Null)
                continue;

            string sourcePath = AppendPath(string.Empty, property.Name);
            bool touched = operations.Any(op =>
                TouchesSource(op[PathPropertyName]!.GetValue<string>(), sourcePath) ||
                (op[OpPropertyName]!.GetValue<string>() == MoveOperationCode &&
                 TouchesSource(op[FromPropertyName]!.GetValue<string>(), sourcePath)));
            if (touched)
                continue;

            string rawValue = property.Value.GetRawText();
            int length = rawValue.Length;
            if (length < minimumValueLength)
                continue;
            sourceCharacters += length;
            if (sourceCharacters > maxSourceCharacters)
                return;
            sources.Add((sourcePath, rawValue));
        }

        Dictionary<string, string>? sourceValues = null;
        Dictionary<string, string>? nestedValues = null;
        for (int i = 0; i < operations.Count; i++)
        {
            JsonObject operation = operations[i];
            if (operation[OpPropertyName]!.GetValue<string>() != AddOperationCode ||
                operation[ValuePropertyName] is not JsonNode value)
                continue;

            string serialized = value.ToJsonString();
            if (serialized.Length < minimumValueLength)
                continue;

            if (sourceValues is null)
            {
                sourceValues = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach ((string sourcePath, string rawValue) in sources)
                    sourceValues.TryAdd(rawValue, sourcePath);
            }

            string destination = operation[PathPropertyName]!.GetValue<string>();
            if (sourceValues.TryGetValue(serialized, out string? matchingPath))
            {
                JsonObject copy = CreateCopyOperation(destination, matchingPath);
                if (CalculatePatchSize(new[] { copy }, writeIndented) < CalculatePatchSize(new[] { operation }, writeIndented))
                {
                    operations[i] = copy;
                    continue;
                }
            }

            if (!searchNested)
                continue;
            nestedValues ??= FindStableNestedSources(original, operations);
            if (nestedValues.TryGetValue(serialized, out matchingPath))
            {
                JsonObject copy = CreateCopyOperation(destination, matchingPath);
                if (CalculatePatchSize(new[] { copy }, writeIndented) < CalculatePatchSize(new[] { operation }, writeIndented))
                    operations[i] = copy;
            }
        }
    }

    private static bool TouchesSource(string path, string sourcePath) =>
        IsRootPath(path) || path == sourcePath || path.StartsWith(sourcePath + "/", StringComparison.Ordinal);

    private static Dictionary<string, string> FindStableNestedSources(JsonElement original, List<JsonObject> operations)
    {
        const int maxNodes = 128;
        const int maxDepth = 8;
        const int maxCharacters = 65536;
        const int minimumValueLength = 128;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!original.EnumerateObject().Any(property =>
            property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array))
            return result;
        var pending = new Stack<(JsonElement Element, string Path, int Depth)>();
        pending.Push((original, string.Empty, 0));
        int nodes = 0, characters = 0;
        while (pending.Count > 0 && nodes < maxNodes && characters < maxCharacters)
        {
            (JsonElement element, string path, int depth) = pending.Pop();
            nodes++;
            if (depth >= 2 && element.ValueKind != JsonValueKind.Null &&
                !operations.Any(op => PathIntersects(op[PathPropertyName]!.GetValue<string>(), path) ||
                    (op[OpPropertyName]!.GetValue<string>() == MoveOperationCode &&
                     PathIntersects(op[FromPropertyName]!.GetValue<string>(), path))))
            {
                string raw = element.GetRawText();
                characters += raw.Length;
                if (characters > maxCharacters)
                    break;
                if (raw.Length >= minimumValueLength && !HasDuplicateProperties(element))
                    result.TryAdd(raw, path);
            }

            if (depth >= maxDepth)
                continue;
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.GetPropertyCount() > maxNodes - nodes - pending.Count)
                    continue;
                var properties = element.EnumerateObject().ToArray();
                if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                    continue;
                foreach (JsonProperty property in properties)
                    if (property.Name.Length != 0)
                        pending.Push((property.Value, AppendPath(path, property.Name), depth + 1));
            }
            else if (element.ValueKind == JsonValueKind.Array &&
                element.GetArrayLength() <= maxNodes - nodes - pending.Count &&
                !operations.Any(op => PathIntersects(op[PathPropertyName]!.GetValue<string>(), path) ||
                    (op[OpPropertyName]!.GetValue<string>() == MoveOperationCode &&
                     PathIntersects(op[FromPropertyName]!.GetValue<string>(), path))))
            {
                for (int i = 0; i < element.GetArrayLength(); i++)
                    pending.Push((element[i], AppendIndex(path, i), depth + 1));
            }
        }
        return result;
    }

    private static bool PathIntersects(string first, string second) =>
        TouchesSource(first, second) || TouchesSource(second, first);

    private static void UseCopiesBeforeOverwrite(JsonElement original, string originalJson, int modifiedLength, List<JsonObject> operations, bool writeIndented)
    {
        const int maxOperations = 16, maxNodes = 128, maxCharacters = 65536, minimumLength = 128;
        if (originalJson.Length > maxCharacters || modifiedLength > maxCharacters || operations.Count is < 2 or > maxOperations ||
            !operations.Any(op => (op[OpPropertyName]!.GetValue<string>() is AddOperationCode or ReplaceOperationCode) &&
                op[ValuePropertyName] is JsonNode value && value.ToJsonString().Length >= minimumLength) ||
            HasDuplicateProperties(original))
            return;

        var sources = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var pending = new Stack<(JsonElement Element, string Path, int Depth)>();
        pending.Push((original, string.Empty, 0));
        int nodes = 0, characters = 0;
        while (pending.Count > 0 && nodes++ < maxNodes)
        {
            (JsonElement element, string path, int depth) = pending.Pop();
            if (path.Length > 0 && element.ValueKind != JsonValueKind.Null)
            {
                string raw = element.GetRawText();
                characters += raw.Length;
                if (characters > maxCharacters)
                    return;
                if (raw.Length >= minimumLength)
                {
                    string serialized = JsonNode.Parse(raw)!.ToJsonString();
                    if (!sources.TryGetValue(serialized, out List<string>? paths))
                        sources.Add(serialized, paths = new List<string>());
                    paths.Add(path);
                }
            }
            if (depth >= 8)
                continue;
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                    if (property.Name.Length != 0)
                        pending.Push((property.Value, AppendPath(path, property.Name), depth + 1));
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                for (int i = 0; i < element.GetArrayLength() && pending.Count < maxNodes; i++)
                    pending.Push((element[i], AppendIndex(path, i), depth + 1));
            }
            if (pending.Count > maxNodes)
                return;
        }

        JsonNode? initial = JsonNode.Parse(originalJson);
        string? baseline = null;
        for (int i = 0; i < operations.Count; i++)
        {
            JsonObject operation = operations[i];
            string kind = operation[OpPropertyName]!.GetValue<string>();
            if (kind is not (AddOperationCode or ReplaceOperationCode) ||
                operation[ValuePropertyName] is not JsonNode value ||
                !sources.TryGetValue(value.ToJsonString(), out List<string>? paths))
                continue;
            string destination = operation[PathPropertyName]!.GetValue<string>();
            if (!TryCopyLocation(initial, destination, out bool arrayDestination, out List<string> destinationArrays))
                continue;
            foreach (string source in paths)
            {
                if (PathIntersects(source, destination) ||
                    !TryCopyLocation(initial, source, out _, out List<string> sourceArrays))
                    continue;
                int insertion = -1;
                bool blocked = false;
                for (int j = 0; j < i; j++)
                {
                    JsonObject earlier = operations[j];
                    string earlierKind = earlier[OpPropertyName]!.GetValue<string>();
                    string earlierPath = earlier[PathPropertyName]!.GetValue<string>();
                    string? from = earlier[FromPropertyName]?.GetValue<string>();
                    if (PathIntersects(earlierPath, source) ||
                        (earlierKind == MoveOperationCode && from is not null && PathIntersects(from, source)))
                    {
                        insertion = j;
                        break;
                    }
                }
                if (insertion < 0)
                    continue;
                for (int j = insertion; j < i; j++)
                {
                    JsonObject crossed = operations[j];
                    string crossedKind = crossed[OpPropertyName]!.GetValue<string>();
                    string crossedPath = crossed[PathPropertyName]!.GetValue<string>();
                    string? from = crossed[FromPropertyName]?.GetValue<string>();
                    if (crossedKind is MoveOperationCode or ListDiffOperationCode ||
                        PathIntersects(crossedPath, destination) ||
                        (from is not null && PathIntersects(from, destination)) ||
                        sourceArrays.Concat(destinationArrays).Any(array =>
                            PathIntersects(crossedPath, array) || (from is not null && PathIntersects(from, array))))
                    {
                        blocked = true;
                        break;
                    }
                }
                if (blocked)
                    continue;

                var replacement = new List<JsonObject> { CreateCopyOperation(destination, source) };
                if (kind == ReplaceOperationCode && arrayDestination)
                {
                    int separator = destination.LastIndexOf('/');
                    if (!int.TryParse(destination.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                        index == int.MaxValue)
                        continue;
                    replacement.Add(CreateRemoveOperation(destination[..(separator + 1)] + (index + 1).ToString(CultureInfo.InvariantCulture)));
                }
                if (CalculatePatchSize(replacement, writeIndented) >= CalculatePatchSize(new[] { operation }, writeIndented))
                    continue;
                var candidate = new List<JsonObject>(operations);
                candidate.RemoveAt(i);
                candidate.InsertRange(insertion, replacement);
                if (CalculatePatchSize(candidate, writeIndented) >= CalculatePatchSize(operations, writeIndented))
                    continue;

                // Replay both plans so property order and legacy array insertion semantics remain unchanged.
                if (!TryReplayGeneratedPlan(originalJson, operations, out baseline) ||
                    !TryReplayGeneratedPlan(originalJson, candidate, out string? result) ||
                    !string.Equals(baseline, result, StringComparison.Ordinal))
                    continue;
                operations.Clear();
                operations.AddRange(candidate);
                i = -1;
                break;
            }
        }
    }

    private static bool TryCopyLocation(JsonNode? root, string path, out bool arrayDestination, out List<string> arrays)
    {
        arrays = new List<string>();
        arrayDestination = false;
        if (IsRootPath(path))
            return false;
        try
        {
            PathLocation location = ResolveParent(root, path);
            arrayDestination = location.Parent is JsonArray;
            int separator = path.LastIndexOf('/');
            string parent = separator == 0 ? string.Empty : path[..separator];
            while (true)
            {
                if (ResolveNode(root, parent) is JsonArray)
                    arrays.Add(parent);
                if (parent.Length == 0)
                    break;
                separator = parent.LastIndexOf('/');
                parent = separator == 0 ? string.Empty : parent[..separator];
            }
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryReplayGeneratedPlan(string original, List<JsonObject> operations, out string? result)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(original);
            var array = new JsonArray();
            foreach (JsonObject operation in operations)
                array.Add(operation.DeepClone());
            ApplyPatchOperations(ref root, array);
            result = root?.ToJsonString() ?? "null";
            return true;
        }
        catch (InvalidOperationException)
        {
            // An inapplicable baseline or candidate must retain the existing generator behavior.
            result = null;
            return false;
        }
    }

    private static void UseNewStableCopies(JsonElement original, List<JsonObject> operations, bool writeIndented)
    {
        const int maxOperations = 8;
        const int maxValueCharacters = 32768;
        const int minimumValueLength = 128;
        if (original.ValueKind != JsonValueKind.Object || original.GetPropertyCount() > 16 || operations.Count > maxOperations ||
            operations.Count(op => op[OpPropertyName]!.GetValue<string>() == AddOperationCode) < 2)
            return;

        var existingPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in original.EnumerateObject())
            if (!existingPaths.Add(AppendPath(string.Empty, property.Name)))
                return;

        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        int valueCharacters = 0;
        for (int i = 0; i < operations.Count; i++)
        {
            JsonObject operation = operations[i];
            if (operation[OpPropertyName]!.GetValue<string>() != AddOperationCode ||
                operation[ValuePropertyName] is not JsonNode value)
                continue;

            string destination = operation[PathPropertyName]!.GetValue<string>();
            bool newProperty = destination.Length > 1 && destination.LastIndexOf('/') == 0 &&
                !existingPaths.Contains(destination);
            if (!newProperty && sources.Count == 0)
                continue;

            string serialized = value.ToJsonString();
            valueCharacters += serialized.Length;
            if (valueCharacters > maxValueCharacters)
                return;
            if (serialized.Length < minimumValueLength)
                continue;

            if (sources.TryGetValue(serialized, out string? source))
            {
                JsonObject copy = CreateCopyOperation(destination, source);
                if (CalculatePatchSize(new[] { copy }, writeIndented) < CalculatePatchSize(new[] { operation }, writeIndented))
                    operations[i] = copy;
                continue;
            }

            if (!newProperty)
                continue;
            bool touched = operations.Where((_, index) => index != i).Any(op =>
                TouchesSource(op[PathPropertyName]!.GetValue<string>(), destination) ||
                (op[OpPropertyName]!.GetValue<string>() == MoveOperationCode &&
                 TouchesSource(op[FromPropertyName]!.GetValue<string>(), destination)));
            if (!touched)
                sources.TryAdd(serialized, destination);
        }
    }

    private static JsonDocument ParseJsonDocument(string json, string parameterName)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("Invalid JSON document.", parameterName, ex);
        }
    }

    private static void CollectDifferences(JsonElement? original, JsonElement? modified, string path, List<JsonObject> operations, bool writeIndented, DiffContext context)
    {
        if (original.HasValue && modified.HasValue && ElementsEqual(original.Value, modified.Value))
        {
            return;
        }

        if (original.HasValue && modified.HasValue &&
            original.Value.ValueKind == JsonValueKind.Object &&
            modified.Value.ValueKind == JsonValueKind.Object)
        {
            var propertyOperations = new List<JsonObject>();
            DiffObject(original.Value, modified.Value, path, propertyOperations, writeIndented, context);

            if (propertyOperations.Count == 0)
            {
                return;
            }

            JsonObject replaceOperation = CreateReplaceOperation(path, ElementToNode(modified.Value));
            int replaceSize = CalculatePatchSize(new[] { replaceOperation }, writeIndented);
            int propertySize = CalculatePatchSize(propertyOperations, writeIndented);

            if ((!string.IsNullOrEmpty(path) || propertySize == int.MaxValue) && replaceSize < propertySize)
            {
                operations.Add(replaceOperation);
            }
            else
            {
                operations.AddRange(propertyOperations);
            }

            return;
        }

        if (original.HasValue && modified.HasValue &&
            original.Value.ValueKind == JsonValueKind.Array &&
            modified.Value.ValueKind == JsonValueKind.Array)
        {
            var arrayOperations = new List<JsonObject>();
            DiffArray(original.Value, modified.Value, path, arrayOperations, writeIndented, context);
            List<JsonObject>? insertionOrRemoval = TryBuildArrayInsertionOrRemoval(original.Value, modified.Value, path);
            if (insertionOrRemoval is not null &&
                CalculatePatchSize(insertionOrRemoval, writeIndented) < CalculatePatchSize(arrayOperations, writeIndented))
            {
                arrayOperations = insertionOrRemoval;
            }
            JsonObject replaceOperation = CreateReplaceOperation(path, ElementToNode(modified.Value));
            if (CalculatePatchSize(new[] { replaceOperation }, writeIndented) < CalculatePatchSize(arrayOperations, writeIndented))
            {
                operations.Add(replaceOperation);
            }
            else
            {
                operations.AddRange(arrayOperations);
            }
            return;
        }

        if (original.HasValue && modified.HasValue &&
            original.Value.ValueKind == JsonValueKind.String &&
            modified.Value.ValueKind == JsonValueKind.String)
        {
            string before = original.Value.GetString() ?? string.Empty;
            string after = modified.Value.GetString() ?? string.Empty;
            if (!context.EnableTextRanges)
            {
                AppendTextDiffOperations(path, before, after, operations, writeIndented);
                return;
            }
            var textOperations = new List<JsonObject>();
            AppendTextDiffOperations(path, before, after, textOperations, writeIndented);
            JsonObject? range = TextRanges.TryGenerate(path, before, after, context.RangeGenerationBudget);
            if (range is not null && CalculatePatchSize(new[] { range }, writeIndented) < CalculatePatchSize(textOperations, writeIndented))
                operations.Add(range);
            else
                operations.AddRange(textOperations);
            return;
        }

        if (!original.HasValue && modified.HasValue)
        {
            operations.Add(CreateAddOperation(path, ElementToNode(modified.Value)));
            return;
        }

        if (original.HasValue && !modified.HasValue)
        {
            operations.Add(CreateRemoveOperation(path));
            return;
        }

        if (modified.HasValue)
        {
            operations.Add(CreateReplaceOperation(path, ElementToNode(modified.Value)));
        }
        else if (original.HasValue)
        {
            operations.Add(CreateRemoveOperation(path));
        }
    }

    private static void DiffObject(JsonElement original, JsonElement modified, string path, List<JsonObject> operations, bool writeIndented, DiffContext context)
    {
        var processed = new HashSet<string>(StringComparer.Ordinal);
        var added = new List<(JsonProperty Property, int Index)>();
        var removed = new List<(JsonProperty Property, int Index)>();
        bool duplicateNames = false;
        Dictionary<string, JsonElement>? originalProperties = null;
        if (original.GetPropertyCount() >= 32)
        {
            originalProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in original.EnumerateObject())
            {
                originalProperties[property.Name] = property.Value;
            }
        }

        foreach (JsonProperty property in modified.EnumerateObject())
        {
            if (!processed.Add(property.Name))
                duplicateNames = true;
            string childPath = AppendPath(path, property.Name);

            bool found = originalProperties is null
                ? original.TryGetProperty(property.Name, out JsonElement originalValue)
                : originalProperties.TryGetValue(property.Name, out originalValue);
            if (found)
            {
                CollectDifferences(originalValue, property.Value, childPath, operations, writeIndented, context);
            }
            else
            {
                added.Add((property, operations.Count));
                operations.Add(CreateAddOperation(childPath, ElementToNode(property.Value)));
            }
        }

        HashSet<string>? originalNames = added.Count > 0 ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (JsonProperty property in original.EnumerateObject())
        {
            if (originalNames is not null && !originalNames.Add(property.Name))
                duplicateNames = true;
            if (!processed.Contains(property.Name))
            {
                removed.Add((property, operations.Count));
                operations.Add(CreateRemoveOperation(AppendPath(path, property.Name)));
            }
        }

        if (duplicateNames || added.Count == 0 || removed.Count == 0 ||
            added.Count > MaxRenameCandidates || removed.Count > MaxRenameCandidates)
            return;

        var moves = new Dictionary<int, JsonObject>();
        var consumedRemovals = new HashSet<int>();
        NodeFingerprint?[] fingerprints = removed.Select(item =>
            item.Property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                ? (NodeFingerprint?)null : new NodeFingerprint(item.Property.Value)).ToArray();
        foreach ((JsonProperty destination, int addIndex) in added)
        {
            if (destination.Name.Length == 0 || destination.Value.ValueKind == JsonValueKind.Null)
                continue;
            if (destination.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
                (added.Count > MaxCompositeRenameCandidates || removed.Count > MaxCompositeRenameCandidates))
                continue;
            NodeFingerprint? destinationFingerprint = destination.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                ? null : new NodeFingerprint(destination.Value);
            for (int i = 0; i < removed.Count; i++)
            {
                (JsonProperty source, int removeIndex) = removed[i];
                if (consumedRemovals.Contains(removeIndex) || source.Name.Length == 0 ||
                    source.Value.ValueKind == JsonValueKind.Null ||
                    (fingerprints[i].HasValue && destinationFingerprint.HasValue &&
                        !fingerprints[i]!.Value.Equals(destinationFingerprint.Value)) ||
                    !ElementsEqual(source.Value, destination.Value) ||
                    HasDuplicateProperties(source.Value) || HasDuplicateProperties(destination.Value))
                    continue;

                JsonObject move = CreateMoveOperation(AppendPath(path, destination.Name), AppendPath(path, source.Name));
                if (CalculatePatchSize(new[] { move }, writeIndented) >=
                    CalculatePatchSize(new[] { operations[addIndex], operations[removeIndex] }, writeIndented))
                    continue;

                moves.Add(addIndex, move);
                consumedRemovals.Add(removeIndex);
                break;
            }
        }

        if (moves.Count == 0)
        {
            if (added.Count == 1 && removed.Count == 1)
                TryApplyModifiedRename(added[0], removed[0], operations, path, writeIndented, context);
            return;
        }

        var candidate = new List<JsonObject>(operations.Count - consumedRemovals.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            if (moves.TryGetValue(i, out JsonObject? move))
                candidate.Add(move);
            else if (!consumedRemovals.Contains(i))
                candidate.Add(operations[i]);
        }

        if (CalculatePatchSize(candidate, writeIndented) < CalculatePatchSize(operations, writeIndented))
        {
            operations.Clear();
            operations.AddRange(candidate);
        }
    }

    private static bool TryApplyModifiedRename(
        (JsonProperty Property, int Index) added,
        (JsonProperty Property, int Index) removed,
        List<JsonObject> operations,
        string path,
        bool writeIndented,
        DiffContext context)
    {
        JsonProperty destination = added.Property;
        JsonProperty source = removed.Property;
        if (destination.Name.Length == 0 || source.Name.Length == 0 ||
            destination.Value.ValueKind == JsonValueKind.Null ||
            source.Value.ValueKind == JsonValueKind.Null ||
            destination.Value.ValueKind != source.Value.ValueKind ||
            HasDuplicateProperties(destination.Value) ||
            HasDuplicateProperties(source.Value) ||
            !HasStableRenameSimilarity(source.Value, destination.Value))
        {
            return false;
        }

        string destinationPath = AppendPath(path, destination.Name);
        JsonObject move = CreateMoveOperation(destinationPath, AppendPath(path, source.Name));
        var edits = new List<JsonObject>();
        if (source.Value.ValueKind == JsonValueKind.Array)
        {
            for (int i = 0; i < source.Value.GetArrayLength(); i++)
            {
                JsonElement beforeItem = source.Value[i];
                JsonElement afterItem = destination.Value[i];
                if (!ElementsEqual(beforeItem, afterItem))
                {
                    CollectDifferences(beforeItem, afterItem,
                        AppendPath(destinationPath, i.ToString(CultureInfo.InvariantCulture)), edits, writeIndented, context);
                    if (edits.Count > MaxCompositeRenameCandidates)
                        return false;
                }
            }
        }
        else
        {
            CollectDifferences(source.Value, destination.Value, destinationPath, edits, writeIndented, context);
        }

        if (edits.Count is 0 or > MaxCompositeRenameCandidates)
            return false;

        var renameOperations = new List<JsonObject>(edits.Count + 1) { move };
        renameOperations.AddRange(edits);
        int renameSize = CalculatePatchSize(renameOperations, writeIndented);
        int smallestValueBytes = Math.Min(
            Encoding.UTF8.GetByteCount(source.Value.GetRawText()),
            Encoding.UTF8.GetByteCount(destination.Value.GetRawText()));
        if (renameSize == int.MaxValue || renameSize >= smallestValueBytes / 2)
            return false;

        var candidate = new List<JsonObject>(operations.Count - 1 + edits.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            if (i == added.Index)
            {
                candidate.AddRange(renameOperations);
            }
            else if (i != removed.Index)
            {
                candidate.Add(operations[i]);
            }
        }

        if (CalculatePatchSize(candidate, writeIndented) >= CalculatePatchSize(operations, writeIndented))
            return false;

        operations.Clear();
        operations.AddRange(candidate);
        return true;
    }

    private static bool HasStableRenameSimilarity(JsonElement source, JsonElement destination)
    {
        switch (source.ValueKind)
        {
            case JsonValueKind.Object:
                if (source.GetPropertyCount() > MaxRenameCandidates ||
                    destination.GetPropertyCount() > MaxRenameCandidates)
                    return false;

                foreach (JsonProperty property in destination.EnumerateObject())
                {
                    if (source.TryGetProperty(property.Name, out JsonElement sourceValue) &&
                        ElementsEqual(sourceValue, property.Value))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Array:
                int count = source.GetArrayLength();
                if (count > MaxReorderAnalysisLength || count != destination.GetArrayLength())
                    return false;

                int equalItems = 0;
                for (int i = 0; i < count; i++)
                {
                    if (ElementsEqual(source[i], destination[i]))
                        equalItems++;
                }

                return equalItems >= (count + 1) / 2;

            case JsonValueKind.String:
                string before = source.GetString() ?? string.Empty;
                string after = destination.GetString() ?? string.Empty;
                int minimumLength = Math.Min(before.Length, after.Length);
                if (minimumLength < 64)
                    return false;

                int prefix = 0;
                while (prefix < minimumLength && before[prefix] == after[prefix])
                    prefix++;

                int suffix = 0;
                while (suffix < minimumLength - prefix &&
                    before[before.Length - suffix - 1] == after[after.Length - suffix - 1])
                    suffix++;

                return prefix + suffix >= (minimumLength + 1) / 2;

            default:
                return false;
        }
    }

    private static void DiffArray(JsonElement original, JsonElement modified, string path, List<JsonObject> operations, bool writeIndented, DiffContext context)
    {
        List<JsonElement> originalItems = original.EnumerateArray().ToList();
        List<JsonElement> modifiedItems = modified.EnumerateArray().ToList();

        int sharedPrefixLength = CountSharedPrefix(originalItems, modifiedItems);
        int sharedSuffixLength = CountSharedSuffix(originalItems, modifiedItems, sharedPrefixLength);

        if (sharedPrefixLength == originalItems.Count && sharedPrefixLength == modifiedItems.Count)
        {
            return;
        }

        if (modifiedItems.Count == originalItems.Count + 1 && sharedPrefixLength + sharedSuffixLength == originalItems.Count)
        {
            int insertIndex = sharedPrefixLength;
            JsonNode valueToInsert = ElementToNode(modifiedItems[insertIndex]);
            operations.Add(CreateAddOperation(AppendIndex(path, insertIndex), valueToInsert));

            return;
        }

        if (modifiedItems.Count + 1 == originalItems.Count && sharedPrefixLength + sharedSuffixLength == modifiedItems.Count)
        {
            int removeIndex = sharedPrefixLength;
            operations.Add(CreateRemoveOperation(AppendIndex(path, removeIndex)));
            return;
        }

        var reorderOperations = new List<JsonObject>();
        bool hasReorder = originalItems.Count == modifiedItems.Count &&
            TryEmitReorderOperations(originalItems, modifiedItems, path, reorderOperations, writeIndented);
        if (originalItems.Count == modifiedItems.Count &&
            TryCreateForwardMove(originalItems, modifiedItems, path, sharedPrefixLength, out JsonObject? forwardMove) &&
            (!hasReorder || CalculatePatchSize(new[] { forwardMove! }, writeIndented) < CalculatePatchSize(reorderOperations, writeIndented)))
        {
            reorderOperations.Clear();
            reorderOperations.Add(forwardMove!);
            hasReorder = true;
        }
        var positionalOperations = new List<JsonObject>();
        int minCount = Math.Min(originalItems.Count, modifiedItems.Count);
        for (int i = 0; i < minCount; i++)
        {
            string childPath = AppendIndex(path, i);
            CollectDifferences(originalItems[i], modifiedItems[i], childPath, positionalOperations, writeIndented, context);
        }

        if (modifiedItems.Count > originalItems.Count)
        {
            for (int i = originalItems.Count; i < modifiedItems.Count; i++)
            {
                positionalOperations.Add(CreateAddOperation(AppendIndex(path, i), ElementToNode(modifiedItems[i])));
            }
        }
        else if (originalItems.Count > modifiedItems.Count)
        {
            for (int i = modifiedItems.Count; i < originalItems.Count; i++)
            {
                positionalOperations.Add(CreateRemoveOperation(AppendIndex(path, modifiedItems.Count)));
            }
        }

        if (hasReorder && CalculatePatchSize(reorderOperations, writeIndented) < CalculatePatchSize(positionalOperations, writeIndented))
        {
            operations.AddRange(reorderOperations);
        }
        else
        {
            operations.AddRange(positionalOperations);
        }

        List<JsonObject>? alignedOperations = TryAlignArray(originalItems, modifiedItems, path, sharedPrefixLength, sharedSuffixLength, writeIndented, context);
        alignedOperations ??= TryAnchorArray(originalItems, modifiedItems, path, sharedPrefixLength, sharedSuffixLength, writeIndented, context);
        if (alignedOperations is not null &&
            CalculatePatchSize(alignedOperations, writeIndented) < CalculatePatchSize(operations, writeIndented))
        {
            operations.Clear();
            operations.AddRange(alignedOperations);
        }

        List<JsonObject>? reorderedEdits = TryBuildReorderAndEditOperations(originalItems, modifiedItems, path, writeIndented, context);
        if (reorderedEdits is not null &&
            CalculatePatchSize(reorderedEdits, writeIndented) < CalculatePatchSize(operations, writeIndented))
        {
            operations.Clear();
            operations.AddRange(reorderedEdits);
        }

        List<JsonObject>? interior = context.EnableInterior ? TryPreserveInteriorArrayRun(originalItems, modifiedItems, path) : null;
        if (interior is not null &&
            CalculatePatchSize(interior, writeIndented) < CalculatePatchSize(operations, writeIndented))
        {
            operations.Clear();
            operations.AddRange(interior);
            context.UsedInterior = true;
        }
    }

    private static List<JsonObject>? TryPreserveInteriorArrayRun(
        List<JsonElement> original, List<JsonElement> modified, string path)
    {
        int sourceCount = original.Count, targetCount = modified.Count;
        if (sourceCount < 2 || targetCount < 2 ||
            sourceCount > MaxAnchorArrayItems || targetCount > MaxAnchorArrayItems ||
            (long)sourceCount * targetCount > MaxInteriorArrayCells)
            return null;

        int characters = 0;
        var ids = new Dictionary<NodeFingerprint, int>();
        bool FingerprintItems(List<JsonElement> items, out int[] result)
        {
            result = new int[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                var fingerprint = new NodeFingerprint(items[i]);
                if (fingerprint.TextLength > MaxAnchorFingerprintCharacters - characters)
                    return false;
                characters += fingerprint.TextLength;
                if (!ids.TryGetValue(fingerprint, out int id))
                {
                    id = ids.Count + 1;
                    ids.Add(fingerprint, id);
                }
                result[i] = id;
            }
            return true;
        }
        if (!FingerprintItems(original, out int[] sourceIds) ||
            !FingerprintItems(modified, out int[] targetIds))
            return null;

        var lengths = new int[targetCount + 1];
        int bestLength = 0, sourceStart = 0, targetStart = 0;
        for (int i = 0; i < sourceCount; i++)
        {
            for (int j = targetCount - 1; j >= 0; j--)
            {
                lengths[j + 1] = sourceIds[i] == targetIds[j] ? lengths[j] + 1 : 0;
                if (lengths[j + 1] > bestLength)
                {
                    bestLength = lengths[j + 1];
                    sourceStart = i + 1 - bestLength;
                    targetStart = j + 1 - bestLength;
                }
            }
        }
        if (bestLength == 0)
            return null;
        for (int i = 0; i < bestLength; i++)
            if (!ElementsEqual(original[sourceStart + i], modified[targetStart + i]))
                return null;
        for (int i = 0; i < targetCount; i++)
            if ((i < targetStart || i >= targetStart + bestLength) &&
                modified[i].ValueKind == JsonValueKind.Null)
                return null;

        var result = new List<JsonObject>();
        for (int i = 0; i < sourceStart; i++)
            result.Add(CreateRemoveOperation(AppendIndex(path, 0)));
        for (int i = sourceStart + bestLength; i < sourceCount; i++)
            result.Add(CreateRemoveOperation(AppendIndex(path, bestLength)));
        for (int i = 0; i < targetStart; i++)
            result.Add(CreateAddOperation(AppendIndex(path, i), ElementToNode(modified[i])));
        for (int i = targetStart + bestLength; i < targetCount; i++)
            result.Add(CreateAddOperation(AppendIndex(path, i), ElementToNode(modified[i])));
        return result;
    }

    private static List<JsonObject>? TryBuildReorderAndEditOperations(
        List<JsonElement> original, List<JsonElement> modified, string path, bool writeIndented, DiffContext context)
    {
        int count = original.Count;
        if (count < 2 || count != modified.Count || count > MaxPartialReorderAnalysisLength)
            return null;

        var originalProperties = new (string Name, string RawValue)[count][];
        var modifiedProperties = new (string Name, string RawValue)[count][];
        for (int i = 0; i < count; i++)
        {
            if (!TryGetUniqueBoundedObjectProperties(original[i], out originalProperties[i]) ||
                !TryGetUniqueBoundedObjectProperties(modified[i], out modifiedProperties[i]))
                return null;
        }

        Dictionary<(string Name, string RawValue), int> sourceAnchors = IndexUniqueObjectProperties(originalProperties);
        Dictionary<(string Name, string RawValue), int> targetAnchors = IndexUniqueObjectProperties(modifiedProperties);
        var sourceToTarget = new int[count];
        var targetToSource = new int[count];
        Array.Fill(sourceToTarget, -1);
        Array.Fill(targetToSource, -1);
        foreach (KeyValuePair<(string Name, string RawValue), int> anchor in sourceAnchors)
        {
            if (anchor.Value < 0 || !targetAnchors.TryGetValue(anchor.Key, out int target) || target < 0)
                continue;
            if ((sourceToTarget[anchor.Value] >= 0 && sourceToTarget[anchor.Value] != target) ||
                (targetToSource[target] >= 0 && targetToSource[target] != anchor.Value))
                return null;
            sourceToTarget[anchor.Value] = target;
            targetToSource[target] = anchor.Value;
        }

        if (sourceToTarget.Contains(-1) || targetToSource.Contains(-1))
            return null;

        bool hasReorder = false;
        for (int target = 0; target < count; target++)
        {
            if (targetToSource[target] != target)
            {
                hasReorder = true;
                break;
            }
        }
        if (!hasReorder)
            return null;

        var operations = new List<JsonObject>();
        var workingSources = Enumerable.Range(0, count).ToList();
        int moveCount = 0;
        for (int target = 0; target < count; target++)
        {
            int source = targetToSource[target];
            int current = workingSources.IndexOf(source);
            if (current == target)
                continue;

            operations.Add(CreateMoveOperation(AppendIndex(path, target), AppendIndex(path, current)));
            workingSources.RemoveAt(current);
            workingSources.Insert(target, source);
            moveCount++;
        }

        bool hasEdits = false;
        for (int target = 0; target < count; target++)
        {
            JsonElement source = original[targetToSource[target]];
            if (ElementsEqual(source, modified[target]))
                continue;

            hasEdits = true;
            CollectDifferences(source, modified[target], AppendIndex(path, target), operations, writeIndented, context);
        }

        return moveCount > 0 && hasEdits ? operations : null;
    }

    private static bool TryGetUniqueBoundedObjectProperties(
        JsonElement element, out (string Name, string RawValue)[] properties)
    {
        properties = [];
        if (element.ValueKind != JsonValueKind.Object ||
            element.GetPropertyCount() > MaxPartialReorderObjectProperties ||
            element.GetRawText().Length > MaxPartialReorderObjectCharacters)
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        var collected = new List<(string Name, string RawValue)>();
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
                return false;
            collected.Add((property.Name, property.Value.GetRawText()));
        }
        properties = collected.ToArray();
        return true;
    }

    private static Dictionary<(string Name, string RawValue), int> IndexUniqueObjectProperties(
        (string Name, string RawValue)[][] propertiesByObject)
    {
        var indices = new Dictionary<(string Name, string RawValue), int>();
        for (int index = 0; index < propertiesByObject.Length; index++)
        {
            foreach ((string name, string rawValue) in propertiesByObject[index])
            {
                var anchor = (name, rawValue);
                if (!indices.TryAdd(anchor, index))
                    indices[anchor] = -1;
            }
        }
        return indices;
    }

    private static List<JsonObject>? TryAlignArray(
        List<JsonElement> original, List<JsonElement> modified, string path, int prefix, int suffix, bool writeIndented, DiffContext context)
    {
        int originalCount = original.Count - prefix - suffix;
        int modifiedCount = modified.Count - prefix - suffix;
        if (originalCount < 2 || modifiedCount < 2 ||
            (long)originalCount * modifiedCount > MaxArrayAlignmentCells)
            return null;

        var originalFingerprints = new NodeFingerprint[originalCount];
        var modifiedFingerprints = new NodeFingerprint[modifiedCount];
        for (int i = 0; i < originalCount; i++)
            originalFingerprints[i] = new NodeFingerprint(original[prefix + i]);
        for (int j = 0; j < modifiedCount; j++)
            modifiedFingerprints[j] = new NodeFingerprint(modified[prefix + j]);

        var matchesAt = new bool[originalCount, modifiedCount];
        var lengths = new int[originalCount + 1, modifiedCount + 1];
        for (int i = originalCount - 1; i >= 0; i--)
        for (int j = modifiedCount - 1; j >= 0; j--)
        {
            matchesAt[i, j] = originalFingerprints[i].Equals(modifiedFingerprints[j]) &&
                ElementsEqual(original[prefix + i], modified[prefix + j]);
            lengths[i, j] = matchesAt[i, j]
                ? 1 + lengths[i + 1, j + 1]
                : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
        }
        if (originalCount + modifiedCount - 2 * lengths[0, 0] > MaxUnalignedArrayItems)
            return null;

        var matches = new List<(int Original, int Modified)>();
        int source = 0, target = 0;
        bool shiftedMatch = false;
        while (source < originalCount && target < modifiedCount)
        {
            if (matchesAt[source, target])
            {
                matches.Add((source, target));
                shiftedMatch |= source != target;
                source++;
                target++;
            }
            else if (lengths[source + 1, target] >= lengths[source, target + 1])
                source++;
            else
                target++;
        }
        if (!shiftedMatch)
            return null;

        return BuildAlignedArrayOperations(original, modified, path, prefix, originalCount, modifiedCount, matches, writeIndented, context);
    }

    private static List<JsonObject>? TryAnchorArray(
        List<JsonElement> original, List<JsonElement> modified, string path, int prefix, int suffix, bool writeIndented, DiffContext context)
    {
        int originalCount = original.Count - prefix - suffix;
        int modifiedCount = modified.Count - prefix - suffix;
        if (originalCount < 2 || modifiedCount < 2 ||
            (long)originalCount * modifiedCount <= MaxArrayAlignmentCells ||
            originalCount > MaxAnchorArrayItems || modifiedCount > MaxAnchorArrayItems)
            return null;

        int characters = 0;
        var sourceIndices = new Dictionary<NodeFingerprint, int>();
        var targetIndices = new Dictionary<NodeFingerprint, int>();
        bool IndexItems(List<JsonElement> items, int count, Dictionary<NodeFingerprint, int> indices)
        {
            for (int i = 0; i < count; i++)
            {
                var fingerprint = new NodeFingerprint(items[prefix + i]);
                if (fingerprint.TextLength > MaxAnchorFingerprintCharacters - characters)
                    return false;
                characters += fingerprint.TextLength;
                if (!indices.TryAdd(fingerprint, i))
                    indices[fingerprint] = -1;
            }
            return true;
        }
        if (!IndexItems(original, originalCount, sourceIndices) || !IndexItems(modified, modifiedCount, targetIndices))
            return null;

        var matches = new List<(int Original, int Modified)>();
        int lastSource = -1;
        foreach (KeyValuePair<NodeFingerprint, int> target in targetIndices.OrderBy(item => item.Value))
        {
            if (target.Value < 0 || !sourceIndices.TryGetValue(target.Key, out int source) ||
                source <= lastSource || !ElementsEqual(original[prefix + source], modified[prefix + target.Value]))
                continue;
            matches.Add((source, target.Value));
            lastSource = source;
        }

        // Extend unique anchors with verified equal runs, including duplicates.
        var expandedMatches = new List<(int Original, int Modified)>();
        int previousSource = 0, previousTarget = 0;
        matches.Add((originalCount, modifiedCount));
        foreach ((int nextSource, int nextTarget) in matches)
        {
            while (previousSource < nextSource && previousTarget < nextTarget &&
                ElementsEqual(original[prefix + previousSource], modified[prefix + previousTarget]))
                expandedMatches.Add((previousSource++, previousTarget++));
            int endSource = nextSource, endTarget = nextTarget;
            while (endSource > previousSource && endTarget > previousTarget &&
                ElementsEqual(original[prefix + endSource - 1], modified[prefix + endTarget - 1]))
            {
                endSource--;
                endTarget--;
            }
            while (endSource < nextSource)
                expandedMatches.Add((endSource++, endTarget++));
            if (nextSource < originalCount && nextTarget < modifiedCount)
                expandedMatches.Add((nextSource, nextTarget));
            previousSource = nextSource + 1;
            previousTarget = nextTarget + 1;
        }
        if (!expandedMatches.Any(match => match.Original != match.Modified) ||
            originalCount + modifiedCount - 2 * expandedMatches.Count > MaxUnalignedArrayItems)
            return null;

        return BuildAlignedArrayOperations(original, modified, path, prefix, originalCount, modifiedCount, expandedMatches, writeIndented, context);
    }

    private static List<JsonObject> BuildAlignedArrayOperations(
        List<JsonElement> original, List<JsonElement> modified, string path, int prefix, int originalCount, int modifiedCount,
        List<(int Original, int Modified)> matches, bool writeIndented, DiffContext context)
    {
        var operations = new List<JsonObject>();
        int sourceIndex = 0, targetIndex = 0;
        matches.Add((originalCount, modifiedCount));
        foreach ((int nextSource, int nextTarget) in matches)
        {
            int paired = Math.Min(nextSource - sourceIndex, nextTarget - targetIndex);
            for (int i = 0; i < paired; i++)
                CollectDifferences(original[prefix + sourceIndex + i], modified[prefix + targetIndex + i],
                    AppendIndex(path, prefix + targetIndex + i), operations, writeIndented, context);
            sourceIndex += paired;
            targetIndex += paired;
            while (sourceIndex < nextSource)
            {
                operations.Add(CreateRemoveOperation(AppendIndex(path, prefix + targetIndex)));
                sourceIndex++;
            }
            while (targetIndex < nextTarget)
            {
                operations.Add(CreateAddOperation(AppendIndex(path, prefix + targetIndex), ElementToNode(modified[prefix + targetIndex])));
                targetIndex++;
            }
            sourceIndex++;
            targetIndex++;
        }
        return operations;
    }

    private static void UseCrossObjectMoves(
        JsonElement original,
        JsonElement modified,
        List<JsonObject> operations,
        bool writeIndented)
    {
        const int maxCandidates = 16;
        const int maxValueCharacters = 65536;
        const int minimumValueCharacters = 128;
        var additions = new List<(int Index, string Path, string ParentPath, JsonElement Value, string RawValue)>();
        var removals = new List<(int Index, string Path, string ParentPath, JsonElement Value, string RawValue)>();
        int valueCharacters = 0;

        for (int i = 0; i < operations.Count; i++)
        {
            JsonObject operation = operations[i];
            if (operation[OpPropertyName]!.GetValue<string>() != AddOperationCode ||
                operation[ValuePropertyName] is not JsonNode addValue)
                continue;

            string rawValue = addValue.ToJsonString();
            if (rawValue.Length < minimumValueCharacters)
                continue;

            string path = operation[PathPropertyName]!.GetValue<string>();
            if (!TryResolveObjectProperty(path, modified, out JsonElement value, out string parentPath) ||
                value.ValueKind == JsonValueKind.Null ||
                !TryResolveObjectParent(original, parentPath, out _) ||
                !TryResolveObjectParent(modified, parentPath, out _))
                continue;

            valueCharacters += rawValue.Length;
            if (valueCharacters > maxValueCharacters)
                return;

            additions.Add((i, path, parentPath, value, rawValue));
            if (additions.Count > maxCandidates)
                return;
        }

        if (additions.Count == 0)
            return;

        for (int i = 0; i < operations.Count; i++)
        {
            JsonObject operation = operations[i];
            if (operation[OpPropertyName]!.GetValue<string>() != RemoveOperationCode)
                continue;

            string path = operation[PathPropertyName]!.GetValue<string>();
            if (!TryResolveObjectProperty(path, original, out JsonElement value, out string parentPath))
                continue;

            string rawValue = value.GetRawText();
            if (rawValue.Length < minimumValueCharacters || value.ValueKind == JsonValueKind.Null ||
                HasDuplicateProperties(value) ||
                !TryResolveObjectParent(modified, parentPath, out _))
                continue;

            valueCharacters += rawValue.Length;
            if (valueCharacters > maxValueCharacters)
                return;

            removals.Add((i, path, parentPath, value, rawValue));
            if (removals.Count > maxCandidates)
                return;
        }

        if (additions.Count == 0 || removals.Count == 0)
            return;

        var matches = new List<(int Add, int Remove, JsonObject Move)>();
        var additionMatchCounts = new int[additions.Count];
        var removalMatchCounts = new int[removals.Count];
        for (int addIndex = 0; addIndex < additions.Count; addIndex++)
        {
            (int operationIndex, string destinationPath, string destinationParent, JsonElement destinationValue, string destinationRaw) =
                additions[addIndex];
            for (int removeIndex = 0; removeIndex < removals.Count; removeIndex++)
            {
                (int removeOperationIndex, string sourcePath, string sourceParent, JsonElement sourceValue, string sourceRaw) =
                    removals[removeIndex];
                if (sourceParent == destinationParent ||
                    PathsOverlap(sourcePath, destinationPath) ||
                    (!string.Equals(sourceRaw, destinationRaw, StringComparison.Ordinal) &&
                        !ElementsEqual(sourceValue, destinationValue)) ||
                    HasInterferingOperation(operations, operationIndex, removeOperationIndex,
                        sourcePath, sourceParent, destinationPath, destinationParent))
                    continue;

                JsonObject move = CreateMoveOperation(destinationPath, sourcePath);
                if (CalculatePatchSize(new[] { move }, writeIndented) >=
                    CalculatePatchSize(new[] { operations[operationIndex], operations[removeOperationIndex] }, writeIndented))
                    continue;

                matches.Add((addIndex, removeIndex, move));
                additionMatchCounts[addIndex]++;
                removalMatchCounts[removeIndex]++;
            }
        }

        if (matches.Count == 0)
            return;

        var replacements = new Dictionary<int, JsonObject>();
        var consumedOperations = new HashSet<int>();
        foreach ((int addIndex, int removeIndex, JsonObject move) in matches)
        {
            if (additionMatchCounts[addIndex] != 1 || removalMatchCounts[removeIndex] != 1)
                continue;

            (int addOperationIndex, string destinationPath, string destinationParent, _, _) = additions[addIndex];
            (int removeOperationIndex, string sourcePath, string sourceParent, _, _) = removals[removeIndex];
            if (replacements.Values.Any(existing =>
                PathsOverlap(existing[PathPropertyName]!.GetValue<string>(), destinationPath) ||
                PathsOverlap(existing[FromPropertyName]!.GetValue<string>(), sourcePath) ||
                PathsOverlap(existing[PathPropertyName]!.GetValue<string>(), sourcePath) ||
                PathsOverlap(existing[FromPropertyName]!.GetValue<string>(), destinationPath) ||
                IsAncestorOrSelf(sourceParent, existing[PathPropertyName]!.GetValue<string>()) ||
                IsAncestorOrSelf(destinationParent, existing[PathPropertyName]!.GetValue<string>()) ||
                IsAncestorOrSelf(existing[FromPropertyName]!.GetValue<string>(), sourceParent) ||
                IsAncestorOrSelf(existing[PathPropertyName]!.GetValue<string>(), destinationParent)))
                continue;

            replacements.Add(addOperationIndex, move);
            consumedOperations.Add(removeOperationIndex);
        }

        if (replacements.Count == 0)
            return;

        var candidate = new List<JsonObject>(operations.Count - consumedOperations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            if (replacements.TryGetValue(i, out JsonObject? move))
                candidate.Add(move);
            else if (!consumedOperations.Contains(i))
                candidate.Add(operations[i]);
        }

        if (CalculatePatchSize(candidate, writeIndented) < CalculatePatchSize(operations, writeIndented))
        {
            operations.Clear();
            operations.AddRange(candidate);
        }
    }

    private static bool HasInterferingOperation(
        List<JsonObject> operations,
        int addIndex,
        int removeIndex,
        string sourcePath,
        string sourceParent,
        string destinationPath,
        string destinationParent)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (i == addIndex || i == removeIndex)
                continue;

            JsonObject operation = operations[i];
            string path = operation[PathPropertyName]!.GetValue<string>();
            if (PathsOverlap(path, sourcePath) || PathsOverlap(path, destinationPath) ||
                IsAncestorOrSelf(path, sourceParent) || IsAncestorOrSelf(path, destinationParent))
                return true;

            if (operation[FromPropertyName] is JsonValue fromNode &&
                fromNode.TryGetValue(out string? fromPath) && fromPath is not null &&
                (PathsOverlap(fromPath, sourcePath) || PathsOverlap(fromPath, destinationPath) ||
                 IsAncestorOrSelf(fromPath, sourceParent) || IsAncestorOrSelf(fromPath, destinationParent)))
                return true;
        }

        return false;
    }

    private static bool TryResolveObjectProperty(
        string path,
        JsonElement root,
        out JsonElement value,
        out string parentPath)
    {
        value = default;
        parentPath = string.Empty;
        int separator = path.LastIndexOf('/');
        if (separator < 0 || separator == path.Length - 1)
            return false;

        parentPath = separator == 0 ? string.Empty : path[..separator];
        if (!TryResolveObjectParent(root, parentPath, out JsonElement parent))
            return false;

        string propertyName = DecodeSegment(path.AsSpan(separator + 1));
        if (propertyName.Length == 0 || HasDuplicatePropertyNames(parent) ||
            !TryGetUniqueProperty(parent, propertyName, out value))
            return false;

        return true;
    }

    private static bool TryResolveObjectParent(JsonElement root, string path, out JsonElement parent)
    {
        parent = root;
        if (parent.ValueKind != JsonValueKind.Object)
            return false;

        if (path.Length == 0)
            return true;

        var reader = new PathReader(path);
        while (reader.TryRead(out ReadOnlySpan<char> segment))
        {
            if (segment.IsEmpty || parent.ValueKind != JsonValueKind.Object ||
                HasDuplicatePropertyNames(parent) ||
                !TryGetUniqueProperty(parent, DecodeSegment(segment), out JsonElement child) ||
                child.ValueKind != JsonValueKind.Object)
                return false;

            parent = child;
            if (reader.IsAtEnd)
                return true;
        }

        return false;
    }

    private static bool TryGetUniqueProperty(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        bool found = false;
        foreach (JsonProperty property in parent.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.Ordinal))
                continue;
            if (found)
                return false;

            value = property.Value;
            found = true;
        }

        return found;
    }

    private static bool HasDuplicatePropertyNames(JsonElement element)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
                return true;
        }

        return false;
    }

    private static bool PathsOverlap(string left, string right) =>
        IsRootPath(left) || IsRootPath(right) ||
        IsAncestorOrSelf(left, right) || IsAncestorOrSelf(right, left);

    private static bool IsAncestorOrSelf(string ancestor, string path) =>
        ancestor == path || (ancestor.Length > 0 &&
            path.StartsWith(ancestor, StringComparison.Ordinal) &&
            path.Length > ancestor.Length && path[ancestor.Length] == '/');

    private static bool TryCreateForwardMove(List<JsonElement> original, List<JsonElement> modified, string path, int first, out JsonObject? operation)
    {
        operation = null;
        if (original.Count > MaxReorderAnalysisLength || first >= original.Count - 1)
            return false;

        for (int target = first + 1; target < original.Count; target++)
        {
            if (!ElementsEqual(original[target], modified[target - 1]))
                return false;
            if (!ElementsEqual(original[first], modified[target]))
                continue;
            bool suffixMatches = true;
            for (int i = target + 1; i < original.Count; i++)
            {
                if (!ElementsEqual(original[i], modified[i]))
                {
                    suffixMatches = false;
                    break;
                }
            }
            if (suffixMatches)
            {
                operation = CreateMoveOperation(AppendIndex(path, target), AppendIndex(path, first));
                return true;
            }
        }
        return false;
    }

    private static List<JsonObject>? TryBuildArrayInsertionOrRemoval(JsonElement original, JsonElement modified, string path)
    {
        List<JsonElement> originalItems = original.EnumerateArray().ToList();
        List<JsonElement> modifiedItems = modified.EnumerateArray().ToList();
        int prefix = CountSharedPrefix(originalItems, modifiedItems);
        int suffix = CountSharedSuffix(originalItems, modifiedItems, prefix);
        var operations = new List<JsonObject>();

        if (modifiedItems.Count > originalItems.Count && prefix + suffix == originalItems.Count)
        {
            for (int i = prefix; i < modifiedItems.Count - suffix; i++)
            {
                operations.Add(CreateAddOperation(AppendIndex(path, i), ElementToNode(modifiedItems[i])));
            }
        }
        else if (originalItems.Count > modifiedItems.Count && prefix + suffix == modifiedItems.Count)
        {
            for (int i = 0; i < originalItems.Count - modifiedItems.Count; i++)
            {
                operations.Add(CreateRemoveOperation(AppendIndex(path, prefix)));
            }
        }
        else
        {
            return null;
        }

        return operations;
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (HasDuplicateProperties(item))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ElementsEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            if (left.ValueKind == JsonValueKind.Null && right.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var leftProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (JsonProperty property in left.EnumerateObject())
                {
                    leftProperties[property.Name] = property.Value;
                }

                int matched = 0;
                foreach (JsonProperty property in right.EnumerateObject())
                {
                    if (!leftProperties.TryGetValue(property.Name, out JsonElement leftValue))
                    {
                        return false;
                    }

                    if (!ElementsEqual(leftValue, property.Value))
                    {
                        return false;
                    }

                    matched++;
                }

                return matched == leftProperties.Count;
            }

            case JsonValueKind.Array:
            {
                List<JsonElement> leftItems = left.EnumerateArray().ToList();
                List<JsonElement> rightItems = right.EnumerateArray().ToList();

                if (leftItems.Count != rightItems.Count)
                {
                    return false;
                }

                for (int i = 0; i < leftItems.Count; i++)
                {
                    if (!ElementsEqual(leftItems[i], rightItems[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);

            case JsonValueKind.Number:
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);

            case JsonValueKind.True:
            case JsonValueKind.False:
                return left.GetBoolean() == right.GetBoolean();

            case JsonValueKind.Null:
                return true;

            default:
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
        }
    }

    private static int CountSharedPrefix(IReadOnlyList<JsonElement> original, IReadOnlyList<JsonElement> modified)
    {
        int comparisonLimit = Math.Min(original.Count, modified.Count);
        int prefixLength = 0;

        while (prefixLength < comparisonLimit && ElementsEqual(original[prefixLength], modified[prefixLength]))
        {
            prefixLength++;
        }

        return prefixLength;
    }

    private static int CountSharedSuffix(IReadOnlyList<JsonElement> original, IReadOnlyList<JsonElement> modified, int prefixLength)
    {
        int comparisonLimit = Math.Min(original.Count, modified.Count);
        if (prefixLength >= comparisonLimit)
        {
            return 0;
        }

        int suffixLength = 0;
        int originalIndex = original.Count - 1;
        int modifiedIndex = modified.Count - 1;

        while (suffixLength < comparisonLimit - prefixLength &&
               ElementsEqual(original[originalIndex - suffixLength], modified[modifiedIndex - suffixLength]))
        {
            suffixLength++;
        }

        return suffixLength;
    }

    private static bool TryEmitReorderOperations(List<JsonElement> original, List<JsonElement> modified, string path, List<JsonObject> operations, bool writeIndented)
    {
        if (original.Count == 0 || original.Count > MaxReorderAnalysisLength)
        {
            return false;
        }

        var workingElements = new List<JsonElement>(original);
        var workingFingerprints = new List<NodeFingerprint>(original.Count);
        foreach (JsonElement element in original)
        {
            workingFingerprints.Add(new NodeFingerprint(element));
        }

        var moveList = new List<(int From, int To)>();

        for (int targetIndex = 0; targetIndex < modified.Count; targetIndex++)
        {
            NodeFingerprint desiredFingerprint = new(modified[targetIndex]);

            if (targetIndex < workingElements.Count &&
                workingFingerprints[targetIndex].Equals(desiredFingerprint) &&
                ElementsEqual(workingElements[targetIndex], modified[targetIndex]))
            {
                continue;
            }

            int currentIndex = FindMatchingIndex(workingElements, workingFingerprints, modified[targetIndex], desiredFingerprint, targetIndex + 1);

            if (currentIndex < 0)
            {
                return false;
            }

            JsonElement elementToMove = workingElements[currentIndex];
            workingElements.RemoveAt(currentIndex);
            workingFingerprints.RemoveAt(currentIndex);

            workingElements.Insert(targetIndex, elementToMove);
            workingFingerprints.Insert(targetIndex, desiredFingerprint);
            moveList.Add((currentIndex, targetIndex));
        }

        if (moveList.Count == 0)
        {
            return false;
        }

        List<JsonObject> best = CreateReorderOperations(path, moveList, writeIndented);
        int bestSize = CalculatePatchSize(best, writeIndented);

        if (moveList.Count > 1)
        {
            workingElements = new List<JsonElement>(original);
            workingFingerprints = original.Select(element => new NodeFingerprint(element)).ToList();
            var reverseMoves = new List<(int From, int To)>();
            bool completed = true;
            for (int targetIndex = modified.Count - 1; targetIndex >= 0; targetIndex--)
            {
                NodeFingerprint desiredFingerprint = new(modified[targetIndex]);
                if (workingFingerprints[targetIndex].Equals(desiredFingerprint) &&
                    ElementsEqual(workingElements[targetIndex], modified[targetIndex]))
                {
                    continue;
                }

                int currentIndex = FindMatchingIndex(workingElements, workingFingerprints, modified[targetIndex], desiredFingerprint, 0);
                if (currentIndex < 0 || currentIndex >= targetIndex || reverseMoves.Count + 1 >= moveList.Count)
                {
                    completed = false;
                    break;
                }

                JsonElement elementToMove = workingElements[currentIndex];
                workingElements.RemoveAt(currentIndex);
                workingFingerprints.RemoveAt(currentIndex);
                workingElements.Insert(targetIndex, elementToMove);
                workingFingerprints.Insert(targetIndex, desiredFingerprint);
                reverseMoves.Add((currentIndex, targetIndex));
            }

            if (completed && reverseMoves.Count > 0)
            {
                List<JsonObject> alternative = CreateReorderOperations(path, reverseMoves, writeIndented);
                if (CalculatePatchSize(alternative, writeIndented) < bestSize)
                {
                    best = alternative;
                }
            }
        }

        operations.AddRange(best);
        return true;
    }

    private static List<JsonObject> CreateReorderOperations(string path, List<(int From, int To)> moveList, bool writeIndented)
    {
        var moveOperations = new List<JsonObject>(moveList.Count);
        foreach ((int from, int to) in moveList)
        {
            moveOperations.Add(CreateMoveOperation(AppendIndex(path, to), AppendIndex(path, from)));
        }

        // ld destinations are indexed before removal; mv destinations are indexed after removal.
        IReadOnlyList<(int From, int To)> listDiffMoves = moveList.Any(move => move.From < move.To)
            ? moveList.Select(move => (move.From, move.From < move.To ? move.To + 1 : move.To)).ToList()
            : moveList;
        JsonObject listDiffOperation = CreateListDiffOperation(path, listDiffMoves);
        int aggregateMoveSize = CalculatePatchSize(moveOperations, writeIndented);
        int listDiffSize = CalculatePatchSize(new[] { listDiffOperation }, writeIndented);

        if (listDiffSize < aggregateMoveSize)
        {
            return new List<JsonObject> { listDiffOperation };
        }

        return moveOperations;
    }

    private static int FindMatchingIndex(List<JsonElement> workingElements, List<NodeFingerprint> fingerprints, JsonElement target, NodeFingerprint targetFingerprint, int startIndex)
    {
        for (int i = startIndex; i < workingElements.Count; i++)
        {
            if (!fingerprints[i].Equals(targetFingerprint))
            {
                continue;
            }

            if (ElementsEqual(workingElements[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private readonly struct NodeFingerprint : IEquatable<NodeFingerprint>
    {
        private readonly JsonValueKind _kind;
        private readonly string? _text;
        private readonly bool? _boolean;
        public int TextLength => _text?.Length ?? 0;

        public NodeFingerprint(JsonElement element)
        {
            _kind = element.ValueKind;
            switch (_kind)
            {
                case JsonValueKind.String:
                    _text = element.GetString();
                    _boolean = null;
                    break;
                case JsonValueKind.Number:
                    _text = element.GetRawText();
                    _boolean = null;
                    break;
                case JsonValueKind.True:
                case JsonValueKind.False:
                    _boolean = element.GetBoolean();
                    _text = null;
                    break;
                case JsonValueKind.Null:
                    _text = null;
                    _boolean = null;
                    break;
                default:
                    _text = element.GetRawText();
                    _boolean = null;
                    break;
            }
        }

        public bool Equals(NodeFingerprint other)
        {
            if (_kind != other._kind)
            {
                return false;
            }

            return _kind switch
            {
                JsonValueKind.String or JsonValueKind.Number => string.Equals(_text, other._text, StringComparison.Ordinal),
                JsonValueKind.True or JsonValueKind.False => Nullable.Equals(_boolean, other._boolean),
                JsonValueKind.Null => true,
                _ => string.Equals(_text, other._text, StringComparison.Ordinal)
            };
        }

        public override bool Equals(object? obj) => obj is NodeFingerprint other && Equals(other);

        public override int GetHashCode()
        {
            return _kind switch
            {
                JsonValueKind.String or JsonValueKind.Number => HashCode.Combine(_kind, _text),
                JsonValueKind.True or JsonValueKind.False => HashCode.Combine(_kind, _boolean),
                JsonValueKind.Null => _kind.GetHashCode(),
                _ => HashCode.Combine(_kind, _text)
            };
        }
    }

    private static JsonNode ElementToNode(JsonElement element)
    {
        string rawText = element.GetRawText();
        JsonNode? node = JsonNode.Parse(rawText);
        return node ?? JsonValue.Create((object?)null)!;
    }

    private static int CalculatePatchSize(IEnumerable<JsonObject> operations, bool writeIndented, bool useUnicodeEncoding = false)
    {
        var array = new JsonArray();
        foreach (JsonObject operation in operations)
        {
            string path = operation[PathPropertyName]!.GetValue<string>();
            string op = operation[OpPropertyName]!.GetValue<string>();
            if (path.EndsWith("/", StringComparison.Ordinal) ||
                ((op == AddOperationCode || op == ReplaceOperationCode) && operation[ValuePropertyName] is null) ||
                !FitsPatchDepth(operation, 1))
            {
                return int.MaxValue;
            }
            array.Add(operation.DeepClone());
        }

        JsonSerializerOptions? options = useUnicodeEncoding
            ? (writeIndented ? UnicodeIndentedSerializerOptions : UnicodeSerializerOptions)
            : (writeIndented ? SerializerOptions : null);
        return Encoding.UTF8.GetByteCount(array.ToJsonString(options));
    }

    private static bool FitsPatchDepth(JsonNode? node, int parentDepth)
    {
        if (node is JsonObject obj)
        {
            int depth = parentDepth + 1;
            return depth <= MaxPatchDepth && obj.All(property => FitsPatchDepth(property.Value, depth));
        }
        if (node is JsonArray array)
        {
            int depth = parentDepth + 1;
            return depth <= MaxPatchDepth && array.All(item => FitsPatchDepth(item, depth));
        }
        return true;
    }

    private static void AppendTextDiffOperations(string path, string original, string modified, ICollection<JsonObject> operations, bool writeIndented)
    {
        int prefixLength = CountSharedStringPrefix(original, modified);
        if (prefixLength > 0 && prefixLength < original.Length &&
            char.IsHighSurrogate(original[prefixLength - 1]) && char.IsLowSurrogate(original[prefixLength]))
        {
            prefixLength--;
        }
        int suffixLength = CountSharedStringSuffix(original, modified, prefixLength);
        if (suffixLength > 0 &&
            ((original.Length > suffixLength && char.IsHighSurrogate(original[original.Length - suffixLength - 1]) &&
              char.IsLowSurrogate(original[original.Length - suffixLength])) ||
             (modified.Length > suffixLength && char.IsHighSurrogate(modified[modified.Length - suffixLength - 1]) &&
              char.IsLowSurrogate(modified[modified.Length - suffixLength]))))
        {
            suffixLength--;
        }

        int deleteLength = original.Length - prefixLength - suffixLength;
        int insertLength = modified.Length - prefixLength - suffixLength;
        string insertText = insertLength > 0 ? modified.Substring(prefixLength, insertLength) : string.Empty;

        JsonObject textDiffOperation = CreateTextDiffOperation(path, prefixLength, deleteLength, insertText);
        JsonObject replaceOperation = CreateReplaceOperation(path, JsonValue.Create(modified)!);

        int textDiffSize = CalculatePatchSize(new[] { textDiffOperation }, writeIndented);
        int replaceSize = CalculatePatchSize(new[] { replaceOperation }, writeIndented);
        List<JsonObject>? split = TrySplitTextDiff(path, original, modified, prefixLength, suffixLength);
        int splitSize = split is null ? int.MaxValue : CalculatePatchSize(split, writeIndented);
        if (split is not null && splitSize < Math.Min(textDiffSize, replaceSize))
        {
            const int maxOperations = 4;
            while (split.Count < maxOperations)
            {
                List<JsonObject>? best = null;
                int bestSize = splitSize;
                for (int i = 0; i < split.Count; i++)
                {
                    JsonObject payload = split[i][ValuePropertyName]!.AsObject();
                    int start = payload[TextDiffStartPropertyName]!.GetValue<int>();
                    int length = payload[TextDiffDeleteLengthPropertyName]!.GetValue<int>();
                    string insertion = payload[TextDiffInsertTextPropertyName]!.GetValue<string>();
                    if (length < 192 || insertion.Length < 192)
                        continue;
                    List<JsonObject>? nested = TrySplitTextDiff(path, original.Substring(start, length), insertion, 0, 0);
                    if (nested is null)
                        continue;
                    foreach (JsonObject operation in nested)
                        operation[ValuePropertyName]![TextDiffStartPropertyName] =
                            operation[ValuePropertyName]![TextDiffStartPropertyName]!.GetValue<int>() + start;
                    var candidate = new List<JsonObject>(split);
                    candidate.RemoveAt(i);
                    candidate.InsertRange(i, nested);
                    int size = CalculatePatchSize(candidate, writeIndented);
                    if (size < bestSize)
                    {
                        best = candidate;
                        bestSize = size;
                    }
                }
                if (best is null)
                    break;
                split = best;
                splitSize = bestSize;
            }
            foreach (JsonObject operation in split)
                operations.Add(operation);
        }
        else if (textDiffSize < replaceSize)
        {
            operations.Add(textDiffOperation);
        }
        else
        {
            operations.Add(replaceOperation);
        }
    }

    private static List<JsonObject>? TrySplitTextDiff(string path, string original, string modified, int prefix, int suffix)
    {
        const int probeLength = 32;
        const int maxProbes = 16;
        const int maxRegionLength = 16384;
        int originalEnd = original.Length - suffix;
        int modifiedEnd = modified.Length - suffix;
        int originalLength = originalEnd - prefix;
        int modifiedLength = modifiedEnd - prefix;
        if (originalLength < 192 || modifiedLength < 192 ||
            originalLength > maxRegionLength || modifiedLength > maxRegionLength)
            return null;

        int bestOriginal = 0, bestModified = 0, bestLength = 0;
        int stride = Math.Max(probeLength, (originalLength - probeLength) / maxProbes);
        for (int position = prefix; position + probeLength <= originalEnd && position < prefix + stride * maxProbes; position += stride)
        {
            int relativePosition = position - prefix;
            int match = relativePosition + probeLength <= modifiedLength &&
                original.AsSpan(position, probeLength).SequenceEqual(modified.AsSpan(position, probeLength))
                ? relativePosition
                : modified.AsSpan(prefix, modifiedLength).IndexOf(original.AsSpan(position, probeLength), StringComparison.Ordinal);
            if (match < 0)
                continue;
            int left = position, right = prefix + match, length = probeLength;
            while (left > prefix && right > prefix && original[left - 1] == modified[right - 1])
            {
                left--;
                right--;
                length++;
            }
            while (left + length < originalEnd && right + length < modifiedEnd &&
                   original[left + length] == modified[right + length])
                length++;
            if (length > bestLength)
                (bestOriginal, bestModified, bestLength) = (left, right, length);
        }

        if (bestLength < 128)
            return null;
        if ((bestOriginal > 0 && char.IsHighSurrogate(original[bestOriginal - 1]) && char.IsLowSurrogate(original[bestOriginal])) ||
            (bestModified > 0 && char.IsHighSurrogate(modified[bestModified - 1]) && char.IsLowSurrogate(modified[bestModified])))
        {
            bestOriginal++;
            bestModified++;
            bestLength--;
        }
        if ((bestOriginal + bestLength < original.Length && char.IsHighSurrogate(original[bestOriginal + bestLength - 1]) && char.IsLowSurrogate(original[bestOriginal + bestLength])) ||
            (bestModified + bestLength < modified.Length && char.IsHighSurrogate(modified[bestModified + bestLength - 1]) && char.IsLowSurrogate(modified[bestModified + bestLength])))
            bestLength--;

        int originalRight = bestOriginal + bestLength;
        int modifiedRight = bestModified + bestLength;
        return
        [
            CreateTextDiffOperation(path, originalRight, originalEnd - originalRight, modified.Substring(modifiedRight, modifiedEnd - modifiedRight)),
            CreateTextDiffOperation(path, prefix, bestOriginal - prefix, modified.Substring(prefix, bestModified - prefix))
        ];
    }

    private static JsonNode ParseJsonNode(string json, string parameterName) =>
        JsonNode.Parse(json) ?? throw new ArgumentException("Invalid JSON document.", parameterName);

    private static JsonArray ParsePatchArray(string jsonPatch)
    {
        JsonNode patchNode = ParseJsonNode(jsonPatch, nameof(jsonPatch));

        if (patchNode is JsonArray patchArray)
        {
            return patchArray;
        }

        throw new ArgumentException("Patch document must be a JSON array.", nameof(jsonPatch));
    }

    private static IEnumerable<PatchOperation> ToPatchOperations(JsonArray operations)
    {
        foreach (JsonNode? node in operations)
        {
            if (node is not JsonObject obj)
            {
                throw new InvalidOperationException("Patch operation must be a JSON object.");
            }

            string opCode = ReadRequiredString(obj, OpPropertyName);
            string path = ReadRequiredString(obj, PathPropertyName);
            obj.TryGetPropertyValue(ValuePropertyName, out JsonNode? valueNode);
            string? fromPath = ReadOptionalString(obj, FromPropertyName);

            yield return new PatchOperation(ParseOperationKind(opCode), path, valueNode, fromPath);
        }
    }

    private static string ReadRequiredString(JsonObject jsonObject, string propertyName)
    {
        if (!jsonObject.TryGetPropertyValue(propertyName, out JsonNode? valueNode) || valueNode is null)
        {
            throw new InvalidOperationException($"Patch operation missing '{propertyName}'.");
        }

        return valueNode.GetValue<string>();
    }

    private static string? ReadOptionalString(JsonObject jsonObject, string propertyName)
    {
        if (!jsonObject.TryGetPropertyValue(propertyName, out JsonNode? valueNode) || valueNode is null)
        {
            return null;
        }

        return valueNode.GetValue<string>();
    }

    private static int ReadRequiredInt(JsonObject jsonObject, string propertyName)
    {
        if (!jsonObject.TryGetPropertyValue(propertyName, out JsonNode? valueNode) || valueNode is null)
        {
            throw new InvalidOperationException($"Patch operation missing '{propertyName}'.");
        }

        return valueNode.GetValue<int>();
    }

    private static PatchOperationKind ParseOperationKind(string opCode) =>
        opCode switch
        {
            ReplaceOperationCode => PatchOperationKind.Replace,
            AddOperationCode => PatchOperationKind.Add,
            RemoveOperationCode => PatchOperationKind.Remove,
            TextDiffOperationCode => PatchOperationKind.TextDiff,
            TextRangeOperationCode => PatchOperationKind.TextRange,
            SharedArrayOperationCode => PatchOperationKind.SharedArray,
            MoveOperationCode => PatchOperationKind.Move,
            CopyOperationCode => PatchOperationKind.Copy,
            ListDiffOperationCode => PatchOperationKind.ListDiff,
            _ => throw new InvalidOperationException($"Unsupported operation '{opCode}'.")
        };

    private static void ApplyOperation(ref JsonNode? root, PatchOperation operation, TextRangeBudget rangeBudget, SharedArrayBudget arrayBudget)
    {
        switch (operation.Kind)
        {
            case PatchOperationKind.Replace:
                ApplyReplace(ref root, operation.Path, operation.Value);
                break;
            case PatchOperationKind.Add:
                ApplyAdd(ref root, operation.Path, operation.Value);
                break;
            case PatchOperationKind.Remove:
                ApplyRemove(ref root, operation.Path);
                break;
            case PatchOperationKind.TextDiff:
                ApplyTextDiff(ref root, operation.Path, operation.Value);
                break;
            case PatchOperationKind.TextRange:
                ApplyTextRange(ref root, operation.Path, operation.Value, rangeBudget);
                break;
            case PatchOperationKind.SharedArray:
                ApplyReplace(ref root, operation.Path, SharedObjectArrays.Decode(operation.Value, arrayBudget));
                break;
            case PatchOperationKind.Move:
                ApplyMove(ref root, operation.Path, operation.FromPath);
                break;
            case PatchOperationKind.Copy:
                ApplyCopy(ref root, operation.Path, operation.FromPath);
                break;
            case PatchOperationKind.ListDiff:
                ApplyListDiff(ref root, operation.Path, operation.Value);
                break;
            default:
                throw new InvalidOperationException($"Unsupported operation '{operation.Kind}'.");
        }
    }

    private static void ApplyReplace(ref JsonNode? root, string path, JsonNode? valueNode)
    {
        if (valueNode is null)
        {
            throw new InvalidOperationException("Replace operation requires a value.");
        }

        if (IsRootPath(path))
        {
            root = CloneNode(valueNode);
            return;
        }

        PathLocation location = ResolveParent(root, path);
        JsonNode clone = CloneNode(valueNode);

        switch (location)
        {
            case { Parent: JsonObject obj, PropertyName: { } property }:
                obj[property] = clone;
                return;
            case { Parent: JsonArray array, ArrayIndex: int index }:
                EnsureIndexInRange(index, array.Count - 1);
                array[index] = clone;
                return;
            default:
                throw new InvalidOperationException("Replace target not found.");
        }
    }

    private static void ApplyAdd(ref JsonNode? root, string path, JsonNode? valueNode)
    {
        if (valueNode is null)
        {
            throw new InvalidOperationException("Add operation requires a value.");
        }

        JsonNode clone = CloneNode(valueNode);

        if (IsRootPath(path))
        {
            root = clone;
            return;
        }

        PathLocation location = ResolveParent(root, path);

        switch (location)
        {
            case { Parent: JsonArray array, ArrayIndex: int index }:
                if ((uint)index > array.Count)
                {
                    throw new InvalidOperationException("Add index out of range.");
                }

                array.Insert(index, clone);
                return;

            case { Parent: JsonObject obj, PropertyName: { } propertyName }:
                if (!obj.TryGetPropertyValue(propertyName, out JsonNode? targetNode) || targetNode is null)
                {
                    obj[propertyName] = clone;
                    return;
                }

                if (targetNode is JsonArray targetArray)
                {
                    targetArray.Add(clone);
                    return;
                }

                obj[propertyName] = clone;
                return;

            default:
                throw new InvalidOperationException("Add target not found.");
        }
    }

    private static void ApplyRemove(ref JsonNode? root, string path)
    {
        if (IsRootPath(path))
        {
            throw new InvalidOperationException("Removing the root is not supported.");
        }

        PathLocation location = ResolveParent(root, path);

        switch (location)
        {
            case { Parent: JsonObject obj, PropertyName: { } property }:
                if (!obj.Remove(property))
                {
                    throw new InvalidOperationException("Remove target not found.");
                }

                return;

            case { Parent: JsonArray array, ArrayIndex: int index }:
                EnsureIndexInRange(index, array.Count - 1);
                array.RemoveAt(index);
                return;

            default:
                throw new InvalidOperationException("Remove target not found.");
        }
    }

    

    private static PathLocation ResolveParent(JsonNode? root, string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
        {
            throw new InvalidOperationException("Path must start with '/'.");
        }

        var reader = new PathReader(path);
        JsonNode? current = root;
        JsonNode? parent = null;
        ReadOnlySpan<char> finalSegment = default;

        while (reader.TryRead(out ReadOnlySpan<char> segment))
        {
            bool isLast = reader.IsAtEnd;
            if (isLast)
            {
                parent = current ?? throw new InvalidOperationException("Parent not found for path.");
                finalSegment = segment;
                break;
            }

            current = NavigateToChild(current, segment);
        }

        if (parent is null)
        {
            throw new InvalidOperationException("Invalid path – cannot resolve parent.");
        }

        if (parent is JsonObject)
        {
            string propertyName = DecodeSegment(finalSegment);
            return new PathLocation(parent, propertyName, null);
        }

        if (parent is JsonArray)
        {
            if (!TryParseIndex(finalSegment, out int index))
            {
                throw new InvalidOperationException("Array index expected in path.");
            }

            return new PathLocation(parent, null, index);
        }

        throw new InvalidOperationException("Path resolves to a value node without parent container.");
    }

    private static JsonNode NavigateToChild(JsonNode? current, ReadOnlySpan<char> segment)
    {
        if (current is JsonObject obj)
        {
            string key = DecodeSegment(segment);
            if (!obj.TryGetPropertyValue(key, out JsonNode? child) || child is null)
            {
                throw new InvalidOperationException($"Property '{key}' not found.");
            }

            return child;
        }

        if (current is JsonArray array)
        {
            if (!TryParseIndex(segment, out int index))
            {
                throw new InvalidOperationException("Array index expected in path.");
            }

            EnsureIndexInRange(index, array.Count - 1);
            return array[index] ?? throw new InvalidOperationException("Array element is null.");
        }

        throw new InvalidOperationException("Cannot navigate through a primitive value.");
    }

    private static JsonNode CloneNode(JsonNode? node) =>
        node is null ? JsonValue.Create((object?)null)! : node.DeepClone();

    private static JsonObject CreateReplaceOperation(string path, JsonNode value) => new()
    {
        [OpPropertyName] = ReplaceOperationCode,
        [PathPropertyName] = path,
        [ValuePropertyName] = value
    };

    private static JsonObject CreateAddOperation(string path, JsonNode value) => new()
    {
        [OpPropertyName] = AddOperationCode,
        [PathPropertyName] = path,
        [ValuePropertyName] = value
    };

    private static JsonObject CreateRemoveOperation(string path) => new()
    {
        [OpPropertyName] = RemoveOperationCode,
        [PathPropertyName] = path
    };

    private static JsonObject CreateTextDiffOperation(string path, int start, int deleteLength, string insertText)
    {
        var payload = new JsonObject
        {
            [TextDiffStartPropertyName] = start,
            [TextDiffDeleteLengthPropertyName] = deleteLength,
            [TextDiffInsertTextPropertyName] = insertText
        };

        return new JsonObject
        {
            [OpPropertyName] = TextDiffOperationCode,
            [PathPropertyName] = path,
            [ValuePropertyName] = payload
        };
    }

    private static JsonObject CreateMoveOperation(string path, string fromPath) => new()
    {
        [OpPropertyName] = MoveOperationCode,
        [PathPropertyName] = path,
        [FromPropertyName] = fromPath
    };

    private static JsonObject CreateCopyOperation(string path, string fromPath) => new()
    {
        [OpPropertyName] = CopyOperationCode,
        [PathPropertyName] = path,
        [FromPropertyName] = fromPath
    };

    private static JsonObject CreateListDiffOperation(string path, IReadOnlyList<(int From, int To)> moves)
    {
        var movesArray = new JsonArray();
        foreach ((int from, int to) in moves)
        {
            movesArray.Add(new JsonObject
            {
                [FromPropertyName] = from,
                [ListDiffMoveToPropertyName] = to
            });
        }

        var payload = new JsonObject
        {
            [ListDiffMovesPropertyName] = movesArray
        };

        return new JsonObject
        {
            [OpPropertyName] = ListDiffOperationCode,
            [PathPropertyName] = path,
            [ValuePropertyName] = payload
        };
    }

    private static void ApplyTextDiff(ref JsonNode? root, string path, JsonNode? valueNode)
    {
        TextDiffInstruction instruction = ParseTextDiffPayload(valueNode);

        if (IsRootPath(path))
        {
            string current = RequireStringValue(root);
            string updated = ApplyTextMutation(current, instruction);
            root = JsonValue.Create(updated)!;
            return;
        }

        PathLocation location = ResolveParent(root, path);

        switch (location)
        {
            case { Parent: JsonObject obj, PropertyName: { } property }:
                if (!obj.TryGetPropertyValue(property, out JsonNode? targetNode) || targetNode is null)
                {
                    throw new InvalidOperationException("Text diff target not found.");
                }

                string currentValue = RequireStringValue(targetNode);
                string updatedValue = ApplyTextMutation(currentValue, instruction);
                obj[property] = JsonValue.Create(updatedValue);
                return;

            case { Parent: JsonArray array, ArrayIndex: int index }:
                EnsureIndexInRange(index, array.Count - 1);
                JsonNode? elementNode = array[index];
                string elementValue = RequireStringValue(elementNode);
                string updatedElement = ApplyTextMutation(elementValue, instruction);
                array[index] = JsonValue.Create(updatedElement);
                return;

            default:
                throw new InvalidOperationException("Text diff target not found.");
        }
    }

    private static void ApplyTextRange(ref JsonNode? root, string path, JsonNode? valueNode, TextRangeBudget budget)
    {
        string source = RequireStringValue(ResolveNode(root, path));
        string result = TextRanges.Apply(source, valueNode, budget);
        ApplyReplace(ref root, path, JsonValue.Create(result));
    }

    private static void ApplyMove(ref JsonNode? root, string path, string? fromPath)
    {
        if (string.IsNullOrEmpty(fromPath))
        {
            throw new InvalidOperationException("Move operation requires an 'f' path.");
        }

        JsonNode? nodeToMove = ExtractNode(ref root, fromPath);
        InsertNodeAtPath(ref root, path, nodeToMove, cloneValue: false);
    }

    private static void ApplyCopy(ref JsonNode? root, string path, string? fromPath)
    {
        if (string.IsNullOrEmpty(fromPath))
        {
            throw new InvalidOperationException("Copy operation requires an 'f' path.");
        }

        JsonNode? sourceNode = ResolveNode(root, fromPath);
        JsonNode? nodeToInsert = sourceNode?.DeepClone();
        InsertNodeAtPath(ref root, path, nodeToInsert, cloneValue: false);
    }

    private static void ApplyListDiff(ref JsonNode? root, string path, JsonNode? valueNode)
    {
        if (valueNode is not JsonObject payload)
        {
            throw new InvalidOperationException("List diff operation requires an object payload.");
        }

        JsonNode? target = ResolveNode(root, path);
        if (target is not JsonArray targetArray)
        {
            throw new InvalidOperationException("List diff target must be an array.");
        }

        if (!payload.TryGetPropertyValue(ListDiffMovesPropertyName, out JsonNode? movesNode) || movesNode is null)
        {
            throw new InvalidOperationException("List diff payload must include an 'm' array.");
        }

        if (movesNode is not JsonArray movesArray)
        {
            throw new InvalidOperationException("List diff 'm' must be an array.");
        }

        foreach (JsonNode? moveNode in movesArray)
        {
            if (moveNode is not JsonObject moveObject)
            {
                throw new InvalidOperationException("List diff move entries must be objects.");
            }

            int from = ReadRequiredInt(moveObject, FromPropertyName);
            int to = ReadRequiredInt(moveObject, ListDiffMoveToPropertyName);

            MoveWithinArray(targetArray, from, to);
        }
    }

    private static JsonNode? ExtractNode(ref JsonNode? root, string path)
    {
        if (IsRootPath(path))
        {
            throw new InvalidOperationException("Moving from the root is not supported.");
        }

        PathLocation location = ResolveParent(root, path);

        switch (location)
        {
            case { Parent: JsonObject obj, PropertyName: { } property }:
                if (!obj.TryGetPropertyValue(property, out JsonNode? value))
                {
                    throw new InvalidOperationException("Move source not found.");
                }

                obj.Remove(property);
                return value;

            case { Parent: JsonArray array, ArrayIndex: int index }:
                EnsureIndexInRange(index, array.Count - 1);
                JsonNode? element = array[index];
                array.RemoveAt(index);
                return element;

            default:
                throw new InvalidOperationException("Move source not found.");
        }
    }

    private static void InsertNodeAtPath(ref JsonNode? root, string path, JsonNode? value, bool cloneValue)
    {
        JsonNode? nodeToInsert = cloneValue ? value?.DeepClone() : value;

        if (IsRootPath(path))
        {
            root = nodeToInsert;
            return;
        }

        PathLocation location = ResolveParent(root, path);

        switch (location)
        {
            case { Parent: JsonArray array, ArrayIndex: int index }:
                if ((uint)index > array.Count)
                {
                    throw new InvalidOperationException("Target array index out of range.");
                }

                array.Insert(index, nodeToInsert);
                return;

            case { Parent: JsonObject obj, PropertyName: { } propertyName }:
                if (!obj.TryGetPropertyValue(propertyName, out JsonNode? targetNode) || targetNode is null)
                {
                    obj[propertyName] = nodeToInsert;
                    return;
                }

                if (targetNode is JsonArray targetArray)
                {
                    targetArray.Add(nodeToInsert);
                    return;
                }

                obj[propertyName] = nodeToInsert;
                return;

            default:
                throw new InvalidOperationException("Move target not found.");
        }
    }

    private static JsonNode? ResolveNode(JsonNode? root, string path)
    {
        if (IsRootPath(path))
        {
            return root;
        }

        var reader = new PathReader(path);
        JsonNode? current = root;

        while (reader.TryRead(out ReadOnlySpan<char> segment))
        {
            if (segment.Length == 0 && reader.IsAtEnd && (path.Length == 0 || path[^1] != '/'))
            {
                break;
            }

            if (reader.IsAtEnd && path[^1] != '/')
            {
                if (current is JsonObject obj)
                {
                    string name = DecodeSegment(segment);
                    if (!obj.TryGetPropertyValue(name, out JsonNode? value))
                        throw new InvalidOperationException($"Property '{name}' not found.");
                    return value;
                }
                if (current is JsonArray array && TryParseIndex(segment, out int index))
                {
                    EnsureIndexInRange(index, array.Count - 1);
                    return array[index];
                }
            }
            current = NavigateToChild(current, segment);
        }

        return current;
    }

    private static void MoveWithinArray(JsonArray array, int from, int to)
    {
        int count = array.Count;
        if (from < 0 || from >= count)
        {
            throw new InvalidOperationException("List diff move source index out of range.");
        }

        if (to < 0 || to > count)
        {
            throw new InvalidOperationException("List diff move target index out of range.");
        }

        if (from == to)
        {
            return;
        }

        JsonNode? element = array[from];
        array.RemoveAt(from);

        int targetIndex = to;
        if (from < to)
        {
            targetIndex--;
        }

        if (targetIndex < 0 || targetIndex > array.Count)
        {
            throw new InvalidOperationException("List diff move target index out of range.");
        }

        array.Insert(targetIndex, element);
    }

    private static TextDiffInstruction ParseTextDiffPayload(JsonNode? valueNode)
    {
        if (valueNode is not JsonObject payload)
        {
            throw new InvalidOperationException("Text diff operation requires an object payload.");
        }

        int start = ReadRequiredInt(payload, TextDiffStartPropertyName);
        int deleteLength = ReadRequiredInt(payload, TextDiffDeleteLengthPropertyName);
        string insertText = ReadRequiredString(payload, TextDiffInsertTextPropertyName);

        if (start < 0)
        {
            throw new InvalidOperationException("Text diff 's' must be non-negative.");
        }

        if (deleteLength < 0)
        {
            throw new InvalidOperationException("Text diff 'dl' must be non-negative.");
        }

        return new TextDiffInstruction(start, deleteLength, insertText);
    }

    private static string ApplyTextMutation(string original, TextDiffInstruction instruction)
    {
        if (instruction.Start > original.Length)
        {
            throw new InvalidOperationException("Text diff start index out of range.");
        }

        if (instruction.DeleteLength > original.Length - instruction.Start)
        {
            throw new InvalidOperationException("Text diff delete length out of range.");
        }

        ReadOnlySpan<char> prefix = original.AsSpan(0, instruction.Start);
        ReadOnlySpan<char> suffix = original.AsSpan(instruction.Start + instruction.DeleteLength);

        return string.Concat(prefix, instruction.InsertText, suffix);
    }

    private static string RequireStringValue(JsonNode? node)
    {
        if (TryGetStringValue(node, out string value))
        {
            return value;
        }

        throw new InvalidOperationException("Text diff target must be a string value.");
    }

    private static bool TryGetStringValue(JsonNode? node, out string value)
    {
        if (node is JsonValue jsonValue && jsonValue.TryGetValue(out string? stringValue) && stringValue is not null)
        {
            value = stringValue;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static int CountSharedStringPrefix(string original, string modified)
    {
        int limit = Math.Min(original.Length, modified.Length);
        int index = 0;

        while (index < limit && original[index] == modified[index])
        {
            index++;
        }

        return index;
    }

    private static int CountSharedStringSuffix(string original, string modified, int prefixLength)
    {
        int originalRemaining = original.Length - prefixLength;
        int modifiedRemaining = modified.Length - prefixLength;
        int limit = Math.Min(originalRemaining, modifiedRemaining);

        int suffix = 0;
        while (suffix < limit && original[original.Length - 1 - suffix] == modified[modified.Length - 1 - suffix])
        {
            suffix++;
        }

        return suffix;
    }

    private readonly struct TextDiffInstruction
    {
        public TextDiffInstruction(int start, int deleteLength, string insertText)
        {
            Start = start;
            DeleteLength = deleteLength;
            InsertText = insertText;
        }

        public int Start { get; }
        public int DeleteLength { get; }
        public string InsertText { get; }
    }

    private static void EnsureIndexInRange(int index, int maxIndex)
    {
        if (index < 0 || index > maxIndex)
        {
            throw new InvalidOperationException("Array index out of range.");
        }
    }

    private static string AppendPath(string basePath, string segment)
    {
        string escaped = EscapeSegment(segment);
        return string.IsNullOrEmpty(basePath)
            ? "/" + escaped
            : $"{basePath}/{escaped}";
    }

    private static string AppendIndex(string basePath, int index)
    {
        string indexSegment = index.ToString(CultureInfo.InvariantCulture);
        return AppendPath(basePath, indexSegment);
    }

    private static string EscapeSegment(string segment)
    {
        if (segment.Length == 0)
        {
            return segment;
        }

        bool needsEscaping = false;
        for (int i = 0; i < segment.Length; i++)
        {
            if (segment[i] is '~' or '/')
            {
                needsEscaping = true;
                break;
            }
        }

        if (!needsEscaping)
        {
            return segment;
        }

        Span<char> buffer = segment.Length <= 64 ? stackalloc char[segment.Length * 2] : new char[segment.Length * 2];
        int outputIndex = 0;
        foreach (char c in segment)
        {
            switch (c)
            {
                case '~':
                    buffer[outputIndex++] = '~';
                    buffer[outputIndex++] = '0';
                    break;
                case '/':
                    buffer[outputIndex++] = '~';
                    buffer[outputIndex++] = '1';
                    break;
                default:
                    buffer[outputIndex++] = c;
                    break;
            }
        }

        return new string(buffer[..outputIndex]);
    }

    private static string DecodeSegment(ReadOnlySpan<char> span)
    {
        if (span.Length == 0)
        {
            return string.Empty;
        }

        int tildeIndex = span.IndexOf('~');
        if (tildeIndex < 0)
        {
            return span.ToString();
        }

        Span<char> buffer = span.Length <= 64 ? stackalloc char[span.Length] : new char[span.Length];
        int outputIndex = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '~')
            {
                if (i + 1 >= span.Length)
                {
                    throw new InvalidOperationException("Invalid escape sequence in path.");
                }

                char escape = span[++i];
                buffer[outputIndex++] = escape switch
                {
                    '0' => '~',
                    '1' => '/',
                    _ => throw new InvalidOperationException("Invalid escape sequence in path.")
                };
            }
            else
            {
                buffer[outputIndex++] = c;
            }
        }

        return new string(buffer[..outputIndex]);
    }

    private static bool TryParseIndex(ReadOnlySpan<char> span, out int index)
    {
        if (span.Length == 0)
        {
            index = default;
            return false;
        }

        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    private static bool IsRootPath(string path) => string.IsNullOrEmpty(path) || path == "/";
}
