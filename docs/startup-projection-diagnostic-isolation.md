# Startup projection diagnostic isolation

Date: 2026-09-17 (round747). Baseline: 4b149c2c71163ded93ff97797ad180f9c516d17b. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

This is a bounded startup reliability repair. The final source bytes passed the frozen focused GREEN, full 292-case fixture, selected regressions, cached direct/transitive NuGet audit and nine pre-document Gates. Completed-document Gates, final 113-path manifest and publication observations belong to the continuation evidence after these document bytes are fixed. This is not live production acceptance or whole-host diagnostic safety.

## Defect and repair

In F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs, StartAsync initialized storage, then started an unguarded startup-projection Activity. Success duration/jobs/events metrics, cancellation duration, failure duration/error counter and the original Information log could throw synchronously. A telemetry exception could prevent the store read, abort successful startup or replace the exact storage/authorization/materialization exception. ActivityStarted/CurrentChanged could throw after activation before StartActivity returned ownership; ActivityStopped could throw before restoring the parent Activity.Current.

The repair is confined to this method's projection diagnostics and additive helpers in F:/kakou/src/CodingAgent.Application/Observability/AgentDiagnostics.cs:

- Each original metric emission has its own narrow try/catch helper. Failure of duration does not skip the subsequent jobs/events/error measurements. No fallback diagnostic pipeline is invoked.
- The original Information log uses existing TryLog. Its job-count materialization remains outside the logging delegate so collection failures are not swallowed as logger failures.
- A scoped owner captures the caller Activity, calls CreateActivity, assigns ownership before Start, and contains sampling/start/current-change failures. Failed partial startup is disposed immediately. Disposal is idempotent and catches stop failures; if the owned span still occupies Current, the parent is explicitly restored, also containing CurrentChanged exceptions.
- A null result when no span is active preserves the original null-conditional trace argument evaluation. Code review caught and corrected a potential extra snapshots.Count evaluation in the first repair; the same frozen fixture and all selected regressions/audit/Gates were rerun on the final bytes.

Preserved: storage initialization before all projection diagnostics; one LoadStartupAsync with original caller token; event aggregation; original success/cancelled/error catch classification and exact exception rethrow; hydration order, persisted-source-identity checks, event trimming, cache population/eviction, interrupted-job recovery, persistence and base.StartAsync. Host bytes outside the projection diagnostic region are unchanged. An authoritative OCE is classified cancelled only if the caller is cancelled; a storage IO failure with a cancelled caller remains error; a late successful load remains success. Existing partial hydration is preserved, not made atomic.

The span name remains agent.job_store.startup_projection, kind Internal, with the original lifetime through hydration and base startup. Tags, value types, status and fixed error description are unchanged. A hydration failure after successful projection retains the original successful projection metrics/span classification. Instrument registrations, names, types, units, outcome-only metric tags, order, counts and original typed log template are unchanged. Initialize failure emits no projection diagnostics.

No worker-role, admission, lease, timer, expiry, budget, fenced-persistence, token-wiring, source-lease scheduler, authorization or fail-closed contract changes. No dependency, workflow or deployment-setting changes. In particular, API-role startup uses the real DisabledWorkerExecutionAdmissionGate; it does not substitute an open worker gate.

Scope limits: synchronous failures in these owned projection diagnostics only. The API-role workers-disabled log, other host telemetry, blocking callbacks/exporters, guaranteed delivery to all listeners, malicious callbacks mutating unrelated ambient state, real SQL and live host/deployment acceptance are not repaired or proven. Worker execution is not activated by the new fixture.

## Frozen fixture and honest control correction

File: F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobStartupDiagnosticIsolationTests.cs

Initial fixture: 21370 bytes, SHA-256 9a426abce4c2a548da1b20a4fd38ba69c78e915b9f1f87b3c7ffc09957aef2ad.

The first pristine build passed at 05:08:27.359650-05:08:56.804106 UTC. The initial RED returned 15 passed / 5 failed, not the intended 16 / 4, so it was rejected as usable RED evidence. Four diagnostic sentinels failed, plus healthy owned-cancelled failed at the assertion awaiting successful ExecuteTask. A targeted pristine healthy rerun at 05:13:12.665450-05:13:14.520193 reproduced 15 / 1. StartAsync itself had returned successfully; awaiting ExecuteTask threw TaskCanceledException. The .NET 10 BackgroundService source confirms that StartAsync schedules with a linked token and returns a completed task even when the scheduled execution is cancelled.

