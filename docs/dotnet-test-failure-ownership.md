# Immutable first-failure evidence for multi-project tests

Round756; local validation date 2026-09-17 UTC. Baseline commit: `a2fb692bd071042dab7072d64d706a98b89c623e`.

## Reproduced production defect

DotnetTool.TestAsync admits each discovered project's CommandResult, parses its bounded
console test counts, and aggregates the observations. The accumulator previously retained
the backend-owned mutable CommandResult object for its first non-success. Status and exit
code were read again only after later projects had run. A backend reusing that object, or
mutating a previously returned object during a later dispatch, could erase the admitted
failure. The aggregate could report Succeeded/exit0 while still containing a failed-test
count. A first TimedOut with a missing exit could also be rewritten, even when the next
project's duration addition overflowed and aggregation had explicitly rejected further work.

The frozen fixture demonstrates this through public direct and durable DotnetTool.TestAsync
entry points. It uses three real, small discovery project files and recording dispatchers;
no shell process, real test project build, SQL journal, remote service or live worker is
launched by the fixture. The later dispatcher deliberately overwrites or reuses the earlier
result after it has been admitted. This is a deterministic ownership defect, not a claim
that the standard backend is currently mutating results, nor a remote unauthenticated exploit.
The mutable CommandResult API has no ownership-transfer or immutability guarantee.

## Narrow repair and preserved behavior

Store only the first admitted failure's two scalar values in a nullable value tuple:
CommandExecutionStatus and nullable exit code. Do not retain its CommandResult reference.
The accumulator already copies bounded output and numeric observations synchronously;
those paths and their existing checked arithmetic are unchanged. A later result can no
longer rewrite the first failure status or turn a missing exit into zero.

Preserve first-failure precedence across Failed, TimedOut, Cancelled, Rejected and Skipped
process statuses and successes rejected by the existing count/exit consistency policy.
Ordinary failures still permit subsequent projects to execute once. Overflow still stops
later dispatch, preserves the first failure when present, nulls all aggregate counters,
and retains only the accepted-prefix duration. No exception or cancellation is converted
into an aggregate result. Healthy projects and the existing all-skipped discovery policy
remain unchanged. No parser, public API, dependency, configuration, task, command handler
version, durable operation/action key, retry policy or dispatch ordering is changed.

The snapshot is not an atomic transaction against unsynchronized concurrent mutation of
individual CommandResult properties during admission. The demonstrated boundary is mutation
or reuse during later dispatch, after admission. Console summaries remain unauthenticated
observations; this repair does not replace them with TRX attestation or prove executed tests
were honest. It does not change configured/single-project return ownership.

Replay is unchanged:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

## Frozen behavioral coverage

Forty cases, all compiled before the original-source behavioral RED:

- 24 mutation/reuse cases: direct/durable x fresh/reused later results x six first-result
  kinds (five non-success statuses plus a contradictory Succeeded/failed-tests result).
- Four healthy controls with fresh/reused backend results.
- Four stable precedence controls, including a first failure in project0 or project1 and
  preservation of a genuinely missing exit code.
- Four overflow cases: mutation cannot resurrect the first timeout, and project2 is never
  dispatched after project1 overflows duration accumulation.
- Four later-dispatch exception/cancellation controls asserting the same exception object.

Assertions also cover copied diagnostics, counts, accepted duration, final aggregate
independence, exact project commands and ordering, distinct durable action keys, workspace
binding, Never replay class, dotnet-tool-command/v3, and no shell calls on the durable route.
The fixture reuses the existing test-temp parent. Cleanup resolves and checks its generated
leaf and removes only its three known files plus the empty leaf; it performs no recursive
cleanup or user-directory traversal.

Original-source RED: 12 controls passed and 28 adversarial cases failed (24 false-success
assertions and four timeout-status assertions). After the production-only repair, the same
40 identities passed, with the fixture SHA unchanged. No assertion, expected result or
fixture source was edited after RED. Both builds have zero warnings/errors.

## Exact reproducible selected validation

Use the existing pinned SDK and approved process environment from the existing Round700
NUGET-AUDIT-CACHED-ASSETS-FINAL.json metadata (data only; do not execute sealed helpers).
Run Python from the approved shell environment, copy its environment, then apply that
metadata's explicitEnvironment. Never launch dotnet using the Node child environment.
Reuse the existing SDK/cache/TEMP/artifact paths. Build UnitTests and IntegrationTests in
Release with --no-restore -m:1 -p:UseSharedCompilation=false. Test using -c Release
--no-build --no-restore --logger console;verbosity=normal plus the following --filter values.
No restore, TRX, raw log, helper, source backup, checkout or new output root is needed.

