# Developer recovered-patch ownership (round 711)

Date: 2026-09-16. Parent: 11e3fac18544585ecb2669cc601a8ce25298f928.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.

Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
This is a local artifact-custody repair, not a full-suite seal or live production acceptance.

## Gap and adopted contract

DeveloperAgent returned the public mutable RecoveredPatch after awaiting the progress
reporter. Its finally block then awaited CloseAsync before the caller received that
same graph. Both callbacks could change accepted recovery content. Direct executor
CreatePatchAsync ignored recovery and constructed another patch from empty Changes,
possibly attempting a second completion write. Completed recovery also lacked an
explicit terminal gate at ExecuteAsync.

- RecoveredPatch retains its public get/init shape and compatible mutable read view.
  Its initializer now captures a private deep snapshot, including every root field,
  ordered list and every FilePatch field. Admission never recaptures the public graph.
  Context/RecoveredPatch initialization order does not define recovery authority.
- Internal state checks the view against the original owned graph. Any observed drift
  latches terminal loss; restoring the view later cannot restore trust. Equal-content
  graph replacement is allowed. Comparison reuses the existing exact SamePatch helper;
  only its accessibility changed, not its algorithm or Reviewer/Judge behavior.
- Initial artifacts, including manual sessions, are validated against the session's
  frozen work-item/author identity and the existing completion-artifact semantic and
  serialized-size contract. Real completed checkpoints still require the existing
  canonical envelope/hash validation before session creation. Manual initial values
  remain trusted input construction, not independently authenticated provenance.
- The agent obtains a detached return copy before reporting recovery. It checks
  cancellation and custody after successful reporting and after successful cleanup.
  Post-cleanup checks run only if there was no primary failure and a recovered return
  exists. Primary cancellation/durable/IO errors retain identity. Cleanup failures
  retain the existing primary-plus-cleanup AggregateException order. No abort journal
  transition or model replay is introduced for artifact-integrity failure.
- New custody denials use the existing terminal
  DeveloperSessionCompletionArtifactIntegrityException (a durable checkpoint error),
  not a model-recoverable InvalidOperationException. Drift messages are fixed and do
  not interpolate rejected content. Ordinary protocol validation remains unchanged.
- Direct CreatePatchAsync exports a fresh exact copy of the completed artifact. The
  supplied replacement summary, public Changes and physical snapshot are not authority
  for an already completed result. Export requires no materialization, baseline
  computation, receipt, current lease or second checkpoint completion write.
- ExecuteAsync rejects non-Abort actions on a recovered completed session before any
  tool dispatch. Existing cancellation and durable operation/lease admission still
  precede this gate. Abort observation and cleanup remain available; MarkAbortedAsync
  and completed checkpoint store transition rules are unchanged.
- No public serialized property set, completion protocol, Replay tuple, tool schema,
  receipt format, lease rule, checkpoint transition or step-journal schema changed.
  Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

The existing RunSession_CompletedPatchReturnsWithoutLlmOrStepJournalReplay test used
Assert.Same and thus required the unsafe return alias. It was intentionally changed
after RED to Assert.NotSame plus exact canonical-artifact equality. Return reference
identity changes; payload equality and no-replay/cleanup assertions are retained.
Original main runner fixture SHA256:
9075535dea37390850e50be6ef1d405743073041d6a92fefbbdf19ff572e7b23.

## Frozen regressions and honest RED/GREEN evidence

New runner fixture: tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.RecoveredPatchOwnership.cs
SHA256: ac610b5bdf0b830a459248881144cbe543c41c83747b073cb0d87c7df6b21f63.
New executor fixture: tests/CodingAgent.UnitTests/DeveloperToolExecutorTests.RecoveredPatchOwnership.cs
SHA256: 77d750eea192cd9adcabec0d85480daca1d4c4dafe5821a52e9a4fd78c9e7473.

The first test-only build failed with two compilation errors: Succeeded instead of
DeveloperObservation.Success, and a missing Infrastructure.Execution import. Both were
corrected before any runtime RED or production edit; no assertion contract was weakened.
Superseded executor-test hash: caf7b7a67e4a0b39864e66799ee0f882127bf708b4832faba521e9bea795f640.
Failed build: 07:54:05.366595 - 07:54:57.669881 UTC, stdout SHA256:
13a9b9c4f0db3dc73d37d16f030a5563c715a5c8853b8a5efcecf0d09d91c822.
The adopted two test files above were then frozen unchanged through pristine RED and
repaired GREEN. No later test/oracle correction or production compile failure occurred.

157 cases, 97 runner and 60 executor:
- 66 runner mutations: 22 root/file/list substitutions at open-return, progress-return
  and cleanup-return boundaries. This includes null/clear/reordered collections,
  null file/command entries, every root field and all seven FilePatch fields.
