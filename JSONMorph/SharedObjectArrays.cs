using System.Text.Json.Nodes;

namespace JSONMorph;

internal sealed class SharedArrayBudget
{
    private const long MaxWork = 1_000_000;
    private long _work;

    internal bool Spend(int rows, IReadOnlyList<string> keys)
    {
        if (rows < 1 || rows > 8192 || keys.Count < 1 || keys.Count > 256)
            return false;
        long characters = 0;
        foreach (string key in keys)
        {
            if (key.Length > 1024)
                return false;
            characters += key.Length;
        }
        long work = rows * (characters + keys.Count + 1);
        if (work > MaxWork - _work)
            return false;
        _work += work;
        return true;
    }
}

internal static class SharedObjectArrays
{
    internal static JsonObject? TryEncode(JsonObject operation, SharedArrayBudget budget)
    {
        if (operation["v"] is not JsonArray source || source.Count == 0 || source[0] is not JsonObject first)
            return null;
        string[] keys = first.Select(property => property.Key).ToArray();
        if (!budget.Spend(source.Count, keys))
            return null;

        var values = new JsonArray();
        foreach (JsonNode? item in source)
        {
            if (item is not JsonObject obj || obj.Count != keys.Length ||
                !obj.Select(property => property.Key).SequenceEqual(keys, StringComparer.Ordinal))
                return null;
            foreach (string key in keys)
                values.Add(obj[key]?.DeepClone());
        }
        var names = new JsonArray();
        foreach (string key in keys)
            names.Add(key);
        return new JsonObject
        {
            ["op"] = "ar",
            ["p"] = operation["p"]!.GetValue<string>(),
            ["v"] = new JsonObject { ["version"] = 1, ["keys"] = names, ["values"] = values }
        };
    }

    internal static JsonArray Decode(JsonNode? value, SharedArrayBudget budget)
    {
        if (value is not JsonObject payload || payload.Count != 3 ||
            payload["version"] is not JsonValue version || !version.TryGetValue<int>(out int number) || number != 1 ||
            payload["keys"] is not JsonArray names || payload["values"] is not JsonArray values ||
            names.Count == 0 || names.Count > 256 || values.Count == 0 ||
            values.Count % names.Count != 0 || values.Count / names.Count > 8192)
            throw new InvalidOperationException("Invalid shared-array payload.");

        var keys = new List<string>(names.Count);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonNode? name in names)
        {
            if (name is not JsonValue keyValue || !keyValue.TryGetValue<string>(out string? key) ||
                key is null || !unique.Add(key))
                throw new InvalidOperationException("Invalid shared-array key.");
            keys.Add(key);
        }
        int rows = values.Count / keys.Count;
        if (!budget.Spend(rows, keys))
            throw new InvalidOperationException("Shared-array work limit exceeded.");
        var result = new JsonArray();
        for (int row = 0; row < rows; row++)
        {
            var obj = new JsonObject();
            for (int i = 0; i < keys.Count; i++)
                obj.Add(keys[i], values[row * keys.Count + i]?.DeepClone());
            result.Add(obj);
        }
        return result;
    }
}
