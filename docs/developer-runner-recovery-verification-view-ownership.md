# Developer runner recovered verification-view ownership

## Status and scope

Round 718, 2026-09-16. Baseline: 2ccdc47d803bc2ebf0a00657a0d666b13d62d154.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
Successor to developer-runner-verification-view-ownership.md (717).

This extends invocation-local receipt-verifier custody to the recovered cursor and the
post-edit-replay receipt checks. It is not a full recovery lifecycle seal, cryptographic
acceptance, full-suite pass or live production acceptance.

## Gap and adopted repair

717 protected fresh RecordObservationAsync boundaries. Recovery still built receipt
expectations from retained session views without checking those views immediately after
a normally returning authenticator. Cursor recovery could continue into later verifier
calls or edit replay after drift. Reconstructed validation could continue into later
checks; a last GetDiff callback could alter an alternative executor's changes before its
CreatePatch result was returned. Some snapshot mutations were already rejected later;
the RED cases establish the missing immediate boundary, not that every mutation was
previously accepted.

The real DeveloperToolExecutor already owns private canonical changes and workspace
snapshot state. This is earlier fail-closed consistency and alternative-executor coverage,
not evidence that real canonical changes were freely mutable. The existing patch protocol
hashes changes before Verify; no new post-callback rehash vulnerability is claimed.

DeveloperAgent now shares the existing eligibility rule through CaptureVerificationView:
command workspace present, Build/Test/GetDiff action and a nonblank durable session
identity. Fresh behavior is unchanged. Recovery reuses DeveloperVerificationViewSnapshot:
command actions capture the internal verification snapshot string, while GetDiff also
owns the exact ordinal key-to-deep-FilePatch graph through the unchanged shared helper.

1. ValidateAndRestoreCursor captures immediately before updating verification state,
   feeds owned values into both expectation factories, then checks the caller token and
   the view before advancing the restored round/history or allowing further replay.
2. ValidateRecoveredSnapshotReceipt captures per action at its current reconstructed
   state, passes owned values to the existing receipt protocols and checks cancellation
   then view integrity after normally returning verification, before evaluating the
   existing invalid-receipt branch or continuing toward Finish.
3. No snapshot is held across legitimate edit replays. The existing V5 metadata-first
   and V6 authenticated reconstruction checks remain in force; two successive workspace
   generations can be recovered normally.

Normally returning cancellation takes priority over view drift and retains the caller's
CancellationToken. Directly thrown verifier errors bypass the new postcallback checks
and retain primary identity. Existing receipt-protocol ArgumentException handling is
unchanged. A false validation result without drift still follows existing fail-closed
receipt handling; the repair never turns an invalid receipt into success. Primary and
cleanup failures keep their existing ordered aggregation. Integrity failure does not
become a model correction or a new abort checkpoint.

The helper implementation is unchanged apart from its scope comment. It still reads the
existing internal VerificationWorkspaceSnapshotSha256 getter, preserving the real-owned
sticky DeveloperToolWorkspaceSnapshotIntegrityException and its message. It neither seeds
nor rebaselines private executor state. Alternative-session snapshot drift and exact
GetDiff key/all-seven-field drift use the inherited non-payload-bearing message:

Developer runner verification view changed during recording.

That wording is deliberately retained for compatibility even in recovery. Equal values,
new object identities and insertion-order changes remain allowed; exact key spelling,
nulls and field values remain significant.

### Limits and non-changes

Recovered action/observation graphs are already privately deserialized from canonical
payload strings; this change does not add another observation-copy layer. Accepted journal
completion bytes are not rewritten and existing effects are not rolled back. Replay,
receipt schemas, policy versions, counters, durable operation identity, V5/V6 admission
and completion semantics are not changed. The immutable Replay tuple is still:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

Command-only capture does not own Changes. Read/team/control and unbound actions do not
copy the patch graph. This is not an atomic concurrent snapshot, a perpetual observer,
a new copy-size bound, a producer timeout or permission to repair malformed state.
Transient mutations restored before observation may be invisible unless the existing
executor snapshot latch has already observed them. The loaded journal-list container,
recovered Finish progress callback and every later provider callback are not newly sealed.
No global relation between every alternative executor's later patch and its prior receipt
is claimed. Callback cancellation cannot preempt a blocked synchronous verifier; it is
observed as soon as a normally returning verifier hands control back.

