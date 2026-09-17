# Memory admission grant deadline observation

Round750; 2026-09-17 UTC. Base commit: 5eed78aa1920be085eca535a2c766d7c90688120. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

## Verified gap and scoped repair

Three weighted FIFO admission gates depended on timeout/cancellation callbacks removing queued waiters. With callbacks withheld, an expired head could consume released capacity, retain a queue slot even when too large to fit, or cause a fresh admissible request to receive QueueFull. A caller already cancelled before dispatch could still produce a granted wait outcome.

Changed production files:

- F:/kakou/src/CodingAgent.Infrastructure/Agents/AgentPromptMemoryGate.cs
- F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIRequestBufferBudget.cs
- F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIResponseBufferBudget.cs

Each gate now checks the existing caller token and Stopwatch queue timestamp under its admission monitor before weight-fit or grant. Elapsed time greater than or equal to the configured admission timeout, or an already-signalled timeout source, retires the head with the existing typed CapacityTimeout exception. Caller cancellation observed first retains the original caller token. This is checked even when the expired head does not fit currently available capacity. New nonzero arrivals dispatch old heads before deciding immediate admission or QueueFull.

Queue removal owns terminal wait measurements and their cancellation/timeout counters. Both callback-driven and dispatch-driven removal therefore emit each queued terminal outcome once, outside the gate monitor; the callbacks no longer duplicate those counters. Post-grant cancellation reclamation remains unchanged because cancellation that arrives after a committed grant is a separate event. New immediate grants are saved under the monitor and returned after deferred measurements, without retrying an already committed admission/rejection decision.

No constructor, timeout policy, public error text/type, queue capacity, weighted FIFO ordering among eligible waiters, zero-byte request/response fast path, request growth policy, physical buffer/lease ownership or zeroing change. No new TimeProvider or test hook. No edit to durable worker leases, fencing, token wiring, persistence/finalization, Replay, dependency versions, workflows or fail-closed contracts.

Boundary: this closes observed expired/cancelled admission at dispatch. It does not make callback execution real-time, promise task completion at the exact deadline while all callbacks and all dispatch activity are stalled, or revoke capacity whose grant won before later cancellation/deadline observation. It does not add non-head cancellation scanning, preempt a live head for a smaller tail, or change already-active work deadlines. It is not a production-load/ThreadPool-starvation acceptance test.

## Frozen fixture and coverage

New file: F:/kakou/tests/CodingAgent.UnitTests/MemoryAdmissionDeadlineObservationTests.cs.

SHA256 frozen before behavioral RED and unchanged through GREEN and final regression: df333d60489c666cf049dac364f0bf9a7749790a8a4764980840911100a1a33f.

33 identities across prompt/request/response:

- 12 healthy before-deadline cases: grant, caller cancellation, explicit timeout signal, bounded queue-full rejection.
- 6 expired release cases: ordinary and throwing wait/rejection observers.
- 3 new-arrival expired-head reclamation cases.
- 3 partial-release cases where the expired head is still too large to fit.
- 3 cancellation-dispatch cases retiring another expired waiter.
- 3 delayed timeout-factory setup cases proving the deadline starts at queue insertion, before the factory returns.
- 3 delayed caller callback cases proving an already-cancelled head does not publish granted.

The existing internal timeout-source factories produce inert sources. Elapsed-time assertions wait for a measured Stopwatch lower bound of at least80ms after admission returns against a60ms policy; they do not guess when a real timer fires. Timeout-factory and cancellation callback races use bounded barriers. Public gate APIs, actual leases, counters, histogram outcomes, typed failures, original caller tokens and settled capacity/queue gauges are asserted outside diagnostic callbacks. Fixtures settle outstanding tasks and release their leases. No filesystem fixture, reflection, new output root or external service is introduced.

## Development history and evidence corrections

The initial fixture build failed with one CS0117 because it referred to nonexistent AgentDiagnostics.MeterName. Changing the fixture to the existing SourceName fixed compilation before production edits. This was not behavioral RED. The corrected pristine build had zero warnings/errors, healthy12 passed, and the full frozen33 produced12 passed/21 failed/0 skipped. Failures included successful leases instead of CapacityTimeout, expired heads retaining queue slots, false QueueFull and cancelled work reporting granted.

Only the three production gates then changed. Frozen33 passed immediately, as did the unchanged existing gate/body-handler/zeroing/observer-isolation tests.

