# Specialist review-result ownership

## Status and reproduced approval gap

Round 724, 2026-09-16 UTC. Baseline: ce984bc0b0cb22f86a5daae226df6e6071896013.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

ReviewerAgent previously assigned ReviewerRole and normalized Issues on the mutable
ReviewResult returned by IAgentJsonClient, then retained that same DTO until the entire
expert panel finished. MergeReviews constructed a new list but returned producer-owned
ReviewIssue objects. A later expert callback could change an already-completed expert's
Approved flag, clear or downgrade its blocking issues, or rewrite its summary and audit
role. Post-return producer/caller edits could also rewrite the opposite party's issues,
and a reused client DTO could couple otherwise separate panel invocations.

The frozen fixture reproduces these failures through the public ReviewAsync entry point
using ordinary DTOs and deterministic client completion ordering. No reflection, custom
DTO getters, substituted production method or timing race is used. A synchronous first
completion is consumed before either the next client callback mutates it or the test
mutates it while another expert's task remains pending. The shared-result probes return
the same DTO and issue from two, three or four completions, with different verdicts and
issue fields at each completion. All three pristine shared-result probes incorrectly
returned Approved=true although the first completed verdict was false with a High issue.

This is an in-process collaborator ownership boundary, not proof that a model can execute
host code or that the standard production JSON client currently reuses result objects.
Strict JSON validation alone does not detach a mutable result graph retained by a client.

## Repair and preserved behavior

Immediately after each client completion, ReviewerAgent now captures a panel-owned
ReviewResult and its own Issues list and ReviewIssue objects. All six issue fields
(FilePath, Line, Severity, Category, Problem, Suggestion), Approved and Summary are copied.
Strings are immutable values. The expert role is assigned only in the private copy;
null Issues is normalized only there. No producer DTO is mutated. The merged result can
refer to these private issue objects without retaining producer-owned nodes. Independent
captures also prevent result aliasing across specialists and separate invocations.

The local OrchestrationArtifactSnapshot.CaptureReview was inspected as an ownership
analogue; it is unchanged. There is no additional await, serialization round-trip,
background task, shared snapshot cache, new dependency or modified public DTO/schema.
Capture occurs before publishing the specialist task's result to the panel. Input prompt
assembly, model purpose, durable operation identities and the MergeReviews algorithm are
unchanged, including highest-severity deduplication, stable tie ordering, normalized
path/problem grouping, summary trimming, Medium-or-higher blocking, and rejection when
any expert says no even without issues. Model-provided roles still cannot choose panel
attribution, but the model/client's original object now remains untouched.

All experts still start without waiting for earlier expert settlement. Task.WhenAll keeps
its existing result order and waits for all started experts to settle on fault or
cancellation before the prompt reservation is released. No successful partial-panel
fallback is added. Admission failure still dispatches no model and disposes no unowned
reservation. Captured fan-out and budget policy, token forwarding, reservation weight and
single disposal are retained. The frozen malformed-result controls preserve prior failure
rather than converting invalid review/issue/path/problem/summary data into approval;
they are compatibility checks with a fake client, not replacements for production JSON
response validation. The 705 Judge/Reviewer Failed escalation remains unchanged.

Replay tuple stays:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

### Limits not solved

This is not an atomic snapshot of arbitrary writes racing with the copy itself. Copying
can fail if a producer mutates a collection during capture; an in-process collaborator
that deliberately schedules simultaneous unsynchronized writes remains outside this
claim. Mutation before the completion is consumed defines the observed input, not a
previously completed verdict. Input graph ownership, Reviewer patch/prompt concurrent
mutation, other ordinary-agent outputs, general canonical materialization, malformed
response validation and cancellation cooperation remain separate boundaries. Additional
snapshot allocations are proportional to the already-returned issue graph; this repair
adds no universal review-size cap, CPU/RSS ceiling or maximum-throughput guarantee.
Returned ReviewResult remains a mutable domain DTO, not a new immutable public API.

## Frozen regression fixture

