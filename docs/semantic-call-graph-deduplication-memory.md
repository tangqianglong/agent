# Semantic call-graph de-duplication without whole-key copies

Round 728; evidence date 2026-09-16 UTC (2026-09-17 Asia/Shanghai).
Parent: 82d0358d81479cb29cab67eab2939dce8a6d1db6. Previous goal turn: progress. Full goal remains ACTIVE.

Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
The scope below does not replace the original production objective.

## Reproduced gap and actual production path

ProjectSemanticContextFormatter.FormatForFiles already checks each emitted text fragment,
but its call-edge DistinctBy selector interpolated a complete caller|callee|path|line key
for every selected edge, including duplicates. Those temporary strings are independent
of the final prompt length and duplicate edges need not add any output characters.

The new resource fixture writes one owned temporary C# source, containing a namespace
identifier of 256 or 768 characters and 2,048 calls on the same source line. It invokes
the actual RoslynProjectAnalyzer.EnrichAsync: no-follow file read, source content/hash/size
admission, sensitive-content check and Roslyn extraction all run before measurement.
It asserts no Error diagnostic, exactly 2,048 extracted call edges, one legacy distinct
key, source byte/character admission and reference-count limits. This is not a hand-built
call graph. It is also not an end-to-end ProjectIndexer.BuildIndexAsync acceptance test.

The measured entry is public ReviewerAgent.ReviewAsync, with fan-out 1 or 4, the real
AgentPromptMemoryGate, admitted semantic prompt text and a fully synchronous fake JSON
client. Source creation, Roslyn extraction, legacy-oracle generation, fixture allocation
and two warmups are outside the interval. The invocation must complete synchronously;
GC.GetAllocatedBytesForCurrentThread and a thread-ID assertion delimit the measurement.
Operations, purpose, cancellation token, prompt equality and released reservation are
checked before the fixed allocation assertion. Live provider execution, token admission,
SQL journal persistence and deployment acceptance are not exercised.

The initial pristine fixture run had 136 controls pass and all four resource cases fail.
Its console excerpt truncated the useful failure details. A separate no-build diagnostic
run of only those same four unchanged cases verified that the failures were specifically
the allocation ceiling, rather than a source-admission or prerequisite failure:

| Namespace characters | Fan-out | Pristine allocated bytes | Frozen ceiling bytes |
| --- | --- | --- | --- |
| 256 | 1 | 2331416 | 524288 |
| 256 | 4 | 2344104 | 524288 |
| 768 | 1 | 6554392 | 524288 |
| 768 | 4 | 6567080 | 524288 |

After repair all four satisfy the same 524,288-byte (512 KiB) ceiling. The successful
normal console logger does not export their exact GREEN byte amounts; no exact GREEN
range or benchmark speedup is claimed and no rerun was made just to manufacture one.

## Repair and preserved behavior

Production changes are one selector replacement in ProjectSemanticContextFormatter.cs
and the new 90-line SemanticCallEdgeKey.cs. The key snapshots the existing immutable
caller/callee/path string references and formats the line once with the current culture.
It compares and hashes the virtual legacy joined text through fixed 64-character stack
chunks, instead of allocating the entire multi-field string for each candidate.

- Equality remains ordinal UTF16 equality of the old interpolated text, NOT tuple-field
  equality, case-insensitive equality, slash normalization or Unicode normalization.
- Embedded delimiter aliases remain equal, including aliases spanning fields and a
  custom negative-number sign. Null string fields retain interpolation's empty behavior.
- Chunk boundaries are based on the virtual joined text, so equal text hashes equally
  even when field boundaries differ. Splitting surrogate pairs is safe for this ordinal
  comparison because there is no casing or text normalization step.
- Hashes are process-local lookup details, never persisted, canonicalized or used for
  any durable/Replay identity. Hash equality is not treated as proof of key equality.
- DistinctBy still returns the first occurrence in source order. Where selection,
  Take(maxEdges), poison-tail laziness, display fields, inbound references and the exact
  output character boundary retain the old behavior.
- No issue/edge is newly dropped, no limit is relaxed, no parser/schema/package/config
  is changed and no additional clipping or fallback is introduced.

The retained index, selected symbol arrays/sets, normalized selection paths, distinct-key
metadata, numeric formatting and emitted prompt strings remain separate allocations.
Dictionary/HashSet state remains O(distinct selected keys), and scanning duplicates still
costs CPU proportional to their key characters. This is not a universal memory bound,
a process RSS/load/soak measurement, a collision-flood guarantee or live production acceptance.

## Frozen regression and validation

New fixture: tests/CodingAgent.UnitTests/SemanticCallGraphDeduplicationTests.cs,
256 LF newline-terminated lines, SHA256 32f9b798e634e769c855abb614d48b8868e918c317f19d379d6b8a6ff65805bd.
No fixture edits after the retained pristine RED. Its 140 cases comprise four source-derived
allocation cases, 56 cross-segment/chunk/UTF16 alias cases, 52 field/culture/null cases,
24 selection/order/exact-boundary cases and four poison-tail Take controls.
The existing Round465SemanticContextOracle is unchanged and is the output oracle.
RED/GREEN sorted displayed-name SHA256:
1f2136796317bcf0fba57216f1c86345214668e1cdeef2d1be108b90c71a23d4.

