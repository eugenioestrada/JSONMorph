using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace UnitTests;

internal static class PatchTestHelpers
{
    internal static JsonArray ParseOperations(string patch)
    {
        JsonNode node = JsonNode.Parse(patch)!;
        if (node is JsonArray array)
            return array;
        byte[] bytes = Convert.FromBase64String(node["data"]!.GetValue<string>());
        using var decoder = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var reader = new StreamReader(decoder, Encoding.UTF8);
        return JsonNode.Parse(reader.ReadToEnd())!.AsArray();
    }
}
