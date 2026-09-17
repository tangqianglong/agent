# Validation cancellation custody (round739)

Recorded execution date: 2026-09-17 Asia/Shanghai. All measured intervals below are UTC on 2026-09-17. Baseline: f8b4ccb83930f38d3b769376d0f6546fda0dde90; branch codex/sql-fixture-cleanup-reliability.

**This bounded change: repository/local contract passed; live production acceptance pending.**

**Overall: repository/local contract NOT passed; live production acceptance pending.** Selected tests are not the full suite. Local fixtures, static Gates and a cached-assets audit are not live production acceptance.

## Reproduced gap

The shared validation path could consume and publish restore/build/test/quality results after its existing effective token was cancelled. It could dispatch later validation commands, adopt a late summary, or enter automatic repair. Late ordinary exceptions and null/failed returns could become Failed or MaxIterationsExceeded rather than cancellation. The eager quality dictionary copy also continued pulling producer entries after cancellation. Initial validation admission and repair-index return were not consistently fenced before consumption.

These defects are reproduced against unchanged round738 production with the corrected, refrozen 290-case fixture: 159 passed and 131 failed. All 112 explicit critical exception cases, all 20 active success/failure/source-rollback controls, and all 24 active malformed/ordinary-failure/failed-result controls passed before repair. After the scoped production repair, the identical frozen fixture and all 290 identical identities pass. The earlier invalid fixture run is disclosed below and is NOT the product baseline.

## Scoped repair

Only F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs changes in production (82 inserted lines, 35 deleted lines):

- Check the existing token before initial validation admission, after validation.started, and before adopting the returned isolated summary.
- Check repair-loop admission; separate repair index await from snapshot capture, check cancellation before consuming it, and reject an active null index. Check after validation.repair.started and before adopting the repaired validation summary.
- Check ValidateAsync entry, every tool return, every command-progress return, each quality enumeration entry, quality-progress publication and the final return. Reject active null command/dictionary/value results before dereference or copy. Keep the default ordinal-ignore-case gate dictionary and duplicate-key rejection.
- Copy quality entries with foreach rather than an eager ToDictionary. The cancellation-on-first-entry fixture proves no second pull and proves enumerator disposal.
- An ordinary-exception catch is confined to ValidateAsync. It checks cancellation after the awaited collaborator has settled and otherwise rethrows. It excludes OperationCanceledException, DurableOperationException, OrchestrationArtifactIntegrityException, SourceIntegrationJournalException, CommandProcessOutcomeIndeterminateException, AgentBudgetExceededException and AgentPromptMemoryAdmissionRejectedException.
- Check the legacy source-validation return before success/failure consumption. Cancellation inside the shared validation callback reaches the existing journaled source coordinator so that its existing cancellation settlement can roll back.

There is no production WaitAsync abandonment and no new task, timeout, token source, lease setting, default, option, dependency or Replay change. Durable source terminal-success handling is untouched: cancellation observed after an established terminal fact cannot rewrite it. SourceIntegrationCoordinator and all journal algorithms are unchanged. The legacy and journaled source fixtures both perform real file mutation and real recovery through the existing applier.

## Limits and unchanged behavior

These are cooperative checkpoints, not forced interruption or a global response-time guarantee. A collaborator that never returns is not stopped by this change; cancellation racing a checkpoint may be observed at the next one. No changes are made to global ReportAsync/RememberAsync, command-process internals, source integration algorithms, patch-completion bookkeeping, or the existing duplicate repair-review append.

A summary remains local until validation returns and the caller checks cancellation; already-published progress is not retracted. No target command references are adopted into the run's validation summary in the frozen cancellation cases. Existing earlier-pass results remain visible where the caller already held them. Producer-owned command-result JSON is unchanged. This is not deep-copy protection against subsequent concurrent mutation of mutable CommandResult objects.

The exception controls assert the EXISTING outer-orchestrator behavior, not a new universal exception safety guarantee: durable integrity escapes by identity and preserves the workspace; durable deadline maps to TimedOut; artifact/journal/process-indeterminate map to Failed; budget maps to MaxIterationsExceeded; prompt admission escapes by identity. In particular, the raw process-indeterminate outer cleanup behavior is left unchanged, not certified as safe for an actually still-running process. This bounded change only avoids masking that explicit signal as caller cancellation. The critical-exception matrix covers isolated and repair modes, not every source/coordinator combination.