Before any production edit, one correction made owned-cancelled assert successful startup with a cancelled ExecuteTask, while other successful cases still require successful ExecuteTask. No store outcome, exception identity, diagnostic or hydration assertion was weakened. The corrected fixture was refrozen at 21859 bytes, SHA-256 fa145d5de2f54309f82a22495b78540b6cfc30f0e6cd115e8306cf534dd4530d. All 16 pristine healthy controls then passed and all four sentinels failed. The fixture has not changed since that accepted RED, including during the null-conditional production refinement. The full fault matrix was not run RED.

| Group | Scope | Distinct identities |
| --- | --- | ---: |
| Healthy | 14 scenarios below plus initialize-io / initialize-cancelled | 16 |
| Fault matrix | Applicable boundaries, independently and in combinations, with IO or unrelated diagnostic OCE | 272 |
| Sentinels | Success duration, error-counter denial masking, ActivityStarted and ActivityStopped | 4 |
| Full fixture | All groups | 292 |

Scenarios: owned, empty, owned-cancelled, load-io, load-denied, load-oce, load-cancelled, load-io-cancelled, enumeration-io, enumeration-oce, enumeration-cancelled, hydration-io, hydration-oce, hydration-cancelled.

Real MeterListener long/double callbacks, ActivityListener sampling/started/stopped callbacks, Activity.CurrentChanged and the original ILogger template inject IO or OCE. Diagnostic OCE uses an unrelated pre-cancelled token. Boundaries are sample, current-enter, started, stopped, current-exit plus applicable duration/jobs/events/errors/log, completion-all and start-stop. The fixture is serialized through WorkerMetricsCollection.

Initialize or projection load is genuinely suspended using TaskCompletionSource; cancellation occurs during suspension and release is independent of cancellation. Assertions cover pending startup and absent completion diagnostics before release, store-visible parent/child Activity, exact callback timeline and injected-fault order, one parent restoration, original Activity tags/status/types and stopped state, metric values/tags/order and typed log fields. Early callback abort is detected using WhenAny rather than hidden by a timeout. Storage calls, tokens, original authoritative exception instance, no unexpected full read/save/preflight/claim, cached job count and preserved Running/Planning state and sequences 5/7 are checked. Enumeration fails in aggregate or in second-pass hydration after one cached snapshot, preserving original partial-cache behavior. No new atomic-hydration guarantee is asserted.

## Measured execution

