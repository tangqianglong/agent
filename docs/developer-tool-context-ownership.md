# Developer tool execution-context ownership

Round 708, 2026-09-16. Baseline: 4da34ad8077008a9543e8ff8d6c80da731fc36df.

Scoped result: repository/local contract passed; live production acceptance pending.
Overall result: repository/local contract NOT passed; live production acceptance pending.

## Defect and adopted boundary

Round 707 privately owned orchestrator admission, but DeveloperToolExecutor still
consulted the mutable DeveloperToolSession.Context graph. A caller or callback could
edit AllowedPaths, indexed sensitivity/path membership, semantic metadata, or the
work-item identity after OpenAsync began. Completed-checkpoint recovery compared its
artifact against WorkItem values reread after an awaited store callback.

The executor now captures one DeveloperToolExecutionAuthority before its first
callback/await. Both normal materialization and both completed-checkpoint branches
carry that same authority into the session. It contains:

- Original WorkItem.Id and RequiredRole strings and a copied AllowedPaths array.
- A privately owned complete ProjectIndex graph, using the existing typed round-707
  copier, including nested project/package/symbol/reference metadata. Strings are
  shared; mutable lists/DTO children are not shared with the public view.
- The existing immutable DeveloperCommandWorkspaceContext reference. Its get-only
  scalar/string identity fields were already immutable; this is not a new identity
  schema, generation rule, or fix for a mutable workspace-record defect.

All executor scope, index, patch-identity and command-workspace reads use that owned
object. Public Context remains the compatible supplied view; changing it does not
by itself throw a new integrity exception, enlarge permissions, or revoke the
original accepted scope. Public parameterless construction and Context init remain
available. The init accessor captures authority immediately, so manually constructed
sessions are protected before their first operation too. OpenAsync uses an internal
constructor to avoid a redundant second full-index snapshot after callbacks.

Application explicitly grants InternalsVisibleTo to the trusted Infrastructure
assembly. This deliberate internal implementation coupling avoids exposing the
canonical index through a public API or copying the full graph on every tool read.
It is NOT an assembly-security boundary against malicious trusted implementations,
reflection, or arbitrary code execution in the same process. The public serialized
property set and tool/Replay schemas are unchanged.

Existing actual-file whole-content classification, sensitive filename rules,
containment, expected-file hashes, workspace drift, durable operation validation,
receipt custody, checkpoint failure modes and cancellation paths remain. In
particular, the deny fixtures use benign bodies with IsSensitive=true to demonstrate
retention of a provider policy deny independently of the existing secret classifier;
we do not claim that clearing index flags bypasses that independent content defense.

## Frozen executable oracle

Test: tests/CodingAgent.UnitTests/DeveloperToolExecutorTests.ContextOwnership.cs
SHA256: 66ecdf5a6f13489f2d935164716799006c24d4e1eed5ee93b401c333b424bc83
Factory: tests/CodingAgent.UnitTests/DeveloperToolExecutorTests.cs
SHA256: c960181519825517667af5a0b6fe61e990b4070c804983342fba7c898669ec86
Factory changes: partial class and optional fingerprint-provider injection only.

| Cases | Contract |
| --- | --- |
| 20 | Indexed policy deny survives flag clearing, removal, rename, list/entry replacement; read/range/list/search/semantic/edit/export/diff/finish guards |
| 24 | Added or replaced write globs cannot authorize create/update/delete outside the original scope |
| 12 | Added/replaced/renamed index entries cannot admit a previously unindexed outside file |
| 8 | Public scope shrinking or injected deny cannot revoke original accepted read/write authority |
| 4 | Patch identity and physical source remain original after work-item/index-view mutation |
| 4 | Symbol, reference, project, framework, dependency and package observations retain original nested metadata |
| 4 | Unchanged controls retain real-content, safe-range, traversal and sensitive-name defenses |
| 1 | Cancellation precedes patch export |
| 1 | Bounded asynchronous rendezvous captures identity before the suspended Open callback |
| 4 | Existing/GetOrCreate completed recovery accepts original artifacts and rejects forged identities despite callback mutation |

Matrix modes are retained caller, public session view, direct/manual initializer,
and Open fingerprint callback where applicable. The rendezvous uses bounded task
completion signals, not timing sleeps. Recovery stores are local test doubles, not
SQL durability acceptance. The 82 names are distinct; no skipped cases.

