# Project search result selection memory

Round 729, 2026-09-16 UTC. Parent: d742e49454ca5a4a89427e647106aa72ef7a26ed.

## Contract and repair

ProjectIndexer.SearchAsync previously built a ProjectSearchResult, snippet and formatted
symbol list for every indexed file before filtering positive scores and taking the
requested 1..100 results. Even a no-match scan paid these presentation allocations.
The input admission cap did not prevent allocation proportional to discarded results.

The search now scores every file using the unchanged expressions, then maintains a
result-limit-sized priority queue of positive-score candidates. Its root is the worst
retained candidate: lowest score, then lexically greatest OrdinalIgnoreCase path, then
latest source ordinal. A better late candidate displaces that root. The final retained
set is sorted by the original score/path order plus explicit encounter ordinal before
the original snippet and symbol-display pipeline runs. Equal-score, case-equivalent
paths retain their original encounter order rather than depending on heap tie stability.

No file is skipped during scoring just because the queue is full. Null/malformed tail
data still fails rather than publishing a partial successful result. Query/limit
admission, empty-query behavior, grouping, scoring arithmetic, occurrence cap, path
comparison, snippet window, formatted-symbol ordinal deduplication and 12-symbol cap
are unchanged. Existing pre-grouping, group-key, per-file and pre-return cancellation
checks remain, with an additional check before each final presentation. Cancellation
remains cooperative; this is not a deadline, force-stop or concurrency guarantee.

Only candidate retention and discarded-result presentation are addressed. The owned
index, per-file scoring allocations, symbol/reference grouping, selected-symbol
sorting/formatting, result text and CPU remain separate costs. This does not claim
constant total search allocation, bounded RSS, global tenant memory, collision-flood
resistance, safe concurrent mutation of a caller-owned index, or live load acceptance.

## Frozen public-boundary evidence

The 90 new tests call public SearchAsync and compare directly against a retained copy
of the parent search/scoring pipeline, without calling optimized helpers. The oracle
changes only its containing type and entry-point static/access qualifiers.

- Six allocation cases build real directories of 512 or 2,048 Markdown files using
  BuildIndexAsync, including no-follow reads, content sensitivity checks, hashing and
  size/aggregate admission. Files are non-sensitive and untruncated; all expected files
  are present. This exercises real text indexing, not C# Roslyn extraction or LLM dispatch.
- Index construction, oracle output and two warmups occur before allocation measurement.
  Public search must complete synchronously and remain on the same managed thread.
  Successful detailed console output exports current-thread allocated bytes.
- 72 deterministic differential cases cover mixed text/symbol/reference scores, Unicode,
  null Kind interpolation, unpaired UTF16, negative line formatting, duplicate display
  strings, three cultures and result limits 1/7/100.
- Four stable-tie controls, three late-winner/symbol-cap controls, four malformed-tail
  controls and one pre-cancelled poison-index control complete the fixture.

An initial RED passed 84 controls and failed only six allocation ceilings. Before any
production edit, result comparison was strengthened from JSON serialization to direct
field/list equality to preserve unpaired UTF16 exactly. No scenario, ceiling, expected
error or oracle changed. The final fixture was rerun on pristine production code:
84 passed / 6 allocation failures. That exact final fixture then passed all 90 after
the repair. No fixture changes followed the final RED.

Final fixture SHA256: 2169b6cdfde957b7dba32cdeabb6d6dd43149db22f406141ec43f407a006d0ff.
Oracle SHA256: 9d3c14ceab8d3a0de6b1138bbdda18e7b067f638ee398eec09c4f0df5b1b8611.
Final RED/GREEN displayed-name SHA256: 739fbc89c08d3e14d7abb7bd1641fac8214bf4f70601612cb0ddfdb940a6e003.

| Files | Limit | Matches | Pristine bytes | Repaired bytes | Frozen ceiling |
| --- | --- | --- | --- | --- | --- |
| 512 | 1 | true | 1347632 | 209536 | 524288 |
| 512 | 100 | true | 1348424 | 440392 | 524288 |
| 2048 | 1 | true | 5384240 | 823936 | 2097152 |
| 2048 | 100 | true | 5385032 | 1054792 | 2097152 |
| 512 | 1 | false | 1410968 | 284568 | 524288 |
| 2048 | 100 | false | 5638040 | 1135608 | 2097152 |

Ceilings apply only to these six complete measured searches (512 KiB or 2 MiB).
They do not bound setup/build-index allocation or promise a per-file production quota.

Owned fixtures create one unique direct child under the inherited TEMP root. Every
created file path is retained explicitly and checked before deletion; the fixture
removes only these files and its own directory nonrecursively. No archive walk,
recursive cleanup, version copy, external checkout or permanent tool root is created.

## Validation