ReviewerResultOwnershipTests.cs: 397 newline-terminated lines, 139 distinct cases.
SHA256: 72213e88bfa83e2edf28f508f93b5f61ec66108102c304f7226bcab2bda224a0.
The fixture was written before the retained pristine build and RED and has not been
edited after that RED. Sorted newline-joined UTF8 displayed-name SHA256 for both RED and
GREEN: baea40b4cc73b99a9115b57b41b64c8dbfc74630bd087f6a97e38420b28ab8ef.

Pristine failures (89):
- 52 retained-callback cases: 13 mutations, fan-out 2/4, inline later callback or pending
  sibling. Covers verdict, summary, role, list clear/replacement/element/addition and all
  six ReviewIssue fields.
- 24 bidirectional issue-ownership cases: six fields, fan-out 1/4, producer-to-returned
  result and returned-result-to-producer edits.
- 8 no-writeback controls: fan-out 1/2/3/4 with normal/null producer Issues.
- 3 reused-result-and-issue cases: fan-out 2/3/4; each failed the approval assertion.
- 2 cross-invocation returned-issue aliasing cases: fan-out 1/4.

Pristine controls already passing (50):
- Severity approval thresholds (10), rejected verdict without issues (10), stable
  deduplication/highest severity/tie order (4).
- All experts start before settlement and preserve specialist result order (4).
- Fault/cancellation first/last expert, fan-out 2/4, wait for all settlement and dispose
  exactly once (8); admission fault/cancellation dispatches no client (4).
- Malformed review, issue, path, problem or summary remains failure (10).

## Execution evidence

All intervals below are UTC on 2026-09-16. Output hashes concatenate stdout then stderr.
Build: pinned existing SDK, dotnet build CodingAgent.slnx --no-restore -c Release --nologo
-m:1 /nr:false. Tests use dotnet test <project> --no-build --no-restore -c Release --filter
<selection> --logger console;verbosity=normal. Existing artifact, temporary and NuGet
cache locations and explicit execution environment are reused; no rawlog/TRX/new output
root is created. Source and fixture hashes are checked before and after the test commands.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 17:05:21.612915-17:05:48.519608 | exit 0, 0 warnings/errors | a02ee686d024620958c07938f51500bfc02593bd821d1f23265843dbc632a8fd |
| pristine-RED | 17:05:48.519608-17:05:52.178376 | 50 passed, 89 failed, 0 skipped | e88709b5fee5b11c6daf1358a98fcbfbafb5b4458cc9583134ac31ff1999b9eb |
| repaired-build | 17:06:46.662440-17:06:58.335440 | exit 0, 0 warnings/errors | f4750adafe02944f91d3cb7ce28e735fc2ec9c58c34f052e67e77e739c643935 |
| frozen-GREEN | 17:06:58.335440-17:07:01.236858 | 139 passed, 0 failed, 0 skipped | 089b95cebff6e967cfdf1e6a10b57483fb290fbd51568059a1bd358e96ab2632 |

Expanded selection and local integration both passed:

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| selected-units | 17:08:24.167058-17:08:39.915627 | 5229 passed, 0 failed, 0 skipped | f2ffc940751a239da7e387d1578f6486b69efdcc9df82d30c55982adb71a6192 |
| local-integration | 17:08:39.918871-17:08:44.955875 | 11 passed, 0 failed, 0 skipped | 90618909ad442b69eafb814c86583c0fd8cc82b4be22da8eedf504e5acc1eee1 |

Total: **5240 distinct selected passes**, NOT a full-suite pass. The standalone 139
ownership cases are included in the 5229 unit passes, not added again. All predecessor
unit selections, including ordinary prompt bounds, durable identity, orchestration and
session/executor ownership, remain selected. Integration is the same local seven
ApprovalGitOperationContractTests, two AgentCommandApprovalSuspensionFactoryTests and two
DeveloperSessionCheckpointWiringTests. Host wiring is not live SQL acceptance.
Sorted newline-joined UTF8 displayed-name SHA256:
- 5229 units: e10191028668b0206382609c9aca3daed6eae4ebfad7e24138756c8938596d4a
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

The execution helper accidentally labeled a displayed method/case histogram as
classCounts; that supplemental field is discarded. Counts, distinct displayed-name
hashes, zero failures and test exits remain the retained evidence. No test is rerun
merely to repair reporting metadata.

