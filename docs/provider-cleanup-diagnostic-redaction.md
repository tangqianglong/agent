# Provider transport-cleanup diagnostic redaction

Round755; local validation date 2026-09-17 UTC. Baseline commit: `7051bdc89ad31754096a56ddb695d001003bf907`.

## Defect and narrow production repair

The provider already treats transport disposal and logging failures as best effort. However,
its cleanup warning passed the original transport exception to ILogger. That transfers the
entire exception object to every enabled sink, not just the fixed rendered message. Messages,
inner exceptions, Data, HelpLink, Source, or custom rendering can contain provider-controlled
or sensitive data. The former fixed message was not an exception-redaction boundary.

The frozen fixture uses the actual AgentKernelFactory, Semantic Kernel/OpenAI client creation,
HttpClient, compatibility delegating handler, and LoggerFactory. Only the physical terminal
handler is replaced with a recording handler that deliberately throws a synthetic exception
on disposal. No network request occurs. Both cached-client shutdown and a completed factory
held across provider shutdown propagate that exception to the old warning. Two LoggerFactory
controls show that even a sink which throws has already received the original exception.
This is a demonstrated local logging disclosure path, not a claim of live credential loss,
a defect in SocketsHttpHandler itself, or a remote unauthenticated exploit.

The repair removes the exception argument and does not inspect its properties. Warning level,
category, event ID, fixed template, and rendered warning are unchanged. Its structured state
contains only OriginalFormat. It deliberately does not introduce a dynamic exception type,
message, stack, hash, model ID, endpoint, or credential field.

Both disposal paths retain their existing ownership: cached transports are disposed after
leaving the provider lock; late-created unpublished transports are disposed by their creating
path after shared waiters have been rejected. Repeated provider disposal remains idempotent.
A failing transport or logger does not suppress later transport cleanup. No retry, new task,
public API, configuration, package, cache policy, model-catalog behavior, or deadline is added.
A blocking or failing transport still cannot be guaranteed to release its external resources;
a blocking logger can still delay shutdown. This is not durable audit-delivery acceptance.

## Frozen regression coverage

Fourteen cases: two logger-forwarding controls, four healthy cleanup controls, and eight
adversarial cleanup cases. Cached/late creation and healthy/throwing sinks are crossed with
sensitive exception graphs or unrenderable exceptions. Tests check exact fixed log fields,
null exception arguments, zero custom-property/render reads, unchanged synthetic exception
graphs, two distinct real cached transports, exactly one cleanup per transport, one shared
late creation, rejected owner/joiner callers after shutdown, cache reuse, closed admission,
and zero physical sends. The explicit factory gate bounds only the fixture; it is not a
production scheduling or timeout guarantee.

The first fixture compile failed with two CS0246 errors (a missing abstraction namespace).
Before any behavioral RED, the using was added and the synchronous Throws delegate was made
an explicit Action. The first Python wrapper also emitted an unclosed-metadata-reader
ResourceWarning; subsequent wrappers read through pathlib and use strict warnings. Neither
is counted as behavioral RED. The corrected fixture is frozen before the production repair.
No fixture assertion, expected outcome, deadline, or fixture source is changed after its behavioral RED.

## Exact selected regression commands

Use the existing pinned SDK and approved process environment recorded in the existing
round700 NUGET-AUDIT-CACHED-ASSETS-FINAL.json metadata; it is data, not an executable helper.
Build UnitTests and IntegrationTests in Release with --no-restore, -m:1, and
-p:UseSharedCompilation=false. Test with --no-build --no-restore and console;verbosity=normal.
Do not invoke dotnet using the Node process environment. Reuse existing output, SDK, cache,
and TEMP; no new restore, TRX, raw-log, source-backup, helper, or output root is required.

