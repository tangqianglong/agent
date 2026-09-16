# Developer runner verification-view ownership

## Status and scope

Round 717, 2026-09-16. Baseline: 4ba1525797242eb79988707bc74ae91ece38378f.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
Successor to developer-runner-observation-ownership.md (716).

This is fresh receipt-recording consistency and defense in depth, not a new receipt
protocol, full-suite seal, recovered-session seal or live production acceptance.

## Boundary and repair

716 detached observations and receipts, but RecordObservationAsync did not check whether
an authenticator, step-completion callback or progress reporter changed the retained
DeveloperToolSession verification views. GetDiff expectations held a shallow array of
mutable FilePatch views. An alternative executor could then return a modified patch at
Finish without the recording boundary rejecting the drift.

The real DeveloperToolExecutor already owns private change state and detects public-view
drift at tool boundaries. This repair does NOT establish that its canonical changes were
freely mutable. The patch protocol hashes changes before authenticator.Verify; the
shallow array alone is not evidence of a second, post-callback hashing vulnerability.
The adopted improvement is earlier fail-closed recording consistency and detached
expectation inputs, including coverage for alternative executors.

A new invocation-local DeveloperVerificationViewSnapshot captures only fresh bound
Build/Test/GetDiff records: logical command workspace present, supported action and a
nonblank durable tool-session identity. Build/Test retain the workspace snapshot string;
GetDiff additionally copies the exact dictionary key-to-FilePatch graph. The seven file
fields are copied via the unchanged OrchestrationArtifactSnapshot.CaptureFile helper.
Immutable strings are shared, including exact UTF-16 and null fields; null map values are
preserved. No JSON cloning, canonicalization or semantic repair is introduced.

Fresh receipt expectations use these owned values. Normally returning verification,
CompleteStepAsync, cycle-progress and normal-progress boundaries run, in order:

1. Existing cancellation check.
2. Existing accepted-action check.
3. Existing observation check.
4. Verification-view check.

The check reads VerificationWorkspaceSnapshotSha256 through the existing internal
getter. Real-executor snapshot integrity loss remains sticky and preserves the existing
DeveloperToolWorkspaceSnapshotIntegrityException category and message, including when a
callback observes the loss and restores the public string. It does not advance, seed or
rebaseline executor-owned state. Alternative-session snapshot drift and GetDiff map
drift throw the existing terminal DeveloperSessionStepIntegrityException, with fixed text:

Developer runner verification view changed during recording.

Dictionary comparison uses exact ordinal keys and all seven file fields, not the public
case-insensitive comparer. Equal-content replacement and insertion-order changes remain
valid. Count is checked before replacement traversal. Observed drift is sticky within
the new snapshot. No rejected paths, content or callback values enter the new message.

Directly thrown callbacks retain primary identity. Existing receipt-protocol handling of
ArgumentException remains unchanged. Cancellation/action/observation priorities and
ordered primary-plus-cleanup aggregation are preserved; no model correction or new abort
checkpoint is added for integrity loss.

### Explicit limits

This is custody, not additional semantic admission or a universal trust authority.
Command-only capture does not claim authority over the change map. Read/team/control and
unbound actions do not allocate this patch snapshot. Existing recovered expectations keep
their separate validation path; broader recovered callback custody remains unsealed.
There is no perpetual monitor after RecordObservationAsync, nor a new universal binding
between the last receipt and every alternative provider's later CreatePatch result.

Capture adds a dictionary and detached file objects for bound GetDiff. Strings are shared;
there is no new preallocation count cap, global memory bound, producer timeout or atomic
concurrent snapshot. Concurrent copying/comparison is not atomic. A transient change
restored before observation can go unnoticed, except for an already-latched executor
snapshot violation. The change-view helper is not substituted for real executor state.

A durable completion or progress event may already exist when drift is detected. The
runner refuses continuation; it does not roll back effects, rewrite the completion,
retract emitted events or promise exactly-once execution. Fail-closed contracts and
frozen 705-716 fixtures remain unchanged.

Replay tuple remains exactly:
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

## Frozen tests and evidence

New fixture: tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.VerificationViewOwnership.cs.
414 newline-terminated lines; SHA256:
e12f11d0c21b0da1b314d8086daa8e75b6920d478a3c48186e2984949f0f2518.
The fixture was not revised between pristine RED and GREEN. All 151 displayed cases:

- 1 independent inventory of every writable FilePatch property.
- 45 GetDiff mutations: seven fields and eight map-shape/key/value mutations at three boundaries.
- 36 snapshot mutations: four forms across Build/Test/GetDiff and three boundaries.
- 9 equal-content/reordered-map successful Finish controls, under default authenticated V6.
- 9 existing executor-owned snapshot exception controls, plus 9 observed-then-restored sticky-loss cases.
- 4 awaited journal/progress rendezvous cases, using 10-second bounds without sleeps.
- 3 exact UTF-16 drift cases whose JSON representations collide.
- 12 directly thrown callback primary-identity cases.
- 9 cancellation/action/observation precedence cases.
- 6 ordered primary/cleanup aggregation cases.
- 6 initially malformed null-file/null-string/null-snapshot preservation controls; receipts are
  omitted before recording and the sequence ends in explicit Abort, NOT successful V6 admission.
- 2 command-only map-scope controls, also ending in Abort, not accepted completion.

The in-memory authenticator inherited from 716 binds exact subjects using synthetic SHA512
markers. Real command/patch receipt binding code is exercised, NOT cryptographic acceptance.
Snapshot-ownership controls explicitly admit a test session into the existing private state;
they are not a real executor, SQL database or live signing-provider test.

