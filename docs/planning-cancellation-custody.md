# Planning cancellation custody (round736)

Date: 2026-09-17 Asia/Shanghai; execution timestamps below are UTC on 2026-09-16. Baseline: f7043750667de8ec2477f0862058f30950fed0af; branch codex/sql-fixture-cleanup-reliability.

**This bounded change: repository/local contract passed; live production acceptance pending.**

**Overall: repository/local contract NOT passed; live production acceptance pending.** Selected tests are not the full suite. Local static Gates and cached-assets audits do not establish live production acceptance.

## Reproduced gap

The planning path passed cancellation tokens to collaborators but usually assumed a successful return meant processing could continue. A non-cooperative collaborator can return after cancellation. The original try-entry check inspected only the run-timeout token rather than the existing caller-linked effective token. After workspace, index, memory, history and planner returns, the orchestrator could consume late data, mutate/adopt/publish a plan, or enter the next collaborator. Malformed late payloads could be classified Failed instead of Cancelled. A validation-only plan normalized to zero work items and bypassed the work-loop cancellation check, allowing validation to start after plan.created cancellation.

## Scoped repair

- Use the existing effective cancellationToken at try entry; no token-source, timeout, budget, lease or execution-context wiring changes.
- Recheck after planning.started, after lock acquisition has been linked to the existing lease-lost token, after EnsureActiveAsync, and after requirement memory, workspace, index, project-memory, project.indexed and history returns.
- Separate the index await from snapshot capture and the history await from enumeration. Check cancellation before consuming either returned payload.
- Recheck after the planner returns, before raw admission, normalization or snapshot consumption. Keep raw limits, complete graph validation, dependency materialization bounds, normalization and both effective-plan validators unchanged.
- Check before adopting the owned plan into the result, after the plan-memory write and after plan.created. The last check fences both nonempty work dispatch and empty-plan validation.
- Keep generic RememberAsync/ReportAsync helpers, terminal source-integration finalization and cleanup behavior untouched. A durable terminal success must not be rewritten by these planning-only checks.

These are cooperative boundary checks, not preemption inside collaborator code, synchronous graph loops, enumeration, logging or serialization. A collaborator that never returns is not made interruptible by this change. A cancellation racing a checkpoint may be observed at the next checkpoint; there is no global cancellation-latency or synchronous normalization CPU bound. The caller-cancellation regressions do not independently prove live lease expiry or run-timeout timing. Checks use the existing effective token rather than introducing new token ownership.

Cancellation during an already-entered plan-memory write does not erase the adopted plan or that write. Those facts remain in the result and memory; only the subsequent plan.created event/dispatch is fenced. Before the planner-return checkpoint passes, the cancelled returned producer plan is not admitted, normalized, adopted or published. This is not a promise that a producer plan cannot be mutated if cancellation occurs later during synchronous normalization.

## Frozen regression design

New fixture: F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.PlanningCancellation.cs.

Exact filter: FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.PlanningCancellation_

The final fixture has 44 cases:

1. 22 cases: entry plus ten planning stages, each with retained-work and removable-validation-only plans. The latter normalizes empty.
2. Two controls allow all planning to finish uncancelled, then cancel only at the actual plan.created callback to fence subsequent work. Both assert the exact adopted/serialized plan; these are not uncancelled end-to-end runs.
3. 14 controls: cancellation off/on for null plan, whole-graph cycle, missing dependency, 4097 raw steps against default 4096, 25 dependencies against default 24, null returned index, and history containing a null entry. All seven active malformed controls must still fail closed, record an error and never publish a plan. Cancelled malformed late payloads must not be consumed or misclassified as a failure.
4. Six genuinely asynchronous planner-return cases: work, empty, null plan, cycle, raw-step limit and dependency limit. An incomplete TaskCompletionSource with RunContinuationsAsynchronously is released only after actual planner entry, an incomplete-run observation and caller cancellation. Bounded 10-second WaitAsync guards replace arbitrary sleeps; assertions are not timing thresholds.

Exact entered-stage order:

```text
planning.started
requirement.memory
workspace.return
index.return
project-memory.set
project.indexed
history.return
planner.return
plan.memory
plan.created
```

Each cancellation case asserts the entered prefix followed by run.cancelled, no later stage, no unexpected error, no developer or command calls, no changes or validation/work/patch/completion publication, unchanged source Sample.cs, lock release where acquired, and noncancellable cleanup. Existing caller-cancellation workspace preservation is retained. History is not enumerated after cancellation at its return. Before plan.memory, producer serialization and original step/dependency list identities remain unchanged and result/memory contain no plan. At plan.memory or plan.created cancellation, the already adopted plan and write are explicitly allowed and asserted.

