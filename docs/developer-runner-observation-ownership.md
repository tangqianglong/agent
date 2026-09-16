# Developer runner observation and receipt ownership

## Status and scope

Round 716, 2026-09-16. Baseline: 98efb573f74fb7e86a77fe41b4424ad3abcfcf20.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.

Successor to developer-runner-fresh-patch-ownership.md (715). This is a fresh
observation-recording custody repair, not a full-suite seal or live acceptance.

## Defect and adopted boundary

RecordObservationAsync previously added the provider-owned DeveloperObservation to
session state and used it directly for verification, history, journal payloads, cycle
classification and progress. A receipt authenticator could change retained command or
receipt fields during Verify, before the runner read those fields again. Journal and
progress callbacks could likewise change the retained graph after payload serialization.
714 guarded the model action; 715 guarded the completion patch, not this graph.

The runner now captures a private DeveloperObservationSnapshot before verification or
adding the value to state. It copies the root, ordered Files and Edits lists, each
TextEditResult, CommandResult and both verification-receipt objects. All writable scalar
fields are copied exactly. Strings are shared as immutable values, including whitespace,
line endings and unpaired UTF-16 surrogates; no JSON roundtrip is used for cloning or
integrity comparison. Equal-content replacement is allowed. Initially null lists/items
and nullable fields are preserved, not silently repaired or upgraded into valid receipts.

Verification, history, observation payload/hash, cycle classification and progress use
only the private graph. After a normally returning authenticator, CompleteStepAsync,
cycle reporter or normal tool reporter, the runner checks cancellation, then the existing
accepted-action guard, then exact observation equality. Detected drift is sticky within
that snapshot and throws the existing terminal DeveloperSessionStepIntegrityException:

Developer runner observation changed during recording.

A null provider result throws the same terminal exception category before recording:

Developer tool executor returned a null observation.

Both messages are fixed and exclude payloads, paths, command outputs, signatures and
callback data. No model correction or new abort checkpoint is introduced. Directly
thrown callback primary exceptions retain their identity. Existing receipt-protocol
ArgumentException-to-false handling is unchanged. Silent cancellation and action custody
retain precedence; primary-plus-cleanup failures preserve ordered aggregation.

### Limits and unchanged contracts

This is custody, not semantic validation or a new trust authority. Existing receipt
shape, binding, snapshot-coherence and authentication protocols are unchanged. An
initially malformed non-null observation is not universally rejected at this boundary;
existing action-specific consumers/validators retain authority. The null-shape control
uses a ReadFile observation, not a claim that malformed command receipts are admissible
as Build/Test verification. Authenticated success controls retain the default V6 policy;
no test rewrites policy, receipts or durable completion to obtain a pass.

Capture adds list and object allocations while sharing string storage. There is no new
preallocation graph-count cap, atomic concurrent snapshot, producer timeout or global
memory guarantee. Comparison checks list shape/count before traversing replacements.
Concurrent writes while copying/comparing are not atomic; a transient mutation restored
before a boundary can go unobserved. After recording completes there is no perpetual
provider monitor; the retained owned observation no longer aliases the provider graph.

A journal completion or progress event may already exist when drift is detected. The
runner refuses continuation but does not roll back committed effects, rewrite the
completion, promise exactly-once execution or retract an emitted event. Recovered
observations are separately deserialized from durable payloads; their broader replay
lifecycle is not newly sealed here. Resumed-Finish action custody, all global mutable
options/state, provider rotation and live KMS remain separate work. 705-715 contracts
and protected inherited fixtures are unchanged.

Replay tuple remains exactly:
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

## Frozen tests and evidence

New fixture: tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.ObservationOwnership.cs.
SHA256: 837de4a2a066672081b1049f5452990cdbcf03b092464d28c3c86af63a8d0ce4.
510 newline-terminated source lines. It was not revised between pristine RED and GREEN.
All 281 displayed cases remained unchanged through selected regression:

- 159 field/shape mutation cases: 41 writable scalars and 12 graph-shape mutations,
  across durable completion, durable progress and local progress.
- 71 real receipt-protocol Verify callback cases across Build, Test and GetDiff,
  including null replacement of command/receipt roots during verification.
- 6 equal-content replacement and successful-Finish controls (3 are authenticated V6).
- 3 initially malformed/null-shaped ReadFile data preservation controls.
- 3 exact-UTF16 drifts with equal JSON serialization, proving JSON identity is insufficient.
- 6 actual awaited callback rendezvous, with/without mutation, bounded at 10 seconds;
  no sleeps or timing-based race claims.
- 12 thrown callback exception identity controls (IO, InvalidOperation, durable, cancel).
- 6 silent-cancellation priority controls; 3 action-before-observation priority controls.
- 6 ordered primary/cleanup aggregation controls; 4 null-root/cancellation controls.
- 2 cycle-reporter mutation controls (local/durable), with no abort checkpoint rewrite.

The test authenticator is explicitly synthetic and in-memory: a deterministic SHA512
subject marker, not a cryptographic secret/signature acceptance test. Real protocol
binding and authentication routing are exercised, but this does not attest live KMS,
HSM, key rotation, SQL, crash recovery or distributed authority.

