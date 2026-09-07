# Semantic index content admission

Semantic symbols, references, call edges, diagnostics, search results and role prompt context must respect the same sensitive-file decision as the text index. Redacting `ProjectFileEntry.Content` is not enough if a later analyzer reopens the source.

## Contract

- Entries marked `IsSensitive` are excluded from C# semantic analysis before any second read. Cached project descriptor text marked sensitive is not parsed as XML, including redaction placeholders.
- Each remaining C# file still uses the existing bounded, no-follow/canonical-path `SafeFileAccess` read. Oversize, path, I/O, permission and decoding failures retain their fail-closed behavior.
- Before Roslyn sees a reread source, the existing sensitive-content policy is applied to the full decoded string. A newly sensitive source fails with the existing sanitized `UnauthorizedAccessException`, including when a stale/incorrect cached flag says allowed.
- The full decoded-text hash must equal the first admission's `ContentHash` using ordinal comparison. Missing, invalid or changed hashes fail with a sanitized `IOException` requiring a new index. No path, source, original/current hash or private diagnostic is included in that new error.
- Hash and content checks apply to the very same immutable string passed to `CSharpSyntaxTree.ParseText`; there is no extra filesystem read between these checks and parsing.
- Indexed text truncation does not weaken this check: the original index hash is already over the complete decoded file. BOM/encoding/metadata-only changes that preserve decoded text remain allowed; newline or Unicode-normalization changes do not.
- All source admission reads complete before C# symbol/reference/call/diagnostic publication begins. The public index builder does not return a partially built index on failure. Cached admitted project descriptors may already have been analyzed internally.

## Scope and limitations

The existing heuristic markers and path rules are unchanged; this is not comprehensive secret detection or a claim to sanitize arbitrary persisted/tampered graphs. An allowed source may itself mention the same identifier as a denied source; only content actually obtained from a denied file is excluded. Cached `.csproj` analysis still uses admitted indexed text, not a new raw disk read. A whole-project atomic filesystem snapshot, prevention of later disk writes, Roslyn resource limits and live production acceptance are not provided by this change. No Replay tuple/version, prompt template, model operation, hashing format, dependencies, native loading, TLS behavior or protected catalog source is modified.

## Verification

`SemanticIndexAdmissionTests` uses synthetic non-credential canaries through the actual public index/search/Planner paths, deterministic stale-admission inputs against the actual internal analyzer, and unchanged encoding/truncation/metadata controls. Baseline and fixed code use identical executable tests; no timing race or test-only read hook is needed. Evidence remains under the existing classified archive in round466, UNSEALED.

Primary references: Microsoft Learn `CSharpSyntaxTree.ParseText` API documentation (parses the supplied text), and MITRE CWE-367 (check/use state drift). These explain the design boundary; local tests, not documentation, establish this implementation's behavior.

repository/local contract NOT passed; live production acceptance pending