<!-- validation-evidence-start -->
Scoped conclusion: **repository/local contract passed; live production acceptance pending**.
Overall conclusion: **repository/local contract NOT passed; live production acceptance pending**.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| initial-pristine-build | 19:23:47.288688-19:24:16.137328 | exit 0; 0 warnings; 0 errors | a9c95f54bef75a6a7aa1c9b67995fe9a84691206ca60e53062eb8dc3f91a0eea |
| initial-pristine-red | 19:24:16.137328-19:24:23.634146 | 84 passed; 6 failed | 9a8cefbeb9ed2bcf2f2d117f30fac6ca7c7d7601b90c15c49d52c93cec59900f |
| frozen-pristine-build | 19:25:40.135449-19:25:44.544459 | exit 0; 0 warnings; 0 errors | f5aa98742ec45aa5bccff08dd032bb8f6e31cb514475a3c756af386a503e3a11 |
| frozen-pristine-red | 19:25:44.544459-19:25:50.409293 | 84 passed; 6 failed | 4ee583097a68478c9ab3881e47c5826afc86f1b62aa860e6c0dbefaa69d44b7d |
| repaired-build | 19:27:26.996539-19:27:36.666272 | exit 0; 0 warnings; 0 errors | 7450b5545989d9363df2fc0ea8aa6c31978f904b2cda28d3c89d96528fd3ab93 |
| frozen-green | 19:27:36.666272-19:27:42.572169 | 90 passed | bee3f725dd7659168f9663aa132ed9a74bb79d09f6d183ad4451070648d4b668 |
| selected-units | 19:28:54.327498-19:29:12.039477 | 6109 passed | a087794206b011e5ec211f09cad3bdf842f0dd506f91c331d1c088bc62f8e7f0 |
| local-integration | 19:29:12.048774-19:29:16.929384 | 11 passed | c79888e0ea43996671884becdc60ba4dc19f7d673eae4745376b1cbaa0d8d3dd |

6,109 selected unit tests and 11 local integration tests passed (6,120 selected passes;
not the full suite). Zero failures or skips. The standalone 90 tests are included in
the selected union, not additional passes. Unit displayed-name SHA256:
d78701949db12f9173fccb42f1467b8c34da552659862918f849c7d6052aadc9.
Integration displayed-name SHA256:
1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.
All output hashes concatenate stdout then stderr except audit (stdout only).

Cached NuGet direct/transitive audit ran 19:29:16.929384-19:29:20.085964 UTC:
exit 0, 23 projects, zero reported vulnerabilities/problem logs, empty stderr.
All 23 assets matched the inherited baseline and remained unchanged.
Stdout SHA256: 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Command: dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format
json --no-restore. NuGetAudit=true/all/low, warnings-as-errors and the restore boundary
remain unchanged. Fresh advisory attestation remains **UNATTESTED**.

Nine unchanged Gates passed with Python -B -W error -X utf8 and inherited script arguments.
Text hygiene validated 1,683 files. No Gate, dependency lock, workflow, configuration or
fail-closed contract was changed.

| Gate | UTC interval | Output SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 19:31:08.404629-19:31:09.173037 | 14709372d16a44009fd5b7cba727614782f2cf03b85f0661ca8571bb900cde4e |
| validate_dotnet_sdk_identity.py | 19:31:09.173037-19:31:09.242641 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 19:31:09.242641-19:31:09.763011 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 19:31:09.763011-19:31:09.825713 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 19:31:09.825713-19:31:09.891635 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 19:31:09.891635-19:31:10.297041 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 19:31:10.297041-19:31:10.423487 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 19:31:10.423487-19:31:10.580515 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 19:31:10.580515-19:31:10.634238 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |
<!-- validation-evidence-end -->

Build: dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false.
Tests: dotnet test <project> --no-build --no-restore -c Release --filter <selection>
--logger "console;verbosity=normal" (detailed for final standalone GREEN only).
The existing dotnet-10.0.400-round380 SDK and inherited environment/output/cache/TEMP
roots are reused; no raw logs, TRX files or new output roots are created.

<!-- exact-unit-filter-start -->
```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.)
```
<!-- exact-unit-filter-end -->

Unit filter SHA256: 5e3984fe3bcca9ab866bc3c865fedc4255c5049d16800c5920d529c9d16b6b83.
The 56 inherited clauses plus four related fixture clauses make 60 selected clauses.
DurableCommandExecutor remains ReceiptStructure_-only, not its entire class.

Integration filter (7+2+2 local cases; not live SQL):
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.)

## Primary reference and acceptance boundaries

After web tools returned no inspectable text, one bounded verified-TLS, no-redirect
read inspected the official tagged .NET runtime v10.0.0 PriorityQueue implementation.
EnqueueDequeue compares a new priority against the root with the supplied comparer;
heap maintenance selects the minimum-priority child. The explicit ordinal in this
repair makes retained ties deterministic. This is a tagged mechanism reference, not
an independent inspection of the installed servicing runtime or an allocation guarantee.
No external source copy, package or installation was retained.
Reference: https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Collections/src/System/Collections/Generic/PriorityQueue.cs
Observed 2026-09-16T19:21:24.751479+00:00; 42,588 bytes;
SHA256 44ed13f039a1e513a30a79d71bd63b031ff211412e7cde4f2417473823af84e3.

The immutable Replay tuple remains:
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

All 61 inherited protected hashes matched after the code repair. User/CRM files and
three inherited untracked files are unchanged and outside publication scope. All
previous denied scopes remain binding. The archive scan/cleanup denial is not retried;
its inherited size is stale, and compliance with the 10,000,000,000-byte threshold is
UNATTESTED. The checkout remains; GitHub-only local retention is not yet satisfied.

The parent production-ci run 35138556615 is terminal completed/failure with three
failed jobs, six skipped and zero steps. Its sampled annotation contains billing,
payment and spending markers; the exact account condition remains UNATTESTED. It and
older terminal runs are closed and must not be repolled. This is not evidence for the
new commit: after nonforce publication only its new SHA may receive up to four bounded
API requests. No documentation-only follow-up commit is needed for that observation.

Historical full-suite/TLS, operator-disposal/catalog-freshness, unadopted lease/worker
work, fresh advisory attestation, remaining resource/ownership boundaries, rotation/live
KMS, recovery and actual GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain
unresolved. This round is scoped progress toward the unchanged goal, not an overall
repository contract pass or production acceptance.