The first expanded execution itself passed all9580 tests with zero skips. Its one-off evidence wrapper nevertheless exited1 because it incorrectly compared LF-joined identity names **without** a final LF against round749 hashes explicitly defined **with** a final LF in F:/kakou/docs/job-event-terminal-observation-order.md. That baseline check was not accepted. The wrapper convention was corrected and the exact same expanded selectors were rerun; no source, test, expected behavioral assertion or filter was changed. Both original baseline hashes then matched exactly. The failed evidence attempt is retained below; it is not presented as a production test failure or hidden by replacing tests.

All timestamps below are2026-09-17 UTC. P/F/S means passed/failed/skipped; byte counts are raw stdout/stderr. No raw log file was created. Raw-output digests are evidence checksums, not independently signed provenance.

| Stage | UTC start-end | Exit | P/F/S | stdout/stderr bytes | stdout SHA256 |
| --- | --- | --- | --- | --- | --- |
| Fixture compile attempt | 09:16:32.180127-09:17:32.551192 | 1 | - | 4795/0 | fbd81e23b85fc05fc1ed03c17a5063e5eac1ca7a2f04549205571c69c8aaf70e |
| Corrected pristine build | 09:22:48.237817-09:22:56.962867 | 0 | - | 4491/0 | d4175d98cb888432beb0a675d4af35522399b91d7c085c671f973c186f8565bb |
| Pristine healthy12 | 09:22:56.962867-09:23:00.741331 | 0 | 12/0/0 | 2646/0 | d9a23e64576f974d2706effc05885e39bb979ea29a3601d03cd3a1ab4ff0f4b3 |
| Pristine behavioral RED33 | 09:23:00.741331-09:23:05.156157 | 1 | 12/21/0 | 50250/3645 | 3930d48c16208b083ef76191ba5e3b43addca0275b1e9882a81f5ecb18f0f079 |
| Repaired build | 09:36:03.514184-09:36:12.709208 | 0 | - | 4491/0 | d37aaf302b024c78b944042018db2b558803d06eaafea53b19cd2db11d080ff0 |
| Frozen GREEN33 | 09:36:12.709208-09:36:17.212013 | 0 | 33/0/0 | 5900/0 | 42f1be983318b62bf840e071343a3793dd5ab24018256b20e68dc4a4009fac75 |
| Focused9 classes | 09:46:11.698065-09:46:21.117250 | 0 | 199/0/0 | 32452/0 | 6c137f1811effc97b89563feeac207afc19bc783eaf90618c88c9729961a6d4a |
| First expanded unit (digest check unaccepted) | 09:46:21.117977-09:47:27.634471 | 0 | 8559/0/0 | 1525556/0 | 9f51595dda1bf976b6858ea05fdad306e68efe18d783e9ad28986c6fa7a350bb |
| First expanded integration (digest check unaccepted) | 09:47:27.710219-09:48:16.824265 | 0 | 1021/0/0 | 280043/0 | a9e05c0ffd08e4759b60273dc2a47a10f51fae6d9b0e7d9b1613e17c6f35169a |
| Final expanded unit | 09:49:48.051203-09:50:54.314472 | 0 | 8559/0/0 | 1525627/0 | 0d46fe3fc2998f4333f4d18d01f2e5d86ee852cb5cf327547d9e615ca87a5512 |
| Final expanded integration | 09:50:54.392328-09:51:39.599083 | 0 | 1021/0/0 | 280078/0 | 555cbb5b3bc142330f4306ef11e47352bc14b134c16f8c8f13951346a12853c1 |
| Cached direct/transitive audit | 09:46:56.076750-09:47:00.436365 | 0 | - | 5609/0 | 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a |

Final build: zero warnings/errors. Frozen RED stderr3645 bytes; other listed build/test/audit stderr0. The first expanded wrapper exit1 is separate from its two successful dotnet exit0 results.

Final selected union:8559 unit +1021 integration =9580 distinct identities, zero failures/skips. This is **not the full repository suite**. The focused199 and frozen33 are subsets and are not added again. Original8378 unit identities and1015 integration identities remain exactly preserved. The added187 identities are33 new tests,148 existing related unit tests, and6 existing HTTP overload tests.

Identity digests below sort distinct full console test names and join with LF. Parsing removes CR and matches lines beginning with two spaces and Passed/Failed/Skipped followed by the test name and bracketed duration.

