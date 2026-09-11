# Workspace fingerprint link admission

`WorkspaceFingerprintProvider` is a durable command input boundary, not just a
hashing utility. `DotnetTool` computes its fingerprint before constructing and
submitting a `DurableCommandRequest`. A root whose ancestor is a junction, or an
ignored-directory link inside that root, must not silently become admissible.

## Fail-closed traversal

The provider uses the existing `SafeFileTree` with `rejectLinks: true`.
That walker validates the root ancestry, contained paths and directories again
before consuming entries. It rejects link/reparse entries **before** filtering
ignored directory names. Security-enumeration failures become
`InvalidOperationException("Workspace fingerprint cannot safely enumerate workspace files.")`.
The pre-existing direct-root rejection and pre-read file-link checks remain.
A pre-cancelled token is checked before entering shared traversal.

The previous eager per-directory `OrderBy` traversal is removed. The overall
observed-tree ceiling is 1,000,000 entries; the independent existing 250,000-file
and 20 GiB payload limits remain. Entry overflow is fail-closed with
`InvalidOperationException("Workspace fingerprint exceeds the tree-entry safety limit.")`.
This includes empty and ignored-directory entries themselves, but not ignored
descendants or the root. Shared enumeration explicitly includes hidden/system
entries and does not suppress inaccessible-path failures. No new option or
injected traversal test seam is introduced.

The tree ceiling is a new tightening: formerly admitted trees above that ceiling
are now rejected. The selected regression suite does **not** create a million-entry
fixture or establish measured process-memory/latency bounds. The shared walker's
small-budget overflow tests validate its algorithm; the production ceiling wiring
is verified in the source. The walker may retain a whole directory up to its entry
budget. These path checks are not a handle-held filesystem snapshot and do not
eliminate all concurrent replacement races.

## Compatibility

Ordinary ignored directories remain excluded, case-insensitively:
`.git`, `.vs`, `.idea`, `bin`, `obj`, `TestResults`, `node_modules`,
`.codingagent-journal`. Files bearing those names remain eligible. Ignored **links**
and link ancestors now reject deliberately; they are not empty subtrees.

Marker `workspace-input/v1`, canonical relative-path normalization, ordinal file
ordering, decimal length/content NUL framing, lowercase SHA-256, duplicate canonical
path rejection, byte checks, mutation checks and whole-rental erasure are unchanged.
Sorting through hashing/cleanup and the Append helper are preserved literally.
`DotnetTool`, `DurableCommandExecutor` and the Developer baseline provider are not
modified. Restore/build retain `VerifyThenRetry`; no command replay policy changes.
The Replay tuple remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Regression evidence and limits

55 cases use only tiny owned temporary trees. Real directory link creation must
succeed; it cannot silently pass or skip. Coverage includes all eight excluded
names at root/nested positions, linked ancestors, existing root/nonignored-link
rejection, ordinary v1 controls, ignored-name files, pre-cancellation and durable
restore/build admission using the real tool/provider. A recording durable executor
counts requests; a rejecting shell prevents any physical process dispatch.

The initial RED was 30 passes/25 failures: 24 actual link admissions plus one
incorrect **test oracle** for the existing build replay class. Only that oracle
was corrected to the unchanged `VerifyThenRetry` before any production repair.
Original artifacts and freeze are retained. Corrected frozen RED: 31 passes and
24 admission failures (18 public fingerprint admissions, 6 durable requests).
No fixture failures or physical command executions are claimed as defects.
The corrected frozen 55 cases then passed after repair, as did 1,109 distinct
related cases (1,164 final passes; no reported skips). Release built with zero
warnings/errors; format and nine repository Gates passed. The 23-project NuGet
direct/transitive cached-assets audit reported no vulnerabilities/problems;
feed freshness remains independently unattested.

Primary reference: the official `dotnet/runtime` `EnumerationOptions` source.
Its default skip/inaccessible behavior explains the shared walker's explicit
options; no external code was copied and no latest-runtime claim is made.

This is a repository/local security contract, not live production acceptance.
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/provider validation and unrelated
historical failures remain outside the scope of these fixtures.
