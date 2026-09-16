# Orchestrator artifact ownership (round 706)

Date: 2026-09-16. Baseline: 2ad445caad33aa75c3e1fc1225c84b427da95c65.
Successor to the round-705 plan-ownership contract, not a replacement for it.

Round-706 scope: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Defect and authority boundary

The orchestrator previously retained the Developer's returned CodePatch directly,
including its Changes/FilePatch/SuggestedCommands graph. A collaborator retaining
that object could alter already-validated content from a later progress, memory,
Judge or Reviewer callback. Validated candidates were passed directly to the Judge,
and the selected canonical patch directly to the Reviewer. PreviousReview and
returned ReviewResult/PatchCandidateScore graphs also shared mutable references.
Readonly context records and IReadOnlyList interfaces did not establish ownership
of their mutable elements.

This repair owns completion artifacts at the orchestration boundary. It does not
make all public DTOs immutable or claim that an arbitrary in-process collaborator
is a sandboxed adversary. Public schemas/interfaces and the Replay tuple are unchanged.

## Adopted behavior

1. At Developer completion (including IDeveloperSessionRunner), run existing patch
   validation on the supplied patch before allocating an owned graph. Copy it and
   validate the owned copy again before installing it as the candidate's patch.
   Existing WorkItemId, file count, character count, path, operation, source hash,
   original content, sensitivity/truncation, no-op and test-integrity rules remain.
2. Copy every current CodePatch field: WorkItemId, AuthorRole, Summary, BaseCommitSha,
   Changes and SuggestedCommands. Each FilePatch is separate, including FilePath,
   Operation, OriginalContentHash, OriginalContent, NewContent, UnifiedDiff and Reason.
   Immutable strings may be shared; lists and mutable element objects are not.
3. A rejected, unadopted candidate now keeps its default empty CodePatch, identity,
   strategy and validation diagnostics. It does NOT retain the raw invalid producer
   payload in the result audit. This is an intentional diagnostic-content change,
   without changing DTO shape. Oversized/invalid graphs are not cloned just for
   reporting. Late edits cannot launder a rejected payload into a valid candidate.
4. Each Judge invocation receives a detached candidate array and detached candidate
   envelopes, patch graphs and ValidationErrors lists. The canonical validated
   candidate ordering, validity and deterministic score remain private.
5. Each Reviewer invocation receives its own detached patch view. After a normal
   agent return, structural comparisons reject any observable change to the read
   view, including metadata, null replacements, array ordering and nested elements.
   These are full field comparisons, not the existing repeated-patch fingerprint.
6. Synchronous Judge/Reviewer tampering fails closed rather than silently applying
   the original patch. Judge tampering followed by an ordinary error also fails
   closed, not deterministic fallback. This retains round-705's path-escalation
   failure expectations. Ordinary Judge failure without tampering still falls back;
   unknown candidate selection remains covered by existing regressions.
7. Cancellation and DurableOperationException never enter the ordinary Judge
   fallback or get replaced by a tamper-check exception. No throwing finally was
   added. The new internal artifact-integrity exception reaches ordinary run failure.
8. Capture each returned ReviewResult before adding it to result/history and before
   reporting or using Approved. Copy all ReviewIssue fields and the Issues list.
   Give a separate previous-review copy to every Developer/session/Judge invocation,
   including retries and concurrent candidates. Mutating one view cannot rewrite a
   previous audit decision or another candidate's feedback.
9. Preserve Judge score known-ID filtering, first-record deduplication and ordering;
   detach each retained score and Concerns list at the existing score assembly point.
   Capture the selected candidate ID once for lookup. Malformed null Scores and null
   score entries still fail outside ordinary Judge fallback, rather than becoming a
   successful fallback through a newly added catch boundary.
10. Preserve optional null metadata instead of normalizing it to empty values.
    Existing required conversation-role admission still rejects null Developer or
    Reviewer roles. Approved review Issues=null remains allowed; this is not new
    semantic validation of review findings or Judge score ranges.

