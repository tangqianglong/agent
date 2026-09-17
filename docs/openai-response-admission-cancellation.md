# OpenAI response cancellation at admission settlement

Date: 2026-09-17. Round753. Base commit: b64bc66a032df7645aa147d5229aa347ab5f364d. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

## Verified gap and production repair

F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIResponseBodyLimitHandler.cs passed the caller token to process-budget acquisition, then immediately wrapped and returned the received response. Acquisition can successfully grant capacity before its external synchronous work physically settles. Its immediate path can emit deferred admission measurements; its queued path finishes registration cleanup after checking caller cancellation. Cancellation becoming observable during that work was not rechecked by the response handler. The caller could therefore receive success after cancellation was already observable at the transfer boundary.

The new frozen fixture reproduced this at the actual HttpMessageInvoker/DelegatingHandler boundary: all12 cancellation cases incorrectly returned success instead of the original caller-token OperationCanceledException. All12 healthy controls passed on the pristine source. This is a locally reproduced response-admission boundary, not a live-provider, socket-cancellation or load/starvation acceptance result.

The production change adds cancellationToken.ThrowIfCancellationRequested immediately after AcquireAsync returns and before assigning a wrapped response.Content. Existing catch cleanup then disposes the untransferred lease and received response and rethrows the caller cancellation. Throwing content disposal cannot mask it. No new catch, cancellation status, token source, worker, timeout or early-return race is introduced. The buffer-budget implementation, committed grant decision and telemetry remain unchanged.

The handler still awaits physical admission settlement before throwing or releasing owned capacity. The check is not atomic against a later racing cancellation; it neither revokes a response already transferred to its caller nor bounds external work that never settles. Existing header/size/admission failures before this boundary retain their original precedence. No dependency, public constructor, byte limit, FIFO rule, full per-response reservation policy, copy/zeroing lifetime, durable lease/token/fencing/finalization or Replay implementation changed.

## Frozen fixture and boundaries covered

Fixture: F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseAdmissionCancellationTests.cs.
Frozen fixture SHA256: 734af029bd56ac9ec2bf8555ec4564582aa05332372a6fcaac21b13e02039f43.
Pristine source SHA256: 0cb61823d5854351bb81ecb3a524ffab39a210ee5db101f3220df86ffc8c8ca7.
Repaired source SHA256: 5d72638acb5b0223207ec3817389d80701b1336d6cc9d52902a61fdb649d99da.

The same fixture bytes were used for pristine healthy12, behavioral RED24, repaired GREEN24 and all later regression. There was no fixture edit or compilation failure after its first write.

Two deterministic admission boundaries, each crossed with declared/computed/unknown Content-Length, normal/throwing content disposal, and cancellation/no cancellation:

1. **Immediate admission, deferred observer:** hold4 of an8-byte process budget. Queue an8-byte predecessor and pause its existing timeout-source factory before caller registration is installed. Cancel that predecessor. A new4-byte response acquisition retires it and commits its own immediate grant, then invokes the real synchronous MeterListener for the predecessor cancellation wait measurement. Hold that observer while cancelling the response token. This uses actual queue dispatch and diagnostics; no monitor reflection or production hook is added.
2. **Queued admission, final registration cleanup:** occupy the8-byte budget, queue the4-byte response, and release the holder. The existing internal timeout-source factory supplies a controlled CancellationTokenSource subclass whose Dispose pauses at the final cleanup boundary. Cancel only after that boundary is entered, then allow cleanup to physically return. This deterministic seam models delayed external cleanup after the grant's own token check; it does not claim the stock timer Dispose reproduced the same delay or the same internal stack.

All24 cases assert that the send remains incomplete, the received response/content remain undisposed, and the4-byte grant remains reserved while that work is still blocked, including after cancellation. Cancellation cases then require the exact caller token, one response/content cleanup attempt, no body serialization and no stranded grant. Healthy cases preserve response identity, headers and payload, retain the full4-byte reservation for the2-byte body, and release only on caller disposal. Cancelling after successful transfer does not auto-revoke the caller-owned response or its reservation. Content-disposal exceptions in that caller-owned path keep their original identity.

Every case verifies empty queues and recovery of the full8-byte budget. Fixture cleanup releases both barriers, settles the send and predecessor tasks, disposes even a response incorrectly returned during pristine RED, and releases independent holders. Bounded synchronization is used rather than sleeps; no in-flight test work or budget is intentionally left behind.

## Behavioral and regression evidence

All timestamps below are2026-09-17 UTC. P/F/S means passed/failed/skipped. Build results have zero warnings and zero errors. Raw stdout is captured in memory; digests are checksums, not signed provenance.

