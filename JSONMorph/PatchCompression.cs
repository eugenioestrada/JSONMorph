using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JSONMorph;

internal static class PatchCompression
{
    internal const int MaxPatchBytes = 4 * 1024 * 1024;
    internal const int MaxSequenceBytes = 16 * 1024 * 1024;
    private const int MaxEnvelopeCharacters = 6 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal struct Budget()
    {
        internal int RemainingBytes = MaxSequenceBytes;
        internal int RemainingCharacters = 16 * 1024 * 1024;
        internal int RemainingEnvelopes = 4096;
    }

    internal static string EncodeIfSmaller(string patch, bool writeIndented)
    {
        int length = Encoding.UTF8.GetByteCount(patch);
        if (length < 256 || length > MaxPatchBytes)
            return patch;

        byte[] bytes = Encoding.UTF8.GetBytes(patch);
        byte[] compressed = new byte[BrotliEncoder.GetMaxCompressedLength(length)];
        if (!BrotliEncoder.TryCompress(bytes, compressed, out int written, quality: 4, window: 22))
            throw new InvalidOperationException("Could not compress the generated patch.");

        string envelope = JsonSerializer.Serialize(new
        {
            jm = 1,
            codec = "br",
            bytes = length,
            sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            data = Convert.ToBase64String(compressed, 0, written)
        }, new JsonSerializerOptions { WriteIndented = writeIndented });
        return Encoding.UTF8.GetByteCount(envelope) < length ? envelope : patch;
    }

    internal static string Decode(string patch, ref Budget budget)
    {
        if (!patch.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
            return patch;
        if (patch.Length > MaxEnvelopeCharacters || patch.Length > budget.RemainingCharacters ||
            budget.RemainingEnvelopes == 0)
            throw InvalidEnvelope();
        budget.RemainingCharacters -= patch.Length;
        budget.RemainingEnvelopes--;

        using JsonDocument document = JsonDocument.Parse(patch);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("jm", out _) && !root.TryGetProperty("codec", out _) &&
            !root.TryGetProperty("bytes", out _) && !root.TryGetProperty("sha256", out _) &&
            !root.TryGetProperty("data", out _))
            throw new ArgumentException("Patch document must be a JSON array.", "jsonPatch");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!names.Add(property.Name) ||
                property.Name is not ("jm" or "codec" or "bytes" or "sha256" or "data"))
                throw InvalidEnvelope();
        }
        if (names.Count != 5 ||
            root.GetProperty("jm").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("jm").TryGetInt32(out int version) || version != 1 ||
            root.GetProperty("codec").ValueKind != JsonValueKind.String ||
            root.GetProperty("codec").GetString() != "br" ||
            root.GetProperty("bytes").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("bytes").TryGetInt32(out int length) ||
            length < 2 || length > MaxPatchBytes || length > budget.RemainingBytes ||
            root.GetProperty("sha256").ValueKind != JsonValueKind.String ||
            root.GetProperty("data").ValueKind != JsonValueKind.String)
            throw InvalidEnvelope();

        string hash = root.GetProperty("sha256").GetString()!;
        string data = root.GetProperty("data").GetString()!;
        if (hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigit(c)) ||
            data.Length == 0 || data.Length > ((MaxPatchBytes + 2) / 3) * 4 ||
            data.Length % 4 != 0 || data.Any(char.IsWhiteSpace))
            throw InvalidEnvelope();

        byte[] compressed = new byte[data.Length / 4 * 3];
        if (!Convert.TryFromBase64String(data, compressed, out int compressedLength) ||
            compressedLength > MaxPatchBytes ||
            Convert.ToBase64String(compressed, 0, compressedLength) != data)
            throw InvalidEnvelope();

        // Charge declared output before decoding. A single bounded decode cannot recurse or grow its output.
        budget.RemainingBytes -= length;
        byte[] decoded = new byte[length];
        using var decoder = new BrotliDecoder();
        OperationStatus status = decoder.Decompress(compressed.AsSpan(0, compressedLength), decoded,
            out int consumed, out int written);
        if (status != OperationStatus.Done || consumed != compressedLength || written != length ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(decoded), Convert.FromHexString(hash)))
            throw InvalidEnvelope();
        string result;
        try
        {
            result = StrictUtf8.GetString(decoded);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException("Compressed patch contains invalid UTF-8.", ex);
        }
        if (!result.AsSpan().TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw InvalidEnvelope();
        return result;
    }

    private static InvalidOperationException InvalidEnvelope()
        => new("Invalid or unsupported compressed patch envelope, or decompression budget exceeded.");
}
