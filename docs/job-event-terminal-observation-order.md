# Job SSE terminal-observation race (round749)

Date: 2026-09-17. Base commit: a0cc127139c1299143bddf7daeabeb674e9e1b49. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

This is a bounded repository repair, not production acceptance. Final selected verification is **9393 distinct passing identities** (8378 units + 1015 integration), zero failures/skips; it is **not the full repository suite**. No live SQL/Azure/Kubernetes/OIDC/Sigstore/GHCR acceptance is inferred from these local runs. The overall production-hardening goal remains active.

## Gap and final repair

The SSE loop previously paired a bounded event page with a job snapshot read afterward. If an empty page observes the old committed state, and the terminal job plus its last events commit before the snapshot read, the controller can close the stream without sending those events. This is a cross-read ordering error even when the terminal job/events are committed atomically; it does not require a corrupt store or a throwing logger.

Final change in F:/kakou/src/CodingAgent.Api/Controllers/AgentJobsController.cs:

1. Retain the already-authorized admission snapshot instead of discarding it.
2. Each iteration remembers whether a terminal snapshot was observed **before** reading that page. It reuses admission/the previous iteration's snapshot; no new preflight query is introduced.
3. Retain the existing page-then-snapshot query order. On an empty page and terminal snapshot, immediately continue draining only when terminal was newly observed **and** `LastEventSequence > delivered cursor`.
4. An empty page after terminal was already observed closes normally, including retained-history gaps, an exact cursor or a future cursor. This is **not** an unbounded wait for a watermark. A newly terminal snapshot that advertises no unseen sequence still closes immediately, before an overdue heartbeat.

No changes to the store, persisted event/job schema, sequence assignment, owner predicate, scope validation, canonical after/Last-Event-ID parsing, page-size bound, write format/headers, 300ms idle delay, monotonic heartbeat clock, cancellation catches, metric identities, worker admission, lease/fencing/token logic, finalization or Replay tuple. The race path adds a necessary subsequent page, not a duplicate look-ahead query; every loop still issues one page read and one snapshot read, plus the initial admission snapshot.

Boundary: the proof concerns events represented by the newly observed committed terminal snapshot. It does not establish linearizable reads for arbitrary eventually consistent providers, guarantee delivery of writes that happen after terminal publication, provide replay of pruned history, or prove real production network delivery. The persisted-store contract and current access-control/retention policies remain authoritative.

## Frozen public-boundary fixture

F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobEventTerminalObservationTests.cs uses the real public AgentJobsController.Events method, real AgentJobManager and real scoped ApiKeyCredentialResolver. A durable store double exposes a TaskCompletionSource barrier **after capturing an empty page**. The test publishes the terminal job/events while the request is suspended, then releases the old empty read. No reflection, polling sleep or assertion inside a contained diagnostic callback is used to manufacture RED. The manager is not started as a worker and the store rejects initialization/full-history reads/writes; no external mutation is involved.

87 new identities:

- 24 already-settled cases: Succeeded/Failed/Cancelled x page sizes1/2 x no cursor/query/header/matching sources.
- 48 commit-after-empty cases: the same matrix x zero/two already-visible prefix events. Sequences4,7,9,12,15 deliberately contain gaps. Assertions include an already-flushed prefix and complete ordered suffix with no duplicates.
- 2 separately named first-page/resumed-cancellation sentinels.
- 3 bounded-close cases: pruned retained gap, exact cursor, future cursor.
- 6 post-transition failures: snapshot/page x IOException/unrelated OperationCanceledException/UnauthorizedAccessException. Exact original exception identity and error-vs-terminal close metrics are checked.
- 1 cancellation while the empty read is suspended: no subsequent event delivery; caller cancellation and client_cancelled close classification remain intact.
- 3 pre-admission guards: foreign owner404, missing scope403, invalid cursor400, all with zero event page reads.

