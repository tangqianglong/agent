# Reviewer issue merge memory

## Status and reproduced gap

Round 727, 2026-09-16 UTC. Baseline: 03ea30d4199ef66ebd4643d82d5fabc013b4f779.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

ReviewerAgent merged its private completed-result snapshots using GroupBy. Each issue
first allocated an anonymous key containing a fully slash-replaced/invariant-uppercase
path and fully trimmed/invariant-uppercase problem. Grouping retained every duplicate
issue in element buffers before selecting one highest-severity occurrence per group.
A response passing strict parsing and existing payload-character limits could therefore
still incur substantial additional key materialization after the client completed.

The public ReviewAsync fixture prepares each resource-case response by JSON serialization,
SemanticKernelJsonClient.DeserializeJsonResponse<ReviewResult>, and canonical serialization.
It asserts both wire and canonical character counts are within the unchanged 2,000,000
limits before measurement. These assertions pass in the retained pristine RED. This
proves parser/size compatibility of the fixtures, not live provider execution, journal
persistence, model token admission or acceptance by every transport/deployment policy.

At fan-out one/four, ASCII/non-ASCII path/problem/both cases containing 131,072-character
fields allocated 571,344-4,254,864 bytes per pristine invocation. Responses with 8192
same-key issues per specialist allocated 2,799,608 bytes at fan-out one and 11,069,832
at fan-out four. Duplicate responses stay within both existing character limits; no
oversized raw response, malformed JSON, reflection or mutation race is needed.

## Repair and exact compatibility boundary

ReviewerAgent now delegates only issue grouping/winner selection to ReviewerIssueMerger.
The helper consumes the already-owned snapshots, not the client-owned result objects.
Dictionary keys retain original immutable path/problem references plus Line and Category.
Fixed 64-character stack buffers perform slash replacement and invariant uppercase a
chunk at a time. Problem whitespace is trimmed as a span, without a full trimmed copy.
Valid UTF-16 surrogate pairs are never split across chunks. Equality compares resulting
uppercase spans ordinally; hashing uses those same spans, lengths and scalar key fields.

This deliberately preserves legacy ToUpperInvariant + ordinal equality, rather than
substituting the different OrdinalIgnoreCase key policy used by target-path lookup.
Path whitespace is not trimmed; problem slashes are not replaced. No path canonicalization,
Unicode normalization, new response-size/count cap, field truncation or issue dropping
beyond the existing de-duplication rule is introduced. The lookup hash is process-local
and is neither serialized nor used as a durable/canonical identity. Runtime casing and
hashing internals have not been inspected; allocation assertions are local measurements.

The dictionary maps each distinct key to a position in a separate first-group-order
winner list. A strictly higher severity replaces that position's winner; equal severity
keeps the first occurrence, including its original path, problem and suggestion. The
same final stable severity-descending/path-OrdinalIgnoreCase/nullable-line sorting is
then applied to the list. The algorithm does not rely on dictionary enumeration order.
It removes full normalized-key copies, anonymous key objects and GroupBy duplicate-element
buffers; it does not assume a particular LINQ implementation sorts every group eagerly.

Null issue/path/problem rejection is retained, including the existing NullReferenceException
behavior checked by inherited ownership tests. Explicit path/problem Length reads keep
AsSpan from turning null into an empty accepted key. Other malformed-result behavior,
null-Issues compatibility, negative specialist verdicts and blocking-severity decisions
are unchanged. The helper never writes producer-owned DTOs or normalizes output fields.

Owned issue snapshots still occupy memory proportional to total returned issues; the
new dictionary/winner list and final sorting require metadata proportional to distinct
keys. Caller-owned strings, raw/canonical parser allocations, summaries, CPU hashing and
traversal work, concurrent invocations and whole-process RSS are separate boundaries.
There is no universal constant-memory or prompt-character-proportional result bound,
no claim that arbitrary collaborator DTOs are already response-size admitted, and no
live load/soak test or denial-of-service demonstration in this round.

Round 724 result isolation, round 725 captured identity/prevalidated panel/aggregate
settlement, and round 726 target-count/path admission are unchanged. Prompt schemas,
roles/order, purpose, canonical factories and Replay remain unchanged:
**openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec**.

## Frozen reproduction and local validation

