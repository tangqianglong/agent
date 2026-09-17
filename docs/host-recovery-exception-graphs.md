# Durable-host recovery classification for exception graphs

Date: 2026-09-17 (round743). Baseline: c52e1336bff68571851289954f79f930eb8ce5a4. Branch: codex/sql-fixture-cleanup-reliability.

**repository/local contract passed; live production acceptance pending**

This records a bounded local reliability repair, measured crash RED/GREEN, selected regression, cached direct/transitive dependency audit and static Gates. It does not establish full production acceptance, fresh advisory retrieval, physical process-tree exit, arbitrary exception formatting safety or a real SQL/process restart drill. Publication and final-document Gate outcomes are recorded separately in the continuation handoff after these document bytes are fixed.

## Reproduced worker crash

The host RequiresManualRecovery classifier recursively followed ordinary InnerException and AggregateException.InnerExceptions via Any(RequiresManualRecovery). A public durable-host fixture built 32,768 ordinary-plus-aggregate wrapping iterations around a typed command-process uncertainty signal. On unchanged production code, running the isolated frozen deep sentinel caused the testhost to crash with Stack overflow. Its trace repeatedly named AgentJobManager.RequiresManualRecovery and Enumerable.Any; the test run was aborted before any completed test identity or terminal-settlement assertion.

This is an observed process crash, not merely a source inference. RED is one aborted sentinel invocation, NOT 141 failed assertions or a completed RED matrix. The 48-level shared-DAG matrix was deliberately not run on the pristine recursive implementation. After the repair, the exact unchanged sentinel completed successfully, followed by all141 new fixture cases.

## Repair and unchanged fail-closed semantics

Only RequiresManualRecovery in F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs changes. An explicit Stack<Exception> replaces recursive traversal. A HashSet<Exception> with ReferenceEqualityComparer.Instance records each object on admission, before it enters the worklist. Repeated references therefore do not enqueue/re-expand the same object. All aggregate causes are considered when necessary; ordinary wrappers contribute their InnerException. No Flatten, GetBaseException, producer Equals/GetHashCode, text matching or recursive self-call is used.

DurableCommandApprovalRejectedException is pruned before matching its DurableOperationException base. Denied/expired terminal rejection remains a non-recovery leaf; it must not hide an unrelated critical aggregate sibling. The nine positive families remain:

1. ActionJournalDeterminismException
2. ActionJournalIntegrityException
3. ActionJournalVersionIncompatibilityException
4. DurableOperationException
5. CommandProcessOutcomeIndeterminateException
6. WorkspaceCheckpointException
7. WorkspaceIntegrityException
8. ActionJournalUnknownDispatchException
9. ActionJournalTransitionException

The stack may visit aggregate siblings in the opposite order to the previous Any traversal. For the fixed exception graphs covered here, the boolean typed-recovery result is unchanged; a positive type or pruned rejection still terminates that branch as before. This is not an ordering guarantee for concurrently mutated exception graphs.

Cancellation-catch precedence, terminal-source-success semantics, finalization/journal algorithms, message/logging behavior, approval ContainsException helper, leases/timers/deadlines/token wiring, options, dependencies and Replay remain unchanged. Round742 application-level uncertainty normalization is protected rather than rewritten. No configured traversal/CPU/memory budget is introduced; reference de-duplication is not a global resource quota.

## Frozen public-host tests

Fixture: F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.RecoveryExceptionGraphs.cs

SHA-256: 042ff0ca1f846bb10887032ca582757f32bc32a274aef704d52818b3cb487a7b

Written once and frozen before the pristine build. No correction, refreeze, reduced depth or relaxed assertion was used to obtain GREEN.

| Group | Dimensions | Count |
| --- | --- | ---: |
| Deep sentinel | 32,768 ordinary-plus-aggregate wrapping iterations; process uncertainty; active token | 1 |
| Graph matrix | 5 shapes x14 leaf cases x2 request-token states | 140 |
| New fixture total | Sentinel plus matrix | 141 |

