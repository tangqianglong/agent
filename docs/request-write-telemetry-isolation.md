# Request write telemetry isolation and committed byte accounting

Date: 2026-09-17. Round754. Base commit: 870d530a2f8e2b570692738e2ce4fad981db44b1. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

## Verified security and reliability gap

F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIRequestBodyLimitHandler.cs grows its private request buffer under the write monitor. Retired-array capacity was released through F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIRequestBufferBudget.cs before the current payload was written and before the committed written-byte count was updated. Releasing capacity may retire queued requests and synchronously notify an enabled MeterListener. The writer monitor is reentrant, so the callback could enter the same writer and observe the old count.

The frozen local reproducer exercised the real HttpMessageInvoker/DelegatingHandler/HttpContent path. With a four-byte request-body limit and a four-byte buffer reservation, the pristine handler dispatched a five-byte request to the fake physical transport. The extra MemoryStream growth was not admitted by the process budget. A second case demonstrated legal bytes being reordered: expected [1,2,3,9], actual [1,2,9,3]. Separately, body-limit and capacity-growth rejection callbacks ran while holding the write monitor and could block independent sealing or inspection of terminal rejection.

This is a local in-process callback/reentrant-content defect. The source content and listener deliberately cooperate in the fixture; this is not evidence of a remote unauthenticated exploit, live provider acceptance, or real network transmission. The transport records the actual content admitted for dispatch without contacting a provider.

## Production repair and preserved contracts

Both production files are changed; no existing test or Gate is changed.

- The budget has internal no-notification helpers for growth admission and partial release. Existing budget methods still notify synchronously before returning, with their original validation, fail-fast result and exception behavior.
- Budget capacity mutations, terminal queue decisions and FIFO dispatch remain under the budget monitor. Partial release returns only a bounded deferred notification over the already-recorded measurements; there is no background queue, timer, new task or additional admission attempt.
- The write stream stores an initial body-limit/growth rejection or commits its bytes and count under its own monitor, then publishes the relevant diagnostics in finally after leaving the monitor. Normal growth release and allocation-failure transient release both defer notifications through this path.
- An observer can no longer evaluate another write against a half-completed mutation. Permitted reentrant writes occur after the outer bytes; oversized reentrant writes latch the existing terminal exception, which the enclosing buffer materialization still checks before dispatch, even if the source/listener swallows the immediate exception.
- No overflow byte is admitted, no capacity is borrowed without reservation, and rejected writes cannot reopen after a seal or a telemetry exception. Initial growth still reserves the entire replacement array before allocation; the entire retired array is zeroed before its capacity is released.
- Existing disposal, send/copy pins, request content custody, cancellation, metrics identities/tags, maximum body bytes, maximum waiters, deadlines, durable lease/token/fencing/finalization and Replay tuple are unchanged.

Notification remains synchronous and a callback that never returns can still delay its calling operation. This change removes the writer monitor and half-committed byte state from that callback; it is not a sandbox against arbitrary in-process code. Memory-allocation failure was not fault-injected by this new fixture; its cleanup branch is routed through the same deferred mechanism and remains within the selected regression, not separately claimed as live or fault-injected acceptance.

## Frozen fixture and actual coverage

Fixture: F:/kakou/tests/CodingAgent.UnitTests/OpenAIRequestWriteTelemetryIsolationTests.cs.
Fixture SHA256 used for behavioral RED and all GREEN runs: e3d46b6ea9c6edd99e6642141187c310eba76ee9030362bbdd016181d5928bd8.

Four write surfaces are exercised: byte-array synchronous, span synchronous, byte-array asynchronous and memory asynchronous. Every surface is crossed with normal and throwing observers.

Growth matrix24:

- Eight inspect-only healthy controls pass on pristine and repaired source.
- Eight reentrant-overflow cases originally dispatch five bytes at a four-byte limit/reservation. After repair they reject with the exact latched body-limit exception (MaximumBytes4, ObservedBytes5), dispatch zero requests, and recover all capacity.
- Eight permitted-append cases originally reorder bytes. After repair the request is [1,2,3,9], the exact Content-Length and reservation are4, and capacity remains held until the caller disposes the request.

