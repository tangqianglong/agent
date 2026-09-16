# Reviewer target path lookup memory and count admission

## Status and reproduced gap

Round 726, 2026-09-16 UTC. Baseline: 5174986a1e9b3530cf88847fe5a95e4b92591549.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

ReviewerAgent previously replaced every backslash in each target and indexed path with
slash, then built or queried an OrdinalIgnoreCase HashSet. These whole-string copies
occurred before optional current-file prompt admission. An 8192-character prompt limit
did not prevent a single 1,048,576-character path from allocating megabytes on entry.
The retained public ReviewAsync fixture measured 2,144,936-4,257,528 allocated bytes per
pristine invocation for target-only, unmatched-index and matching-index inputs, ASCII
and non-ASCII, at fan-out one and four. Matching oversized current-file blocks must
still stop enumeration, not be skipped to let a later matching file into the prompt.

A second boundary shared this lookup: AgentOptions already defines
MaxTargetFilesPerStep (default 64; validated range 1..100,000), and AgentOrchestrator
checks target entry count under its captured plan policy. Direct Reviewer entry did
not. Lists with 32,768 unique or duplicate entries and configured limits 1, 64 or 1024
still dispatched one or four model calls. Pristine per-invocation allocations for these
cases were 1,882,544-3,298,040 bytes. Duplicate entries count toward the existing policy;
HashSet deduplication is not permission to admit an oversized original collection.

This is a local input-admission/resource reproduction, not a live load test, denial of
service in a deployed environment, universal heap/RSS bound or CPU-budget proof.

## Repair and preserved contracts

Capture MaxTargetFilesPerStep before prompt-memory admission, clamped to the existing
validated 1..100,000 range. The captured scalar governs this invocation even when the
caller changes AgentOptions while admission is pending; the next invocation captures
its new value. The existing prompt reservation is disposed on rejection and no model
is called. This does not move target validation ahead of the memory gate or all earlier
mandatory prompt assembly; it precedes target-lookup storage and model dispatch.

ReviewerTargetPathLookup retains admitted immutable input string references instead
of whole normalized copies. Check the original collection count before allocating the
lookup; count entries again during enumeration before adding each reference. Its
private HashSet uses a slash-normalizing ordinal-ignore-case comparer with fixed
64-character stack buffers. Normalize only one bounded span at a time. Both equality
and hashing use ordinal-ignore-case operations on those spans; a chunk boundary never
splits a valid UTF-16 surrogate pair. HashCode includes length and each bounded chunk's
ordinal hash. This process-local lookup hash is not a canonical or durable identifier.
No cache, external package, native-heap allocation API, pooled whole-path buffer or cloned index
is added by this implementation. Runtime hashing internals have not been inspected.

The fixture differentially checks membership against the previous explicit contract:
string.Equals(target.Replace('\\', '/'), indexed.Replace('\\', '/'),
StringComparison.OrdinalIgnoreCase). It includes slash/case, empty paths, repeated
separators, dot segments, composed/decomposed Unicode distinctions, sharp-s/ss,
dotless-I/long-s, unpaired surrogates, and supplementary Deseret casing at positions
62/63/64/65/126/127/128/129. No filesystem canonicalization or Unicode normalization is
introduced. Indexed-file order and duplicate entries, original displayed paths and
existing break-on-first-oversized-matching-block behavior stay intact.

Null target and indexed paths still fail closed without model dispatch. They now
explicitly throw ArgumentNullException instead of relying on Replace's null failure;
exact null exception-type compatibility is not claimed. An excess count throws
InvalidOperationException with only the configured limit, not any path payload.

The lookup's metadata is bounded by the captured target-count policy, not a new
universal bound proportional to prompt characters. Original caller-owned strings and
collections, unsynchronized concurrent mutation, total indexed-file count, traversal
and hashing CPU work, other mutable input ownership and whole-process RSS are separate
limits. The existing DTO's normal List enumeration does not establish safe concurrent
mutation. This round does not redesign those boundaries or imply they are all closed.

Round 724 result ownership and round 725 captured work-item identity, fully prevalidated
specialist panel and aggregate task settlement remain unchanged. Prompt schemas,
model purpose, roles/order, canonical operation factories and Replay are unchanged:
**openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec**.

## Frozen reproduction and local validation

