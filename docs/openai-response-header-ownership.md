# OpenAI received-response ownership during header evaluation

Date: 2026-09-17. Round751. Base commit: 7ceb787134367bd697b83f8af0fc04f809ae803b. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

## Verified gap and minimal repair

F:/kakou/src/CodingAgent.Infrastructure/Agents/OpenAIResponseBodyLimitHandler.cs previously took ownership of a received response, then evaluated Content-Length before entering its resource-cleanup try/catch. That getter is not merely a stored scalar: HttpContentHeaders can ask HttpContent to calculate the length, invoking the virtual TryComputeLength implementation. A custom/composed provider content implementation can throw there. The caller never receives the response, and the previous handler did not dispose it.

The frozen new tests reproduced this at the actual HttpMessageInvoker/DelegatingHandler boundary without a network provider: all12 exceptional cases preserved the primary exception but left response DisposeCount at0 instead of1. This establishes an in-process response/content ownership leak; it is not a live socket-leak measurement or a claim that a remote header alone executes arbitrary managed code.

The repair moves response.Content access and Content-Length evaluation into the existing cleanup boundary. Declared/computed oversize rejection now uses the same catch cleanup, so disposal is attempted once rather than adding another catch around an already-disposed response. A successful wrapped response still transfers to the caller; every local failure before transfer goes through best-effort lease and response cleanup, then rethrows the original exception.

No public constructor, exception type/message, rejection telemetry, limit, admission ordering, full-reservation rule, copy/zeroing/lifetime algorithm or dependency changed. Content-Length is still untrusted: successful responses reserve the full configured limit. Hostile Dispose exceptions cannot mask the primary failure. Best-effort disposal cannot guarantee release by arbitrary content that refuses cleanup.

## Frozen RED/GREEN evidence

Fixture: F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseHeaderOwnershipTests.cs.
Frozen SHA256: 0016a19255291e1c437a2b813876a9d3edd3cb23b69cc6aa842dd2fd8ce67c39.

- 12 exceptional cases: InvalidOperationException, IOException and OperationCanceledException, each crossed with normal/throwing content disposal and free/fully occupied process budget. Assert exact primary exception object, one length calculation, zero body serialization, unchanged reservation, zero waiters, one response disposal attempt and one content disposal attempt. Afterwards release the unrelated holder and acquire the full budget again.
- 3 successful controls: declared, computed and unknown lengths; preserve response identity, body bytes and headers, retain the full8-byte reservation for a4-byte body until disposal, then release it.
- 4 rejection controls: declared/computed9-byte length, normal/throwing disposal, maximum8 bytes, and fully occupied budget. Reject with the original typed size-limit decision before admission and dispose exactly once.

Pristine production source SHA256: 204e5bab3a609990991f7ec5a0848953a81576f1125b6db20e617c474c0237d0.
Repaired source SHA256: 0cb61823d5854351bb81ecb3a524ffab39a210ee5db101f3220df86ffc8c8ca7.
The same fixture bytes were used before and after the source-only repair. No fixture changes followed the first build. There were no compilation failures in this round.

| Run (UTC, 2026-09-17) | Exit | Passed | Failed | Skipped |
| --- | --- | --- | --- | --- |
| Pristine solution build10:14:25-10:15:12 |0| n/a | n/a | n/a |
| Pristine healthy controls10:15:12-10:15:19 |0|7|0|0|
| Frozen RED10:15:19-10:15:22 |1|7|12|0|
| Repaired solution build10:25:39-10:26:07 |0| n/a | n/a | n/a |
| Same frozen GREEN10:26:07-10:26:10 |0|19|0|0|
| Related unchanged/new tests10:26:10-10:26:17 |0|224|0|0|
| Expanded unit regression10:30:32-10:31:16 |0|8666|0|0|
| Unchanged integration regression10:31:16-10:32:13 |0|1021|0|0|

Both solution builds had0 warnings and0 errors. RED failed at fixture line49: expected response DisposeCount1, actual0; the preceding identity/body/budget assertions passed. The failing fixture's finally block independently disposes the deliberately hostile test response, so RED itself does not retain its test resource.

An initial inspection command used a Windows rg wildcard as a literal path and returned exit1 (invalid filename). It was corrected to directory-plus-glob inspection before the fixture was written; it is not behavioral RED or a validation result. The web tool returned no usable bodies; official source references below were independently fetched with verified TLS. No other failed verification attempt occurred in this round before publication.

## Regression identity and reproduction