All times below are UTC on 2026-09-16. Output hashes cover stdout followed by stderr.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 18:32:21.295377-18:32:50.150597 | exit 0; 0 warnings; 0 errors | 623f8921e68ef633b6f2a0b1dd6b3f87b5eca0a2029be8078f4ed0f4a690d876 |
| pristine-red | 18:32:50.150597-18:32:55.163837 | 4 failed; 136 passed | 1273d6b9309934ec0fed06c40089aa4655c748d6e2063f2c3e30d86937d6c4d9 |
| pristine-red-diagnostic | 18:38:38.549865-18:38:42.190616 | 4 failed | 3d2701e22884ca452a2daa51b5d93c78d809c4ce2408e1d742dff894b2ea9a8b |
| repaired-build | 18:45:21.584554-18:45:44.567153 | exit 0; 0 warnings; 0 errors | 96401314a07104c237dd60e76b99c13787b4b52dc3c3055f1ac9f8f20825f12a |
| frozen-green | 18:45:44.567153-18:45:48.572215 | 140 passed | aa697ae7f6b0cd24bbf42a02ea8aea23b8c97dbfb6f4acb04bd0ebc63113fdbd |
| selected-units | 18:48:03.524585-18:48:19.372586 | 5759 passed | 2b7812214cc9dc5615868ecc03d1151825df5fd2e59b0f2b7596d7c3b4badf6f |
| local-integration | 18:48:19.384616-18:48:24.259762 | 11 passed | 861314e0be5c165d0bb89cf83c8b3340332ecde44fa046053fcd7917da5b51f4 |

Build: dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false.
Tests: dotnet test <project> --no-build --no-restore -c Release --filter <selection>
--logger "console;verbosity=normal". Existing dotnet-10.0.400-round380 SDK and inherited
explicit environment/output/temp/cache locations were reused; no new raw-log/TRX/tool root.

Expanded selection: inherited 55 clauses plus this fixture = 56 clauses. 5,759 unit tests
and 11 local integration tests passed, zero failures/skips. The 5,770 selected passes are
NOT the full suite; standalone 140 is already included and is not added again.
DurableCommandExecutor remains ReceiptStructure_-only, not the full class.
Unit displayed-name SHA256: 56cdb162ac0582a12d338f66ebcc9946778a916332339a8f088f40de33f2332c.
Unit filter SHA256: ad733a3ea67b85bf2952098ca6c254324d810dde6da0770eba85b791055d47d0.

<!-- exact-unit-filter-start -->

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.)
```

<!-- exact-unit-filter-end -->

Integration filter (7+2+2 local cases, not live SQL):
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.)
Displayed-name SHA256: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.

Cached NuGet direct/transitive audit ran 18:48:24.267374-18:48:27.643116 UTC:
exit 0, 23 projects, zero reported vulnerabilities or problem logs, empty stderr.
All 23 asset hashes matched the inherited baseline and remained unchanged.
Stdout SHA256: 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Command: dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format
json --no-restore. NuGetAudit=true/all/low, warnings-as-errors and restore boundary remain
unchanged. Fresh advisory attestation remains **UNATTESTED**.

<!-- gate-evidence-start -->
Nine unchanged Gates passed, using Python -B -W error -X utf8 and the inherited script
arguments. Text hygiene validated 1,680 files. No Gate, configuration or fail-closed
contract was edited. All 57 retained protected hashes matched before publication.

| Gate | UTC interval | Output SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 19:04:35.906935-19:04:36.666261 | b26df611efb6dc36f029de0036033edbfcbb9f9908aeeb7a39ae57549585130b |
| validate_dotnet_sdk_identity.py | 19:04:36.666261-19:04:36.735121 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 19:04:36.735121-19:04:37.270180 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 19:04:37.270180-19:04:37.334730 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 19:04:37.334730-19:04:37.398996 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 19:04:37.398996-19:04:37.806744 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 19:04:37.806744-19:04:37.932821 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 19:04:37.932821-19:04:38.095870 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 19:04:38.095870-19:04:38.153280 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |
<!-- gate-evidence-end -->

## Primary reference and acceptance boundaries

A single bounded verified-TLS, no-redirect, read-only request inspected the tagged official
.NET runtime v10.0.0 DistinctByIterator implementation after web tools returned no inspectable
text. It invokes the key selector before HashSet.Add for each enumerated candidate,
including duplicates, and yields the first admitted element. This supports the mechanism,
not an allocation guarantee for the installed servicing runtime. No external checkout,
package, installation or saved external source copy was created.
Reference: https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Linq/src/System/Linq/Distinct.cs
Observed 2026-09-16T18:32:51.578515+00:00; 8128 bytes;
SHA256 bdb2fa64a65c97eadf5ef0390ab91ac3699779b32dbd0af8f723e7ac238db251.

Other inspected local sources: RoslynProjectAnalyzer source admission and call extraction,
ProjectIndex DTOs, ReviewerAgent, ProjectSemanticContextFormatter and the existing semantic
assembly/source-budget fixtures and oracle. The immutable Replay tuple remains:
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

The parent commit's production-ci run 35133433297 is terminal completed/failure: three
failed jobs, six skipped, zero steps; a sampled annotation has billing/payment/spending
markers. Exact account condition remains UNATTESTED. That and older terminal runs are
closed and will not be repolled. Those parent observations do not attest this patch's CI;
after a scoped nonforce push, only the new SHA may receive at most four bounded API requests.

All 57 inherited protected files, including the previous Reviewer repair and its frozen
fixture and the three inherited untracked files, are retained unchanged. User/CRM files
are outside this write scope. Prior denied scopes remain binding. No archive scan/cleanup
is retried; the inherited size is stale, and the decimal 10,000,000,000-byte threshold is
not attested satisfied. The checkout remains, so GitHub-only local retention is incomplete.
No new task, subagent, checkout, backup, scattered version copy or permanent tool root.

Historical full-suite/TLS, operator-disposal/catalog-freshness, unadopted lease/worker work,
fresh advisory attestation, remaining resource/ownership boundaries, rotation/live KMS,
recovery and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved.
This scoped improvement is progress toward the unchanged goal, not production acceptance.
