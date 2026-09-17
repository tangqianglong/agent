# Validation command-result ownership (round740)

Recorded execution date: 2026-09-17 Asia/Shanghai. All measured intervals below are UTC on 2026-09-17. Baseline: 1b12fbe7eb6c48ed64afd4f6e26158c79cced93a; branch codex/sql-fixture-cleanup-reliability.

**This bounded change: repository/local contract passed; live production acceptance pending.**

**Overall: repository/local contract NOT passed; live production acceptance pending.** Selected tests are not the full suite. Local fixtures, static Gates and a cached-assets audit are not live production acceptance. Completed-document Gates and new-SHA publication observations are recorded separately in the task handoff after they run; they are not inferred from this document.

## Reproduced gap

The shared validation path retained mutable CommandResult objects returned by tools. A tool retaining the object could change its Status and metadata during a later progress callback; the orchestrator then consumed the changed value rather than the returned value. Failed, timed-out, cancelled, rejected or skipped commands could become successful validation and source integration. A successful command could also be changed into failure. Reusing an object for a later command corrupted earlier summary entries. Reusing an object between quality enumerator pulls overwrote the first gate. Retained producer references could change a completed run's returned validation summary.

The fixture was written once and frozen before building pristine production. There were no draft corrections, fixture edits or refreezes after that point. With unchanged round739 production, the frozen 312 identities produced 96 passes and 216 failures: every active control passed and every mutation/alias regression failed. After the scoped repair, the exact same fixture and 312 identities all passed. The completed selected regression also includes all 312 identities and all 290 prior cancellation identities unchanged.

## Scoped repair

Only F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs changes in production (22 inserted lines, 1 deleted line):

- After existing cancellation and null checks, capture a detached CommandResult before reporting or consuming restore, build and test results.
- Capture each quality value before the next producer enumeration pull or progress callback, retaining the existing ordinal-ignore-case dictionary and duplicate-key rejection.
- A private CaptureValidationCommand helper copies all 11 currently writable fields: Status, FileName, Arguments, ExitCode, StandardOutput, StandardError, Duration, TotalTests, PassedTests, FailedTests and SkippedTests. A post-GREEN source/model review confirmed the complete one-to-one field list. IsSuccess remains computed from Status; no command-status semantics or metadata/null values are normalized.

Existing cancellation checkpoints and exception filters remain intact. No global ReportAsync/RememberAsync change, source coordinator or journal algorithm change, terminal-source-success rewrite, timer, lease, token-source wiring, option/default/dependency change or Replay change is made. Once a result is admitted, subsequent producer mutation does not rewrite its validation meaning or emitted command-completion message.

This is not an atomic snapshot of concurrent producer writes during copying, deep immutability of publicly returned run DTOs, forced interruption, or a global memory/latency guarantee. Strings are immutable and may be shared. A consumer that is itself given a mutable run result can still modify that public result. Raw process-indeterminate settlement and existing duplicate repair-review append behavior are outside this change.

## Frozen regression and active controls

Fixture: F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.ValidationOwnership.cs.

Frozen SHA-256: 5257335f225a4620f8c410b5df5642f2bb88840a45fa466357dbb888d5e119ce.

Filter:

```text
FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ValidationOwnership_
```

| Cases | Coverage | Pristine RED | Repaired GREEN |
| ---: | --- | --- | --- |
| 192 | Four modes x four commands x six statuses x synchronous/asynchronous late report mutation | 192 fail | 192 pass |
| 96 | Same mode/command/status matrix without mutation; active flow and metadata controls | 96 pass | 96 pass |
| 8 | Completed result detached from later producer mutation, including nullable and nondefault metadata | 8 fail | 8 pass |
| 8 | Producer reuses one object across commands, including nullable and nondefault metadata | 8 fail | 8 pass |
| 8 | Two quality entries share/reuse one object between enumeration pulls, initially failed or successful | 8 fail | 8 pass |

Modes are isolated, actual repair, legacy source and durable-source. Commands are restore, build, test and quality. All six CommandExecutionStatus values are exercised: Succeeded, Failed, TimedOut, Cancelled, Rejected and Skipped. A returned DTO with Status=Cancelled does not mean caller cancellation; the active controls prove the existing run-status mapping is retained. Non-success commands preserve their original status even if their producer changes them to Succeeded later.

The new wrapper reuses the prior private ValidationCancellationHarness in the partial test class without editing that fixture. It exercises the real indexer, workspace, applier, source rollback and existing durable lease helpers. Of the 192 report-mutation cases, 96 are genuinely asynchronous: the reporter signals a TaskCompletionSource, suspends on an incomplete ValueTask, the test proves the run is pending, mutates the producer from outside the suspended callback, proves the run remains pending, releases the callback in finally, then awaits settlement. Ten-second test guards are not production deadlines. The other 96 mutate synchronously inside the report callback.

