# Durable-host terminal failure diagnostic isolation

Date: 2026-09-17 (round744). Baseline: a6c16c568fa8af34265348437f5f031c41e629a3. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

This records one bounded host reliability repair, a frozen public-host RED/GREEN fixture, selected regressions, a cached direct/transitive dependency audit and nine initial static Gates. Final-document Gate and publication observations are recorded separately in the continuation handoff after these document bytes are fixed. This is not a full production acceptance report or a whole-service logging safety guarantee.

## Observed failure and repair

CompleteFailedJobAsync in F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs freezes the run finalization target, persists an intermediate Running/Integrating snapshot, and settles the authoritative journal/workspace before logging the failure. Its previously unguarded LogError invocation occurs before terminal Failed snapshot/event publication. A synchronous logger exception can escape that boundary.

On the unchanged host, the frozen throwing-logger sentinel passed its assertions for ManualRecovery journal status and finalization target plus one workspace quarantine. It then timed out awaiting terminal job/event publication. The last persisted snapshot remained Running/Integrating, with the existing message that ManualRecovery had been frozen and fenced workspace finalization was in progress. Twelve healthy controls passed. This directly demonstrates snapshot stranding after diagnostic failure. RED did not reach the later post-Stop ExecuteTask assertions, so it is NOT direct evidence of an asserted worker-task fault. Only the sentinel plus healthy controls ran RED; the entire 61-case matrix was not run against pristine production.

The production change wraps only that existing LogError invocation in the existing TryLog helper. A diagnostic IOException, OperationCanceledException or LoggerFactory dispatch failure must not prevent terminal publication after authoritative finalization. The original failure exception object, formatted message/template, JobId and call ordering remain intact. No fallback log is attempted through the same faulty logger.

Unchanged: manual-recovery classification (including round743 graph traversal), failure/manual-recovery/denied/expired/overload projection, journal/workspace finalization, Message/ToString handling, approval and retry decisions, leases/timers/deadlines/token wiring, options, dependencies and Replay. In particular, a diagnostic OperationCanceledException is not authority to turn the job into Cancelled or permit automatic replay.

Scope limits: only this synchronous terminal failure log is isolated. Blocking loggers, recursive exception formatting/StackOverflow, arbitrary throwing Message getters, durable log delivery, logger metrics and other log sites are not repaired or proven safe. Catching diagnostic failures intentionally favors terminal correctness over guaranteed diagnostic delivery.

## Frozen public-host fixture

File: F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.FailureDiagnostics.cs

SHA-256: aa6c6dda39bc9a1758099b9cb5b4cadf190441d1837c65c736788713f5ad328a

The 13,382-byte fixture was written once and frozen before the pristine build. There was no correction, refreeze, weakened assertion or fixture edit after RED.

| Group | Dimensions | Distinct test identities |
| --- | --- | ---: |
| Healthy controls | 6 failure kinds x2 request-token states | 12 |
| Diagnostic fault matrix | 4 logger modes x6 failure kinds x2 request-token states | 48 |
| Separate throwing-logger sentinel | Process uncertainty, active token, direct IOException logger | 1 |
| New fixture total | Controls, matrix and separate sentinel | 61 |

Failure kinds: command-process uncertainty (ManualRecovery), ordinary failure, denied approval, expired approval, prompt-memory QueueFull and CapacityTimeout. Tokens are active or cancelled by the caller while the orchestrator is genuinely asynchronously suspended. Logger modes are direct IOException, direct OperationCanceledException, real LoggerFactory throwing sink and real LoggerFactory throwing provider filter. Healthy controls retain the original diagnostic payload and public projection.

The tests use existing in-memory durable lease/journal stores, a counting workspace manager and the existing asynchronously suspended orchestrator. They verify no early diagnostic or workspace cleanup, terminal journal status and finalization target before observing the target diagnostic, then:

- terminal Failed snapshot/result with the exact failure/public message and unchanged cancellation-request flag;
- overload failure codes and retry seconds in the snapshot, result and terminal event; the private queue-capacity marker is absent from the public failure reason;
- exactly one correct job.failed or job.manual-recovery-required event, with no opposite terminal failure, false completion/cancellation or automatic recovery scheduling;
- once-only orchestration and the correct once-only quarantine/finalization, with no workspace delete/archive;
- quarantine context/lease run-attempt identities, and manual-recovery retry refusal before and after fresh-manager reload;
- the original exception object and formatted diagnostic JobId/message are retained; exactly one injected diagnostic fault (zero for healthy controls);
- after StopAsync, the actual ExecuteTask is completed and not faulted, rather than relying on StopAsync alone.

Reload is a fresh manager reading an in-memory persisted snapshot, not a real SQL or OS process restart. LoggerFactory cases deliberately place a healthy recording provider before the fault provider; the filter fault is enabled only after the healthy provider observes the target diagnostic. These cases do not prove every possible provider ordering. The separate sentinel overlaps one matrix scenario semantically but has its own test identity; rerunning the 13-case focused filter does not add 13 new unique cases.

## Measured local execution

