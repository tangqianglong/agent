# Developer tool workspace-snapshot ownership (round 710)

Date: 2026-09-16. Parent: d83d53531d8194213df933d176d484dd11477797.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.

Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
This closes one local custody gap. It is not a full-suite seal or production acceptance.

## Gap and adopted contract

The public ExpectedWorkspaceSnapshotSha256 setter was used as verification authority,
including a reread after awaiting the fingerprint provider. Replacing that value with
the fingerprint of an out-of-pipeline source edit could admit the altered workspace.
A successful Restore also dispatched Build before checking for source drift.

- DeveloperToolWorkspaceSnapshotState owns the expected digest separately from the
  compatible public get/set property. The first public assignment seeds a manually
  constructed session, including an explicit null/empty/invalid assignment. It is
  never silently reseeded at first execution. Caller-supplied initial identities and
  snapshots remain a trusted construction boundary, not proof of provenance.
- Freshly materialized sessions bind custody before OpenAsync returns. A manual
  session binds on real executor admission; admission without any assignment seals
  the absent baseline. The existing missing/invalid-digest checks still govern actual
  source verification. Completed recovered-patch sessions have no materialized
  workspace and are outside this new source-baseline contract.
- Public-view drift observed at a boundary latches terminal integrity loss. Restoring
  the property after that observation cannot reset the session. Equal-content string
  replacement remains compatible. Only the executor's internal controlled-edit path
  advances both authority and view after an accepted file mutation and fingerprint.
- Entry, normal return, edit preparation/mutation/fingerprint, patch completion and
  diff boundaries check both change-history and snapshot custody. Checks retain
  count-first resource admission, path/sensitivity denials and cancellation/durable
  exception priority. Abort and cleanup remain possible. The new fixed-message
  exception derives directly from Exception: it is neither recoverable model input
  nor an optional signing-provider failure. Checks are not in finally blocks.
- Expected-snapshot verification captures the owned digest before the awaited
  provider call and checks custody again on return. Command callbacks and post-command
  fingerprints are checked before further dispatch or signing. Signer callbacks are
  checked on the executor's normal return, including ordinary unsigned fallback.
  Primary signer cancellation/durable errors keep their original exception identity.
- Restore now receives an intervening fingerprint check on success as well as failure.
  Source drift yields a failed observation, no receipt and no Build dispatch. Build/
  Test drift still yields failure rather than rebaselining or accepting a receipt.
- DeveloperAgent's command/patch expectations and recovered-current-snapshot check
  use an internal custody-aware accessor. Sessions from alternative/mock executors
  that have never been admitted to the real executor retain their public snapshot
  evolution contract; this is an explicit trust boundary, not an ownership guarantee
  for arbitrary executor implementations. Existing runner tests cover compatibility.
- No public serialized property set, tool schema, Replay tuple, receipt format,
  checkpoint transition, lease rule, command argument or journal schema changed.
  Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

## Frozen regression and controls

New file: tests/CodingAgent.UnitTests/DeveloperToolExecutorTests.SnapshotOwnership.cs.
Frozen SHA256: 3eddbd69944976db16b740a3932e3a215d19a57484696b93fc592c79e923d01b.
The production baseline remained pristine until the RED selection completed.
No compile error or test/oracle correction occurred after writing/freezing the file.
The first RED also produced 112 Failed / 34 Passed. Its verbose console summary was
truncated by the tool display, so the identical pristine selection was repeated with
bounded metrics before production edits. The second run below is the adopted RED.
No raw log/TRX/report directory was created; process output was handled in memory.

146 cases:
- 84: seven boundaries (edit/diff/build/test/patch/finish/read), six substitutions
  (forged actual disk fingerprint, other hash, null, empty, invalid, uppercase),
  opened/manual sessions, all before the first tool operation.
- 2 sticky loss/restore-view cases, with Abort controls; 7 entry-cancellation cases.
- 4 pre-verification provider callbacks that try to adopt an externally changed tree.
- 9 Restore/Build/Test callbacks: tamper, primary cancellation and primary durable error.
- 3 post-command provider callbacks cannot reach the signer; 3 actual source-drift
  cases preserve failure/no-receipt/no-rebaseline behavior and stop Build after Restore.
- 9 signer callbacks: build/test/diff x success/optional-fallback/bounded awaited rendezvous.
- 6 primary signer exception-identity controls; 6 equal-value signing/fallback controls,
  using the appropriate authenticated or unsigned full receipt matcher.
- 2 controlled edit/coalescing/reversion controls; 3 mutation callbacks stop the second
  file and preserve primary errors; 1 post-edit fingerprint cannot overwrite custody.
- 4 checkpoint-completion callbacks: clean/tamper/cancellation/durable.
- 3 manual-session initial null/empty/invalid assignments cannot be silently replaced.

All times below are UTC on 2026-09-16. All test commands used Release, --no-build,
--no-restore and detailed console output. Builds used the existing .NET 10.0.400 SDK,
Release, --no-restore and the inherited artifact/cache/scratch environment.