A generated C# string-escape draft was corrected before the first compile. The first
compile then failed with CS0246 for a missing Execution namespace import (stdout
be42415c8b2081e65c893f0311ef777159875dbaca6dd5fa386f6d63bba49eac).
That import was corrected and the test hash above was frozen BEFORE the successful
pristine build and RED run. No production edit preceded RED. No test, fixture, or
oracle changes occurred between that RED and GREEN, and no production correction
was needed after its first repaired build. Failed readonly guessed path/wildcard
lookups made no writes. Official web lookup returned no displayed source content;
no external source is represented as inspected evidence.

All times below are UTC on 2026-09-16. Console output was captured in memory, not
written as new raw logs/TRX or report/archive directories.

| Validation | Interval | Result | stdout SHA256 |
| --- | --- | --- | --- |
| Pristine build | 05:20:05.713186 - 05:20:18.922987 | exit 0, 0 warnings/errors | 0d6a4481dad635949cd300944fdf39f286118b1fef7c8ebec67c372c9ffe5fd0 |
| Frozen RED | 05:20:18.922987 - 05:20:22.980723 | 77 failed, 5 passed, 0 skipped | 51f6f27dca1a1569391266992005d2aa1526d714250528bd77ebb6f47a531810 |
| Repaired build | 05:21:17.361242 - 05:21:37.252211 | exit 0, 0 warnings/errors | 56b27cb5c294ff01bb578847a5687fba274796435141cf6975b35f59338bd16a |
| Same frozen GREEN | 05:21:37.252211 - 05:21:40.764792 | 82 passed, 0 failed/skipped | 168f951f9ec767d82546d68bbd8ecd38154d913b5cba63fe38d00142bc46fc19 |
| Related units | 05:23:00.311526 - 05:23:19.176574 | 2191 passed, 0 failed/skipped | 45bfb695dce2c7ff8f28ca68251e2cfb255abb42c0fede5419efb44e0d0e65d9 |
| Integration-project local contracts | 05:23:19.179568 - 05:23:37.981911 | 11 passed, 0 failed/skipped | 3347263e4f743cd8dcf26e05de130be9db13eed0a3104067e862e561bfa53d15 |
| Cached direct/transitive NuGet audit | 05:23:33.121427 - 05:23:36.495387 | 23 projects, 0 reported vulnerable entries | 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a |

RED and GREEN sorted displayed-name SHA256:
19ddd55d43356206e449364429f7294b8d22df5dc3d227edea51343713fc823d
Related-unit names: 689038c4a9464bff4f4788bf24efb60d980df8740f4301c3f6401843a020e75d
Integration names: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2

Related units explicitly exclude .ContextOwnership_ and include all frozen705
PlanOwnership 46, frozen706 ArtifactOwnership 98, and frozen707 IndexOwnership 62.
All three test-file hashes remain unchanged. The 705 synchronous Judge/Reviewer
plan-plus-patch escalation still fails closed. The 706 artifact mutation rejection,
fallback, cancellation/durable precedence and malformed-score contracts remain.
Unit selections (whole classes except DurableCommandExecutorTests.ReceiptStructure_):
- AgentExecutionBudgetLifecycleTests: 36
- AgentExecutionBudgetTests: 2
- AgentOrchestratorContractTests: 1
- AgentOrchestratorTests: 395
- BoundedTextTests: 3
- DeveloperActionCycleDetectorTests: 12
- DeveloperActionExecutionFingerprintTests: 4
- DeveloperActionPathAdmissionTests: 182
- DeveloperActionPayloadSerializationTests: 47
- DeveloperBaselineBytePolicyTests: 42
- DeveloperBaselineReadBudgetTests: 46
- DeveloperBaselineTraversalAdmissionTests: 37
- DeveloperCommandDurabilityTests: 5
- DeveloperCommandVerificationReceiptProtocolTests: 13
- DeveloperFileMutationDurabilityTests: 2
- DeveloperPatchVerificationReceiptProtocolTests: 14
- DeveloperSessionCompletionArtifactProtocolTests: 33
- DeveloperSessionCopyBudgetTests: 47
- DeveloperSessionRunnerTests: 220
- DeveloperToolDependencyInjectionTests: 19
- DeveloperToolExecutorTests: 47
- DeveloperToolReceiptRequirementCustodyTests: 121
- DeveloperToolSessionContractProtocolTests: 9
- DurableAgentLlmIdentityTests: 6
- DurableCommandExecutorTests: 214
- InMemoryConversationMemoryTests: 5
- InMemoryConversationSnapshotOwnershipTests: 191
- LocalDeveloperSessionCheckpointStoreTests: 12
- LocalDeveloperSessionStepStoreTests: 6
- PatchApplierTests: 13
- PostgreSqlPasswordFileAdmissionTests: 78
- ProjectIndexerBudgetSnapshotTests: 18
- ProjectIndexerTests: 46
- ProjectLockProviderTests: 9
- ProjectMemoryLifetimeTests: 24
- ProjectPathValidatorTests: 6
- ReviewerAgentTests: 3
- SourceIntegrationCoordinatorTests: 59
- SourceIntegrationFingerprintProviderTests: 118
- SourceIntegrationJournalTests: 20
- SourceIntegrationRecoveryCompositionTests: 2
- ValidationFeedbackAssemblyTests: 24