All timestamps below are UTC on 2026-09-17. Raw byte hashes are calculated before decoding/newline normalization. Completed identities are parsed from splitlines(), sorted uniquely and hashed as UTF-8 with a trailing LF.

| Invocation | Started UTC | Ended UTC | Exit | Passed / failed / skipped |
| --- | --- | --- | ---: | --- |
| pristineBuild | 03:07:37.401556 | 03:08:36.522451 | 0 | n/a |
| frozenRed | 03:17:15.720241 | 03:17:28.328444 | 1 | 12 / 1 / 0 |
| repairedBuild | 03:30:49.480811 | 03:31:05.877370 | 0 | n/a |
| focusedGreen | 03:31:45.206063 | 03:31:48.767436 | 0 | 13 / 0 / 0 |
| fixtureGreen | 03:31:48.767436 | 03:31:53.631703 | 0 | 61 / 0 / 0 |
| selectedUnits | 03:32:33.404547 | 03:33:30.473776 | 0 | 8378 / 0 / 0 |
| selectedIntegrations | 03:33:30.483931 | 03:33:34.250462 | 0 | 20 / 0 / 0 |
| priorHost | 03:33:34.250462 | 03:33:37.100133 | 0 | 10 / 0 / 0 |
| graphRegression | 03:33:37.100133 | 03:33:46.980673 | 0 | 141 / 0 / 0 |
| relatedHost | 03:33:46.980673 | 03:33:49.532410 | 0 | 8 / 0 / 0 |
| nugetAudit | 03:33:18.307130 | 03:33:22.387212 | 0 | n/a |

Pristine build exit0 is attested, but its original tool display was truncated; no independently captured warning count is claimed. Repaired build reported 0 warnings and 0 errors. All GREEN and selected regression invocations completed with zero failed/skipped tests.

Selected unit coverage is 8,378 distinct identities. The unchanged prior integration filters produced a disjoint union of 179 identities (20 selected integrations, 10 process-uncertainty host tests, 141 graph tests, 8 related finalization/integrity host tests). None has the new FailureDiagnostics_ prefix. Together with the completed 61-case new fixture, measured distinct integration coverage is 240, not 253. This is selected coverage, not the entire repository test suite. The 179-case union digest is 61793ab1dec367506d79cbc3e6ef5c5962cddd6f9fa0f49afbedbc1cf39ade49; no merged 240-case output digest is claimed.

An initial RED run also reported 12 passed/1 failed. The first compact recapture repeated that run but its evidence-wrapper regex mishandled CRLF and reported zero parsed identities; its guard correctly rejected the capture. Only the in-memory parser was fixed to use splitlines(), and the same frozen filter was rerun. The accepted frozenRed record below is the final 13-identity capture. Zero parsed identities in the rejected wrapper are not zero executed tests. No repository test or validator was changed to repair this evidence parser.

| Invocation | Raw stdout bytes | Raw stdout SHA-256 | Unique identity SHA-256 |
| --- | ---: | --- | --- |
| pristineBuild | 4491 | 7e4143ff694e6e9b8ad7bcc835d9d00a233d9e86d58e0ed69dbaa54c0e0a0ee4 | n/a |
| frozenRed | 5832 | 4c8106edd537f33b912def400f9a253bc6999eb200182c673d79767f0baec414 | 5a719b92453379ec4b186bf4c4b006f07f41b24008042388b64a333cce220e66 |
| repairedBuild | 4491 | bfaafffb16fb3505824c43063f4ec44198e99b7bf8b0ed9da98f1f55a29bc350 | n/a |
| focusedGreen | 3001 | 28dd6159e36e4167305c8c10174b3fcfcd43416cc23ed28d5531c3bbdd9dc99f | 5a719b92453379ec4b186bf4c4b006f07f41b24008042388b64a333cce220e66 |
| fixtureGreen | 11965 | e480b0d80c7a2085f2c3ed07f75c32563e77fcde0ce34a57674a0ef163b0dabe | 2d13c94148303a9d88e05ea62646b06ff3ad5839fe33cb758abc1a0494fc3377 |
| selectedUnits | 1496075 | a31bdd21d570678b848497e4cdf1378fd0b5856c65f4a5a4e9d64cd43f4f50b2 | 64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8 |
| selectedIntegrations | 7530 | b2e42788d06ce222dcce26afebed90296174063957de5981daa23d9f8f35f00b | d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158 |
| priorHost | 2622 | cf0e609b82a42dfcc78ff4afa2d3795c6bc763acf888b79960b590f1896cc182 | 64edaa83041d6a31d2fa970c6dfe7d44b4375d677289758375e2cf06922e4ba6 |
| graphRegression | 29897 | 8d791746e2900c89685bda2e198dde7eb87504d65fbd914285c4048ba0b1f712 | 7a3a1b2034396a57e91fdb950001ee09a48621e1fadf77d87cc58932596189bc |
| relatedHost | 2199 | c815d613066526fab3b5f5070dfef8ec6ad223e209c204ab8deaacbc6cddbef9 | d1fe83966596115fb19858e8bf8166e3f8041eb74f33f7ab74ef897ffedfddce |
| nugetAudit | 5609 | 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a | n/a |

