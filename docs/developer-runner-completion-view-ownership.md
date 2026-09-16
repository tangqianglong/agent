# Developer runner accepted-Finish view ownership

## Status and scope

Round 719, 2026-09-16. Baseline: 39e297386708a887c9278f030af4f0d4ac177ab3.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
Successor to developer-runner-recovery-verification-view-ownership.md (718).

This holds the accepted Finish session's verification/change view through completion
recording, reporting, patch production and physical cleanup. It covers fresh and recovered
Finish, including unbound local completion. It is not a full recovery lifecycle seal,
cryptographic admission change, full-suite pass or live production acceptance.

## Gap and adopted repair

717 protected fresh receipt recording; 718 protected recovered cursor/reconstructed
receipt-verifier callbacks. Neither retained the session view through all final Finish
callbacks. A normally returning completion journal, progress reporter, alternative patch
provider or cleanup callback could change that view after Finish acceptance, without an
immediate runner guard. Existing action and returned-patch guards do not cover independent
session-view drift when a returned patch is already detached.

The real DeveloperToolExecutor already checks owned session integrity, uses private
canonical changes for CreatePatchAsync and performs physical workspace cleanup in
CloseAsync. This is earlier fail-closed consistency and alternative-executor coverage,
not evidence that real canonical changes were freely mutable. Existing immutable
completion-artifact recovery remains separately protected.

DeveloperAgent now holds one invocation-local completionVerificationView, using the
unchanged DeveloperVerificationViewSnapshot helper with includeChanges: true:

1. Fresh Finish captures only after the existing Finish rejection check accepts it, before
   RecordObservationAsync. Recording checks the terminal view after the existing caller
   cancellation, action, observation and receipt-view checks. This covers the final journal
   callback and developer.tool.finish report without recapturing their mutated inputs.
2. Fresh developer.finish and CreatePatchAsync check caller cancellation, admitted action
   and terminal view after normal callback return, before producing the returned result.
3. Recovered accepted Finish captures after existing recovery receipt validation and the
   caller/action check, before developer.finish.resume. It checks after this report and
   CreatePatchAsync; cancellation no longer permits an extra CreatePatch call here.
4. After normally returning physical cleanup, and only without a primary failure, the
   terminal check follows existing cancellation/action, recovered-artifact and returned-
   patch checks. Existing returned-patch integrity failure retains precedence.

Terminal capture deliberately applies to ALL accepted Finish sessions. Receipt eligibility
restricts verifier custody to bound Build/Test/GetDiff, but accepted Finish ends legitimate
tool mutations even for unbound local sessions. This is view custody, not a new receipt or
semantic acceptance requirement. Rejected Finish and legitimate earlier edits are unchanged.

The existing helper compares the internal verification snapshot and exact ordinal map keys
with all seven FilePatch fields. Equal values, new identities and insertion-order changes
remain allowed. Nulls, case differences, key spelling and field values remain significant.
Real-owned workspace snapshot loss retains its sticky exception category and original
message. Alternative-view drift keeps the inherited non-payload-bearing message:

Developer runner verification view changed during recording.

The helper file is frozen; its receipt-focused comment predates this additional terminal
consumer. No private executor state is seeded or rebaselined by the production repair.
Directly thrown callback errors retain primary identity; cancellation after normal return
retains the caller token and wins over new drift detection. Primary and cleanup failures
keep ordered aggregation. Integrity failure does not become model correction or an abort
checkpoint. A journal completion or progress event can already exist before detection.

### Explicit limits and non-changes

- Boundary checks are not a perpetual observer or an atomic concurrent snapshot. Transient
  mutations restored before observation can escape, unless an existing sticky latch saw them.
- Capture starts at accepted Finish, not before every earlier prompt/model callback. No
  universal binding of an arbitrary provider's returned patch to the last receipt is added.
- No producer timeout, new memory bound, rollback, exactly-once promise or new durable
  recovery seal is introduced. Accepted journal bytes are not rewritten; prior effects are
  not rolled back. Physical cleanup continues to receive CancellationToken.None once.
- Receipt schemas, V5/V6 admission, policy versions, command identity, immutable completion
  bytes, Replay semantics and previous fail-closed contracts are unchanged. Replay tuple:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

## Frozen regression fixture

