# Worker run trace isolation (round748)

Date: 2026-09-17. Prepublication verification record. Base commit: 80bc725cc24425e0bf354368c77cd169baa4a49b on codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

## Gap and repair

The public Worker called ActivitySource.StartActivity for agent.job.run before the business try/finally. A sampler, Activity.CurrentChanged entry callback or ActivityStarted callback could throw before the Orchestrator and settlement code ran. The implicit Activity.Dispose at method exit could also throw after terminal persistence, terminating the single run Worker while other background tasks kept the aggregate ExecuteTask pending. The four pristine fault sentinels failed; healthy controls passed. This is a trace-boundary repair, not a change to business cancellation, lease handling or the durable state machine.

Two call-site substitutions in F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs replace raw StartActivity with AgentDiagnostics.StartJobRun and change the completion helper's parameter to the owned diagnostic type. All task-status mutations, capacity release ordering, heartbeat code, source integration recovery, linked cancellation tokens, fenced persistence and authoritative finalization remain byte-for-byte otherwise unchanged in that file.

F:/kakou/src/CodingAgent.Application/Observability/AgentDiagnostics.cs factors the existing startup-projection ownership implementation into DiagnosticActivity. It obtains ownership with CreateActivity before Start, contains listener exceptions (including unrelated diagnostic OperationCanceledException), disposes partially started activities, and restores the captured parent if the owned span remains Current after a failed Stop. Restoration does not overwrite a different Current activity. Tags/status are best effort and never invoke recursive fallback diagnostics. Factories return null for unsampled, absent or failed spans, retaining null-conditional argument evaluation. The startup-projection public wrapper and its existing semantic tags/outcomes remain available; its unchanged 292 tests are included in the final regression.

No other tracing or logging surface is claimed to be hardened here. In particular, finalization-snapshot, terminal-snapshot and lease-loss Warning logs in the Worker are outside this scope. No production configuration or fail-closed gate was weakened.

## Public execution contract tests

New frozen fixture: F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.RunTracing.cs.

- 24 healthy controls: sampled, sample=None and no listener, crossed with success, ordinary failure, caller-requested cancellation and process uncertainty/manual recovery, with/without the SQL-journal contract double.
- 112 fault cases: sample, current-enter, started, stopped, current-exit, start-stop and stop-exit; IOException and unrelated diagnostic cancellation; the same four outcomes and two journal modes.
- Four sentinel identities for sample/current-enter/started/stopped. These are separate test identities, but their repeated GREEN executions are not added twice to the final union.
- Uses real ActivityListener, CurrentChanged and MeterListener callbacks, scoped to agent.job.run. Assertions about captured callback state run outside the contained callbacks, so the repair cannot swallow assertion failures.
- Starts the public manager and submits jobs through CreateAsync. The first Orchestrator is genuinely suspended on a pending TaskCompletionSource; business cancellation goes through CancelAsync, not a synthetic host token.
- Verifies persisted terminal status, exact original failure reasons/exception object, cancellation's no-result projection, terminal events, durable RunAttempt finalization and workspace finalize/quarantine behavior, and reloads the public projection from the store. ManualRecovery retry remains rejected.
- For each non-journal case, the same single Worker must claim and complete a second public submission; a terminal first snapshot alone is insufficient. Worker identity is dynamically generated, so the test verifies its configured prefix and worker suffix and equality across runs. It also checks actual ExecuteTask completion/fault state after StopAsync rather than trusting StopAsync to propagate faults.
- Captures exact callback sequence/count, parent context/kind, partial-span stop/restoration, healthy job/run/attempt/lease/status tags, parent restoration at entry/exit and Activity.Current on both sides of actual async suspension. The original run-duration metric still completes with bounded, identifier-free tags.

The fake SQL journal supports one RunAttempt per test. Consequently two-job same-Worker progress is tested in non-journal mode, while journal mode proves durable terminal settlement and public reload. These are in-memory contract doubles, not real SQL or platform acceptance. The fixture shares the existing nonparallel Worker metrics collection. No inherited fixture was edited.

### Honest fixture development

The first compile, 05:55:06.872427-05:55:35.305787 UTC, failed with one CS0117 because the fixture referenced the private JobRunMilliseconds field. Before modifying production, the fixture was corrected to subscribe by the public metric name and Meter identity. The dynamic Worker identifier assertion was also corrected by inspecting its production construction. That failed build is not counted as RED evidence. Its stdout was 4832 bytes, SHA-256 2fa64b7a33a917f5ed50b13103b5d84f93e25ea2ba7b495f7a7e7864d15091d8.

The corrected fixture then built and passed all 24 healthy controls on pristine production. The fixture was frozen before the accepted RED run and was not changed for GREEN or any subsequent regression.

Frozen fixture SHA-256: fd21860368ea9577ff9542e475f2a02762efff94cb46651c3a7480181250866b.

## Execution evidence