Frozen fixture: tests/CodingAgent.UnitTests/ReviewerIssueMergeMemoryTests.cs.
242 LF newline-terminated lines, 198 distinct cases, SHA256:
631b855efa7efa572b70358e73bf8a83cab76fa011a6b1c4ffb9223aeaca9974.
No test edits after retained pristine RED. Production changes are only the delegation
in ReviewerAgent.cs and the new ReviewerIssueMerger.cs. Both pristine and repaired
solutions built with zero warnings/errors using the same frozen fixture.

Pristine: 14 allocation failures (12 large-key and two duplicate-heavy cases), 184
controls passed. Controls: 176 differential path/problem keys (44 pairs, both fields,
fan-out one/four) and eight grouping/winner/stable-order cases. The differential oracle
is the exact legacy GroupBy/Replace/Trim/ToUpperInvariant/winner/final-order pipeline.
Cases include empty strings, slash policy, whitespace including Unicode whitespace,
repeated separators/dot segments, composed/decomposed text, sharp-s/ss, dotless-I,
long-s, unpaired surrogates and supplementary Deseret casing at positions
62/63/64/65/126/127/128/129. Group controls preserve nullable/zero/different lines,
categories, first-highest-severity ties and original first-group order for final sort ties.

Repaired: all 198 pass. Same sorted newline-joined UTF8 displayed-name SHA256 in RED/GREEN:
0c4454d2faa7e2cc9ab0e6adc2feeccf41116887dc10457c95b591e4911fd256.
The public allocation probe prepares parsed input outside measurement, warms the same
synchronous Reviewer path, and uses GC.GetAllocatedBytesForCurrentThread. Task completion
is asserted on the measured thread; only the synchronous fake client/gate path is
measured, not background tasks or process-wide allocations. Frozen large-key ceiling:
196,608 bytes per invocation.
Duplicate ceiling: 900,000 * fanOut + 150,000 bytes (1,050,000 / 3,750,000 for one/four).
All pass, without changing assertions or ceilings. Successful console output did not
export per-case GREEN allocation values; no exact GREEN range or RSS value is invented.

All intervals below are 2026-09-16 UTC. Output hashes concatenate stdout then stderr.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 18:00:19.105747-18:00:46.471950 | exit 0; 0 warnings/errors | 864e29594da0086a68d5ff281e56184e515e5381ed5271c1e5dad1d520d91e66 |
| pristine-red | 18:00:46.472389-18:00:50.571385 | 14 failed; 184 passed | f9204e8c567e83ee32e56e3a9fa71b372634d76b1d17f516afb363e1564518a1 |
| repaired-build | 18:01:58.086000-18:02:09.257081 | exit 0; 0 warnings/errors | 6b26b265cb3e2d75eec8c4a534cac8a40e24a1fd0ca43535a296f203fd12a26e |
| frozen-green | 18:02:09.257081-18:02:12.861610 | 198 passed | 7e556ad613b2d525081f5a4615e2a9e078ecb3c0f21290db4e1857902d6c8d39 |
| selected-units | 18:03:21.088145-18:03:36.559283 | 5619 passed | 665ef4a9f18cb3bd4d5af1d9cc07be3ebbb87bfa6dc34aaf7abdcd9eddd413fd |
| local-integration | 18:03:36.580221-18:03:41.557610 | 11 passed | 15513188ae93db6a196dbaea5cd0fc1ad452eaf9fcb2812da6d407dd2cbd7aef |

Expanded regression: 55 clauses, exactly the inherited 54 plus the frozen
ReviewerIssueMergeMemoryTests class. 5619 selected units and 11 local integrations
passed, zero failures/skips: **5630 selected passes**, not the full suite. The standalone
198-case GREEN is included, not added again. DurableCommandExecutor remains
ReceiptStructure_-only, not the full class; local integration is 7+2+2 contract cases,
not live SQL. Existing Reviewer ownership, malformed-result, dispatch, memory-gate,
identity, prompt and target-lookup contracts remain in the inherited selection.
Unit displayed-name SHA256:
1beb1cfd081bde50a50073bf9312dd3d53a3af124dbe5e0fa1fb87903324ab1e.
Local integration displayed-name SHA256:
1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.

