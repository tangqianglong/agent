# Developer baseline traversal admission

`DeveloperSessionBaselineFingerprintProvider` enforces the existing
`AgentOptions.MaxWorkspaceTreeEntries` and `MaxWorkspaceFiles` before payload
buffer rental, hashing, or admission of a **new** durable Developer session.
Both budgets must be positive, including for an empty workspace. Normal host
configuration validation continues to enforce its existing budget ranges.

## Admission contract

- Reuse the shared `SafeFileTree` walker with `rejectLinks: true`; do not introduce
  a second traversal implementation or a new configuration switch.
- Count each observed file or directory entry, but not the workspace root.
  Hidden/system entries count. The ignored directory entry itself counts, while
  its descendants are not traversed. A *file* named `bin` or `.git` is not ignored.
- Preserve the ignored directory names: `.git`, `.vs`, `bin`, `obj`,
  `node_modules`, `TestResults`, `.agent-workspaces` (case-insensitive).
- Reject observed entry overflow with `IOException` and the stable message
  `Developer parent workspace exceeds the tree-entry safety limit.`
- Collect manifest files incrementally; reject before adding a file beyond
  `MaxWorkspaceFiles`. No unbounded `ToList()` before checking the file count.
- Keep the walker's per-entry cancellation, explicit `IgnoreInaccessible = false`
  and `AttributesToSkip = 0`, contained-path validation and directory revalidation.
  Link/security enumeration failures are surfaced as
  `DeveloperSessionCheckpointException`, not treated as an empty subtree.

The walker rejects link entries **before** applying ignored-directory filtering.
This deliberately strengthens the old behavior for ignored directory links and
linked ancestors; they are not silently skipped. The existing per-file link check
before reading remains in place. These path-based checks do not constitute an
atomic filesystem snapshot or eliminate every filesystem replacement race.

The shared walker can buffer a directory within the tree-entry budget before
returning a file. Incremental manifest collection therefore does **not** imply
that only `MaxWorkspaceFiles + 1` filesystem entries are ever observed. It bounds
retained manifest admission as well as the separate existing tree budget; it is
not a wall-clock, total process-memory, or total I/O guarantee.

## Compatibility and durable boundary

For admitted trees, schema version `1`, marker
`developer-session-baseline/v1`, canonical relative paths, ordinal ordering,
path/decimal-length/content NUL framing, SHA-256 and lowercase digest are
unchanged. Duplicate canonical-path rejection, per-file/total byte checks,
mutation detection and whole-rental zeroing/ownership are retained.
Replay remains unchanged:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

The existing `DeveloperToolExecutor.OpenAsync` computes the parent baseline
before creating a **new** checkpoint or Developer session workspace. It needs
no change to reject an oversized parent at that boundary. Existing terminal
checkpoint reopening behavior, checkpoint stores, workspace copying, the shared
walker and `WorkspaceFingerprintProvider` are unchanged.

## Regression scope

Frozen real-filesystem tests cover seven overflowing tree shapes, exact/spare
entry budgets with independent v1 digests, hidden/system entries, all seven
ignored directory names, ignored-name files, pre-cancellation, invalid budgets,
empty v1 and file-count controls. Two tests use the executor's real default
baseline provider, durable context, lease and local checkpoint store to verify
no new checkpoint/session directory is admitted on tree overflow.

Original implementation: 39 executed, 26 passed, 13 failed. Seven public-provider
calls admitted an oversized tree; two executor cases actually created a session,
checkpoint and directory. Three invalid configurations were accepted; one failed
with the wrong exception. No fixture or compilation failure was reported.
The nine file-count tests already passed before repair: they are compatibility
and pre-rental controls, **not** a timing proof of early traversal termination.
No new link/ACL fault injection or real SQL/cloud/deployment acceptance is
established by these tests. After repair, the same 39 cases and 413 distinct related
cases passed with no reported skips. Release built with zero warnings/errors;
format and nine repository Gates passed. The 23-project NuGet direct/transitive
cached-assets audit reported no vulnerabilities/problems, but feed freshness was
not independently attested.

This is a repository/local hardening contract, not production acceptance.
Live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and provider validation remain
pending; historical unrelated failures are not cleared by this change.