Assertions cover source contents, actual repair/developer counts, forward/recovery writes, source journal state, durable terminal status, complete JSON command metadata, progress-message meaning, detached producer references and nonaliased returned entries, once-only noncancellable cleanup and lock disposal. The quality enumerator records three MoveNext calls (two entries and completion) and disposal. Producer mutation is deliberate fixture input; producer JSON is NOT claimed unchanged in these alias-attack cases.

Frozen RED and GREEN each contain 312 unique identities with SHA-256 e6a8d92850964cb4288784b7cd8d6df76319d1dae036172e4bce96ae10d89811. The RED method breakdown is 192 late-mutation failures, 8 post-run-reference failures, 8 reused-command failures, 8 quality-entry failures and 96 passing active controls. There were no unexpected control/fixture failures. One reproduced failure class expected MaxIterationsExceeded or Failed but observed Succeeded after mutation; the unchanged controls distinguish this from a broken test path.

## Executed selected regression, audit and Gates

Both solution builds exited 0 with zero warnings/errors. Frozen RED exited 1 with 96 passed / 216 failed / 0 skipped; frozen GREEN exited 0 with 312 passed / 0 failed / 0 skipped. Selected units passed 7818 / failed 0 / skipped 0; selected integrations passed 20 / failed 0 / skipped 0: **7838 selected passing tests, not the full suite**. The 312 new cases are already included in 7818, not additional to it.

Identity parser: console rows matching ^\s+(Passed|Failed|Skipped) (.+) \[[^\n]*\]$ after CR removal. Digests use sorted unique full identity names, UTF-8 with a trailing LF.

- Selected unit identities: 7818; SHA-256 078e435839fc9f1a7c19c81d3ed73c06d143547a0686b1e9f7022ecb4227aaf0.
- Frozen subset in selected units: 312; same RED/GREEN digest above.
- Prior cancellation subset in selected units: 290; SHA-256 5567f35ea046964782d39be9caf33b969a24ae8678b58d84465a2e7e31777686.
- Selected integration identities: 20; SHA-256 d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158.

The 69-clause unit filter and 4-clause integration filter are unchanged from F:/kakou/docs/plan-dependency-materialization-budget.md. DurableCommandExecutorTests remains ReceiptStructure_-only. Unit filter SHA-256: cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. Integration filter SHA-256: 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337.

Unit filter:

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOptionsTests.)
```

Integration filter:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.)
```

NuGet command: dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore. It exited 0, reported 23 projects, no vulnerabilities and no diagnostic logs; all 23 cached assets were unchanged. Direct and transitive audit remains enabled with NuGetAudit=true, NuGetAuditMode=all, NuGetAuditLevel=low, warnings-as-errors, locked restore, trusted signers and existing restore boundaries. **This cached-assets audit does not attest fresh advisory data**; no restore/network freshness is inferred from the empty findings.

| Execution | UTC interval | Exit | stdout bytes | stdout SHA-256 |
| --- | --- | ---: | ---: | --- |
| pristine build | 2026-09-17T01:04:35.045588+00:00 - 2026-09-17T01:05:03.653379+00:00 | 0 | 4491 | 49f5cee9477f647243912bf8e350edfb215ab813ff5c74398f7d1e0a4e4a18d2 |
| frozen RED | 2026-09-17T01:05:03.653379+00:00 - 2026-09-17T01:05:11.961264+00:00 | 1 | 434745 | dba42304e880bee13961025c73689da8ed0f7b53b3d153f85b8c7fee3bb5d38d |
| repaired build | 2026-09-17T01:06:11.517258+00:00 - 2026-09-17T01:06:23.294280+00:00 | 0 | 4491 | 4df57eadd0523a8acbf957f2ce2da0fcf38f206eae158484701183e878970f07 |
| frozen GREEN | 2026-09-17T01:06:23.294280+00:00 - 2026-09-17T01:06:30.576577+00:00 | 0 | 63118 | 0b62d51d8cd547a1220683635b89486f14d8a71798bd6b40ea1aeebf90bc0001 |
| selected units | 2026-09-17T01:07:26.852648+00:00 - 2026-09-17T01:07:55.915893+00:00 | 0 | 1366575 | fcdcd68fa41b317e292b14ae8407fa7438e8f1a85a4de2f2478a0c016488ad30 |
| selected integrations | 2026-09-17T01:07:55.921933+00:00 - 2026-09-17T01:08:00.903306+00:00 | 0 | 7531 | b34c9565495773e73fb3099c081edf8d3d8c50580a18b8569adf85194291322b |
| cached-assets NuGet audit | 2026-09-17T01:08:00.903306+00:00 - 2026-09-17T01:08:02.904069+00:00 | 0 | 5609 | 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a |

Frozen RED stderr was 48530 bytes, SHA-256 108db8b91dc64567509885b88f15a502f6c175597e3bb71b8a62d1ab7bb0aa06. All other executions in that table had empty stderr with SHA-256 e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855. Child outputs were captured in memory; no raw log files or TRX were created.

Nine initial Gates passed before writing this document:

| Gate | UTC interval | Exit | stdout bytes | stdout SHA-256 |
| --- | --- | ---: | ---: | --- |
| validate_repository_text_hygiene.py | 2026-09-17T01:08:02.904069+00:00 - 2026-09-17T01:08:03.696936+00:00 | 0 | 62 | b810fbb07ae22d8a6e6f58a8fd2ac23b6a79424d150ef6de5391005d5e777116 |
| validate_dotnet_sdk_identity.py | 2026-09-17T01:08:03.696936+00:00 - 2026-09-17T01:08:03.765572+00:00 | 0 | 217 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 2026-09-17T01:08:03.765572+00:00 - 2026-09-17T01:08:04.282253+00:00 | 0 | 415 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 2026-09-17T01:08:04.282253+00:00 - 2026-09-17T01:08:04.336825+00:00 | 0 | 257 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 2026-09-17T01:08:04.336825+00:00 - 2026-09-17T01:08:04.407227+00:00 | 0 | 249 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 2026-09-17T01:08:04.407227+00:00 - 2026-09-17T01:08:04.813622+00:00 | 0 | 55 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 2026-09-17T01:08:04.813622+00:00 - 2026-09-17T01:08:04.971935+00:00 | 0 | 56 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 2026-09-17T01:08:04.971935+00:00 - 2026-09-17T01:08:05.117914+00:00 | 0 | 64 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 2026-09-17T01:08:05.117914+00:00 - 2026-09-17T01:08:05.180239+00:00 | 0 | 59 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

All nine had empty stderr. Initial repository text hygiene covered 1709 files. NuGet restore boundary covered 23 solution projects / 23 lock files. Commands preserve inherited scripts and arguments with Python -B -W error -X utf8. The existing round700 JSON metadata is read only; no sealed helper is executed. Completed-document Gates must pass before publication; their measured outcomes are kept in the task handoff rather than fabricated here.

SDK: F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe. Python: C:/Users/wands/AppData/Local/Programs/Python/Python312/python.exe. Solution builds use --no-restore -c Release --nologo -m:1 /nr:false. Tests use --no-build --no-restore -c Release --logger console;verbosity=normal and the exact filters above. Python child processes inherit the recorded explicitEnvironment over Python's environment, never a Node child environment. Existing SDK, caches, outputs and TEMP roots are reused.

## Ownership, Replay and publication boundary

Pristine orchestrator SHA-256: ac64faf6b69d28e91546b4d2d3976f8b1e187c530ac64d1fdaa74e378fdfdaf1. Repaired SHA-256: c59cf45205f52443b3f62a270d2f5045191d81226206a5da070b9ccf20729a67. All 94 inherited baseline paths matched before edits; all 93 protected paths matched after frozen GREEN and again at post-regression review. The fixture hash remained frozen. Only the orchestrator, new fixture and this evidence document are owned/stageable this round.

The three inherited untracked files remain protected and must never be edited, staged, published, moved or deleted:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py

Immutable Replay: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

User files and CRM are untouched. No new tasks/subagents, archive/tool/output roots, checkouts, scattered copies, backups, rawlogs or TRX are created. Previously denied archive scan/cleanup is not retried or worked around. Current archive size/compliance with the 10000000000-byte threshold is UNATTESTED. Code publication does not authorize deleting the working checkout or .git; GitHub-only local retention remains incomplete. No inherited denied scope is reopened.

The inherited baseline production-ci run 35167801245 was already closed at completed/failure (3 failed jobs, 6 skipped, zero listed steps), with a GitHub job-start payment/spending annotation. It and older closed observations are not repolled. Account billing state is independently UNATTESTED. A genuinely new published SHA permits at most four bounded GitHub API reads, including independent remote-ref verification: exact api.github.com, verified TLS, no redirects, finite timeouts, at most 2 MiB per response, credentials memory-only. No force push or credential/TLS/backend/store/config/account/payment/security changes are authorized. New-SHA outcomes are recorded after publication in the task handoff.

## Reference and next bounded inspection

Official C# reference-types guidance was retrieved and read in memory on 2026-09-17 from https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/keywords/reference-types (51812 bytes, SHA-256 902f2013fd6b4cd8c0674abb76c215536016999c3185b5964a2c9fe8ea8d05cf). Its relevant principle is that two reference variables may refer to the same object, so operations through one affect the other. Web-tool requests yielded no usable content; the official page was retrieved with standard verified-TLS urllib, without a local download.

One attempted GitHub reference retrieval of https://raw.githubusercontent.com/langchain-ai/langgraph/main/libs/checkpoint/langgraph/checkpoint/base/__init__.py returned URLError. It was not retried or downloaded. No LangGraph implementation comparison is claimed. The repository's reproduced public behavior and frozen RED/GREEN determine this repair.

Next resume: first re-read goal, workspace, final manifest and publication evidence. Do not repeat frozen regressions or closed CI observations without a new reason. Select one independently reproducible remaining safety gap, such as raw process-indeterminate exception settlement; it is not fixed or certified here. Keep all denied scopes, durable terminal-success semantics, cancellation fencing, result ownership, Replay, dependency audit and user-file boundaries intact. Leave the overall goal active.