Delivery assertions cover owner/job/after/maxCount on every page, one snapshot per page plus admission, original JSON message containing a newline, enum serialization, id/event/data framing, stable streaming headers, flushing, terminal close counter and balanced active-stream gauge. Additional existing HTTP cursor tests exercise real local Kestrel HTTP/1 and HTTP/2; the new deterministic race fixture itself is a controller/store integration test, not live SQL or browser acceptance.

## Development history (including non-accepted attempts)

- Initial fixture compilation at07:44:14.491963-07:45:08.665667 UTC failed with four errors: three uses of nonexistent AgentRunStatus.Running and an invalid Owner constructor argument. Corrected to Developing and the Owner initializer before any production edit. This was **not behavioral RED**.
- Corrected build at08:03:14.215834-08:03:47.451154 passed; initial healthy24 at08:03:47.454161-08:03:53.176175 all failed because a raw HttpContext.User is not the controller's authoritative credential source. A diagnostic-only repeat inspected that failure. The fixture was fixed to use real scoped key resolution before production edits. Flush assertions were also made independent of host-specific extra PipeWriter flushes. These are fixture setup corrections, **not accepted RED**.
- Final pristine build at08:10:53.148235-08:11:09.790029 passed, zero warnings/errors. Healthy24 at08:11:09.790029-08:11:12.025609 passed. Fixture SHA256 was then frozen at dd47c0b75ceaf92f54b0fce9ef0e49f6f89a73fb249ba4c502bd083a5de096ae and never changed afterward.
- Accepted pristine RED:24 pass/2 fail/26 unique. Cursor7 expected[9,12,15] but received[]; cursor0 expected[4,7,9,12,15] but received[]. Production source was still 260faab4df1bcc6bfbb0f06f59e9a43030762c5d0ef6d7167071d041a01e8ee7.
- The first repair moved every snapshot read ahead of its page. Frozen26 and full87 passed, but the expanded unchanged regression found20 heartbeat tests failing because the blanket reorder introduced a needless terminal read/delay. Units8378 passed and integration995 passed/20 failed. **That intermediate repair was not accepted or published. No existing test was modified, excluded or weakened.**
- The final repair reuses the earlier snapshot and narrows re-reading to newly observed terminal+unseen sequence. The same frozen26 passed again; new87+unchanged heartbeat20 passed107/107. Final8378+1015 regression then passed. The20 earlier failures remain in the evidence rather than being hidden.

## Final evidence and commands

All timestamps are UTC on2026-09-17. SDK:F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe. Python:C:/Users/wands/AppData/Local/Programs/Python/Python312/python.exe.