DeveloperSessionRunnerTests.CompletionViewOwnership.cs: 423 newline-terminated lines,
267 distinct displayed cases. SHA256:
31a7c07c3c4634b001d9e7c2c0e12d969bd904879e1e1e2529b5de42ec120f09.
The fixture was unchanged from pristine RED through repaired GREEN and selected regression.
Pristine source SHA256: 04e85e373d5b2bd2ee8a0f4f5044739d734059fc7bb0f77fd9f240b17a9dfbf1.
Repaired source SHA256: 8f1ae4a85f3b9935547a6d7a31f9c7ab3de422ce7e3e911b2cb3ef854109cd78.
Frozen helper SHA256: f50e8a92d6fa87389e4812a9933b052f1384e4dc7ffd1773ea7ee8e66f06ff44.
All 30 inherited protected hashes matched, including the three excluded untracked files.

Eight durable targets: fresh complete, record-progress, finish-progress, create and close;
recovered finish-progress, create and close. Test matrix:

| Cases | Contract |
| --- | --- |
| 120 | Fifteen field/map mutations at each of eight boundaries fail closed |
| 32 | Four snapshot mutations at each boundary fail closed |
| 8 | Equal values and reordered maps successfully complete authenticated V6 |
| 16 | Owned-snapshot category and observed sticky loss, including restored public value |
| 16 | Caller cancellation, with/without simultaneous drift, no extra effects |
| 32 | Four directly thrown primary types retain exact exception identity |
| 12 | Six pre-close boundaries preserve primary/cleanup ordering, thrown/detected primary |
| 16 | Awaited rendezvous, eight mutation/control pairs, bounded 10 seconds without sleeps |
| 8 | Four unbound local boundaries, mutation/control pairs |
| 2 | Existing aliased returned-patch cleanup failure keeps priority |
| 5 | Existing admitted Finish action failure keeps priority |

Durable setup uses the real runner to accept an in-memory edit/build/test/GetDiff/Finish
journal with a synthetic exact-subject authenticator. Recovery deliberately fails initial
CreatePatch after accepted Finish, then resumes the same journal without model calls.
The alternative executor normally detaches its patch BEFORE the injected callback to
separate session-view drift from already-protected result aliasing. BindSnapshot uses
existing private snapshot state in a test session; it is not real executor or SQL acceptance.

Assertions cover the exact detection boundary, no extra CreatePatch, all five accepted
serialized completions unchanged, one Close, expected progress events and no abort marker.
Fresh durable: five model calls, four tools, five Prepare/Complete and three verifications.
Recovered: zero model calls, one edit replay, zero new Prepare/Complete and six verifications.
Local: five model calls, four tools, no journal and no receipt-verifier calls.

## Executed local evidence

All intervals below are UTC on 2026-09-16. Output hashes concatenate stdout bytes then
stderr bytes, not an interleaved chronology. No raw log/TRX/archive directory was created.

| Run | UTC interval | Result | Combined output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 14:08:24.175037-14:08:44.984878 | exit 0, 0 warnings/errors | 73ba9a8467d58da835c7aa66d918526a2227de1f06650511a1b0bf24a3bc5021 |
| pristine-RED | 14:08:44.984878-14:08:48.812843 | 79 passed, 188 failed, 0 skipped | f756a83e661af7fb32b10fc8e452abea76ee1947ad4551d50acf3ac2e766f3d1 |
| repair-build | 14:09:59.653658-14:10:10.413910 | exit 0, 0 warnings/errors | ef1851e6845c1c8430cfc1f129dd76f93e3613f4b71ed5035b6f63d91ec05fb8 |
| frozen-GREEN | 14:10:10.413910-14:10:13.670954 | 267 passed, 0 failed, 0 skipped | 71e88edecb853d5135ecf57a2a09dc64e76c3db2773c726d09d01a28992d6826 |
| selected-units | 14:11:13.747288-14:11:28.757006 | 4120 passed, 0 failed, 0 skipped | 352f5c192baa7c55bac5a94541c9e14448d3904c78587c4dd0b1086a22ce3ac0 |
| local-integration | 14:11:28.760195-14:11:33.531929 | 11 passed, 0 failed, 0 skipped | 2f91f71fb6cf6450018764e64bccfa4d47aa92ec4a44aa3a95520cf7b9b13d6e |

Final selected total: **4131 distinct displayed passes, zero failed/skipped**. This is
4120 selected units plus 11 local integration cases, NOT the full suite. The standalone
267 GREEN cases are included in 4120 and must not be added again. Pristine RED was
79 passed/188 failed; the exact same 267 displayed names passed after the source repair.

