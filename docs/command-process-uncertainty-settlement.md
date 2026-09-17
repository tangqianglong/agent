# Command-process uncertainty: preserve evidence and require manual recovery

Round741, measured 2026-09-17 (UTC). Base HEAD: a7ae8e79fbd68ea8f1452143357e729d7bea6a60. Branch: codex/sql-fixture-cleanup-reliability.

This bounded repair: repository/local contract passed; live production acceptance pending. This is not full-suite, OS process-tree, real SQL restart, GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR or overall production acceptance. The overall goal remains active.

## Reproduced gap

The existing CommandProcessOutcomeIndeterminateException contract states that a process was started but its terminal state could not be proven. Validation already lets the raw exception escape ordinary cancellation translation. However, the outer AgentOrchestrator.RunAsync generic catch consumed it, rolled back legacy source changes, reported ordinary run failure, and allowed physical workspace cleanup. AgentJobManager.RequiresManualRecovery did not recognize the raw signal, including when reached through its existing inner/aggregate recursion, so a host could perform normal failure finalization instead of quarantining it.

The frozen pristine tests reproduced this behavior. The process signal must not be treated as proof of exit or as permission for rollback, ordinary cleanup or retry.

## Bounded production repair and review

- Add an outer raw CommandProcessOutcomeIndeterminateException catch before generic orchestrator failure settlement. Set workspace.Preserve when a workspace exists, then use bare throw to retain the exact signal. No source rollback, synthetic terminal run failure, next validation command or repair is performed on this path.
- Add this exception to the existing host RequiresManualRecovery classifier. Existing wrapper/aggregate traversal and durable finalization then select ManualRecovery, quarantine the attempt workspace and reject ordinary retry. The API job remains Failed with the existing persistent job.manual-recovery-required event; it does not claim the underlying process exited.
- The production diff is exactly eight added orchestrator lines and one classifier line. SourceIntegrationCoordinator, its journal algorithms, the process runner, lease/timer/deadline/token wiring, options/defaults/dependencies and Replay are unchanged.
- The raw signal from durable source validation leaves the source journal at Validating rather than manufacturing Validated, Completed or rollback states. Existing terminal-source-success and post-terminal OperationCanceledException handling is unchanged. No new global guarantee for arbitrary post-terminal observer exceptions is claimed.
- The existing finally calls DeleteWorkspaceAsync once with Preserve=true and CancellationToken.None. Tests use a real filesystem workspace manager and confirm that this does not physically delete the directory/content. Lock/custody disposal remains unchanged: this patch does not retain a source lock, quarantine every physical source path against other jobs, or prove that another worker cannot touch that source.
- Unit coverage exercises raw uncertainty through the real orchestrator. Host wrapper/aggregate coverage begins at the host-facing controlled orchestrator; it does not prove propagation through every inner orchestration adapter or all other exception-producing locations.

## Fixture freeze, honest RED and GREEN

The first frozen build failed to compile the new host fixture: missing CodingAgent.Api.Journal import for RunAttemptStatus (four compiler errors, zero warnings). This was a fixture error, not product RED. No runtime test was run from that failed build or stale integration assembly. Added the authoritative import and refroze before runtime RED; production still matched its baseline hashes. Earlier pre-build draft corrections fixed Applied to PatchApplied, added the Validating assertion, and imported CodingAgent.Api.Configuration. No expectation or fixture changed after valid RED.

Frozen fixtures:

- 64 new orchestrator cases: isolated, actual repair, legacy source and durable source; restore/build/test/quality; active/cancelled token; synchronous/asynchronous return. All32 asynchronous cases genuinely suspend the collaborator, prove the run remains pending before/after optional cancellation, release in finally, and then await settlement with ten-second test-only guards.
- Reused290 cancellation identities. Only the16 raw-process critical expectations were strengthened before RED to require exact exception escape and workspace preservation. All274 unaffected cancellation/budget/deadline/prompt/integrity/ordinary source success/failure controls passed pristine.
- 10 host cases: raw/wrapped/aggregate uncertainty, existing durable-integrity and ordinary-failure controls, each active/cancelled. Real AgentJobManager lifecycle with the existing in-memory durable store, recording action journal and counting workspace collaborator. The SqlServer provider option does not turn this fixture into live SQL.

