# Orchestrator project-index ownership (round 707)

Date: 2026-09-16. Baseline: 7e62e54b730cde3de9f3c32068683be9167abf2c.
Successor to round-706 artifact ownership and round-705 plan ownership.

Round-707 scope: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Defect and adopted authority boundary

The initial, batch and validation-repair indexer results were retained directly.
The initial graph was published directly to IProjectMemory and Planner; the batch
and repair graphs were shared with Developer/session, PatchJudge and Reviewer.
ProjectIndex, its lists and child DTOs are mutable. ValidatePatch uses file flags,
content and hashes from that graph as admission authority. A collaborator could
clear IsSensitive or IsContentTruncated and supply full original content to bypass
the orchestrator's denial, including on a later review attempt. Planner could also
invent a project descriptor to suppress empty-repository scaffold ordering.

The repair introduces an internal typed OrchestrationProjectIndexSnapshot:

1. Immediately capture each of the three awaited indexer results, before publishing
   the graph to memory, reporting progress or handing it to an agent. Keep this
   canonical graph private to normalization, repair-scope derivation and validation.
2. Publish a separate capture to IProjectMemory.SetAsync. Do not change the existing
   InMemoryProjectMemory Set/Get reference-identity or scoped-disposal contract.
3. Give each Planner, Developer (including IDeveloperSessionRunner), PatchJudge and
   Reviewer invocation a fresh capture. This includes retries, concurrent candidates,
   dependency batches and automatic validation-repair work.
4. Copy all ProjectIndex fields: ProjectPath, IndexedAt, Files, Projects, Symbols,
   SymbolReferences, CallGraph, Diagnostics, Summary and SemanticSummary. Deep-copy
   every current child DTO and list: file metadata/content/hash/security flags;
   project descriptors/frameworks/project references/package references; symbols and
   their parameter/base/interface lists; symbol references, call edges and diagnostics.
   Immutable strings may be shared. Production capture uses no reflection or JSON.
5. Preserve existing null values, including unused null collections/elements, rather
   than inventing a semantic normalization policy. Required malformed Files/Projects
   still fail the run. This change does not make malformed indexes valid in general.
6. Unlike patch/candidate read views, an index view is a detached working copy;
   changing it alone is not a new integrity exception. It cannot rewrite canonical
   admission flags or other collaborators' inputs. Ordinary Judge failure retains
   deterministic fallback; cancellation and DurableOperationException keep their
   existing priority and are not replaced by copy/tamper-finally behavior.

The 20 security fixtures use the real ProjectIndexer to redact an artificial
password marker or truncate a long comment, while retaining the full source hash.
They then clear the supplied flag(s), replace the view's Content with the known
full fixture text, and return an otherwise valid Update. After repair, canonical
validation rejects every such attempt and the source file remains unchanged. No
real credential is used. Developer/session immediate attacks, retained-producer
attacks and Judge/Reviewer attacks before a later attempt are covered both during
ordinary work and during automatic validation repair.

No public DTO/interface, prompt value, patch-safety policy or Replay version was
changed. Existing round-705 synchronous Judge/Reviewer plan+patch escalation remains
Failed, not success with ignored patch edits. Round-706 artifact tamper checks,
rejected-payload quarantine, exception precedence and malformed-score admission
are unchanged.

## Frozen oracle and local evidence

Both the new test file and its small test-factory injection patch were frozen before
pristine RED. No test edits or production baseline swaps followed RED.

- IndexOwnership test SHA-256:
  27acc6666ef4b6843a84cab5825dd006473064d1b49131116b214a85d57b5ab6.
- AgentOrchestratorTests.cs test-factory SHA-256:
  469071d810d6539c27d841eb3992ed3253764ffd5ded844e8af19d7a49d61016.
- Pristine AgentOrchestrator.cs SHA-256 at RED:
  51711eea9e0399bcfa7ee07dddfa3d7e24a1f99aac7cbd8722dc7005bfd6a527.
- Repaired AgentOrchestrator.cs SHA-256:
  6d9e570decc50e9242d6144b1c7a3bf196a133b145ca22a45745f485b3de7f49.