The accepted frozenRed stderr is 176 bytes, SHA-256 08545c784bc2a8231d986d165fdad162790985bed25c5838114063dcd23b6072. All other invocations in the table have empty stderr, SHA-256 e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855.

## Reproducible command and filter boundaries

Use the existing .NET SDK and Python runtimes, with os.environ.copy() overlaid by the explicitEnvironment data in F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. The existing SDK, NuGet caches, build outputs and TEMP locations are reused; do not create new helper/output/archive roots or execute sealed helpers. Commands run from F:/kakou.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact filter> --logger "console;verbosity=normal"
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Frozen RED and focused GREEN filter:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_Sentinel|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_Healthy)
```

Full fixture filter:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_
```

Unit and selected integration filters are unchanged from the first two text fences in F:/kakou/docs/plan-dependency-materialization-budget.md. Their SHA-256 values are cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b (69 clauses) and 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337 (4 clauses). DurableCommandExecutorTests coverage stays ReceiptStructure_-only.

Additional unchanged host filters:

```text
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_
FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_
(FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_)
```

## Supply chain and initial Gates

The explicit direct/transitive NuGet vulnerability command inspected 23 projects and verified all23 preexisting project.assets.json hashes before and after. Exit0; no direct or transitive vulnerability findings; no error/warning logs; assets unchanged. This is a cached-assets audit: fresh upstream advisory retrieval is NOT independently attested. NuGetAudit=true, mode=all, level=low, warnings-as-errors, locked restore and trusted-signers boundaries remain unchanged.

Nine initial Gates ran as Python -B -W error -X utf8 with the unchanged command arguments from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/STATIC-GATES-FINAL.json. All exited0 with empty stderr. Initial repository hygiene validated1,718 files. The same nine Gates will be run on the fixed completed document before committing; those later observations belong in the continuation handoff rather than a self-referential document rewrite.

| Gate in F:/kakou/tools/ci | Started / ended UTC | Raw stdout SHA-256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 03:33:22.392942 / 03:33:34.628455 | 4275b83ee7479170310450442232cabe39dda668e24f5211ae2b249be1b3091e |
| validate_dotnet_sdk_identity.py | 03:33:34.628455 / 03:33:34.717702 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 03:33:34.717702 / 03:33:35.343820 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 03:33:35.343820 / 03:33:35.431229 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 03:33:35.431229 / 03:33:35.520229 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 03:33:35.520229 / 03:33:35.960692 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 03:33:35.960692 / 03:33:36.112274 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 03:33:36.112274 / 03:33:36.393764 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 03:33:36.393764 / 03:33:36.513857 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Replay remains exactly:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Bounded primary-source check

The official .NET monorepo Logger.cs at this immutable revision was read through a bounded, verified-TLS, no-redirect HTTPS request (memory only, 20-second timeout, 2MiB bound), after the web reader returned no usable content:

```text
https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/Microsoft.Extensions.Logging/src/Logger.cs
```

Read at 2026-09-17T03:07:36.721281+00:00 through 2026-09-17T03:07:37.401556+00:00; 10849 bytes; SHA-256 e55dfdcffc528b0f08ffe50ada8ad54d5ef192814df0e13fcb2e6e508ad08692. Reviewed excerpts cover provider dispatch, filter IsEnabled, provider-fault accumulation and ThrowLoggingError. Provider Log exceptions are accumulated and raised as AggregateException. Filter invocation is outside the per-provider LoggerLog catch; not all filter faults are aggregated. This supports using the real LoggerFactory path in the fixture, not assuming logging APIs are exception-free. It is a bounded excerpt review, not a full upstream audit or proof of every runtime deployment.

## Ownership, publication and outstanding acceptance

Before this document was written, all103 protected hashes, the frozen fixture hash and the repaired host hash matched. The production host changed only at the one terminal diagnostic invocation. The scoped round744 commit is limited to the host, new fixture and this document. The inherited LeaseDeadline fixture and two experimental OTLP worker files are neither edited nor staged. Prior fixtures/source/docs, user files and CRM remain untouched.

No checkout/backup/helper/rawlog/TRX/source-download/archive root was created. Existing output/cache locations were reused. Archive scan/cleanup remains closed following the prior denial; size and compliance with the user's 10,000,000,000-byte threshold are UNATTESTED. GitHub-only retention is not yet achieved: do not delete the local checkout or .git while commits remain unpublished.

The round744 baseline commit is itself local-only at document time. The last independent remote ref observation was c52e1336bff68571851289954f79f930eb8ce5a4; previous non-force pushes failed with connection resets. Publication must use a bounded non-force push and independent exact-ref confirmation; a successful local commit does not imply publication. Do not repeatedly poll the closed prior CI run or change credential/TLS/account/payment/security settings to work around the blocker.

Live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remains pending. No production image, deployment, account resolution or external infrastructure drill is attested by these local checks. The overall optimization goal stays active.
