# Patch Format

JSONMorph emits a compact JSON representation that mirrors the spirit of RFC 6902 JSON Patch but with shorter operation codes. This document explains the schema.

## Operation Codes

| Code | Name     | Meaning |
| ---- | -------- | ------- |
| `rp` | replace  | Replace the item located at pointer `p` with value `v`. Requires the `v` member. |
| `td` | textDiff | Apply an in-place modification to a string value. Payload must include `s`, `dl`, and `it`. |
| `h5` | textRanges | Experimental versioned UTF-16 ranges and literals; opt-in generation only. |
| `ar` | sharedArray | Experimental versioned replacement of an array of objects with shared ordered keys; opt-in generation only. |
| `a`  | add      | Insert or set value `v` at pointer `p`. When `p` targets an array index equal to the array length, the value is appended. |
| `rm` | remove   | Remove the item located at pointer `p`. Cannot include `v`. |
| `mv` | move     | Move the value located at pointer `f` to pointer `p`. Requires the `f` member. |
| `cp` | copy     | Copy the value located at pointer `f` and insert the clone at pointer `p`. |
| `ld` | listDiff | Apply one or more in-array moves described by the `m` payload, containing compact move entries `f` and `t`. |

Unknown operation codes cause `InvalidOperationException` during application.

## Optional compressed envelope

`GeneratePatch(before, after, writeIndented, useExperimentalTextRanges, useUnicodeEncoding, useExperimentalSharedArrays, useCompression: true)`
may return a JSON **object instead of an operation array**:

```json
{"jm":1,"codec":"br","bytes":1234,"sha256":"<64 hexadecimal characters>","data":"<canonical base64>"}
```

The example placeholders are illustrative, not an applicable patch. Version 1 requires exactly these five unique members:
`jm` is integer 1; `codec` is `"br"`; `bytes` is the exact decompressed UTF-8 byte count;
`sha256` is the SHA-256 of those bytes (generation uses uppercase hex); `data` is canonical padded base64 of a single Brotli stream.
Member order does not matter. The generator uses .NET Brotli quality 4/window 22. The reader accepts valid Brotli streams regardless of encoder quality.

The payload preserves the original patch text byte-for-byte, including operation metadata, escapes and whitespace.
Selection compares the complete UTF-8 envelope against the already-selected complete patch, using the requested indentation for both.
It never compresses patches shorter than 256 bytes or larger than 4 MiB; these and non-saving candidates return the original array unchanged.
All existing generation signatures remain byte-identical. H5, Unicode encoding and shared arrays can independently be enabled before compression. The complete patch comparison uses the same flags with compression disabled, so the envelope must provide incremental savings over that exact patch.

Application accepts both arrays and envelopes, including mixed `ApplyPatches` sequences and guarded base checks.
The reader rejects unknown versions/codecs, missing/duplicate/extra members, invalid types/lengths, noncanonical base64,
truncation, trailing bytes/concatenated streams, length/hash mismatches and invalid UTF-8.
The decompressed text must be an operation array, never another envelope; normal operation validation and JSON depth 64 still apply.
Envelope validation failures throw `InvalidOperationException`; malformed JSON retains `System.Text.Json` exceptions.
An unsuccessful call returns no document.

Hard limits for **compressed envelopes only**:

- At most 6 Mi UTF-16 characters per envelope, checked before JSON parsing.
- At most 4 MiB each of compressed and decompressed bytes; output is preallocated to the validated declared length.
- Across one `ApplyPatch`/`ApplyPatches` call: at most 16 MiB decompressed bytes, 16 Mi UTF-16 envelope characters and 4,096 envelopes.
- One bounded, nonrecursive Brotli decode must finish, consume every input byte and write exactly the declared length.

