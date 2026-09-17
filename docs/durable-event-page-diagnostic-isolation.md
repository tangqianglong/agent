# Durable event-page read diagnostic isolation

Date: 2026-09-17 (round746). Baseline: b965c037e82ff9ea7bea73ad4d3b783fe6cdaa07. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

This is a bounded reliability repair for the public durable event-page read path. Frozen RED/GREEN tests, selected regressions, a cached direct/transitive NuGet audit and nine initial static Gates passed as described below. Completed-document Gates, final manifest and publication observations are recorded separately in the continuation handoff after these document bytes are fixed. This is not whole-service telemetry safety or live production acceptance.

## Observed defect and bounded repair

In F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs, the durable branch of public GetEventsAsync performs one owner-scoped bounded store read and clones/materializes the page. Its success duration/size measurements, cancellation duration and failure duration/error counter were unguarded. A synchronous MeterListener callback exception could discard an already materialized page or replace the authoritative storage, authorization or enumeration exception.

The unchanged production build was tested with 13 healthy controls and two separate sentinels. All controls passed. The successful-page sentinel returned a diagnostic IOException instead of its page; the observed stack was at error-duration emission after the success-duration callback failed. The authorization sentinel expected the original UnauthorizedAccessException instance, but received a diagnostic IOException from the error counter. These are measured RED failures; the full 90-case matrix was not run RED.

Only five metric call sites in this method changed. Three duration calls now use TryRecordJobEventPageReadDuration; the size and error-count calls use TryRecordJobEventPageSize and TryRecordJobEventPageReadError. The three additive helpers in F:/kakou/src/CodingAgent.Application/Observability/AgentDiagnostics.cs perform the original metric operation inside try/catch, returning false on synchronous observer failure. No fallback logging or second diagnostic pipeline is invoked. Business authority does not depend on the diagnostic return value.

Preserved: instrument registrations/names/types/units; the original outcome-only TagList and success/cancelled/error values; elapsed milliseconds, page size and counter value 1; emission order; owner-aware single bounded read, job id, cursor, page limit and caller token; materialization/cloning; original catch-filter classification and exact exception rethrow. The non-durable branch and legacy LocalDevelopment forwarding are unchanged. No authorization/fail-closed contract, option, dependency, lease, timer, expiry, budget, fenced persistence, token wiring or source-lease scheduler changed. Prior round743-745 repairs remain intact.

The design intentionally favors the authoritative business result over reliable delivery of every diagnostic. An unrelated diagnostic OperationCanceledException does not become caller cancellation. Authoritative OperationCanceledException still takes the cancelled branch only when the original caller token is cancelled; an IO failure with a cancelled caller remains an error, and a late successful store response remains success.

Scope limits: these synchronous metric emissions only. Blocking exporters/listeners, guaranteed delivery to every listener, startup ActivitySource behavior, other diagnostic sites, real SQL/live authorization and live HTTP/SSE acceptance are not repaired or proven here. No host background service is started by the new fixture.

## Frozen public-read fixture

File: F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobEventPageDiagnosticIsolationTests.cs

Bytes: 17703. SHA-256: f6ce97598b260b0ce638e6d87404a4d97e5722d39a594d158389ffa9eeec4f62.

Written once and frozen before the pristine build; no correction, refreeze or assertion weakening after RED.

| Group | Dimensions | Distinct identities |
| --- | --- | ---: |
| Healthy controls | All 13 scenarios without diagnostic faults | 13 |
| Fault matrix | Applicable duration/size/errors boundaries individually and together, each with IOException or diagnostic OperationCanceledException | 74 |
| Separate sentinels | Successful-page suppression and authorization-error masking | 2 |
| Null-owner guard | Fails before storage or metrics | 1 |
| Full fixture | All groups | 90 |

