# Durable-host receipt-signing recovery diagnostic isolation

Date: 2026-09-17 (round745). Baseline: 16fd5ab666f045ccc8ddd2b516d0f7599f956a89. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

This is a bounded reliability repair for signing-recovery diagnostics, with frozen public-host RED/GREEN tests, selected regressions, a cached direct/transitive NuGet audit and nine initial static Gates. Completed-document Gates and publication observations are recorded separately in the continuation handoff after these document bytes are fixed. This is not whole-service diagnostic safety or live production acceptance.

## Observed failure and bounded repair

In F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs, ScheduleDeveloperReceiptSigningRecoveryAsync increments the recovery count and then emits diagnostics before persisting recovery scheduling or settling the exhausted policy. Previously the occurrence counter, delay histogram, exhausted counter and two logs were unguarded. A synchronous observer exception could escape before the authoritative recovery decision reached the durable job snapshot.

On pristine production the frozen sentinel genuinely suspended the first orchestration, released it to throw DeveloperReceiptSigningUnavailableException, and observed the occurrence measurement through a real MeterListener that injected IOException. It then timed out awaiting the scheduled snapshot/event and released job claim. The last persisted job remained Running/Planning with the worker-start message. The healthy recovery and exhaustion controls passed. This demonstrates observed recovery-snapshot stranding: RED did not reach the later post-Stop ExecuteTask assertions and is not a direct asserted worker-task-fault result. Only these three cases ran RED, not the full 27-case fixture.

The host now calls three additive TryRecordDeveloperReceiptSigningRecovery* helpers in F:/kakou/src/CodingAgent.Application/Observability/AgentDiagnostics.cs and uses its existing TryLog around the two original logs. Helpers perform the original metric operation in try/catch, returning false on synchronous observer failure, with no fallback emission through a failing diagnostic pipeline. Host recovery authority does not depend on that diagnostic return value.

Preserved: all three metric instrument registrations, names, types and units; counter value 1; delay milliseconds and integer attempt tag; log levels, templates, arguments and ordering; recovery count and maximum; selected delay; journal/workspace finalization; persistence and fresh-manager takeover; exception classification; all existing fail-closed decisions. No lease, timer, expiry, budget, fenced-persistence or token-wiring algorithm, options, dependencies, source-lease scheduler or Replay tuple changed. The round743 exception graph and round744 terminal logging repairs remain intact.

A diagnostic OperationCanceledException is not caller cancellation and cannot authorize a false Cancelled outcome or bypass exhausted ManualRecovery. All caller tokens in this fixture are active. This round does not test a caller-cancellation matrix.

Scope limits: synchronous emissions at these five signing-recovery boundaries only. Blocking exporters/loggers, guaranteed all-listener delivery, recursive exception formatting, other diagnostic sites, live signing providers, real SQL or OS restarts and physical process-tree behavior are not repaired or proven here. Suppressing a diagnostic fault intentionally favors authoritative state correctness over guaranteed telemetry delivery.

## Frozen public-host fixture

File: F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics.cs

Bytes: 22952. SHA-256: 59e3f577841081003320011a2f2a8d46ab08e16e16d5ce803f9b096673dad75d.

The fixture was written once and frozen before the pristine build. There was no correction, refreeze, weakened assertion or fixture edit after RED.

| Group | Dimensions | Distinct identities |
| --- | --- | ---: |
| Healthy controls | Recovery success and exhausted ManualRecovery | 2 |
| Ordinary fault matrix | Both outcomes: occurrence, delay, scheduling log; exhaustion also: exhausted counter and log | 22 |
| Combined diagnostic faults | All applicable boundaries throw IOException, both outcomes | 2 |
| Separate metric-fault sentinel | Occurrence IOException, recovery success | 1 |
| New fixture total | Controls, ordinary matrix, combined cases and sentinel | 27 |

Metric modes use real MeterListener long/double callbacks with IOException or OperationCanceledException. Log modes are direct IOException, direct OperationCanceledException, real LoggerFactory throwing sink and real LoggerFactory throwing provider filter. The separate sentinel semantically overlaps one matrix case but has its own identity; the focused GREEN rerun is not additional distinct coverage.

Tests exercise public host methods with existing in-memory durable lease/journal stores and counting workspace helpers. A new orchestrator genuinely suspends on both calls. Assertions cover:

