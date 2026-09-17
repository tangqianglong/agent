# Review cancellation custody (round738)

Recorded execution date: 2026-09-17 Asia/Shanghai; UTC intervals below span 2026-09-16 and 2026-09-17. Baseline: bc4f4aaf88258e8238ebb993df2b8215d137cc9a; branch codex/sql-fixture-cleanup-reliability.

**This bounded change: repository/local contract passed; live production acceptance pending.**

**Overall: repository/local contract NOT passed; live production acceptance pending.** Selected tests are not the full suite. Local fixtures, static Gates and a cached-assets audit are not live production acceptance.

## Reproduced gap

The review path accepted collaborator returns without consistently checking the existing effective cancellation token at dispatch, return, adoption and publication boundaries. Cancellation inside patch.created, review.started, review-history return, reviewer return, review-memory write or review.completed could still cause later collaborator dispatch, adoption of a review, developer retry or workspace patch application. A cancelled null/tampered/ordinary-failure reviewer result could be classified as Failed instead of Cancelled. Separately, an actively returned null review was added to run.Reviews and counted in ReviewIterations before a later dereference failed. Batch reporter/index cancellation could still consume an invalid index or enter work-item state mutation.

These defects are reproduced against unchanged round737 production with the frozen 84-case public regression: 28 passed and 56 failed. The identical frozen fixture and identical 84 identities pass after the scoped repair. Uncancelled end-to-end approval/rejection-retry/repair controls and all explicit critical exception controls already passed before repair. The two active null-review controls deliberately failed before repair because they expose adoption/count contamination rather than merely checking final Failed status.

## Scoped repair and limits

Only F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs changes in production (35 inserted lines, 5 deleted lines):

- Check the existing effective token after development.batch.started; separate batch index await from snapshot capture and check its return before consumption. Check after the existing Task.WhenAll and at each execution before reading approval or applying a patch.
- In validation repair, check the returned work-item execution before approval consumption or repair patch application.
- In ExecuteWorkItemAsync, check entry before InProgress mutation, after work-item.started, at review-loop admission, after candidate selection and after patch.created.
- Check after review.started and history return before dispatching the reviewer. Wrap only reviewer.ReviewAsync with an ordinary-exception catch that checks cancellation and otherwise rethrows. OperationCanceledException, DurableOperationException and OrchestrationArtifactIntegrityException remain excluded from that catch.
- Check the reviewer return before patch-integrity comparison or review consumption. Reject null with ArgumentNullException.ThrowIfNull before capture/count/list adoption. Check the detached review before adoption.
- Check after review-memory write, after review.completed and before exhausted-loop return to fence later approval use or developer retry.

Active tampering still fails closed. A cancelled view is discarded, not validated or permitted to influence patch application. Durable integrity exceptions escape by identity; durable deadlines remain TimedOut and explicit artifact integrity remains Failed even when caller cancellation is also requested. No finally-based cancellation check masks those exceptions.

The existing Task.WhenAll still drains every actually started work item; there is no abandonment WaitAsync in production. Review and memory facts already admitted before cancellation are not erased: cancellation inside review-memory write or review.completed preserves the detached review and completed memory write while fencing subsequent work. An already-reviewed parallel peer can retain its review, but no batch patch is applied after the tested cancellation. Producer-owned patch/review serialization remains unchanged.

These are cooperative checkpoints, not forced interruption or a global latency guarantee. A collaborator that never returns is not stopped by this change, and cancellation racing a checkpoint may be observed at the next one. Generic RememberAsync/ReportAsync, reviewer internals, validation internals, patch-application completion bookkeeping, source integration and durable terminal success remain unchanged. This round does not claim coverage of every collaborator exception or every later validation/source boundary. No timers, lease/token-source wiring, raw options/defaults, dependencies, Replay or unrelated refactoring change. An existing duplicate review append after successful validation repair is left untouched; success controls assert ReviewIterations without introducing a duplicate-count contract.

## Frozen public regressions

File: F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.ReviewCancellation.cs

Final SHA-256: 308e977a22b7750797cea2f26196a86fa0f388b51800876be42cb1226a706661

Filter:

```text
FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ReviewCancellation_
```

| Cases | Coverage | Pristine passed / failed |
|---:|---|---:|
| 24 | Normal and actual validation-repair orchestration, approved/rejected, six review boundaries | 2 / 22 |
| 16 | Normal/repair, null/tamper/throw/tamper-throw, active/cancelled | 6 / 10 |
| 12 | Normal/repair, durable integrity/deadline/artifact integrity, active/cancelled | 12 / 0 |
| 6 | Uncancelled normal/repair/parallel, direct approval or rejection then retry | 6 / 0 |
| 18 | Genuinely asynchronous normal/repair/parallel reviewer, approved/rejected/null/tamper/throw/tamper-throw | 0 / 18 |
| 8 | Normal/parallel batch reporter cancellation, valid/null index cancellation and active null-index control | 2 / 6 |

