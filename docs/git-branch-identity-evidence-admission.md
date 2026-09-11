# Git current-branch identity evidence admission

`GitTool.GetCurrentReferenceAsync` and `GitTool.GetCurrentBranchAsync` return
observed branch identities, not normalized free-form shell output. The full reference
is consumed by cleanup/source-integration comparisons against frozen intent; the short
name is also used as source-workspace metadata. Contradictory command results must not
be promoted to usable identities.

## Admission contract

Both unchanged read-only commands (`symbolic-ref -q HEAD` and `branch --show-current`)
require a non-null result, `Succeeded` status, exit code zero, non-null stdout, and
**exactly empty** stderr. Failure, timeout, cancellation status, unknown status, missing
exit code, warnings and missing streams produce `null`, even if stdout looks valid.
Caller cancellation is checked before dispatch and after completion; an executor that
ignores the token cannot return an identity after caller cancellation was observed.
The original token and existing authorized Git environment are passed unchanged.

Nonempty stdout permits at most one optional final LF or CRLF. It is never `Trim()`ed.
Leading/trailing whitespace, extra rows, control characters, invalid ref components and
oversized canonical identities are rejected by the existing local-branch ref policy.
The full reference must start with the exact `refs/heads/` namespace; bare `HEAD` is not
branch-identity evidence. Short names are validated as `refs/heads/<short-name>` against
the same existing 1024 UTF-16-code-unit limit. Case and Unicode are preserved.

Only an **exactly empty, clean successful** `branch --show-current` output returns
`string.Empty`, retaining the detached-HEAD distinction from `null` (failed evidence).
A newline-only or whitespace-only output is not detached-HEAD evidence. A failed
`symbolic-ref -q HEAD` remains `null`; no branch identity is inferred for detached HEAD.

This is a read-only canonical-reference policy, not Git's stricter branch-creation
argument policy. A short literal `HEAD` or `-topic` is interpreted only as the observed
suffix of `refs/heads/HEAD` or `refs/heads/-topic`; it is never inserted into a new shell
command. Existing canonical-reference validation, mutation methods and command arguments
are unchanged. A short name containing `refs/heads/` is not stripped a second time.

## Verification and limits

`GitBranchIdentityEvidenceAdmissionTests` exercises both real GitTool entry points with
a scripted shell: contradictory outcomes/streams including detached output, malformed
framing and names, namespace/sentinel rejection, exact detached semantics, Unicode/case,
length boundaries, optional single line endings, and cancellation before/during execution.
Every completed read asserts exactly one authorized read-only query and token forwarding;
pre-cancelled reads assert zero queries. New tests are frozen before the production repair.
Existing regression test sources remain unchanged.

Separate native read-only controls observe both commands in the current checkout. They
do not create a repository, branch, worktree or detached state. Scripted-shell tests do
not constitute live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance.

These readers do not establish an atomic Git snapshot, mutation authority, independent
execution deadline, worktree custody, or complete-output transport guarantee. Other raw
path readers, previously denied work, and historical failures are outside this repair.
The Replay tuple and inherited fail-closed contracts are unchanged. NuGet direct and
transitive vulnerability auditing remains required; cached results do not attest feed
freshness.

Scope, once validated: **repository/local contract passed; live production acceptance pending**.
The full goal remains active and the overall repository/local contract has unresolved failures.

## Primary references

- [Git symbolic-ref](https://git-scm.com/docs/git-symbolic-ref): symbolic-reference reads
  and quiet detached-HEAD behavior.
- [Git branch](https://git-scm.com/docs/git-branch): `--show-current` and empty detached output.
- [Git check-ref-format](https://git-scm.com/docs/git-check-ref-format): canonical ref
  syntax and the distinct, stricter branch-creation argument policy.

The round648 source receipt records bounded, in-memory HTTPS retrieval hashes. The web
tool returned no usable content; its earlier erroneous success receipt was corrected.
No latest-version or live-production claim is made.
