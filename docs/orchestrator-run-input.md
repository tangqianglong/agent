# Per-run request authority

## Contract

At the common entry point of all three RunAsync overloads, AgentOrchestrator now
captures every consumed AgentRunRequest value in a private immutable RunInput.
The capture precedes lease-accessor, execution-budget, progress, planner, developer
and other collaborator callbacks. These ten fields are detached:

- ConversationId and the effective ResourceOwner (execution-context Owner wins).
- Task, ProjectPath and SourceIdentity.
- RequireHumanApproval, ApprovalMode and CommitChanges.
- MaxParallelism and DeveloperCandidateCount; the existing captured RunPolicy still
  clamps both overrides, with no change to the round-703 limits.

The admitted task feeds conversation memory, planning, normal and repair work,
judging and review. The admitted path and normalized source identity select the
workspace and source lock. Approval selection/mode and the direct or fenced source
commit decision cannot be changed by mutating the caller's DTO while work is running.
In particular, changing CommitChanges cannot bypass a durable commit's existing
immutable-base-HEAD admission requirement or unexpectedly enable that requirement.
Invalid entry paths/identities cannot be laundered by a later callback.

Compatibility details:

- Missing conversation IDs are still generated and written back before callbacks;
  the run uses the local ID, not a later read of the mutable request.
- The effective owner is still written back. AgentResourceOwner is a sealed record
  with validated, get-only string identities, so retaining that object does not
  retain mutable owner fields.
- SourceIdentity is still normalized and written back at the existing validation
  stage, inside the existing failure/cleanup boundary. It is not normalized earlier.
- Existing task/conversation validation and the task exception's parameter name are
  preserved. No enum, DTO serialization, public interface or result schema changed.
- A later invocation reads the then-current request. No input snapshot is cached on
  the orchestrator instance. Overlapping runs retain independent execution choices.
- Approval evidence, no-op rejection, source rollback, workspace cleanup, durable
  integrity exception propagation, owner precedence and deadline semantics remain.

All request reads are confined to RunInput.Capture. Outside that function the only
request member operations are the three compatibility write-backs; the task
argument-name string is not a request read. Options reads remain confined to the
unchanged RunPolicy.Capture. Replay/receipt identity is unchanged:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

## Limits

This freezes scalar/string values after capture, not an atomic multi-field read of
an object being concurrently rewritten. Callers must serialize publication when
an atomic request version is required. The compatibility write-backs mean the DTO
itself is not a concurrency-safe output channel: another run may overwrite them.
Use each returned result for that run's authoritative conversation/owner/approval.

This process-local snapshot is not a new durable request schema, persisted policy
version or cross-worker takeover guarantee. The job host's authoritative context,
journal and durable replay contracts are not modified. Returned mutable plans,
patches, histories and other collaborators' configuration remain separate concerns.
It does not make arbitrary callbacks safe, revoke credentials or establish live
production acceptance.

## Verification: September 16, 2026, round 704

Baseline: 04bd07846d18f03bfcb97e985a747c4a1344acf3 (round 703, PROGRESS).
The previous round's completed CI was not repolled. This round made a new scoped
production change rather than repeating its option-snapshot repair.

The new partial fixture reuses GUID-owned scratch directories and the real local
index, patch, lock, workspace and source-integration components. Git, dotnet,
planner, developer and reviewer operations are fakes. The six fenced-lane tests use
an in-memory source journal and execution lease; they do not prove SQL fencing.
No live Git commit, Docker, SQL, Azure, certificate or deployment operation occurs
inside this new suite. Source writes and existing fixture disposal stay within its
GUID-owned scratch root.

### Frozen RED/GREEN

Final test SHA-256:
`3efeda34586b88d34e5499d7d84529e90d9a0d98cce2904d699cbb608ee7f2d3`.
The same final file and explicit RunInput_ filter were used for both runs:

| Execution | UTC start -> end | Displayed outcomes | stdout SHA-256 |
| --- | --- | --- | --- |
| Pristine baseline RED | 02:27:21.319 -> 02:27:25.520 | 63 failed / 11 passed | 4a963338ca0ae0a422ba2c98550b4b5a81556fd3861c47ac996980107a6d1b42 |
| Repaired GREEN | 02:27:54.158 -> 02:27:58.652 | 74 passed / no skips | 2be892007a6acccac52e7c4d85dac5033e8d0ea38ccb3483f8a9646c9c269129 |

Both had 74 unique displayed cases. Coverage includes tightening/loosening of
approval/commit choices, both approval modes, valid and invalid source admission,
Unicode identity normalization, early lease/budget and asynchronous reporting/
developer mutation, requirement consistency through repair, server-owner precedence,
conversation defaults, subsequent request reuse and a barrier-controlled overlapping
run. Six cases exercise the fenced source-commit admission branch.

Final pristine and repaired full Release solution builds succeeded with zero
warnings and zero errors. Repaired build stdout SHA-256:
`dfe986c7c71d7596b0e831f6bd820922dcb99c2414f14810b663c06c401f2c0f`.

### Related regressions

The related unit filter explicitly excluded RunInput_ cases:

| Actual class/selection | Passed |
| --- | ---: |
| AgentOrchestratorTests (including all 68 RunPolicy_ cases) | 115 |
| AgentOrchestratorContractTests | 1 |
| ValidationFeedbackAssemblyTests | 24 |
| AgentExecutionBudgetTests / AgentExecutionBudgetLifecycleTests | 2 / 36 |
| BoundedTextTests | 3 |
| SourceIntegrationJournalTests | 20 |
| SourceIntegrationFingerprintProviderTests | 118 |
| SourceIntegrationCoordinatorTests | 59 |
| SourceIntegrationRecoveryCompositionTests | 2 |
| PatchApplierTests | 13 |
| ProjectPathValidatorTests / ProjectLockProviderTests | 6 / 9 |
| InMemoryConversationMemoryTests / InMemoryConversationSnapshotOwnershipTests | 5 / 191 |
| DurableCommandExecutorTests.ReceiptStructure_ | 214 |

Related units: 818 passed, stdout SHA-256
`f49ed6959ba1e88bd39866e58972ed9e6c0e48ed40883e594fd58675e56e361e`.
Integration-project local selections: ApprovalGitOperationContractTests (7) and
AgentCommandApprovalSuspensionFactoryTests (2), all passed; stdout SHA-256
`4bc9cafd1bffaacb6c3eb5f250e629deb8bcc6e5fb94ee55a7fa55198283d334`.

Total: 901 distinct displayed post-repair cases passed, no skips. This is not a
full-suite rerun, live integration acceptance or a fresh attestation of inherited
assemblies/test identities.

### Gates and NuGet

All nine unchanged Gates passed: text hygiene, SDK identity, NuGet restore boundary,
production-validation job shell, release workflow shell, Replay preflight, release
production gate, Kubernetes production contract and Azure Key Vault runtime contract.
Their source bytes were checked against the baseline commit before execution.

Mandatory cached NuGet audit retained --vulnerable --include-transitive --format
json --no-restore and NuGetAudit=true, NuGetAuditMode=all, NuGetAuditLevel=low,
TreatWarningsAsErrors=true. Final terminal-environment execution at UTC
02:30:06.561691 -> 02:30:08.673085 reported 23 projects / zero vulnerable entries;
all 23 cached asset hashes remained unchanged. stdout SHA-256:
`65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`.
Advisory freshness remains UNATTESTED. This is not a current-vulnerability clearance.

### Preparation corrections and evidence limits

- The initial test build found two xUnit2031 diagnostics. Before the first freeze,
  changed Assert.Single(filteredCollection) to its predicate overload. Assertions
  and analyzer enforcement were preserved.
- Initial 68-case RED was 57 failed / 11 passed; repaired GREEN was 68 passed.
  Freeze revision 1 added six fenced-lane cases without changing those 68 cases.
- Inspection of that new RED exposed an incorrect fixture expectation of a Failed
  result where the existing contract propagates DurableOperationIntegrityException.
  Freeze revision 2 corrected only that new fixture to assert the exception and its
  immutable-base-HEAD diagnostic. No production exception behavior was changed.
  A fresh pristine build/RED and repaired build/GREEN used the final frozen suite.
- Pristine source restoration used an in-memory baseline and a finally restoration
  of the scoped repair. No source backup, alternate checkout or helper was created.
- A REPL post-run identity-comparison expression referenced a non-persistent binding
  and failed after displaying the successful build/GREEN summaries. No exact
  cross-run displayed-name comparison is claimed beyond the same frozen source,
  explicit filter, and independently counted unique cases.
- Two REPL-launched NuGet commands failed with a null path1 before producing JSON.
  Adding four known Windows path variables did not resolve that launch. The same
  mandatory command with the terminal's inherited environment succeeded as reported
  above; the exact missing runtime condition is UNATTESTED. Neither failed attempt
  was counted as an audit pass, and audit/security flags were not relaxed.
- Some read-only probes used nonexistent paths, one JSON shape was initially treated
  as a dictionary, and the first REPL environment setup referenced unavailable
  process state. A documentation template failed parsing before any file write.
  These did not change production or verification assertions.

Outputs/hashes were checked in memory and surfaced through tools, not written as
raw logs/TRX. This source document is a summary, not a sealed evidence bundle.
No archive/report directory, toolroot, backup or seal was added. The round-700
seal/pointer is not current HEAD and was neither refreshed nor relabelled.

## Reference and next work

Inspected the official dotnet/runtime v10.0.0 source via read-only HTTPS in memory:
System.Net.Http/SocketsHttpHandler/HttpConnectionSettings.cs, CloneAndNormalize.
It copies scalar settings and explicitly retains some references/shallow copies;
that distinction informs the bounded snapshot contract here, not a claim of
upstream security endorsement or wholesale deep immutability. Retrieved 8,172 bytes,
SHA-256 d70eccb455a49155b359da525db805e620df2aad1361147cc9390b7d980c5c61.
The web-tool query returned no usable displayed content and is not cited as an
inspected reference. Repository/tag/path: dotnet/runtime, v10.0.0,
src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/HttpConnectionSettings.cs.

The full goal remains ACTIVE. Round 705 closes the agent-facing TaskPlan ownership
gap; see [orchestrator-plan-ownership.md](orchestrator-plan-ownership.md). Returned
CodePatch and review-decision ownership remain separate next work; do not redo
RunPolicy or RunInput capture. Existing full-suite TLS failures/skips, operator
and catalog failures, unadopted worker/lease changes, global mutable state, external
material rotation and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/KMS acceptance
remain unresolved. New-SHA CI must be checked separately after publication.

User/CRM/protected files remain out of scope. No archive scan/cleanup, checkout or
Git-metadata deletion was attempted. The 10,000,000,000-byte cleanup trigger remains;
archive compliance and GitHub-only retention are not proved by this work.

Round-704 scope: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