| Selection | Start - end UTC | Result | stdout SHA256 |
| --- | --- | --- | --- |
| Pristine solution build | 06:55:17.186720 - 06:56:08.743478 | 0 warnings/errors | 74791d76a2650ff383754b867470404678470299b7318a3b50d2986a466512ee |
| Frozen pristine RED | 06:57:06.807669 - 06:57:10.326384 | 112 Failed / 34 Passed / 0 Skipped | b4e7f1bef1e7b66aebfceec00c185d2f90df26201fa349176f26586ac021ad63 |
| Repaired solution build | 06:58:16.487722 - 06:58:31.883721 | 0 warnings/errors | 576e3f935e70c6890fe56487fd85b1fdec3656d41dfb961075231a1bbee2f6e7 |
| Unchanged frozen GREEN | 06:58:31.883721 - 06:58:36.146068 | 146 Passed / 0 Failed / 0 Skipped | e2ad69485fdfec2a3622149a3696dfcd473398abc82d6edaed222405fae5cf84 |
| Related units excluding SnapshotOwnership_ | 06:59:27.206923 - 06:59:41.632092 | 2390 Passed / 0 Failed / 0 Skipped | fdbe8cd2711e0b7c946b114571b1a0e07321ec02c1fc1966a959652ebe6bec07 |
| Integration-project local contracts | 06:59:41.638238 - 06:59:46.531942 | 11 Passed / 0 Failed / 0 Skipped | c1bbbe02c2cd412c4cd071ee0f2165e418a018c3aa8ae0a39cf5277a66ff38fc |

Sorted displayed-name SHA256 (newline joined; no trailing newline):
- RED/GREEN identical 146: d44e8ac4fa06a4c441a1f487367c82f12ae7148a04030c3edefe1d2656c0961b
- Related 2390: 32daa13580c0741097a992cd0d64937e4e580d8e956183705ed4747e918d1b1a
- Integration 11: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

Total 2547 distinct displayed post-repair passes, NOT a full-suite/production seal.
Related unit selection uses the complete classes below except DurableCommandExecutorTests,
which selects **only ReceiptStructure_ (214)**, not the whole class. SnapshotOwnership_
is excluded from this related run to keep it disjoint from GREEN.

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
- DeveloperToolExecutorTests: 246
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

The unchanged frozen 705/706/707/708/709 tests contribute 46/98/62/82/117 cases.
Synchronous Judge/Reviewer escalation remains Failed; ownership rejection, ordinary
fallback, malformed-artifact quarantine, cancellation/durable priority and indexed
access denial remain covered. DeveloperToolExecutorTests 246 = 47 existing + 82 context
ownership + 117 change ownership. DeveloperSessionRunnerTests includes all 220 cases.
Integration: ApprovalGitOperationContractTests 7; AgentCommandApprovalSuspensionFactoryTests
2; DeveloperSessionCheckpointWiringTests 2 (local composition, NOT live SQL).

## Gates and mandatory supply-chain audit

Nine unchanged Gates passed at 07:02:41.635528 - 07:02:43.928508: repository text hygiene
(1634 source-inclusive files), SDK identity, NuGet restore boundary, production-job
shell, release shell, Replay preflight, release digest gate, Kubernetes production
contract and Azure verifier runtime. No Gate source was edited. The doc-inclusive rerun
passed all nine at 07:04:39.618712 - 07:04:41.929286 (1635 text files; text stdout SHA256
c9299edfdc0f3ddaf5019a0ea38d08f09181d20dfce88a9d6abf8c043577634d).
Final evidence wording receives an additional text check before staging.

Mandatory NuGet --vulnerable --include-transitive --format json --no-restore completed
at 07:02:43.931573 - 07:02:47.304581, exit 0: 23 projects, zero reported vulnerable entries,
23 cached asset hashes unchanged. stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
NuGetAudit=true, mode=all, level=low and TreatWarningsAsErrors=true remain unchanged.
Advisory freshness is **UNATTESTED**; zero cached findings do not establish current
online completeness. No SDK/package/cache root was added or relocated.

## Limits and continuation

This is not an atomic/thread-safe session, an immutable public API or a sandbox against
reflection, hostile assemblies, dishonest injected providers or arbitrary process/file
system tampering. Transient mutation restored before an observation is not detected.
Command source checks are point-in-time comparisons, not locks or continuous monitoring.
A physical edit or checkpoint commit may precede callback rejection: there is no rollback
promise. Checks prevent normal publication/further dispatch after observed loss; durable
reconciliation is still required. Extra Restore hashing and repeated change-view checks
have not been benchmarked. Mutable options/global resource/concurrency bounds remain open.

Successor round 711 closes recovered-patch return custody; see
[developer-recovered-patch-ownership.md](developer-recovered-patch-ownership.md).
ReadFiles, mutable action graphs, public change consumption outside executor boundaries
and whole-agent context remain separate gaps. Do not duplicate 705-711 or repoll
terminal CI runs.
The official documentation lookup attempted this round returned no usable source content;
no external-source design or production-acceptance claim is based on it.

Parent 709 was pushed. Its terminal exact-SHA CI run35063124581 failed: 3 failed jobs,
6 skipped, zero step entries; two sampled failed annotations had billing markers.
Exact account condition and independent branch-ref readback remain UNATTESTED. No parent
run was repolled. This round's commit/push/new-SHA CI are subsequent evidence, not claimed
as already completed by this pre-commit document.

Existing full-suite/TLS and other unresolved failures remain unresolved. GitHub/Azure/
Kubernetes/SQL/OIDC/Sigstore/GHCR live acceptance is pending. User/CRM, the three protected
untracked files, AgentJobManager.cs, all frozen ownership fixtures and round-700 seal/pointer
remain untouched. That seal is not current HEAD. No archive scan, cleanup, checkout or Git
metadata deletion was attempted. The cleanup trigger is 10,000,000,000 decimal bytes;
archive compliance and GitHub-only retention remain unestablished. Inherited denials are
not retried. Only this single workspace and existing build/cache/scratch locations are used.
