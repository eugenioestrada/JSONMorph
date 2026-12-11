using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class CompressionTests
{
    [TestMethod]
    public void OptInIsSmallerAndReplaysExactlyWithoutChangingDefaults()
    {
        string after = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["a/b~"] = new[] { new { text = string.Concat(Enumerable.Repeat("abc😀<>", 1000)) } }
        });
        foreach (bool indented in new[] { false, true })
        foreach (bool ranges in new[] { false, true })
        foreach (bool unicode in new[] { false, true })
        foreach (bool arrays in new[] { false, true })
        {
            string baseline = JsonMorph.GeneratePatch("{}", after, indented, ranges, unicode, arrays);
            string compressed = JsonMorph.GeneratePatch("{}", after, indented, ranges, unicode, arrays, true);
            Assert.AreEqual(baseline, JsonMorph.GeneratePatch("{}", after, indented, ranges, unicode, arrays, false));
            Assert.StartsWith("{", compressed);
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(baseline), Encoding.UTF8.GetByteCount(compressed));
            Assert.AreEqual(baseline, DecodeForTest(compressed));
            Assert.AreEqual(JsonMorph.ApplyPatch("{}", baseline, indented), JsonMorph.ApplyPatch("{}", compressed, indented));
            Assert.AreEqual(JsonMorph.ApplyPatch("{}", baseline, expectedBaseJson: "{}"),
                JsonMorph.ApplyPatch("{}", compressed, expectedBaseJson: "{}"));
        }
        Assert.AreEqual(JsonMorph.GeneratePatch("{}", after), JsonMorph.GeneratePatch("{}", after, true, false, false, false, false));
    }

    [TestMethod]
    public void CompressionComposesWithGeneratedSharedArraysAndTextRanges()
    {
        string Block(int seed)
        {
            var random = new Random(seed);
            return new string(Enumerable.Range(0, 700).Select(_ => (char)('a' + random.Next(26))).ToArray());
        }
        string a = Block(1), b = Block(2), c = Block(3);
        object[] items = Enumerable.Range(0, 20).Select(i => (object)new
        {
            longPropertyName = i,
            anotherLongProperty = (string?)null,
            nestedPropertyName = new object[] { i, true, new { z = "😀" } }
        }).ToArray();
        string before = JsonSerializer.Serialize(new { text = a + b + c, items = Array.Empty<object>() });
        string after = JsonSerializer.Serialize(new { text = c + a + b + a, items });
        foreach (bool indented in new[] { false, true })
        foreach (bool ranges in new[] { false, true })
        foreach (bool unicode in new[] { false, true })
        foreach (bool arrays in new[] { false, true })
        {
            string baseline = JsonMorph.GeneratePatch(before, after, indented, ranges, unicode, arrays);
            string compressed = JsonMorph.GeneratePatch(before, after, indented, ranges, unicode, arrays, true);
            Assert.AreEqual(baseline, JsonMorph.GeneratePatch(before, after, indented, ranges, unicode, arrays, false));
            Assert.StartsWith("{", compressed);
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(baseline), Encoding.UTF8.GetByteCount(compressed));
            Assert.AreEqual(baseline, DecodeForTest(compressed));
            Assert.AreEqual(JsonMorph.ApplyPatch(before, baseline, false), JsonMorph.ApplyPatch(before, compressed, false));
            if (ranges)
                Assert.Contains("\"h5\"", baseline);
            if (arrays)
                Assert.Contains("\"ar\"", baseline);
        }
    }

    [TestMethod]
    public void SmallOrOversizedPatchesRemainLegacyAndSequencesMixFormats()
    {
        byte[] random = new byte[256];
        new Random(42).NextBytes(random);
        string incompressible = JsonSerializer.Serialize(Convert.ToBase64String(random));
        foreach (string after in new[] { "{}", """{"a":1}""", incompressible, JsonSerializer.Serialize(new string('x', 4 * 1024 * 1024)) })
            Assert.AreEqual(JsonMorph.GeneratePatch("{}", after, false),
                JsonMorph.GeneratePatch("{}", after, false, false, false, false, true));
        const string legacy = """[{"op":"a","p":"/list","v":2}]""";
        string envelope = Wrap("""[{"op":"a","p":"/list","v":[1]}]""");
        Assert.AreEqual("""{"list":[1,2]}""", JsonMorph.ApplyPatches("{}", new[] { envelope, legacy }, false));
        const string ranges = """[{"op":"h5","p":"","v":{"version":1,"parts":[{"t":"x"}]}}]""";
        Assert.AreEqual("\"x\"", JsonMorph.ApplyPatch("\"a\"", Wrap(ranges), false));
    }

    [TestMethod]
    public void RejectsInvalidMetadataBase64AndIntegrity()
    {
        string valid = Wrap("[]");
        string[] mutations =
        [
            Change(valid, "jm", JsonValue.Create(2)), Change(valid, "jm", JsonValue.Create("1")),
            Change(valid, "codec", JsonValue.Create("gzip")), Change(valid, "bytes", JsonValue.Create(0)),
            Change(valid, "bytes", JsonValue.Create(3)), Change(valid, "bytes", JsonValue.Create("2")),
            Change(valid, "bytes", JsonValue.Create(4 * 1024 * 1024 + 1)),
            Change(valid, "sha256", JsonValue.Create(new string('0', 64))),
            Change(valid, "sha256", JsonValue.Create(new string('z', 64))),
            Change(valid, "data", JsonValue.Create("!!!!")), Change(valid, "data", null),
            Change(valid, "extra", JsonValue.Create(1)), valid.Replace("\"jm\":1", "\"jm\":1,\"jm\":1"),
            valid.Replace("\"codec\":\"br\",", ""), valid.Replace("\"jm\":1,", "")
        ];
        foreach (string patch in mutations)
            Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", patch));
        var node = JsonNode.Parse(valid)!.AsObject();
        string data = node["data"]!.GetValue<string>();
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", Change(valid, "data", JsonValue.Create(" " + data))));
        byte[] bytes = Convert.FromBase64String(data);
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", WithData(valid, bytes[..^1])));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", WithData(valid, [.. bytes, 0])));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", WithData(valid, [.. bytes, .. bytes])));
        bytes[0] ^= 0xff;
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", WithData(valid, bytes)));
    }

    [TestMethod]
    public void RejectsRecursionInvalidUtf8BombsAndExcessiveSequenceWork()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", Wrap(Wrap("[]"))));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", Wrap("{}")));
        Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("{}", WrapBytes([91, 255, 93])));
        string largePatch = "[]" + new string(' ', 4 * 1024 * 1024 - 2);
        string largeEnvelope = Wrap(largePatch);
        Assert.AreEqual("{}", JsonMorph.ApplyPatch("{}", largeEnvelope, false));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatch("{}", Change(largeEnvelope, "bytes", JsonValue.Create(128))));
        Assert.AreEqual("{}", JsonMorph.ApplyPatches("{}", Enumerable.Repeat(largeEnvelope, 4), false));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatches("{}", Enumerable.Repeat(largeEnvelope, 5), false));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatch("{}", "{" + new string(' ', 6 * 1024 * 1024)));
        string deepPatch = """[{"op":"rp","p":"","v":""" + new string('[', 64) + "0" + new string(']', 64) + "}]";
        Assert.Throws<JsonException>(() => JsonMorph.ApplyPatch("{}", Wrap(deepPatch)));
        string emptyEnvelope = Wrap("[]");
        Assert.AreEqual("{}", JsonMorph.ApplyPatches("{}", Enumerable.Repeat(emptyEnvelope, 4096), false));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatches("{}", Enumerable.Repeat(emptyEnvelope, 4097), false));
        string paddedEnvelope = emptyEnvelope.Insert(1, new string(' ', 6 * 1024 * 1024 - emptyEnvelope.Length));
        Assert.AreEqual("{}", JsonMorph.ApplyPatches("{}", Enumerable.Repeat(paddedEnvelope, 2), false));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            JsonMorph.ApplyPatches("{}", Enumerable.Repeat(paddedEnvelope, 3), false));
    }

    private static string Wrap(string patch) => WrapBytes(Encoding.UTF8.GetBytes(patch));

    private static string WrapBytes(byte[] bytes)
    {
        using var stream = new MemoryStream();
        using (var encoder = new BrotliStream(stream, CompressionLevel.Optimal, true)) encoder.Write(bytes);
        return JsonSerializer.Serialize(new { jm = 1, codec = "br", bytes = bytes.Length,
            sha256 = Convert.ToHexString(SHA256.HashData(bytes)), data = Convert.ToBase64String(stream.ToArray()) });
    }

    private static string Change(string envelope, string field, JsonNode? value)
    {
        var node = JsonNode.Parse(envelope)!.AsObject();
        node[field] = value;
        return node.ToJsonString();
    }

    private static string WithData(string envelope, byte[] bytes) => Change(envelope, "data", JsonValue.Create(Convert.ToBase64String(bytes)));

    private static string DecodeForTest(string envelope)
    {
        byte[] bytes = Convert.FromBase64String(JsonNode.Parse(envelope)!["data"]!.GetValue<string>());
        using var decoder = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var reader = new StreamReader(decoder, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