Later mutations of retained detached views, after the call's integrity check, cannot
reach canonical content. Canonical result patches still go to trusted local applier
and integration services, and the completed result is still a mutable public DTO.
The existing request/run-policy/plan capture code is not weakened or repeated.

## Limits and explicit nonclaims

- Copying and comparison assume stable publication of agent results. They are not
  atomic snapshots against unsynchronized concurrent producer mutation during
  capture/check, nor proof that an agent never temporarily edited and restored a view.
- Each new agent view allocates list/object copies. Existing admission limits run
  before Developer patch capture; the change does not bound previously unbounded
  metadata strings/lists, review issues, scores or total process memory. No throughput,
  allocation, cancellation-latency or process-isolation benchmark was performed.
- ProjectIndex, history/shared service state, global options outside the captured run
  policy, trusted appliers/integration services and external material rotation remain
  separate ownership/admission surfaces. This is not an all-artifact immutability seal.
- Replay stays exactly:
  openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Tests use fake agents/Dotnet/Git collaborators and real local project indexing,
  PatchApplier and isolated/source filesystem assertions. They are not real provider,
  GitHub Actions, deployment or live production acceptance.

## Frozen regression evidence

File: tests/CodingAgent.UnitTests/AgentOrchestratorTests.ArtifactOwnership.cs.
Final frozen SHA-256:
895eacdfbe1931c80ecee9d3614bb1933022ca1a7769493fe7dbb4cff362a329.

98 distinct displayed cases, no skips:

- 22 retained Developer/session patch cases across 11 progress/agent/memory boundaries.
- 30 synchronous Judge/Reviewer patch field/list/null tamper cases.
- 10 Judge candidate envelope/array/null tamper cases.
- 2 ordinary Judge error controls, with and without tampering.
- 4 delayed retained Judge/Reviewer patch/candidate-view mutation cases.
- 8 returned review decision/nested issue mutation cases, approval and rejection,
  memory and progress boundaries. Rejection retains MaxIterationsExceeded, not Failed.
- 6 immediate/delayed previous-review isolation cases across Developer/session/Judge.
- 1 concurrent-candidate previous-review rendezvous and mutation case.
- 3 retained Judge score graph cases, including known-ID filtering/deduplication.
- 2 malformed Judge score controls that must remain fail closed.
- 4 cancellation/durable-integrity precedence cases after tampering.
- 3 optional-null/required-role admission controls.
- 3 rejected path/character/file-count payload quarantine cases.

Final pristine RED: 78 failed / 20 passed / 0 skipped.
UTC 2026-09-16T03:58:10.241635+00:00 to 2026-09-16T03:58:14.268064+00:00.
stdout SHA-256: ee6e409ebe227b4350143429f3ef1ade7da181baab45d518d5673e396c0119c2.
Repaired GREEN: 98 passed / 0 failed / 0 skipped.
UTC 2026-09-16T04:01:33.753882+00:00 to 2026-09-16T04:01:38.947842+00:00.
stdout SHA-256: d1ae99179237cfbc339c0e55da52e7cd9c4954c7d7b538e13eaa601c1f000558.
Identical sorted displayed-case-name SHA-256 in both:
c161219418c7dfd5186d1ec1419b3ac405114557ba3b80640b8f8dd47ba94711.
No test edits after this FINAL RED. Both final pristine and repaired full Release
solution builds used --no-restore and reported 0 warnings / 0 errors.
Pristine build stdout: 19320308d6ad1fedfa0d88856fbecf43b0cc64108404cd5406d55746b9b76390.
Repaired build stdout: f8ee39c0d06703dc003eaa663200c45141cf1bb5e9e5a4c11e4f88677ef9f124.

Related local regressions: 1,161 units, explicitly excluding ArtifactOwnership_,
plus 9 integration-project local contracts, all passed, no skips. Together with the
98 GREEN cases this is 1,268 distinct displayed post-repair passes, not a full-suite
run or binary/assembly seal. All 46 frozen round-705 PlanOwnership cases are included
and their source SHA-256 remains unchanged.

