# Canonical command display and denial diagnostics

## Contract

`CommandDisplay.FormatArguments` now captures a bounded indexed argument vector
before canonical validation and formatting. It does not validate caller indexing
and then consume a different caller enumerator. The shared bounded capture reads
caller `Count` once, rejects negative or over-limit counts, and requests at most
256 indexed values. Formatting and subsequent checks consume only that detached
array. No caller enumerator is requested.

`CommandArgumentPolicy.CaptureValid` and the existing
`CaptureProcessTransportValid` share only the bounded capture implementation;
they retain distinct validation contracts:

- Canonical arguments remain well-formed NFC text. They are never normalized or
  silently rewritten. Canonical validation still permits NUL; hard policy rejects
  control characters separately, as before.
- Native process transport still preserves well-formed non-NFC text and rejects
  embedded NUL. Native dispatch validation is not relaxed.
- Both retain the 256-entry, 4,096-UTF-16-units-per-entry and 16,384-aggregate limits.
  Canonical formatted text has a derived 33,535-character maximum so reversible
  quote/backslash escaping remains bounded by the admitted raw vector. Empty values
  are rendered as `""`; embedded quotes and trailing backslashes are escaped using
  the CommandLineToArgvW grammar, preserving argument boundaries in receipts.

A separate `FormatRejectedArguments` is used only after a denial has already been
chosen: ShellTool's existing renderable-reason branch, Docker's `Rejected` result
factory, and the routed backend's unsupported-backend rejection. Invalid canonical
input or an ordinary producer failure (`ArgumentException`,
`InvalidOperationException`, `IndexOutOfRangeException`, `NotSupportedException`)
yields empty argument diagnostics without replacing the denial or its safe message.
Cancellation and unexpected exception types are not swallowed. Non-renderable Shell
reason codes still do not read the argument list at all.

Authoritative Docker logical-result formatting continues to call the strict
`FormatArguments`. Invalid success/reconciliation result arguments must not become
an empty, apparently valid result. Hard-policy evaluation, its normalized-pass
requirement, execution admission, environment policy, TLS identity, and dispatch
semantics are unchanged. The immutable Replay tuple remains:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

This is bounded consumption and detachment, not a timeout for arbitrary producer
Count/index implementations or an atomic snapshot during concurrent indexed reads.
Rejected-command text is non-authoritative diagnostic text captured at rendering,
not a guarantee that it equals an earlier policy snapshot. The change does not make
all ShellCommand fields safe to render. Reversible formatting intentionally changes
canonical result and verification-receipt text for argument vectors that the previous
formatter collapsed, while durable operation identity remains bound to the original
argument vector and the immutable Replay tuple is unchanged.

## Verification on September 15, 2026 (round 702)

`CommandDisplayAdmissionTests` has 97 frozen cases covering bounded capture,
divergent/throwing/bounded-poison enumeration, exact text and size boundaries,
canonical-versus-native semantics, invalid inputs, routine and unexpected producer
exceptions, all three denial call sites, all seven renderable Shell reasons,
non-renderable reasons, real hard-policy path-callback mutation, and strict Docker
logical-result controls. The poison enumerator deliberately throws on its 34th
MoveNext so even the RED fixture has finite producer work. The new suite uses no
native child, Docker daemon, certificate operation or filesystem fixture. The
private logical-result factory is tested in isolation, not as live reconciliation.

On pristine production, the confirmed frozen RED run at 11:15:14-11:15:16 UTC
produced **70 failed / 27 passed**. After the production-only repair, the same tests
at 11:16:12-11:16:15 UTC produced **97 passed**, with 97 unique displayed case names
and 97 structured observations. All GREEN observations reported zero source
enumerations and zero backend/process dispatches. The test SHA-256 stayed
`ddf11752dc8a78b255c55c1d1eee0aaaf64e20232c458a4ac598772f3ae86e8f`.
Decoded UTF-8 stdout SHA-256 values were:

- Confirmed RED: `bc8749bc3f0cde19e99174885cfdd3a91faaaf9d7f275230555692499fd87aa0`.
- GREEN: `b2e42378f9614e9ba1224da5adc869e77fdd471a02e2f7eea1adf619da654a1a`.

