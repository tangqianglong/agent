# Ordinary-agent JSON prompt materialization bounds

## Status and reproduced gap

Round 723, 2026-09-16 UTC. Baseline: 8f010f8b8a7e0b71c92d7099f1a97e9bc7becb5b.
Branch: codex/sql-fixture-cleanup-reliability. Goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.

Five ordinary-agent JSON sections still materialized complete serialized strings before
whole-prompt rejection: Reviewer's other-work-item projection and patch, legacy Developer's
previous review, and PatchJudge's previous review and candidate projection. Reviewer also
materialized its patch for canonical hashing before testing whether its prompt could fit.
Real public entry points reproduce this using pre-owned input, not a malicious serializer,
custom callback or claimed authorization bypass. Forty large-field probes cover 20
section/field pairs with ASCII and CJK values of 4,194,304 characters. Ten aggregate probes
cover all five sections with 4096 references to a pre-owned 1024-character string or issue.
All 50 failed the unchanged 524,288-byte incremental managed allocation ceiling on pristine
722 code; sampled values include 8,405,872, 100,693,408 and 159,419,864 bytes.

## Repair and preserved contracts

AgentPromptJsonSerializer writes default JSON directly into the prompt through an 8192-byte
fixed IBufferWriter scratch page. Its string converter emits 256-UTF16-character segments,
bounding both escaping scratch and writer overreservation instead of merely bounding the
last output copy. The design follows the already-inspected local
DeveloperActionPayloadSerializer; that serializer is not modified. No complete JSON byte
array, JSON string or general JsonElement is materialized by this new helper.

Each Advance checks the complete page against the remaining captured budget before copying.
Default escaping is retained, including non-ASCII escaping. An ASCII check fails closed if
that contract changes; byte counts then equal serialized UTF16 code units. A fixed character
scratch span copies accepted pages into the builder. A requested page larger than the fixed
scratch fails rather than growing from sizeHint. Fixed DTO/projection property names are the
supported production call-site scope, not arbitrary dictionaries, custom property names,
converters or extension data. This is not a new general-purpose JSON serialization API.

The newline is reserved before serialization when the old call site used AppendLine.
PatchJudge's final candidate JSON retains its absence of a trailing newline. Earlier pages
may already be present when a later page fails, but the exception aborts the invocation and
that incomplete prompt is never dispatched. Required data is not omitted or truncated into
success; there is no new fallback acceptance. Overflow remains InvalidOperationException
with a bounded role/cap diagnostic, but exact error text and multi-error precedence may
change because rejection occurs earlier.

Reviewer now builds and validates its bounded prompt before calling the unchanged
ReviewerPatchIdentity method. Under-budget calls still validate matching work-item IDs
before any model dispatch and retain the exact same canonical identity algorithm. No
canonical/identity implementation, receipt, schema, package or Replay changes are made.
Accepted static-input JSON bytes and operation identities, null elements, malformed UTF16,
surrogate pairs crossing segment boundaries, escaped character/newline exact caps,
non-finite score rejection, candidate-input checks, admission failure/cancellation,
model failure, reservation disposal and Reviewer fan-out/weight have retained controls.
Captured options cannot be replaced by a mutation during prompt-memory admission.

The final Build gate, 721 optional-file checks, 722 mandatory-text checks, independent
legacy file-section budget and 705 Judge/Reviewer Failed escalation remain. Planner has no
changed call site. Developer's separate tool-loop implementation is not modified.
Replay tuple stays:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

### Limits not solved

Already-owned input, graph/list snapshots, candidate projection arrays, preliminary scans,
operation-ID list processing, concurrent mutation, native memory, allocator retention and
process-wide concurrency are separate boundaries. Accepted Reviewer patches still use the
existing general canonical serializer; other callers of that serializer are not changed.
This does not bound every prompt section, all serialization, whole-process RSS or input
construction. No maximum throughput or exact new allocation measurement is claimed. The
50 probes now pass the same ceiling; that is a tested rejection-path bound, not a universal
memory guarantee for an arbitrarily configured prompt cap.

## Frozen fixture and retained evidence