The new unit cases assert no later command/repair, no rollback, exact exception identity, once-only noncancellable preserving cleanup, physical workspace content retention, source patch retention, lock disposal, unchanged producer serialization and no run.failed/run.cancelled/run.completed publication. Durable source cases end at Validating after PatchApplied with no rollback/terminal source transition.

Host cases assert no quarantine/finalization while the collaborator is pending; exactly one quarantine and no normal finalization for manual-recovery cases; normal failure behavior for ordinary controls; stable attempt identity; no source-recovery scheduling; one orchestrator invocation; persistent manual-recovery event; and ordinary retry denial both in the original manager and through a fresh, not-started manager reloading the stored terminal snapshot. This is not a real SQL restart or a successful manual recovery drill.

| Scope | Pristine RED (pass/fail/skip) | Repaired GREEN | Identity SHA-256 |
|---|---|---|---|
| New64 + prior290 units | 274/80/0 | 354/0/0 | 1d3d9332099915076554c0ffcaaa0cf32c18300fc010b42170c1475dae4d2300 |
| Host10 | 4/6/0 | 10/0/0 | 64edaa83041d6a31d2fa970c6dfe7d44b4375d677289758375e2cf06922e4ba6 |
| Unchanged selected69-clause units | not rerun pristine | 7882/0/0 | e601d466b655d4ec53d11fe63cf4fd6bfb065a74bee83e7c2b79a27e73061368 |
| Unchanged selected4-clause integrations | not rerun pristine | 20/0/0 | d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158 |

The64 new raw cases failed pristine; the16 strengthened old raw cases failed pristine. All six raw/wrapped/aggregate host cases failed with expected ManualRecovery versus actual Failed, while four durable/ordinary controls passed. GREEN uses the identical refrozen fixture hashes and the same354/10 identities.

Selected regression includes all354 frozen unit identities, plus the other selected unit tests. The new host10 are run separately and are not in the inherited four-clause integration filter: 7882 units +20 inherited integrations +10 focused host integrations =7912 distinct selected passes, not a full suite. Prior290 cancellation identity digest remains 5567f35ea046964782d39be9caf33b969a24ae8678b58d84465a2e7e31777686; new64 identity digest is 330eb4e46901bfc87de3d890eec59feff5aab41ee75194581c5f8e18174bfcb6. Identity hashes sort unique console test names and append one LF.

Exact frozen filters:

dotnet test uses --no-build --no-restore -c Release --logger console;verbosity=normal with:

- Units: (FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ValidationCancellation_)
- Host: FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_

The inherited selected filters remain the first two code fences in F:/kakou/docs/plan-dependency-materialization-budget.md. SHA-256: units cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b; integrations 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337. DurableCommandExecutorTests remains ReceiptStructure_-only; no broadening or replacement of the inherited filter is claimed.

## Measured command evidence

Console output is captured in memory, not saved as rawlogs/TRX. Successful builds had zero warnings and zero errors. Failed fixture compilation is explicitly retained below.