Shapes: aggregate-second, deep, shared, identity-first and identity-last. The shared case builds48 levels with duplicate references to the same ordinary child and arranges that ordinary shared branch to be visited before the candidate by the iterative stack. The identity-sensitive exception overrides Equals and GetHashCode to throw; both aggregate orders are covered. Leaf cases cover all nine positive families, ordinary failure, denied approval, expired approval, rejection followed by a critical sibling, and critical sibling followed by rejection. Each matrix combination runs with active and cancelled request tokens.

Tests use the existing ProcessUncertaintyOrchestrator, CreateManager/CreateServices, InMemoryDurableLeaseStore, RecordingApprovalJournalRepository and CountingWorkspaceManager. They exercise the public durable-host path rather than invoke the private classifier. The asynchronous collaborator genuinely suspends before release. Before release there is one orchestration call and no workspace finalization or quarantine. After release the tests assert:

- terminal job status Failed, preserving the requested cancellation flag;
- ManualRecovery vs Failed journal disposition AND matching finalization target;
- one quarantine for recovery, or one ordinary finalization for ordinary/rejection cases;
- no workspace delete/archive, no premature cleanup, and once-only orchestration;
- exactly one matching job.manual-recovery-required or job.failed event, not its alternative; no job.completed, job.cancelled or job.source-lease-recovery-scheduled event;
- the fixed top-level failure message does not copy the private leaf marker;
- durable context defers cleanup to the host; the quarantine context/lease carry the same run-attempt identity;
- manual-recovery retries are refused both by the original manager and after a fresh manager reloads the persisted in-memory store snapshot.

Bounds: the fixture deliberately supplies an ordinary fixed-message outer exception and NullLogger. It proves classifier/host settlement for these graphs, not arbitrary Message/ToString implementations, AggregateException formatting, downstream logger safety or top-level OperationCanceledException catch bypasses. Reload uses an in-memory store snapshot, not SQL or an OS process restart. These are not physical process-tree/cross-job quarantine or live infrastructure tests. No cyclic/concurrently mutated graph test, global resource quota or whole-service no-crash guarantee is claimed.

## Measured execution

All times are UTC on2026-09-17. Both solution builds passed with0 warnings and0 errors. All completed GREEN/regression test runs had0 failures and0 skips; their unique counts equal the measured passed counts.

| Execution | Start UTC | End UTC | Exit | Passed / failed / skipped or outcome |
| --- | --- | --- | --- | --- |
| Pristine solution build | 2026-09-17T02:16:53.486905+00:00 | 2026-09-17T02:17:53.659514+00:00 | 0 | build: 0 warnings / 0 errors |
| Frozen deep sentinel RED | 2026-09-17T02:17:53.660514+00:00 | 2026-09-17T02:18:04.775007+00:00 | 1 | testhost Stack overflow; run aborted; no completed identities |
| Repaired solution build | 2026-09-17T02:21:20.612059+00:00 | 2026-09-17T02:21:33.982200+00:00 | 0 | build: 0 warnings / 0 errors |
| Exact frozen sentinel GREEN | 2026-09-17T02:21:33.982200+00:00 | 2026-09-17T02:21:37.158231+00:00 | 0 | 1 / 0 / 0 |
| Full new graph fixture GREEN | 2026-09-17T02:21:37.158231+00:00 | 2026-09-17T02:21:48.301482+00:00 | 0 | 141 / 0 / 0 |
| Prior host process-uncertainty regression | 2026-09-17T02:21:48.301482+00:00 | 2026-09-17T02:21:50.659088+00:00 | 0 | 10 / 0 / 0 |
| Unchanged selected units | 2026-09-17T02:23:21.898963+00:00 | 2026-09-17T02:24:16.761732+00:00 | 0 | 8378 / 0 / 0 |
| Unchanged selected integrations | 2026-09-17T02:24:16.780032+00:00 | 2026-09-17T02:24:19.054022+00:00 | 0 | 20 / 0 / 0 |
| Related host success/journal integrity cases | 2026-09-17T02:24:19.055018+00:00 | 2026-09-17T02:24:21.372548+00:00 | 0 | 8 / 0 / 0 |

