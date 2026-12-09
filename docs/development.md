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

The harness loads each assembly in an isolated context and emits a JSON report containing both assembly paths and the runtime. Its deterministic, synthetic corpus is generated from seed `20261209`; it includes sparse edits in wide and nested documents, dispersed array insertion/removal and mixed edits, small arrays with duplicates and nulls, unmatched and over-limit arrays, array moves/insertions with duplicate values, escaped paths, Unicode, whole-document replacement, a multi-patch sequence, large repeated values and bounded and over-limit non-repeating adversarial cases, and long text with separated edits, repetitive or unrelated content, a short common interior, an oversized region and many small strings. Reorder cases cover forward and backward block moves, duplicates, reversal, a swap, a small array, and the 256/257-element analysis boundary. For each case and compact/indented output it records UTF-8 patch and final-document bytes, round-trip outcome, and median generation/application time and per-thread managed allocations (two warmups, seven measured iterations). Summaries report total bytes, savings relative to final-document snapshots, median patch size, and candidate size regressions/improvements against the baseline. This corpus is a reproducible smoke benchmark, not representative production data or an acceptance threshold.

The corpus also exercises property renames, including large and small values, duplicates, escaped paths, null, existing destinations, and many unmatched properties. Cross-object move cases cover large object and array-valued properties, small values, duplicate matches, array-element paths, and existing destinations. The baseline and candidate are measured in alternating order for each case and format to reduce order bias. The report applies each generator's new patches with both supplied readers. These checks cover only the exact baseline and candidate DLLs provided; they do not establish compatibility with any other historical version. A failed cross-reader check is reported as a compatibility result rather than hidden or treated as a harness failure. Historical fixtures are independently replayed by both readers, both formatting modes are checked against exact expected output, and multi-patch fixtures are replayed one patch at a time. Historical fixtures marked as not reaching their intended document remain replay requirements: the report records that metadata and checks the historical expected output instead of rewriting or rejecting the old patch.

The cross-object move evaluation used seed `20261209`, baseline commit `ce5d88895fa7a2e41f9cd586837e2699b785be11`, .NET 10.0.16, and three repeated paired runs. Across 48 generated cases per format, total UTF-8 patch bytes changed from 180,082 to 174,576 compact (5,506 fewer bytes, no case regressions) and from 201,782 to 195,498 indented (6,284 fewer bytes, no case regressions). The large-object move measured 2,179 → 50 compact bytes and 2,320 → 81 indented bytes; the unchanged array-valued subtree measured 3,431 → 54 and 4,130 → 85 bytes. Summed per-case median generation-time deltas varied between -0.7 and +1.6 ms compact and -0.7 and +0.8 ms indented; their median deltas were +0.1 and +0.5 ms respectively. The candidate allocated about 0.48 MB more compact and 0.54 MB more indented across 48 cases. All 384 baseline/candidate cross-reader checks passed. A reader built from historical commit `c041499` (version 1.1.0) applied all 96 generated candidate case/format combinations, and both current readers replayed all 898 historical fixture/reader combinations exactly. These are synthetic inputs and do not establish production prevalence; timings vary with system load.

By default, the harness replays both historical fixture files in `UnitTests\Fixtures`; an alternate fixture file or directory can be supplied as a third argument. An optional fourth argument loads an older reader DLL with the two-argument `ApplyPatch` API and reports its results for candidate patches, including whether each contains `cp`. A generated-patch round-trip failure or historical replay mismatch returns exit code 1. Cross-reader incompatibility is visible in the report but does not impose a compatibility policy. The corpus contains only synthetic data.

Run the harness on the same machine and .NET runtime when comparing versions. Timings are sensitive to JIT, GC and system load; repeat runs and report the runtime and commits with results. Allocation counts are managed bytes allocated on the current thread, not peak memory or total process memory. The harness does not estimate peak memory and cannot substitute for application-specific profiling. Preserve any extra non-sensitive fixtures and record their provenance rather than presenting synthetic data as production data.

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