The workspace wrapper uses fixture-owned workspaces and deliberately ignores cancellation internally, as do the other planning adapters. This tests orchestration responsibility, not merely adapters that throw themselves. Existing fixture helpers and inherited tests are unmodified.

### Draft correction before production edits

The first compiled draft SHA-256 was b51830a7a361540481b53762414a1b0be0bf5a1337845b2949b4a201f2ec858f. Its pristine build passed; its first run passed 10 and failed 34, process exit 1 (the evidence wrapper itself exited 0). The draft invalid-index control used Files=[null!]. Existing OrchestrationProjectIndexSnapshot deliberately preserves null entries; that payload is not rejected at the planning snapshot boundary, so the active control was incorrectly specified.

Before editing production, only that input was corrected to a null returned index via a fixture flag. Expected status, trace, no-dispatch and producer-ownership assertions were not relaxed. The final frozen fixture SHA-256 is 8b28cfc9221905a9a3dd7ca50ee1958d40083430731cc9e74f86ec31e9c2b148. Production still matched baseline SHA-256 195ab6a838b1db716218ada5c4d8443595bcb7dc4a2a1967903fb15d7806b7a0; all 86 inherited manifest entries matched. The corrected pristine run passed 11 and failed 33, including seven passing active malformed controls. Exactly the same final frozen fixture and 44 identities then passed after repair. The draft is disclosed rather than counted as final RED evidence.

Draft stdout SHA-256: e36ce8c84140647093c4a946d08141ed58f1a948664fac40bcc8c7c69fe357a9; stderr SHA-256: da39600a83c635b79b4cc404c17e1238a1d97be5d41af5b3b705093a43c3e083. Final RED stderr SHA-256: bdbbab3b033e0a2be98c088900244fc7e0c73357528413879578a2d737def33b.

## Executed local validation

| Invocation | UTC interval | Process exit | Passed / failed / skipped or build | stdout SHA-256 |
|---|---|---:|---|---|
| frozenPristineBuild | 2026-09-16T22:32:38.761323+00:00 to 2026-09-16T22:32:43.916391+00:00 | 0 | 0 warnings / 0 errors | 960eed78173454228280a822037b4900056a553473883011be80fdbf99ba24a3 |
| frozenRed | 2026-09-16T22:32:43.916391+00:00 to 2026-09-16T22:32:46.796873+00:00 | 1 | 11 / 33 / 0 | 28e6e2055ef5191a698b6f20ff317d2bb21b022456e47e7a7237ce5611c02e27 |
| greenBuild | 2026-09-16T22:33:44.612564+00:00 to 2026-09-16T22:33:55.811927+00:00 | 0 | 0 warnings / 0 errors | 5349696af11603c71fed53b3e4aa8915d4d3c5ca3f4886d53b2d40971db36651 |
| frozenGreen | 2026-09-16T22:33:55.811927+00:00 to 2026-09-16T22:33:59.191999+00:00 | 0 | 44 / 0 / 0 | eccf46927a3eac294660bfd0dce285e5fa022ed10a6f9ea210346a2f54b9965b |
| selectedUnit | 2026-09-16T22:34:57.675937+00:00 to 2026-09-16T22:35:19.333548+00:00 | 0 | 7046 / 0 / 0 | 9887dc934bc6770a1c35eaee8c34f98d55a5d5b1c1dbce0e624e1d2abf8c8970 |
| localIntegration | 2026-09-16T22:35:19.333548+00:00 to 2026-09-16T22:35:24.275906+00:00 | 0 | 20 / 0 / 0 | 43a52eaf982252867a16da69e6057d4c8079ee0eb526ec630c664c59ecd63c6e |

All repaired executions above had empty stderr. Final RED and GREEN sorted identity SHA-256: 16bd11dc448faf9a62aa057c16d4a638dead153e5982a6aef34f68ec2362f4d5. Identity hashes sort full console test names, encode UTF-8 and append a trailing LF. The parser uses the actual Passed/Failed/Skipped console records, not merely the wrapper exit code.

The unchanged inherited selected unit filter ran **7046 unique passing cases**, including all 44 new cases (matching the frozen identity digest), zero failures/skips. Unit identity SHA-256: c90e43df89e8238873cb5f554aac26533f0acab99f9537eedcaa6754e87b74bd. The local integration selection ran **20 unique passing cases**, zero failures/skips, identity SHA-256 d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158. **7066 selected passes is not a full-suite pass.** Do not add the separate 44-case execution to that denominator.