AgentPromptJsonMaterializationTests.cs has 359 newline-terminated lines and 181 distinct
cases. SHA256: 13bf2646e2a6b39adc56b419494f96bb388b7747e3e1a651a23b79db45ab3019.
Before the retained pristine build/RED, the fixture's Developer header was aligned to the
actual existing text, and Judge's mandatory Summary stayed nonnull while nullable list
values were exercised. No fixture edits followed the retained RED. The 50 allocation cases
failed only Assert.InRange while 131 controls already passed. All 181 now pass unchanged.
The synchronous entry path is warmed first; input ownership precedes measurement. Each
Task is asserted completed, and the second invocation uses
GC.GetAllocatedBytesForCurrentThread. Small fixture-wrapper allocations are included,
not subtracted. Inputs and work on other threads are not measured.

Controls comprise default JSON bytes/operation identity (50), whole-prompt escaped-character
and newline minus-one/exact/plus-one boundaries (45), collaborator failure/cancellation and
lease behavior (15), captured limits (10), fan-out (3), independent candidate input limit
(3), Reviewer work-item mismatch (2) and non-finite candidate scores (3).

All intervals below are UTC on 2026-09-16; hashes concatenate stdout then stderr.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 16:25:48.747143-16:26:09.943570 | exit 0, 0 warnings/errors | a04fb4d765915f80dae0ac07ef43d5ab1b785d0cefc6a2c0ea18c795deb8a869 |
| pristine-RED | 16:26:09.943570-16:26:17.351192 | 131 passed, 50 failed, 0 skipped | f948c3b95a47f0512c108fdfab00a929b40b9dca1258b8e32f0265973e538494 |
| repaired-build | 16:27:32.687594-16:27:43.297654 | exit 0, 0 warnings/errors | 408dc03c4e7a86d1c897bd7a734a9fd27c10239230690f2e2a428e33097772ed |
| frozen-GREEN | 16:27:43.297654-16:27:46.157791 | 181 passed, 0 failed, 0 skipped | 7205d6798c3a5cbf83a66990d47f179edfbd49e8e94e38901a64e1b835a76eae |

RED/GREEN sorted newline-joined UTF8 displayed-name SHA256:
114e322f0c366ad8eb3795c75107d2fc7b60eec7dc2a2a38ca21841845973a21.

The selected regression filter extends the inherited 50 clauses only by this new class.
It does not select the full DurableCommandExecutor class: ReceiptStructure_ remains the
explicit subset. Exact filter SHA256: 471b28fe5d578ba2892df1906bc290d469bfcaeea828435ed10fd19ae4103f46.

