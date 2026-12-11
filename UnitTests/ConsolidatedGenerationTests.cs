using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class ConsolidatedGenerationTests
{
    [TestMethod]
    public void PreviousOverloadsRemainCallableButFlagsDoNotChangeGeneration()
    {
        string before = """{"text":"old"}""";
        string after = JsonSerializer.Serialize(new { text = string.Concat(Enumerable.Repeat("café<&>", 80)) });
        foreach (bool indented in new[] { false, true })
        {
            string expected = JsonMorph.GeneratePatch(before, after, indented);
            for (int count = 1; count <= 4; count++)
            {
                MethodInfo method = typeof(JsonMorph).GetMethod(nameof(JsonMorph.GeneratePatch),
                    [typeof(string), typeof(string), .. Enumerable.Repeat(typeof(bool), count + 1)])!;
                Assert.IsNotNull(method.GetCustomAttribute<ObsoleteAttribute>());
                for (int bits = 0; bits < 1 << count; bits++)
                {
                    object[] args = [before, after, indented,
                        .. Enumerable.Range(0, count).Select(i => (object)((bits & (1 << i)) != 0))];
                    Assert.AreEqual(expected, method.Invoke(null, args));
                }
            }
        }
    }

    [TestMethod]
    public void ChoosesByCompleteCompressedCostForSharedArrayCandidates()
    {
        int ordinaryWins = 0;
        int sharedWins = 0;
        foreach (int seed in new[] { 10, 42, 913 })
        foreach (bool indented in new[] { false, true })
        foreach (int rowCount in new[] { 10, 20, 50, 100, 200, 500 })
        {
            var random = new Random(seed);
            var rows = new JsonArray();
            var values = new JsonArray();
            for (int i = 0; i < rowCount; i++)
            {
                string text = Convert.ToHexString(RandomBytes(random, 18));
                rows.Add(new JsonObject { ["longPropertyName"] = i, ["anotherLongPropertyName"] = text });
                values.Add(i);
                values.Add(text);
            }

            var replacement = new JsonArray(new JsonObject { ["op"] = "rp", ["p"] = "", ["v"] = rows.DeepClone() });
            var shared = new JsonArray(new JsonObject
            {
                ["op"] = "ar", ["p"] = "", ["v"] = new JsonObject
                {
                    ["version"] = 1,
                    ["keys"] = new JsonArray("longPropertyName", "anotherLongPropertyName"),
                    ["values"] = values
                }
            });
            var options = new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
                WriteIndented = indented
            };
            string ordinary = replacement.ToJsonString(options);
            string encoded = shared.ToJsonString(options);
            string generated = JsonMorph.GeneratePatch("[]", rows.ToJsonString(), indented);
            int ordinarySize = EncodedSize(ordinary, indented);
            int sharedSize = EncodedSize(encoded, indented);
            bool bothCompressed = ordinarySize < Encoding.UTF8.GetByteCount(ordinary) &&
                sharedSize < Encoding.UTF8.GetByteCount(encoded);
            ordinaryWins += bothCompressed && ordinarySize < sharedSize ? 1 : 0;
            sharedWins += bothCompressed && sharedSize < ordinarySize ? 1 : 0;
            int minimum = Math.Min(ordinarySize, sharedSize);
            Assert.IsLessThanOrEqualTo(minimum, Encoding.UTF8.GetByteCount(generated));
            Assert.AreEqual(rows.ToJsonString(), JsonMorph.ApplyPatch("[]", generated, false));
        }
        Assert.IsGreaterThan(0, ordinaryWins, "The corpus must exercise compressed ordinary plans winning.");
        Assert.IsGreaterThan(0, sharedWins, "The corpus must exercise compressed shared-array plans winning.");
    }

    private static byte[] RandomBytes(Random random, int length)
    {
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }

    private static int EncodedSize(string patch, bool indented)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(patch);
        if (bytes.Length < 256 || bytes.Length > 4 * 1024 * 1024)
            return bytes.Length;
        byte[] compressed = new byte[BrotliEncoder.GetMaxCompressedLength(bytes.Length)];
        Assert.IsTrue(BrotliEncoder.TryCompress(bytes, compressed, out int written, quality: 4, window: 22));
        string envelope = JsonSerializer.Serialize(new
        {
            jm = 1, codec = "br", bytes = bytes.Length,
            sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            data = Convert.ToBase64String(compressed, 0, written)
        }, new JsonSerializerOptions { WriteIndented = indented });
        return Math.Min(bytes.Length, Encoding.UTF8.GetByteCount(envelope));
    }
}