Scenarios: owned, empty, foreign, legacy, owned-cancelled, store-io, store-denied, store-oce, store-cancelled, store-io-cancelled, enumeration-io, enumeration-oce and enumeration-cancelled. The separate sentinels semantically overlap matrix scenarios but have distinct test identities. The focused GREEN 15 is a subset of the full 90, not additional distinct coverage.

A fake durable store genuinely suspends its owner-aware LoadEventPageAsync using TaskCompletionSource. The caller token is cancelled while that read is suspended in the cancelled scenarios; the fake is released independently of cancellation to test authoritative cancellation and late success separately. A real MeterListener registers long/double callbacks and throws IO or OCE at the selected boundaries. The diagnostic OCE uses an unrelated pre-cancelled token. WorkerMetricsCollection serializes this fixture with other shared-meter tests.

Assertions cover:

- No metrics, injected faults or logs before releasing the pending read; exactly one owner-aware store call with cursor 4, limit 2, exact job/owner/token. The fake rejects the unowned overload, preflight reads, load/save/initialize and other fallback operations.
- Populated page sequences 5 and 7, all event/progress fields preserved, distinct event and progress objects, and consumer mutation unable to modify the stored page. Empty and foreign-owner responses stay empty; the legacy overload forwards LocalDevelopment ownership.
- Exact same authoritative IO, authorization or OCE exception instance; original cancellation token; no published result after failure. A faulting page yields its first item and then throws once, demonstrating that partial enumeration is not published.
- Exact success/cancelled/error outcome-only tags; finite nonnegative duration; page sizes or count 1; original measurement order and expected callback-fault order, including faults at all applicable boundaries. No fallback log, even though the supplied logger would throw if called.
- Null owner rejected with ArgumentNullException before any storage/metric/log observation.

Foreign-owner behavior here is a fake-store/local contract, not proof of production SQL authorization. Existing paging regressions below additionally exercise the repository's controller/SSE cursor and paging contracts; they are not live HTTP acceptance.

## Measured RED, GREEN and regressions

All times below are UTC on 2026-09-17. Existing .NET 10.0.400, output, cache and TEMP locations were reused. Execution used Python subprocess with os.environ.copy() plus the established explicit environment read as data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. No sealed helper was executed, and no new restore/TRX/rawlog/output root was created.


```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <filter> --logger "console;verbosity=normal"
```

| Execution | Started / ended UTC | Exit | Result | Stdout bytes | Raw stdout SHA-256 |
| --- | --- | ---: | --- | ---: | --- |
| pristineBuild | 04:35:30.520204 / 04:36:00.607664 | 0 | 0 warnings / 0 errors | 4491 | ba8f32d3af0caaec1abba2702b3f8f7ebe66a4f35904a600b11076dfbe68584f |
| frozenRed | 04:36:22.347381 / 04:36:26.846989 | 1 | 13 passed / 2 failed / 0 skipped | 15041 | 2456b078c90b851240da62ff56bc0cce5a49505073446a225cc85f98bbcae182 |
| repairedBuild | 04:37:41.006205 / 04:37:53.851413 | 0 | 0 warnings / 0 errors | 4491 | 72b759f500057004ec3ee36e690828ad4dfe69d293f4565485e19bbaf1f626c3 |
| frozenGreen | 04:37:53.851413 / 04:37:57.446781 | 0 | 15 passed / 0 failed / 0 skipped | 3084 | dfc111169e522ac9daca15653b275cb42d99fce8f1b8fadfb042bfd5e031a8e9 |
| fullFixture | 04:37:57.446781 / 04:37:59.307130 | 0 | 90 passed / 0 failed / 0 skipped | 18544 | f743cf1e38377b32e46d79c542aa38436781bc547a271c577dc9f390da6dcc66 |

RED stderr: 336 bytes, SHA-256 601618b4093d9869d6b9c81929ec2c5625d39c1212220ab7733b0633272b225d. Actual dotnet exit was 1; the wrapper accepted the expected failing sentinels. Other build/test runs above and all regression groups below exited 0 with empty stderr. Empty-byte SHA-256: e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855.