No live SQL/OIDC/Azure/Kubernetes/Sigstore/GHCR/registry or remote-process acceptance was performed. The selected integration fixtures do not establish any of those claims.

## Fixture evolution and RED validity

Fixture: F:/kakou/tests/CodingAgent.UnitTests/AgentOrchestratorTests.ValidationCancellation.cs.

All changes listed here happened before ANY round739 production edit:

1. Initial written draft SHA-256: 61eb68ecfd72e486e4e067d1609b43725f1336962394158aed4ce5313071cdfc.
2. Corrected the active journaled-source failure summary assertion to reflect the existing coordinator contract: failure does not return a new source summary. Kept Failed, actual rollback and journal RolledBack requirements. Draft SHA-256: a3583532cd4147634d12b6cee8ee02764d76a6900bd9ffe477689257e937bd40. Draft solution build passed with zero warnings/errors.
3. Strengthened the reporter to capture every progress event after target admission, including repair admission, instead of hiding events outside a target command pass. First frozen SHA-256: 1eeff6e98a7165a984639c5244f4f282251e057909c8209a75cdf11e9e9245ca. Pristine build passed. The 226-case run finished 6 passed / 220 failed; it is not a valid product baseline because non-durable modes incorrectly used a durable journal and were rejected before validation for lacking a fenced execution lease. Async cases waited for their fixture guards rather than exercising the intended boundary. No product lease validation was changed.
4. Corrected ONLY the harness journal durability to mode == durable-source, and strengthened the critical matrix with journal, process-indeterminate, budget and prompt-admission exceptions (64 additional cases). No cancellation or recovery expectations were relaxed. Final refrozen SHA-256: de8171ef4f51006ee4ba4a2fb285d45eb8ad0fea05951b1f490723f083aebdf1. All 92 baseline paths still matched before production repair.
5. The refrozen pristine build passed with zero warnings/errors. The 290-case valid RED finished in about six seconds, with 159 passed / 131 failed and no unexpected active-control failures. The build/test wrapper emitted one ResourceWarning about its own metadata read handle; that is separate from the child build/test stderr hashes below. The metadata read was subsequently corrected to use a context manager. No child test result is inferred from that warning.

The final fixture was not edited after valid RED or during GREEN. Its ten-second WaitAsync guards exist only in tests to prevent hangs. Real async command tests use an initially incomplete TaskCompletionSource with RunContinuationsAsynchronously, assert the run is pending before and after cancellation, then release the actual awaited tool in finally and await settlement. No mock already-completed Task is substituted for these 64 cases.

## Frozen coverage and identity

Filter: FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.ValidationCancellation_

Sorted unique full test identities use UTF-8 with trailing LF. Final RED/GREEN and the frozen subset in the selected union all share SHA-256 5567f35ea046964782d39be9caf33b969a24ae8678b58d84465a2e7e31777686 (290 identities).

| Cases | Coverage | Valid RED | GREEN |
|---:|---|---|---|
| 36 | Four modes x nine command-return/progress boundaries | 1 passed / 35 failed | 36 passed |
| 48 | Isolated/repair x four commands x null/ordinary-throw/failed x active/cancelled | 24 passed / 24 failed | 48 passed |
| 64 | Four modes x four commands x success/failed/null/ordinary-throw with real delayed completion | 64 failed | 64 passed |
| 112 | Isolated/repair x four commands x seven explicit critical types x active/cancelled | 112 passed | 112 passed |
| 20 | Four modes x active success or restore/build/test/quality failure, actual repair and source rollback | 20 passed | 20 passed |
| 6 | Initial patch/validation admission; repair index valid/null and repair publication | 2 passed / 4 failed | 6 passed |
| 4 | Four modes, cancellation on first quality entry, no second pull and disposal | 4 failed | 4 passed |

The four modes are isolated pass 0, actual repair pass 1, legacy source final, and journaled source final. The harness runs a real indexer/workspace/applier, counting new source writes separately from existing recovery writes. Cancellation assertions cover no further commands/developer/index/new forward patches, unchanged source after recovery, no target summary contamination, no Error conversation entry, no durable terminal success, once-only noncancellable cleanup with workspace preservation, and released project lock. Journaled cancellation requires RolledBack and forbids Validated/Completed. Active controls prove these paths are reachable.

## Measured build and test evidence

