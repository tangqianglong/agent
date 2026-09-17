# OpenAI admitted request-content custody

Date: 2026-09-17. Round752. Base commit: f4fa5c932de18eb89db53e6d6ef220d0eaf3edaf. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

## Verified gap and minimal repair

F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIRequestBodyLimitHandler.cs materializes and admits a bounded body, pins its owned replacement, publishes it to request.Content, then disposes the external source content. That disposal can invoke a reentrant callback which assigns another content object or null to the same request. Previously, the handler still called downstream transport even though the content it admitted was no longer the dispatched content. Normal request disposal also could not reclaim the detached owned buffer. A downstream composed handler could likewise detach the content during a send and strand its reservation.

The frozen tests reproduce this with an actual HttpMessageInvoker/DelegatingHandler boundary and controlled in-process HttpContent implementations; no network provider is contacted. The replacement body is32 bytes against an8-byte request limit. This is a composed managed-content boundary, not a claim that remote headers execute arbitrary managed code or that arbitrary concurrent mutation of HttpRequestMessage is now safe.

After source cleanup and the existing cancellation/disposal checks, require ReferenceEquals(request.Content, sendingContent) immediately before downstream dispatch; otherwise throw InvalidOperationException with a fixed message containing no body data. In the existing outer finally, best-effort dispose sendingContent only when it has been detached, before CompleteSend releases the send pin. Never dispose the substituted caller-owned content. Existing send/copy pins continue to prevent early zeroing and budget release until physical settlement. Still-attached content preserves its content-owned lifetime until caller disposal, including failed or cancelled sends.

No public constructor, dependency, body limit, admission budget/order, copy algorithm, zeroing algorithm, durable lease, token/fencing/finalization or Replay implementation changed. Cancellation retains precedence after source cleanup; downstream primary failures remain unchanged. This deliberately does not wrap or synchronize HttpRequestMessage, prohibit an arbitrary downstream handler from mutating it after entry, or force termination of a physical operation that never settles.

## Frozen RED/GREEN evidence

Fixture: F:/kakou/tests/CodingAgent.UnitTests/OpenAIRequestContentCustodyTests.cs.
Frozen fixture SHA256: 62d4e9050f81fbf9c976a531a20ad74e85ea343261c41fa02d9236ee4fc18e8d.
Pristine production source SHA256: c370d4fae2fe2f63f71f91924456cba58f3678f9f6483f712e59dbcaab1c6eea.
Repaired production source SHA256: ba510d48efb660b45ca166d2dba84c6c95faf715421474edb72969c01faa9bf2.

The same fixture bytes were used throughout. No fixture edits or compile failures occurred after the first creation. The pristine build and six healthy controls passed before behavioral RED; production-only changes then made the same26 identities GREEN.

- 8 source-cleanup substitution cases: null/oversized replacement crossed with normal/throwing source disposal and cancellation/no cancellation. Require zero downstream dispatch, expected cancellation or custody rejection, zero reserved bytes, cleared storage, closed owned content, untouched substitute and successful full-budget recovery.
- 12 downstream-detachment cases: success/fault/cancel crossed with a separate active physical copy/no copy and null/oversized replacement. Require no premature erasure or release during the send; after send settlement reject new copies while an existing copy remains pinned; release/zero only after all physical pins settle. Preserve original send outcome and leave the substitute untouched.
- 6 healthy controls: success/fault/cancel crossed with normal/throwing source disposal, with no replacement. Retain the body and reservation until the caller disposes its request.

The fixture independently releases controlled sends/copies, cancels waiters, waits for physical settlement and disposes the original owned content even when pristine RED assertions fail. RED did not intentionally leave outstanding work or detached reservations behind.

| Run | Start UTC 2026-09-17 | End UTC | Exit | Result |
|---|---|---|---:|---|
| Pristine solution build | 10:50:32.709163+00:00 | 10:51:03.566872+00:00 | 0 | 0 warnings/errors |
| Pristine healthy controls | 10:51:03.566872+00:00 | 10:51:07.272089+00:00 | 0 | 6 passed;0 failed/skipped |
| Frozen behavioral RED | 10:51:07.272089+00:00 | 10:51:09.996926+00:00 | 1 | 6 passed;20 failed;0 skipped |
| Repaired solution build | 10:53:01.982141+00:00 | 10:53:04.948895+00:00 | 0 | 0 warnings/errors |
| Same frozen GREEN | 10:53:04.948895+00:00 | 10:53:07.944603+00:00 | 0 | 26 passed;0 failed/skipped |
| Focused regression | 10:53:07.944603+00:00 | 10:53:14.991557+00:00 | 0 | 222 passed;0 failed/skipped |
| Expanded selected unit regression | 10:57:49.403901+00:00 | 10:58:31.969291+00:00 | 0 | 8730 passed;0 failed/skipped |
| Unchanged selected integration regression | 10:58:32.003556+00:00 | 10:59:28.535329+00:00 | 0 | 1021 passed;0 failed/skipped |