- Before first release: no signing diagnostics or workspace finalization/quarantine; after signing unavailability: one scheduled event, count 1, Running/Planning snapshot, no result/failure/completion, journal still Running with no finalization target/transitions, no workspace cleanup and released job claim.
- The unchanged 30-second initial/max backoff, maximum one recovery and zero jitter settings yield persisted NextAttemptAt more than 20 seconds ahead at observation. StopAsync is followed by assertions that the actual ExecuteTask completed without fault.
- A fresh manager reloads the same scheduled timestamp and recovery count. Only the existing in-memory store MakeNextAttemptDue helper makes the schedule due. Second orchestration has the same RunAttemptId, RunId and AttemptNo under a newer fence; production timing and lease logic are untouched.
- Recovery success performs one finalization and terminal success. A second signing failure exhausts the existing policy, performs one quarantine, emits the correct exhausted/manual-recovery events, and refuses RetryAsync before and after a third-manager reload.
- Exactly two orchestration calls and claims, no false cancellation/failure/source-recovery events, no workspace delete/archive, exact metric values and typed tags, original log templates and typed fields, and expected injected-fault ordering.

LoggerFactory tests intentionally register a healthy recording provider before the faulty provider; its filter fault is armed only at the target log. This does not cover every provider ordering. Reload is a new manager over persisted in-memory data, not live SQL or process restart.

## Measured RED, GREEN and regressions