| Run | Start UTC | End UTC | Exit | P/F/S or build |
|---|---|---|---:|---|
|Pristine build|11:17:53.614647+00:00|11:18:23.908722+00:00|0|0 warnings/errors|
|Pristine healthy12|11:18:23.908722+00:00|11:18:27.594670+00:00|0|12/0/0|
|Frozen RED24|11:18:27.594670+00:00|11:18:30.393448+00:00|1|12/12/0|
|Repaired build|11:20:12.383994+00:00|11:20:15.572430+00:00|0|0 warnings/errors|
|Frozen GREEN24|11:20:15.572430+00:00|11:20:18.483993+00:00|0|24/0/0|
|Focused372|11:20:18.483993+00:00|11:20:28.038541+00:00|0|372/0/0|
|Selected unit8754|11:22:02.687636+00:00|11:22:46.803102+00:00|0|8754/0/0|
|Selected integration1021|11:22:46.829664+00:00|11:23:30.269630+00:00|0|1021/0/0|

RED failed on Assert.IsAssignableFrom: expected OperationCanceledException, actual null. These12 failures were successful response publication after cancellation, not compiler/discovery failures or timed-out fixture barriers.

Identity extraction removes CR, then matches console lines with the Python expression r'^  (Passed|Failed|Skipped) (.+?) \[[^\n]*\]$' in multiline mode. Names are sorted and deduplicated. SHA256 uses UTF8 with LF separators and **no final LF** unless explicitly labeled. Duplicate names, failures, skips or a mismatched prior identity set reject the expanded regression evidence.

| Set | Distinct | Identity SHA256, no final LF |
|---|---:|---|
| Healthy controls |12|8c26a32cfec5edb08a87c18346ab38b3413b992535a7398d91b6064e22521819|
| Same frozen RED and GREEN |24|abbbe6e15032491d21ae0eedf5145a53bb29dd9de4355205dcb18eb73732234a|
| Focused |372|44dd8cbb350197b42deb4dd4a47ac52df45ee54839539bc1ef11bdfceadcd356|
| Unit |8754|4209cd534d08043990f7acfa71e479251c84f5df8ce415e21f541ad3cee57ec0|
| Integration |1021|dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2|
| Disjoint final union |9775|c202a891688c61185c307f39f993709904b166cabdb605a9c2b0321524f7f6b0|

All8730 previous unit identities are preserved, hash da1c2789f8bfefdf6b848cd2a21754e99dccea6a4c3c919fe4b6695e5cdc2851. All1021 previous integration identities are preserved, hash dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2. This adds exactly24 new fixture identities to the previous9751 disjoint union. Focused/healthy/RED/GREEN executions are not added again. These are selected regression results, **not the full repository suite**. DurableCommandExecutorTests remains ReceiptStructure_-only.

Final-LF convention: unit8754=6c4db983cff3d7c7312559c7b23a4df4c69a781f0dd0eb47a89f7e1f773208cf; integration1021=914c030f43ec0508909c3445f7aee44e1a2c82b8f3ab5f1d25920603718f6c9b; union9775=25ba065154f9325e56bbb4c93d0356ba106754741092925627de04c50eb8f221.

| Run | stdout/stderr bytes | Raw stdout SHA256 |
|---|---:|---|
|Pristine build|4491/0|aca2c1e6ee4b0879f9e753fd41b07cfa19cffc9fbe2e7bc2707415548e4ed216|
|Healthy12|3291/0|182470de4084410d738a82d9ca967b3342dd74841634ee7f45e8e274c7caa0ce|
|RED24|26698/2936|1fe7a6468c75b00c1037daec3c26a63abb19aa818dd18f6248d977c75e08a6ee|
|Repaired build|4491/0|19c4bfec608b6194d29edc325d48b66a240e5ffe77ad35ff96dd697ac9f11016|
|GREEN24|6004/0|ecb5f056815021ea99fe35a8edc32369be2ae1f2450cb616629fc95e58075f2d|
|Focused372|66144/0|ed6b063e8d8fdec6b29a0e9124891a25843ee490136630471f84d3e5019405da|
|Unit8754|1561549/0|885bbc1f66cd6f28d706bea27190af7c841bbb763985639804b626ac25af9d9d|
|Integration1021|280136/0|04cefea9c0124bb6743655eb12ef3813ec357efd8163479e8cf7f06dfc2b9706|

## Exact selectors and runtime boundary

Frozen selector: FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.
Healthy selector: FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.Healthy_

Focused selector SHA256: abc3314ede3feefc7b0a3c59dbcf2a2b4ceaec5c847e4017f7c2566bbc975d9f.

```text
(FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.)
```

Expanded unit selector SHA256: b36fdcbcc8c15f2d53bd1d7f4fe5344a1e698cd87ee7d66e1a34921cf7e05a4e.

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAICompatibilityHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.)
```

Unchanged integration selector SHA256: 4e691cd6844ff1238623f544d4db6942fe0320d6886216331441261b0287e361.

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.|FullyQualifiedName~CodingAgent.IntegrationTests.PromptMemoryAdmissionEndpointTests.)
```