- New typed snapshot helper SHA-256:
  187abe9ee36487f3fdf721c897f5885d4e8f6036b82736b29c33d9964c379280.

| Frozen group | Cases |
| --- | ---: |
| Retained indexer graph mutations at initial/batch/repair boundaries | 15 |
| Complete detached graphs for six collaborators, immediate/delayed edits | 12 |
| Sensitive/truncated flag bypass attempts, normal and repair work | 20 |
| Existing ordinary/sensitive/truncated file admission controls | 3 |
| Memory/Planner cannot suppress scaffold dependency normalization | 2 |
| Optional null compatibility and required malformed-index controls | 5 |
| Ordinary Judge fallback, cancellation and durable exception priority | 3 |
| Two-candidate rendezvous, Developer and session paths | 2 |
| Total | 62 |

The graph identity test recursively examines all current public DTO properties and
list/element identities; this reflection is test-only. Value snapshots compare the
whole enriched graph. Concurrency uses bounded TaskCompletionSource rendezvous,
not timing-only sleeps. These are orchestration contract tests with fake model,
Git and build collaborators, not live production runs.

Pristine Release solution build: 0 warnings / 0 errors.
UTC 2026-09-16T04:35:53.849476+00:00 to 04:36:40.405718+00:00.
stdout SHA-256: 25436ddce1739ff8db590102155cdb6b19b54ede9ecbcfc79a078cac47d0ca50.

Frozen RED: **52 failed / 10 passed / 0 skipped**, all 62 distinct displayed cases.
UTC 2026-09-16T04:39:15.456587+00:00 to 04:39:21.078515+00:00.
stdout SHA-256: af02afd64c1b28970d50f8724560271cad04306537c49d84cbcc8e7bb111d6f5.

Repaired Release solution build: 0 warnings / 0 errors.
UTC 2026-09-16T04:40:13.092708+00:00 to 04:40:34.489205+00:00.
stdout SHA-256: 4d6226af8e24a13b111c9c90c3817e750a35cebf5d1a96baa985886f13168649.

Frozen GREEN: **62 passed / 0 failed / 0 skipped**.
UTC 2026-09-16T04:40:34.489205+00:00 to 04:40:39.329928+00:00.
stdout SHA-256: d313cda26e297b6eb1a40a7d2af8c12713354871606d152037bd5f677ba1a4fd.
Both runs' sorted displayed case-name SHA-256:
ac3fd31354caaa540fa0270ab4801d373d2ac3758142a2d88421f25b1ab5bcc5.

Related regressions: **1,543 units + 9 integration-project local contracts passed**,
no failures/skips. The unit selection explicitly excludes IndexOwnership_, so the
post-repair total is **1,614 distinct displayed passes**, not a full-suite run or
binary/assembly seal. All frozen round-705 PlanOwnership 46 and round-706
ArtifactOwnership 98 are included and their source hashes remain unchanged.

Unit class counts: AgentOrchestratorTests 333; AgentOrchestratorContractTests 1;
ValidationFeedbackAssemblyTests 24; AgentExecutionBudgetTests 2;
AgentExecutionBudgetLifecycleTests 36; BoundedTextTests 3; SourceIntegrationJournalTests 20;
SourceIntegrationFingerprintProviderTests 118; SourceIntegrationCoordinatorTests 59;
SourceIntegrationRecoveryCompositionTests 2; PatchApplierTests 13;
ProjectPathValidatorTests 6; ProjectLockProviderTests 9; InMemoryConversationMemoryTests 5;
InMemoryConversationSnapshotOwnershipTests 191; ReviewerAgentTests 3;
DeveloperSessionRunnerTests 220; ProjectIndexerTests 46; ProjectIndexerBudgetSnapshotTests 18;
ProjectMemoryLifetimeTests 24; DeveloperToolExecutorTests 47;
DeveloperToolSessionContractProtocolTests 9; DeveloperToolReceiptRequirementCustodyTests 121;
DeveloperToolDependencyInjectionTests 19; DurableCommandExecutorTests.ReceiptStructure_ 214.
The last selection is a method-prefix filter, not that entire partial class.
Unit UTC: 2026-09-16T04:41:29.984576+00:00 to 04:41:47.643018+00:00.
Unit stdout: c76c4f1f29ef0f2a022dc16abe92294b0f91ff13a3620995883300c3b09fdd79.
Unit sorted names: b25d070934800e5f72115ab3e33d441fde2778c15dc4bafefa0e447c472a2651.
Integration: ApprovalGitOperationContractTests 7, AgentCommandApprovalSuspensionFactoryTests 2.
Integration UTC: 2026-09-16T04:41:47.652062+00:00 to 04:41:51.646988+00:00.
Integration stdout: dc7332f01df408589733dcbab52c8531b63f3bc86532ca60fa7902bf815d63d6.