Distinct passing integration identities this round:141 new +10 prior host +20 selected +8 related =179. The separately repeated sentinel is already included in141; it is not a180th distinct integration case. The selected unit union is8378 cases, not the entire solution test suite. No SQL-backed live acceptance is inferred from test names.

| Execution | Unique identities | Sorted identity SHA-256 |
| --- | --- | --- |
| sentinelGreen | 1 | f91fd66c7533194b21f48843f92dcd7d269f4f5d8c590f9eb9f5fec53abc7ab3 |
| graphGreen | 141 | 7a3a1b2034396a57e91fdb950001ee09a48621e1fadf77d87cc58932596189bc |
| priorHost | 10 | 64edaa83041d6a31d2fa970c6dfe7d44b4375d677289758375e2cf06922e4ba6 |
| selectedUnits | 8378 | 64b737c60034706b4d604c943aa06627bb6b327c67013236615376eca00eefc8 |
| selectedIntegrations | 20 | d19f1caddebb6504251aa20d6b0f342cdb6edbfb7a6d37f9b7e6ce535543a158 |
| relatedHost | 8 | d1fe83966596115fb19858e8bf8166e3f8041eb74f33f7ab74ef897ffedfddce |

Identity digests use sorted unique console identities, UTF-8 with a trailing LF. RED has no completed identities and is not assigned a passing-suite identity digest.

| Execution | stdout bytes | stdout SHA-256 | stderr bytes | stderr SHA-256 |
| --- | --- | --- | --- | --- |
| Pristine solution build | 4491 | dd2a9447dc788bf033daf2755f5185df7dbfe5603857737a3cb70219ee3f8911 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Frozen deep sentinel RED | 1724244 | 39777f96576f69e1f6e96ab0c5c79665197d08122cf4c23387457b80c6b9c2cb | 8282 | c1c35b25df368b05305e437c495e3a961806a3b63982321751c1ceff4073a010 |
| Repaired solution build | 4491 | 3961c87e4549f3a16b4ea3df0cbb2944c2c458dff5a5733f5bd9ccb287e68e47 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Exact frozen sentinel GREEN | 847 | ad5a1c96fe0f0e3cc59ed4570c96efb2c1985eb364fbeab2db789cb4d1e2933e | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Full new graph fixture GREEN | 29910 | db3fae50884190e0af1e5a1e323f7bca5c20807348daeca3f3f6a7517a083bd1 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Prior host process-uncertainty regression | 2622 | edbcc44b6a1d13e4b8c08bcca09a37bb6eeababbe752d7d6083d6a21499aa088 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Unchanged selected units | 1495681 | a2779a85dec67ef87f11fe8e2b4f6eb2123d21f5dd386e716ef5b6f0deaba064 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Unchanged selected integrations | 7540 | 0d84fea44f8abfbd692773fcc2387f0af56a09ee74682b6f5bdebb78ce170c01 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Related host success/journal integrity cases | 2199 | 85d311e76eb5afd89574a419a76d031add3abf53d6389df4ca0db5dd8b92b6a8 | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |
| Cached direct/transitive audit | 5609 | 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a | 0 | e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 |

Output was captured in memory; no new rawlog/TRX/dump collection was requested. This does not attest to uninspected OS crash-dump state or archive size.

## Reproduction commands and filters

Existing SDK: F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380/dotnet.exe

Python: C:/Users/wands/AppData/Local/Programs/Python/Python312/python.exe

