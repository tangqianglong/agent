# Validation-boundary process-uncertainty wrapper settlement

Date:2026-09-17 (round742). Baseline:d06618d3a92d979d7beaa688af1a474d95f4b6f2. Branch:codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

This is a bounded local repair with measured RED/GREEN, selected regression, cached dependency audit and static Gates. It is not production acceptance, a fresh advisory attestation, a physical process-tree exit proof or a real SQL restart/manual-recovery drill.

## Reproduced gap and repair

The preceding raw-signal repair preserves a workspace and lets the host classify an explicit CommandProcessOutcomeIndeterminateException as requiring manual recovery. At ValidateAsync, an ordinary or aggregate wrapper could conceal that type; an OperationCanceledException or TaskCanceledException wrapper could also reach source cancellation settlement. A cancelled token could translate an ordinary wrapper into cancellation before the indeterminate command outcome reached the preserving outer catch. Following only InnerException misses later AggregateException causes.

The frozen public-run fixture reproduced this gap on unchanged production code: all320 uncertainty-wrapper matrix cases and8 signal-bearing graph cases failed; ordinary controls and all354 prior raw/cancellation cases passed. The observed failure was that no typed process-uncertainty exception escaped where one was required.

The repair adds a catch before the existing validation cancellation-translation catch. It detects a nested typed signal using an iterative stack, all aggregate inner causes and a reference-equality visited set; otherwise it follows ordinary InnerException. It does not use recursion, Flatten, GetBaseException, producer equality/hash overrides or text matching. A wrapper containing the signal is normalized to the existing non-OCE CommandProcessOutcomeIndeterminateException with a constant top-level message and the exact complete original wrapper as InnerException. The signal type gains a two-argument constructor; its existing string constructor remains available. An already raw signal is not rewrapped, preserving its identity.

Normalization occurs within validation before the source coordinator can interpret an OCE wrapper as ordinary cancellation. No-signal wrappers retain existing failure/cancellation semantics. No source coordinator, journal algorithm, host classifier, outer raw catch, terminal-source-success semantics, lease/timer/deadline/token wiring, options/defaults, dependencies or Replay tuple was changed.

## Frozen fixture and bounded assertions

New fixture: F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.ProcessUncertaintyWrappers.cs. SHA-256:4e0c0026c7215aa1acf5f59ca3c1a43848a44ba64bee6687baa9f979e7f08270. Written once and frozen before the first build; no fixture correction/refreeze occurred.

| Case group | Dimensions | Count |
|---|---|---:|
| Wrapped uncertainty | isolated/actual-repair/legacy-source/durable-source;restore/build/test/quality;ordinary/aggregate-second/nested/OCE/TaskCanceled;active/cancelled token;synchronous/genuinely asynchronous collaborator |320|
| Ordinary no-signal controls | isolated/actual-repair;same commands,wrappers,tokens and synchronous/asynchronous modes |160|
| Exception graphs |8192-deep chain;48-level shared DAG;identity-sensitive causes in either aggregate order;with/without signal;active/cancelled |16|
| New total | |496|
| Prior raw signal fixtures | unchanged |64|
| Prior validation cancellation fixtures | unchanged |290|
| Focused unit union | exact same identities for RED/GREEN |850|

Of the new496 cases,240 genuinely suspend the collaborator (160 uncertainty and80 ordinary controls). The existing test-only TCS harness checks the run remains pending, releases it in finally and uses ten-second test waits. The graph cases run through the public orchestrator with NullLogger, not by invoking the private detector.

Signal-bearing cases assert the typed escape and exact original wrapper identity; no next command/repair; no source rollback; once-only noncancellable preserving cleanup; physical workspace directory/content retained; source patch retained in source modes; no run.failed/run.cancelled/run.completed terminal event; and existing lock disposal. Durable-source journal observations end at Validating after PatchApplied without RollingBack,RolledBack,Validated or Completed. Producer command serialization remains unchanged. The normalized top message does not copy private-leaf-process-details.