Unit class counts: AgentOrchestratorTests 235; AgentOrchestratorContractTests 1;
ValidationFeedbackAssemblyTests 24; AgentExecutionBudgetTests 2;
AgentExecutionBudgetLifecycleTests 36; BoundedTextTests 3; SourceIntegrationJournalTests 20;
SourceIntegrationFingerprintProviderTests 118; SourceIntegrationCoordinatorTests 59;
SourceIntegrationRecoveryCompositionTests 2; PatchApplierTests 13;
ProjectPathValidatorTests 6; ProjectLockProviderTests 9; InMemoryConversationMemoryTests 5;
InMemoryConversationSnapshotOwnershipTests 191; ReviewerAgentTests 3;
DeveloperSessionRunnerTests 220; DurableCommandExecutorTests.ReceiptStructure_ 214.
The last selection is a method-prefix filter within a partial class, not a full-class run.
Unit stdout: 567cd311f2fea9915c00c3c8aa35b43b7f3791f18b46bdf260c00d38c47ac9f1.
Integration: ApprovalGitOperationContractTests 7, AgentCommandApprovalSuspensionFactoryTests 2.
Integration stdout: 17e8ffc26b108173a3393de7a43d6a17e39be09b857dc12d30e99dac0170237d.

Nine unchanged Gate sources were hash-compared before execution and passed:
repository text hygiene; .NET SDK identity; NuGet restore boundary; production
validation shell; release shell; Replay preflight; release pushed-digest gate;
Kubernetes production contract; protected Azure verifier runtime contract.
The initial text pass covered 1,622 files; the final documentation-inclusive pass
covered 1,623 files. Scoped whitespace checks passed; exact staged scope and
whitespace are rechecked at publication.

Mandatory cached NuGet audit ran --vulnerable --include-transitive --format json
--no-restore: 23 projects, 0 reported vulnerable entries; 23 known asset hashes
unchanged before/after. UTC 2026-09-16T04:03:22.157322+00:00 to
2026-09-16T04:03:25.335802+00:00.
stdout: 031c0bcc5c55ca748e87c9b1efbb6f42577e09570eabe7b581f0d3aace3ead7e.
Advisory freshness is UNATTESTED. NuGetAudit=true, mode=all, level=low and
TreatWarningsAsErrors=true remain unchanged; this is not a fresh-feed attestation.

## Corrections, retention and next work

The first test-only build hit xUnit2031; the fixture was changed to Assert.Single's
predicate overload without changing the assertion meaning. A preliminary 96-case
run (79 failed / 17 passed) then exposed a bad fixture assumption: null conversation
roles are not optional. Before ANY production edit, the mistaken successful
null-role control was replaced with three controls (optional null metadata succeeds, null Developer
role fails, null Reviewer role fails). The final 98-case oracle was rebuilt and refrozen
above. That preliminary run is not the final RED/GREEN comparison. Production was
still byte-identical to baseline at final RED. Some readonly guessed source paths
were absent. Official-documentation web lookups returned no displayed content and
are not cited as inspected evidence.

Outputs were captured in memory, not written as raw logs/TRX. No new report/archive
directory, source backup, checkout, toolroot or seal was created. Existing build,
cache and runtime scratch locations were reused and can change. The round-700 seal
is not current HEAD and was neither refreshed nor relabelled.

User/CRM, the three protected untracked files and AgentJobManager.cs remain untouched.
No archive scan/cleanup or checkout/Git-metadata deletion was attempted. The
10,000,000,000-byte cleanup trigger remains, but archive compliance and GitHub-only
retention are NOT proved. Prior cleanup denials do not authorize alternate retries.

Round 707 now owns ProjectIndex across the three indexer returns and gives separate
views to memory and agents; see orchestrator-project-index-ownership.md. Session-internal
tool/index authority remains a separate gap; do not relabel this as full tool isolation.
Historical full-suite TLS failures/skips, operator/catalog failures, unadopted worker/
lease changes, external material rotation and real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR/KMS acceptance remain unresolved. Do not relabel older terminal failed
CI as passed or repoll those runs. New-SHA publication/CI evidence is separate.