Frozen fixture selector: `FullyQualifiedName~CodingAgent.UnitTests.DotnetTestFailureOwnershipTests.`

Focused Unit selector:

```text
FullyQualifiedName~CodingAgent.UnitTests.Dotnet
```

Selected Unit selector (preserves the prior8869 identities and adds all Dotnet fixtures):

```text
(((FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAICompatibilityHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.)|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestWriteTelemetryIsolationTests)|FullyQualifiedName~CodingAgent.UnitTests.AgentChatCompletionProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentChatCompletionProviderLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentModelRoutingSnapshotTests.)|FullyQualifiedName~CodingAgent.UnitTests.Dotnet
```

Selected Integration selector (unchanged prior1085 identities):

```text
((FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.|FullyQualifiedName~CodingAgent.IntegrationTests.PromptMemoryAdmissionEndpointTests.))|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderCleanupRedactionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderFallbackRedactionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderLifecycleIntegrationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderLoggingBoundaryTests.
```

Selector SHA256 (UTF8, no final LF):
- Frozen40: `cf6f6c7ed22118d84eb68c49e77e360a2ddeea960fc6a5593043483591092a30`
- Focused526: `2e9f3b4aa1baff09f5a27fadfc25c4d93ba31e55c98963690131fe4dac056f8a`
- Unit9395: `0484b31f95bbb65109823ac1cc0e29ca59a901e0a56a33ed44f8928dcda76b1e`
- Integration1085: `4b917b1e1485f65d07a39615c8354103287817f9649d53276dcd0a3226a6166c`

## Measured local results

All times below are 2026-09-17 UTC. Counts are passed/failed/skipped, not rounded estimates.

| Run | Start | End | Exit | Result |
|---|---|---|---:|---|
| Pristine Unit build | 12:36:12.879221 | 12:36:36.103265 | 0 | 0 warnings/errors |
| Frozen RED40 | 12:36:36.103265 | 12:36:39.908689 | 1 | 12/28/0 |
| Repaired Unit build | 12:38:33.658631 | 12:38:37.258573 | 0 | 0 warnings/errors |
| Repaired Integration build | 12:38:37.259438 | 12:39:01.498966 | 0 | 0 warnings/errors |
| Same GREEN40 | 12:39:01.498966 | 12:39:04.398987 | 0 | 40/0/0 |
| Focused Dotnet526 | 12:39:04.398987 | 12:39:08.160196 | 0 | 526/0/0 |
| Selected Unit9395 | 12:40:24.180409 | 12:41:04.025855 | 0 | 9395/0/0 |
| Selected Integration1085 | 12:41:04.120328 | 12:41:48.442903 | 0 | 1085/0/0 |

Selected union: **10,480 distinct passed, zero failed/skipped**. All prior 8,869 Unit +
1,085 Integration =9,954 identities were independently matched against their previous
sorted-name hashes. The additional526 are40 newly authored cases plus486 existing cases.
GREEN40 and Focused526 overlap the selected run and are not extra tests. This is not a
full-repository suite claim; known unrelated failures are neither repaired nor waived here.

Sorted unique console names, UTF8/LF with no final LF:
- RED40/GREEN40: `a0f2d4679d2b54450efceda8d87d3a1efe93f6fc7e1860b47ee89e95d717d94f`
- Focused526: `5f3f0cff71c90bf91d53987e73dc44766a523c3a5563a0943eb3fa91ce8eb4c4`
- Unit9395: `177c155461d94bce0b5a9a93436c83d5b2ae31dadd58574a57061c47a6122f34`
- Integration1085: `90d2e4ea6a2447e946e4a6be8658b8a2fafaa3b1a7a881e79bc473b26aad7ebf`
- Union10480: `3e0e493907e7ddfcb570c82fbce091e89e90407648143074fa89563545419751`
- Preserved Unit8869: `ec362cc8f890f37964f13e02e3a91a89c1868301f9088ce796e1a11938ddd280`

Full captured stdout digests (raw bytes before CR normalization; no raw log file retained):