Read-only execution metadata: F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json and STATIC-GATES-FINAL.json. These JSON files are read as data; sealed helpers are not executed. Python subprocesses use os.environ.copy() plus the recorded explicitEnvironment. Dotnet is not launched using a Node child environment. Existing SDK/cache/output/TEMP locations are reused; no new tool/output/archive roots or source downloads are created.

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj --no-build --no-restore -c Release --filter <filter> --logger "console;verbosity=normal"
dotnet test tests/CodingAgent.UnitTests/CodingAgent.UnitTests.csproj --no-build --no-restore -c Release --filter <filter> --logger "console;verbosity=normal"
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Deep sentinel filter: FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_DeepSentinel

Full graph filter: FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.RecoveryExceptionGraphs_

Prior host filter: FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.ProcessUncertainty_

Related host filter: (FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithPreparedAction_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedDeveloperSession_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SuccessfulRunWithUnfinishedActionAndLlm_|FullyQualifiedName~CodingAgent.IntegrationTests.DurableAgentJobManagerTests.SqlDurableApproval_MarkerIntegrityFailure_)

Selected unit/integration filters are unchanged from the first two command fences in F:/kakou/docs/plan-dependency-materialization-budget.md. Unit filter:69 clauses,SHA-256 cf855416bc3d65db12d390ddfcbe9f4169222bfe361b611cd59c422b5ea55c9b. Integration filter:4 clauses,SHA-256 1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337. The DurableCommandExecutorTests portion remains ReceiptStructure_-only.

## Dependency audit and static Gates

Cached audit: 2026-09-17T02:24:21.383659+00:00 to 2026-09-17T02:24:24.488967+00:00, exit0,23 projects,23 unchanged assets,zero reported vulnerable packages and logs[]. Fresh advisory retrieval is NOT attested. NuGet true/all/low,warning-as-error,locked restore and trusted signers remain unchanged. This audit includes direct/transitive packages; a cached no-findings result does not prove current feed freshness.

All nine initial Gates passed with empty stderr. Each recorded metadata command is run with Python -B -W error -X utf8 and its unchanged original arguments. These Gates are rerun against the completed document before publication; those subsequent outcomes are recorded in continuation evidence rather than asserted as already executed in this prepublication document.

| Initial Gate | Start UTC | End UTC | Exit | stdout SHA-256 |
| --- | --- | --- | --- | --- |
| validate_repository_text_hygiene.py | 2026-09-17T02:24:24.494754+00:00 | 2026-09-17T02:24:25.388006+00:00 | 0 | 27572d5587052f232aeffcadaffa331bf841c35576b72dfaed8cd03ef837f94b |
| validate_dotnet_sdk_identity.py | 2026-09-17T02:24:25.388006+00:00 | 2026-09-17T02:24:25.462241+00:00 | 0 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 2026-09-17T02:24:25.462241+00:00 | 2026-09-17T02:24:26.027534+00:00 | 0 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 2026-09-17T02:24:26.027534+00:00 | 2026-09-17T02:24:26.097770+00:00 | 0 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 2026-09-17T02:24:26.097770+00:00 | 2026-09-17T02:24:26.176892+00:00 | 0 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 2026-09-17T02:24:26.176892+00:00 | 2026-09-17T02:24:26.592289+00:00 | 0 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 2026-09-17T02:24:26.592289+00:00 | 2026-09-17T02:24:26.732132+00:00 | 0 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 2026-09-17T02:24:26.732132+00:00 | 2026-09-17T02:24:26.907207+00:00 | 0 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 2026-09-17T02:24:26.907207+00:00 | 2026-09-17T02:24:26.965421+00:00 | 0 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Text hygiene validated1716 files at the initial-Gate stage, before this new document. Other passing Gate summaries:SDK10.0.400,4 Dockerfiles,4 frontend directives,8 base images,7 offline build RUNs and6 setup-dotnet steps;23 solution projects/lock files,32 literal direct package declarations;production validation shell78 runSteps;release shell87 runSteps. Replay,release pushed-digest,Kubernetes security/deployment and Azure verifier runtime static contracts passed. These are local contract checks,not live workflow or deployment execution.

Immutable Replay tuple: openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

## Change boundaries and publication handoff

