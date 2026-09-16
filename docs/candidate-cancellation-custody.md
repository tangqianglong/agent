# Candidate cancellation custody (round737)

Date: 2026-09-17 Asia/Shanghai; execution timestamps below are UTC on 2026-09-16. Baseline: 39b7c667f031cbb6363be8500238e328008f6222; branch codex/sql-fixture-cleanup-reliability.

**This bounded change: repository/local contract passed; live production acceptance pending.**

**Overall: repository/local contract NOT passed; live production acceptance pending.** Selected tests are not the full suite. Static Gates and a cached-assets audit do not establish actual production acceptance.

## Reproduced gap

Candidate generation/selection passed tokens to collaborators but did not consistently check them at return, admission, publication or fallback boundaries. A non-cooperative history/developer/Judge/reporter could return after cancellation and still cause a new collaborator call, candidate validation/publication, Judge fallback, selection adoption, or reviewer dispatch. A cancelled malformed developer result could be misclassified as rejection/Failed. A cancelled tampered Judge view could be classified as integrity failure even though no candidate should be consumed.

The frozen public regression reproduces this against unchanged round736 production: 20 passed, 66 failed. The same 86 identities and unchanged test bytes pass after the scoped repair. Four genuinely uncancelled end-to-end controls, six active malformed developer controls, two active Judge integrity controls and eight critical exception controls already passed before repair.

## Scoped repair and limits

Only the candidate-generation/selection region in F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs changes (17 inserted lines, including two comments):

- Check the existing effective cancellationToken at selection entry, after patch.candidates.started, and after Task.WhenAll before inspecting returned candidates.
- At each candidate's try entry and after history return, fence subsequent developer dispatch. Check after both direct and session developer returns before validation/capture/admission of their payloads.
- Check the ordinary candidate catch before converting a late failure to rejection. Check the common return after either candidate-created or candidate-rejected reporting. This prevents later lazy candidate invocations from entering collaborators once cancellation is observed.
- Check after patch.judge.started, after Judge history and after SelectBestAsync before integrity comparison, decision consumption or selection.
- Check the ordinary Judge catch before integrity comparison/fallback. Active ordinary failures still use deterministic fallback; active tampering still fails closed. Discarding a cancelled Judge view does not validate it or permit forged content to be used.
- Check before selection construction and before adoption; check after patch.selected before returning to the work-item review path. Cancellation inside that event occurs after adoption: the already adopted selection remains observable, but later patch.created/review work is fenced.

Task.WhenAll still drains all actually started tasks. There is no cancellation WaitAsync that abandons collaborators. Ordinary catch filters retain their exclusions for OperationCanceledException and DurableOperationException, and Judge integrity exceptions remain excluded. The existing duplicate durable exclusion in the candidate filter is untouched. Durable integrity exceptions still escape by identity; durable deadline exceptions still produce TimedOut even when caller cancellation is also requested. No finally-based check masks those exceptions.

These are cooperative checkpoints, not preemption, a global latency guarantee, or an interrupt for a collaborator that never returns. A cancellation racing a checkpoint can be observed at the next one. A candidate/selection or event already admitted before cancellation is not retroactively erased. The tests do not independently prove live lease-expiry/run-timeout timing; the implementation uses the existing effective token without adding or rewiring sources, timers, budgets or leases. Generic RememberAsync/ReportAsync, reviewer internals, validation, source integration, durable terminal success and cleanup are unchanged. Existing validation limits, snapshot ownership and deterministic scoring are unchanged.

## Frozen public regressions

File: F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.CandidateCancellation.cs

SHA-256: 5a6f883660a709703ec22f705103def998f9bf40ab9c3169d3684ee4a6d9c5b0

Filter:

```text
FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.CandidateCancellation_
```