Pristine RED failed on dispatch count1 instead of0, cancelled replacement retaining4 reserved bytes instead of0, detached completed sends retaining all4 secret bytes instead of clearing, and detached content accepting new copies while a prior physical copy remained active. These were runtime assertions, not discovery or compilation failures.

Test identities are the sorted unique console test names, extracted after CR removal using the pattern below. SHA256 uses UTF8, LF between names and **no final LF**, unless explicitly labeled otherwise. Duplicate names, missing baseline identities, failures and skips all reject the regression result.


after CR removal: ^  (Passed|Failed|Skipped) (.+?) \[[^\n]*\]$

| Set | Distinct identities | Identity SHA256, no final LF |
|---|---:|---|
| Pristine healthy controls |6|d968fe62c459c9bce92d1ca0fc75f6e21b875140084f6c0ff49dca699a03ac2d|
| Frozen RED and GREEN |26|ac3010f9fa039d31cab8f02809a7b700d58e38689b2e36194f7af0cd3cb30f71|
| Focused |222|ea99c81162790f532edc401e9a14e0ee72423561a2dcfc3c2972b04b0087f4eb|
| Expanded unit |8730|da1c2789f8bfefdf6b848cd2a21754e99dccea6a4c3c919fe4b6695e5cdc2851|
| Integration |1021|dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2|
| Final disjoint union |9751|c62c0bec28c1f4c295d17eb589602aa59ba0a05aec7a0dc037f25df4c96e9896|

All8666 previous unit identities are preserved: 29f0572676e20250307a11fcff4ccf4633e0dd8ab2abd6406bd8a826806562ca. All1021 previous integration identities are preserved: dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2. The expansion adds64 distinct identities:26 from the new custody fixture and38 from the unchanged existing send/copy-lifetime class. No prior selected identity is removed. The previous9687-identity union is preserved; the final9751 count includes each identity once and does not add RED, GREEN or focused executions again. This is selected regression, **not the full repository suite**. DurableCommandExecutorTests remains ReceiptStructure_-only.

Final-LF convention comparison: unit8730=bad26e72bc560df6cfa0624e8903359088d59da7dbf5852c3eb128e4f4a8537b; integration1021=914c030f43ec0508909c3445f7aee44e1a2c82b8f3ab5f1d25920603718f6c9b; union9751=a3e76774f7899e54f258759e94785b7c501e9fa79840984361e570462482f295.

| Run | Raw stdout SHA256 |
|---|---|
|Pristine build|9320b1103e6c35f2bb564a6861f693808c4ad6e1b13daf7c27c164aaf27f6c7e|
|Pristine healthy6|34bc4252e86ad65c2bcc3926b54599ccda5689260b8d7d38b716d13ff555453d|
|Frozen RED26|709c50c21bde50d98a35cec7fcb14ad9ca0e1b36bdb7333aca20acfd7039ecbb|
|Repaired build|baa238c994bb02b3eb54548a6fc2994974ab055d612e90d779d132c6840fb939|
|Frozen GREEN26|77e3835a67c0f7eecc621e8557120fe2d6f5475aebfc4b139c1199587e0f0d8f|
|Focused222|75570f085aa566b7d601588a3a033d43792eac63ccc2e0a134d56a62c26bed9a|
|Unit8730|ca34b7e3f9797e8607f4fb10027558cdfa15b2975109a1f45a720db48ecf36b6|
|Integration1021|aea893c6e4db852f9021a1c45d3209864500a0a69fa36fddbc393ff4c8902a02|

Unit stdout1556196 bytes; integration stdout279593 bytes; stderr0 bytes for each expanded test run. Console output is captured in memory, not a new raw-log/TRX artifact root.

## Exact selectors and commands

Frozen selector: FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.
Pristine healthy selector: FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.Healthy_

Focused selector SHA256: b4fb367a87ceb411b4d22fa27dfc8293f0ad8db8ae4c0c4b0ae10bead9a393d4.

```text
(FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.)
```

Expanded unit selector SHA256: 3890d57e1be99d4b7c3c50c1a967a155ddf89ad79d35b14c724c496e503f4a8d.

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAICompatibilityHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.)
```

Unchanged integration selector SHA256: 4e691cd6844ff1238623f544d4db6942fe0320d6886216331441261b0287e361.

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.|FullyQualifiedName~CodingAgent.IntegrationTests.PromptMemoryAdmissionEndpointTests.)
```

Commands run with working directory F:/kakou, the existing .NET10.0.400 toolcache, and the existing explicitEnvironment read as JSON data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. Python inherits the native process environment then overlays those fields. No dotnet process is launched from the Node child environment, and no sealed helper is executed.