At round start,102/102 baseline paths matched. Before production repair,101/101 protected paths,1/1 original production file and1/1 frozen fixture matched. After GREEN and again after the selected regressions,101/101 protected paths,1/1 frozen fixture and1/1 repaired production file matched,with no mismatches. This manifest is a selected protection set,not a hash census of the entire checkout.

Host SHA-256 before: ff27e6e574e72c6f7a20aca7bb3a4ee8181deaf443e6a652cf56db73a42aeee7

Host SHA-256 after: cb630b50f451e896eb51345254c7d857aa14a3b0ab32ffc26c4eb49efabd0c2c

Scoped publication owns exactly these three files:

- F:/kakou/src/CodingAgent.Api/Jobs/AgentJobManager.cs
- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.RecoveryExceptionGraphs.cs
- F:/kakou/docs/host-recovery-exception-graphs.md

The final manifest is to contain104 paths:102 inherited paths with the host hash updated,plus the frozen fixture and this document. The completed-document Gates,diff check,final manifest verification,scoped commit/push and independent new-SHA remote verification must precede a publication-complete claim. No all-workspace staging or force push is authorized.

Three inherited untracked files remain protected and must not be edited,staged,published,moved or deleted:

- F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs
- F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs
- F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py

User files and CRM remain untouched. No new agents/tasks,checkouts,backups,rawlog/TRX or scattered tool/output/archive roots are added. The archive threshold is10,000,000,000 decimal bytes. The prior archive-scan/cleanup denial is not retried or worked around; current archive size/compliance is UNATTESTED. GitHub-only local retention remains incomplete; publication permission is not permission to delete the checkout or .git. All other inherited denied scopes remain closed.

Prior base-SHA CI observation is closed:run35173023496,attempt1,completed/failure,3 failed jobs,6 skipped,zero listed steps. A GitHub annotation reported a payment/spending-related job-start block; the account condition is independently UNATTESTED. Its4/4 API-read budget was consumed and it must not be repolled. A genuinely new SHA has a separate at-most4-read budget including independent remote-ref verification; no account/payment/security/credential-store changes are authorized. New-SHA CI results are not known at this document snapshot.

## Primary references actually read

Bounded HTTPS reads used verified TLS,no redirects,20-second timeouts and a2MiB response limit; content was kept in memory. The web tool supplied no usable content,so the primary references were read directly. These are narrow reference excerpts,not a full upstream review or downloaded source checkout.

- Official StackOverflowException documentation: `https://learn.microsoft.com/en-us/dotnet/api/system.stackoverflowexception?view=net-10.0`. 79664 bytes;SHA-256 15ef43466a2e4a80ae7933b538679d3a4c811e066465e29687947af18e5466ef. Read 2026-09-17T02:17:52.750885+00:00 to 2026-09-17T02:17:53.249970+00:00. The deep-recursion/default-process-termination/user-code-handling limitation supports isolating the crash reproduction; the actual RED trace remains the local defect evidence.
- Pinned .NET runtime ReferenceEqualityComparer source: `https://raw.githubusercontent.com/dotnet/dotnet/e2c1e00b3d0f96afb892fb261d5921565b400246/src/runtime/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/ReferenceEqualityComparer.cs`. 2948 bytes;SHA-256 6659cfd4ff92ac13427b5422f00b329c0d3f851693434c10c13b1e223f039ff5. Read 2026-09-17T02:17:53.249970+00:00 to 2026-09-17T02:17:53.776688+00:00. Read the reference-equality and RuntimeHelpers.GetHashCode excerpts. The throwing-equality host controls independently exercise the repaired local behavior.

Next resume: read goal,workspace,this document,the104-path final manifest and the publication/CI handoff before choosing a distinct reproduced gap. Do not repeat this completed classifier repair or repoll closed observations without new evidence. Candidates such as arbitrary-exception formatting or other orchestration boundaries concealing process uncertainty are not yet proven defects here; reproduce independently before editing and do not reopen denied scopes. Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and applicable process/custody recovery acceptance remain pending. Keep the overall goal active.