| Cases | Coverage |
|---:|---|
| 30 | Direct/session developers, one/two candidates, distinct history/return/publication boundaries; exact entered prefix then run.cancelled. |
| 4 | Cancellation at candidate rejection publication stops subsequent candidate collaborator dispatch. |
| 6 | Active generation/selection before the actual patch.selected callback cancels; includes a rejected first candidate and valid second candidate, default empty rejected patch and retained diagnostics. |
| 4 | Genuinely uncancelled successful direct/session runs with one/two candidates; reviewer and commands run and source Sample.cs becomes sealed. |
| 12 | Null, invalid-path and ordinary-throw developer payloads, direct/session, caller cancellation active/inactive; active malformed results remain rejected and fail closed. |
| 10 | Null, unknown-ID, ordinary-throw, tamper and tamper-throw Judge payloads with cancellation active/inactive; active fallback and active integrity failure remain distinct. |
| 8 | Developer/Judge durable integrity/deadline exceptions, caller cancellation active/inactive; exception identity/deadline precedence preserved. |
| 12 | Actual asynchronous direct/session developer and Judge completions with valid/malformed/throw/tamper payloads. Incomplete TCS tasks, RunContinuationsAsynchronously, bounded 10-second guards, release in finally; no sleeps. |

The asynchronous developer cases let a second candidate actually finish while the first remains in flight. The run is incomplete before and immediately after caller cancellation until the delayed collaborator is released. After cancellation the exact tail is late return followed by run.cancelled, with no selection adoption/publication. This verifies draining rather than just a synchronously completed Task fixture.

The harness deliberately ignores collaborator tokens. Cancellation assertions include no reviewer/commands/source/workspace mutations, no later patch/review/validation/application/completion publication, no result changes/reviews, no unexpected error memory, unchanged producer patch serialization, disposed project lock and once-only noncancellable cleanup. Existing caller-cancellation workspace preservation is retained. Already-adopted selection at patch.selected is explicitly allowed. Existing fixture helpers, inherited tests and production exception classes are not edited.

## Executed local evidence

The pre-handoff process session33515 completed successfully as a wrapper: its build passed and its actual RED test process exited 1. The output was truncated before full RED statistics/hashes were retained. After collection, the unchanged pristine regression was run once more with bounded summary output before any production edit. The table's frozenRed is that repeat; the test fixture was not corrected or relaxed and the production baseline still matched SHA-256 e9dd593ee3a5176f2f711ba150d0e21864ebfc72b65878032e6235b690a83f63. All 88 inherited manifest entries matched at round start. The original partially collected RED interval was 2026-09-16T23:12:21.149696+00:00 to 2026-09-16T23:12:26.146003+00:00; it is not counted as a separately attested test denominator.

| Invocation | UTC interval | Actual process exit | Passed / failed / skipped or build | stdout SHA-256 |
|---|---|---:|---|---|
| pristineBuild | 2026-09-16T23:11:53.312658+00:00 to 2026-09-16T23:12:21.149696+00:00 | 0 | 0 warnings / 0 errors | 1360b6c0ac8ca14f0ab52f4fc29aa47886ffdab5a21bf38b8ea55c227b08f3c7 |
| frozenRed | 2026-09-16T23:14:42.913111+00:00 to 2026-09-16T23:14:46.571764+00:00 | 1 | 20 / 66 / 0 | d6717d6595d978b1905fe6208a324bebaf56a929ec158450d95badab700121d1 |
| greenBuild | 2026-09-16T23:16:21.028815+00:00 to 2026-09-16T23:16:33.257652+00:00 | 0 | 0 warnings / 0 errors | e6ca32306c01966743ddaf4a1a9b6b9e50c08b82cfbd82030432113e459f4816 |
| frozenGreen | 2026-09-16T23:16:33.257652+00:00 to 2026-09-16T23:16:37.978116+00:00 | 0 | 86 / 0 / 0 | 1a49df325c14c92f65bbf2f9df2276a6eba8ef7b738cf6e31ae4b2a3b513f45b |
| selectedUnit | 2026-09-16T23:17:40.008324+00:00 to 2026-09-16T23:18:01.754332+00:00 | 0 | 7132 / 0 / 0 | 393ab87995257203b758903b62c2161814dbc10adde5c792a43c68ad33d97d35 |
| localIntegration | 2026-09-16T23:18:01.773108+00:00 to 2026-09-16T23:18:06.549769+00:00 | 0 | 20 / 0 / 0 | c5279a2149741460fd82d3d5b0271ce57eec33da38b936ee71a1060a14161a67 |

Frozen RED stderr SHA-256: 0670c935b4dd76f5fb176760bdddacf339a46c2c7a99b71844f6f35b55d786f7. All repaired executions in the table have empty stderr. Test identities come from actual Passed/Failed/Skipped console records, not wrapper exit status; sort complete names, UTF-8 encode and append a trailing LF. Frozen RED/GREEN identity SHA-256: d8f185f5e14767165f40187102db5afa725bbb261a2b29c6394ded9f0c6b2ea3.