| Run | UTC start - end | Exit | Stdout bytes | Stdout SHA-256 |
|---|---|---:|---:|---|
| draft build | 2026-09-17T00:21:17.432930+00:00 - 2026-09-17T00:21:45.786668+00:00 | 0 | 4491 | 4cf9c94e68259cf34b87a3d2553e8b29948f820ecfa5e649b2ab1b6bcfabd55d |
| first frozen pristine build | 2026-09-17T00:28:37.675276+00:00 - 2026-09-17T00:28:42.291213+00:00 | 0 | 4491 | a76c334d9f8d5dd4a5ea06aba2704c525fe1f35a25f34be2fc6c394c98140a86 |
| invalid first RED (226) | 2026-09-17T00:28:42.292215+00:00 - 2026-09-17T00:36:47.528059+00:00 | 1 | 574294 | bd56cd416af66b86fe2470724b683084b97b1489df0a4e54b3eba3aee6e33305 |
| refrozen pristine build | 2026-09-17T00:38:17.782104+00:00 - 2026-09-17T00:38:22.079434+00:00 | 0 | 4491 | 9d07edca97694eda2f156eaaedf6b1fea9a61deb62ff5fb5de68d2a3642c07e6 |
| valid RED (290) | 2026-09-17T00:38:22.079434+00:00 - 2026-09-17T00:38:28.418608+00:00 | 1 | 302706 | 092813714efeb030b0da1d576b340d40a016765942437846f003ad6b122b1dcd |
| repaired build | 2026-09-17T00:39:46.111262+00:00 - 2026-09-17T00:39:57.136734+00:00 | 0 | 4491 | 5b9de18a57e77560b508d0a4ed92fcb7e731c32fb787e995d5cf94a7fb23a60b |
| frozen GREEN (290) | 2026-09-17T00:39:57.136734+00:00 - 2026-09-17T00:40:04.162071+00:00 | 0 | 57018 | 62f76135a27bb398533a89fe9758f99566157902d5ba5a4f1088d7437e88c927 |
| selected unit union (7506) | 2026-09-17T00:40:48.742792+00:00 - 2026-09-17T00:41:14.581943+00:00 | 0 | 1304248 | fe07ebd5cc3daa65b0466b051fcebf5df7c06e119caa48e28bddbb27f08c9bd4 |
| selected local integration union (20) | 2026-09-17T00:41:14.593082+00:00 - 2026-09-17T00:41:19.526102+00:00 | 0 | 7533 | 5d0a2191062306c92da440863efe74c1509d06fb8b2da2e3df06484130eaa868 |

All build/GREEN/selected-run stderr streams are empty, SHA-256 e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855. First invalid RED stderr: 46514 bytes, SHA-256 a6397cd9bf2830913d6cdbe096f86619b5334edc79f777834ce575509cc3e822; valid RED stderr: 27496 bytes, SHA-256 8abfffd95389805d9ef39e353dc55617624944300f1cb54309bf43d5f122585e.

Selected totals: **7506 unit + 20 local integration = 7526 selected passes**, zero skipped/failed, not the full suite. Unit identity SHA-256: 4a13f97dcd5b5b388e285af69861eb40bf156a6902590acbc68b742c633c910e. Integration identity SHA-256: d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158.

The unchanged filters are the first two text fences in F:/kakou/docs/plan-dependency-materialization-budget.md. Unit: 69 clauses, SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. Integration: 4 clauses, SHA-256 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337. DurableCommandExecutorTests remains ReceiptStructure_-only; no excluded suite was silently added or claimed.

## NuGet direct/transitive audit

Preserved NuGetAudit=true, NuGetAuditMode=all, NuGetAuditLevel=low, warnings-as-errors, locked restore and no-implicit-restore boundaries. No dependency or lockfile was changed.

Command: dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore.

UTC: 2026-09-17T00:41:19.526102+00:00 - 2026-09-17T00:41:22.627876+00:00; exit 0; 23 projects; 23 assets files matched the inherited hashes before and after. Zero reported direct/transitive vulnerabilities, no audit JSON log entries. Stdout: 5609 bytes, SHA-256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a; stderr empty. **Fresh advisory data remains UNATTESTED**: this is a cached-assets audit, not proof of current feed freshness.

## Nine local Gates

All nine initial Gates exited 0 with empty stderr. The completed document must pass the same nine Gates before scoped publication; that final execution metadata and the final manifest are retained in the task handoff, avoiding a self-hashing document rewrite cycle.