9687 distinct selected tests passed:8666 unit plus1021 integration. This is **not the full repository suite**. The entire previous8559-unit/1021-integration set was retained by matching identities, not merely by comparing counts. The107 additional unit identities are19 new tests and88 existing related tests from response-copy cancellation/lifetime/return-disposal and compatibility handlers. DurableCommandExecutorTests remains ReceiptStructure_-only.

Identity calculation: remove CR from console output, parse terminal Passed/Failed/Skipped result lines, reject duplicate identities and any failed/skipped result, sort unique names, then hash UTF8 with LF separators. The no-final-LF and with-final-LF conventions are explicitly separate. No summing of overlapping focused/RED/GREEN/regression runs is used.

| Identity set | SHA256, no final LF | SHA256, with final LF |
| --- | --- | --- |
| Frozen19 RED and GREEN | eca97dfb5b35a087b19dbaec1289ee0e4f9581dc8c903c36aaa718a3d20e107b | not used |
| Focused224 | 83301539370cef9346ad3e56ec7e44ee9fa733ca4fd773c2e03ff6599178c9e4 | not used |
| Previous8559, preserved exactly | e914f329e19a9120a6e3e884bfd228b0006d7d37565c793502659657a1230acf | d10abffa892b3340eaac4ca812e5dc71fe966819bec6a3e6bcb00b5d01ced275 |
| Expanded8666 | 29f0572676e20250307a11fcff4ccf4633e0dd8ab2abd6406bd8a826806562ca | 5c411ad321f44b7c2209cf29acfcb68c50cd117b85512b8b8c0e7308d5b5fa68 |
| Integration1021, unchanged | dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2 | 914c030f43ec0508909c3445f7aee44e1a2c82b8f3ab5f1d25920603718f6c9b |
| Distinct union9687 | 52dcbf757b78e241e2f8d2ce5a4467783dc54e5cf03a18878db9da1b975bf6cc | 9df0159fb62d762c6a53a7ec706d4fc657ff4ca16fc12617b44710573c5aee88 |

The previous8559/1021 selectors are the fourth/fifth text fences in F:/kakou/docs/memory-admission-grant-deadline.md (document SHA2569924709f1f54f10e6fe0906eee6e41db46e71acfdd7303a0520104e8b4797ee6). Their selector hashes remain75cb8c4342e2e34abd6f18bfb49a26ccf59d1ebf1f7bbaf46c4b83e0362bab20 and4e691cd6844ff1238623f544d4db6942fe0320d6886216331441261b0287e361.

First text fence below: focused224 selector.

```text
(FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAICompatibilityHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.)
```

Second text fence: expanded8666 unit selector, SHA256e8a4e1cf7759fe50f4fb7548f149baa552da878d327048e3bea3e9d1d95279f2.

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAICompatibilityHandlerTests.)
```

Third text fence: unchanged1021 integration selector, SHA2564e691cd6844ff1238623f544d4db6942fe0320d6886216331441261b0287e361.

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.|FullyQualifiedName~CodingAgent.IntegrationTests.PromptMemoryAdmissionEndpointTests.)
```

Commands use the existing .NET10.0.400 toolcache and the existing explicit environment read as JSON data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. Python inherits the native process environment, then overlays explicitEnvironment. No dotnet process is launched from the Node child environment and no sealed helper is executed.