Review trace: patch.created -> review.started -> review.history -> review.return -> review.memory -> review.completed. Boundary assertions require exactly the entered prefix followed by run.cancelled, no later target reviewer/developer retry, no target review adoption before its boundary, no later command/source/workspace effect, producer ownership, project-lock disposal and exactly one noncancellable cleanup with existing preservation behavior. Memory/publication cancellations explicitly preserve already-adopted review/memory facts rather than pretending rollback occurred.

The asynchronous fixture uses an actually incomplete TaskCompletionSource with RunContinuationsAsynchronously, releases it in finally and applies bounded ten-second guards without sleeps. It confirms RunAsync remains incomplete after cancellation until the late reviewer is released. The parallel case waits for the peer to finish review before cancellation, allows that peer's existing review and checks neither patch is applied. It is not a mock-only synchronous Task.FromResult cancellation test.

The harness uses real isolated workspace/indexer/patch-applier implementations. Its patch wrapper records entry and calls the real applier with CancellationToken.None, so absence of effects must come from orchestrator dispatch fencing. A synthetic command tool returns a first-build failure in repair mode, entering the real validation-repair orchestration branch; it is not an external compiler failure or live tool acceptance. Existing private helpers are reused through the partial test class without changing them.

### Disclosed pre-freeze compilation correction

The initial fixture draft (8d85d1997945851055003a54f4319fa9be4133342bc8e4d1dcbe8e0078a1d482) failed to compile before any tests or production edit: CS0246 for AgentExecutionBudget because the existing CodingAgent.Infrastructure.Agents namespace import was missing. Build UTC 2026-09-16T23:46:22.027839+00:00 to 2026-09-16T23:46:48.280598+00:00, exit 1, zero warnings, one error; stdout 4931 bytes / SHA-256 0b88d01d41202a72b0c29f765dfb214893e64409af65975490fa3d7ffcda44c2; stderr empty. Only the missing import was added; no input or assertion was relaxed. The fixture was then frozen at the final hash above, all 90 baseline manifest entries still matched, the final pristine build passed, and RED was executed. The draft compile failure is not counted as a test RED.

## Collected process evidence

| Process | Started UTC | Ended UTC | Actual exit | Result |
|---|---|---|---:|---|
| Frozen pristine build | 2026-09-16T23:57:34.501888+00:00 | 2026-09-16T23:57:44.559148+00:00 | 0 | 0 warnings / 0 errors |
| Frozen RED | 2026-09-16T23:57:44.559148+00:00 | 2026-09-16T23:57:49.952890+00:00 | 1 | 28 passed / 56 failed / 0 skipped |
| Repaired build | 2026-09-17T00:01:50.998332+00:00 | 2026-09-17T00:02:08.473951+00:00 | 0 | 0 warnings / 0 errors |
| Frozen GREEN | 2026-09-17T00:02:08.473951+00:00 | 2026-09-17T00:02:13.336933+00:00 | 0 | 84 passed / 0 failed / 0 skipped |
| Selected units | 2026-09-17T00:04:47.587501+00:00 | 2026-09-17T00:05:10.088713+00:00 | 0 | 7216 passed / 0 failed / 0 skipped |
| Selected local integrations | 2026-09-17T00:05:10.106088+00:00 | 2026-09-17T00:05:14.750460+00:00 | 0 | 20 passed / 0 failed / 0 skipped |

The RED process exit is 1; its evidence-collection wrapper exited 0 after recording that expected failure. Build/GREEN/selected test actual exits are 0. Counts above come from completed console results, not anticipated counts.

| Process | stdout bytes | stdout SHA-256 | stderr bytes | stderr SHA-256 |
|---|---:|---|---:|---|
| Frozen pristine build | 4491 | 2acd1009c330af8cf3eddc3da7ecc9fea3b7cecc579c71c037a9404f41e4d6a9 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Frozen RED | 98648 | f9a58987c5ad048ab6963a91b9d52e72bd23cbd8c277bd9914015356043c205d | 11079 | bc689df4d7421737091e539ebebaa15a965ba790bad921bd5165b9d3b9470589 |
| Repaired build | 4491 | 9867542546f360b0a2a9244ee02e7dcd6d9c5db19075a485bc6163ed8c0db89a | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Frozen GREEN | 15665 | 7ab8cf7342e204722ac3ed60bea5882283308ca673f2725f1fc9a3901b33538f | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Selected units | 1247875 | 53e0c9d8d93f996659d66375a0097d68ea9a4149df10b985efaf13bc0b2829e7 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Selected local integrations | 7534 | fd5f11a3d311d14648afe2cc1b7a43c867aac4bce1d794bad257c323125ed058 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |

Frozen RED and GREEN each contain 84 unique full identities; both identity digests are 44fbc59f478a392f108658e11a5e68f0ffebdbae38b803b6d926676580004b62. Sorted identity names are UTF-8 with a trailing LF. Selected unit identity digest: 73ea217c268f2baf065232accdd8ef247cd7a513c50f0b251a6e2e240dcf539a; selected local integration identity digest: d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158.

The inherited 69-clause unit filter is unchanged (SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b); the inherited four-clause integration filter is unchanged (SHA-256 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337). Both literal filters are the first two text fences in F:/kakou/docs/plan-dependency-materialization-budget.md. DurableCommandExecutorTests remains ReceiptStructure_-only. The selected unit filter already includes the entire AgentOrchestratorTests partial class, so the 84 frozen cases are included in 7216 units and must not be added again. The selected union is **7236 passed, zero failed, zero skipped; NOT the full suite**.

Commands use the inherited .NET 10.0.400 SDK: Release solution build with --no-restore --nologo -m:1 /nr:false; project tests with --no-build --no-restore -c Release and console;verbosity=normal. They run via Python using os.environ.copy() plus the existing explicit environment, not Node child environment. Existing cache/output/TEMP roots are reused. No new rawlogs, TRX, archive/tool roots, checkout, backup or helper script is retained.

### NuGet and static Gates

Executed inherited command: dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore.

Audit UTC 2026-09-17T00:05:44.126020+00:00 to 2026-09-17T00:05:47.296360+00:00: actual exit 0, 23 projects, zero reported direct/transitive vulnerabilities/problem logs, empty stderr. All 23 named cached asset hashes matched the inherited baseline before audit and were unchanged afterward. stdout SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a. NuGetAudit=true/all/low, warnings-as-errors and the restore boundary are retained. **Fresh advisory attestation is UNATTESTED**; this cached-assets/no-restore result is not proof of advisory freshness.

Nine unchanged initial Gates passed from 2026-09-17T00:05:47.299388+00:00 to 2026-09-17T00:05:49.538443+00:00, all actual exits 0 and empty stderr. Python -B -W error -X utf8 retains the inherited scripts and arguments. A nine-Gate rerun against this completed document is required before staging; its collected execution evidence stays separate to avoid a self-referential document digest.

| Gate | Initial stdout SHA-256 |
|---|---|
| validate_repository_text_hygiene.py | c00a16478f14015ff0a721f9e4223dd0a274953d098e9ffdbf005bb944653ad0 |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

## Publication scope and remaining acceptance

Only the orchestrator source, new frozen fixture and this document are eligible for scoped nonforce publication. All 89 protected paths matched after repair and initial validation; the frozen test hash also matched. Source SHA-256: ea1af5d1595277baca426c0b1577fa6aae2fe2b13f35ba90809b30da8c428a48. The three inherited untracked lease/worker files, user files and CRM remain untouched and excluded from staging/publication. No publication authorizes deletion of the checkout or .git.

Immutable Replay:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

Prior production-ci run 35162001850 belongs only to baseline bc4f4aaf88258e8238ebb993df2b8215d137cc9a: completed/failure, three failed jobs, six skipped jobs, zero listed steps, with a platform payment/spending-limit annotation. That and older observations are closed and must not be repolled or treated as this future commit's CI evidence. Only a genuinely new published SHA may receive at most four bounded, verified-TLS/no-redirect GitHub API requests. Account billing state is independently UNATTESTED; no account/payment/security/credential/TLS configuration is changed.

Full-suite/TLS gaps, unadopted lease/worker work, fresh advisory attestation, broader resource/recovery bounds and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain incomplete. Denied scopes and archive scan/cleanup are not retried or worked around. Current archive size and compliance with the 10000000000-byte threshold are UNATTESTED. The working checkout remains, so GitHub-only local retention is incomplete.

## Primary implementation references

The round738 investigation consulted these official first-party sources via web.run before the production repair; no external code/dependency/checkout was retained and no live-acceptance claim about another project is made:

- `https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads`: cooperative cancellation and listener responsibility; a caller-side checkpoint is not forced interruption.
- `https://github.com/microsoft/agent-framework`: same-category agent-framework repository overview, used for orientation rather than as evidence that this patch or repository is production accepted.

Next safe step: independently reproduce a remaining bounded-resource or later-phase cancellation admission/return gap. Keep durable terminal success, timers/lease wiring and denied scopes unchanged; freeze a public regression before repair. This document includes no next-round fixture or production edit.