| Command phase | UTC start - end | Exit | Pass/fail/skip | stdout bytes | stdout SHA-256 |
|---|---|---:|---|---:|---|
| initialFixtureBuild | 2026-09-17T01:26:44.480765+00:00 - 2026-09-17T01:27:10.984911+00:00 | 1 | n/a | 6420 | 2c660e0cea44cda39556d1c072a3688763130f702a502125319eb64957c58627 |
| frozenPristineBuild | 2026-09-17T01:30:30.778222+00:00 - 2026-09-17T01:30:35.748136+00:00 | 0 | n/a | 4491 | 7c7588783c8197ed565e1e251d5ba15a2c44ca47013cec480637344cce62339f |
| frozenUnitRed | 2026-09-17T01:30:35.748136+00:00 - 2026-09-17T01:30:43.953885+00:00 | 1 | 274/80/0 | 154987 | 846e6c16b91aed5e55e417a9530a2bdd86cd1123bf31c8a2b8d66037ef0b37ed |
| frozenHostRed | 2026-09-17T01:30:43.953885+00:00 - 2026-09-17T01:30:48.889598+00:00 | 1 | 4/6/0 | 15992 | a7d22c6c98b96fc4828ec95637ed79d660fb0e8b866106e90656cd17a17dc5e0 |
| greenBuild | 2026-09-17T01:34:16.513675+00:00 - 2026-09-17T01:34:20.410104+00:00 | 0 | n/a | 4491 | ecdc4fb51969b64402ab9fe97824c207fd6cbd8b6ac512eb97c2bd00efae67e2 |
| frozenUnitGreen | 2026-09-17T01:34:20.411105+00:00 - 2026-09-17T01:34:27.327734+00:00 | 0 | 354/0/0 | 70630 | b718018fc846b150c2e1c5300b96d2d5cd4c6b6de5746f959eb24712a4d9f547 |
| frozenHostGreen | 2026-09-17T01:34:27.328740+00:00 - 2026-09-17T01:34:30.291805+00:00 | 0 | 10/0/0 | 2622 | 6c0f161ccf972453f87891a4a5ebc16eaae37eb27de93fefb0ac96772f6b648c |
| selectedUnits | 2026-09-17T01:35:43.478331+00:00 - 2026-09-17T01:36:13.163576+00:00 | 0 | 7882/0/0 | 1380146 | 0831047207b11b6098f93026f403f9dd01919f9004573231092d5e4d62021a1e |
| selectedIntegrations | 2026-09-17T01:36:13.173188+00:00 - 2026-09-17T01:36:15.256977+00:00 | 0 | 20/0/0 | 7540 | 3f530d26f8f9974931a6cd52619c353527e97e0d11e16170d03ff88042dcd9ec |
| audit | 2026-09-17T01:36:15.256977+00:00 - 2026-09-17T01:36:24.635466+00:00 | 0 | n/a | 5609 | 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a |

All successful phases and the initial fixture build had empty stderr. Unit RED stderr:18406 bytes, SHA-256 6687bced57d2cdf91cebf65d006c2212a1e8f6ab72c189534ad4680af2cdc131. Host RED stderr:1253 bytes, SHA-256 07e05e88de7acadfc97386fa20d4e7077235644b5582e2d04a8998aad9d24b68.

## Supply-chain and repository Gates

The23-project NuGet direct/transitive vulnerability audit used dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore. Exit0; no reported vulnerability entries or logs. All23 cached asset hashes matched before and after. This cached audit does not independently attest fresh advisory data. NuGet true/all/low, warning-as-error, locked restore, trusted signers and source boundaries remain intact.

| Initial Gate | UTC start - end | Exit | stdout bytes | stdout SHA-256 |
|---|---|---:|---:|---|
| validate_repository_text_hygiene.py | 2026-09-17T01:36:24.637492+00:00 - 2026-09-17T01:36:25.462080+00:00 | 0 | 62 | 1567ee37abc859f4fe7485f39050929d1fb10d368cae9cbe6287af0114b8f7fb |
| validate_dotnet_sdk_identity.py | 2026-09-17T01:36:25.462080+00:00 - 2026-09-17T01:36:25.532557+00:00 | 0 | 217 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 2026-09-17T01:36:25.532557+00:00 - 2026-09-17T01:36:26.048995+00:00 | 0 | 415 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 2026-09-17T01:36:26.048995+00:00 - 2026-09-17T01:36:26.119243+00:00 | 0 | 257 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 2026-09-17T01:36:26.119243+00:00 - 2026-09-17T01:36:26.183352+00:00 | 0 | 249 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 2026-09-17T01:36:26.183352+00:00 - 2026-09-17T01:36:26.593540+00:00 | 0 | 55 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 2026-09-17T01:36:26.593540+00:00 - 2026-09-17T01:36:26.714814+00:00 | 0 | 56 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 2026-09-17T01:36:26.714814+00:00 - 2026-09-17T01:36:26.887695+00:00 | 0 | 64 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 2026-09-17T01:36:26.887695+00:00 - 2026-09-17T01:36:26.945523+00:00 | 0 | 59 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

All nine Gates had empty stderr. Initial text hygiene covered1712 files; restore boundary checked23 solution projects/23 lock files. Completed-document Gates must pass before publication; their measured outcomes are recorded in the task handoff rather than fabricated inside a self-changing document.