| Identity set | No trailing LF SHA256 | With trailing LF SHA256 |
| --- | --- | --- |
| Frozen RED/GREEN33 | bf5d588596768c69e8f4e47ec72dac3c3a658044953c1acb21c405907a9ff325 | not used |
| Final unit8559 | e914f329e19a9120a6e3e884bfd228b0006d7d37565c793502659657a1230acf | d10abffa892b3340eaac4ca812e5dc71fe966819bec6a3e6bcb00b5d01ced275 |
| Final integration1021 | dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2 | 914c030f43ec0508909c3445f7aee44e1a2c82b8f3ab5f1d25920603718f6c9b |
| Final union9580 | 74d74411bb34fc2fb5545a0a9caf4ae15db7bd47d6a9325468987fd8a47ce5d7 | a8717d092a8166f1bb0b251ac54ed999704b5b0fc116a14d80e916a0a492da52 |
| Preserved original unit8378 | 7f3dbe0ba41bcb8d81a5d7ddaaadc2812f8c836934428cf46cbdf3f9fdb9dc95 | 64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8 |
| Preserved original integration1015 | d9583c1a3aa9c1ca8aced1fcac5f845434e03ca9e7425241256255ac0b43f708 | 590de5b5abb60163c164a5a0ba45aad693a62fd112adde293d601fb2e270c620 |

## Verification selectors

Baseline unit selector (8378 identities preserved):

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.)
```

Baseline integration selector (1015 identities preserved):

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.)
```

Focused unit selector:

```text
(FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.)
```

Expanded unit selector:

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.)
```

Expanded integration selector:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.|FullyQualifiedName~CodingAgent.IntegrationTests.PromptMemoryAdmissionEndpointTests.)
```

## Commands, audit and Gates

Existing SDK: F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe.

Python: C:/Users/wands/AppData/Local/Programs/Python/Python312/python.exe. Commands were launched from PowerShell via Python subprocess with os.environ.copy() plus the explicitEnvironment data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json, never from a Node child environment. Sealed metadata helpers were not executed. Only existing SDK/cache/TEMP/artifacts locations were reused; no restore, alternate toolchain, TRX/rawlog/helper/archive root was created.

- Build: dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false.
- Tests: dotnet test the selected UnitTests/IntegrationTests csproj --no-build --no-restore -c Release --filter the exact selector above --logger console;verbosity=normal.
- Frozen selector: FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests; healthy selector restricts its HealthyBeforeDeadlinePreservesAdmissionContracts method.
- Audit: dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore.

Audit covered23 projects and retained23/23 cached-assets hashes before/after; zero reported vulnerable packages, source api.nuget.org. This is a cached-assets direct/transitive audit; feed freshness was **not independently attested**. NuGetAudit=true, NuGetAuditMode=all, NuGetAuditLevel=low, warnings-as-errors, locked restore, package mapping and trusted signers remain unchanged. A new clean isolated live restore remains a separate supply-chain acceptance activity.

The nine source Gates passed at09:47:00.441378-09:47:02.932414 UTC, all exit0/stderr0. They use the commands from the same directory's STATIC-GATES-FINAL.json with Python -B -W error -X utf8; this metadata is read as data, not executed. Publication additionally requires running the same nine Gates on the completed document before staging; those last execution results belong to the thread's publication evidence rather than a self-referential document checksum.

| Source Gate | stdout bytes | stdout SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 62 | 7cabe728170d974618a2989eb95f5e810577e7b0c2189a50e442603ac0baf200 |
| validate_dotnet_sdk_identity.py | 217 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 415 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 257 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 249 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 55 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 56 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 64 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 59 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Source text hygiene validated1731 files. SDK identity, NuGet boundary, production-validation shell, release shell, Replay preflight, release production gate, Kubernetes and Azure verifier checks were not weakened.

## Frozen paths and scope controls

Entry baseline:122/122 prior evidence paths matched. After repair,130/130 unchanged prior/related paths matched, including the three inherited untracked files excluded from edit/staging/publication. No CRM/user data, archive scan, cleanup, move or delete was attempted. The archive limit remains10,000,000,000 decimal bytes; current size/compliance is **UNATTESTED** because archive scanning/cleanup remains outside this continuation's allowed boundary. Active checkout/.git were not deleted; final GitHub-only local retention is not complete.

| Production source | Before SHA256 | After SHA256 |
| --- | --- | --- |
| F:/kakou/src/CodingAgent.Infrastructure/Agents/AgentPromptMemoryGate.cs | de4f2ce8a1443e8ec5e8822a5c184080054baadd10d85f07e770e71a42e1c2a8 | d35d21d1c62baa3c6daaff2209e59b70a46184dbe010b31407370608f945f0ad |
| F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIRequestBufferBudget.cs | f32066758764b9e1bb5a94f76ef3589f65e01a1f9aec532e771a88d9a9952aed | 4990860311f344dbb7c62155b56fcc0416835d14388e7cdb2a9bede5c1beb960 |
| F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIResponseBufferBudget.cs | fdf8b67b6fd4f384e55e39b27533104be3909a8764a45b9a2f60e679f640cd1d | bdc19b788d04899e9535349d340d06436474b9c98033bf148dd18a6cfdc3d038 |