The exact 69-clause unit and four-clause integration filters remain in the first two text fences of F:/kakou/docs/plan-dependency-materialization-budget.md (protected and unchanged). They were read and hash-checked before execution. Unit filter SHA-256: cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. Integration filter SHA-256: 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337. DurableCommandExecutorTests remains ReceiptStructure_-only; no expansion into inherited denied scopes.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact filter> --logger "console;verbosity=normal"
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Dotnet ran through Python subprocess with os.environ.copy() plus the inherited explicitEnvironment from NUGET-AUDIT-CACHED-ASSETS-FINAL.json under F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915. This is metadata only; no sealed helper is executed. Existing SDK, TEMP, cache and output roots are reused. No restore, new rawlog/TRX, checkout, backup, SDK install or tool/archive/output root is introduced.

## NuGet and static Gates

Audit UTC interval 2026-09-16T22:35:25.715123+00:00 to 2026-09-16T22:35:28.928059+00:00: process exit 0; 23 projects, zero reported direct/transitive vulnerabilities or problem logs, empty stderr. All 23 named cached asset hashes matched the inherited baseline and remained unchanged. stdout SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. NuGetAudit=true/all/low, warnings-as-errors and the existing restore boundary remain intact. **Fresh advisory attestation is UNATTESTED**; this is a cached-assets/no-restore audit, not proof that all advisories are current.

Nine unchanged Gates passed from 2026-09-16T22:36:26.652398+00:00 to 2026-09-16T22:36:28.906475+00:00, all process exit 0 and empty stderr. Commands use Python -B -W error -X utf8 and the inherited scripts/arguments. A second completed-document nine-Gate pass is required before staging; its evidence is kept separately to avoid a self-referential document digest.

| Gate | Initial stdout SHA-256 |
|---|---|
| validate_repository_text_hygiene.py | f83079d394c4cee24820aa3971dce85d24e44e1161133d3695e0c9c22a3acf20 |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

## Publication scope and remaining acceptance

Only F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs, the new frozen test file and this document are eligible for scoped nonforce publication. All 85 protected paths matched after repair. Source SHA-256: e9dd593ee3a5176f2f711ba150d0e21864ebfc72b65878032e6235b690a83f63; test SHA-256: 8b28cfc9221905a9a3dd7ca50ee1958d40083430731cc9e74f86ec31e9c2b148.

The three inherited untracked lease/worker files, user files and CRM are untouched and excluded from staging/publication. Generic reporting/remembering, terminal integration, lease deadlines, timers and token-source wiring are unchanged. Replay is exactly:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

Prior CI run 35156334353 belongs only to baseline f7043750667de8ec2477f0862058f30950fed0af: terminal failure, three failed jobs, six skipped jobs, zero listed/executed steps and a platform billing/payment/spending annotation. It and older runs are closed, must not be repolled and must not be borrowed as evidence for this future commit. Only a genuinely new published SHA may receive at most four bounded verified-TLS/no-redirect GitHub API requests. Remote CI success and independently verified account billing state are not claimed.

Full-suite/TLS gaps, unadopted lease/worker work, fresh advisory attestation, broader resource/recovery bounds and actual GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain incomplete. Archive scan/cleanup denial is not retried or worked around. Current archive size and compliance with the 10000000000-byte threshold are UNATTESTED. The working checkout remains; GitHub-only local retention is incomplete. Code publication does not authorize deleting the checkout or .git or changing credentials/TLS/account/payment configuration.

## Primary reference

Microsoft dotnet/docs, cancellation-in-managed-threads.md, fetched via verified TLS with redirects disabled and a 1 MiB limit into memory only. URL: `https://raw.githubusercontent.com/dotnet/docs/main/docs/standard/threading/cancellation-in-managed-threads.md`. UTC interval 2026-09-16T22:28:31.452714+00:00 to 2026-09-16T22:28:36.019102+00:00; 16308 bytes; SHA-256 0adf8d1f5c7f14bb4f542a84b3ce75999c359b92a9f69ea1074493906db9e482. The inspected guidance describes cooperative cancellation, listener responsibility and ThrowIfCancellationRequested/OperationCanceledException. This supports explicit boundary checks, not forced interruption or a global latency promise. No external checkout, downloaded helper or new dependency is retained.

Next safe candidate: independently reproduce a remaining bounded CPU/allocation or later-phase cancellation-return gap without changing terminal-success semantics, denied scopes, raw defaults or Replay. Freeze a public regression before repair. No next-round fixture or production modification is included here.
