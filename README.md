# JSONMorph

JSONMorph is a lightweight .NET library for generating and applying JSON patches. It focuses on predictable output, culture-invariant number formatting, and a compact operation format well-suited for messaging scenarios.

## TL;DR Benefits
- Shrink storage and bandwidth footprints: JSONMorph emits patches that are frequently 5-15x smaller than resending full JSON documents, cutting annual storage from roughly 36 GB to 3.4 GB in a 500-articles-per-day newsroom example.
- Keep diffs predictable with invariant serialization and deterministic operation ordering.
- Stay productive with a focused surface area: `GeneratePatch` and `ApplyPatch` handle round-trips without ceremony.

## Why JSONMorph?
- **Deterministic output** – invariant serialization keeps patches stable across locales.
- **Minimal allocations** – built on top of `System.Text.Json` and `JsonNode` so round-trips stay fast.
- **Simple surface** – a single static class with `GeneratePatch` and `ApplyPatch` helpers.
- **Battle-tested** – comprehensive unit tests cover primitive values, nested objects, arrays, and error paths.

## Installation

```pwsh
# Once the package is published to NuGet.org
dotnet add package JSONMorph
```

You can also add the package reference directly to your project file:

```xml
<ItemGroup>
  <PackageReference Include="JSONMorph" Version="1.3.0" />
</ItemGroup>
```

## Quick Start

```csharp
using JSONMorph;

string original = """
{
  "name": "John",
  "skills": ["csharp", "sql"]
}
""";

string updated = """
{
  "name": "Jane",
  "skills": ["csharp", "azure", "sql"],
  "title": "Senior Engineer"
}
""";

string patch = JsonMorph.GeneratePatch(original, updated);
string patched = JsonMorph.ApplyPatch(original, patch);

// patchA, patchB, patchC are JSON patch strings captured earlier
// Apply multiple patches in sequence when replaying a change log
string replayed = JsonMorph.ApplyPatches(original, patchA, patchB, patchC);

Console.WriteLine(patch);
```

The generated patch uses these operation codes:

| Operation | Code | Description |
| --------- | ---- | ----------- |
| Replace   | `rp` | Replace the value at a path. |
| Text Diff | `td` | Apply an in-place diff to a string by specifying a start index, delete length, and inserted text. |
| Text Ranges | `h5` | Experimental opt-in, versioned UTF-16 ranges and literals. |
| Shared Array | `ar` | Experimental opt-in, versioned replacement of an array of objects with shared ordered keys. |
| Add       | `a`  | Add a value at a path. Can append to arrays or set object properties. |
| Remove    | `rm` | Remove the value at a path. |
| Move      | `mv` | Relocate a value from the `from` path to `path` without cloning. |
| Copy      | `cp` | Clone the value at `from` and insert it at `path`. |
| List Diff | `ld` | Apply one or more in-array move operations described by a compact payload. |

`GeneratePatch` compares several candidate strategies by their serialized UTF-8 size, using the requested formatting. It does not search every possible patch or guarantee a smaller result for every input.

## Interpreting Paths