Nine unchanged Gate sources were hash-compared before execution and passed:
repository text hygiene; .NET SDK identity; NuGet restore boundary; production
validation shell; release shell; Replay preflight; release pushed-digest gate;
Kubernetes production contract; protected Azure verifier runtime contract.
UTC 2026-09-16T04:47:51.902859+00:00 to 04:47:54.255085+00:00.
Initial text pass: 1,625 files. Documentation-inclusive text hygiene and exact staged
whitespace/scope are rechecked before publication.

Mandatory cached NuGet audit: --vulnerable --include-transitive --format json --no-restore.
23 projects, 0 reported vulnerable entries, 23 known asset hashes unchanged before/after.
UTC 2026-09-16T04:42:05.556812+00:00 to 04:42:09.205960+00:00.
stdout SHA-256: 031c0bcc5c55ca748e87c9b1efbb6f42577e09570eabe7b581f0d3aace3ead7e.
Advisory freshness is UNATTESTED. NuGetAudit=true, mode=all, level=low and
TreatWarningsAsErrors=true remain unchanged. This is not a fresh-feed attestation.

## Limits, retention and next work

- Capture is not atomic against a producer concurrently mutating the graph while it
  is copied. The indexer and arbitrary in-process collaborators are not sandboxed.
- This adds index-object/list allocations proportional to the indexed graph for each
  invocation. Strings are shared. It does not establish a global memory bound,
  concurrent-run bound or benchmarked latency/allocation acceptance.
- A DeveloperContext index copy is still mutable inside that invocation.
  DeveloperToolSession.Context and tool collaborators can still share that view;
  the tool executor consults it for readable/sensitive path decisions. This repair
  protects orchestrator admission, NOT complete session-internal model/tool access
  isolation. Inspect that separate boundary next, with its own frozen oracle.
- Project-memory store-wide caller ownership, conversation-history/shared service
  state, trusted applier/integration collaborators and final mutable results remain
  separate scopes. The existing memory identity/lifetime tests deliberately remain.
- The public schemas and Replay tuple remain:
  openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

No test/build correction was needed after freeze. Some readonly guessed paths and
PowerShell wildcard paths were absent; no writes came from those reads. Official
web lookups returned no displayed source content and are not cited as inspected
external evidence. The adopted repair is supported by local source and frozen tests.

Outputs were captured in memory, not as raw logs/TRX. No new report/archive directory,
source backup, checkout, toolroot or seal was created. Existing build/cache/scratch
locations were reused. The round-700 seal/pointer is unchanged and is not current HEAD.
User/CRM, three protected untracked files and AgentJobManager.cs remain untouched.
No archive scan/cleanup or checkout/Git-metadata deletion was attempted. The cleanup
trigger remains 10,000,000,000 decimal bytes; archive compliance and GitHub-only
retention are NOT established. Prior cleanup denials do not authorize alternate retries.

Previous round-706 push returned 0; independent branch-ref readback was not verified.
Its exact-SHA CI run 35054798294 was terminal failed (3 failed, 6 skipped; sampled
annotations had billing markers, exact account cause unattested). It was not repolled.
Round-707 new-SHA publication/CI evidence is separate from the precommit evidence here.
Historical full-suite TLS failures/skips, operator/catalog failures, unadopted worker/
lease changes, external material rotation and real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR/KMS acceptance remain unresolved. The overall goal remains active.
