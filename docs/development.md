# Development Guide

This document summarises the local development workflow, tooling, and project conventions for JSONMorph.

## Toolchain
- Install the .NET 10 SDK (`dotnet --list-sdks` should include `10.0.x`).
- Install PowerShell 7 if you want cross-platform scripts.
- Enable nullable reference types and implicit usings (already configured).

## Building

```pwsh
dotnet build JSONMorph.sln
```

Use `-c Release` when preparing builds for publication.

## Testing

```pwsh
dotnet test JSONMorph.sln
```

For patch-size fixtures and UTF-8 byte measurements, run:

```pwsh
dotnet test UnitTests\UnitTests.csproj --filter FullyQualifiedName~PatchSizeTests --logger "console;verbosity=detailed"
```

### Comparing generator versions

Build both revisions in isolated worktrees and preserve each Release DLL with its exact commit and working-tree diff. Build the harness once, then pass both absolute assembly paths to one process:

```pwsh
dotnet build JSONMorph\JSONMorph.csproj -c Release
dotnet build benchmarks\PatchBenchmarks\PatchBenchmarks.csproj -c Release
dotnet benchmarks\PatchBenchmarks\bin\Release\net10.0\PatchBenchmarks.dll `
  C:\path\to\baseline\JSONMorph.dll C:\path\to\candidate\JSONMorph.dll