Frozen test: tests/CodingAgent.UnitTests/ReviewerTargetPathLookupTests.cs.
263 LF newline-terminated lines, 98 distinct cases, SHA256:
589f7217148135a5627fed841749d1f6d259005d2dd39d3af6265ffece11a8a8.
No fixture edits after retained pristine RED; repair only in ReviewerAgent.cs and the
new ReviewerTargetPathLookup.cs. The pristine baseline built with this fixture before
production changes. All 98 displayed names match RED/GREEN, sorted newline-joined UTF8
name SHA256: 6b04a74884ca299bf9493d61352fe2ba3b480a40cb9d0d957ac5c4c3c871dba0.

Pristine: 34 failures and 64 controls passed. Failure groups: 12 large-path allocation,
12 oversized-collection rejection, six over-limit count boundaries and four
policy-snapshot/next-invocation cases. Passing controls: 44 differential path-membership,
12 admitted count boundaries, four indexed-order/duplicate/break and four null-path
fail-closed cases. Repaired: all 98 pass without changing assertions or ceilings.

Allocation fixtures prepare large caller-owned input before measurement, warm the same
public entry path, and measure GC.GetAllocatedBytesForCurrentThread. Their fake model
client and memory gate complete synchronously, and the fixture asserts completion on
the measured thread. The frozen ceiling is 512,000 bytes per measured invocation; all
24 repaired large-path/excess-collection cases pass it. Successful console output did
not export per-case GREEN allocation amounts, so no invented minimum/maximum is used.
The policy mutation cases separately use a real gate and deterministic held admission,
not a sleep-based race. All reservations are checked as released after settlement.

All intervals below are 2026-09-16 UTC. Output hashes concatenate stdout then stderr.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 17:40:47.322206-17:41:14.896538 | exit 0; 0 warnings/errors | 8ef43c90195e385fd8f60185677d5f0f945b970e58551133f61b5776b6c6376c |
| pristine-red | 17:41:14.896538-17:41:18.631714 | 64 passed; 34 failed | c15b4ee7b90c68d44c1a044fc21adbf22f09e95dbff8573e80a588c588731023 |
| repaired-build | 17:45:56.205569-17:46:07.161149 | exit 0; 0 warnings/errors | 781e42d94c3e03d4f11d29d960d8cdd88ad55bc6279191f9db49107edacfd17b |
| frozen-green | 17:46:07.161149-17:46:10.112369 | 98 passed | 0a4e1d503724c27e15306f0a729d53b0e7303aefc0cc5405ca5327aba2b28eaa |
| selected-units | 17:47:09.925939-17:47:25.352209 | 5421 passed | 69d09ab956c2505570dfd60055561cc1d30e9dd29dcfa457894ea7858831a24b |
| local-integration | 17:47:25.368310-17:47:30.155788 | 11 passed | 0fbe9e8b7286da5f6227c538818e523062bd008b5681310b7bd11c782f0f4414 |

Expanded regression: 54 selection clauses, exactly the inherited 53 plus the frozen
ReviewerTargetPathLookupTests class. 5421 selected units and 11 local integrations
passed, zero failures/skips: **5432 selected passes**, not a full-suite claim. The
standalone 98-case GREEN is already included and is not added again. DurableCommandExecutor
remains ReceiptStructure_-only, not its full class; local integration is 7+2+2 contract
cases and does not exercise a live SQL service. Selected unit displayed-name SHA256:
cc6240094f21a67b610b60921c17140917f9494b4ba4814e723be02987a97e0f.
Local integration displayed-name SHA256:
1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.

Build: dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false.
Tests: dotnet test <project> --no-build --no-restore -c Release --filter <selection>
--logger "console;verbosity=normal". Existing dotnet-10.0.400-round380 SDK and inherited
output/temp/cache roots only; no TRX/raw-log archive, restore or tool installation.
Unit filter UTF8 SHA256: 228a0382063fe4638ab89fa79db9900ae2156e04187968f33528f0554e94aec0.

<!-- exact-unit-filter-start -->

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.)
```

<!-- exact-unit-filter-end -->

Exact local integration filter:

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.)
```