All times below are UTC on 2026-09-17. Builds used the existing .NET 10.0.400 toolchain with Python subprocess, os.environ.copy() plus the established explicit environment from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. Existing SDK, output, cache and TEMP locations were reused. No restore, TRX or rawlog artifact was added.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <filter> --logger "console;verbosity=normal"
```

| Execution | Started / ended UTC | Exit | Result | Raw stdout SHA-256 |
| --- | --- | ---: | --- | --- |
| pristineBuild | 04:10:30.874043 / 04:11:01.145399 | 0 | 0 warnings / 0 errors | aca2c1e6ee4b0879f9e753fd41b07cfa19cffc9fbe2e7bc2707415548e4ed216 |
| repairedBuild | 04:17:09.096750 / 04:17:22.123854 | 0 | 0 warnings / 0 errors | a7d3739c7e89bb7504afc9a4856d7746ac7821d5817581d00c536d8af459aa2a |
| frozenRed | 04:12:27.999528 / 04:12:42.798958 | 1 | 2 passed / 1 failed / 0 skipped | be37705730ed7780b76d23201e10205c400508e3091113d05bff7b8dc02a836c |
| frozenGreen | 04:17:44.939134 / 04:17:49.161175 | 0 | 3 passed / 0 failed / 0 skipped | 761a1383c977e3062f21bc96598a95aadcee7bb322f918c868f4026b41c3e7fd |
| fullFixture | 04:17:49.161175 / 04:17:53.273616 | 0 | 27 passed / 0 failed / 0 skipped | 86f6868b1e8a4607656368a7025dc3e4bad21959e1d8f837572ba1d1dd2d70d7 |

RED stdout: 4,072 bytes; stderr: 178 bytes, SHA-256 0cab8326770ab9bfd1886d0ae47f7e6beb0a00422d1fa5812019bcc029aebb70. Actual dotnet exit was 1; the evidence wrapper accepted that expected failure. Other build/test executions in this document exited 0 with empty stderr.

Frozen RED/GREEN identity digest (same 3 identities): 7b3875418ec21337d7bd3f9cf8dc17ceb9049e16b8e62c7a2006af2f818fc812. Full fixture digest (27 identities): 9e9427b8f0f75cdfdc3fb33a1be79eecbf017133566ca096bce75260af4e1143. Identity digests hash sorted unique console identities joined with LF and a trailing LF; raw-output hashes are byte hashes, not normalized text hashes.

Exact frozen RED/GREEN filter:
```text
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_Sentinel|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_Healthy)
```

Full fixture filter:
```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_
```

The unchanged selected unit (69 clauses) and integration (4 clauses) filters are the first two text fences in F:/kakou/docs/plan-dependency-materialization-budget.md. Their SHA-256 values were verified before execution. DurableCommandExecutorTests remains ReceiptStructure_-only; no excluded lease/deadline or experimental worker fixture was selected.

| Regression group | Started / ended UTC | Passed, distinct | Filter SHA-256 | Raw stdout SHA-256 |
| --- | --- | ---: | --- | --- |
| selectedUnits | 04:18:19.884869 / 04:18:57.471075 | 8378 | cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b | 6c46f29134cfaaffd6c430ee120d3f46bc1247270036cfdc813bbd8b5a7fede7 |
| selectedIntegrations | 04:18:57.476538 / 04:18:59.689683 | 20 | 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337 | ef19724dd591825d63660c448d0625a360000944fea55cb3a13c2c7b7e30af84 |
| priorHost | 04:18:59.689683 / 04:19:02.132957 | 10 | 7535c1c548c5218b693e25d5466b064e2a943380af9f2f79d28e008f553abd2a | 02adbb8b926a9f37a76a3c392fb685bd638a1bb65e13a01f8f1cbc513cba0e33 |
| exceptionGraphs | 04:19:02.132957 / 04:19:11.437309 | 141 | 449f3d9fa55c105b80cdf144b7cdfd0bfb0c481a17c506bc6540ce43374edb4d | 6faf5d395d276209bf90d68805bfa913153d866a24224bd321e6723ee03f7b58 |
| relatedHost | 04:19:11.437309 / 04:19:13.771057 | 8 | 3ff877005972c4a569cd3c208542bfd1ef0b403d9c82998564cdcb86ed75af63 | 69627c1c7da4b838e7fc3df79d77a604251c6e4368a85cefe30043e57f706c69 |
| priorFailureDiagnostics | 04:19:13.772057 / 04:19:18.562291 | 61 | ea5a9d2d2230e6eaec30d9ae2a5fa98f23ee330ea58dd380bb9a1194ff39db69 | 2442e16c80de0b34987559bc092d989637a7b96c412b022c28ec6c22203a6cef |
| existingSigningRecovery | 04:19:18.562291 / 04:19:22.201723 | 3 | 12ba37636ef13bfb1f268fe1e776ef6fd2b4c945fedad1b0ab370a90fef628a5 | 261848606017cbeb13bf8b0f0433486e53807f054e1dcb10ff4ec572050c3ad2 |

All regression groups had zero failed and zero skipped. Parsed identities had zero overlap between groups. The 243 prior integration identities contain no ReceiptRecoveryDiagnostics_ identity; with the new 27, this is 270 distinct selected integration cases and 8,378 selected unit cases, not the entire solution test suite. The focused three-case GREEN run adds no coverage count.

Prior integration union identity SHA-256: 9d9f8c80670b850fc423da4b3efd6f9bfd11a1210ef6a44a80e3c5a2b4dfa3a6.

Additional unchanged integration filters:
```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_)
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_)
```

## Supply chain and initial static Gates

```text
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Cached audit: 2026-09-17T04:19:00.479501+00:00 through 2026-09-17T04:19:04.093684+00:00; exit 0; 23 projects; zero reported direct or transitive findings; 23 existing project.assets.json hashes matched before and after. Stdout 5,609 bytes, SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a; stderr empty. Fresh upstream advisory retrieval is NOT independently attested. NuGetAudit=true, mode=all, level=low, warnings-as-errors, locked restore and trusted signers remain unchanged.

Nine initial Gates ran with Python -B -W error -X utf8 and unchanged arguments read as data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/STATIC-GATES-FINAL.json. All exited 0 with empty stderr. Initial repository text hygiene validated 1,720 files. The same nine Gates will run on the fixed completed document before committing; those later results belong in the continuation handoff rather than a self-referential document rewrite.