All times below are UTC on 2026-09-17. SDK: F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe. Commands inherited the real exec-process environment plus the established explicit environment read as data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. No sealed helper was executed and no Node child environment was used to run dotnet. Existing SDK, artifacts, package caches and scratch paths were reused; no new output/TRX/rawlog roots were created.

| Stage | Start/end UTC | Exit | Pass/fail/skip | Stdout bytes | Stdout SHA-256 |
| --- | --- | ---: | --- | ---: | --- |
| Pristine build after fixture compile correction | 06:00:59.351253 / 06:01:09.056305 | 0 | build | 4491 | 72b28dcf0ded8df3e8fe22d0da10c3175ab8006cad4b9797d9456671dba9b354 |
| Pristine healthy controls | 06:01:09.056305 / 06:01:15.430492 | 0 | 24/0/0 | 5152 | 82c287d9600aa62c7fb954b004d75d8336873c6319b5abe7e7aea170d4ce7a95 |
| Frozen pristine RED | 06:05:17.763775 / 06:05:41.431553 | 1 | 24/4/0 | 14178 | d21000d5c9b665d957527886d699e6ae66c4d18506c7e584ca6641a0cb305372 |
| Repaired build | 06:14:14.045692 / 06:15:14.733814 | 0 | build | 4491 | bfee5be010aa62d899ba6c899567761d1f45fe754b5d4f257261deb436fc05d3 |
| Frozen GREEN | 06:15:14.733814 / 06:15:20.735612 | 0 | 28/0/0 | 5753 | d71372aa2f35e89f873cd3698350dbd832b244ded90168442256716498a4a9f1 |
| Full new fixture | 06:15:20.735612 / 06:15:31.834464 | 0 | 140/0/0 | 28008 | 55a505be2ec1df85cc25b59b94ca97a6ae6da55aafa5b350502aa52b53c78a2b |
| selected-units | 06:25:56.180200 / 06:26:57.340392 | 0 | 8378/0/0 | 1495936 | 6231453182e5e046bfbf8dfc76243b0cb2da01982f632c7620ac9e113e054703 |
| integration-regression-and-new | 06:26:57.349695 / 06:27:25.302671 | 0 | 831/0/0 | 164195 | 660ba5e102df7e11626e34c9a44d78774b214cd505b6216749a2d8722c55c07c |

Build commands used dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false. Both final build and the corrected pristine build reported zero warnings/errors. Test commands used dotnet test <project> --no-build --no-restore -c Release --filter <exact-filter> --logger console;verbosity=normal. Stdout/stderr were retained in process memory for parsing and hashing, not new log files.

The accepted pristine RED has 24 healthy passes and four sentinel failures, zero skips and 28 distinct identities. GREEN has the exact same identity digest and all 28 passing. Final selection is **8378 unit +831 integration =9209 distinct passing identities**, zero failure/skip, not the full repository test suite. The integration selection is the prior399 + unchanged startup292 + new140. Focused28 and full140 earlier executions are subsets of this union and are not double-counted.

Except for RED, every successful build/test process above returned empty stderr (SHA-256 e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855). RED stderr was691 bytes, SHA-256 57869206c9fc2d6993d148a48afe84bd43fc9005af1f9cb9917831bd626230cc. The initial compile failure also had empty stderr; its compiler diagnostic was in stdout.

Identity extraction uses the console outcome lines, sorted unique full names, LF-joined plus a trailing LF, then SHA-256:

- RED/GREEN28: 0a249d98260a664f3aeb2b495e32571c0e897a3d2a83c6ed82efdd33a2e05853
- Full new140: 2b7ffab04668bc7806bf5114427c6d76d20e6b340d9a6b7b69bc0f33b5626aee
- Selected units8378: 64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8
- Integration831: 202bab705c310bbe7fe66ba6dfbdbaead6e8c57a6b642f78a322cac63f50307e
- Union9209: 31166ad80f48272ccca180886e7fa894b4511f6d29f8bc4c66a45a7e2ec7968a

### Exact filters

Frozen RED/GREEN:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_Healthy|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_Sentinel)
```

New full fixture:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_
```

The unchanged unit filter is the first text fence in F:/kakou/docs/plan-dependency-materialization-budget.md, SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. DurableCommandExecutorTests remains ReceiptStructure_-only. The final integration filter is:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_)
```

Final integration filter SHA-256: 67e30c0319deea2054b354ab124bbe514448a9b9123751099f7ca253ccb96a0d. The runner rederived and verified both filter hashes from the already-published documents before execution. Inherited LeaseDeadline and denied combinedGREEN/lease/source-scheduler scopes were not selected.

## Supply chain and repository Gates

Cached direct/transitive audit, 06:26:24.263679-06:26:28.157309 UTC, exit0:

```text
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

All23 established project assets matched before and after. The report contained23 projects and zero reported vulnerable packages. Stdout5609 bytes, SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a; stderr empty. **Fresh advisory retrieval remains UNATTESTED**; this cached result is not a fresh isolated CI restore/audit. NuGet audit true/all/low, warnings-as-errors, locked restore and trusted signers remain unchanged.