These bounds limit decoding memory/work and repeated-envelope attacks; exceeding them fails explicitly rather than falling back.
They do not bound historical patch arrays, the base document, operation execution, final document growth, or the caller's enumeration.
Keep separate request/document/final-output limits, deadlines and concurrency controls at the service boundary.
The checksum is not authentication: an adversary can recompute it; use authenticated storage/transport.
Compression is not encryption, and may leak information through length when secrets and attacker-controlled content are compressed together.
Avoid that combination. Patches still require their intended base and storage-level concurrency checks.
Legacy operation semantics, including ambiguous array adds, are unchanged. Older readers cannot read envelopes.

Use envelopes for individually stored/transmitted patches only when the end-to-end representation benefits.
Whole-container gzip or already-compressed HTTP/storage can lose cross-patch redundancy and become larger with base64 envelopes.
Managed allocation totals are not peak process memory, and CPU tradeoffs depend on corpus, runtime and load.

## Path Syntax

Paths use the JSON Pointer standard:
- Must start with `/` for non-root paths.
- Object property names appear as segments. Special characters are escaped using `~0` for tilde (`~`) and `~1` for slash (`/`).
- Array indices are zero-based decimal numbers.

Examples:
- `/name` targets the `name` property.
- `/employees/1/name` targets the `name` property of the second element in the `employees` array.
- `/complex~1name/~0value` resolves to `complex/name` property and then the `~value` property under it.

The empty path (`""`) or root (`"/"`) refers to the root document. This legacy rule differs from JSON Pointer: `/` cannot address a root property with an empty name. A trailing empty segment is also ambiguous for generated target paths; the generator uses a safe ancestor replacement where possible. Do not reinterpret existing stored paths.

## Operation Shapes

### Experimental shared arrays

Enable with `GeneratePatch(before, after, writeIndented, useExperimentalTextRanges: false, useUnicodeEncoding: false, useExperimentalSharedArrays: true)`. Both experimental options and Unicode output may also be enabled together. Existing overloads and default generation remain unchanged.

```json
{"op":"ar","p":"/items","v":{"version":1,"keys":["name","score"],"values":["A",1,"B",null]}}
```

`ar` has the same target and replacement semantics as `rp`. Version 1 accepts exactly `version`, `keys`, and `values`: `keys` is a nonempty array of unique strings in property order; `values` contains consecutive rows of `keys.Length` JSON values. Values can include nulls, arrays, and objects. The count must be a positive multiple of the number of keys. The example replaces the target with `[{"name":"A","score":1},{"name":"B","score":null}]`.

The generator only considers replacement operations whose array elements have exactly the same keys in the same order. It selects `ar` only when the complete serialized UTF-8 patch, including metadata, is strictly smaller than both the corresponding patch without `ar` and the corrected plan, and replay is identical. Selection uses the requested formatting and output encoder. It does not search every possible encoding.

The opt-in also checks that the generated result retains the target's property order. When the historical plan does not, it appends targeted replacements or falls back to a root replacement; this may make the complete patch larger than the historical plan. If an applicable order-preserving plan cannot be represented within the existing patch-depth limit, generation throws `InvalidOperationException`. Existing overloads retain their historical behavior.

Each shared array is limited to 8,192 rows, 256 keys, and 1,024 UTF-16 units per key. A budget of one million units bounds expanded property-name characters, cells and rows across the experimental generation pass or across one `ApplyPatch`/`ApplyPatches` call. Exceeding generation limits leaves the ordinary plan unchanged; invalid payloads or exhausted application budgets throw `InvalidOperationException`. JSON parsing happens before these checks: independently limit untrusted patch and document sizes.

Updated readers accept historical patches unchanged; older readers reject `ar`. Enable it only when every consumer supports it. Keep the original base and account for extra generation time, allocation, and possible order-repair overhead. The encoding is experimental.

### Experimental text ranges

Enable generation with `GeneratePatch(before, after, writeIndented, useExperimentalTextRanges: true)`. Existing overloads remain unchanged. The generator compares complete serialized UTF-8 patches in the requested formatting using the default encoder, includes the version and operation metadata, and emits the candidate only when strictly smaller and replay produces the same output as the default. It may fall back even when a smaller range encoding exists. If Unicode output encoding is also enabled, the chosen H5 patch is not necessarily smaller after that final encoding.