All timestamps below are UTC on 2026-09-16. Outputs were captured in memory, not new rawlog/TRX directories.

| Run | UTC interval | Result | stdout SHA256 |
| --- | --- | --- | --- |
| Pristine build | 12:59:28.735698-12:59:49.545384 | exit 0, 0 warnings/errors | 4e708cfd41a9ea886d40ba4db27e7ebeb74ae3ee349e101ab638127ac1b58b33 |
| Pristine RED repeat | 13:00:10.094018-13:00:12.680175 | 44 passed, 107 failed | 05611cc8b67a629719d02d4636cba855afacb7de267fea53eb6229cced5f0b64 |
| Repair build | 13:01:02.793780-13:01:13.389437 | exit 0, 0 warnings/errors | 25ba0ea9c4200eed469e7b92a44a45702cc8d62d719819b40555216f88a42f87 |
| Frozen GREEN | 13:01:13.391438-13:01:16.346824 | 151 passed | 495b51fa186b9898caec73a62e6ba71557d24f68fcefc8f6747a074f6d88401e |
| Selected units | 13:02:25.096851-13:02:39.796838 | 3735 passed | f7fee60af46bf84fd3d6f13276b73529337cd625d9dfe814d12c5b88f002707a |
| Local integration | 13:02:39.799841-13:02:44.571541 | 11 passed | 811258a41cd6477f2b5f8664c44c469c3e79f6f2742539a60fbd93c5371571d2 |

The first pristine RED also displayed 44 passed/107 failed. It was repeated, without edits,
only to retain bounded metadata after the initial output was truncated. No RED count is
included in the final pass total. GREEN 151 is contained in the 3735 selected units.
Final selected total: **3746 distinct displayed passes, zero failed/skipped**. Not a full suite.
The unit filter is identical to 716's 44-class selection; UTF8 SHA256:
3aefb0c19ea7da8eb06efee369a3035596aedbb9febf7897d91245a8e1d71227.
Runner: 1196; real executor fixture: 545; orchestrator: 395.
DurableCommandExecutorTests: 214, ONLY the ReceiptStructure_ selection, not its entire class.
Integration: ApprovalGitOperationContractTests 7, AgentCommandApprovalSuspensionFactoryTests 2,
DeveloperSessionCheckpointWiringTests 2. Host wiring is not a live SQL connection.

Displayed-name SHA256 (sorted, newline-joined UTF8):
- 151 RED/GREEN: 2300d77925e09b94bcc0afb996dc7883fd9ec7e3d0ad52ebec4b6595cdcaa530
- 3735 selected units: 8ffe182a9120c681ac42695dd7dc95b680c04db5e802bb9135ef89434f45ee79
- 11 local integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

## Gates, audit and remaining acceptance

Nine unchanged source-inclusive Gates passed 13:03:11.931661-13:03:14.167767 UTC: text
hygiene (1653 text files), SDK identity, NuGet restore boundary, production-job shell,
release shell, Replay preflight, release production, Kubernetes production and Azure
verifier runtime. Text stdout SHA256:
86c43b995e00427370cdc0b4d35fd1edb3fabb936552843201775adfb630c234.
All nine documentation-inclusive Gates passed 13:08:39.272671-13:08:41.468632 UTC
(1654 text files); text stdout SHA256:
fd1624bd58d3f0de18b876c4b5e88c1e88362e2d620a9170e5e0dda5cf92aaaa.
A final text check follows this evidence note before publication; no Gate is weakened.

Cached NuGet direct/transitive audit passed 13:03:14.170271-13:03:17.481144 UTC, exit 0:
23 projects, zero reported vulnerabilities, all 23 asset hashes unchanged and matching
the inherited baseline. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness remains **UNATTESTED**. NuGetAudit=true, all-mode, low-level audit and
warnings-as-errors are unchanged. Cached results do not attest a freshly queried feed.

Only this runner edit, new helper, new fixture, this document and a successor note in
716's document are publication paths. Protected user/untracked files are excluded.
Nonforce push targets the existing branch; no new checkout/backup/tool root is created.
Parent 716 run 35095944748 is terminal completed/cancelled and is not repolled. Only that
parent run was inspected; a second same-SHA parent run was not inspected. A sampled failed
job had billing/payment/spending markers, not proof of an exact account condition.
This document precedes the new commit and does not claim new-SHA CI acceptance.

Full .NET/TLS and historical failures, lease/worker work, fresh advisory attestation,
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance, operational rotation, fault
recovery and global mutable-state work remain outstanding. Official web lookups returned
no usable source content this round; no external project was fetched or claimed reviewed.
Full goal remains ACTIVE: local progress is not blocked by unavailable remote acceptance.

User/CRM files are untouched. No deletion, archive scan or cleanup is attempted. The
10,000,000,000-byte cleanup threshold is not attested as satisfied; inherited archive
size is stale and prior scan/cleanup denial is not retried. The working checkout remains,
so GitHub-only retention is incomplete. No production accepted claim is made.

## Successor: recovered verifier custody (718)

Round 718 extends the same invocation-local verification-view protection to cursor
restoration and post-edit-replay receipt checks, with cancellation-before-drift priority.
See developer-runner-recovery-verification-view-ownership.md for the frozen 118-case
RED/GREEN evidence and the unchanged selected regression scope. Broader recovery
callback custody and live production acceptance remain unsealed; this does not revise
717's recorded evidence or turn the full goal into a completed one.