All intervals below are UTC on 2026-09-16. Stdout hashes describe in-memory captured
process output; no new raw-log/TRX/archive directory was created.

| Run | UTC interval | Result | Stdout SHA256 |
| --- | --- | --- | --- |
| Pristine build | 12:18:44.951656-12:19:06.904818 | exit 0; 0 warnings/errors | 3cf8d7631e90313ca756a34e3e44d564e30b8f0ce413742d6449047de587c390 |
| Frozen pristine RED | 12:19:06.904818-12:19:10.589600 | 38 passed / 243 failed | 9251170bc9d9704b0ba192c0b1b7aec743c819496521c3b0623b21bcb55a772a |
| Repair build | 12:20:07.641808-12:20:17.948911 | exit 0; 0 warnings/errors | bbda07defb5c6d730606a34ff7aa6bf76b9ba5d5fa773d3f019bcf176d506137 |
| Frozen GREEN | 12:20:17.948911-12:20:20.981894 | 281 passed | 1e6ec449258efac591bd99fe2c29ed08cde0b988f02b7a4473e72774c922afb3 |
| Selected units | 12:22:22.506057-12:22:36.980081 | 3584 passed | ee985550678bfba684cd25f586ae284a12aba74cdb670841b49b5463380af4fe |
| Local integration | 12:22:36.996574-12:22:41.733684 | 11 passed | c11edd6a195d8f3c2e00789d8a2b517e3d1e5db391583e93891404a8842df05f |

Final selected result: **3584 unit + 11 integration = 3595 distinct displayed passes**,
zero failures/skips. Standalone 281 GREEN cases are included in 3584, not added twice.
The 44 class selections are exactly inherited from 715: DeveloperSessionRunnerTests now
1045, DeveloperToolExecutorTests 545, AgentOrchestratorTests 395. DurableCommandExecutorTests
214 is only the ReceiptStructure_ selection, NOT the entire class. The other counts are
unchanged from 715. Integration remains ApprovalGitOperationContractTests 7,
AgentCommandApprovalSuspensionFactoryTests 2, DeveloperSessionCheckpointWiringTests 2.
Those wiring tests compose hosts; they do not connect to a live SQL server.

Displayed-name SHA256 (sorted, newline-joined UTF8):
- 281 RED/GREEN: ce497180d50580600b1e92ad1d5ce9802c11b0f059ceedcf4f21672400e8e60d
- 3584 selected units: ef4b3cbd6990ca1251f84f15522e7f24f471a11627b78081a6e8bc55b73fac76
- 11 local integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

## Gates, audit, publication and unresolved acceptance

Nine unchanged Gates passed 12:23:01.946368-12:23:04.170055 UTC: repository text hygiene
(1650 source-inclusive text files), SDK identity, NuGet restore boundary, production-job
shell, release shell, Replay preflight, release production gate, Kubernetes production
and Azure verifier runtime. Text stdout SHA256:
d50d9f8f3aeb49c14725e8e9c5422ea56149f2b5c6de9c8edbdc2e25f020232d.
All nine documentation-inclusive Gates also passed 12:26:21.948746-12:26:24.253722 UTC
(1651 text files). Text stdout SHA256:
5ec62f213fb28d39b26331211146832528eaa000fcdfd9705577ace35129867e.
A final text check follows this evidence note before publication; Gates are not weakened.

Cached NuGet direct/transitive vulnerability audit passed 12:23:04.170055-12:23:06.292927
UTC, exit 0: 23 projects, zero reported vulnerabilities, all 23 assets unchanged and
matching inherited hashes. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness is **UNATTESTED**. NuGetAudit=true, all-mode, low-level audit and
warnings-as-errors are unchanged. A cached report is not a fresh feed attestation.

Publication scope is this runner edit, new snapshot helper, new fixture, this document
and a successor note in 715's document. Only these five paths may be staged. The three
protected untracked files and inherited fixtures remain excluded. Nonforce push targets
the existing codex/sql-fixture-cleanup-reliability branch; no new checkout/backup/tool root.
Parent 715 CI run 35094006785 is terminal failure and is not repolled. Its prior job
annotations had billing/payment/spending markers, not proof of a precise account condition.
This document precedes the new commit; it does not claim new-SHA CI acceptance.

Full .NET/TLS and other historical failures, lease/worker work, fresh advisory attestation,
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR production runs, operational rotation and
fault-recovery acceptance remain outstanding. Full objective remains ACTIVE, not blocked
merely because remote CI acceptance is unavailable while local work can still progress.

User/CRM files are untouched. No deletion, archive scan or cleanup is attempted. The
10,000,000,000-byte archive cleanup threshold is not attested as satisfied; inherited
archive size is stale and prior cleanup/scan denial is not retried. The working checkout
remains, so GitHub-only retention is not complete. No production accepted claim is made.

## Successor: verification-view custody (717)

See developer-runner-verification-view-ownership.md for fresh bound Build/Test/GetDiff
workspace-view custody and detached GetDiff expectations across recording callbacks.
It preserves the 716 observation guard and real-executor sticky snapshot guard; it does
not seal broader recovery or claim live production acceptance.