## Frozen tests and local evidence

New fixture: tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.RecoveryVerificationViewOwnership.cs.
333 newline-terminated lines. SHA256:
225113d15869b1b298e5aa1f54e1f84d917b33c738935a0706a6b89531cc5261.
No fixture correction was needed; it is byte-identical from pristine RED through GREEN
and the selected regression run. All 28 protected inherited hashes were verified before
editing and again before staging. Production source/helper hashes still match the passing
runs, and no inherited test is weakened.

The 118 displayed cases cover:

- 30 GetDiff graph mutations: seven fields plus eight key/map/value shapes at both phases.
- 1 injection into the empty cursor map.
- 24 snapshot drifts: four forms across Build/Test/GetDiff and both phases.
- 6 equal-value/reordered-map controls resuming an already accepted authenticated V6 Finish.
- 12 existing real-owned snapshot-category/sticky-observed-then-restored controls.
- 12 caller cancellation cases, with and without simultaneous drift.
- 24 directly thrown verifier primary-identity cases.
- 4 primary/cleanup ordering cases.
- 4 synchronous verifier rendezvous cases; both sides use 10-second bounds, no sleeps.
- 1 two-generation recovery control, with two edit replays, 12 verifications and legitimate
  advancement to the second workspace snapshot.

Each scenario first seeds accepted in-memory completions through the real runner and
receipt protocols, then intentionally fails CreatePatch after accepted Finish. Recovery
uses the same journal and an empty model client. Target verifications are cursor calls
1/2/3 or reconstructed calls 4/5/6 for Build/Test/GetDiff. Rejection cases assert the exact
verifier boundary, zero/one edit replays respectively, no CreatePatch, no new LLM calls,
no Prepare/Complete writes, no progress or abort checkpoint, one Close and unchanged
serialized accepted completions. Success controls assert resumed Finish and expected
replay count rather than merely the absence of an exception.

Tests wrap the inherited RecordingTools alternative executor. Cursor map mutation cases
explicitly prefill detached retained compatibility views; the empty-map case does not.
The snapshot-category controls bind a test session to existing private snapshot state,
not a real filesystem executor or SQL store. The inherited in-memory authenticator uses
synthetic exact-subject SHA512 markers: it exercises receipt binding, not a live signing
provider or cryptographic production acceptance.

All timestamps below are UTC on 2026-09-16. Output is captured in memory; no new rawlog,
TRX, archive directory, checkout, tool root or backup is created. SHA256 below is over
stdout bytes followed by stderr bytes (not interleaved process chronology).

| Run | UTC interval | Result | combined output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 13:46:40.275130-13:47:01.353537 | exit 0, 0 warnings/errors | 632f9e00d161e58c0b02080c29b9bec00ffc5e93a2ce1c66f775b15342e5f70e |
| pristine-RED | 13:47:26.394805-13:47:30.150609 | 47 passed, 71 failed, 0 skipped | 4e031182e63d58b9680c6c1ab8f27c289cf40803eb7236869b487b62cf1ae74f |
| repair-build | 13:49:18.563750-13:49:29.845451 | exit 0, 0 warnings/errors | aa236cc5becbcd6828a1c729f485bfac76a4cbba1451b075ca84500c05c47ad4 |
| frozen-GREEN | 13:49:29.845451-13:49:32.846440 | 118 passed, 0 failed, 0 skipped | 1ffca0ee10b0f3ce0782ba65c36493fbdfbbcc6c9f1ca741da80f1958b30e8a4 |
| selected-units | 13:50:17.450307-13:50:32.223334 | 3853 passed, 0 failed, 0 skipped | 3ea6860c0f03deb6f967d5abf3d6f23901a37305e9f53c395629922677db7db3 |
| local-integration | 13:50:32.223334-13:50:37.178334 | 11 passed, 0 failed, 0 skipped | 6693c5f0ccb0e60783a9db3f2b57ca13e42ec8c33c521f5343db5cc2c29428d2 |

Final selected total: **3864 distinct displayed passes, zero failed/skipped**. This is
3853 selected units plus 11 local integration cases, NOT a full suite. The standalone
118 GREEN cases are included in 3853 and must not be added again. Pristine RED was
47 passed/71 failed; the exact same 118 displayed names passed after the source repair.