- 2 exact detached-return/equal-value replacement controls with repeated invocations,
  retained output mutation, Unicode/CRLF preservation and mutable-context isolation.
- 1 sticky observed-loss/recovery-view restoration case.
- 11 malformed initial artifact cases, including identity, null shape, traversal,
  content-hash mismatch, invalid operation and serialized-size overflow.
- 3 silent callback cancellation cases; 6 primary callback exception identity cases;
  6 cleanup drift/primary-plus-cleanup aggregation controls.
- 2 bounded awaited progress/cleanup rendezvous cases, not timing-based sleeps.
- 44 direct export drift-and-sticky-restore cases: the same 22 substitutions for both
  manual and genuinely locally completed checkpoint sessions.
- 2 exact detached direct-export controls. The completed checkpoint is written through
  LocalDeveloperSessionCheckpointStore, then exposed by a read-only fixture adapter
  that throws on re-completion/materialization. The baseline provider also throws if
  called; export has no active lease. No physical workspace is materialized or cleaned.
- 12 completed-state tool-action rejection cases; 1 Abort/cancellation priority and
  1 existing durable lease-admission priority control.

All times below are UTC on 2026-09-16. Build: solution Release --no-restore, existing
.NET 10.0.400 SDK. Tests: Release --no-build --no-restore, detailed console logger.
No raw log/TRX/archive/report directory was created; output was handled in memory.

| Stage | UTC interval | Result | stdout SHA256 |
| --- | --- | --- | --- |
| Pristine build | 08:02:36.997123 - 08:02:52.818063 | 0 warnings/errors | cce32fdc89141c4988bfea3d96b5d7aa80f9e53165c6520b010b967ecaa6c025 |
| RED | 08:02:52.818063 - 08:02:56.250590 | 143 Failed / 14 Passed / 0 Skipped | df58c4a8b474a07bc014cb03f55341e9951721232b25beef5e1d510cc8d93b5d |
| Repaired build | 08:08:09.203048 - 08:08:32.437711 | 0 warnings/errors | 35677d7282efa376c08d2b3d910d8e2a440e3347478b7cd87864684d2604e851 |
| GREEN | 08:08:32.437711 - 08:08:35.492416 | 157 Passed / 0 Failed / 0 Skipped | 6a7afefce46bed2f50cfe204084231879934f93bfeb6d6525c546233b4ed094d |
| Related units | 08:12:24.508933 - 08:12:44.190621 | 2536 Passed / 0 Failed / 0 Skipped | 0c0ed9a44afa34fcd474069179599c2da2580a1120f873f45163c0d8b6bc1349 |
| Local integration contracts | 08:12:44.195189 - 08:12:49.847572 | 11 Passed / 0 Failed / 0 Skipped | 87868e365c0103e31f89f191fad8850ccb30e04ae5105db23a474a87b22a561c |

Identical RED/GREEN 157 sorted displayed names SHA256:
054c153b56bd6223d0f764ceac06f5ef890810053d96ea1d8122d8de130fbf70.
Related units names SHA256: 982bddecdb3d4e7f172e87cbe862f3c0986e940af7d5b969be7a2be1e62d573d.
Local integration names SHA256: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.
Total **2704 distinct displayed post-repair passes**, not a full-suite seal.

Related units use the following complete classes except DurableCommandExecutorTests,
which selects **only ReceiptStructure_ (214)**. RecoveredPatchOwnership_ is excluded
from this related run to keep it disjoint from GREEN. The main runner's other tests
and frozen 705-710 remain covered; frozen fixtures have not been edited.

- AgentExecutionBudgetLifecycleTests: 36
- AgentExecutionBudgetTests: 2
- AgentOrchestratorContractTests: 1
- AgentOrchestratorTests: 395
- BoundedTextTests: 3
- DeveloperActionCycleDetectorTests: 12
- DeveloperActionExecutionFingerprintTests: 4
- DeveloperActionPathAdmissionTests: 182
- DeveloperActionPayloadSerializationTests: 47
- DeveloperBaselineBytePolicyTests: 42
- DeveloperBaselineReadBudgetTests: 46
- DeveloperBaselineTraversalAdmissionTests: 37
- DeveloperCommandDurabilityTests: 5
- DeveloperCommandVerificationReceiptProtocolTests: 13
- DeveloperFileMutationDurabilityTests: 2
- DeveloperPatchVerificationReceiptProtocolTests: 14
- DeveloperSessionCompletionArtifactProtocolTests: 33
- DeveloperSessionCopyBudgetTests: 47
- DeveloperSessionRunnerTests: 220
- DeveloperToolDependencyInjectionTests: 19
- DeveloperToolExecutorTests: 392
- DeveloperToolReceiptRequirementCustodyTests: 121
- DeveloperToolSessionContractProtocolTests: 9
- DurableAgentLlmIdentityTests: 6
- DurableCommandExecutorTests: 214
- InMemoryConversationMemoryTests: 5
- InMemoryConversationSnapshotOwnershipTests: 191
- LocalDeveloperSessionCheckpointStoreTests: 12
- LocalDeveloperSessionStepStoreTests: 6
- PatchApplierTests: 13
- PostgreSqlPasswordFileAdmissionTests: 78
- ProjectIndexerBudgetSnapshotTests: 18
- ProjectIndexerTests: 46
- ProjectLockProviderTests: 9
- ProjectMemoryLifetimeTests: 24
- ProjectPathValidatorTests: 6
- ReviewerAgentTests: 3
- SourceIntegrationCoordinatorTests: 59
- SourceIntegrationFingerprintProviderTests: 118
- SourceIntegrationJournalTests: 20
- SourceIntegrationRecoveryCompositionTests: 2
- ValidationFeedbackAssemblyTests: 24