```json
{"op":"h5","p":"/text","v":{"version":1,"parts":[{"r":[3,2]},{"t":"!"},{"r":[0,3]}]}}
```

`p` identifies an existing string, including a root or array element, using the existing path rules. Each `r` is `[start, length]` in UTF-16 code units of the string at the time of this operation, not bytes or Unicode scalar values. Ranges may repeat or reorder; `t` is a literal string. Concatenating the parts replaces the target. An empty `parts` array produces an empty string. Version 1 accepts only `version` and `parts` in the payload and exactly one of `r` or `t` in each part. Ranges must have nonnegative starts, positive lengths, stay within the source and not split a surrogate pair; literals must be well-formed UTF-16. Unsupported versions and invalid payloads are rejected.

Generation limits each source and target to 65,536 UTF-16 units, 256 parts, 16 candidates per eight-unit anchor, and one million total work units across the experimental generation pass. Exhaustion falls back to the default plan. Application limits each source and result to 65,536 units and each operation to 256 parts; across one `ApplyPatch` or `ApplyPatches` call it also limits H5 work to one million units and 4,096 parts. Exceeding an application limit throws `InvalidOperationException`. These limits apply only to H5, not historical operations. JSON parsing occurs before H5 validation; callers must separately bound untrusted document and patch sizes.

Updated readers accept both H5 and historical patches with their existing semantics. Older readers reject H5; enable it only when all consumers understand it. Keep the original base: ranges are not merge instructions. H5 is experimental and may change before stabilization.

**Synthetic measurement:** `dotnet run --project benchmarks\H5Benchmarks\H5Benchmarks.csproj -c Release` measures four deterministic synthetic pairs, 5 warmups and 100 iterations per case and format, with .NET 10 on Windows. The compact totals were 9,324 bytes default versus 3,317 opt-in; indented totals were 9,671 versus 4,009. Local and unrelated edits fell back; reordered and Unicode cases selected H5. Across the four compact cases, generation p50 was 0.039–0.133 ms default versus 0.256–0.530 ms opt-in, p95 0.066–0.150 versus 0.474–1.323 ms, and median allocations 68–168 KB versus 575–1,228 KB. Application p50 was 0.008–0.023 versus 0.007–0.024 ms, p95 0.008–0.029 versus 0.009–0.025 ms, with median allocations 14–60 KB versus 14–67 KB. These per-case ranges are not pooled percentiles; allocations are managed bytes per operation, not peak memory. Timing varies by machine and load, and synthetic cases do not establish savings or performance for real data.

### Replace

| Member | Attribute | Type | Description |
| ------ | --------- | ---- | ----------- |
| `op` | Operation | string | Must be "rp" to indicate a replace operation. |
| `p` | Path | string | JSON Pointer path to the value to replace. |
| `v` | Value | any | Replacement value serialized as JSON. |

```json
{
  "op": "rp",
  "p": "/employee/title",
  "v": "Lead Engineer"
}
```

### Add

| Member | Attribute | Type | Description |
| ------ | --------- | ---- | ----------- |
| `op` | Operation | string | Must be "a" to indicate an add operation. |
| `p` | Path | string | JSON Pointer path where the value should be added. |
| `v` | Value | any | Value to insert. Arrays append when `p` refers to the array itself. |

```json
{
  "op": "a",
  "p": "/employees/2",
  "v": {
    "name": "Quinn",
    "department": "Engineering"
  }
}
```

If the path points to an existing property containing an array, the value is appended to that array.

This legacy rule applies to the complete value, including an array value: applying
`{"op":"a","p":"/Tag","v":["saved"]}` to `{"Tag":["current"]}` produces
`{"Tag":["current",["saved"]]}`, not a replacement or a flattened union. The same
operation creates an array-valued property when `Tag` is absent. Its original
intent cannot be inferred from the operation alone.

