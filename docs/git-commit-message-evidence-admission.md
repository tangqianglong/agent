# Git commit-message execution evidence admission

## Threat and contract

A plausible commit message is not sufficient evidence of successful execution.
Previously both `GitTool` message readers accepted any result whose status was
`Succeeded`, including nonzero or missing exit codes and diagnostic stderr.
A matching run-attempt marker could therefore reconcile a pending source commit
as committed; a matching candidate or cherry-pick message could admit approval
recovery and workspace deletion despite an untrusted read.

`GetHeadCommitMessageAsync` and `GetCommitMessageAsync` now require:

- Cancellation checked immediately before dispatch and after completion.
- A non-null result with status `Succeeded` and exit code exactly zero.
- Non-null, exactly empty stderr; whitespace is not silently discarded.
- Non-null stdout. Empty and whitespace-only messages remain valid content.

Untrusted execution returns `null` (unknown evidence). Cancellation and backend
exceptions propagate, without a retry or fallback query. Unsafe revisions still
return `null` before dispatch under the existing revision admission contract.

The commands are unchanged: `git log -1 --format=%B` for HEAD and
`git log -1 --format=%B <safe-hex-revision> --` for a bounded revision. Existing
canonical capability checks, isolated environment, read-only query semantics,
7..64-character safe-revision admission and message normalization are unchanged.
CRLF and CR still normalize to LF, with only trailing LF removed. Unicode,
spaces, internal blank lines and ordinary literal marker text are not rejected.
No caller, approval state machine, source-integration state machine, mutating
command or global Git identity parser is changed.

## Verification boundaries

The new reader matrix covers both HEAD and revision reads under real `ShellTool`
with local and production canonical policy, contradictory command outcomes,
nulls, pre/post cancellation, exceptions, policy denial and unsafe revisions.
Six native controls read only this existing repository: HEAD/prior message
comparisons with an independent `git show` read, and missing-object rejection.
They create no repository, worktree, refs, commits or Git metadata fixtures.

The persisted approval endpoint cases use real `GitTool`/`ShellTool`/policy with
a controlled command backend and the existing fake Git mutations. They exercise
both candidate evidence before mutation and already-integrated evidence before
workspace cleanup. Diagnostic messages must cause `recovery-required`, with no
cherry-pick, archive or workspace deletion. Healthy controls retain successful
recovery without duplicate integration.

The source-integration cases seed `Committing` with a valid-looking run-attempt
marker. They use concrete `GitTool` with controlled `IShellTool` because the
existing coordinator fixture has virtual `C:\repo`; no such directory is created.
This is not a claim of native coordinator or real ShellTool composition. Rejected
message evidence quarantines to `ManualRecovery`/`commit-head-drift`, without
commit, reference update, patch application, rollback or validation replay.
The healthy path reads the marker twice: reconciliation, then terminal evidence
verification. Rejection stops after the first read. The initial frozen RED had
an incorrect healthy-path count of one; that initial evidence is retained and
only the healthy count was corrected before a second RED and production repair.
Older test assertions remain unchanged; optional test reader seams are reversible.

## Open completeness gap — not repaired here

Execution admission does **not** prove an untruncated or full commit message.
`BoundedTextBuffer` has internal truncation state and can keep a head/tail excerpt.
`ProcessRunner.ReadBoundedAsync` returns only its string; `CommandResult` does not
carry stdout/stderr truncation provenance. Small limits can omit a marker, and a
real commit message can contain the literal truncation marker itself. Rejecting
marker text or guessing from string length would not establish completeness.

An explicit end-to-end completeness/provenance contract, with bounded transfer
and recovery tests, remains necessary before claiming complete message evidence.
This patch does not change the buffer, process runner, result model, or their
limits. Native small-message controls do not close that gap.

## Sources and unchanged release boundary

Read-only first-party references consulted on September 11, 2026:

- Git upstream `Documentation/pretty-formats.adoc` (`%B` raw subject/body),
  `https://raw.githubusercontent.com/git/git/master/Documentation/pretty-formats.adoc`.
- Git upstream `Documentation/rev-list-options.adoc` (`-1` commit-count bound),
  `https://raw.githubusercontent.com/git/git/master/Documentation/rev-list-options.adoc`.

The count bound is not a byte-completeness guarantee. Source hashes and small
excerpts are retained in the classified round626 evidence; no upstream code was
copied. The direct **and transitive** NuGet vulnerability audit stays required;
its cached advisory feed freshness is not independently attested.

Replay tuple remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

Scoped validation is not live acceptance. Historical unrelated failures,
hosted CI billing failure, and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/
GHCR/Docker/provider acceptance remain unresolved. Overall:
**repository/local contract NOT passed; live production acceptance pending**.