Frozen 705/706/707/708/709/710 contribute 46/98/62/82/117/146 unchanged cases.
Synchronous Judge/Reviewer escalation remains Failed; fallback, malformed artifact
quarantine, cancellation/durable priority and indexed access denial remain covered.
Local integrations: ApprovalGitOperationContractTests 7;
AgentCommandApprovalSuspensionFactoryTests 2; DeveloperSessionCheckpointWiringTests 2
(local composition, **not live SQL**).

## Gates and mandatory supply-chain audit

Nine unchanged Gates passed at 08:15:16.728690 - 08:15:19.066194 UTC: repository text
hygiene (1638 source-inclusive files), SDK identity, NuGet restore boundary,
production-job shell, release shell, Replay preflight, release digest gate, Kubernetes
production contract and Azure verifier runtime. All nine passed again with the docs at
08:21:58.946210 - 08:22:01.242992 UTC (1639 text files; text stdout SHA256:
f216f8e3871368e79fdb7d94282476e643123fd913fc6a186b9f787e0eb1bd6c).
Gate scripts and production workflows are not edited. Final evidence wording receives
an additional text check before staging.

Mandatory NuGet --vulnerable --include-transitive --format json --no-restore completed
at 08:15:19.068200 - 08:15:22.114136 UTC, exit 0: 23 projects, zero reported vulnerable
entries, 23 cached asset hashes unchanged. stdout SHA256:
031c0bcc5c55ca748e87c9b1efbb6f42577e09570eabe7b581f0d3aace3ead7e.
NuGetAudit=true, mode=all, level=low, TreatWarningsAsErrors=true are unchanged.
Advisory freshness remains **UNATTESTED**. No SDK/package/cache root was added.

## Limits, publication and continuation

This is not an immutable public API, atomic/thread-safe session or sandbox against
reflection, hostile assemblies, dishonest injected executors or filesystem tampering.
Initial capture/comparison can race a concurrent producer; mutation restored before a
check is not detected. Checks are point-in-time, not continuous locks. Cloning and
serialized validation do not impose a pre-allocation/global resource bound. Added
copy/serialization costs are not benchmarked. No completed checkpoint is rewritten or
rolled back; existing error/cleanup recovery obligations remain with the host.

Round 711 closes recovered-patch return custody. ReadFiles ownership, mutable action
graphs, public Changes consumers outside executor boundaries, whole-agent mutable
context/options and global resource/concurrency limits remain separate work. Select
one fresh verifiable gap next; do not duplicate 705-711 or repoll terminal CI runs.
Official documentation lookup returned no usable content this round; no external
source design or acceptance claim is inferred from that lookup.

Parent 710 was committed and pushed. Its exact-SHA CI run35066800287 is terminal
failure: 3 failed jobs, 6 skipped, zero step entries. Two sampled failed annotations
had billing markers; exact account condition is UNATTESTED. No parent CI was repolled.
This round's commit/push/new-SHA CI are subsequent evidence, not already claimed by
this pre-commit document. Independent branch-ref readback is not established here.

Full-suite/TLS and historical unresolved failures remain unresolved. GitHub/Azure/
Kubernetes/SQL/OIDC/Sigstore/GHCR live production acceptance is pending. User/CRM,
protected untracked files, AgentJobManager.cs and frozen 705-710 fixtures remain
untouched. Round-700 seal/pointer is unchanged and is not current HEAD. No archive
scan/cleanup, source backup, extra checkout or Git metadata deletion was attempted.
Cleanup threshold remains 10,000,000,000 decimal bytes; archive compliance and
GitHub-only retention are unestablished. Inherited denials are not retried.

## Successor boundary

Round 712 documents executor-invocation action ownership in developer-tool-action-ownership.md.
It does not close model-client/progress/journal action custody in the DeveloperAgent lifecycle.