Cached NuGet direct/transitive audit ran 17:08:44.955875-17:08:47.495992 UTC: exit 0,
23 projects, zero reported vulnerabilities, zero problem logs, empty stderr. All 23
project assets matched the inherited baseline and stayed unchanged. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness remains **UNATTESTED**. The command retains dotnet list CodingAgent.slnx
package --vulnerable --include-transitive --format json --no-restore; NuGetAudit=true/all/low,
warnings-as-errors, SDK identity and restore boundary remain unchanged.


The selected unit filter extends the inherited 51 clauses by only this new class. It
retains all predecessor selections; DurableCommandExecutor remains ReceiptStructure-only,
not the full class. Exact filter SHA256: d686428d3e5d1adf2e41c2fa4d9fa72ad77b5ac8675cda550a97f982de3f034b.

<!-- exact-unit-filter-start -->

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.)
```

<!-- exact-unit-filter-end -->

Nine unchanged repository Gates passed, all exit 0 with empty stderr. Text hygiene
checked 1669 files. Source and frozen fixture hashes remained unchanged across the Gates,
and `git diff --check` passed.

| Gate | UTC interval | Output SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 17:11:15.493511-17:11:16.228339 | cc2293c7e93b2855cd76ab74bc438f5eff25604daef67f78d0534cc420253a8d |
| validate_dotnet_sdk_identity.py | 17:11:16.228339-17:11:16.302450 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 17:11:16.302450-17:11:16.830822 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 17:11:16.830822-17:11:16.894716 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 17:11:16.894716-17:11:16.959004 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 17:11:16.959004-17:11:17.359444 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 17:11:17.359444-17:11:17.494819 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 17:11:17.494819-17:11:17.653545 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 17:11:17.653545-17:11:17.708439 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Commands use Python `-B -W error -X utf8 tools/ci/<Gate> .`; the release-production
Gate instead receives `.github/workflows/release-image.yml`. Gate implementation and
configuration, NuGet auditing, fail-closed contracts and Replay remain unchanged.


## Publication and unresolved production acceptance

Parent 723 was nonforce-pushed as ce984bc0b0cb22f86a5daae226df6e6071896013. Its production-ci run
35124850149 completed/failure: nine jobs, three failures, six skipped, zero steps. The
sampled annotation had billing/payment/spending markers; exact account condition remains
UNATTESTED. That terminal run is not polled again. These are parent facts, not this patch's
CI acceptance. After publication only the new SHA may be inspected with at most four
bounded API requests; no old terminal workflow is repolled.

Candidate external reference searches/opens returned no inspectable web content in this
turn. External review is UNATTESTED. The following are candidate locations only, not
inspected source evidence or verification of an installed dependency:

- https://github.com/microsoft/agent-framework/blob/main/docs/decisions/0027-hosting-channels.md
- https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.task.whenall?view=net-10.0

No external checkout, download, package install or dependency update occurred. Historical
full-suite/TLS, operator-disposal/catalog-freshness, unadopted lease/worker work, fresh
advisory-feed attestation, rotation/live KMS, recovery and live GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR acceptance remain unresolved. Narrow local passes do not erase
those failures or establish production acceptance. Full goal remains ACTIVE.

User/CRM files remain untouched. No archive scan, cleanup, deletion, rawlog, TRX, copied
checkout, backup, new archive/tool root, new task or subagent is introduced. Prior denials
are not retried. The 10,000,000,000-byte cleanup threshold is not attested satisfied;
inherited archive size is stale. Existing checkout remains, so GitHub-only retention is
still incomplete. Only this repair, frozen fixture and its documentation are publication
candidates; protected untracked work is excluded.

## Successor: panel dispatch identity (round 725)

The result-ownership repair above remains in place and its fixture is unchanged. A
separate real-entry reproduction found that reading mutable WorkItem.Id during lazy
specialist dispatch could change later durable identities or fail enumeration before
already-started experts settled. See reviewer-dispatch-identity.md for the frozen
94-case fixture, pre-dispatch descriptor repair, and scope/acceptance limits. This
successor does not change the canonical identity factory or Replay tuple.
