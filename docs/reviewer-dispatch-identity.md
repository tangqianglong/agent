# Reviewer panel dispatch identity and task settlement

## Status and reproduced gap

Round 725, 2026-09-16 UTC. Baseline: c20e383a5cf88ca803059fc312b0b1485b9d3300.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

ReviewerAgent built each LlmOperationContext inside the lazy enumerable passed to
Task.WhenAll, re-reading context.WorkItem.Id before every specialist call. The prompt
and canonical patch digest had already been materialized. A client retaining the
ordinary mutable TaskStep could therefore change its Id during an earlier specialist's
CompleteAsync callback before the next identity was constructed.

Two failures are reproduced at public ReviewAsync using deterministic client callbacks:

- A different valid Id puts later specialists under a different durable NodeKey, despite
  all experts receiving the same already-built prompt and canonical patch digest. This
  crosses logical work-item attribution; no durable SQL write or live replay is claimed.
- Null, empty, blank, oversized or embedded-control Id makes later identity construction
  throw during enumeration. ReviewAsync completes before previously-started model tasks
  settle. In the sampled pristine fan-out-four control-character case, the assertion
  that running.IsCompleted must be false observed true while all model completions
  remained unresolved. The source-level using scope releases its reservation on that
  exception path, outside an established aggregate wait.

The real AgentPromptMemoryGate fixture captures the reservation and competing-admission
state before its assertions, then checks the panel stays pending, retains full capacity
and excludes a queued competitor until every model completion settles. The retained RED
output directly shows premature completion (or wrong identity for valid replacement);
pristine memory counters were not printed separately. Their release is a source-derived
consequence, not an independently exported counter measurement. GREEN exercises all the
real gate and competing-admission assertions. Pending fixture model and admission tasks
are completed and observed in finally even when a pristine assertion fails.

This is an in-process retained-input ownership and lifecycle boundary, not proof that
model text can execute host code or that the standard client mutates TaskStep today.
Strict response parsing and round 724 output snapshots do not close a dispatch-time read
of a separate mutable input object. No reflection, custom DTO getter or timing sleep is
needed for the reproduction.

## Repair and preserved contracts

After prompt-memory admission, capture the work-item Id once for this invocation. Use
that immutable string for the other-work-item filter, current-work-item prompt line,
patch/work-item identity consistency check and every specialist operation. After the
prompt is accepted and the existing patch identity is computed, fully construct the
bounded array of specialist/operation descriptors before any model call. The dispatch
enumerable then reads only these private descriptors, immutable prompt and token; it
no longer validates or re-reads caller-owned identity data after a client has run.

The operation factory, normalization, canonical hashing, operation record, public API,
model purpose, specialist roles/order, prompt text and schemas are unchanged. The panel
is at most four entries, and all experts still start before waiting for any completion.
No serial await, partial-panel approval fallback, catch-and-ignore of client failure,
background worker, dependency or new execution path is introduced. Async specialist
methods continue to contain synchronous client throws as failed tasks, and the aggregate
wait still settles all started tasks on fault/cancellation before disposing the owned
reservation. Failure/cancel tokens, exact client failure instance, reservation weight
and single disposal are covered by the fixture.

Admission-time capture is deliberate: caller changes while queued are observed after
admission, and another invocation captures its own new identity. Invalid identity or
patch mismatch present before dispatch still rejects without any model call. Mutations
after the final dispatch do not retroactively invalidate an already-captured panel or
write input fields back to the caller. Prompt rejection still precedes canonical patch
hashing (round 723), and round 724 private result/issue capture remains unchanged.

Replay stays:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

### Limits not solved

This is not an atomic snapshot of ReviewerContext, TaskPlan, CodePatch, project index,
history or all fields of TaskStep. Unsynchronized mutation during prompt/patch-digest
assembly remains a separate boundary; materializing descriptors does not make caller
collections immutable. No claim is made that prompt text and every input graph are
transactionally consistent under arbitrary concurrent writers. The fix specifically
eliminates callback-driven identity reads and validation during specialist dispatch.

The bounded descriptor allocation is not a universal memory/RSS or CPU ceiling. Fatal
allocation/runtime failures, hung or cancellation-uncooperative clients, broader recovery,
live durable-journal behavior and other agents remain separate concerns. Source review
of a known using/aggregate boundary is not a substitute for live service load testing.