`GeneratePatch` now uses explicit indexed paths for every array insertion, including
appends (`/Tag/1`), root arrays (`/1`), and arrays inside arrays (`/0/1`). Existing
readers already understand these operations. Property creation still uses the
property path with the complete value. Historical index-free patches remain readable
with their original semantics; generation output changes, not the operation schema.

Always replay a patch against its original base. When the current document may differ,
use `ApplyPatch(currentJson, patch, expectedBaseJson: originalJson)` to reject a base
conflict before application. This optional whole-document check is not a three-way
merge and rejects even unrelated changes. Two-argument calls do not detect conflicts.
If the base is unavailable, the library cannot safely disambiguate historical adds;
the caller must retain the patch and obtain the base or resolve the conflict explicitly.

### Remove

| Member | Attribute | Type | Description |
| ------ | --------- | ---- | ----------- |
| `op` | Operation | string | Must be "rm" to indicate a remove operation. |
| `p` | Path | string | JSON Pointer path to the value that will be removed. Root paths are not allowed. |

```json
{
  "op": "rm",
  "p": "/employees/0"
}
```

### Text Diff

| Member | Attribute | Type | Description |
| ------ | --------- | ---- | ----------- |
| `op` | Operation | string | Must be "td" to indicate a text diff. |
| `p` | Path | string | JSON Pointer path to the string that will be edited. |
| `v.s` | Value start | number | Start index (zero-based characters) where the change begins. |
| `v.dl` | Value delete length | number | Number of characters to delete. |
| `v.it` | Value insert text | string | Text to insert at the specified location. |

```json
{
  "op": "td",
  "p": "/name",
  "v": {
    "s": 2,
    "dl": 1,
    "it": "n"
  }
}
```

Text diff operations operate only on string values. `s` is the zero-based character index, `dl` is the number of characters to remove, and `it` is the replacement segment (which can be empty for deletions). If the indices are invalid or the target value is not a string, the patch application fails.

Indices and lengths count UTF-16 code units, as in historical patches. The generator avoids splitting surrogate pairs when creating new text diffs.
When a patch contains multiple text diffs for the same value, each operation applies to the result of the preceding operation. The generator can emit up to four diffs in descending index order to preserve their original indices. Existing `td` semantics are unchanged.

## Validation Rules

JSONMorph performs strict validation:
- Every operation must be a JSON object.
- The `op` and `p` members must exist and have a string value.
- `add` and `replace` operations demand a `v` member.
- `remove` operations reject the root path.
- Array indices must fall within bounds.
- `mv` and `cp` operations require a valid `f` pointer that resolves to a value.
- `ld` payloads must be objects with an `m` array containing objects with `f` and `t` indices.

Violations throw `InvalidOperationException` while parsing or applying operations.

## Move

| Member | Attribute | Type | Description |
| ------ | --------- | ---- | ----------- |
| `op` | Operation | string | Must be "mv" to indicate a move. |
| `p` | Path | string | Destination JSON Pointer path. |
| `f` | From | string | Source JSON Pointer path. |

```json
{
  "op": "mv",
  "p": "/items/0",
  "f": "/items/3"
}
```

Move transfers the value located at pointer `f` to pointer `p` without cloning. The source location is removed as part of the move. Root moves are not supported.

## Copy

| Member | Attribute | Type | Description |
| ------ | --------- | ---- | ----------- |
| `op` | Operation | string | Must be "cp" to indicate a copy. |
| `p` | Path | string | Destination JSON Pointer path. |
| `f` | From | string | Source JSON Pointer path to clone. |

```json
{
  "op": "cp",
  "p": "/items/1",
  "f": "/items/0"
}
```

Copy clones the value located at pointer `f` and inserts the clone at pointer `p`. The source value remains intact.