Commands inherit the real exec-process environment plus the explicitEnvironment read as data from F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json. No sealed helper was executed, no Node child environment ran dotnet, no restore was requested, and no new output/cache/TRX/rawlog/helper/toolchain/archive root was created.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <exact-filter> --logger "console;verbosity=normal"
```

| Evidence | Start-end UTC | Exit | Pass/fail/skip | Unique | stdout bytes | stdout SHA256 |
|---|---|---:|---|---:|---:|---|
| Accepted pristine RED | 08:12:18.632306-08:12:20.576242 | 1 | 24/2/0 | 26 | 9974 | 2f722df6adbea6efa408439e932977cab30853cba906bdebbf35b9be1eaa0718 |
| Final build | 08:22:07.775835-08:22:21.668418 | 0 | -/-/- | - | 4491 | 07277f6437404a0f2d07535b4be600e9bf9b86add92a5d325e3b6bd1f52c304a |
| Final frozen GREEN | 08:22:21.668418-08:22:24.685736 | 0 | 26/0/0 | 26 | 5331 | e2ceb0050b8e69ab21917aa5161d0800e0925330a5824bcd356724a1671f044c |
| New87+unchanged heartbeat20 | 08:22:24.685736-08:22:33.700232 | 0 | 107/0/0 | 107 | 20254 | 97c0812a54ba0fde209875a15c5d9e6c44efcac1af54f35466f086b57af26b0d |
| Final selected units | 08:24:59.582976-08:25:59.542665 | 0 | 8378/0/0 | 8378 | 1496086 | e3bd6200c7690fb2f07cdbb0a4f7ef58605da1c5beb6e4679fc2d1a720c61f59 |
| Final selected integration | 08:25:59.548227-08:26:42.811216 | 0 | 1015/0/0 | 1015 | 267583 | 4ceb70c64f846fe4eadcbd73c152be1549ccd907bb805c4e7ce56eea52e7dc5f |

Final build:zero warnings/errors. stderr:341 bytes for accepted RED; zero for every final build/test above. Final union9393 has zero overlap between the two project runs. Identity digest(sorted unique full names, LF joined plus final LF):776f73bb47264261841eab7e898d930f3350717650405a8364cd8dbff512ec27. Unit identity digest:64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8; integration digest:590de5b5abb60163c164a5a0ba45aad693a62fd112adde293d601fb2e270c620. Frozen RED/GREEN identity digest:6fc86347efac8f676e8a4b171db0e0e5aa8cec235db30e11b897dcf0a4e26ae8. Focused26/87/107 runs and earlier8378 runs are subsets and are **not added again**.

Exact unchanged unit filter: the first text fence in F:/kakou/docs/plan-dependency-materialization-budget.md; SHA256:cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. DurableCommandExecutorTests remains ReceiptStructure_-only; inherited denied LeaseDeadline/combinedGREEN scopes are not selected.

Exact final integration filter (prior831 retained; added87 new cases and97 existing related SSE cases):

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.FailureDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ReceiptRecoveryDiagnostics_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningUnavailable_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.DurableDeveloperReceiptSigningRecovery_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPagingTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsEventPageSuccessAndFailureMetrics|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventPageDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_UsesStartupProjectionInsteadOfFullHistoryLoad|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_EmitsStartupProjectionMetricsWithoutJobIdentifiers|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_DurableStartupProjectionEvictsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_LocalStartupProjectionRetainsTerminalSnapshots|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForLegacyActiveJobWithoutIdentity|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStoreTests.Manager_ExplicitModeBlocksStartupForApprovalIdentityMismatch|FullyQualifiedName~CodingAgent.IntegrationTests.AdmissionGateConstructionTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobStartupDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RunTracing_|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamLifecycleTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventHeartbeatClockTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventCursorHttpTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventStreamConcurrencyTests.)
```

Filter SHA256:17710393b47a1df5abdda3756567d492cf68f97d994c7469c7dc430fa606add7. Focused new-fixture filter:`FullyQualifiedName~CodingAgent.IntegrationTests.AgentJobEventTerminalObservationTests.`.

## Supply-chain audit and repository Gates

Final cached direct/transitive audit at08:26:15.869409-08:26:18.013630 UTC:exit0,23 projects,0 reported vulnerable packages; all23 project.assets.json SHA256 values matched before and after. stdout5609 bytes, SHA256:65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a; stderr0. **Fresh advisory retrieval is UNATTESTED.** Cached results are not evidence that today's advisory feed was freshly downloaded.