The reference-identity fixture overrides Equals/GetHashCode to throw; both aggregate orders are exercised. The shared-DAG case requires processing the ordinary shared branch as well as the candidate. Ordinary no-signal controls retain ordinary failed/cancelled status, event and cleanup semantics.

Limits: this normalizes this validation boundary, not every other orchestration adapter. The graph fixture proves classification with NullLogger, not arbitrary exception Message/ToString or downstream logger safety. Retaining the original graph does not certify downstream formatting or host recursion on arbitrary unnormalized graphs. Visited checks occur on pop: shared nodes are not re-expanded, but pending duplicates can coexist. No global memory/CPU quota or O(V)-only auxiliary memory bound is claimed. Existing lock/custody disposal is unchanged; these tests do not establish physical cross-job source quarantine, OS orphan-process/tree exit or restart recovery.

## Measured local execution

All times below are UTC on2026-09-17. Both solution builds succeeded with0 warnings and0 errors; build stderr was empty. Test counts are measured console identities, not predictions.

| Execution | Start UTC | End UTC | Exit | Passed / failed / skipped |
|---|---|---|---:|---|
|Pristine solution build|2026-09-17T01:51:20.906416+00:00|2026-09-17T01:52:17.065745+00:00|0|build:0 warnings /0 errors|
|Frozen RED|2026-09-17T01:52:17.065745+00:00|2026-09-17T01:52:36.571110+00:00|1|522 / 328 / 0|
|Repaired solution build|2026-09-17T01:54:16.084105+00:00|2026-09-17T01:54:50.484356+00:00|0|build:0 warnings /0 errors|
|Frozen GREEN|2026-09-17T01:54:50.484356+00:00|2026-09-17T01:55:22.090904+00:00|0|850 / 0 / 0|
|Unchanged selected units|2026-09-17T01:56:18.040236+00:00|2026-09-17T01:57:10.546882+00:00|0|8378 / 0 / 0|
|Unchanged selected integrations|2026-09-17T01:57:10.599292+00:00|2026-09-17T01:57:33.886628+00:00|0|20 / 0 / 0|
|Separate prior host integrations|2026-09-17T01:57:33.886628+00:00|2026-09-17T01:57:36.232703+00:00|0|10 / 0 / 0|

RED group breakdown: uncertainty0 passed/320 failed;ordinary160/0;graphs8/8;prior raw64/0;prior cancellation290/0. No unexpected failures. GREEN850/0/0 used the same frozen fixture hash and the same850-identity SHA-256:3a59318b13a813c331b0a44491fa83ce8fc794bceb42329c3e12078d1b376a09.

Selected unit union:8378 passed,0 failed,0 skipped,8378 unique identities; SHA-256:64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8. Included new496,prior raw64 and prior cancellation290. The included frozen850 identity digest exactly matches RED/GREEN. New496 identity SHA-256:edc9461de13c6a738da37112adffa8709b7648a8c72ed8bc5435267110b91f8e.

Selected integration20 identity SHA-256:d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158. Separate prior-host10 identity SHA-256:64edaa83041d6a31d2fa970c6dfe7d44b4375d677289758375e2cf06922e4ba6. The30 integration cases are not a live process-tree or SQL recovery acceptance suite.

Console identities are sorted uniquely, UTF-8 encoded with a trailing LF before hashing. Raw console streams are captured in memory; no rawlog/TRX files are created.

| Execution | stdout bytes | stdout SHA-256 | stderr bytes | stderr SHA-256 |
|---|---:|---|---:|---|
|Pristine build|4491|5eeddbadb8a8f60e0beffb497aaeebe5475476790fca5d2ad0de8efda3d35aa6|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855|
|RED|808192|2dce8572bf261cc3bd0380f05abb462a614b8758f9ab4d62daab15c855a1f0ad|82692|df560023a32f2a5ba705d70dec331c8fa1cf95bc3ff855b6b2cbb956fde456f6|
|Repaired build|4491|50d2541085c5ee32c9ce33df74c0ab3f5dfc04277889b478efb7fd6306cca2dd|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855|
|GREEN|186261|4bf7bd8d7c2cfce1e21051444cb3e75e7fcb6a44ed48dc30d7b4cbcd27e24adb|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855|
|Selected units|1495540|6ae24c31f024f8ec9acf1c4cf5c205914a872b188394086d1bf725b6100e1a31|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855|
|Selected integrations|7535|8d41ab8456df906c61343cccb9889dd7f96f717a78fc52b69becbc6c6e617f92|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855|
|Prior host integrations|2622|18495d2a181e9558a24c4a871d230bbb9743a38a76775ee7a8b4e982ba39b378|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855|
|NuGet cached audit|5609|65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855|