For large inserted values, the generator may emit `cp` instead of `a` when an identical, non-null source in the original object is stable throughout the patch. It compares serialized UTF-8 bytes for the requested format. The existing top-level search is limited to 16 properties, 16 operations and 65,536 source characters. A fallback also searches nested sources when the original document has at most 65,536 UTF-16 characters, visiting at most 128 nodes, eight levels and 65,536 source characters. It skips ambiguous empty or duplicate property names and composite sources containing duplicate names. A nested source is excluded if an operation touches it or an ancestor, or if an operation touches an array ancestor, since indices might shift. Move sources are checked as well. These conservative limits can miss valid copies. This stable-source pass ignores values under 128 characters and replacement operations. Matching compares raw original JSON with the serialized inserted value, so differing whitespace or escapes can also miss equivalent copies. This does not change copy or add semantics.

The generator can also copy from an earlier insertion in the same patch. Such a source must be a new, nonempty top-level object property, and no other operation may touch it or move it. Only later additions can use it, including indexed array insertions; array elements are never selected as sources, so shifting indices cannot invalidate them. This search is limited to 16 original properties and eight operations, and stops when the total serialized value length exceeds 32,768 characters; one value may exceed that limit before the check. Values under 128 characters are ignored. It compares exact serialized values and actual UTF-8 patch sizes in the selected format. These bounds and conservative stability checks can miss opportunities, and scanning non-repeated values adds generation cost.

For additions and replacements, the generator can also copy an original value before an earlier operation overwrites it. It rejects overlapping paths, move/list-diff crossings and potential array-index shifts. An array-element replacement uses adjacent `cp` and `rm` operations because copy inserts rather than replaces. Cycles retain a literal where needed. Each smaller candidate is replayed against the original base and kept only if its compact output is byte-identical to the existing plan, including property order; failed replays retain the existing plan. This check is not a guarantee for a divergent base. The search limits both input documents to 65,536 UTF-16 characters, the patch to 16 operations, source traversal to 128 nodes and eight levels, and cumulative source text to 65,536 characters; it ignores values shorter than 128 characters and duplicate property names. These are conservative work bounds, not a peak-memory limit or an exhaustive optimization, and replay adds CPU and allocations. The reader and historical operation semantics remain unchanged.

The destination array index must be numeric, between zero and the array length; `-` is not supported. The `f` member must be nonempty: use `/` for the root. A source containing JSON `null` can now be copied, and moving a null value to the root yields `null`; older readers rejected the copy or failed on that root result. A JSON `null` document is now accepted for apply. These are additions to previously failing cases, not changes to successful historical operations.

The historical reader rejects `a` and `rp` with an explicit `v:null`, as well as a missing `v`. The generator still avoids emitting such operations so readers with that behavior can apply new patches. It uses a containing replacement if possible and otherwise fails explicitly, for example when generating `0` → `null`. A future change to emit null-valued operations would require a compatible reader or a negotiated format.

## List Diff

| Member | Attribute | Type | Description |
| ------ | --------- | ---- | ----------- |
| `op` | Operation | string | Must be "ld" to indicate a list diff. |
| `p` | Path | string | JSON Pointer path to the target array. |
| `v.m` | Value moves | array | Collection of move objects, each with `f` (from index) and `t` (to index). |

```json
{
  "op": "ld",
  "p": "/values",
  "v": {
    "m": [
      { "f": 2, "t": 0 },
      { "f": 3, "t": 1 }
    ]
  }
}
```

List diff operations target arrays and apply a sequence of moves within a single payload. Each move removes the element currently at index `f` and inserts it at `t`, adjusted to `t - 1` when `f < t`. This historical convention differs from `mv`, whose destination is evaluated after removal. `GeneratePatch` compares the serialized size of emitting individual `mv` operations versus an aggregated `ld` and chooses whichever is smaller.

## Patch Size and Compatibility