```text
dotnet list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

NuGet audit true/all/low, warnings-as-errors, locked restore and trusted signers remain unchanged. Nine final-source pre-document Gates passed using `python -B -W error -X utf8` plus the corresponding recorded command arguments from STATIC-GATES-FINAL.json in the same metadata directory. Every Gate exited0 with stderr0:

| Gate under F:/kakou/tools/ci/ | Start-end UTC | stdout bytes | stdout SHA256 |
|---|---|---:|---|
| validate_repository_text_hygiene.py | 08:26:18.016124-08:26:18.848502 | 62 | 3ffa9c44de5d50c35aed19a4bdac8d3fd437248f62f11da47b6a2cec7635ceb9 |
| validate_dotnet_sdk_identity.py | 08:26:18.848502-08:26:18.922125 | 217 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 08:26:18.922125-08:26:19.456402 | 415 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 08:26:19.456402-08:26:19.526852 | 257 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 08:26:19.526852-08:26:19.597782 | 249 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 08:26:19.597782-08:26:20.003047 | 55 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 08:26:20.003047-08:26:20.135817 | 56 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 08:26:20.135817-08:26:20.307606 | 64 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 08:26:20.307606-08:26:20.366855 | 59 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

The completed document is to be rechecked with all nine Gates before staging; those post-write results belong in the publication/continuation evidence, not a self-referential rewrite of this document.

## Primary references actually inspected

- WHATWG HTML, server-sent events: https://html.spec.whatwg.org/multipage/server-sent-events.html. HTTPS200 read at2026-09-17T07:23:29.759323+00:00,76656 bytes, SHA256:a796d286f8d1bc276fb0eee5b1e63089f1f3c581c69d70c52a21414f809e655d. Inspected event framing and last-event-ID/reconnection state. Those transport rules do not make separate application storage reads atomic.
- Microsoft Learn, SET TRANSACTION ISOLATION LEVEL: https://learn.microsoft.com/en-us/sql/t-sql/statements/set-transaction-isolation-level-transact-sql?view=sql-server-ver17. HTTPS200 read at2026-09-17T07:23:30.176929+00:00,67518 bytes, SHA256:44005f04eced2773ea63b8f2beb4f779d5768c5b52b33936ecc20be4f92ce25a. Inspected the READ COMMITTED explanation that committed data can change between statements. It motivates the ordering analysis; it is not a test of this user's SQL server or database settings.

The web tool produced no usable citation payload for the attempted reads; the source bodies above were independently retrieved using verified HTTPS, a2MB read bound and25s timeout and the relevant passages were actually inspected. No citation IDs or fresh reads of old dotnet/agent references are invented. No external project code or dependency was imported.

## Scope, hashes and publication boundary

Three intended changed paths only:

- F:/kakou/src/CodingAgent.Api/Controllers/AgentJobsController.cs:SHA256 28cc8b42c0cbf2e3d43490a6ecc4605fc9a03c3bcb231f40d015f6dac378bfe1.
- F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobEventTerminalObservationTests.cs:SHA256 dd47c0b75ceaf92f54b0fce9ef0e49f6f89a73fb249ba4c502bd083a5de096ae (frozen before accepted RED).
- F:/kakou/docs/job-event-terminal-observation-order.md:this evidence document.

The unchanged inherited115-path baseline matched at entry. Final-source pre-document manifest121/121 matched, including these existing SSE test hashes:

- F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobEventHeartbeatClockTests.cs: 458db0b9a6f47019a26dd6f607e9ec74933f5efd57876e0fb172ab74f9d0087a.
- F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobEventStreamLifecycleTests.cs: b1b0b532b04c27f4154aee71d9d66c3fc53db6fa40739121bea5feca386b5dcb.
- F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobEventStreamConcurrencyTests.cs: 2a3702ccab3fa60c54b9450833c76b9666c210b2c00c2c17124e5cdf69f0ef01.
- F:/kakou/tests/CodingAgent.IntegrationTests/AgentJobEventCursorHttpTests.cs: d040c59abd2008fed8e1789f6c5ebf424a34e5e07ec168a97675e18fbcb613e5.

The inherited three protected untracked files remain untouched/unstaged/unpublished; all other denied scopes remain closed. No CRM/user files, archive contents, active checkout or .git directory are deleted or moved. The archive limit remains **10,000,000,000 decimal bytes**; archive scan/cleanup remains denied, so its size/compliance is UNATTESTED. Final GitHub-only/no-local-source retention is not achieved and must not be implied.

Replay remains exactly:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

Publication must stage only the three paths above and use a bounded non-force push. The new substantive SHA may receive at most four exact api.github.com reads including independent branch-ref verification. Run35192220429 and all older runs are already closed; do not repoll them. No empty commit resets, account/payment changes, TLS/security weakening or credential persistence are permitted. A hosted CI-start/billing annotation is not an overall blocker while meaningful permitted local work remains, and never constitutes production acceptance.

Next: resume from the final published commit/manifest and choose another permitted high-value production gap, not this completed SSE read-order boundary. Preserve all fail-closed and Replay contracts; require real live-system acceptance separately.