```

The harness loads each assembly in an isolated context and emits a JSON report containing both assembly paths and the runtime. Its deterministic, synthetic corpus is generated from seed `20261209`; it includes sparse edits in wide and nested documents, dispersed array insertion/removal and mixed edits, small arrays with duplicates and nulls, unmatched and over-limit arrays, array moves/insertions with duplicate values, escaped paths, Unicode, whole-document replacement, a multi-patch sequence, large repeated values and bounded and over-limit non-repeating adversarial cases, and long text with separated edits, repetitive or unrelated content, a short common interior, an oversized region and many small strings. Reorder cases cover forward and backward block moves, duplicates, reversal, a swap, a small array, and the 256/257-element analysis boundary. Reorder-plus-edit cases cover 12, 24, 32, and 257 objects, including repeated values, ambiguous anchors, and the analysis limit. For each case and compact/indented output it records UTF-8 patch and final-document bytes, round-trip outcome, and median generation/application time and per-thread managed allocations (two warmups, seven measured iterations). Summaries report total bytes, savings relative to final-document snapshots, median patch size, and candidate size regressions/improvements against the baseline. This corpus is a reproducible smoke benchmark, not representative production data or an acceptance threshold.

On Windows, comparing main `fa437305` with consolidated generation on 96 synthetic cases per format, all cases round-tripped. Compact patch totals fell from 472,126 to 22,902 bytes (47 improved, 3 grew); indented totals fell from 539,634 to 30,648 bytes (49 improved, 3 grew). The median of per-case generation-time ratios was 2.37x compact and 2.61x indented; maximum observed ratios were 11.35x and 22.46x respectively. These are individual-patch totals, not the size of a gzip-compressed batch, and short timings and ratios vary with runtime and load. The benchmark is synthetic and does not establish production savings or latency.

The corpus also exercises property renames, including large and small values, changed object, array, and string subtrees, ambiguous and unrelated candidates, duplicates, escaped paths, null, existing destinations, and many unmatched properties. Cross-object move cases cover large object and array-valued properties, small values, duplicate matches, array-element paths, and existing destinations. The baseline and candidate are measured in alternating order for each case and format to reduce order bias. The report applies each generator's new patches with both supplied readers. These checks cover only the exact baseline and candidate DLLs provided; they do not establish compatibility with any other historical version. A failed cross-reader check is reported as a compatibility result rather than hidden or treated as a harness failure. Historical fixtures are independently replayed by both readers, both formatting modes are checked against exact expected output, and multi-patch fixtures are replayed one patch at a time. Historical fixtures marked as not reaching their intended document remain replay requirements: the report records that metadata and checks the historical expected output instead of rewriting or rejecting the old patch. When a fourth argument supplies an older two-argument reader DLL, the harness also checks every candidate-generated case and replays every historical fixture through that reader; this is evidence only for the specific DLL supplied.

The cross-object move evaluation used seed `20261209`, baseline commit `ce5d88895fa7a2e41f9cd586837e2699b785be11`, .NET 10.0.16, and three repeated paired runs. Across 48 generated cases per format, total UTF-8 patch bytes changed from 180,082 to 174,576 compact (5,506 fewer bytes, no case regressions) and from 201,782 to 195,498 indented (6,284 fewer bytes, no case regressions). The large-object move measured 2,179 → 50 compact bytes and 2,320 → 81 indented bytes; the unchanged array-valued subtree measured 3,431 → 54 and 4,130 → 85 bytes. Summed per-case median generation-time deltas varied between -0.7 and +1.6 ms compact and -0.7 and +0.8 ms indented; their median deltas were +0.1 and +0.5 ms respectively. The candidate allocated about 0.48 MB more compact and 0.54 MB more indented across 48 cases. All 384 baseline/candidate cross-reader checks passed. A reader built from historical commit `c041499` (version 1.1.0) applied all 96 generated candidate case/format combinations, and both current readers replayed all 898 historical fixture/reader combinations exactly. These are synthetic inputs and do not establish production prevalence; timings vary with system load.

### Large-array anchors experiment

The generator can use unique, equality-verified anchors and equal runs around them when a trimmed array region exceeds the existing 1,024-cell alignment limit. Both trimmed sides are limited to 512 items, and fingerprint text to 262,144 characters combined. A fingerprint is materialized before the text budget is checked, so this is not a peak-memory bound. The monotonic greedy anchors are not an optimal alignment; duplicate-heavy, reordered, differently serialized equivalent objects, or more than eight unmatched elements can fall back to the existing strategy. Operations use existing patch types and are selected only if smaller in the requested format.

On Windows 10.0.26340 and .NET 10.0.16, seed `20261209`, baseline `ce5d888` versus this change, two warmups and seven iterations yielded the following representative results (bytes are UTF-8; timings and allocations are per generation):

| Case and format | Baseline → candidate bytes | Median ms | Managed bytes |
|---|---:|---:|---:|
| 160 items, dispersed insert, compact | 8,710 → 90 | 1.51 → 1.08 | 1,658,224 → 1,346,648 |
| 160 items, dispersed insert, indented | 16,431 → 150 | 2.58 → 0.95 | 1,414,728 → 1,400,632 |
| 160 items, mixed edits, compact | 7,503 → 118 | 1.77 → 0.84 | 1,495,448 → 1,241,576 |
| 160 items, duplicates, compact | 10,846 → 90 | 1.72 → 0.60 | 1,478,168 → 1,210,720 |
| 160 items, unmatched, compact | 15,552 → 15,552 | 1.61 → 0.62 | 1,366,648 → 1,451,496 |
| Fingerprint budget exceeded, compact | 8,803 → 8,803 | 2.30 → 1.98 | 6,578,400 → 7,077,440 |

Across 53 synthetic cases in each format, seven patches shrank and none grew; totals were 330,309 → 217,431 compact bytes and 441,667 → 256,869 indented bytes. All round trips and 898 historical replay checks passed. Candidate patches also reached the intended documents with the baseline reader and the actual `c041499` (1.1.0) and `fd3fb1b` (1.3.0) readers, for the cases and formats tested only. Timing varied substantially between repeated runs and should not be treated as a throughput guarantee. Allocations exclude peak memory and other threads; the unmatched and budget-exceeded cases show that this optimization can add overhead without improving size.
### Interior array runs

The generator can retain one longest contiguous equal run while removing and inserting both ends using existing `rm` and indexed `a` operations. It considers at most 512 elements per side, 65,536 pairs and 262,144 fingerprint characters; a fingerprint is materialized before its size is checked. Fingerprints of composite values use their raw JSON, so differently serialized equivalent values may not match. Equality is verified after matching. Ties and a single longest run are not necessarily optimal. The candidate is skipped if an inserted endpoint is null, because historical readers reject null operation values.

When an interior candidate wins locally, the generator also builds and optimizes the original plan, including H1. It selects the new complete serialized patch only if it is strictly smaller and replaying both plans produces identical output; otherwise it keeps the original plan. This replay preserves the existing generator's output, not a guarantee that a historical baseline itself reaches an independently supplied target. The reader and the semantics of `ld` and `mv` are unchanged. Extra searches, full-plan regeneration and replay can increase time and allocations even if an enclosing candidate is ultimately discarded.

In one Windows/.NET 10.0.16 Release run against `e4438e4fc3ca732e900b1fb793a740e9c37716e8`, seed `20261209`, two warmups and seven measurements, 96 synthetic cases per format produced 477,727 → 472,126 compact bytes and 546,318 → 539,634 indented bytes. Two cases improved and none grew in each format. The root interior case changed from 3,362 → 630 compact bytes, with median generation 0.6193 → 1.3026 ms and 429,208 → 997,104 allocated bytes; application was 0.0972 → 0.0415 ms and 18,424 → 32,480 allocated bytes. The H1 interaction case changed from 3,397 → 528 compact bytes, with generation 0.7156 → 2.7467 ms and 734,336 → 1,525,248 allocated bytes; application was 0.0369 → 0.1078 ms and 26,992 → 34,328 allocated bytes. Allocations are per-thread managed bytes, not peak memory. Timing is noisy, and these synthetic cases are not representative production measurements.

All 768 baseline/candidate cross-reader checks and 898 historical fixture/reader checks passed. Separately built `c041499` (1.1.0) and `fd3fb1b` (1.3.0) readers each applied all 192 candidate case/format combinations and replayed 449 historical fixtures. These results cover only the tested inputs and readers; compatibility with other versions and the effect on private real data remain unverified.

### Copy optimization evaluations

The copy-before-overwrite pass was compared with baseline `4bec7833170359d8af87b3f2d178076cfe3bcda7` using seed `20261209`, .NET 10.0.16, two warmups and seven measurements. Across 94 synthetic cases per format, six patches shrank and none grew: compact totals were 487,654 → 470,968 bytes, and indented totals 554,190 → 537,511 bytes. In compact format, overwriting an existing source fell from 3,403 to 82 bytes and an array replacement from 3,399 to 105 bytes. Their median generation allocations increased from 55,200 to 120,536 and from 183,816 to 310,376 bytes respectively; a shifted-array barrier remained 3,396 bytes while allocations rose from 137,272 to 190,440 bytes. Timings varied substantially between runs; these synthetic numbers are not a production estimate.

All 752 baseline/candidate cross-reader checks and 898 historical fixture/reader checks passed, including compact, indented and patch-by-patch replay. The actual `c041499` (1.1.0) reader also applied all 188 candidate case/format combinations (28 containing `cp`) and replayed all 449 historical fixtures. This evidence covers only these inputs and readers. No independent base/target snapshots were available for the private real dataset, so its savings and compatibility could not be established.

The corpus includes nested copy sources with sibling edits, escaped names, null inside a copied object, stable and shifted arrays, changed sources, and bounded and over-limit nonmatches. In a Windows .NET 10.0.16 Release run against baseline `ce5d888`, the 49-case corpus reduced total compact patches from 200,989 to 187,729 bytes and indented patches from 221,956 to 208,635 bytes: three cases improved and none grew in either format. For example, the sibling-edit case fell from 6,767 to 161 compact bytes, while the shifted-array case stayed at 3,405 bytes. In two earlier runs the bounded nonmatch took 0.16–0.23 ms before and 0.19–0.24 ms after, with compact generation allocations rising from 670,616 to 759,000 bytes; the small targeted cases also incurred extra generation allocations. Timings varied substantially between runs. This synthetic result is not a production workload guarantee.

Both supplied readers round-tripped the corpus and replayed all 449 historical fixtures in each format and patch-by-patch. The separately built `fd3fb1b` (1.3.0) two-argument reader applied all 98 candidate case/format combinations, including ten containing `cp`; no other older reader is implied by that result. Duplicate property names can already cause generation to throw before copy selection, and are not newly supported.
The corpus includes repeated new properties and objects, a new source followed by shifting array insertions, repeated array values with no safe top-level source, and bounded and over-limit non-repeating cases. In a Windows .NET 10.0.16 comparison against `ce5d888`, the new-source optimization reduced the three repeated-property compact patches from 10,087 to 3,461 bytes and the corresponding indented patches from 10,176 to 3,550 bytes. Across 50 synthetic cases, three improved and none grew in either format. For eight unique large values, compact generation allocated 396,984 versus 455,984 managed bytes; median generation times across two runs were 0.112–0.159 versus 0.159–0.174 ms. Timings are noisy and the corpus is not production evidence. Both readers replayed all 449 historical fixtures in each format and patch-by-patch. A separately built reader at `89d3815` applied all 100 candidate case/format combinations, including 10 containing `cp`; no other older reader is implied compatible.

By default, the harness replays both historical fixture files in `UnitTests\Fixtures`; an alternate fixture file or directory can be supplied as a third argument. An optional fourth argument loads an older reader DLL with the two-argument `ApplyPatch` API and reports its results for candidate patches, including whether each contains `cp`. A generated-patch round-trip failure or historical replay mismatch returns exit code 1. Cross-reader incompatibility is visible in the report but does not impose a compatibility policy. The corpus contains only synthetic data.

Run the harness on the same machine and .NET runtime when comparing versions. Timings are sensitive to JIT, GC and system load; repeat runs and report the runtime and commits with results. Allocation counts are managed bytes allocated on the current thread, not peak memory or total process memory. The harness does not estimate peak memory and cannot substitute for application-specific profiling. Preserve any extra non-sensitive fixtures and record their provenance rather than presenting synthetic data as production data.

### Multiple text regions evaluation

On Windows, .NET runtime 10.0.16, seed `20261209`, baseline `ce5d88895fa7a2e41f9cd586837e2699b785be11` versus the multiple-region implementation, the 47-case corpus produced 192,327 versus 177,134 compact patch bytes and 215,827 versus 201,088 indented bytes. Four compact and three indented cases improved, with no size regressions in this corpus. The escaped UTF-16 four-edit case shrank from 7,325 to 223 compact bytes and 7,451 to 473 indented bytes. A repetitive four-edit case shrank from 1,102 to 197 compact bytes; its median generation time increased from 0.0343 to 0.0605 ms and generation allocations from 37,848 to 55,184 bytes. For that case application used 20,160 versus 26,104 bytes and 0.0151 versus 0.0145 ms. An unchanged two-edit workload of 20 strings used the same 2,906,952 generation bytes but measured 4.05 versus 6.42 ms in one run; timings varied between repeated runs. These are synthetic, local measurements, not production guarantees.

Both versions passed all 94 format-specific round trips, all 898 historical replay checks (including compact, indented and patch-by-patch checks), and all 376 cross-reader checks. The actual older reader built from `89d3815` applied all 94 candidate case/format sequences; no other reader version was tested. The greedy search is limited to four operations and can miss smaller patches, and more operations may increase application work even when their serialized size decreases.

For release decisions, separately test newly generated patches against every actual older reader version whose compatibility is promised. Keep immutable historical base/patch/expected-result fixtures, including known failures; cover exact and diverged bases using `expectedBaseJson`, unrelated edits and duplicate property names. Deploy readers before writers; retain original bases and patches, and validate rollback against newly persisted patches. The in-memory base check is not an atomic storage write: use a transaction, ETag or compare-and-swap when persisting. Never retry a base conflict without the guard.

Consider running tests under multiple cultures when touching serialization logic:

```pwsh
$env:DOTNET_SYSTEM_GLOBALIZATION_INVARIANT = "false"
$env:DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY = "false"
dotnet test JSONMorph.sln
```

## Coding Standards
- Keep public APIs documented with XML doc comments.
- Favor `Span<T>`/`ReadOnlySpan<T>` operations when manipulating JSON Pointer segments.
- Throw `InvalidOperationException` for invalid patch semantics, `ArgumentException` for malformed JSON.
- Keep classes internal unless they are part of the public surface.
- Add targeted unit tests whenever adding new behaviors.

## Branching
- Use feature branches prefixed with `feature/` for major work, `fix/` for bug fixes, and `docs/` for documentation updates.
- Keep commits small and descriptive. Reference issues in commit messages when applicable.

## Pull Requests
- Link to the issue being addressed.
- Include screenshots when the change affects docs or snippets.
- Ensure all GitHub Actions workflows pass before requesting review.

## Packaging
- Update `JSONMorph.csproj` version and release notes.
- Run `dotnet pack -c Release JSONMorph/JSONMorph.csproj`.
- Inspect the generated `.nupkg` with a tool like `nuget.exe` or `dotnet nuget`.
- Publish the package using `dotnet nuget push` to the configured feed.