| Unchanged related test | SHA256 |
| --- | --- |
| F:/kakou/tests/CodingAgent.UnitTests/AgentPromptMemoryGateTests.cs | 48098485224b54284e6548a3e09935f07a7ae83971156d3a09235205160b3576 |
| F:/kakou/tests/CodingAgent.UnitTests/OpenAIRequestBufferBudgetTests.cs | 79cb72b41d80b9e4c9db1a85b59f42c206e287851bbcd935c403f3693b7da608 |
| F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseBufferBudgetTests.cs | 31867c364fdaff094acc34c9f342e907cbb1658034838a15e09aa7aca20236f6 |
| F:/kakou/tests/CodingAgent.UnitTests/OpenAIRequestBufferZeroingTests.cs | ae6312b71c798dfcc683cdb29e25c10b497e5f6037ff15d54b7d2593dafb5c4d |
| F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseCopyBufferZeroingTests.cs | ec08b675dc18d62274fcb0ea6354b80ac3e3703e74cea333d41bf2bf9eafc3b6 |
| F:/kakou/tests/CodingAgent.UnitTests/OpenAIRequestBodyLimitHandlerTests.cs | 31049c8a88a2c037723279bdbefcf8c369d6e22959a59dc26c472c50bef7ff8e |
| F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseBodyLimitHandlerTests.cs | 9dbd16b4ca7da52ad17bc78b72ac520ec9805186f62e0ed7b5f5d7bd3c214c3f |
| F:/kakou/tests/CodingAgent.UnitTests/OpenAIAdmissionRejectionLockIsolationTests.cs | 8b4b4100c976f4eabfd8e7ac45ef7063671bda55fbbb18c551f123f5d445261a |
| F:/kakou/tests/CodingAgent.IntegrationTests/PromptMemoryAdmissionEndpointTests.cs | 22b71db6a0b26561fc5c9d91dd5d46d93408f300eb2802f58b22f856622076ce |

Inherited untracked files not edited, staged or published:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs:51c2e1e21c9ac0c4f63ea631c54d4f219810803f309c1853b18980f2bfe46f6b.
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs:7cb462b09179fff38c03ade6e124ba5cd3471baab89a97bc3520e12a747a3ce0.
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py:bd5d10f02191adad70d1bc7c8639d3aef948b059a4d898736bccf0d80c6bc4b8.

DurableCommandExecutorTests remains ReceiptStructure_-only. Inherited denied scopes are not reopened. Replay remains exactly: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

## Primary references actually read

- https://learn.microsoft.com/en-us/dotnet/api/system.threading.timer?view=net-10.0
  - Read 2026-09-17T09:13:40.558972+00:00-2026-09-17T09:13:41.035336+00:00; HTTPS200; 98835 bytes; SHA256 1a56dbc8d90ff96e1cb383439beeae0d9b649c9a279cc3e020c4ba620f5683c3. System timer callbacks execute on ThreadPool; busy pool may queue callbacks.
- https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.stopwatch.getelapsedtime?view=net-10.0
  - Read 2026-09-17T09:13:41.035336+00:00-2026-09-17T09:13:41.667728+00:00; HTTPS200; 60001 bytes; SHA256 1fa9e2a3fd317b4070c3b04c613eaa3e1f8ca48c39331cb36e7a2b228a6587e7. GetElapsedTime measures duration since/between GetTimestamp values.

The web tool returned no body; these official bodies were independently fetched with verified HTTPS, a2MiB bound and25s timeout. No unverified citation IDs or downloaded runtime dependency were introduced.

## Publication and acceptance boundary

Only the three gate sources, the frozen new fixture and this evidence document are intended for the scoped commit/push. A new substantive SHA gets at most4 GitHub API reads including its independent exact remote-ref check. No force push, repository/account/payment/settings/TLS change, interactive credential prompt, secret logging, new agent/task/checkouts or generated helper root is authorized here.

Round749 observation is CLOSED at4/4 reads: published5eed78aa1920be085eca535a2c766d7c90688120; run35201702000 completed/failure; the jobs request failed; check runs showed3 failures/6 skips with null diagnostics. Its execution-step count, failure reason and current account condition remain UNATTESTED. No repoll or extrapolation of round748's historical billing annotation as this round's cause is permitted.

Real GitHub execution and Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance are not established by this local repair. Keep the overall production-hardening goal ACTIVE and the stage conclusion **repository/local contract passed; live production acceptance pending**.