Preparation and post-repair full Release builds each passed with zero warnings and
zero errors. Test/source compile corrections and frozen test revisions: zero.
The first RED measurement also ran all 97 cases (70 failed / 27 passed), but its
external counting harness incorrectly asserted an expected count of 107. That
harness-only estimate was corrected to 97 and RED was rerun against unchanged
production and unchanged tests. No assertion or oracle was changed to obtain GREEN.
Several read-only source-location probes failed during investigation; these were
not compilation or test failures.

The mandatory cached NuGet direct/transitive audit covered 23 projects and reported
zero vulnerable entries. The same 23 cached asset hashes were unchanged before and
after the audit. `NuGetAudit=true`, mode `all`, severity `low` and warnings-as-errors
remain enabled. Advisory-feed freshness is **UNATTESTED**; this is not evidence of
a newly refreshed advisory feed.

## Related regressions and repository Gates

The related unit run passed 1,032 cases across 22 actual classes. Its 23 requested
class filters included the filename `DurableCommandReceiptStructureTests`, but
that file extends the partial class `DurableCommandExecutorTests`. The external
class-coverage assertion correctly detected the missing requested class and stopped
before integration tests. No test case failed. The missing selection was then run
explicitly as `DurableCommandExecutorTests.ReceiptStructure_`: all three receipt
methods and 214 cases passed. The earlier 1,032 passing cases were not rerun or
counted twice. In total, related unit coverage is 1,246 distinct displayed cases
across 23 actual classes (the receipt class was selected only for those methods).

The initial related class selection covered argument policy/Unicode, admission
snapshots, hard-policy evaluation, ShellTool, execution backends, Docker invocation
and operation admission, daemon probes and cancellation, runtime admission and
expiry, native argument/environment bounds and capture, process runner/timeout,
command capture and Replay preflight. The standalone receipt selection also
verified canonical v2 first-dispatch bytes and fail-closed malformed receipt handling.

Related integration tests passed 86 cases: 10 in `DockerDaemonHealthCheckTests` and
76 in `DockerAdmissionLogTransitionRecoveryTests`, with no skips. These are local
health/log recovery tests, not live Docker acceptance. With the new 97-case suite,
this round passed **1,429 distinct displayed cases**, with no failures or skips in
the post-repair selections. This is not a complete test-suite rerun. Decoded stdout
SHA-256 values:

- Initial related unit run: `795fb5cce78ae767db6b60a145666d27271d79e9a701d056cd4cf5b8f593c783`.
- Supplemental receipt run: `930fbbb0f8739550d62ef952e9ebc5415101b9458865710fc0f55fd128a3fbc9`.
- Related integration run: `99457e1f20f33af0fd0922ab6a863bb9796c84d2bdda117426251064a6cdead2`.

All nine unchanged Gates passed: repository text hygiene, SDK identity, NuGet
restore boundary, production-validation job shell contract, release workflow shell
contract, Replay preflight, release production gate, Kubernetes production contract,
and Azure Key Vault verifier runtime contract. Gate source was compared with HEAD
before execution. No Gate, workflow or audit-policy source was changed.

Scoped conclusion: **repository/local contract passed; live production acceptance pending**.

## Evidence and acceptance limits

No round-702 archive/report directory, raw test log, TRX, source copy, helper,
manifest or seal was created. The inherited archive preparation/seal-walk and
scan/cleanup denials were not retried or bypassed. Outputs are verified in memory
and surfaced through tools; this source document is a summary, not a replacement
sealed evidence package. Round-700 sealed evidence and its old pointer are unchanged.
There is no fresh exact attestation of the inherited 11,765 raw identities, projects,
assemblies or historical outcomes. Archive capacity was not remeasured; the user's
10,000,000,000-byte cleanup trigger is not claimed to be satisfied. The temporary
checkout still exists, so GitHub-only local retention is not complete.

Official-source web queries returned no usable displayed content. Repository code
and executed tests are the basis of this repair; no external source was quoted or
used as an attestation. User/CRM files and the three protected untracked files are
outside this change.

The full production objective remains active: **repository/local contract NOT passed;
live production acceptance pending**. Historical TLS, operator disposal, catalog
freshness, lease, worker and other excluded/unadopted failures are not relabelled by
this change. Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and operational
acceptance remain pending.