| Run | stdout bytes | stderr bytes | stdout SHA256 |
|---|---:|---:|---|
| Pristine build | 2437 | 0 | 29bbcc74de6331b560d9dbbb5ac58a8da4381e43d9d7be30c4b6cc5f611fee67 |
| RED40 | 33111 | 5194 | 8792c722bde3f3c8254a1e94aaa3929251f510f4ea215403bea607cf5609a55a |
| Repaired Unit build | 2437 | 0 | 72d0f6c15d1d3cf4b2607e48e561fef3bbd5a59c5500e8358dab237a28b9b599 |
| Repaired Integration build | 3734 | 0 | fef24954be2b508b878abfa20af50d53ad839c41b3078f8cb5f9571a9504453c |
| GREEN40 | 7149 | 0 | 61b4156d612ca7c54363f3be5393d69cf18c551c12d72f83826d93ac500ecde6 |
| Focused526 | 94049 | 0 | 7e8ffcf6ca28e5ba2599cbb6b75d93d4e530ddeb142b3b8ca5a8d24ff2553939 |
| Unit9395 | 1675704 | 0 | 13f08981b5792b2278b7ea1e0e9d800dcb291b09b7774ea00f104e3c401dcbc9 |
| Integration1085 | 291832 | 0 | 221b67cb9e71c7b7cb9f80804d062796dcdf78499c34db021cb2a1183ffb49c2 |

## Supply-chain and static Gates

Cached direct/transitive NuGet vulnerability audit: 12:39:07.485804-12:39:09.417130 UTC,
exit0,23 projects, zero reported vulnerable package entries. All23 cached assets matched
the approved hashes before and after. stdout5609 bytes, stderr0;
SHA256 `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`.
Feed freshness is **not independently attested**; cached audit is not a new fresh-feed
claim. NuGet true/all/low, warnings-as-errors, locked restore and trusted signers are unchanged.

Nine source Gates passed, all exit0, from12:39:09.420259 to12:39:11.690350 UTC:

| Gate | stdout SHA256 |
|---|---|
| validate_repository_text_hygiene.py | 7be992165c25d248cf222b04bb35d6322a5235fef83fdc8874e5619c2f368df3 |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

The source text-hygiene pass covered1742 files. Run the same nine Gates once more on this
completed document before scoped publication; keep the final-document and publication
receipts in the continuation state without another source/document self-referential commit.

## File and reference evidence

Production source before: `12d69a59eee168c27b1d67eeca4f4825abb5ee66d20be97a69b91fcf298df9b8`

Production source after: `d5850a6dc99a040d84f0c7c25b5d5bffeb1f74023c11d365a6373723c8ab3b3f`

Frozen fixture SHA256: `020524179c45f781873706634d085174041b6539526e4f0e176c6f1d3a9ffeec` (13039 bytes).

The inherited153-entry unchanged manifest matched153/153 after the repair, including all
three protected untracked files. Publication is limited to the source, new fixture and
this document, with an independently checked remote branch ref after a normal push.
No force push, tag, release, deployment, repository-settings change or billing change.

Microsoft VSTest's primary command-line reference was read from the main-branch snapshot:
`https://raw.githubusercontent.com/microsoft/vstest/main/docs/commandline.md`. Retrieved2026-09-17 12:36:49.767094-12:36:50.296236 UTC,
HTTPS200,13534 bytes, SHA256 `7f7b5ac727aac5f9d79ebf915d32dc863bb414fe197619551070127a40fdb821`.
It describes process exit behavior, not this adapter's object-lifetime contract. This is a
retrieval-time snapshot, not a latest-version or pinned installed-runtime claim. The web
tool returned no usable body, so a verified-TLS, redirect-refusing Python HTTPS request
read it in memory with a25s timeout and2MiB cap. No source copy or dependency was added.

## Continuation and acceptance boundaries

Do not redo Round755 or repoll its closed CI observation. Observe only a newly published
exact SHA, within the existing four-read maximum, then close that observation explicitly.
GitHub payment/spending-limit conditions must not be inferred for a future SHA without
its own evidence. No live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance is
claimed by these local results. The overall production-hardening goal remains ACTIVE.

No CRM/user file or denied workstream was changed. No archive scan or cleanup denial was
retried. The archive threshold remains10,000,000,000 decimal bytes; current archive size
and compliance remain UNATTESTED. Active checkout/.git remain in place, so GitHub-only
local-retention cleanup is not claimed complete. No new agents, tasks, checkouts, helper,
backup, tool, output or archive roots were created for this round.

**repository/local contract passed; live production acceptance pending**