The deterministic growth setup reserves an initial two-byte array from an eight-byte budget. An oversized eight-byte predecessor queues while its existing timeout-source factory is paused before installing caller cancellation. Its caller is cancelled. Growing the request array then retires that terminal head and emits the real admission-wait measurement that invokes the listener. No production test hook is added. This seam controls the interleaving; it is not proof of the same thread schedule under production load.

Rejection matrix16:

- Body-limit and capacity-growth rejection each exercise all four write surfaces and both observer behaviors.
- The observer is paused; a separately scheduled thread seals the writer and reads its terminal exception. The test verifies this completes while the callback is still paused and the rejected write has not returned.
- Test-only reflection checks Monitor.IsEntered on the actual private writer monitor. Pristine fails this explicit assertion, not a timeout. Finally releases the callback and physically settles both tasks.
- The committed rejection has the same exception identity in the independent inspector, original writer and attempted later write. Buffer bytes stay [1,2], the reservation is unchanged until its owner disposes it, exactly one existing fixed-tag rejection metric is emitted, and all eight bytes can be reserved again.

All40 cases include bounded synchronization and cleanup. The growth fixture unblocks/settles its cancelled predecessor before disposing owned synchronization resources. No fixture work or lease is intentionally abandoned.

### Fixture compilation correction, not behavioral evidence

The first fixture build (2026-09-17T11:39:41.910700+00:00 to 2026-09-17T11:40:08.490344+00:00) exited1 with two CS8619 errors and zero warnings: xUnit Record.Exception inference produced Task<Exception> for two Task<Exception?> slots. Only the explicit generic result annotations on Task.Run/Task.Factory.StartNew were corrected before any behavioral RED. The initial file SHA256 was 528979521abea296e5d72b45bdccbdf34a7711e080b85efec7e26d98c3bf6785; failed-build stdout SHA256 was 030869e5725b0c867a53e4ccbbd2a233d7d4431eca6e94cd6210086e4da8b86a. This compilation failure is not counted as a reproduced production defect. The corrected fixture was frozen before RED and not edited afterward.

## Behavioral and selected regression evidence

All timestamps are UTC on2026-09-17. P/F/S means passed/failed/skipped. Both successful builds report zero warnings and errors.

|Run|Start UTC|End UTC|Exit|P/F/S or build|
|---|---|---|---:|---|
|pristineBuild|2026-09-17T11:41:33.730276+00:00|2026-09-17T11:41:38.969727+00:00|0|0 warnings/errors|
|red|2026-09-17T11:41:38.969727+00:00|2026-09-17T11:41:42.698018+00:00|1|8/32/0|
|repairedBuild|2026-09-17T11:43:03.632251+00:00|2026-09-17T11:43:13.441944+00:00|0|0 warnings/errors|
|green|2026-09-17T11:43:13.441944+00:00|2026-09-17T11:43:16.537556+00:00|0|40/0/0|
|focused|2026-09-17T11:43:16.537556+00:00|2026-09-17T11:43:26.195539+00:00|0|412/0/0|
|finalUnit|2026-09-17T11:44:22.448270+00:00|2026-09-17T11:45:04.705270+00:00|0|8794/0/0|
|finalIntegration|2026-09-17T11:45:04.710622+00:00|2026-09-17T11:45:48.351085+00:00|0|1021/0/0|

RED40 has exactly8 passed healthy controls and32 behavioral failures:8 oversized dispatches,8 byte-order mismatches,16 held-monitor assertions. GREEN uses exactly the same corrected fixture bytes and40 identities. The healthy controls are part of the RED/GREEN matrix, not a separate test run.

Identity extraction removes CR, matches console result lines using Python r'^  (Passed|Failed|Skipped) (.+?) \[[^\n]*\]$' in multiline mode, then sorts/deduplicates names. SHA256 uses UTF8 with LF separators and **no final LF**, unless explicitly labeled.

|Set|Distinct|Identity SHA256, no final LF|
|---|---:|---|
|red|40|645a17c49b70b94aaa6a95169efa2533886fc38ea2dfcb0d63bd6f1b036c1d4c|
|green|40|645a17c49b70b94aaa6a95169efa2533886fc38ea2dfcb0d63bd6f1b036c1d4c|
|focused|412|ff069fc2e9bbe849df871d196e6c541f764fd190750dc9fe6e5043e83019a26f|
|finalUnit|8794|231e03dcfbd739f0eb946eeb89290a889b9b4265a32afaca47e40cc81ebc5c80|
|finalIntegration|1021|dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2|
|finalUnion|9815|fc1e15efeef5c47822597898cf816be0528ed8e1638ac071710ade103056efd0|