Focused Integration selector:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProvider
```

Selected Unit selector (previous8794 selection retained, plus provider/lifecycle/routing):

```text
((FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBufferBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyBufferZeroingTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseBodyLimitHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIAdmissionRejectionLockIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.MemoryAdmissionDeadlineObservationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseHeaderOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyCancellationTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseCopyReturnDisposalTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAICompatibilityHandlerTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestContentCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestSendCopyLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIResponseAdmissionCancellationTests.)|FullyQualifiedName~CodingAgent.UnitTests.OpenAIRequestWriteTelemetryIsolationTests)|FullyQualifiedName~CodingAgent.UnitTests.AgentChatCompletionProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentChatCompletionProviderLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentModelRoutingSnapshotTests.
```

Selected Integration selector (previous1021 retained, plus provider diagnostics/lifecycle):

```text
((FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.|FullyQualifiedName~CodingAgent.IntegrationTests.PromptMemoryAdmissionEndpointTests.))|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderCleanupRedactionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderFallbackRedactionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderLifecycleIntegrationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentChatCompletionProviderLoggingBoundaryTests.
```

These are selected regressions, not full-suite evidence. The only newly authored cases are
14. Expanded selection can additionally include existing cases not in round754's selection;
those are not newly added tests. Focus, RED, and GREEN overlap and are not added to the union.
The DurableCommandExecutorTests selection remains ReceiptStructure_-only. Denied catalog,
Windows TLS, durable lease, browser/deadline, SQL revocation, archive, and other closed scopes
are not reopened. Known independently unresolved full-suite failures are not waived.

## Primary reference

Historical dotnet/runtime v10.0.0 LoggerExtensions.cs, not a latest-runtime claim:
`https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/Microsoft.Extensions.Logging.Abstractions/src/LoggerExtensions.cs`.
Read using verified HTTPS without redirects on 2026-09-17T12:04:50.988269Z; HTTP200;
27366 bytes; SHA256 `33da05f947734950bf28fcdbea3c744963cf05d27474727c3d038cd089703b39`.
Its logger.Log call explicitly forwards the exception separately from the formatted state.
The local LoggerFactory controls establish the behavior actually used by these tests.
No upstream code, extra dependency, or downloaded source copy was added.

## Preserved production and storage boundary

NuGet audit remains enabled for direct/transitive packages (true/all/low), warning-as-error,
locked restore and trusted signers unchanged. Cached audit results do not independently
attest feed freshness. Replay remains exactly:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

The inherited three protected untracked files, user/CRM files, .git, and active checkout
are not moved, deleted, staged, or published. Source version publication uses the existing
non-default branch without force push or release/signing/deployment. GitHub-only local
retention remains incomplete. Archive scan/cleanup remains denied and is not retried;
compliance with the 10,000,000,000-byte threshold remains UNATTESTED.

Round754's exact-SHA GitHub observation is CLOSED3/4: run35217713981 failed before any observed
job step because of the account billing/spending restriction annotation. This is neither
CI validation success nor an observation of this round's future commit. No account settings,
spending limit, billing, payment, TLS, or workflow changes are authorized by this repair.

## Validation evidence

All run times below are UTC on 2026-09-17. Builds have zero warnings/errors.

| Run | Start - end UTC | Exit | Passed / failed / skipped |
| --- | --- | ---: | --- |
| Pristine Integration build | 12:07:43.824985 - 12:07:52.075508 | 0 | build |
| Frozen RED14 | 12:07:52.075508 - 12:07:55.351807 | 1 | 6 / 8 / 0 |
| Repaired Integration build | 12:10:25.171065 - 12:10:45.542713 | 0 | build |
| Repaired Unit build | 12:10:45.542713 - 12:10:57.560753 | 0 | build |
| Same GREEN14 | 12:10:57.560753 - 12:11:00.083797 | 0 | 14 / 0 / 0 |
| Focused Integration64 | 12:11:00.083797 - 12:11:01.757306 | 0 | 64 / 0 / 0 |
| Selected Unit8869 | 12:12:49.044479 - 12:13:30.487612 | 0 | 8869 / 0 / 0 |
| Selected Integration1085 | 12:13:30.495626 - 12:14:11.004318 | 0 | 1085 / 0 / 0 |

RED14 and GREEN14 use the same frozen fixture SHA256
`93b2bab7572cc68977b4a82369629cbf4e93c6f4b4db607028172afd4ce011a1` (11400 bytes).
Its pre-compilation-correction hash was `ff539d817d81e4328e45c41df3e497798659e9dd1892a9184188f37a14af2c79`;
failed-build stdout SHA256 `db87ec896f31b3cac77d1141a046d682dd7405eeb19952133b3725c808c16382`.
The behavioral RED occurred only after the successful pristine build. The fixture is unchanged
across RED, GREEN, focus, and expanded regression.

Sorted distinct test identities are the console names after removing CR, with UTF8/LF
separators and no final LF. The RED/GREEN14 identity hash is
`9fb797c2f79ca43e7aaf16247f6c870c6d9f7bafaf536b9c1a8cfa8bfa78e347`; the six passing pristine controls hash to
`b25674d776b2fe787f8191610e930d9537ba01ef234e7884f1a5eff7a962809e`.

| Set | Count | Identity SHA256, no final LF |
| --- | ---: | --- |
| Focused Integration | 64 | `d57ae048de2be7de7a33807322680b79994515f5dc8f9c596f21dfa99fb80891` |
| Selected Unit | 8869 | `ec362cc8f890f37964f13e02e3a91a89c1868301f9088ce796e1a11938ddd280` |
| Selected Integration | 1085 | `90d2e4ea6a2447e946e4a6be8658b8a2fafaa3b1a7a881e79bc473b26aad7ebf` |
| Selected union | 9954 | `b2134d75cee18091de4ec553847d8d9c7a846e7d29ef0ccace3d8a4f61d7bc83` |
| Previous Unit preserved | 8794 | `231e03dcfbd739f0eb946eeb89290a889b9b4265a32afaca47e40cc81ebc5c80` |
| Previous Integration preserved | 1021 | `dbf4b51c49fb56d50a2ca09a4fb828bdb87fe028414f585b12e0ebaef37ca1c2` |

All 9815 prior selected identities remain. Exactly139 newly selected identities comprise
14 newly authored cases and125 existing provider/lifecycle/routing cases. These are not139
new tests. Focus/RED/GREEN are not counted again. Final-LF identity hashes are
Unit `10b97916949480841319277f807309e17146ea974984e4e41dc5265abc580a39` and
Integration `87a7a91c5d03cd55780522a840b1392d7ea1fef32ee0a284fbf87776cc7d8d25`.

| Run | stdout bytes | stderr bytes | stdout SHA256 |
| --- | ---: | ---: | --- |
| Pristine Integration build | 3734 | 0 | `e84443b1f90448426eec4982ceb2afa0ec6b41efe6acb2a4de9088980e21808a` |
| Frozen RED14 | 26957 | 2006 | `cc128e6c0a7615d4f3a0dafccd64ad896fa9922d594752ad39336ec081a873a0` |
| Repaired Integration build | 3734 | 0 | `a54671f2b687782ac97c187cc757f963c5c67e99af9e2126dbb49ea922d79758` |
| Repaired Unit build | 2437 | 0 | `d1cf30ea3c92e2b1b509c0420284dab3cae781fd4e447a8a2993a0bad0ce3595` |
| Same GREEN14 | 3830 | 0 | `d0369366226f1f633c58b5f634869f6a1861152974454b0ad8273ad7b200c290` |
| Focused Integration64 | 12445 | 0 | `1e1b0c43bf79c4b22049975366598ca103319727fab1abb01a4ceb3be61c1964` |
| Selected Unit8869 | 1582173 | 0 | `ab110d56c099790c4755a0ca756e4fa5fcde763671ed41bf02d170abb44730f1` |
| Selected Integration1085 | 291870 | 0 | `fdcd3a40882e35a6061802331a2bb7bb82c09767c581847c76f176b63c540931` |

Cached NuGet direct/transitive vulnerability audit ran 12:13:13.567732 -
12:13:16.914995 UTC, exit0,23 projects,0 reported vulnerable packages or problems.
All23 cached assets matched their prior hashes before and after. stdout5609 bytes,
stderr0 bytes; SHA256 `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`.
Feed freshness is not independently attested. No restore or trust/audit relaxation occurred.

Nine source Gates ran 12:13:16.914995 - 12:13:19.236280 UTC:
text hygiene, SDK identity, NuGet restore boundary, production-validation shell, release shell,
Replay preflight, release production gate, Kubernetes production contract, and Azure verifier
runtime contract. All9 exited0 with stderr0. Commands retain strict Python -B -W error -X utf8.

| Gate | stdout SHA256 |
| --- | --- |
| validate_repository_text_hygiene.py-FINAL-R2 | `c92e07421fa2819b10926d62f138e5d015985a5106c0c17d5b7bfaf467d26c9a` |
| validate_dotnet_sdk_identity.py-FINAL-R2 | `66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3` |
| validate_nuget_restore_boundary.py-FINAL-R2 | `f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e` |
| validate_production_validation_job_shell_contract.py-FINAL-R2 | `79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef` |
| validate_release_workflow_shell_contract.py-FINAL-R2 | `4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18` |
| validate_replay_contract_preflight.py-FINAL-R2 | `90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45` |
| validate_release_production_gate.py-FINAL-R2 | `3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7` |
| validate_kubernetes_production_contract.py-FINAL-R2 | `384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a` |
| validate_azure_key_vault_verifier_runtime_contract.py-FINAL-R2 | `ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566` |

The unchanged150-entry manifest matched150/150 after the source and fixture change.
The two edited/new executable-source hashes are:
- Provider before: `118b6d33359ae4631ee1bf5740eb0407bc88aef182dfb58ccf467bcea08f040c`
- Provider after: `d84c921ca0d1d71aaf89e379b6eb8035fb3107516229da3bbd9fccb918b3485d`
- Frozen fixture: `93b2bab7572cc68977b4a82369629cbf4e93c6f4b4db607028172afd4ce011a1`

The three selector SHA256 values (exact UTF8 text, no trailing LF) are:
- Focus: `4998f0a75210003984bef215800cd50f9a5de59141c3a48e893db03cceb8fd76`
- Unit: `9fb06aa2e773dc3637fc74047ea836ff2b2cb560b3822402d9926de3d57caa52`
- Integration: `4b917b1e1485f65d07a39615c8354103287817f9649d53276dcd0a3226a6166c`

Completed-document Gates, exact staging review, normal publication, independent remote-ref
verification, and the bounded new-SHA CI observation are separate post-document steps. They
must be performed before claiming this revision published; their future outcome is not
invented by this pre-publication evidence document.


Stage boundary (targeted local contracts only):
**repository/local contract passed; live production acceptance pending**.
Actual GitHub execution, Azure, Kubernetes, SQL, OIDC, Sigstore, GHCR and other live acceptance
requirements remain pending; source publication is not production acceptance.
