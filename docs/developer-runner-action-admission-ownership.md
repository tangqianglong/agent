# Developer runner action admission and callback custody

## Status and scope

Round 714, 2026-09-16. Baseline commit: 7183825eadbb10154acbe0cf12445ca135618091.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall goal: **repository/local contract NOT passed; live production acceptance pending**.

Successor to developer-runner-tool-dispatch-ownership.md. That round's detached tool dispatch,
replay behavior, helper and frozen 170-case fixture are unchanged. This round adds custody of
a freshly returned, accepted model action across prompt-lease release and subsequent callbacks.
It does not make the whole session, its observations, or its returned patch immutable.

## Defect and adopted boundary

Previously, CompleteAsync returned the mutable model action inside a using block, but the
prompt-memory lease was disposed before action serialization, repeated-action checks and
validation. A disposal callback retaining the model's result could rewrite an executable field,
repair an originally invalid action, shrink an oversized payload, or evade repeated-action
termination. Later journal/progress/conversation callbacks could also modify an accepted action
outside round 713's tool-call wrapper. Finish could consume a changed Summary after reporting
an earlier accepted canonical payload.

The runner now performs the existing synchronous admission sequence inside the prompt lease:

1. Check cancellation; increment the call counter.
2. Serialize with the unchanged bounded canonical serializer.
3. Apply the unchanged full-payload cursor and execution-fingerprint repetition rules.
4. Run the unchanged validator, including count-first edit admission.
5. On success, retain a private DeveloperToolActionSnapshot of the model action.
   On model-correctable rejection, retain the already serialized payload and rejection observation.

The snapshot is not exposed to model, conversation, journal or progress providers. It compares
all 15 action shapes, base Reason and the ordered edit graph using the existing exact UTF-16
comparison. It shares immutable strings, copies at most the already admitted 50 edits, accepts
equal-content list/object replacement, and distinguishes malformed surrogates even when their
JSON encodings collide. No JSON roundtrip cloning or new limit/validator/serializer is added.
Invalid edit counts are never sent to the snapshot helper. A rejected action's later mutation
cannot turn it into dispatch: its original canonical payload and failed, uncounted observation
are recorded, with only its sealed runtime type used by recording/identity logic, not its fields.

After a successful release, accepted-action drift raises DeveloperSessionStepIntegrityException
with the fixed payload-free message: Developer runner action changed after model admission.
Cancellation is checked first. The same check runs at observation-recording entry, after receipt
verification, after durable step completion, after cycle/progress reporting, after conversation
execution, before a recoverable error becomes a correction, after final reporting/patch creation,
and after successful physical cleanup of a successful fresh return. The old tool-dispatch check
still runs and keeps its original diagnostic, including its model/tool/both-alias drift cases.

A callback can already have committed a journal record, message or tool side effect before the
post-callback check. The runner refuses further continuation, rather than claiming to undo that
work. In particular, mutation after CompleteStepAsync leaves its earlier canonical completion
persisted; no rollback or automatic replay-elimination guarantee is introduced.

### Ordering and resource behavior

Admission exceptions are captured with ExceptionDispatchInfo and rethrown only after lease
release. This preserves the prior priority of a thrown Dispose failure over admission failure,
while retaining the original admission exception/stack. A nonrecoverable callback failure is
not replaced by a mutation failure. Existing recoverable categories are unchanged; conversation
correction is allowed only if the admitted action is intact. Primary-plus-cleanup failures keep
their existing aggregate order. Silent cancellation after successful callbacks wins over drift.

The prompt reservation now includes synchronous bounded serialization/validation/snapshot work;
capacity and waiting policy are unchanged. This is not a new whole-session allocation budget,
producer timeout, thread-safety mechanism, sandbox, global option snapshot, or performance claim.
Simultaneous mutation during synchronous copying and mutation restored before a check are not
made atomic or reliably observable. Once a round has completed and its action is no longer used,
this check is not a perpetual monitor of every old model result.

## Regression oracle and development history

New fixture: tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.AdmissionOwnership.cs.
Final SHA256: 6b14bbef003da68f874aaaaa9777cb4cc16dc6dc75ae20d2f75de3c38affc567.
All 149 final cases were identical from corrected pristine RED through final GREEN:

- 50 field/shape mutations during prompt-lease release across all 15 registered action shapes.
- 30 journal/progress mutations, with the earlier canonical completion payload/hash unchanged.
- 15 unchanged-action controls, including exact strings and equivalent edit-graph replacement.
- 1 malformed-surrogate/identical-wire control.
- 5 release-time repairs of rejected inputs, including zero edits and 51 null entries.
- 1 release-time shrink of an oversized serialized action.
- 1 release-time attempt to evade the repeated-action limit.
- 3 Finish drift boundaries: final progress, patch creation and physical close.
- 5 conversation drift cases on success or recoverable failure; 3 unchanged correction controls.
- 24 nonrecoverable primary-identity cases at six boundaries.
- 6 silent-cancellation priority cases at those boundaries.
- 2 real awaited journal/progress rendezvous (10-second bounds, no sleeps).
- 2 disposal-priority controls with deferred oversized/malformed admission failure.
- 1 integrity-primary plus physical-cleanup aggregate-order control.

This was not first-attempt GREEN. The initial fixture hash was
4521c9a53c791311d78ce335580ecd363ad97449707a9f12396c6f8961ab9ff2.
Its Finish setup omitted a prior edit: GetDiff was unsuccessful, so Finish was correctly rejected
and the model queue was exhausted instead of entering final callbacks. Initial pristine build
passed; initial RED was 113 failed/36 passed. Initial repair build passed but 14 tests failed
(135 passed). The fixture was corrected by adding one valid edit before build/test/getDiff and
moving the target Finish round from 4 to 5. No mutation, outcome assertion, or case was removed.
The production repair was unchanged. A fresh pristine-baseline RED and repaired GREEN were
then run against this exact corrected fixture. Frozen fixtures 705-713 were never edited.

All intervals below are UTC on 2026-09-16; stdout hashes refer to captured command bytes.
No new disk rawlogs/TRX/archive directories were created.

| Run | UTC interval | Result | stdout SHA256 |
| --- | --- | --- | --- |
| Initial pristine build | 11:14:39.829590-11:15:01.355143 | 0 warnings/errors | 44d06c464b5c3aa675c7ecb5c48c8124154cf94859125850908545edc4366adf |
| Initial fixture RED | 11:15:01.355143-11:15:04.723398 | 36 passed, 113 failed | f2b6767432d52f49a969e030db235b24a4055303f89e7134a563f8ace8122f51 |
| Initial repair build | 11:18:43.973084-11:18:54.956550 | 0 warnings/errors | 8214ac405228f72029ec8471e8c15f6e835b69b585a58128e049c43ea860521f |
| Initial fixture on repair | 11:18:54.956550-11:18:57.736610 | 135 passed, 14 failed | 3fdb98de32024e06bddcab91531242df5b606956238e7e6bd41b21ece81ee771 |
| Corrected pristine build | 11:22:22.219735-11:22:30.042797 | 0 warnings/errors | 9bf87db077ef496cc187c065ab8407c22beda1accba25a80e9a5443fd0d5304d |
| Corrected pristine RED | 11:22:30.042797-11:22:32.804831 | 45 passed, 104 failed | b699e9c500a914047a9361007514b861341c86cf28ef74df289809210e126431 |
| Corrected repair build | 11:24:16.114889-11:24:22.784971 | 0 warnings/errors | dd9ec9ce7c3baaf778023ee7823a4eaae98e5a323354262b2e9697259650f244 |
| Corrected GREEN | 11:24:22.784971-11:24:25.561893 | 149 passed | b9935b5ef0821d05d8a24c9fd849701609e6de35797b8eceb932f3c1c6a99605 |
| Selected units | 11:25:54.357403-11:26:08.917342 | 3123 passed | 87b2664b10b185fe41543eafe09f7ca2f12fb91fea5605771248e9c7495dfbd7 |
| Local integration | 11:26:08.920356-11:26:13.649168 | 11 passed | 852a5c9d4ad2ecd95588fa93fbb56b21b49c121449f221248c041f8386235516 |
| Additional prompt-policy units | 11:34:43.518946-11:34:45.896840 | 52 passed | 8cbe84c55a57560d97281ad760771993fcdbdfd8c7e5307a0550bfdb2d8a1316 |

Final displayed local outcomes: **3175 unit + 11 integration = 3186 distinct passes**, zero
failed/skipped in these adopted selections. The standalone 149 GREEN cases are included in
3123 and are not added twice. This is not the full suite, a new raw-evidence seal, a benchmark,
a real SQL test, or live production acceptance.