## Frozen regression fixture

ReviewerDispatchIdentityTests.cs: 316 LF newline-terminated lines, 94 distinct cases.
Fixture SHA256: 98110662725f4e22a126271fd7b96bf4945c56dc552725890cd5c2321d66a163.
The fixture is unchanged after the retained pristine RED. RED/GREEN sorted newline-joined
UTF8 displayed-name SHA256:
b217a3f705feddb997f9fea51106d9fcb7700c2591bd594f026636196ec60ffd.
Repaired ReviewerAgent.cs SHA256:
240c3596f9c5f011a6f1dc93eb235f59f1cde810ad91cb6b0ae635b2656aedb4.

Pristine failures (60):
- 30 synchronous callback identity cases: fan-out 2/3/4, first or penultimate distinct
  mutation positions, six valid/invalid replacement kinds.
- 18 pending-task cases through the real weighted memory gate: fan-out 2/4 and the same
  six mutation kinds, first or penultimate distinct positions; wrong identity or early
  return before settlement. GREEN also checks a competing full-capacity admission.
- 12 retained-input mutation plus client throw/fault/cancellation cases: fan-out 2/4,
  first/last failed expert. GREEN preserves the client failure and sibling settlement.

Pristine controls already passing (34):
- 12 malformed identity/patch-match rejection cases, zero model calls, owned lease freed.
- 8 fan-out clamp/canonical-normalization controls, including zero, negative and maximum
  integer configuration; all-started-before-settlement and reverse-completion ordering.
- 12 final-callback mutation cases, with no retroactive input validation/writeback.
- 2 real-gate admission/per-invocation capture cases, including caller changes while queued.

## Execution evidence

All intervals are UTC on 2026-09-16. Output hashes concatenate stdout then stderr.
Build uses the pinned existing SDK and dotnet build CodingAgent.slnx --no-restore -c
Release --nologo -m:1 /nr:false. Tests use dotnet test <project> --no-build --no-restore
-c Release --filter <selection> --logger console;verbosity=normal. The established
explicit execution environment, artifacts, temp and NuGet cache paths are reused.
No rawlog, TRX, copied checkout or new output/tool/archive root is created.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 17:21:40.269175-17:22:08.219574 | exit 0, 0 warnings/0 errors | f3c2fd4c0bdedbfaea2a4972862741739e3af390a6aff787ed39002b9414007d |
| pristine-red | 17:22:08.219574-17:22:11.740539 | 34 passed, 60 failed, 0 skipped | 36bc12bab95cfd4c6915b1996022878eecb616395755c7a10c3362155c2e2de2 |
| repaired-build | 17:22:57.144731-17:23:09.037235 | exit 0, 0 warnings/0 errors | e43619f54554d9bdfef8165c4f8656928990967c8325218962cfd1951b6d9009 |
| frozen-green | 17:23:09.037235-17:23:11.890576 | 94 passed, 0 failed, 0 skipped | 2f401dfb2b8cd3231001cb84ba4dab8357af3870e13ec7b18a8d37547d7ab420 |
| selected-units | 17:24:27.053846-17:24:42.327539 | 5323 passed, 0 failed, 0 skipped | e7b6a754a522145b201a72b26a751cece37e9a13892cff95ca28f95f6da5e65d |
| local-integration | 17:24:42.342448-17:24:47.179072 | 11 passed, 0 failed, 0 skipped | 41e61ad1fd3f93fbe112203ed5362914d234a939bd648e28443ff5c26493a037 |

Total: **5334 distinct selected passes**, NOT a full-suite pass. The standalone 94 cases
are included in 5323 unit passes, not added again. The 11 local integration cases are
7 ApprovalGitOperationContractTests, 2 AgentCommandApprovalSuspensionFactoryTests and
2 DeveloperSessionCheckpointWiringTests; they are not live SQL integration acceptance.

Sorted newline-joined UTF8 displayed-name SHA256:
- 5323 units: b6115ea5d203d6381536fe823e425216b08e673b1a669562b8115981bea26524
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

The selected unit filter extends round 724's 52 clauses only with this new class. It
retains all predecessor selections; DurableCommandExecutor remains ReceiptStructure-only,
not the full class. Exact filter SHA256:
e6e146273baaaaae09aea5f82bb3febae477c15d35574faa2fa3b66a7416ebc6.