```sh
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <unit-or-integration-project> --no-build --no-restore -c Release --filter <exact-selector> --logger "console;verbosity=normal"
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Unit stdout SHA256: cc231e434af80dd411566ada78e4ac9fb6ea45f90c3eac513a537701afed3c16;1534861 bytes; stderr0 bytes.
Integration stdout SHA256: 0ac59a259e6e7edc6a6e3bda4990b32498029723c6580849f3641b44b9b8397e;277815 bytes; stderr0 bytes.

## Supply chain and Gates

Cached NuGet direct/transitive audit10:31:10-10:31:13 UTC exited0:23 projects,0 reported vulnerabilities; all23 project.assets.json hashes matched the established baseline before and after. Audit stdout SHA256031c0bcc5c55ca748e87c9b1efbb6f42577e09570eabe7b581f0d3aace3ead7e. **Vulnerability-feed freshness was not independently attested.** This cached result is not a substitute for fresh restore/audit in real CI. NuGetAudit=true, mode=all, level=low, warnings-as-errors, locked restore and trusted signers remain unchanged.

Nine source Gates ran10:31:13-10:31:21 UTC and all exited0. Each invocation uses Python -B -W error -X utf8 and the unchanged command arguments from the existing STATIC-GATES-FINAL.json metadata; metadata is data only.

- tools/ci/validate_repository_text_hygiene.py
- tools/ci/validate_dotnet_sdk_identity.py
- tools/ci/validate_nuget_restore_boundary.py
- tools/ci/validate_production_validation_job_shell_contract.py
- tools/ci/validate_release_workflow_shell_contract.py
- tools/ci/validate_replay_contract_preflight.py
- tools/ci/validate_release_production_gate.py
- tools/ci/validate_kubernetes_production_contract.py
- tools/ci/validate_azure_key_vault_verifier_runtime_contract.py

Text hygiene covered1732 files before this new document was added. Re-run all nine Gates on the completed document before staging/publishing; record their actual results in the continuation evidence. No pass is substituted for skipped live acceptance.

## Unchanged-content and storage boundary

At entry135/135 inherited manifest entries matched. After the repair, all139 entries (the original135 plus four newly included existing test files) matched. The response handler is the only existing file changed; the fixture and this document are new repository files.

- F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseCopyCancellationTests.cs: f6a0f64410d918ea4c50379e8316a8fbc738707d6007be0573a4fdca960f5c41.
- F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseCopyLifetimeTests.cs: 2df3dedd9a28180f8d72c330b26ede19adc5fb9482723974bb2f59bfd28d1171.
- F:/kakou/tests/CodingAgent.UnitTests/OpenAIResponseCopyReturnDisposalTests.cs: d3a5889ae9b013491c81a3d86d86ba1d43dab9c02affac2b2bbb7cae68fbd54f.
- F:/kakou/tests/CodingAgent.UnitTests/OpenAICompatibilityHandlerTests.cs: b95ded87af9e1e66d14085bd65ba9273fced966f72edccd5b48175e0393acf91.

The three inherited untracked files remain unedited, unstaged and unpublished:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs:51c2e1e21c9ac0c4f63ea631c54d4f219810803f309c1853b18980f2bfe46f6b.
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs:7cb462b09179fff38c03ade6e124ba5cd3471baab89a97bc3520e12a747a3ce0.
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py:bd5d10f02191adad70d1bc7c8639d3aef948b059a4d898736bccf0d80c6bc4b8.

No user/CRM file, archive, active checkout or .git was moved/deleted. The10,000,000,000-decimal-byte archive threshold is unchanged; archive scan/cleanup remains denied and size/compliance UNATTESTED. There is no new output/cache/helper/archive/backup root, agent, task or checkout. Existing build/cache/TEMP/artifact paths were reused without restore, TRX or raw-log output. Final GitHub-only local retention remains incomplete.

All inherited denied scopes remain closed. No durable lease, token/fencing/finalization or Replay implementation changed. Replay remains exactly: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

## Official primary references actually read

- https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/Headers/HttpContentHeaders.cs
  - Read 2026-09-17T10:13:11.461825+00:00; HTTPS200; 4770 bytes; SHA256 5dcd41c7acd3353ed67eae5b725d1c967aec80b53a3e0300a1aa9c3e2a37b018.
- https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/HttpContent.cs
  - Read 2026-09-17T10:13:11.910417+00:00; HTTPS200; 49940 bytes; SHA256 cffc1702afdd8ad2a3f74ec7848d400e3910fa200470674b612e95dd423cb46d.

HttpContentHeaders.cs lines34-69 show deferred computation through GetComputedOrBufferLength; HttpContent.cs lines565-588 show the TryComputeLength virtual call and disposed-content check. These version-tagged .NET10.0.0 sources explain the boundary; they do not attest installed runtime-file identity. Independently fetched with verified TLS, no redirects,2MiB response cap and25s timeout, after the web tool supplied no usable body. No third-party runtime dependency or unverified citation was introduced.

## Publication and acceptance boundary

Only the response handler, frozen new fixture and this document are intended for the scoped commit/push. Require independent exact remote-ref verification. A new substantive SHA has at most4 GitHub API reads, verified TLS, no redirects,2MiB bounded responses, memory-only credentials and no interactive prompts, force push, settings/billing/payment/TLS changes.

Round750 observation remains CLOSED at4/4 reads, for SHA7ceb787134367bd697b83f8af0fc04f809ae803b. Its production-ci run35207903296, attempt1, suite95349167809 was completed/failure; the9 observed jobs had zero steps,3 failed and6 skipped. Job105158087605, Repository production validation, had the annotation: "The job was not started because recent account payments have failed or your spending limit needs to be increased. Please check the 'Billing & plans' section in your settings". It does not distinguish payment failure from spending-limit restriction. Do not repoll that SHA or treat its annotation as independently established for a future SHA. Round749 remains CLOSED with its cause/step count UNATTESTED.

Real GitHub execution and Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain outstanding. This round is verifiable repository progress, not a completed production-hardening goal. Keep the overall goal ACTIVE and the stage conclusion **repository/local contract passed; live production acceptance pending**.