| Gate in F:/kakou/tools/ci | Started / ended UTC | Raw stdout SHA-256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 04:19:04.094725 / 04:19:04.963289 | b7e653f02c888acd0be656f46a74a6fe5e9719a6447d7cab6630fe5387000aab |
| validate_dotnet_sdk_identity.py | 04:19:04.963289 / 04:19:05.037143 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 04:19:05.037143 / 04:19:05.576207 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 04:19:05.576207 / 04:19:05.643214 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 04:19:05.643214 / 04:19:05.712830 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 04:19:05.712830 / 04:19:06.120386 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 04:19:06.120386 / 04:19:06.253616 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 04:19:06.253616 / 04:19:06.427287 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 04:19:06.427287 / 04:19:06.492643 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Replay remains exactly:
```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Bounded official source evidence

Official .NET sources at immutable revision e2c1e00b3d0f96afb892fb261d5921565b400246 were read using bounded, verified-TLS, no-redirect HTTPS (20-second timeout, 2MiB cap, memory only) after the web reader returned no usable content. This is an excerpt check supporting fault injection, not a full upstream audit or validation of every deployed runtime.

1. Initial excerpt lines87-98 covered signatures and loop start,not dispatch body; follow-up completed observed loop body lines94-104 with direct NotifyMeasurement and no catch.
```text
https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Metrics/Instrument.common.cs
```
Read: 2026-09-17T04:06:24.440667+00:00 through 2026-09-17T04:06:24.973917+00:00; 5050 bytes; SHA-256 09c47806e24fa29294f1d4370d3b5bea6c7df66879e738ad5d7d741ebcdffabf. Completion read: 2026-09-17T04:11:33.021386+00:00 through 2026-09-17T04:11:33.639059+00:00, identical bytes/hash.

2. Observed NotifyMeasurement lines298-328 directly invokes typed callbacks,including long/double,without a catch. No observable-instrument aggregation claim based on this excerpt.
```text
https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Diagnostics.DiagnosticSource/src/System/Diagnostics/Metrics/MeterListener.cs
```
Read: 2026-09-17T04:06:24.974500+00:00 through 2026-09-17T04:06:25.427902+00:00; 13854 bytes; SHA-256 e90a5132b102ae3dc2c6454316084211c9e018cb49d8a64c6863abc1740d6960.

3. Read Log dispatch,per-provider LoggerLog catch/exception aggregation,filter IsEnabled call and ThrowLoggingError AggregateException excerpts;not a full upstream review.
```text
https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/Microsoft.Extensions.Logging/src/Logger.cs
```
Read: 2026-09-17T03:07:36.721281+00:00 through 2026-09-17T03:07:37.401556+00:00; 10849 bytes; SHA-256 e55dfdcffc528b0f08ffe50ada8ad54d5ef192814df0e13fcb2e6e508ad08692.

Instrument.RecordMeasurement dispatches to NotifyMeasurement, and the inspected long/double listener callback path invokes the user callback without a surrounding catch. The prior Logger.cs check observed per-provider Log error aggregation and the filter call outside that per-provider catch. These paths motivate testing real listener, provider and filter faults rather than assuming diagnostics are exception-free.

## Ownership, publication and outstanding acceptance

Before document creation, all 105 protected hashes, the frozen fixture hash and both repaired production hashes matched. Round745 owns only the two production files, its new fixture and this document. No inherited untracked LeaseDeadline fixture or experimental OTLP worker file was edited or staged. User files and CRM were not touched. The final ownership manifest will include 109 paths (107 baseline plus fixture and document) after these bytes are fixed.

Repaired host SHA-256: 60c7ed46ebdece045dda5b0f66c2cd3a56a6a8c4b61a566e5aa621b7e9267102.
Repaired AgentDiagnostics SHA-256: 9195acac590be612fd69f79841e3d28bea0d78416b879b1d73d7c2fccd64d9ec.

No new checkout, backup, helper, tool, rawlog, TRX, source-download or archive root was created. Existing output/cache locations were reused. The prior archive scan/cleanup denial remains closed; archive size and compliance with the user's 10,000,000,000-byte threshold are UNATTESTED. GitHub-only local retention is not yet achieved; do not delete the active checkout, .git, user files or protected untracked files.

The baseline round744 commit 16fd5ab666f045ccc8ddd2b516d0f7599f956a89 was independently confirmed on the exact remote branch at 2026-09-17T03:46:23.791630+00:00 through 03:46:24.305137+00:00 (HTTP 200). Its round743 parent is therefore published too; the older connection-reset blocker is superseded.

Round744 production-ci run 35179362437 completed/failure with three failed and six skipped jobs and zero listed steps. Its repository-validation annotation reported that jobs did not start because recent account payments failed or a spending limit needs increasing. The actual account/billing condition is independently UNATTESTED. That SHA used its four API reads and is closed: do not repoll it. Round745 publication must be bounded, non-force and followed by an independent exact-ref check, with at most four API reads for the substantive new SHA. Do not change account/payment/settings/credential/TLS/security controls as a workaround.

Live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remains pending. Local contracts do not attest a production image, deployed environment, real signing/recovery drill or account resolution. The overall optimization goal stays active.