SDK: F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe. Python: C:/Users/wands/AppData/Local/Programs/Python/Python312/python.exe. Build: dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false. Nine Gates preserve inherited arguments using Python -B -W error -X utf8. Existing round700 JSON configuration is read only; no sealed helper is executed. Python subprocesses inherit Python's environment plus the recorded explicitEnvironment; no Node child environment is used for dotnet. Existing SDK/cache/output/TEMP roots are reused.

## Ownership and immutable boundaries

All96 baseline paths matched at round start. All93 protected paths matched before valid RED, after GREEN and after regression/review. Production baseline SHA-256: orchestrator c59cf45205f52443b3f62a270d2f5045191d81226206a5da070b9ccf20729a67; host 3eae036d4edccf17555feac69f47e7905c869fad5fab76cc06c0d7064c006242.

| Owned code/fixture | Final SHA-256 |
|---|---|
| F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs | 3fe558403f045817789ec83e59bf9c4fb5ebe391a068a47e48649f260f6d093a |
| F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs | ff27e6e574e72c6f7a20aca7bb3a4ee8181deaf443e6a652cf56db73a42aeee7 |
| F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.ProcessUncertainty.cs | 91f4aba11209adf4205d526fcafa3dffa07e8cf30bd8d671fbbfe24c0f4981d3 |
| F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.ProcessUncertainty.cs | 1b61075b892536994f9d58cc8bf94c7bafeaa16cdad9269a9dabb62984dda86f |
| F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.ValidationCancellation.cs | 11e0bb80229319d67bf99c75b5dedf20b395b25b1e12aac7ba294ac2c6156469 |

Only the two production files, three named fixtures and this new evidence document are stageable. The three inherited untracked paths are protected against edit/stage/publication/move/deletion:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py

Immutable Replay: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

User files and CRM untouched. No new tasks/subagents, archive/tool/output roots, checkouts, backups, scattered copies, rawlogs or TRX. No previously denied archive scan/cleanup retry or workaround. Current archive size/compliance with10000000000 decimal bytes is UNATTESTED. GitHub publication does not authorize deleting the checkout or .git; GitHub-only local retention remains incomplete. No inherited denied scope is reopened.

The baseline run35169748570 and older closed CI observations are not repolled. It recorded completed/failure, three failed jobs, six skipped and zero listed steps, with a GitHub payment/spending job-start annotation; account billing state is independently UNATTESTED. After a new commit/push, at most four bounded GitHub API reads including independent remote-ref verification are allowed: exact api.github.com, verified TLS, no redirects, finite timeout, at most2MiB per response, memory-only credentials. No force push or account/payment/credential/TLS/backend/store/config/security changes. New-SHA observations belong in the postpublication handoff.

## Primary references and remaining acceptance

The previous rollout of this same round retrieved these primary sources in memory with verified TLS and no redirects on2026-09-17; web-tool requests returned no usable content. No downloaded source copies were created.

- Official Process.Kill reference: https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.process.kill?view=net-10.0 ;74836 bytes; SHA-256 8b3120bf3121863bceb2b3bb01e1ac9e895fded1e56633946f79aafb8bbbc95b. Read the remarks explaining asynchronous Kill and that parent WaitForExit/HasExited does not prove descendant exit, even with entireProcessTree.
- GitHub Actions runner ProcessInvoker: https://raw.githubusercontent.com/actions/runner/main/src/Runner.Sdk/ProcessInvoker.cs ;35961 bytes; SHA-256 6a5a410a03bafef09ba7ac9af9514d7f74bc6501410fa2a60b059e1f1ac7c062. Read the cancellation/exit-wait excerpts: cancellation awaits CancelAndKillProcessTree before signaling, while execution waits for the process-exit completion source and drains output. This is content-hashed, not commit-pinned, and not a full upstream implementation review.

The tests and exact local production diff, not an upstream resemblance, establish the bounded repair. Still pending: real process/tree uncertainty and cleanup-race drills, physical cross-job source isolation, persistent-store restart/manual recovery, live supply-chain/deployment/identity verification and production CI acceptance. A controlled exception fixture is not an orphan-process proof.

Next resume: re-read goal, workspace, final99-path manifest, publication/CI handoff and this document. Do not repeat closed observations without a new reason. Select a separate independently reproduced safety or recovery gap without reopening denied scopes or changing terminal-source-success semantics, Replay or dependency-audit requirements. Keep the goal active and the live acceptance boundary explicit.
