# Git worktree inspection evidence admission

`GitTool.InspectWorktreeRegistrationAsync` supplies registration evidence to workspace cleanup and
recovery. `Missing` can authorize a cleaned state; `Found` supplies path/branch/HEAD/flags checked
against cleanup intent. An unusable observation must become `Failed`, never absence or authority.
The convenience getter returns no registration for failed evidence, but safety-sensitive callers
must use the inspection API to distinguish `Missing` from `Failed`.

## Admission contract

- Require a non-null command result, `Succeeded`, exit code exactly zero, non-null stdout and
  stderr exactly empty. Status-only success, diagnostics (including whitespace), null pipes,
  cancellation, timeout, rejection and contradictory exit codes cannot authorize an observation.
- Require a nonempty `git worktree list --porcelain -z` response with NUL-delimited fields and an
  additional NUL closing each record. A new `worktree` field is not an implicit separator. Reject
  missing terminators, leading/extra empty records, unframed tails and unknown fields.
- Validate every record before returning even if the target has already matched. Reject duplicate
  canonical paths anywhere, using the existing platform path case policy. Paths must be fully
  qualified before canonicalization; never resolve relative evidence against the host CWD.
- Keep full 40/64 hexadecimal HEADs (case-normalized). An unborn branch may have an all-zero HEAD:
  do not apply the separate reference inspection nonzero-object-ID requirement here. A non-bare
  record needs HEAD and exactly one branch/detached disposition. Bare excludes HEAD, branch and
  detached. Duplicate fields and contradictory flags fail closed.
- Preserve bare, branch, detached, locked/prunable flags and NUL-framed reasons, including spaces,
  Unicode and line breaks. Do not trim or line-split paths/reasons. Only a fully validated list
  with no target match establishes `Missing`.

## Scope and limitations

No worktree removal, reference mutation, cleanup-manager logic, cancellation transport policy,
command environment, lease deadline or Replay tuple changed. The parser validates observed bytes;
it does not prove an atomic snapshot, repository custody or stream completeness if truncation
happens exactly at a valid record boundary. It does not add a process timeout or secure against
an already compromised Git executable. Existing custody and complete-output policies remain required.

New tests run the real GitTool over a recording fake shell and assert one read-only query, safe
Git environment and no mutation/retry. Negative cases cover both missing-target and already-matched
contexts. Existing tests are unchanged. A separate native control only lists the current repository;
no new worktree/repository is created for this scope.

## Primary-source basis

Version-pinned Git v2.51.0 `builtin/worktree.c`, `show_worktree_porcelain`:
https://github.com/git/git/blob/v2.51.0/builtin/worktree.c
The function emits the field terminator and an additional record terminator. Bare omits identity
fields. The version is an inspected reference, not a claim to be the latest Git release.
The web citation service returned no usable content; fixed-version source was read directly and
its content hash recorded alongside the native control. No third-party implementation was copied.

Scoped verification does not close historical TLS/disposal/freshness/worker/lease failures, establish
NuGet advisory-feed freshness or certify real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance.

repository/local contract passed; live production acceptance pending
applies only after the scope's recorded gates pass; overall outstanding failures remain separate.