Sorted displayed-name SHA256 (UTF-8, newline-joined):
- Final 149 RED/GREEN: a7ab75ff07e35651f65d1ccc120194d5301e4933e0296063dd823e3b0986dd4a.
- Selected 3123: 71226987d33b250074fc1ffa30d80cae89357ea135066df14b85e9ec968309af.
- Frozen round-713 170 included: e07c6d7ccdb4a6d2626c82b402d6b583537c09d710ff3892e22e25f89bd04f9e.
- Prompt-policy 52: 7efb213efc90b1d2f1624a93266682546aea177084def12db08f9b532c54a7ef.
- Integration 11: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.

The selected unit filter is the OR of FullyQualifiedName~CodingAgent.UnitTests.<class>.
for these classes. DurableCommandExecutorTests is the exception: only its ReceiptStructure_
method prefix is included, not that whole class. Counts:

- AgentExecutionBudgetLifecycleTests: 36
- AgentExecutionBudgetTests: 2
- AgentOrchestratorContractTests: 1
- AgentOrchestratorTests: 395
- AgentPromptMemoryGateTests: 18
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
- DeveloperSessionRunnerTests: 636
- DeveloperToolDependencyInjectionTests: 19
- DeveloperToolExecutorTests: 545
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

The additional disjoint class is AgentPromptPolicySnapshotTests: 52. Integration selects
ApprovalGitOperationContractTests (7), AgentCommandApprovalSuspensionFactoryTests (2), and
DeveloperSessionCheckpointWiringTests (2). The latter is host composition, not live SQL.

## Gates, audit and unchanged identities

Nine unchanged repository Gates passed 11:29:25.037193-11:29:27.221669 UTC: text hygiene
(1645 files before this document), SDK identity, NuGet restore boundary, production-job shell,
release shell, Replay preflight, release production gate, Kubernetes production contract, and
Azure verifier runtime. All nine also passed after documentation changes at
11:37:15.279033-11:37:17.481483 UTC; text hygiene covered 1646 files
(stdout SHA256: 121475e21b0881c0edf558c5cc0b84cfafbfd815170b108d0ca800f6dfe8f91e).

Mandatory NuGet direct/transitive cached-assets audit ran 11:29:27.237312-11:29:30.269868 UTC:
exit 0, 23 projects, zero reported vulnerability entries. All 23 assets hashes were unchanged
and matched inherited values. Stdout SHA256: 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
NuGetAudit=true, mode all, level low and warnings-as-errors are unchanged. Advisory freshness is
**UNATTESTED**; a cached audit is not a fresh-feed vulnerability assurance.

Build uses CodingAgent.slnx -c Release --no-restore -v minimal. Tests use --no-build --no-restore
and console detailed logging; audit uses list CodingAgent.slnx package --vulnerable
--include-transitive --format json --no-restore. Existing SDK, CLI home, assets, packages and
scratch paths are reused via the inherited explicit environment. No restore policy is weakened.

No public action schema, canonical serializer, validator, journal/receipt/lease contract,
workflow, dependency, shared snapshot helper, or Replay tuple changes. Replay remains:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

## Remaining work and operational boundaries

Next inspect fresh CreatePatchAsync result custody through physical cleanup. Round 711 protects
recovered results, but this round only guards the accepted Finish action, not the returned
CodePatch graph. Observation/receipt/result ownership and complete lifecycle journal consistency
remain separate gaps. Legacy CreatePatchAsync mode and recovered-action lifecycle are unchanged.
The receipt-verification post-check is present; no new adversarial authenticator-specific test
was added in this fixture. Existing receipt/runner regression selections passed.

Full-suite TLS and inherited unresolved failures remain unresolved. Real GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR production acceptance is still pending. The previous published SHA's
terminal GitHub failure was already inspected and was not polled again; new-SHA publication/CI
results must be reported separately rather than inferred from these local tests.

User/CRM files, AgentJobManager, protected untracked3 and frozen 705-713 fixtures are untouched.
No archive scan/cleanup or Gitmetadata deletion was attempted. The cleanup trigger remains
10,000,000,000 decimal bytes, but current archive size/compliance is unattested following earlier
denials. Publishing does not authorize removing the checkout, Gitmetadata or protected files.
The working checkout remains; GitHub-only retention is not claimed complete. No new source
backup, extra worktree, subagent, tool root or scheduled task was created.

## Successor boundary (715)

Round 715, developer-runner-fresh-patch-ownership.md, now captures tool-produced CodePatch
returns before physical cleanup and rejects observed provider-graph drift afterwards. This
includes fresh Finish and an accepted-Finish journal replay that still produces a patch.
The 714 action-admission implementation and its frozen 149-case fixture are unchanged.
Non-null fresh patch semantic validation remains at its existing boundaries; result custody
is not complete observation ownership, global immutability or live production acceptance.