Healthy inspect-only8 identity SHA256: 3d24b233c49d6c415f0360d908c06466f0e4dfebf56d208a077434dae5202eb4.

All8754 prior unit identities are preserved, SHA256 4209cd534d08043990f7acfa71e479251c84f5df8ce415e21f541ad3cee57ec0. All1021 integration identities are preserved, SHA256 dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2. Exactly40 new identities are added to the prior9775 union. Focused, RED and GREEN runs are not counted again. These9815 are selected regression tests, **not the full repository suite**. DurableCommandExecutorTests remains ReceiptStructure_-only.

Final-LF convention: unit8794=47b280b3f3bc9f9746434fe4f4fa464a991b569cefc7480ffa888b2f7d65ceb3; integration1021=914c030f43ec0508909c3445f7aee44e1a2c82b8f3ab5f1d25920603718f6c9b; union9815=634dbac0fb7a5271fa38d339a1d1fbdc9b6799cbcf763ae5c51f073f398398ff.

|Run|stdout/stderr bytes|Raw stdout SHA256|
|---|---:|---|
|pristineBuild|4491/0|d746c09a02296f728df7f83436481c95f58722ef289fe4ec25e7f1172c96fed9|
|red|61599/7354|8b64e3025688f8e76941825c16a74ffa56c42c3475f264fe9a5acbaa656c4ae8|
|repairedBuild|4491/0|aa2f93bb0c7b963509246cff2d9ef2cd17c55f7e1dc4b65eb99027a8f9ca3987|
|green|9077/0|30a2bab5dbd78af632411e40967b1b5410d902109537fb614c5d184246ce8f6c|
|focused|74564/0|cac00f6fd17415fe645816df2e5815cc5342f23337e361a0ab331ef45762fa40|
|finalUnit|1569741/0|819bbc15751925a9f13fc4da6f01e82e6db14d17e57bd0a46139ec01dd276fd3|
|finalIntegration|280147/0|b7c1d6b43457e4945fd84c9f2416ee9770a84c805cdaa5465277fdae6b2e558e|

Raw output was captured in memory; digests are checksums, not signed provenance.

## Source hashes and exact selectors

Request body handler before: ba510d48efb660b45ca166d2dba84c6c95faf715421474edb72969c01faa9bf2.
Request body handler after: ac0bc923765c8b78d5e1377ae3cbb573c30f1678f0e53d173bd8cbf58ef24272.
Request budget before: 4990860311f344dbb7c62155b56fcc0416835d14388e7cdb2a9bede5c1beb960.
Request budget after: b0cf97503160816ac3b2a5d63a815ec3129e7f0286caf5a79ec3514bbbbffcc8.

Frozen fixture selector: FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestWriteTelemetryIsolationTests.

Focused412 selector SHA256: 8182125f2c59f4b46d4eab8ffc20a02b514078e8d7b7d14031b49759858a55f5.

```text
(FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.)|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestWriteTelemetryIsolationTests
```

Expanded unit8794 selector SHA256: eb10e43918b04cfde68e8083a8f654d6e0c90cc6097fdeebbe85d134a6609344.

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAICompatibilityHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.)|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestWriteTelemetryIsolationTests
```

Unchanged integration1021 selector SHA256: 4e691cd6844ff1238623f544d4db6942fe0320d6886216331441261b0287e361.

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.|FullyQualifiedName~CodingAgent.IntegrationTests.PromptMemoryAdmissionEndpointTests.)
```

## Execution, audit and Gates

Working directory: F:/kakou. Reuse the .NET10.0.400 toolcache and explicitEnvironment read as JSON data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. Python inherits the native environment and overlays those fields; dotnet must not be launched through a Node child environment. Sealed helper files are not executed.