<!-- exact-unit-filter-start -->

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.)
```

<!-- exact-unit-filter-end -->

Exact local integration filter:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.)
```

Cached direct/transitive NuGet audit: 17:24:47.179072-17:24:50.163108 UTC, exit 0,
23 projects, zero reported vulnerabilities/problem logs and empty stderr. All 23 asset
hashes matched the inherited baseline and stayed unchanged. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory feed freshness remains **UNATTESTED**. Command: dotnet list CodingAgent.slnx
package --vulnerable --include-transitive --format json --no-restore. NuGetAudit=true/all/low,
warnings-as-errors, SDK identity and restore boundary are unchanged.

<!-- gate-evidence-start -->
Nine unchanged Gates passed, all exit 0 with empty stderr. Text hygiene validated 1671
files. Commands use Python -B -W error -X utf8 tools/ci/<Gate> .; release-production
instead receives .github/workflows/release-image.yml. No Gate implementation, configuration,
NuGet setting or fail-closed rule is weakened. git diff --check also passed.

| Gate | UTC interval | Output SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 17:27:22.004518-17:27:22.768650 | 9f5d61f80e147feedbcf7161f458d9871413ef9c1e7a0a8215db25a43a13aee9 |
| validate_dotnet_sdk_identity.py | 17:27:22.768650-17:27:22.839130 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 17:27:22.839130-17:27:23.373508 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 17:27:23.373508-17:27:23.453620 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 17:27:23.453620-17:27:23.522611 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 17:27:23.522611-17:27:23.929421 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 17:27:23.929421-17:27:24.059571 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 17:27:24.059571-17:27:24.204468 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 17:27:24.204468-17:27:24.269253 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |
<!-- gate-evidence-end -->

## Publication and unresolved acceptance

Parent 724 was nonforce-pushed as c20e383a5cf88ca803059fc312b0b1485b9d3300. Its production-ci
run 35126828825 completed/failure: nine jobs, three failed, six skipped, zero steps. The
sampled annotation had billing/payment/spending markers; exact account condition remains
UNATTESTED. That terminal run and older terminal runs are not polled again. These parent
facts are not this patch's CI acceptance. After publication only the new SHA may be
inspected with at most four bounded API requests, without credential logging/storage.

The official Task.WhenAll API and dotnet/runtime Task.cs GitHub open/find attempts in
this turn returned no inspectable content. External source review is **UNATTESTED**.
Candidate locations only (not inspected dependency evidence):
- https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.task.whenall?view=net-10.0
- https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/Threading/Tasks/Task.cs

Actual inspected local references are LlmOperationContracts.cs (ReviewerPatchIdentity,
Reviewer and NormalizeBusinessId), AgentPromptMemoryGate.cs and the existing reviewer
identity tests. They are unchanged. No external clone, download, install or dependency
update occurred. Historical full-suite/TLS, operator-disposal/catalog-freshness, unadopted
lease/worker work, fresh advisory attestation, remaining ownership/resource boundaries,
rotation/live KMS, recovery and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance
remain unresolved. This selected local result does not establish production acceptance.

User/CRM files and protected untracked work remain untouched. No archive scan or cleanup
is retried; previous denials remain in force. The decimal 10,000,000,000-byte threshold
is not attested satisfied and inherited size is stale. Existing checkout is retained, so
GitHub-only retention remains incomplete. No new task, subagent, backup or scattered
version copy is created. Only the repair, frozen test and related documentation are
publication candidates. Full goal remains ACTIVE.

## Successor: target path lookup memory and count admission

Round 726 addresses a separate pre-dispatch resource boundary in
[reviewer-target-path-memory.md](reviewer-target-path-memory.md): avoid whole-path
normalization copies before optional prompt admission and enforce the existing
MaxTargetFilesPerStep policy at direct ReviewAsync entry. Its frozen 98-case fixture
retains 34 pristine failures and 64 controls; the repair passes all 98. The expanded
selection passes 5421 units and 11 local integration tests, not the full suite. This
round preserves the captured work-item identity, prevalidated panel, task settlement,
result isolation and Replay tuple above. Full goal remains ACTIVE; no live production
acceptance is inferred. See the successor for exact evidence and remaining limits.