| Gate under F:/kakou/tools/ci/ | UTC start - end | Exit | Stdout bytes | Stdout SHA-256 |
|---|---|---:|---:|---|
| validate_repository_text_hygiene.py | 2026-09-17T00:41:22.627876+00:00 - 2026-09-17T00:41:23.417850+00:00 | 0 | 62 | f6c9b1394b66df718a3e10ab6bccd564d2025c29426486d3503f1a7b429c1023 |
| validate_dotnet_sdk_identity.py | 2026-09-17T00:41:23.417850+00:00 - 2026-09-17T00:41:23.491666+00:00 | 0 | 217 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 2026-09-17T00:41:23.491666+00:00 - 2026-09-17T00:41:24.012948+00:00 | 0 | 415 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 2026-09-17T00:41:24.012948+00:00 - 2026-09-17T00:41:24.073597+00:00 | 0 | 257 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 2026-09-17T00:41:24.073597+00:00 - 2026-09-17T00:41:24.149949+00:00 | 0 | 249 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 2026-09-17T00:41:24.149949+00:00 - 2026-09-17T00:41:24.555408+00:00 | 0 | 55 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 2026-09-17T00:41:24.555408+00:00 - 2026-09-17T00:41:24.686184+00:00 | 0 | 56 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 2026-09-17T00:41:24.686184+00:00 - 2026-09-17T00:41:24.846331+00:00 | 0 | 64 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 2026-09-17T00:41:24.846331+00:00 - 2026-09-17T00:41:24.900246+00:00 | 0 | 59 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Initial text hygiene covered 1707 files. NuGet boundary still covered 23 solution projects / 23 lock files. Commands preserve inherited script paths and arguments, with Python -B -W error -X utf8. Gate metadata is read from the existing round700 JSON only; no sealed helper is executed. Build/test use Python's inherited environment plus the recorded explicitEnvironment, never a Node child environment. Existing SDK, caches, output and TEMP roots are reused; no new raw logs, TRX, archive/checkouts/tool roots/backups are created.

SDK: F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe. Solution builds use --no-restore -c Release --nologo -m:1 /nr:false. Tests use --no-build --no-restore -c Release --logger console;verbosity=normal and the exact filters above.

## Ownership, Replay and publication boundary

Pristine orchestrator SHA-256: ea1af5d1595277baca426c0b1577fa6aae2fe2b13f35ba90809b30da8c428a48. Repaired SHA-256: ac64faf6b69d28e91546b4d2d3976f8b1e187c530ac64d1fdaa74e378fdfdaf1. All 92 inherited baseline paths matched before production edits; all 91 protected paths matched after frozen GREEN. Only the orchestrator, the new fixture and this document are owned/stageable this round.

The three inherited untracked files remain protected and must never be staged, published, moved or deleted:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py

Immutable Replay: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

User files and CRM are untouched. Archive scan/cleanup was previously denied and is not retried or worked around. Current archive size/compliance with the 10000000000-byte threshold is UNATTESTED. Publishing code does not authorize deleting the working checkout or .git; GitHub-only local retention is still incomplete. No denied scope is reopened.

The inherited baseline production-ci run 35165499940 was already closed at completed/failure (3 failed jobs, 6 skipped, zero listed steps), with a GitHub job-start payment/spending annotation. It was not repolled. Account billing state is not independently attested. For a genuinely new published SHA, independently verify the remote ref and allow at most four bounded GitHub API reads; do not alter credentials, TLS, billing, account, permissions or repository security. New-SHA CI outcome is recorded after publication in the task handoff, not guessed here.

## Reference and next bounded inspection

Official .NET cooperative-cancellation guidance was retrieved in memory on 2026-09-17 from https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads (84717 bytes, SHA-256 1e771103714f939549d368de17a62578a3e55152121df94c0780b70cad0b48fd). The relevant principle is that listeners observe the token and use ThrowIfCancellationRequested; it does not imply forceful cancellation of an uncooperative collaborator. Web-tool requests produced no content; the official page was actually retrieved and read with verified-TLS urllib, without a local download. The runtime contract and RED/GREEN evidence, rather than a third-party implementation, determine this change.

Next resume: first re-read goal, workspace, final manifest and publication evidence. Do not repeat the frozen regression or closed CI observation without a new reason. Inspect one bounded, independently reproducible remaining admission/ownership gap; possible candidates are late validation result ownership or raw process-indeterminate exception settlement, but neither is asserted fixed here. Preserve durable terminal success, all denied scopes, Replay, dependency audit and user-file boundaries. Leave the overall goal active.