The generator compares UTF-8 bytes of serialized candidates with the requested compact or indented formatting, including operation separators and indentation. It considers element-wise array edits, reorders, whole-array replacement, contiguous insertion or removal, and a bounded alignment for dispersed edits. The alignment examines at most 1,024 pairs in the differing middle and builds a candidate only when at most eight elements are unmatched; it uses exact fingerprints as a fast filter and can therefore miss equivalent objects with different property order. Edits use existing indexed operations, and only a smaller applicable serialized candidate is selected. For objects it compares property edits with replacement; at the root it uses replacement only when property edits cannot be applied safely. For strings it compares a single text diff with replacement and, when a sufficiently long common interior is found, two text diffs. If the two-diff candidate wins, it greedily tests further splits, accepting only smaller serialized candidates, up to four diffs. Each split search examines at most 16 fixed-size probes and only regions of 192–16,384 UTF-16 units, and requires a common interior of at least 128 units; it can miss beneficial splits, including those requiring a temporarily larger intermediate candidate. Candidates with ambiguous trailing-empty paths, unsupported null add/replace values, or excessive patch depth are excluded. If no applicable candidate can be generated, `GeneratePatch` throws `InvalidOperationException`. These are local choices, not an exhaustive search, and they may cost extra CPU and allocations. An unchanged value still needs no operation, but a patch is not guaranteed to be smaller than the document or any particular alternative.

For arrays of at most 256 elements, reorder analysis also tries fixing elements from the end when the existing start-first sequence needs multiple moves. It stops if the alternative cannot use fewer moves, and chooses it only when the serialized patch is smaller. Forward `ld` moves use pre-removal destination indices, unlike `mv`; the existing readers' operation semantics are unchanged.

For equal-length arrays containing 2–32 objects, the generator also considers moving objects before applying their local edits. It matches each object through unchanged top-level property values whose exact JSON text occurs once in each array; no property name, including `id`, is treated specially. Matches must form a complete, unambiguous one-to-one mapping. The generator emits moves first, then computes edits at the post-move indices, and keeps this candidate only when its serialized patch is strictly smaller. Duplicate or conflicting anchors, duplicate property names, objects over 16 properties or 4,096 raw characters, missing matches, and arrays outside the size bound fall back to the existing strategies. Because anchors compare raw JSON text, equivalent values with different escapes or whitespace may also fall back. This is a conservative size heuristic, not identity inference; it does not handle array insertions/removals in this candidate.

For object properties, the generator may also substitute an existing `mv` for an equal-value removal and addition when its serialized patch is smaller. It pairs properties in the same object and can also pair a removed property with a newly created property in a different object. For cross-object moves, both parent paths must resolve to objects in both documents, the source and destination paths must not overlap, and no other operation may interfere with either path or parent. It considers at most 16 additions and 16 removals, requires each candidate value to be at least 128 characters, and stops when the considered values exceed 65,536 characters. Ambiguous matches, empty names, null values, duplicate property names in the moved subtree or traversed parent, array-index paths, and existing destinations are excluded. An array-valued property may move as a whole without changing its elements; array entries are never cross-object move candidates. This is a size optimization, not an assertion that the author intended a rename. As with other generated patches, apply it to the original base.

For a changed property rename, the generator may emit `mv` followed by edits to the moved subtree instead of adding the complete new value and removing the old property. It considers only one added and one removed property at a time, requires matching JSON kinds, and rejects nulls, empty names, and duplicate property names. To keep association conservative and bounded, candidate objects can have at most 32 properties and need an unchanged same-named member; candidate arrays must have the same length (at most 256 items) with at least half their items unchanged at the same indices; candidate strings must be at least 64 characters and share at least half their shorter length as a common prefix and suffix. The recursive edit is limited to eight operations. The serialized move-and-edit patch must be less than half the smaller subtree and the full candidate must be smaller than the original add-and-remove patch. Otherwise, the generator keeps the original operations. These rules select a compact representation; they do not prove authorial intent.