Nine unchanged Gates ran with the established environment using Python -B -W error -X utf8. Each returned0 and empty stderr. Gate paths are under F:/kakou/tools/ci/.

| Gate | Start/end UTC | Stdout bytes | Stdout SHA-256 |
| --- | --- | ---: | --- |
| validate_repository_text_hygiene.py | 06:26:28.161339 / 06:26:29.094434 | 62 | bf9ed9b8284ab19153bb86ea39007361101a4a4afd6ef28677e94a30ccc1f6ae |
| validate_dotnet_sdk_identity.py | 06:26:29.094434 / 06:26:29.171398 | 217 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 06:26:29.171398 / 06:26:29.710905 | 415 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 06:26:29.710905 / 06:26:29.787325 | 257 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 06:26:29.787325 / 06:26:29.861814 | 249 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 06:26:29.861814 / 06:26:30.274353 | 55 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 06:26:30.275353 / 06:26:30.409982 | 56 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 06:26:30.411036 / 06:26:30.586242 | 64 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 06:26:30.586242 / 06:26:30.647030 | 59 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

The text Gate checked1726 files before this document. Other Gates retained23 projects/23 lock files, deterministic SDK/container identities,78 production-validation run steps,87 release run steps, Replay, pushed-digest, Kubernetes and Azure verifier contracts. These are local static checks, not executed platform acceptance. The final document bytes require the same nine Gates and manifest verification before staging; that final rerun is recorded in the thread continuation without changing this prepublication record.

## Primary-source basis

This round reused the actually retrieved, pinned official .NET sources from F:/kakou/docs/startup-projection-diagnostic-isolation.md, not an unverified claim about the latest runtime. Revision e2c1e00b3d0f96afb892fb261d5921565b400246:

- Activity.cs: SHA-256 70cb13d2d6ba837c884f00556a6f67c90141f5ef660d24f4605c5c84a0fc4f8f. Start sets Current then invokes listeners; Stop notifies listeners before restoring Current without a finally; Dispose calls Stop; SetCurrent updates AsyncLocal before its event.
- ActivitySource.cs: SHA-256 80cd4481925995a7966e6669449d211ee21e1aaba7be76440dff9dbe090cd86a. CreateActivity gives the caller ownership before Start; start/stop notifications dispatch callbacks directly.
- BackgroundService.cs: SHA-256 f4821f7a05a90f20498f4b68b9cbd6135d4a679cf3f5d9a9a6fcc8fbae8469e5. StopAsync may suppress underlying task failures; tests inspect ExecuteTask and subsequent Worker progress.

The prior document records exact official source URLs, access times, response lengths and hashes. Those were prior-round reads, not freshly fetched sources here. The web-tool retry for Activity.cs again returned no usable citation payload; no unresolved citation is presented as evidence. The actual public-worker RED/GREEN is the local applicability check.

## Scope, publication and continuation

This round owns exactly four paths: the two production files above, the new fixture and this document. The baseline manifest had113 matching paths; before document creation114/114 matched, superseding only the two scoped production hashes and adding the frozen fixture. The completed manifest adds this document for115 paths.

Final production SHA-256:

- F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs: 738d17dbfa2263e99c5d820f2136f98e822a6622e8c227d97141d19c6822e406
- F:/kakou/src/CodingAgent.Application/Observability/AgentDiagnostics.cs: c11e8238de0accfb4be9ea0434c0cf1b2deaab14e4163ff237c1707b8e52dce0

Never edit/stage/publish/move/delete inherited untracked files F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs, F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs and F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py. CRM/user files remain untouched. No new agents, tasks, checkouts, backup/helper/tool/archive/output roots were created. Archive scan/cleanup denial remains closed; size/compliance with the corrected decimal10000000000-byte threshold remains UNATTESTED. GitHub-only local retention remains incomplete; the active checkout, .git and protected files are not deleted.

Replay tuple is unchanged:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

Prior commit80bc725 was independently verified on origin. Its production-ci run35185818594 was completed/failure, with3 failed jobs,6 skipped and no listed execution steps. GitHub's validation annotation reported recent failed payments or a spending-limit issue; the actual account state is independently UNATTESTED. That run and all older runs are CLOSED and were not repolled. A new substantive SHA gets at most4 API reads, including independent exact-ref verification; only bounded non-force push, TLS-verified exact api.github.com reads, no redirects and memory-only credentials. No empty commits, account/payment/settings, credential-security or TLS changes.

Publication is performed after this prepublication record is fixed. Record actual push/ref/CI observations in the thread continuation; do not reinterpret a Git push or local test result as GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR production acceptance. Overall goal remains ACTIVE. Select another permitted and verifiable gap next; do not reimplement this completed trace boundary or use a closed CI start failure as an overall blocker while permitted repository work remains.