Paths follow the [JSON Pointer](https://www.rfc-editor.org/rfc/rfc6901) syntax. Segments are escaped with `~0` for tilde (`~`) and `~1` for slash (`/`). Array indices are zero-based.

## Working With Patches

- `GeneratePatch` returns an indented JSON array representing the operations needed to transform the original document into the modified document.
- `ApplyPatch` consumes a patch array or supported compressed envelope and returns a formatted JSON string containing the patched document.
- `ApplyPatches` consumes an ordered collection of patches (arrays or supported envelopes) and replays each one against the evolving document, making it easy to apply change logs without manual loops.
- Text diff operations (`td`) only target string values. The payload uses compact keys (`s`, `dl`, `it`) and follows this structure:

  ```json
  {
    "s": 5,
    "dl": 3,
    "it": "abc"
  }
  ```

`GeneratePatch` reports malformed input as `ArgumentException`. The apply overloads parse patch JSON with `System.Text.Json` and malformed patch text can throw `JsonException`; malformed document text passed to an unguarded apply can also throw `JsonException`. Unsupported operations and base conflicts throw `InvalidOperationException`. These existing exception types have not been normalized.

### Output Formatting

Existing overloads continue to return indented JSON. Request compact output explicitly:

```csharp
string compactPatch = JsonMorph.GeneratePatch(original, updated, writeIndented: false);
string compactResult = JsonMorph.ApplyPatch(original, compactPatch, writeIndented: false);
string compactReplay = JsonMorph.ApplyPatches(original, new[] { patchA, patchB }, writeIndented: false);
```

For UTF-8 consumers, opt in to emitting supported Unicode characters directly:

```csharp
string unicodePatch = JsonMorph.GeneratePatch(original, updated, writeIndented: false,
    useExperimentalTextRanges: false, useUnicodeEncoding: true);
```

The default encoder and existing overloads are unchanged. This option uses `JavaScriptEncoder.Create(UnicodeRanges.All)`, not `UnsafeRelaxedJsonEscaping`: HTML-sensitive characters remain escaped, and .NET may still escape other characters. It changes JSON text, not operations or values; existing readers that accept UTF-8 JSON can read these patches, provided they support the chosen operations (in particular, H5 requires an updated reader). Default and H5 candidate selection uses default-encoder sizes; Unicode output is not guaranteed to be the smallest patch, and H5 may not be smaller after encoding. Shared-array selection uses the requested output encoder. Consumers requiring ASCII-only JSON must not opt in. JSON encoding alone is not safe for embedding in HTML, an HTML attribute, or JavaScript; use the appropriate context-specific encoding or serve it as `application/json`, never insert untrusted patch text directly into a page or script.

### Applying to a Potentially Changed Base

Patches describe changes relative to their original base; they are not merge instructions. Retain that base and use the guarded overload when the current document may have changed:

```csharp
string result = JsonMorph.ApplyPatch(currentJson, savedPatch, expectedBaseJson: originalJson);
```

If the current document differs from the original base, this overload throws `InvalidOperationException` with a `Patch base conflict` message before applying any operation. It conservatively rejects all divergence, including unrelated changes; it does not merge or overwrite concurrent edits. Formatting and object property order are ignored; array order and numeric JSON representations must match. For an unambiguous comparison, it also rejects duplicate property names anywhere in either document, even when both documents are identical. Keep the saved patch and its base so the caller can offer conflict resolution. A base supplied by the caller must be the actual document used to generate that patch. Persist the result with a storage-level version check or transaction; this in-memory check alone is not atomic.

The existing two-argument overload deliberately retains historical behavior. In particular, an `a` targeting an existing array property appends its entire `v`, even when `v` is another array. An old operation cannot distinguish adding an array-valued property from appending a nested array. Do not apply persisted patches to arbitrary current documents without validating their base. Newly generated array insertions use explicit indices, including for root and nested arrays; older readers already support these paths. See [Patch Format](docs/patch-format.md#add) for details.

The default size optimizations do not introduce new operation codes or change how old patches are read. Generated patches may use different existing operations, including array replacement, so older consumers must support the operations and indexed paths they receive.

Experimental range generation is explicitly opt-in: `JsonMorph.GeneratePatch(original, updated, writeIndented: false, useExperimentalTextRanges: true)`. It emits `h5` only if the complete patch is smaller in UTF-8 using the default encoder than the default patch and replays identically. Updated readers accept both formats; older readers cannot read `h5`. Generation can be substantially slower and limits can force the default patch. See [Text ranges](docs/patch-format.md#experimental-text-ranges) for limits and synthetic measurements.

Shared-key array generation is separately opt-in: `JsonMorph.GeneratePatch(original, updated, writeIndented: false, useExperimentalTextRanges: false, useUnicodeEncoding: false, useExperimentalSharedArrays: true)`. It may emit `ar` only when the complete patch is smaller than the corresponding patch without shared arrays. The opt-in also preserves target property order when the historical generator would change it, which can increase the patch size. Older readers cannot read `ar`; update all consumers before enabling it. See [Shared arrays](docs/patch-format.md#experimental-shared-arrays) for format and limits.

### Optional Per-Patch Compression

```csharp
string patch = JsonMorph.GeneratePatch(original, updated, writeIndented: false,
    useExperimentalTextRanges: false, useUnicodeEncoding: false,
    useExperimentalSharedArrays: false, useCompression: true);
string result = JsonMorph.ApplyPatch(original, patch);
```

This overload returns either the unchanged patch array or a versioned Brotli/base64 envelope, selected only when the **complete serialized patch** (including metadata and requested indentation) is strictly smaller in UTF-8. Existing overloads and defaults do not enable compression. Updated readers accept both; older readers reject envelopes. Enable this only after upgrading every reader.

Compression suits independently stored/transmitted patches and adds generation CPU and decoding allocations. It can **increase** size when a whole batch/file or transport is already compressed; measure the final storage/transport representation rather than summing patch savings. SHA-256 detects corruption, not malicious tampering or base conflicts. See [Compressed envelopes](docs/patch-format.md#optional-compressed-envelope) for hard limits and security responsibilities.

## How JSONMorph Differs from RFC 6902

JSONMorph borrows the idea of JSON Pointer paths from the standard, but it intentionally diverges to favor small payloads and deterministic behavior:
- Short op codes (`rp`, `rm`, `mv`, etc.) keep patches compact for messaging systems compared to the longer `replace`, `remove`, `move` verbs in RFC 6902.
- Compact member names (`p`, `v`, `f`, `s`, `dl`, `it`, `m`) reduce message size beyond what shorter op codes provide.
- Text diffs (`td`) apply character-level edits to strings with the `s`/`dl`/`it` payload, avoiding whole-value replacements when a headline or paragraph changes slightly. RFC 6902 replaces the entire string.
- List diffs (`ld`) bundle multiple in-array moves into a single instruction when it serializes smaller than separate move operations. The standard has no aggregate list-diff primitive.
- Legacy adds are context-aware: inserting into an existing array property without an index appends, whereas RFC 6902 requires pointing directly at the array index. Newly generated array insertions always include an index.
- Patches are emitted with deterministic formatting (`System.Text.Json` + invariant culture) so the exact text stays stable across machines.
- Copy (`cp`) and move (`mv`) mirror RFC 6902 intent but rely on compact codes and the `f` pointer field; the standard's `test` operation is intentionally omitted to keep the surface minimal.

Consumers integrating with RFC 6902 endpoints should continue to use the standard patch format. JSONMorph targets scenarios where both producer and consumer rely on the same lightweight contract and benefit from string-level diffs.

### Internal Flow

```mermaid
flowchart LR
    A[JSON Input] -->|Parse with System.Text.Json| B((JsonNode Tree))
    B --> C{Generate?}
    C -->|Yes| D[Collect Differences]
    D --> E[Emit Operations<br/>rp / a / rm / td / mv / cp / ld]
    E --> F[Patch JSON Array]
    C -->|No| G[Iterate Operations]
    G --> H{Operation Type}
    H -->|rp| I[Replace]
    H -->|a| J[Add]
    H -->|rm| K[Remove]
    H -->|td| L[Text Diff]
    H -->|mv| Mv[Move]
    H -->|cp| Cp[Copy]
    H -->|ld| Ld[List Diff]
    I --> M[Mutated JsonNode]
    J --> M
    K --> M
    L --> M
    Mv --> M
    Cp --> M
    Ld --> M
    M --> N[Serialized JSON Output]
```

## Documentation

In-depth guides live in the `docs/` folder:

- [Getting Started](docs/getting-started.md)
- [Patch Format](docs/patch-format.md)
- [Development Guide](docs/development.md)

## Contributing

We welcome contributions! Please read the [contributing guide](CONTRIBUTING.md), follow the [code of conduct](CODE_OF_CONDUCT.md), and review current tasks on the issue tracker before opening a pull request.

## Release Checklist

See [docs/release-checklist.md](docs/release-checklist.md) for the steps we follow prior to publishing a new version.

## Security

If you discover a security vulnerability, please reach out before opening a public issue. Details are available in [SECURITY.md](SECURITY.md).

## License

JSONMorph is licensed under the MIT license. See [LICENSE](LICENSE).