<!-- exact-unit-filter-start -->

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.)
```

<!-- exact-unit-filter-end -->

## Extended verification

The first expanded run passed 5087 and failed three existing PatchJudge culture/boundary
controls. The old assertion requires the diagnostic marker "Prompt 预算"; the first new
helper message lacked it. That historical marker was restored in production code, keeping
the same exception type, budget and bounded role/cap diagnostic. Neither the frozen new
fixture nor the existing test was edited. Final rebuild, frozen GREEN and the unchanged
51-clause expanded selection then passed. The early partial run is retained, not hidden.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| selected-units-first-attempt | 16:30:29.638283-16:30:44.889391 | 5087 passed, 3 failed, 0 skipped | 069a5c99106e408426f3e96e6549494383373dc21c542a648d45ca4a91b0570c |
| repaired-build-R2 | 16:38:13.574882-16:38:18.202768 | exit 0, 0 warnings/errors | 4ed2c3f87581c52a44fe3db6b3513b9515d849b7c4b93220d1c5796711a7c449 |
| frozen-GREEN-R2 | 16:38:18.203789-16:38:20.842867 | 181 passed, 0 failed, 0 skipped | 577b025d75f7c021a059e547d994825028456a7f9a731a9ff20e1062ccd18326 |
| selected-units-final | 16:38:20.842867-16:38:36.062821 | 5090 passed, 0 failed, 0 skipped | 5a0882e33eb87ac609fb6b0f27217533f578044555fed93e747d3d0052ea19e4 |
| local-integration | 16:38:36.078843-16:38:40.958422 | 11 passed, 0 failed, 0 skipped | 2b1a94b9ff8a762a2ec0507d219c2e3bb538046178181b8dec63ca451f5643c3 |

Final total: **5101 distinct selected passes**, NOT a full-suite pass. The 181 standalone
GREEN cases are included in the 5090 unit passes, not added again. The existing 143 required
text, 50 file materialization, 52 prompt policy, 9 prompt budget, 18 prompt memory, 42
semantic assembly, 2018 runner, 545 executor and 395 orchestrator cases remain included.
DurableCommandExecutor remains ReceiptStructure-only (214). Integration is the same local
ApprovalGitOperationContractTests (7), AgentCommandApprovalSuspensionFactoryTests (2) and
DeveloperSessionCheckpointWiringTests (2); host wiring is not live SQL acceptance.

Sorted newline-joined UTF8 displayed-name SHA256:
- 5090 selected units, both attempts: 3969319a7e82541a2546174caae7c9d2c062184ab7d0cfaf4805a53cd85fdfad
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

Cached direct/transitive NuGet audit ran 16:38:40.974182-16:38:50.334381 UTC: exit 0,
23 projects, zero reported vulnerabilities, zero problem logs and empty stderr. All 23
assets matched the inherited baseline and remained unchanged. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness remains **UNATTESTED**. NuGetAudit=true/all/low, warnings-as-errors,
SDK identity, restore boundary, existing execution environment and no-restore mode remain.
No new build output root or audit exception is introduced.

Nine unchanged repository Gates passed on 2026-09-16 UTC, all exit 0 with empty stderr.
The four repaired production sources and frozen fixture were hash-checked unchanged
before and after this run; `git diff --check` also passed. Text hygiene checked 1667 files.

| Gate | UTC interval | Output SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 16:45:01.316836-16:45:02.069927 | 8651d9dd4080e1680c02668b47c4d09c245d148ac7a05074b1a15b8cf387b36f |
| validate_dotnet_sdk_identity.py | 16:45:02.069927-16:45:02.140028 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 16:45:02.144856-16:45:02.661246 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 16:45:02.664050-16:45:02.733621 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 16:45:02.733621-16:45:02.793941 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 16:45:02.793941-16:45:03.206127 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 16:45:03.206127-16:45:03.323875 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 16:45:03.323875-16:45:03.493865 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 16:45:03.494395-16:45:03.545879 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Commands use Python `-B -W error -X utf8 tools/ci/<Gate> .`; the release-production
Gate instead receives `.github/workflows/release-image.yml`. Existing Gate code,
configuration, fail-closed contracts and the Replay tuple are unchanged.


## Publication boundaries and unresolved acceptance

Parent 722 was pushed as 8f010f8b8a7e0b71c92d7099f1a97e9bc7becb5b. Its only listed
production-ci run, 35119872006, completed/failure with nine jobs, three failures, six skipped
and zero steps. The sampled annotation included billing/payment/spending markers; exact
account condition remains UNATTESTED. That terminal run is not polled again. These are
parent facts, not this patch's CI acceptance. Only this patch's new SHA may be inspected,
using at most four bounded API requests after a nonforce push on the existing branch.

Candidate official reference pages were attempted, but this turn received no inspectable
web content. External review remains UNATTESTED; these locations are not evidence for the
repair or the installed SDK's behavior. No external checkout, download or install occurred:

- https://learn.microsoft.com/en-us/dotnet/api/system.text.json.utf8jsonwriter.writestringvaluesegment?view=net-10.0
- https://github.com/dotnet/runtime/blob/main/src/libraries/System.Text.Json/src/System/Text/Json/Writer/Utf8JsonWriter.WriteValues.StringSegment.cs

Historical full-suite/TLS, operator-disposal and catalog-freshness failures, unadopted lease
and worker work, fresh advisory-feed attestation, rotation/live KMS, fault recovery and all
live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved. Local
selected passes cannot erase those failures or establish production readiness.

User/CRM files remain untouched. No archive scan, cleanup, deletion, rawlog, TRX, copied
checkout, backup, new archive/tool root, new task or subagent is introduced. Prior denials
are not retried. The 10,000,000,000-byte cleanup threshold is not attested satisfied; the
inherited archive size is stale. The working checkout remains, so GitHub-only retention
is incomplete. The full goal remains ACTIVE, not complete or blocked.

## Successor: specialist review-result ownership

Round 724 closes a separate panel approval/diagnostic custody gap: later client callbacks
and returned DTO aliases must not rewrite a completed specialist result. See
reviewer-result-ownership.md for the frozen real-entry-point RED/GREEN evidence.
The JSON/text/file budgets, Replay tuple and admission contracts above remain unchanged.
This successor is not full-suite or live production acceptance.