```sh
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <unit-or-integration-project> --no-build --no-restore -c Release --filter <exact-selector> --logger "console;verbosity=normal"
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Cached direct/transitive audit ran 2026-09-17T11:45:11.973017+00:00 through 2026-09-17T11:45:13.939080+00:00, exit0:23 projects,0 reported vulnerable packages,0 problems. All23 established asset hashes matched before/after. stdout5609 bytes, stderr0; SHA256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. **Feed freshness was not independently attested.** This is not a substitute for fresh CI restore/audit. NuGetAudit=true, mode=all, level=low, warnings-as-errors, locked restore and trusted signers remain unchanged.

All nine source Gates ran 2026-09-17T11:45:13.939080+00:00 through 2026-09-17T11:45:16.233083+00:00, all exit0, with Python -B -W error -X utf8 and unchanged command arguments read as metadata only:

- F:/kakou/tools/ci/validate_repository_text_hygiene.py
- F:/kakou/tools/ci/validate_dotnet_sdk_identity.py
- F:/kakou/tools/ci/validate_nuget_restore_boundary.py
- F:/kakou/tools/ci/validate_production_validation_job_shell_contract.py
- F:/kakou/tools/ci/validate_release_workflow_shell_contract.py
- F:/kakou/tools/ci/validate_replay_contract_preflight.py
- F:/kakou/tools/ci/validate_release_production_gate.py
- F:/kakou/tools/ci/validate_kubernetes_production_contract.py
- F:/kakou/tools/ci/validate_azure_key_vault_verifier_runtime_contract.py

Rerun all nine Gates after this document exists, verify UTF8/LF/noBOM, exact selector bytes, hashes and git diff --check before staging, and record actual completed-document results in continuation evidence. Local source Gates do not attest real Azure, Kubernetes or GitHub execution.

## Official reference actually read

https://learn.microsoft.com/en-us/dotnet/core/diagnostics/metrics-collection

Read 2026-09-17T11:40:13.586011+00:00 through 2026-09-17T11:40:14.138144+00:00; HTTPS200;73744 bytes; SHA256 fffb77c99d9d83ee0e30ac4dd28380a9d1fd73bae78302ebdf9d11d91b9b3f6b. Microsoft documents MeterListener measurement callbacks and per-instrument subscription. The page is not used to claim that it explicitly establishes synchronous dispatch or the defect: the actual local callback fixture establishes reentrancy, byte corruption and held-monitor behavior. Retrieved using verified TLS, no redirects,25-second socket timeout and2MiB cap after web tools returned no usable body. No reference copy or dependency was added.

## Protected scope, storage and publication boundary

All148 inherited manifest entries matched at entry. Excluding only the two intentionally modified production files, all146 unchanged entries matched after repair. Only the new fixture and this document are added.

The inherited untracked files remain unchanged, unstaged and unpublished:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs:51c2e1e21c9ac0c4f63ea631c54d4f219810803f309c1853b18980f2bfe46f6b.
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs:7cb462b09179fff38c03ade6e124ba5cd3471baab89a97bc3520e12a747a3ce0.
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py:bd5d10f02191adad70d1bc7c8639d3aef948b059a4d898736bccf0d80c6bc4b8.

No user/CRM file, checkout, .git or archive is moved/deleted. The archive threshold remains10,000,000,000 decimal bytes; archive scan/cleanup remains denied and size/compliance UNATTESTED. Final GitHub-only local retention is incomplete. No new tool/cache/output/helper/archive/backup root, task, agent or checkout is created. Existing build/cache/TEMP/artifact locations are reused without restore, TRX or raw-log files. All inherited denied scopes stay closed.

Replay is unchanged: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

Scope publication to the two production files, frozen fixture and this document. Push normally and independently verify the exact remote branch SHA. A new substantive SHA permits at most4 bounded GitHub API reads with verified TLS/no redirects, memory-only credentials and no interactive prompts or changes to settings/billing/payment/TLS.

Round753 observation is CLOSED at3/4 reads for870d530a2f8e2b570692738e2ce4fad981db44b1. Its production-ci run35215991174, attempt1, suite95371505188 was completed/failure;9 observed jobs had zero steps (3 failed,6 skipped). Repository production validation job105184486171 reported that it was not started because recent payments failed or a spending limit needs increasing. That annotation does not distinguish those causes. Do not repoll this closed observation, any older closed SHA, or extrapolate it as independently observed evidence for this next publication.

The overall goal remains ACTIVE. Real GitHub execution and Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance are not complete. This round is repository progress, not production acceptance: **repository/local contract passed; live production acceptance pending**.