No operation code or application semantics changed. Persisted patches, including index-free array adds, retain their historical behavior. Newly generated patches can contain different existing operations, so an older reader can apply them only if it supports those codes and indexed paths. In particular, do not assume compatibility with a reader that predates `ld` or another emitted operation. Whole-array replacement, like other operations, is safe against a divergent base only when the caller uses the expected-base overload described above.

The following comparisons use the former generator at commit `fd3fb1b` and the same JSON inputs and formatting on both versions. Values are UTF-8 bytes, not operation counts:

| Case | Compact before → after | Indented before → after |
| ---- | ----------------------: | -----------------------: |
| Clear three array entries | 88 → 35 | 156 → 66 |
| Insert two entries before a long suffix | 472 → 75 | 776 → 135 |
| Remove those two entries | 452 → 55 | 742 → 101 |

These are illustrative, not universal savings. Reproduce the fixtures, byte counts, historical patch replay, and round-trips with:

```pwsh
dotnet test UnitTests\UnitTests.csproj --filter FullyQualifiedName~PatchSizeTests --logger "console;verbosity=detailed"
```

The changed-rename hypothesis was compared with baseline `ce5d88895fa7a2e41f9cd586837e2699b785be11` on .NET 10.0.16 using the deterministic benchmark corpus. The three target cases were smaller in both formats, while all other cases retained their previous patch size:

| Case | Compact before → after | Indented before → after |
| ---- | ----------------------: | -----------------------: |
| Rename object with a small field change | 4,204 → 121 | 4,299 → 210 |
| Rename array with one changed item | 49,289 → 106 | 49,444 → 199 |
| Rename string with one interior edit | 4,157 → 107 | 4,210 → 200 |

Across 48 synthetic cases, total patch bytes fell from 246,182 to 188,866 compact and from 267,316 to 209,972 indented; there were three size improvements and no regressions per format. In three repeated runs, the sum of per-case median generation allocations was about 3% higher overall, with target-case allocations 37–97% higher. Timings varied between runs and should not be read as a general speedup. Candidate patches round-tripped in both formats and applied to baseline and candidate readers. The optional legacy-reader run also checked all generated cases and historical fixtures against the reader built from `fd3fb1b`; compatibility applies only to that tested reader, not to every older release.

The reorder-plus-edit experiment compared baseline `ce5d888` with the candidate using the deterministic benchmark corpus (seed `20261209`), Release assemblies, .NET 10, and three repeated harness runs. The table shows medians of the runs' per-case generation medians; allocation figures are managed bytes per generation:

| Case | Compact bytes | Compact ms | Compact allocations | Indented bytes | Indented ms | Indented allocations |
| ---- | ------------: | ---------: | ------------------: | -------------: | ----------: | -------------------: |
| 32 records, rotate 8 and edit each | 7,584 → 2,411 | 1.25 → 1.77 | 1,052,960 → 1,623,560 | 9,541 → 4,037 | 1.29 → 1.46 | 1,100,576 → 1,682,512 |
| 12 records, rotate 3 and edit each | 2,864 → 887 | 0.45 → 0.53 | 404,336 → 618,968 | 3,621 → 1,498 | 0.48 → 0.64 | 422,392 → 641,120 |

The 32-record and 12-record patches were respectively 68%/58% and 69%/59% smaller in compact/indented output. Generation allocations increased by roughly 50–55% in these positive cases; timings varied between runs and showed a small-case cost. Duplicate-anchor, ambiguous-anchor, and 257-element adversarial cases fell back, round-tripped, and did not change patch bytes. Across all 47 comparable cases, both formats had zero patch-size regressions, with two improvements. Candidate patches for all five reorder-plus-edit cases in both formats also replayed successfully through the actual historical `c041499` (1.1.0) reader. This bounded optimization trades extra work and allocations on eligible arrays for substantial output reductions in the measured mixed-change cases; measure representative application workloads before relying on its performance.