Frozen RED/GREEN filter SHA-256: 8ead850cb6ea3f79a665fa04abd11c0ef231756d214312476ef8a3ac8255c266; same 15-identity digest: 0ec41139f4b1180168d7a7a8e01f0ac8182514e08474c9e7da0405efbf9c10dc. Full-fixture filter SHA-256: b15690e92f0d0a10072926a5705c5a35bca767c88b76b7fad862652695ce3ae7; 90-identity digest: 8f0abfeac55721ab185347b435924710352a2e9b69845dbb990a5ed37e85ab86. Identity digests hash sorted unique console identities joined with LF and a trailing LF; raw-output hashes hash original bytes.

Exact RED/GREEN filter:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.Sentinel|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.Healthy)
```

Full fixture filter:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.
```

The unchanged selected unit (69 clauses) and integration (4 clauses) filters are the first two text fences in F:/kakou/docs/plan-dependency-materialization-budget.md. Their filter hashes were verified before execution. DurableCommandExecutorTests remains ReceiptStructure_-only; no excluded lease/deadline or experimental worker fixture was selected.

| Regression group | Started / ended UTC | Passed, distinct | Filter SHA-256 | Raw stdout SHA-256 |
| --- | --- | ---: | --- | --- |
| selectedUnits | 04:39:04.608515 / 04:39:41.448764 | 8378 | cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b | e4dd17d4d26687179a04c8e41a789266e05c9ea4a9d62c2e7647cf6a255401cf |
| selectedIntegrations | 04:39:41.454164 / 04:39:43.668269 | 20 | 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337 | 628b32c11cc8a30750d9b60d0690fdbb0815cb36791e0c71f2b97de8d42c2f27 |
| priorHost | 04:39:43.668269 / 04:39:46.046855 | 10 | 7535c1c548c5218b693e25d5466b064e2a943380af9f2f79d28e008f553abd2a | 56012634f699f4e70df3a25590e0f5e2fc4b134444ca1429591954c8f7826c02 |
| exceptionGraphs | 04:39:46.046855 / 04:39:55.604122 | 141 | 449f3d9fa55c105b80cdf144b7cdfd0bfb0c481a17c506bc6540ce43374edb4d | b63bb697a0835cb15490cb462a1468fdb3b8c12e8fafa7e661168dcd23568f5c |
| relatedHost | 04:39:55.604122 / 04:39:57.917119 | 8 | 3ff877005972c4a569cd3c208542bfd1ef0b403d9c82998564cdcb86ed75af63 | e4e3caa5314fa6652c52b5de639c6792d36baea8b933a188521a341da07cd306 |
| priorFailureDiagnostics | 04:39:57.917119 / 04:40:02.711328 | 61 | ea5a9d2d2230e6eaec30d9ae2a5fa98f23ee330ea58dd380bb9a1194ff39db69 | ddaa4ae7c267ffca202af430c5a86dba4cbdd897a7258cda74c9bdd5da5cfda2 |
| receiptRecoveryDiagnostics | 04:40:02.711328 / 04:40:06.742884 | 27 | ef28e78fe75098dd3d351a5779c1e00fbd1a69c3de84391dd1b8ac2b52c19a1b | 2281d4db91f2f2753841e7e17cdb10e11eaf62fc1a46ccfa9fabed1cfe43a56f |
| existingSigningRecovery | 04:40:06.742884 / 04:40:10.293403 | 3 | 12ba37636ef13bfb1f268fe1e776ef6fd2b4c945fedad1b0ab370a90fef628a5 | fc529b31fae85a81d378998ebb9b647d1b509f29f47a231eb47526668f5afb6b |
| eventPagingRegressions | 04:40:10.293403 / 04:40:12.150126 | 24 | dccf5c5cd98f1938723c8aa0a49f61f524d3120bd3b04b9c2522cd853fccfbd9 | 0bed83c63fb7f40629a48a3250208ada576a2f480a3de8e94446898ecff4b909 |