```sh
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <unit-or-integration-project> --no-build --no-restore -c Release --filter <exact-selector> --logger "console;verbosity=normal"
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

## Supply chain and source Gates

Cached NuGet direct/transitive audit ran2026-09-17T10:58:27.349319+00:00 through10:58:29.457774+00:00 and exited0:23 projects,0 reported vulnerable packages,0 problems. All23 established project.assets.json hashes matched before and after. Audit stdout5609 bytes, stderr0 bytes, SHA256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. **Vulnerability-feed freshness was not independently attested.** Cached output is not a substitute for fresh restore/audit in real CI. NuGetAudit=true, mode=all, level=low, warnings-as-errors, locked restore and trusted signers remain unchanged.

All nine source Gates ran2026-09-17T10:58:29.460374+00:00 through10:58:31.769823+00:00 and exited0. Each uses Python -B -W error -X utf8 and unchanged arguments read as data from the established STATIC-GATES-FINAL.json metadata.

- F:/kakou/tools/ci/validate_repository_text_hygiene.py
- F:/kakou/tools/ci/validate_dotnet_sdk_identity.py
- F:/kakou/tools/ci/validate_nuget_restore_boundary.py
- F:/kakou/tools/ci/validate_production_validation_job_shell_contract.py
- F:/kakou/tools/ci/validate_release_workflow_shell_contract.py
- F:/kakou/tools/ci/validate_replay_contract_preflight.py
- F:/kakou/tools/ci/validate_release_production_gate.py
- F:/kakou/tools/ci/validate_kubernetes_production_contract.py
- F:/kakou/tools/ci/validate_azure_key_vault_verifier_runtime_contract.py

Re-run all nine Gates on this completed document and verify the scoped diff/hashes before staging; record those actual results in the continuation evidence. Repository contract checks do not replace real GitHub jobs or live Azure/Kubernetes acceptance.

## Unchanged-content and storage boundaries

At entry142/142 inherited manifest entries matched. After repair all143 entries (the inherited142 plus the newly included existing send/copy-lifetime fixture) matched. The request body handler is the only existing file changed. The custody fixture and this document are new repository files.

The unchanged existing F:/kakou/tests/CodingAgent.UnitTests/OpenAIRequestSendCopyLifetimeTests.cs has SHA256 6f5523c4b863bd689bba05c3084441531d43f3c1b492792a4433181eef5852f1.

These inherited untracked files remain unedited, unstaged and unpublished:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs:51c2e1e21c9ac0c4f63ea631c54d4f219810803f309c1853b18980f2bfe46f6b.
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs:7cb462b09179fff38c03ade6e124ba5cd3471baab89a97bc3520e12a747a3ce0.
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py:bd5d10f02191adad70d1bc7c8639d3aef948b059a4d898736bccf0d80c6bc4b8.

No user/CRM file, archive, active checkout or .git was moved/deleted. The archive threshold stays10,000,000,000 decimal bytes; archive scan/cleanup remains denied and size/compliance UNATTESTED. No new output/cache/helper/archive/backup root, agent, task or checkout was created. Existing build/cache/TEMP/artifact paths were reused without restore. Final GitHub-only local retention remains incomplete; this round does not claim it has been achieved.

All inherited denied scopes remain closed. Replay remains exactly: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

## Official primary reference actually read

https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/HttpRequestMessage.cs

Read2026-09-17T10:48:56.543592+00:00; HTTPS200;7166 bytes; SHA256 0cac1dad528a7f7ab1efa896fa86712d8ad33734d1c213f091965cf00abc99c4. Lines62-83 show that Content returns the current _content field and the setter checks request disposal then replaces _content, permits null, and does not dispose the previous content. This version-tagged .NET10.0.0 source explains the ownership boundary; it does not attest installed runtime-file identity. It was independently fetched with verified TLS, no redirects, a2MiB response cap and25s timeout. No new runtime dependency was added.

## Publication and acceptance boundary

Only the request handler, frozen custody fixture and this document belong in this scoped commit/push. Require independent exact remote-ref verification. A new substantive SHA has at most4 GitHub API reads with verified TLS, no redirects, bounded responses/timeouts, memory-only credentials and no interactive prompts, force push or settings/billing/payment/TLS changes.

Round751 observation remains CLOSED at4/4 reads for SHA f4fa5c932de18eb89db53e6d6ef220d0eaf3edaf. Its production-ci run35211368430, attempt1, suite95358791969 was completed/failure;9 observed jobs had zero steps,3 failed and6 skipped. Job105169403403, Repository production validation, had the annotation: "The job was not started because recent account payments have failed or your spending limit needs to be increased. Please check the 'Billing & plans' section in your settings". This does not distinguish payment failure from spending-limit restriction. Do not repoll that closed SHA or claim its annotation is independently established for the new SHA. Round750 and earlier closed observations also remain closed.

Real GitHub execution and Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain outstanding. This round is verifiable repository progress, not completion of the production-hardening goal. Keep the overall goal ACTIVE and the stage conclusion **repository/local contract passed; live production acceptance pending**.