## Commands, audit and static Gates

The unchanged69-clause selected unit and4-clause integration filters come from the first two code fences in F:/kakou/docs/plan-dependency-materialization-budget.md. Filter SHA-256 values:unit cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b;integration 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337. DurableCommandExecutorTests remains ReceiptStructure_-only. Focused filters are additional bounded runs, not expansions of that selected union.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <filter> --logger "console;verbosity=normal"
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Focused unit filter: (FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ProcessUncertaintyWrappers_|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ValidationCancellation_). Separate prior-host filter: FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_.

SDK:F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe. Python:C:/Users/wands/AppData/Local/Programs/Python/Python312/python.exe. Read-only inherited metadata:F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json and STATIC-GATES-FINAL.json. No sealed helper is executed. Python subprocesses use their inherited environment plus the recorded explicitEnvironment; no Node child environment is used for dotnet. Existing caches/output/TEMP roots are reused.

Cached direct/transitive vulnerability audit:2026-09-17T01:57:36.638007+00:00 to 2026-09-17T01:57:38.767640+00:00,exit0,23 projects,23 unchanged assets,zero reported vulnerable packages and no audit logs. Fresh advisory retrieval is NOT attested. NuGet audit true/all/low,warning-as-error,locked restore and trusted signers remain unchanged; a cached no-findings result is not proof of current advisory freshness.

Nine pre-document Gates completed with exit0 and empty stderr. Commands retain each inherited validator/argument and add Python -B -W error -X utf8. Completed-document Gates and git diff --check must run again before publication; their post-document results belong in the publication handoff.

| Gate | End UTC | stdout SHA-256 |
|---|---|---|
|validate_repository_text_hygiene.py|2026-09-17T01:57:45.462921+00:00|cc9b4cbe90556eb1b92439c9cfac2571133f930ed7e63a28283aa8c22500f268|
|validate_dotnet_sdk_identity.py|2026-09-17T01:57:45.540668+00:00|66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3|
|validate_nuget_restore_boundary.py|2026-09-17T01:57:46.125675+00:00|f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e|
|validate_production_validation_job_shell_contract.py|2026-09-17T01:57:46.196331+00:00|79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef|
|validate_release_workflow_shell_contract.py|2026-09-17T01:57:46.268350+00:00|4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18|
|validate_replay_contract_preflight.py|2026-09-17T01:57:46.680958+00:00|90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45|
|validate_release_production_gate.py|2026-09-17T01:57:46.819757+00:00|3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7|
|validate_kubernetes_production_contract.py|2026-09-17T01:57:47.020502+00:00|384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a|
|validate_azure_key_vault_verifier_runtime_contract.py|2026-09-17T01:57:47.082759+00:00|ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566|

The pre-document text gate validated1714 files. The SDK identity gate retained10.0.400,4 Dockerfiles,8 literal base images and6 setup-dotnet steps. NuGet boundary retained23 lock files,32 literal direct package declarations,12 restores,28 no-implicit-restore commands,10 no-cache workflow builds and8 fresh isolated workflow cache contexts. These are repository contract checks, not executed live release/deployment proof.

## Ownership and publication boundary

At round start99/99 inherited manifest paths matched; baseline coverage was extended with the previously unmanifested ToolAbstractions.cs for100 baseline paths. After GREEN and selected regression,98/98 protected paths,2/2 repaired production hashes and1/1 frozen fixture hash matched. Only the following two production paths, new fixture and this evidence document are owned/stageable:

| Owned production/fixture | SHA-256 |
|---|---|
|F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs|526e922be3fb7c97137894d44a283975a41996e10f3666c357f8e2e753e103fc|
|F:/kakou/src/CodingAgent.Application/Abstractions/ToolAbstractions.cs|89a5fd4ca4f77a36851698d1e444927518b8b179ca2c0e6597bd74bc299b1ff8|
|F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.ProcessUncertaintyWrappers.cs|4e0c0026c7215aa1acf5f59ca3c1a43848a44ba64bee6687baa9f979e7f08270|

The evidence document is F:/kakou/docs/validation-process-uncertainty-wrappers.md. The final manifest is expected to contain102 paths after adding this document and the new fixture. Its actual final hash/check result is recorded separately before scoped publication.

Do not edit,stage,publish,move or delete the inherited untracked F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs,F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs or F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py. Prior fixtures,host and prior evidence documents remain protected this round.

Replay remains openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec. User files/CRM untouched. No new tasks/subagents,archive/tool/output roots,checkouts,backups,scattered copies,rawlogs or TRX. Previously denied archive scan/cleanup is not retried or worked around. Current archive size and compliance with10000000000 decimal bytes are UNATTESTED. GitHub-only local retention remains incomplete; permission to publish does not authorize deleting this checkout or .git. No inherited denied scope is reopened.

Baseline CI run35171636594 (SHA d06618d3a92d979d7beaa688af1a474d95f4b6f2) is a closed observation:completed/failure,3 failed jobs,6 skipped,zero listed steps; GitHub reported a payment/spending-related job-start block. The account condition is independently UNATTESTED. Do not repoll that or older closed runs. A genuinely new SHA permits at most4 bounded GitHub API reads including independent remote-ref verification:exact api.github.com,verified TLS,no redirects,finite timeout,at most2MiB/response,memory-only credentials. Strip trace variables; no force push or credential/TLS/backend/store/config/account/payment/security changes. New-SHA evidence belongs in the postpublication handoff.

## Primary references and next resume

Primary references were rechecked on2026-09-17. Web-tool rechecks returned no usable content; bounded Python HTTPS reads retrieved the following material in memory with verified TLS and no redirects. No downloaded source copies were retained. Review scope is the matching excerpts, not a full upstream implementation review.

- AggregateException.InnerExceptions: https://learn.microsoft.com/en-us/dotnet/api/system.aggregateexception.innerexceptions?view=net-10.0 ;58726 bytes;SHA-256 b32730a8d9ace9c00b6e869a4abf4e7cb81634e845a0c9a394d2ae491a7b05f5. Read the all-causes collection contract.
- Exception.InnerException: https://learn.microsoft.com/en-us/dotnet/api/system.exception.innerexception?view=net-10.0 ;66226 bytes;SHA-256 3a9aebce988654609bfadce655154bae2929535d13f2336efe29be204e4c79e6. Read the original constructor-supplied reference contract.
- Pinned .NET runtime AggregateException.cs: https://github.com/dotnet/dotnet/blob/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Private.CoreLib/src/System/AggregateException.cs ;raw-source20230 bytes;SHA-256 a9796398ee3d8328ba7a2db93139349b394ed8717ef931d2bc78356159a361e0. Read GetBaseException,InnerExceptions and the opening Flatten traversal excerpt; the exact Message search pattern did not match during recheck.
- ReferenceEqualityComparer: https://learn.microsoft.com/en-us/dotnet/api/system.collections.generic.referenceequalitycomparer?view=net-10.0 ;59519 bytes;SHA-256 52d2160a8ae7b99604cf44c8d8b47999d2ad221da624fcabc007ca99099dd347. Page retrieval succeeded but the exact excerpt-search phrase did not match during recheck; do not treat that as a completed excerpt review. Local throwing-equality controls establish the tested detector behavior.

Next resume: read current goal,workspace,final manifest,this document and publication/CI handoff. Do not rerun these already closed observations without new evidence. Select a separate independently reproduced safety/recovery gap, respecting denied scopes and immutable contracts. Real GitHub CI execution,Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and applicable process/custody recovery acceptance remain pending. Keep the overall goal active.
