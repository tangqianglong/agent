# Git object-identity evidence admission

## Boundary and failure mode

Approval creation and restart recovery compare Git HEAD, candidate/integration parent,
and tree identities against frozen evidence. Previously the concrete Git reader used
`CommandResult.IsSuccess` alone, then `Trim()` (with a full-ID check only for the
parent). A successful status could therefore admit a nonzero or absent exit code,
stderr diagnostics, or extra whitespace. HEAD/tree could admit malformed IDs, and
null output could throw instead of reporting unknown evidence.

The repair is confined to `GitTool.GetHeadShaAsync`, `GetCommitParentShaAsync`, and
`GetTreeShaAsync`. A private shared reader applies the same admission rules:

- Cancellation is checked before dispatch and again after the awaited read. A backend
  that returns success after cancellation cannot supply approval evidence.
- The result must be non-null, status `Succeeded`, exit code exactly zero, and stderr
  exactly the empty string. Missing stderr is not equivalent to a successful read.
- Output must be non-null and 40 through 66 characters before parsing. It must contain
  exactly one full 40- or 64-character ASCII hexadecimal, nonzero object ID, optionally
  followed by one LF or CRLF. No general whitespace trimming occurs.
- Accepted IDs are normalized to lowercase. Extra rows, bare CR, NUL, BOM,
  nonhexadecimal text, all-zero IDs and visible truncation markers are rejected.
- Invalid execution/output returns `null` (unknown), never an empty identity, guessed
  fallback or retry. Backend exceptions propagate; cancellation remains cancellation.

A syntactically valid ID is not proof that a compromised backend is truthful. This
is result admission at an existing trust boundary, not a replacement for Git object
verification, repository custody, frozen evidence or durable action journals. It also
adds no new timeout to a backend that never completes; existing execution deadlines
remain responsible for that bound.

## Contracts intentionally unchanged

The exact existing commands remain `git rev-parse HEAD`, `git rev-parse <revision>^`,
and `git rev-parse <revision>^{tree}`. Existing safe-revision admission, public method
signatures, command capability policy and sanitized Git environment are unchanged.
The shared global object-ID predicate is unchanged for other reference/mutation paths.
No caller, journal schema, approval disposition, command allowlist, mutation or cleanup
implementation was changed. In particular, this patch does not change the separate
HEAD failure disposition into the candidate parent/tree manual-recovery disposition.

Replay remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Verification

`GitObjectIdentityEvidenceAdmissionTests` exercises all three readers through the real
`GitTool`, `ShellTool` and canonical production capability policy. Its matrix includes
SHA-1/SHA-256-shaped output, case normalization, exact terminators, null/malformed
results, inconsistent execution evidence, cancellation races, backend exceptions,
unsafe revisions, policy denial and existing native repository controls. The native
controls read existing HEAD/parent/tree objects and verify object types; missing-object
controls fail closed. They create no repository, Git object, ref, index or config.

The endpoint tests restart a persisted v2 approval with concrete identity reads and
controlled read-only output. Parent/tree diagnostics, bad exits, extra rows, zero IDs
and null output must produce `recovery-required` before any HEAD read, cherry-pick or
workspace cleanup. A healthy control must still integrate exactly once and clean up
once. Mutation methods and initial frozen evidence are explicit test doubles; this is
not native mutation or live SQL evidence. The optional fake-reader adaptation preserves
existing fallback behavior and all older test assertions.

Freeze tests before observing RED, change production only afterwards, and retain the
same tests for GREEN. Re-run the inherited regression union with identical test names,
outcomes and project assignments, plus Release build, whitespace verification, existing
static Gates and NuGet direct/transitive vulnerability audit. A cached audit does not
independently attest advisory-feed freshness.

## Upstream reference and acceptance limit

Git's upstream `Documentation/git-rev-parse.adoc` explains object-name verification and
type peeling; `Documentation/revisions.adoc` defines the first-parent suffix. These
primary sources were read from the official `git/git` GitHub repository on
September 11, 2026. They inform the revision semantics; the stricter status/stderr,
nullability, framing and cancellation requirements above are this project's policy,
not a claim that Git prescribes those application-level requirements. No upstream
implementation was copied, and production command arguments were not changed to
`--verify` as part of this work.

Scoped conclusion, once its recorded Gates pass: **repository/local contract passed;
live production acceptance pending**. This does not resolve unrelated full-suite
failures, hosted CI non-execution or any outstanding live GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR/provider acceptance.