The unchanged 69-clause selected unit filter ran **7132 unique passing cases**, including all 86 new identities (matching the frozen digest), zero failures/skips. Unit identity SHA-256: 17687b9b841c47e34574d8dd98fa92612ef4cd94467b02f57d82e42eda3d6d72. The unchanged four-clause local integration filter ran **20 unique passing cases**, zero failures/skips; identity SHA-256 d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158. **7152 selected passes is not a full-suite pass**; do not add the separate 86-case execution to this denominator.

Exact inherited filters are the first two text fences in F:/kakou/docs/plan-dependency-materialization-budget.md, protected and hash-checked before execution. Unit SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b; integration SHA-256 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337. DurableCommandExecutorTests remains ReceiptStructure_-only; no selection widening or hidden full-suite claim.

Build/test use the inherited SDK 10.0.400 and Python process environment, existing output/TEMP/cache roots, Release, --no-restore; tests use --no-build and console logging only. No new rawlogs, TRX, archive/tool roots, backup, checkout or helper script is retained.

### NuGet and static Gates

Executed inherited command: dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore.

Audit UTC interval 2026-09-16T23:18:06.552766+00:00 to 2026-09-16T23:18:09.793570+00:00: process exit 0, 23 projects, zero reported direct/transitive vulnerabilities/problem logs, empty stderr. All 23 named cached asset hashes matched the inherited baseline and remained unchanged. stdout SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. NuGetAudit=true/all/low, warnings-as-errors and the restore boundary remain intact. **Fresh advisory attestation is UNATTESTED**; a cached-assets/no-restore audit is not proof of advisory freshness.

Nine unchanged initial Gates passed from 2026-09-16T23:18:35.018641+00:00 to 2026-09-16T23:18:37.273655+00:00, all process exit 0 and empty stderr. Python -B -W error -X utf8 is used with the inherited scripts and arguments. The completed-document nine-Gate rerun is required before staging; its execution evidence is kept separately rather than embedding a self-referential document digest.

| Gate | Initial stdout SHA-256 |
|---|---|
| validate_repository_text_hygiene.py | 53818096c75152e279e25b48bbb321f41927945cb48bf02720dbddb2ab4d0972 |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

## Publication scope and remaining acceptance

Only the orchestrator source, new frozen test and this document are eligible for scoped nonforce publication. All 87 protected paths matched after repair and verification. Source SHA-256: c308bb8fe4c0dacf48b92fcbbd223b471dd50020ac5e57c2948a3f2481f9e414. The three inherited untracked lease/worker files, user files and CRM are untouched and excluded from staging/publication.

Replay is unchanged:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

Prior production-ci run 35158770506 belongs only to baseline 39b7c667f031cbb6363be8500238e328008f6222: completed/failure, three failed jobs, six skipped jobs, zero listed/executed steps, with a platform billing/payment/spending annotation. That and earlier observations are closed, must not be repolled, and cannot serve as evidence for this future commit. Only a genuinely new published SHA may receive at most four bounded, verified-TLS/no-redirect GitHub API requests. Account billing state is independently UNATTESTED; no account/payment/security configuration is changed.

Full-suite/TLS gaps, unadopted lease/worker work, fresh advisory attestation, broader resource/recovery bounds and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain incomplete. Denied scopes and archive scan/cleanup are not retried or worked around. Current archive size and compliance with the 10000000000-byte threshold are UNATTESTED. The working checkout remains; GitHub-only local retention is incomplete. Publication does not authorize deletion of checkout/.git or changes to credentials, TLS or account configuration.

## Primary implementation references

Official Microsoft documentation retrieved with web.run on 2026-09-16 UTC (2026-09-17 Asia/Shanghai), without retaining an external checkout or dependency:

- `https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads`: cooperative cancellation and listener responsibility; ThrowIfCancellationRequested is a caller-side checkpoint, not forced interruption.
- `https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.task.whenall?view=net-10.0`: aggregate completion waits for all supplied tasks and retains fault/cancellation semantics. The original Task.WhenAll is retained, not replaced with an abandonment wrapper.

Next safe candidate: independently reproduce a remaining bounded resource or later-phase cancellation-return gap, excluding durable terminal success, denied scopes and timer/lease wiring. Freeze a public regression before repair. No next-round fixture or production edit is included here.