| Regression group | Identity SHA-256 |
| --- | --- |
| selectedUnits | 64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8 |
| selectedIntegrations | d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158 |
| priorHost | 64edaa83041d6a31d2fa970c6dfe7d44b4375d677289758375e2cf06922e4ba6 |
| exceptionGraphs | 7a3a1b2034396a57e91fdb950001ee09a48621e1fadf77d87cc58932596189bc |
| relatedHost | d1fe83966596115fb19858e8bf8166e3f8041eb74f33f7ab74ef897ffedfddce |
| priorFailureDiagnostics | 2d13c94148303a9d88e05ea62646b06ff3ad5839fe33cb758abc1a0494fc3377 |
| receiptRecoveryDiagnostics | 9e9427b8f0f75cdfdc3fb33a1be79eecbf017133566ca096bce75260af4e1143 |
| existingSigningRecovery | 21a68e0c71136651064f84b4ec835ad5d59ff7c5a007381d867d2e320b318424 |
| eventPagingRegressions | 2cd8f27d816cca7c35b074123172af58683563ccad261d03ad2edb16ce9983b9 |

Measured regression union: 8,378 distinct unit and 294 distinct integration identities, with zero group overlap and no overlap with the new fixture. Integration-regression union digest: 7dae6d7cdbb2f1d9fb922646375d13500ea466cff3a7b6bd7566ec28852e2ea4. Adding the new fixture gives 384 distinct integration identities and 8,762 selected distinct tests overall. This is not the full repository suite. All selected regression identities passed, none failed or skipped.

Additional exact regression filters:

priorHost:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_
```

exceptionGraphs:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_
```

relatedHost:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_)
```

priorFailureDiagnostics:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_
```

receiptRecoveryDiagnostics:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_
```

existingSigningRecovery:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_)
```

eventPagingRegressions:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics)
```

## Cached dependency audit and initial Gates

```text
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Cached audit: 04:40:10.018929 / 04:40:12.228912 UTC, exit 0; schema version 1, 23 projects/assets, zero direct/transitive findings and zero reported problems. All 23 assets matched the baseline before and after. Stdout: 5,609 bytes, SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a; stderr empty. Fresh advisory retrieval is **UNATTESTED**; this cached audit does not prove current feed freshness.

NuGetAudit=true, NuGetAuditMode=all, NuGetAuditLevel=low, warnings-as-errors, locked restore and trusted-signers contracts are unchanged. No dependency or audit configuration was edited.

Nine initial static Gates ran with the established commands and Python -B -W error -X utf8, all exit 0 and empty stderr. Hygiene checked 1,722 files at this pre-document stage.

| Gate | Started / ended UTC | Exit | Raw stdout SHA-256 |
| --- | --- | ---: | --- |
| F:/kakou/tools/ci/validate_repository_text_hygiene.py | 04:40:12.230186 / 04:40:13.044346 | 0 | 5a9ee44e6c7905e35e5d4f7fda56a9e649ef0516d32cab1e3be396db3c21202b |
| F:/kakou/tools/ci/validate_dotnet_sdk_identity.py | 04:40:13.044346 / 04:40:13.116506 | 0 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| F:/kakou/tools/ci/validate_nuget_restore_boundary.py | 04:40:13.116506 / 04:40:13.640413 | 0 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| F:/kakou/tools/ci/validate_production_validation_job_shell_contract.py | 04:40:13.640413 / 04:40:13.705110 | 0 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| F:/kakou/tools/ci/validate_release_workflow_shell_contract.py | 04:40:13.705110 / 04:40:13.771890 | 0 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| F:/kakou/tools/ci/validate_replay_contract_preflight.py | 04:40:13.771890 / 04:40:14.179552 | 0 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| F:/kakou/tools/ci/validate_release_production_gate.py | 04:40:14.179552 / 04:40:14.307669 | 0 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| F:/kakou/tools/ci/validate_kubernetes_production_contract.py | 04:40:14.307669 / 04:40:14.471900 | 0 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| F:/kakou/tools/ci/validate_azure_key_vault_verifier_runtime_contract.py | 04:40:14.471900 / 04:40:14.575651 | 0 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

