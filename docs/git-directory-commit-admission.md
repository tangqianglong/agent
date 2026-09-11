# Git existing-directory commit admission

## File-selection boundary

`CommitAsync` (ordinary and leased) and `CreateCommitObjectAsync` accept explicit
file selections, not recursive directory selections. A currently existing directory
is rejected before any Git attribute command is dispatched. Mixed file/directory
selections are rejected as a whole. Normalized backslash, trailing-separator and
repeated-separator directory forms are covered by the same metadata check.

The check uses `File.GetAttributes`, rather than `Directory.Exists`, so metadata
errors are not silently treated as absent files. Explicit file-not-found and
parent-directory-not-found results remain allowed to support committing deletions.
Other I/O, access, invalid-path and unsupported-path failures reject the request.
Cancellation is propagated, not translated into an admissible missing path.

The same check runs again after the existing mutation-lease checks immediately
before ordinary `add` and `commit`, and before temporary-index `read-tree` and
`add`. A file that has become a directory across the attribute, lease or preceding
mutation await boundary therefore cannot reach the next guarded operation.
Existing lease calls are retained. No new Git command or capability is introduced.

## Why a literal directory is not a literal file

A literal Git directory pathspec still selects its subtree. Checking `filter` and
`merge` for the directory pathname does not check those attributes on its children.
A selected directory can consequently report safe attributes while a selected
tracked descendant has a named driver. Syntax normalization and complete attribute
result parsing do not establish the explicit-file boundary on their own.

Existing AgentOrchestrator and SourceIntegrationCoordinator callers supply patch
or fingerprint file lists. Rejecting existing directories preserves that selection
model rather than silently adding recursive directory commit support. Exact leaf
mutation arguments remain `:(literal)<path>`; the shared attribute parser,
command environment, production allowlists, fingerprints and Replay tuple are
unchanged.

## Regression evidence

`GitDirectoryCommitAdmissionTests` contains56cases across all three public entry
paths:12native directory/descendant proofs,18directory forms,9leaf controls,
3attribute-boundary changes,2lease-boundary changes,3post-mutation changes and
9invalid metadata paths/roots. The native adapter uses read-only real Git and the
unchanged ProcessRunner. A tiny external attributes file affects only that test
process; `ls-files` is a read-only fixture operation, not a production capability.
No native mutation, driver configuration, index or new checkout is installed.

Mutation commands are recorded but never physically dispatched by this fixture.
Leaf controls simulate successful mutations to assert the unchanged arguments;
change-boundary tests allow one simulated request where required. The exact-owned
scratch file is converted into an empty directory for drift tests. Cleanup checks
its identity/type and removes only that file or empty directory, never recursively.

The initial test build failed because two backslash character literals were
incorrectly escaped; no regression tests ran in that build. Only those two literals
were corrected, with the original bytes reconstructable and original evidence
retained. Before production changes, the corrected frozen56cases produced9passes
and47failures:44crossed the allowed mutation-request boundary, while3embedded-NUL
paths reached attribute dispatch. These failures are not evidence of physical Git
mutation. Post-repair validation and exact counts are in the classified round613
report; test expectations remain frozen across RED and GREEN.

## Explicit limitations

This is not an atomic filesystem snapshot. A metadata-check-to-process-dispatch
race remains, including changes after the final check. A missing historical
directory pathspec is not distinguished from a deleted leaf by this check. It also
does not establish ancestor-link confinement or resolve ambiguity between actual
lowercase named Git attribute values and safe textual protocol markers. Broader
attribute/configuration races and production acceptance remain separate work.

Official first-party references: Git `Documentation/git-add.adoc` pathspec behavior
and `Documentation/git-check-attr.adoc` pathname queries. Their bounded HTTPS
content-hash receipts are recorded in round613; the moving upstream branch is not
claimed to be an immutable or latest release.

Overall: repository/local contract NOT passed; live production acceptance pending.