RED breakdown: graph 120 failed; snapshot 32 failed; owned sticky 16 failed; cancellation
14 passed/2 failed; direct throws 32 passed; rendezvous 8 passed/8 failed; local 4 passed/
4 failed; equal values 8 passed; cleanup 6 passed/6 failed; action priority 5 passed;
returned-patch priority 2 passed. No fixture correction was needed.

The unchanged 44-class unit filter UTF8 SHA256 is:
3aefb0c19ea7da8eb06efee369a3035596aedbb9febf7897d91245a8e1d71227.
Selected runner: 1581; real executor fixture: 545; orchestrator: 395.
DurableCommandExecutorTests: 214, only ReceiptStructure_, not its whole class.
Integration: ApprovalGitOperationContractTests 7, AgentCommandApprovalSuspensionFactoryTests 2,
DeveloperSessionCheckpointWiringTests 2. Host wiring is not a live SQL connection.

Sorted newline-joined UTF8 displayed-name SHA256:
- 267 RED/GREEN: ffdd79dd4696022dfd67350bebdfde3e49061029e12eb746fd4426128e831425
- 4120 units: 3231a4cf27292784f6b5e353b9e0211db6d653304af85070b03d2a79d0133d73
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

## Gates, supply chain and publication

Nine unchanged source-and-documentation-inclusive Gates passed at
14:23:59.408247-14:24:22.572757 UTC: repository text hygiene (1658 files), SDK identity,
NuGet boundary, production-job shell, release shell, Replay preflight, release production,
Kubernetes production and Azure verifier runtime. Every Gate exited 0 with empty stderr.
Text stdout SHA256:
330de09ffb25de5a8d65ffb0d9150c8d904197ee4296576b936a89f9cc313bf6.
Canonical in-memory Gate records SHA256:
33c45b7149dfaab568509775dd7c7b14c0eb3f46c1098c0632ee198df0de00fb.
A final text check follows this evidence-only documentation update before publication;
no source, fixture or Gate behavior is changed after the passing runs.

Cached NuGet direct/transitive vulnerability audit passed at
14:19:22.610602-14:19:28.460199 UTC, exit 0: 23 projects, zero reported vulnerabilities,
23 asset hashes unchanged and matching the inherited baseline. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Stderr is empty. Advisory freshness is **UNATTESTED**; cached results do not attest a fresh
feed. NuGetAudit=true, mode all, level low and warnings-as-errors remain unchanged.
Build/test use the established SDK and explicit inherited process environment, with no
restore, package migration, new tool installation or new artifact root.

Parent 718 commit 39e297386708a887c9278f030af4f0d4ac177ab3 was successfully pushed at
13:54:11.026458-13:54:14.024338 UTC. Its production-ci run 35104926735 is terminal
completed/failure: nine jobs, three failed, six skipped and zero steps. Sampled failed
CodeQL job 104823541937 had one billing/payment/spending annotation; exact account
condition is UNATTESTED. One matching run was listed. This was checked at
13:54:57.348533-13:54:59.484381 UTC using three requests. Do not repoll terminal runs.
These are parent facts, not this new source's CI result. Inspection of the new SHA after
nonforce push is limited to four bounded requests.

Publication scope: DeveloperAgent.cs, the new completion-view fixture, this document and
a successor note in 718's document. Only these four paths may be staged. This note precedes
its commit and does not claim its own SHA or new-SHA CI acceptance. Protected user/untracked
files remain excluded; no force push, credential storage, TLS/configuration change or
additional task/subagent is introduced.

## Remaining full-goal acceptance

Full .NET/TLS and historical failures, unadopted lease/worker work, fresh advisory
attestation, operational rotation, global mutable-state work, fault recovery and all live
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain outstanding. This scoped
repair erases no historical failure. Official web attempts returned no usable content;
no external project was fetched or claimed reviewed this round.

User/CRM files are untouched. No deletion, archive scan or cleanup was attempted. The
10,000,000,000-byte cleanup threshold is not attested as satisfied; the inherited archive
size is stale and prior scan/cleanup denial is not retried. The working checkout remains,
so GitHub-only retention is incomplete. Full goal stays ACTIVE with meaningful local
progress; no overall blocked/completed or production accepted claim is made.

## Successor: invocation-context ownership (720)

Round 720 is documented in developer-runner-context-ownership.md. It isolates each
runner invocation's mutable task/plan, supplied history and legacy prompt inputs before
callbacks, while preserving the supplied public tool Context and independent execution
authority. It does not replace or weaken this accepted-Finish view guard. Its 437 frozen
new cases passed; the expanded selection passed 4557 units plus 11 local integration
cases. Those scoped results are not a full-suite or live production acceptance claim.