Cached direct/transitive NuGet audit: 17:47:30.158668-17:47:33.310268 UTC, exit 0,
23 projects, zero reported vulnerabilities/problem logs and empty stderr. All 23 asset
hashes matched the inherited baseline and stayed unchanged. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Command: dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format
json --no-restore. NuGetAudit=true/all/low, warnings-as-errors, SDK identity and restore
boundary remain unchanged. Advisory feed freshness remains **UNATTESTED**; a cached
zero report is not a fresh advisory attestation or blanket supply-chain approval.

<!-- gate-evidence-start -->
Nine unchanged Gates passed, all exit 0 with empty stderr. Text hygiene validated 1674
files. Commands use Python -B -W error -X utf8 tools/ci/<Gate> .; release-production
instead receives .github/workflows/release-image.yml. No Gate implementation,
configuration, NuGet setting or fail-closed rule is weakened.

| Gate | UTC interval | Output SHA256 |
| --- | --- | --- |
| validate_repository_text_hygiene.py | 17:49:53.589282-17:49:54.341706 | 4fcd09a88d910a56d6f45cf13b728a5f9c512239dc8c33693bc729accd234651 |
| validate_dotnet_sdk_identity.py | 17:49:54.341706-17:49:54.405980 | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | 17:49:54.405980-17:49:54.936721 | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 17:49:54.936721-17:49:54.994624 | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 17:49:54.994624-17:49:55.066000 | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 17:49:55.066000-17:49:55.464666 | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 17:49:55.464666-17:49:55.602796 | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 17:49:55.602796-17:49:55.763582 | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | 17:49:55.763582-17:49:55.814775 | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

All 52 inherited protected file hashes matched before publication, including the
unchanged round-725 fixture and the three protected untracked files. These checks
cover the retained protected manifest, not an archive scan or live acceptance.
<!-- gate-evidence-end -->

## Publication and unresolved acceptance

Parent 725 was nonforce-pushed as 5174986a1e9b3530cf88847fe5a95e4b92591549. Its
production-ci run 35128597170 completed/failure: nine jobs, three failed, six skipped,
zero steps. The sampled annotation had billing/payment/spending markers; exact account
condition remains UNATTESTED. That terminal run and older terminal runs are not polled
again. These parent facts do not attest this patch's CI. After publication only the new
SHA may be inspected with at most four bounded API requests, without credential logging
or storage. The publication scope is the repair, new helper, frozen test and two related
evidence documents; no protected untracked work is included.

The dotnet/runtime Marvin.OrdinalIgnoreCase.cs GitHub open and official String.GetHashCode
net-10.0 API open returned no inspectable content. External review is **UNATTESTED**.
Candidate locations only, not inspected dependency evidence:
- https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/Marvin.OrdinalIgnoreCase.cs
- https://learn.microsoft.com/en-us/dotnet/api/system.string.gethashcode?view=net-10.0

Actual inspected local references: ReviewerAgent, existing prompt/file materialization
tests, ProjectSemanticContextFormatter, OrdinaryAgentPromptLimits, AgentOptions count
range and AgentOrchestrator's captured target-count policy. No external clone, download,
install or dependency update occurred. Historical full-suite/TLS, operator-disposal and
catalog-freshness work, unadopted lease/worker changes, fresh advisory attestation,
remaining ownership/resource boundaries, rotation/live KMS, recovery and live
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved.

User/CRM files and protected untracked work remain untouched. No archive scan or cleanup
is retried; previous denials remain in force. The decimal 10,000,000,000-byte threshold
is not attested satisfied; inherited size is stale. Existing checkout is retained, so
GitHub-only retention is incomplete. No new task, subagent, backup, scattered version
copy or archive/tool root is created. Full goal remains ACTIVE.

## Successor: issue merge memory

Round 727 addresses a distinct completed-response boundary in
[reviewer-issue-merge-memory.md](reviewer-issue-merge-memory.md). Strictly parsed review
responses within both existing durable character limits still caused whole normalized
issue-key copies and duplicate-element grouping buffers. The frozen 198-case fixture
retains 14 pristine allocation failures and 184 merge-semantic controls; all pass with
bounded-scratch comparison and stable streaming winners. Expanded selected validation
passes 5619 units and 11 local integration tests, not the full suite. The target-count
and target-path lookup protections above, result snapshots, panel lifecycle and Replay
remain unchanged. See the successor for evidence and remaining acceptance limits.