Integration selection is ApprovalGitOperationContractTests 7,
AgentCommandApprovalSuspensionFactoryTests 2, DeveloperSessionCheckpointWiringTests 2.
The wiring checks inspect local composition, not a live SQL transaction.
Total: 2284 distinct displayed post-repair passes, NOT a full-suite run or a new seal.

Nine unchanged Gates passed initially at 05:24:04.142353 - 05:24:06.444334:
repository text hygiene (1628 source-inclusive files), SDK identity, NuGet restore
boundary, production-job shell, release shell, Replay preflight, release digest
gate, Kubernetes production contract, Azure verifier runtime. The doc-inclusive
rerun at 05:25:44.591324 - 05:25:46.892048 passed all nine Gates (1629 text files).
No Gate source was changed; the final evidence wording also receives a text check.

The inherited SDK and build/cache/scratch locations were reused. Both builds used
--no-restore; tests used --no-build --no-restore. The mandatory audit used
--vulnerable --include-transitive --format json --no-restore. All 23 cached asset
hashes remained unchanged. NuGetAudit=true, mode=all, level=low and
TreatWarningsAsErrors=true remain. Advisory-feed freshness is UNATTESTED; cached
zero findings do not establish current online advisory completeness.

## Limits and next inspection

- Capture is not atomic against arbitrary concurrent mutation during synchronous
  graph copying. Initial malformed authority is not repaired into permissive defaults.
- One owned index per opened/initialized session adds linear allocation; there is
  no new global memory/concurrency bound or benchmarked latency acceptance.
- The executor never treats public Context as authority now, but DeveloperAgent
  still uses its original context for prompts, action validation and progress. This
  is not whole-agent model/history isolation. Plan/review/history are deliberately
  not copied into this narrower tool authority because the executor does not use them.
- Session Changes, ReadFiles, LastDiff and expected workspace snapshot remain public
  mutable state. Existing export validation is retained; this does not establish
  general patch-buffer ownership, universal write-scope validation of externally
  injected changes, or a sandbox for arbitrary in-process collaborators. Inspect
  this separate patch-buffer/export boundary next rather than declaring it solved.
  Successor round 709 (developer-tool-change-ownership.md) now owns canonical change
  history, checks write scope/view integrity and detaches exported files. Expected
  workspace snapshot custody and the other limits remain separate open work.
- No new session registry, lifetime rejection, receipt format, command arguments,
  journal schema, lease rule or checkpoint state transition was introduced.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

User/CRM, the three protected untracked files, AgentJobManager.cs, and the round-700
seal/pointer are untouched; that seal is not current HEAD. No new checkout, source
backup, toolroot or raw-log directory was created. No archive scan/cleanup or
checkout/Git-metadata deletion was attempted. The cleanup trigger remains
10,000,000,000 decimal bytes. Archive compliance and GitHub-only local-retention
completion are NOT established; inherited cleanup denials are not retried.

Previous707 push returned 0. Independent branch-ref readback was not verified;
exact-SHA CI run35057172028 proves GitHub received that commit, not branch-ref
readback. It was terminal failure (3 failed, 6 skipped, 0 steps; two annotation
samples with billing markers, exact account cause UNATTESTED). It was not repolled.
Round708 publication and new-SHA CI evidence are separate from this precommit record.
Historical full-suite TLS failures/skips, operator/catalog failures, unadopted
worker/lease changes, global mutable configuration, external material rotation,
and all live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/KMS acceptance remain
unresolved. The overall production-readiness goal stays ACTIVE.