The unchanged 44-class unit filter has UTF8 SHA256:
3aefb0c19ea7da8eb06efee369a3035596aedbb9febf7897d91245a8e1d71227.
Selected runner: 1314; real executor fixture: 545; orchestrator: 395.
DurableCommandExecutorTests: 214, only ReceiptStructure_, not its entire class.
Integration: ApprovalGitOperationContractTests 7, AgentCommandApprovalSuspensionFactoryTests 2,
DeveloperSessionCheckpointWiringTests 2. Host wiring is not a live SQL connection.

Sorted newline-joined UTF8 displayed-name hashes:
- 118 RED/GREEN: c56db1fca9425afba47fd2ca5ba4dd399fa45ad9c6ae22680ef97f3866d2c5df
- 3853 units: edf7dc00ffbf558a46667490381e57fab5f101ee594da1449274525b5abaceb6
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

## Gates, supply chain and publication

Nine unchanged source-and-documentation-inclusive Gates passed at
13:52:54.815488-13:52:57.023483 UTC: repository text hygiene (1656 files), SDK identity,
NuGet boundary, production-job shell, release shell, Replay preflight, release production,
Kubernetes production and Azure verifier runtime. Every Gate exited 0 with empty stderr.
Text stdout SHA256:
b7638540c38e23f0a74a7abe98e4e7a666e0a4bf44d2efd7cbb10c5932ee9dcc.
Canonical in-memory Gate records SHA256:
f8b6da88dd175febb02afba29c99e785501391dd8d0283e1322db9f498658259.
A final text check follows this evidence-only documentation update before publication;
no source, fixture or Gate behavior is changed after the passing runs.

Cached NuGet direct/transitive vulnerability audit passed at
13:51:14.203152-13:51:17.306747 UTC, exit 0: 23 projects, zero reported vulnerabilities,
23 asset hashes unchanged and matching the inherited baseline. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Stderr is empty. Advisory freshness is **UNATTESTED**; no fresh-feed attestation is inferred
from cached results. NuGetAudit=true, audit mode all, audit level low and warnings-as-errors
remain unchanged. Build/test use the established SDK and explicit inherited process
environment with no restore, package migration or new tool installation.

Parent 717 commit 2ccdc47d803bc2ebf0a00657a0d666b13d62d154 was successfully pushed at
13:18:41.274529-13:18:44.002819 UTC after its earlier transport failures. Its new-SHA
production-ci run 35101100331 is terminal completed/failure: nine jobs, three failed,
six skipped and zero steps. One sampled failed CodeQL job 104810451977 had a billing/
payment/spending annotation; the exact account condition is UNATTESTED. The API list
reported one matching run. It was checked at 13:30:45.393571 UTC using three requests.
Do not repoll this terminal run or older terminal runs. These are parent facts, not a
claim that this new uncommitted source has passed remote CI. New-SHA inspection, if
available after the nonforce push, is limited to four bounded requests.

Publication scope is the runner edit, helper comment, new fixture, this document and a
successor note in 717's document. Only these paths may be staged. Protected user/untracked
files remain excluded. This note precedes the commit and does not claim its own SHA or
new-SHA CI acceptance. No force push, credential storage, TLS/configuration change or
additional task/subagent is introduced.

## Remaining full-goal acceptance

Full .NET/TLS and historical failures, unadopted lease/worker work, fresh advisory
attestation, operational rotation, global mutable-state work, fault recovery and all live
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain outstanding. This scoped
repair does not erase any historical failure. Official web attempts returned no usable
source content; no external project was fetched or claimed reviewed this round.

User/CRM files are untouched. No deletion, archive scan or cleanup was attempted. The
10,000,000,000-byte cleanup threshold is not attested as satisfied; the inherited archive
size is stale and prior scan/cleanup denial is not retried. The working checkout remains,
so GitHub-only retention is incomplete. Full goal stays ACTIVE, with meaningful local
progress; no overall blocked/completed or production accepted claim is made.

## Successor 719

See developer-runner-completion-view-ownership.md for accepted Finish view custody
through fresh/recovered completion recording, reporting, patch production and cleanup,
including unbound local sessions. The existing helper and this round's recovery fixture
remain frozen. The successor does not turn this scoped evidence into full-suite or live
production acceptance.
