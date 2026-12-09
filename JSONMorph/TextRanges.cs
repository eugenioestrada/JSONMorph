using System.Text;
using System.Text.Json.Nodes;

namespace JSONMorph;

internal sealed class TextRangeBudget
{
    private const int MaxWork = 1_000_000;
    private int _work;
    private int _segments;

    public bool Spend(int work, int segments = 0)
    {
        if (work < 0 || segments < 0 || work > MaxWork - _work || segments > 4096 - _segments)
            return false;
        _work += work;
        _segments += segments;
        return true;
    }
}

internal static class TextRanges
{
    private const int MaxLength = 65536;
    private const int MaxSegments = 256;
    private const int AnchorLength = 8;
    private const int MinRangeLength = 12;
    private const int MaxCandidates = 16;

    internal static JsonObject? TryGenerate(string path, string source, string target, TextRangeBudget budget)
    {
        if (source.Length > MaxLength || target.Length > MaxLength)
            return null;

        var index = new Dictionary<ulong, List<int>>();
        for (int position = 0; position <= source.Length - AnchorLength; position++)
        {
            if (SplitsSurrogate(source, position) || SplitsSurrogate(source, position + AnchorLength))
                continue;
            if (!budget.Spend(AnchorLength))
                return null;
            ulong hash = Hash(source.AsSpan(position, AnchorLength));
            if (!index.TryGetValue(hash, out List<int>? positions))
                index.Add(hash, positions = []);
            if (positions.Count < MaxCandidates)
                positions.Add(position);
        }

        var parts = new JsonArray();
        int targetPosition = 0;
        int literalStart = 0;
        while (targetPosition <= target.Length - AnchorLength)
        {
            if (SplitsSurrogate(target, targetPosition) || SplitsSurrogate(target, targetPosition + AnchorLength))
            {
                targetPosition++;
                continue;
            }
            if (!budget.Spend(AnchorLength))
                return null;
            int bestStart = -1;
            int bestLength = 0;
            if (index.TryGetValue(Hash(target.AsSpan(targetPosition, AnchorLength)), out List<int>? positions))
            {
                foreach (int candidate in positions)
                {
                    if (!budget.Spend(AnchorLength))
                        return null;
                    if (!source.AsSpan(candidate, AnchorLength).SequenceEqual(target.AsSpan(targetPosition, AnchorLength)))
                        continue;
                    int length = AnchorLength;
                    while (candidate + length < source.Length && targetPosition + length < target.Length)
                    {
                        if (!budget.Spend(1))
                            return null;
                        if (source[candidate + length] != target[targetPosition + length])
                            break;
                        length++;
                    }
                    if (SplitsSurrogate(source, candidate + length) || SplitsSurrogate(target, targetPosition + length))
                        length--;
                    if (length > bestLength)
                    {
                        bestStart = candidate;
                        bestLength = length;
                    }
                }
            }
            if (bestLength < MinRangeLength)
            {
                targetPosition++;
                continue;
            }
            if (targetPosition > literalStart)
                parts.Add(new JsonObject { ["t"] = target[literalStart..targetPosition] });
            parts.Add(new JsonObject { ["r"] = new JsonArray(bestStart, bestLength) });
            if (parts.Count > MaxSegments)
                return null;
            targetPosition += bestLength;
            literalStart = targetPosition;
        }
        if (literalStart < target.Length)
            parts.Add(new JsonObject { ["t"] = target[literalStart..] });
        if (parts.Count > MaxSegments)
            return null;

        return new JsonObject
        {
            ["op"] = "h5",
            ["p"] = path,
            ["v"] = new JsonObject { ["version"] = 1, ["parts"] = parts }
        };
    }

    internal static string Apply(string source, JsonNode? value, TextRangeBudget budget)
    {
        if (source.Length > MaxLength || value is not JsonObject payload || payload.Count != 2 ||
            !payload.TryGetPropertyValue("version", out JsonNode? version) || !TryInt(version, out int number) || number != 1 ||
            !payload.TryGetPropertyValue("parts", out JsonNode? partsNode) || partsNode is not JsonArray parts ||
            parts.Count > MaxSegments || !budget.Spend(source.Length + 1, parts.Count))
            throw new InvalidOperationException("Invalid or oversized H5 payload.");

        var output = new StringBuilder();
        foreach (JsonNode? node in parts)
        {
            if (node is not JsonObject part || part.Count != 1)
                throw new InvalidOperationException("Invalid H5 segment.");
            if (part.TryGetPropertyValue("r", out JsonNode? rangeNode))
            {
                if (rangeNode is not JsonArray range || range.Count != 2 ||
                    !TryInt(range[0], out int start) || !TryInt(range[1], out int length) ||
                    start < 0 || length <= 0 || start > source.Length - length ||
                    SplitsSurrogate(source, start) || SplitsSurrogate(source, start + length))
                    throw new InvalidOperationException("Invalid UTF-16 source range.");
                AppendBounded(output, source.AsSpan(start, length), budget);
            }
            else if (part.TryGetPropertyValue("t", out JsonNode? textNode) &&
                     textNode is JsonValue textValue && textValue.TryGetValue<string>(out string? text) && text is not null &&
                     text.Length <= MaxLength - output.Length && IsWellFormed(text))
            {
                AppendBounded(output, text.AsSpan(), budget);
            }
            else
                throw new InvalidOperationException("Invalid H5 literal.");
        }
        return output.ToString();
    }

    private static void AppendBounded(StringBuilder output, ReadOnlySpan<char> text, TextRangeBudget budget)
    {
        if (text.Length > MaxLength - output.Length || !budget.Spend(text.Length))
            throw new InvalidOperationException("H5 output or work limit exceeded.");
        output.Append(text);
    }

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        return node is JsonValue json && json.TryGetValue(out value);
    }

    private static bool IsWellFormed(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (++i >= value.Length || !char.IsLowSurrogate(value[i]))
                    return false;
            }
            else if (char.IsLowSurrogate(value[i]))
                return false;
        }
        return true;
    }

    private static bool SplitsSurrogate(string value, int boundary) =>
        boundary > 0 && boundary < value.Length &&
        char.IsHighSurrogate(value[boundary - 1]) && char.IsLowSurrogate(value[boundary]);

    private static ulong Hash(ReadOnlySpan<char> value)
    {
        ulong hash = 14695981039346656037;
        foreach (char character in value)
            hash = unchecked((hash ^ character) * 1099511628211);
        return hash;
    }
}
