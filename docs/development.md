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

For the patch-size fixtures and UTF-8 byte measurements, run:

```pwsh
dotnet test UnitTests\UnitTests.csproj --filter FullyQualifiedName~PatchSizeTests --logger "console;verbosity=detailed"
```

### Comparing generator versions

Build each revision in an isolated worktree using `dotnet build JSONMorph\JSONMorph.csproj -c Release`, preserving its DLL and the exact commit or diff used. Build `benchmarks\PatchBenchmarks\PatchBenchmarks.csproj` in Release, then run its executable separately against each absolute DLL path:

```pwsh
dotnet build benchmarks\PatchBenchmarks\PatchBenchmarks.csproj -c Release
dotnet benchmarks\PatchBenchmarks\bin\Release\net10.0\PatchBenchmarks.dll C:\path\to\old\JSONMorph.dll
dotnet benchmarks\PatchBenchmarks\bin\Release\net10.0\PatchBenchmarks.dll C:\path\to\new\JSONMorph.dll
```

Each process checks round-trip, warms up twice and reports UTF-8 bytes and medians of five timings and per-thread allocations, for both formatting modes. Run on the same runtime and machine, record SDK, runtime, commits and working-tree changes; timing is sensitive to JIT, GC and load. Allocated bytes are not peak memory. Repeat runs and include production-representative, non-sensitive fixtures before drawing conclusions. This harness evaluates a fixed small corpus, not compatibility with other readers.

For updates, retain immutable historical base/patch/expected-result fixtures and replay them using the new reader, including legacy array-property adds, `ld` moves in both directions, nulls, escaped paths and sequential patches. Test newly generated patches separately with each actual older reader version whose compatibility is promised. Check exact and diverged bases using `expectedBaseJson`, including unrelated edits and duplicate property names. Deploy readers before writers; retain original bases and patches, and validate rollback against newly persisted patches. The in-memory base check is not an atomic storage write: use a transaction, ETag or compare-and-swap when persisting. Never retry a base conflict without the guard.

### Example measurements

On Windows, .NET runtime 10.0.15, Release, comparing the worktree immediately before these additional changes with the updated worktree in separate processes (one run, median of five), compact output:

| Case | Bytes before → after | Median ms before → after | Allocated bytes before → after |
|---|---:|---:|---:|
| Wide object, 4,000 properties | 29 → 29 | 34.044 → 6.136 | 2,551,424 → 2,956,504 |
| Wide object, 16,000 properties | 29 → 29 | 213.248 → 17.695 | 10,825,776 → 12,596,640 |
| Rotate 20 long strings | 317 → 32 | 0.102 → 0.247 | 244,976 → 236,712 |
| Reordered object properties | 128 → 31 | 0.017 → 0.047 | 34,816 → 36,672 |
| Copy opportunity | 151 → 151 | 0.006 → 0.013 | 9,560 → 9,560 |

These are illustrative local results, not guarantees. Object indexing uses extra memory, and evaluating a forward move costs time. No general structural fingerprint or generated `cp` was added: their overhead and behavior on divergent bases have not been justified by a representative corpus. The structural-order fixture improved because the bounded single-move candidate compares actual values, not because a new fingerprint was introduced.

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