All times in this document are UTC on 2026-09-17. Existing SDK/output/cache/TEMP locations were reused. Python subprocess receives os.environ.copy() plus the established explicit environment from the read-only metadata F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. No sealed helper, new restore, rawlog, TRX, checkout or output root was used.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <filter> --logger "console;verbosity=normal"
```

| Execution | Start / end UTC | Exit | Result | Stdout bytes | Raw stdout SHA-256 |
| --- | --- | ---: | --- | ---: | --- |
| refrozenPristineBuild | 05:14:46.847684 / 05:14:52.559698 | 0 | 0 warnings / 0 errors | 4491 | 130b65460f3462ca6690d432af2bbb0f7816bf27a2bfe0aaec7978fd54c0b0d9 |
| refrozenRed | 05:14:52.559698 / 05:14:54.715366 | 1 | 16 passed / 4 failed / 0 skipped | 20709 | 2b1c6e96d5f7570eec208acc7e49265109188a06ff8d7115ee4006eab2c00199 |
| repairedBuild | 05:21:36.351656 / 05:21:47.961855 | 0 | 0 warnings / 0 errors | 4491 | e026bcad18b96e83b2bef33c4f434b4c4bd9728a41ef90fd515c9658ec0a295b |
| frozenGreen | 05:21:47.961855 / 05:21:51.755083 | 0 | 20 passed / 0 failed / 0 skipped | 3609 | bce8a545b8727852fb3b2213e5dcf20fafdcc9901f127c7ccc3f82b1b0e6485c |
| fullFixture | 05:21:51.755083 / 05:21:53.731871 | 0 | 292 passed / 0 failed / 0 skipped | 57370 | 6ebeebd46b19132a7a1d98838b6ca5bbd4a692cf2c3f0e58f9db2384ee0074a5 |
| selectedUnits | 05:21:53.731871 / 05:22:29.699854 | 0 | 8378 passed / 0 failed / 0 skipped | 1495474 | 011ddf1c97b646b4a97dd059ef4c20dd8f188815491e5d71f00cc64d044a4411 |
| selectedIntegrationRegressions | 05:22:29.712293 / 05:22:47.084425 | 0 | 399 passed / 0 failed / 0 skipped | 80316 | adeb6104709cd53f6b401cef6fac9afa79f1fd6b8a4bddc26672782ecfda3145 |

Accepted RED stderr: 627 bytes, SHA-256 1144c1431e895ba195177228241c6ef5335b330452633b18613e74cb6c1ef664; actual dotnet exit 1, accepted only by the RED wrapper. All final GREEN/build/regression/audit/Gate commands exited 0 with empty stderr. Empty-byte SHA-256: e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855. The rejected initial RED output was truncated at collection, so its raw RED-output digest is not claimed; its build stdout digest was 2010ac202acd5cc6a86e27ac4bda3809f188e0f2a44a0969b1ebe2ac44a07ce3. The targeted healthy diagnosis stdout digest was c212801f92e3c5004adff809e6e69c78d571fb94fa3760e584259a4083d9d74f (4971 bytes).

The initial repair also passed 292 fixture cases and 8777 regression cases; those results are superseded for final-source acceptance by the complete rerun above after the null-conditional refinement, not counted as additional coverage.

Distinct final coverage is **8378 unit + 399 regression integration + 292 fixture = 9069**, with zero failures/skips. This is a selected regression suite, not the entire repository suite. The 399 integration regressions contain the prior 384 identities plus 15 startup/admission identities: four projection tests, two explicit persisted-identity startup rejection tests, and nine AdmissionGateConstructionTests cases. Frozen focused20 is a subset of full292 and is not additive; separate sentinel identities overlap matrix scenarios semantically. The union was checked in memory with no fixture/regression identity overlap.

Identity digests use sorted unique full names, LF joined with trailing LF:

| Set | Identities | SHA-256 |
| --- | ---: | --- |
| Accepted RED and focused GREEN | 20 | 4e172ef295be41da209ebfd67a684a3c6e76155fbe749ceb944280256057a446 |
| Full fixture | 292 | e1cad8289076eae6141f4c8357abe2cc60c46b57d15406f9fcc14142d954402b |
| Selected units | 8378 | 64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8 |
| Integration regressions | 399 | d014e427c491fae26a71f521e1420fa11f0f26f24c85be317e2132b41d126e02 |
| Final union | 9069 | efc004e750362ba638e4b2f38b313c4925fcac8ca77184bb755d34c711ae1848 |

Focused RED/GREEN filter, SHA-256 78f630d803b5ce8e91a191efdd4a82af576e0acb0dcd37902c97ee3925b7e132:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.Sentinel|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.Healthy)
```

Full fixture filter, SHA-256 3ad609e7926a96bc44c4e3b3e8341bc22cb97b44e695aacdcc3b1100f0211e7c:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.
```

The unchanged 69-clause unit filter is the first text fence of F:/kakou/docs/plan-dependency-materialization-budget.md, SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. The unchanged four-clause integration base is its second fence, SHA-256 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337. The executed combined integration filter is below, SHA-256 f9b7f91caf03afa9c19cf01e969f10f893479b3865871f710055029f2a6835c9. The inherited LeaseDeadline and denied combinedGREEN scopes are excluded; DurableCommandExecutorTests remains ReceiptStructure_-only in the unit filter.

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.)
```

## Supply chain and local Gates

Final cached audit at 05:22:47.092135-05:22:49.235940 exited 0:

```text
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

All 23 project assets matched the established hashes before and after. Reported vulnerable direct/transitive packages: zero. Stdout: 5609 bytes, SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. The report names nuget.org, but fresh advisory retrieval was not independently established; feed freshness remains UNATTESTED. NuGet audit true/all/low, warnings-as-errors, locked restore and trusted signers are unchanged. This does not substitute for fresh isolated CI restore/audit.

Nine unchanged Gates ran with Python -B -W error -X utf8 and the established environment. Their paths are under F:/kakou/tools/ci/. Each exited 0; completed-document reruns are recorded separately after this document is fixed.

| Gate | Start / end UTC | Stdout SHA-256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 05:22:49.239001 / 05:22:50.034567 | f5e38f5714d59b0b865560fcbb77d9dcff1adf66b5ec892dbbc6ce74ee834bdb |
| validate_dotnet_sdk_identity.py | 05:22:50.035593 / 05:22:50.109783 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 05:22:50.109783 / 05:22:50.645662 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 05:22:50.645662 / 05:22:50.712429 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 05:22:50.712429 / 05:22:50.795802 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 05:22:50.795802 / 05:22:51.202020 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 05:22:51.202020 / 05:22:51.334532 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 05:22:51.334532 / 05:22:51.499294 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 05:22:51.499294 / 05:22:51.554798 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

The text gate validated 1724 files before this document. Other outputs retained 23 projects/23 lock files, SDK10.0.400, pinned container identities, 78 production-validation run steps, 87 release run steps, Replay, release digest, Kubernetes and Azure verifier contracts. These are repository/static checks, not actual platform acceptance.

## Primary-source basis

Only official .NET source was used for the new tracing/task-lifecycle reasoning. Web-tool fetches returned no usable citation payload; the following bounded TLS-verified, no-redirect HTTP reads were actually performed, held in memory and hashed. Do not treat invented/unresolved web citation IDs as evidence. Pinned revision: e2c1e00b3d0f96afb892fb261d5921565b400246.

### Activity.cs

`https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Activity.cs`

Read 04:59:51.224634-04:59:51.919271, HTTP200, 91854 bytes, SHA-256 70cb13d2d6ba837c884f00556a6f67c90141f5ef660d24f4605c5c84a0fc4f8f. Observed Stop notifies listeners before restoring Current;SetCurrent updates AsyncLocal before CurrentChanged;Dispose calls Stop. Follow-up read 05:09:14.210895-05:09:14.718686 returned the same bytes/hash; Start lines834-836 sets Current then notifies ActivityStarted with no catch.

### ActivitySource.cs

`https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/ActivitySource.cs`

Read 04:59:51.920774-04:59:52.362726, HTTP200, 32996 bytes, SHA-256 80cd4481925995a7966e6669449d211ee21e1aaba7be76440dff9dbe090cd86a. CreateActivity(name,kind) passes startIt:false;NotifyActivityStart/Stop dispatch direct callbacks.

### BackgroundService.cs

`https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/Microsoft.Extensions.Hosting.Abstractions/src/BackgroundService.cs`

Read 05:14:06.074525-05:14:06.628988, HTTP200, 4126 bytes, SHA-256 f4821f7a05a90f20498f4b68b9cbd6135d4a679cf3f5d9a9a6fcc8fbae8469e5. StartAsync lines40-49 schedules ExecuteTask with linked caller token and always returns completed Task; already-cancelled owned load still completes StartAsync but background ExecuteTask is cancelled.

The previous round's official MeterListener/Instrument callback and OpenTelemetry error-handling references remain prior design context in F:/kakou/docs/durable-event-page-diagnostic-isolation.md. They are not represented as fresh full reads here. This repair follows best-effort telemetry separation; it is not a claim of full OpenTelemetry conformance.

## Boundaries and continuation

Owned paths: the two production files, this document and F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobStartupDiagnosticIsolationTests.cs. Before document creation, 112/112 path hashes matched: 109 protected baseline paths, two final production files and the frozen fixture. The final manifest adds this document for 113; it supersedes only the two explicitly scoped old production hashes.

Final production SHA-256:

- F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs: e5bac770bb637cb28155a967e838a4106208a2e3fbb60e36f52ad77196fc473b
- F:/kakou/src/CodingAgent.Application/Observability/AgentDiagnostics.cs: 3b8f3a5f07596444dd146a8195c7d2e0b1108a3dcb618ca2d626ecbdf675bb7f

Never stage/publish/edit/move/delete the three inherited untracked files: F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs, F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs and F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py. User/CRM files are untouched. No new agents, automation tasks, tool/helper/archive roots, backups or checkouts were created. Archive cleanup/scan denial remains closed; archive size and compliance with the decimal 10000000000-byte threshold are UNATTESTED. GitHub-only local retention remains incomplete; this active checkout, .git and protected material are not deleted.

Replay tuple unchanged:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

The prior publication at 4b149c2c71163ded93ff97797ad180f9c516d17b was independently verified. Prior production-ci run35183371479 ended failure with three failed jobs, six skipped and no listed execution steps; GitHub's validation annotation reported failed recent payments or a spending limit requiring increase. The actual account condition was not independently attested. That old run's four-read allowance is closed and was not repolled. For a new substantive SHA, allow at most four API reads including exact-ref verification, bounded non-force push and no settings/account/payment/TLS/credential-security changes. Record actual new publication and CI observations separately; do not create empty commits or poll older runs to reset the allowance.

Next: finish completed-document Gates and final manifest; stage only the four owned paths, commit, bounded non-force push and independently verify the exact remote branch. Then select a different permitted high-value gap. The overall goal remains ACTIVE because local work remains possible; platform CI start failure alone is not an overall impasse. GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR现场验收仍待完成.