Working directory: F:/kakou. Use the established .NET10.0.400 toolcache and explicitEnvironment read as JSON data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. Python inherits the native process environment then overlays those fields. Do not launch dotnet through the Node child environment or execute sealed helpers.

```sh
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <unit-or-integration-project> --no-build --no-restore -c Release --filter <exact-selector> --logger "console;verbosity=normal"
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

## Supply chain and Gates

Cached direct/transitive NuGet audit ran2026-09-17T11:22:42.469667+00:00 through11:22:45.777836+00:00 and exited0:23 projects,0 reported vulnerable packages,0 problems. All23 established project.assets.json hashes matched before and after. stdout5609 bytes, stderr0 bytes; SHA256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. **Feed freshness was not independently attested.** The cached result does not substitute for fresh restore/audit in real CI. NuGetAudit=true, mode=all, level=low, warnings-as-errors, locked restore and trusted signers are unchanged.

All nine source Gates ran2026-09-17T11:22:45.777836+00:00 through11:22:48.197976+00:00 and exited0. Each uses Python -B -W error -X utf8 and the unchanged command arguments from the existing STATIC-GATES-FINAL.json metadata, read as data only.

- F:/kakou/tools/ci/validate_repository_text_hygiene.py
- F:/kakou/tools/ci/validate_dotnet_sdk_identity.py
- F:/kakou/tools/ci/validate_nuget_restore_boundary.py
- F:/kakou/tools/ci/validate_production_validation_job_shell_contract.py
- F:/kakou/tools/ci/validate_release_workflow_shell_contract.py
- F:/kakou/tools/ci/validate_replay_contract_preflight.py
- F:/kakou/tools/ci/validate_release_production_gate.py
- F:/kakou/tools/ci/validate_kubernetes_production_contract.py
- F:/kakou/tools/ci/validate_azure_key_vault_verifier_runtime_contract.py

Re-run all nine Gates on the completed document, verify hashes and scoped diff before staging, and record actual final results in continuation evidence. These local source Gates are not live Azure, Kubernetes or GitHub acceptance.

## Unchanged files and storage

Entry verification matched all146 inherited manifest entries. Excluding only this round's explicitly edited response handler, all145 unchanged entries still matched after the source repair. The new fixture and this document are the only new repository files for this round. No existing test or validator was edited to obtain GREEN.

The three inherited untracked files remain unedited, unstaged and unpublished:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs:51c2e1e21c9ac0c4f63ea631c54d4f219810803f309c1853b18980f2bfe46f6b.
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs:7cb462b09179fff38c03ade6e124ba5cd3471baab89a97bc3520e12a747a3ce0.
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py:bd5d10f02191adad70d1bc7c8639d3aef948b059a4d898736bccf0d80c6bc4b8.

No user/CRM file, archive, checkout or .git was moved/deleted. The archive threshold remains10,000,000,000 decimal bytes; archive scan/cleanup remains denied and size/compliance UNATTESTED. No new cache/output/helper/archive/backup root, task, agent or checkout was created. Existing build/cache/TEMP/artifact paths were reused without restore, TRX or raw-log output. Final GitHub-only local retention remains incomplete. All inherited denied scopes stay closed.

Replay is unchanged: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

## Official primary reference actually read

https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Threading/CancellationTokenRegistration.cs

Read2026-09-17T11:18:42.034120+00:00; HTTPS200;9879 bytes; SHA256 2acd2f509646eab07cdab33350bdc4d9100b2200872f3e651db539f0e0df776d. Lines29 and56 document and implement waiting for an executing target callback during registration disposal. This tagged .NET10.0.0 source supports treating registration cleanup as potentially blocking; it does not attest installed runtime-file identity or prove that standard CTS disposal followed the fixture's injected path. The two actual local reproductions establish this handler's boundary. The source was fetched with verified TLS, no redirects,2MiB response cap and25s timeout after web open yielded no usable body. No source copy or dependency was added to the repository.

## Publication and live acceptance

Scope the commit to the response handler, frozen fixture and this document. Publish without force and verify the exact branch SHA independently. A new substantive SHA has at most4 bounded GitHub API reads, verified TLS/no redirects, memory-only credentials and no interactive prompts or settings/billing/payment/TLS changes.

Round752 CI observation remains CLOSED at3/4 reads for b64bc66a032df7645aa147d5229aa347ab5f364d. Its production-ci run35213901021, attempt1, suite95365808671 was completed/failure. The9 observed jobs had zero steps (3 failed,6 skipped). Repository production validation job105177686087 reported that it was not started because recent payments failed or the spending limit needs increasing. That annotation does not distinguish those causes. Do not repoll that closed SHA, any older closed observation, or extrapolate the annotation as an independent observation for a future SHA.

Real GitHub execution and Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance are still outstanding. This is repository progress, not completion of the full production-hardening goal. Keep the goal ACTIVE and the stage conclusion **repository/local contract passed; live production acceptance pending**.