These Gates validate repository contracts, not deployed Kubernetes/Azure/GitHub behavior. Completed-document Gate results must be recorded after the document is fixed, rather than claiming that those future executions already occurred.

## Integrity, publication and retained boundaries

Before the fixture, all 109 baseline paths matched. Immediately before repair, baseline 109/109 and frozen fixture 1/1 matched. After repaired tests and before this document, protected 107/107, frozen fixture 1/1 and repaired production 2/2 matched. The intended final manifest has 111 paths: baseline 109 with only the two scoped production hashes superseded, plus this fixture and document. The final manifest and staged diff must be checked before publication.

Repaired production hashes:

- F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs: 51f6a92da9ef9b8ea7afbe48f1905be2a09ed543726a9a024a17be756a06827b
- F:/kakou/src/CodingAgent.Application/Observability/AgentDiagnostics.cs: b900fd4e39d8fb8b62f558e5dc043f2e835602ae4dca71cde4247673d6273c7b

Only those two production paths, the new fixture and this document are round746-owned. Do not edit/stage/publish/move/delete the inherited untracked files F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs, F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs and F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py. User files and CRM remain untouched.

Prior round745 b965c037e82ff9ea7bea73ad4d3b783fe6cdaa07 was independently verified on the exact remote branch. Its CI run 35181723521 completed/failure with three failed jobs, six skipped and zero listed execution steps. The repository-validation annotation says the job was not started because of recent account-payment failures or spending limits; the actual account condition is independently UNATTESTED. That SHA's four-read budget is exhausted and the run is closed; do not repoll it or any older closed run.

This substantive round's publication may use only bounded non-force push plus independent exact-ref verification, with at most four GitHub API reads total for its new SHA. No broad staging, artificial empty commit, account/settings/payment, credentials, TLS or security changes. At document freeze, no round746 commit/publication or new-SHA API read has yet happened.

Archive threshold remains 10,000,000,000 decimal bytes. Archive scan/cleanup is denied and must not be retried or worked around; current archive size/compliance is UNATTESTED. GitHub-only local retention remains incomplete; do not delete the active checkout, .git or protected paths. No new agent, task, checkout, backup, helper, tool/output/archive root was created. All inherited denied scopes remain closed.

Replay tuple remains exactly:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Primary references and acceptance limits

1. Official OpenTelemetry error-handling guidance, accessed 2026-09-17: `https://opentelemetry.io/docs/specs/otel/error-handling/`. It prioritizes application behavior over telemetry and requires runtime error isolation, subject to stated initialization/custom-handler caveats. This is design guidance, not a claim that .NET MeterListener itself is an OpenTelemetry-conformant SDK.
2. Pinned .NET source revision e2c1e00b3d0f96afb892fb261d5921565b400246: `https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Metrics/Instrument.common.cs`. Previously bounded-read bytes: 5,050, SHA-256 09c47806e24fa29294f1d4370d3b5bea6c7df66879e738ad5d7d741ebcdffabf. The completed inspected loop body directly dispatches NotifyMeasurement without catch; the initial signature/loop-start excerpt alone did not establish that.
3. Same pinned revision: `https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Metrics/MeterListener.cs`. Previously bounded-read bytes: 13,854, SHA-256 e90a5132b102ae3dc2c6454316084211c9e018cb49d8a64c6863abc1740d6960. The inspected NotifyMeasurement implementation invokes typed callbacks directly without catch. These bounded excerpts are not a full upstream audit.

The overall production goal stays ACTIVE. Real GitHub execution and Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain pending. A cached zero-finding audit, local tests and static deployment Gates cannot establish live production acceptance.
