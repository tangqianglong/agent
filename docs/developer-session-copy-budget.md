# Developer session copy resource boundary

`DeveloperToolExecutor.CopyDirectoryAsync`, used by `OpenAsync`, now enforces a per-invocation copy budget at the actual materialization boundary. This is a repository/local repair, not production acceptance.

## Admission and traversal

- Capture `MaxWorkspaceFiles`, `MaxWorkspaceTreeEntries`, `MaxWorkspaceFileBytes`, and `MaxWorkspaceBytes` once at entry and reject nonpositive values with the existing resource-limit `IOException`, including for an empty source. These sequential reads are **not** an atomic snapshot of externally mutable `AgentOptions`, nor a global configuration-custody repair.
- Observe cancellation before filesystem work, on each pending directory and enumerated entry, and before successful completion. Cancellation remains cooperative: a blocked native operation is not interrupted by these checks.
- Count all observed file and directory entries before admission, including ignored directories. The source root itself is not an enumerated child entry. Ignored descendants are not enumerated. This bounds the pending-directory stack by the entry budget without losing admitted empty directories.
- Enumerate nonrecursively without skipping hidden/system entries or inaccessible entries. Enumeration order is unspecified. Reject links/reparse points **before** ignoring directory names; this deliberately tightens the old ignored-directory-before-link ordering.
- Validate source containment and destination directory paths. These checks and existing opened-file validation are not atomic custody of the whole directory tree.

## Byte and destination protection

Metadata length remains only an early rejection, preserving rejection of initially oversized files before creating a target file. Output uses `FileMode.CreateNew`, so an existing target file causes failure rather than truncation or overwrite.

Every admitted source file goes through the existing `SafeFileAccess.CopyFileWithinLimitsAsync` boundary with the per-file limit and remaining aggregate allowance. That helper validates the opened source and enforces bounded stream requests and excess-before-write. Aggregate accounting uses its **actual returned byte count**, with checked addition, rather than the preliminary metadata length. The helper's cancellation, no-follow admission, read-lock release, and rental-erasure contracts are unchanged.

A failed or cancelled copy can leave an accepted prefix or newly created empty target. This method is not a transactional copy and does not roll back earlier writes. Existing `OpenAsync` session cleanup/error propagation remains unchanged. Direct private-method tests that assert no destination creation on pre-cancellation do **not** imply that public `OpenAsync` never creates its session root first.

## Evidence and limits

47 frozen tests invoke the actual existing private method via reflection: no production extraction, delegate injection, or new test seam. Tiny synthetic filesystem fixtures cover wide/deep directory exhaustion, file entries, ignored entries/subtrees, exact mixed budgets, byte controls, aggregate limits, collisions, invalid budgets, pre-cancellation, missing sources, and released file handles. Fixtures use GUID ownership markers/canaries, bounded allowlists and nonrecursive cleanup after validation.

The first frozen set exposed 25 failures and 22 controls in the pristine parent, then passed on the first candidate. Related regression found one exception-type compatibility failure: an initial `ArgumentOutOfRangeException` changed the existing resource-limit `IOException` contract. The repair retains `IOException`; one new assertion was revised (eight theory cases), without changing inherited tests or removing any rejection. The final frozen set is rerun against pristine parent production before final GREEN; original failed logs remain retained. The inherited public `OpenAsync` regressions remain part of the related selection. Byte-growth protection is **layered evidence**: existing bounded-stream tests plus review of this caller's wiring, not a deterministic native Windows append-race test. No concurrent-options mutation or link-swap race proof is claimed. The aggregate empty-file test does not constrain filesystem enumeration order, so it is not proof of a particular empty-file-after-exhaustion ordering.

Release build, exact inherited outcomes/projects, unchanged static Gates and cached direct/transitive NuGet audit are recorded in the round690 evidence. Advisory freshness is UNATTESTED. Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and other live acceptance remains outstanding; historical failures are not relabelled.

Primary references reviewed with verified TLS: Microsoft .NET `FileMode` and `Directory.EnumerateFileSystemEntries` API documentation (`net-10.0`); pinned `dotnet/runtime` `v10.0.0` `System.IO.Stream` implementation. They inform CreateNew/enumeration/CopyToAsync semantics, not security certification.

Scoped conclusion: **repository/local contract passed; live production acceptance pending**.
Overall goal: **repository/local contract NOT passed; live production acceptance pending**.
