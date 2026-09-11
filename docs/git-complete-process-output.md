# Git complete process-output admission

Git output can participate in repository checks and commit recovery. A successful
process exit alone does not establish that the retained text is complete. The
Host execution backend now requires **complete retained stdout and stderr** for
every verified canonical Git invocation. This includes Git routed through Host
when the deployment selects Docker for dotnet. The requirement is internal to
`ProcessInvocation`; callers have no ShellCommand or environment opt-out.

## Boundary and failure semantics

- Both streams keep the existing independent `MaxCommandOutputLength` character
  limit frozen at ProcessRunner construction. Empty output and output exactly at
  the limit are complete. The limits are not added into a shared budget.
- After each bounded read, ProcessRunner consumes `BoundedTextBuffer.IsTruncated`
  before converting it to a string. A retention overflow on either stream raises
  an IO failure, including tiny limits that cannot fit a truncation marker.
  Literal marker text within complete output is legitimate and not rejected.
- The existing separate 8x hard transfer bound remains in place for every command.
  Both readers remain concurrent. Overflow uses the existing bounded process
  termination, independent stream drain, cleanup and sanitized-failure paths.
  No excerpt is returned as successful evidence. Unconfirmed termination still
  throws `CommandProcessOutcomeIndeterminateException`, not a terminal result.
- Existing output-read-failed/settlement telemetry remains bounded; no new
  unbounded labels or payload-bearing diagnostics. Every rented output buffer is
  erased in `finally`, including exception and unused-capacity paths.
- Non-Git output retains the ordinary bounded head/tail excerpt behavior; large
  build logs do not become failures merely because their retained text is shorter.

**Conservative failure is not rollback.** A Git mutation may already have applied
before its output exceeds the limit. Do not blindly retry it. Inspect the durable
operation record and authoritative repository state under the existing approval,
identity and reconciliation policy; use manual recovery where terminal evidence
is unavailable. This change neither grants retry permission nor expands command
capabilities. Operators may provision an appropriate bounded retention limit, but
must never treat a marker-stripped excerpt as complete.

## Compatibility and scope

No changes to public ShellCommand, serialized CommandResult, durable fingerprints,
Git command arguments, message normalization, safe revisions, executable identity,
environment policy or Replay tuple. The two message readers added in the previous
change already reject unsuccessful execution evidence; they now receive failures
rather than successful excerpts through the production Host/ProcessRunner chain.
Custom backends/test fakes and persisted historical results cannot be retroactively
certified by this internal boundary. It proves retention completeness of the
**decoded stream**, not Git semantic validity, universal UTF8 fidelity, authenticity
of arbitrary text, or live production acceptance. Existing platform output-decoding
behavior is unchanged and universal encoding fidelity remains outside this scope.

## Verification

A new frozen72-case suite exercises one-character overflow on stdout/stderr,
limits1/32/4096, canonical Git name forms, non-Git compatibility, exact per-stream
boundaries, empty/host-decodable Unicode/literal-marker content, pool erasure,
sanitization, pre-cancellation, timeout-vs-read-failure settlement and option
freezing. Composed GitTool -> real ShellTool/policy -> Routed -> Host -> real
ProcessRunner tests use a clearly identified harmless test-only producer, not a
fabricated CommandResult. Eight included native controls query the existing
checkout readonly using verified Git; independent `show` output establishes
complete and deliberately undersized limits. No Docker daemon or new Git
repository is required or claimed.

Before production repair, two new fixture issues were corrected: match the
parent's output encoding instead of forcing UTF8, and generate repeated payloads
inside the child instead of exceeding the existing4096-character argument limit.
Neither output/argument policy nor existing tests were weakened. Initial freezes
and failed runs were retained; all72 final frozen cases were rerun before repair:
44failed/28passed. The accidentally early run named GREEN used unchanged production
and failed; it is explicitly not GREEN evidence. Only VERIFIED-GREEN after the
recorded production repair qualifies. Existing real UTF8 buffer tests remain.

Validation must retain all prior2417 test identities, outcomes and project
assignments, Release build, existing security/deployment/Replay Gates and NuGet
**direct plus transitive** vulnerability audit. Cached assets are not an assertion
of advisory-feed freshness. Historical failures and real GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR/Docker/provider acceptance remain unresolved.

References consulted: pinned first-party dotnet/runtime v10.0.0 Process.cs (async
process exit and output EOF are separate concerns) and git/git v2.51.0
Documentation/pretty-formats.adoc (`%B` is the unwrapped commit message). No upstream
code copied. Read receipts and hashes are in the classified round627 evidence.

Scoped status after validation: repository/local contract passed; live production
acceptance pending. Overall goal status remains repository/local contract NOT
passed; live production acceptance pending until outstanding failures and live
acceptance are resolved.