Build: dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false.
Tests: dotnet test <project> --no-build --no-restore -c Release --filter <selection>
--logger "console;verbosity=normal". Existing dotnet-10.0.400-round380 SDK and inherited
output/temp/cache roots only; no TRX/raw-log archive, restore or tool installation.
Exact unit filter UTF8 SHA256: 8229ffff60d0587f53cb61238c222835bf677e1ca194c26b8dbbcff295f7dd85.

<!-- exact-unit-filter-start -->

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.)
```

<!-- exact-unit-filter-end -->

Exact local integration filter:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.)
```

Cached direct/transitive NuGet audit: 18:03:41.557610-18:03:44.347486 UTC, exit 0,
23 projects, zero reported vulnerabilities/problem logs and empty stderr. All 23 asset
hashes matched the inherited baseline and stayed unchanged. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Command: dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format
json --no-restore. NuGetAudit=true/all/low, warnings-as-errors, SDK identity and restore
boundary remain unchanged. Advisory feed freshness remains **UNATTESTED**; cached
zero findings do not establish fresh supply-chain acceptance.

<!-- gate-evidence-start -->
Nine unchanged Gates passed, all exit 0 with empty stderr. Text hygiene validated 1677
files. Commands use Python -B -W error -X utf8 tools/ci/<Gate> .; release-production
instead receives .github/workflows/release-image.yml. No Gate implementation,
configuration, NuGet setting or fail-closed rule is weakened.

| Gate | UTC interval | Output SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 18:06:26.150353-18:06:26.911052 | e2242c1ff6888d8678525b8c44fd9ef80e59c05566fde718e82f11d56e4cad84 |
| validate_dotnet_sdk_identity.py | 18:06:26.911052-18:06:26.990104 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 18:06:26.990104-18:06:27.510406 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 18:06:27.510406-18:06:27.575426 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 18:06:27.575426-18:06:27.640210 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 18:06:27.640210-18:06:28.045018 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 18:06:28.045018-18:06:28.170538 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 18:06:28.170538-18:06:28.331221 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 18:06:28.331221-18:06:28.383857 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

All 54 inherited protected hashes matched before publication, including the unchanged
round-726 target-path helper/fixture and three protected untracked files. These are
checks of the retained manifest, not an archive scan or live-production attestation.
<!-- gate-evidence-end -->

## Publication and unresolved acceptance

Parent 726 was nonforce-pushed as 03ea30d4199ef66ebd4643d82d5fabc013b4f779. Its
production-ci run 35130801660 completed/failure: nine jobs, three failed, six skipped,
zero steps. The sampled annotation had billing/payment/spending markers; exact account
condition remains UNATTESTED. That terminal run and older terminal runs are not polled
again. These parent observations do not attest the current patch's CI. After publication
only the new SHA may be inspected with at most four bounded API requests, without
credential logging/storage. Scope: the repair, new helper, frozen test and two related
documents; no protected untracked work is included.

Official MemoryExtensions.ToUpperInvariant search and source.dot.net source open returned
no inspectable content. External review is **UNATTESTED**. Candidate locations only,
not inspected dependency evidence:
- https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.toupperinvariant?view=net-10.0
- https://source.dot.net/System.Private.CoreLib/src/runtime/src/libraries/System.Private.CoreLib/src/System/MemoryExtensions.Globalization.cs.html

Actual inspected local references: ReviewerAgent merge/capture, ReviewerResultOwnershipTests,
ReviewerAgentTests, SemanticKernelJsonClient strict parsing, DurableLlmPayloadLimits,
CanonicalJsonV1 serialization and unchanged target-path lookup. No wire parser, canonical
serializer, Replay tuple, package or public DTO changed. No external clone, download or
installation occurred. Historical full-suite/TLS, operator-disposal/catalog-freshness,
unadopted lease/worker work, fresh advisory attestation, remaining resource/ownership
boundaries, rotation/live KMS, recovery and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/
GHCR acceptance remain unresolved. Selected local evidence is not production acceptance.

User/CRM files and protected untracked work remain untouched. No archive scan or cleanup
is retried; prior denials remain in force. The decimal 10,000,000,000-byte threshold is
not attested satisfied and inherited size is stale. Existing checkout remains, so
GitHub-only retention is incomplete. No new task, subagent, backup, scattered version
copy or archive/tool root is created. Full goal remains ACTIVE.
