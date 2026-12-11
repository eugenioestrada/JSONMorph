# Changelog

## Unreleased

- Consolidate generation: bounded text ranges, shared-key arrays, Unicode and per-patch Brotli are considered automatically. Candidates are compared by complete final UTF-8 size, including envelope metadata. Older readers may reject new patches; updated readers retain historical application semantics.
- Keep optimization-flag overloads as obsolete, binary-callable adapters; their flags are ignored. Generated output changes and warnings-as-errors may require source updates.
- Compression has per-patch and sequence decoding limits and may increase the size of an already-compressed batch; measure the end-to-end representation.

All notable changes to this project will be documented in this file.

## [1.3.0] - 2026-12-08

### Added
- `ApplyPatch(jsonDocument, jsonPatch, expectedBaseJson)` checks that the current document matches the original base before applying any operation. Divergence throws `InvalidOperationException` with a `Patch base conflict` message.
- Explicit `writeIndented` overloads for `GeneratePatch`, `ApplyPatch`, and `ApplyPatches` with an `IEnumerable<string>`, allowing compact output.
- Regression coverage for divergent array-valued properties, legacy patches, root and nested array insertions, and output formatting.

### Fixed
- Generated array insertions now always use explicit indices, including appends. This fixes incorrect round-trips that replaced root arrays or inserted elements into the wrong level of nested arrays.
- NuGet metadata now points to the public repository and reflects the current version and release notes.

### Compatibility and Upgrade Notes
- Existing public signatures and indented output defaults are unchanged. Compact output requires `writeIndented: false`.
- Generated append paths now include the insertion index (for example, `/Tag/1` instead of `/Tag`). The operation schema is unchanged, and existing readers already support indexed paths. Consumers asserting exact generated patch text should update their expectations.
- Persisted index-free patches retain their historical semantics: adding to an existing array property appends the complete value, including nested arrays. They are not automatically rewritten or flattened.
- Expected-base validation is **opt-in**, not a merge or per-property conflict resolver. It rejects all base divergence, including unrelated changes. Whitespace and object property order are ignored; array order and numeric JSON representations must match.
- To protect stored edits, retain their original base and adopt the guarded overload. On conflict, preserve the patch and base for explicit resolution. Existing unguarded calls do not gain conflict detection.

## [1.2.0] - 2025-11-15
- Added `JsonMorph.ApplyPatches` overloads to replay multiple patches sequentially with a single call.
- Updated README and getting-started guide with multi-patch usage examples.
- Extended unit tests to cover the new API, including validation for null entries and empty sequences.

## [1.1.0] - 2025-11-14
- Added text diff (`td`) operation for string properties to reduce patch size when generating patches.
- Updated documentation and README guidance to describe the new operation payload.
- Extended unit tests to cover text diff generation and application.

## [1.0.0] - 2025-11-14
- Initial open-source release.
- Added `JsonMorph.GeneratePatch` for producing compact JSON patch documents.
- Added `JsonMorph.ApplyPatch` for applying patches to JSON payloads.
- Comprehensive unit tests covering nested objects, arrays, formatting, and error handling.


