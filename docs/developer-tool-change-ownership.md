# Developer tool change-history ownership

## Status and scope

Round 709, 2026-09-16. Baseline: 58efa35271dcedd348f0da3a577bccfffff8c678.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall goal: **repository/local contract NOT passed; live production acceptance pending**.
This is a local contract repair, not a full-suite seal or production acceptance.

## Gap and implementation

The old executor exported a list of shared FilePatch children from the public
session.Changes dictionary. Its export guard checked read admission but not the
frozen write scope. Readable indexed files outside AllowedPaths could therefore be
injected into an exported patch. Public edits could also change incremental-edit
baselines, a returned patch, or observation metadata across signing/checkpoint
callbacks. Copying only the outer list did not establish ownership.

DeveloperToolSession now owns an internal DeveloperToolChangeState, initially empty
for both opened and manually initialized sessions. The real executor alone records
accepted edits in that state. The public Changes dictionary retains its identity
and API shape, but receives detached FilePatch copies. An exactly equivalent
replacement remains compatible; manually seeding different entries is not an
accepted mutation interface. The existing typed FilePatch copier and comparator
are reused, covering all seven fields without serialization roundtrips.

- Canonical state drives baseline/hash/reason coalescing, projected patch budgets,
  combined diffs, receipts and exports. No canonical child is handed to callers.
- The public view is compared by exact key spelling, count and all file fields.
  Observed drift latches session integrity loss. Restoring the view cannot clear it.
- Existing read, sensitive-path and whole-content guards remain. Both dictionary
  keys and file paths additionally require frozen write authorization. Sensitive
  and unauthorized cases retain UnauthorizedAccessException before the terminal
  integrity error; those denials still leave observed drift latched.
- Null entries fail closed without being laundered into valid files. The patch
  file-count gate still executes before enumerating an oversized injected view;
  character budgets remain in force. The new integrity exception has a fixed
  message, without rejected content, paths or collaborator messages.
- Entry/normal-return checks and checks around fingerprint and mutation callbacks
  stop successful publication or further file dispatch after observed tampering.
  Abort/close cleanup remains available. DeveloperToolChangeIntegrityException is
  not an ordinary recoverable model/tool error or an optional signing failure.
- GetDiff owns its file snapshot and local diff string before signing. It does not
  reread public LastDiff/count/keys to construct the returned observation afterward.
  Optional ordinary signing failure still permits the established unsigned path.
- DurableOperationException is now explicitly excluded from signing fallback. It
  derives from InvalidOperationException and previously could be swallowed there.
  Cancellation and primary durable callback exceptions keep their original identity;
  integrity checks are not placed in finally blocks that could replace them.
- CreatePatch exports detached children and validates again after successful
  checkpoint completion. A retained view cannot rewrite the returned artifact.

This is ownership among trusted in-process components, not a security sandbox for
reflection or hostile assemblies. Infrastructure already had Application internal
access from round 708; no additional friend assembly was added.

## Frozen regression and correction history

Final new test file:
F:/kakou/tests/CodingAgent.UnitTests/DeveloperToolExecutorTests.ChangeOwnership.cs
SHA256: 762ccedcc65f52b09cede537f1a9e46b94c7aea8af4ff504a9026262dee044e2

117 displayed cases:

- 80 field/key/null/removal tampering cases: ten mutations x four boundaries
  (patch, diff, finish, incremental edit) x opened/manual session.
- 3 readable-but-not-writable injection denials, including restoration after denial.
- 7 exported FilePatch field-detachment cases.
- 1 equivalent-view replacement, retained-reference, coalescing and reversion control.
- 1 sticky integrity-loss control.
- 3 cancellation-priority cases.
- 9 signing callback cases, including ordinary unsigned fallback and a bounded
  await rendezvous (three mutations x three callback modes).
- 2 LastDiff-only mutation controls with authenticated/unsigned receipt validation.
- 2 signer primary-failure controls (cancellation and durable).
- 3 fingerprint-callback cases before verification/edit and after a physical edit.
- 2 file-mutation callback cases, asserting no second-file dispatch and preserving
  an already-thrown durable error.
- 4 completion-callback cases: clean, tamper, durable error and cancellation.

Evidence corrections are retained, not presented as a clean first attempt:

1. Initial compile at 05:47:17.990931 - 05:47:56.437979 UTC failed CS0535:
   the new signer fixture omitted GetRuntimeStatus. No tests ran.
   stdout SHA256: 5515629c5d66f27af73dce9e0d81badf649e8e4894c5b8648c3eadf64b20adc6.
2. A preliminary RED (111 failed / 6 passed) used an incomplete checkpoint wrapper.
   Four cases stopped at the pre-existing fenced-step-journal requirement, not the
   target boundary. That RED was invalidated, the wrapper was wired to the existing
   local step store, and the test was re-frozen before production writes.
   stdout SHA256: c8ca8128c730dcbe5e3093ac35a14512ac79fc24b07ec24db2bd4a2718701e6b.
3. The next repaired run was 116 passed / 1 failed: the new test incorrectly used
   unsigned-only Matches on an authenticated receipt. It was corrected to use
   MatchesAuthenticated with the test signer (not by relaxing receipt production
   code). The tracked production baseline was restored, the just-created helper
   was removed only after its exact SHA256 check, and a fresh RED was run. The
   helper was then recreated from the in-memory implementation; no source backup
   or additional checkout was made.
   superseded repaired stdout: 6a31257a05e5c9f2ffbc3131aa423f7577fe3c7c7909f8a878ca1c44dc136817.
4. After the first valid 117-pass GREEN, code review changed null validation to lazy
   projection so count admission remains ahead of injected-view enumeration.
   Tests were unchanged, and the final build/GREEN below reran the complete oracle.

No final-oracle edit occurred between the final pristine RED and final GREEN.
The older frozen 705/706/707/708 tests and the existing executor fixture are unchanged.

## Final verification (all UTC, 2026-09-16)

| Verification | Start - end | Result | stdout SHA256 |
| --- | --- | --- | --- |
| Pristine build | 05:58:08.653999 - 05:58:17.273822 | exit 0, no warnings/errors | 81af0e67b871721c1a3a6e86b378cc7abfb97663ebecb099a08fed9f68e22f5f |
| Final RED | 05:58:17.274891 - 05:58:22.034942 | 109 failed / 8 passed / 0 skipped | fc2bdb6b50e9b9e4fcd1efca466327dc920b88713d15bdf446e57485edbe18cc |
| Final repaired build | 06:00:51.759441 - 06:00:59.854940 | exit 0, no warnings/errors | a3c64fe698b18aacad08b1ad1958ede9861756b5a8f1ba75d94ffd3f316c614f |
| Final GREEN | 06:00:59.854940 - 06:01:04.247017 | 117 passed / 0 failed / 0 skipped | e433623c86f7a8fda7e4df3db661b2dc4ba1c802195d9220523d8ae00a603308 |
| Related units | 06:01:04.247017 - 06:01:19.767196 | 2273 passed / 0 failed / 0 skipped | c07f9002d4866de1d9fdb149064bb29ebcfa2c57d892d2661e398469561f364f |
| Local integration contracts | 06:01:19.771779 - 06:01:24.683659 | 11 passed / 0 failed / 0 skipped | 3cd0a77fe968d07b141a9758d7bac718a45b00a685b483b9847cd903a83f4373 |
| Cached dependency audit | 06:08:12.019450 - 06:08:15.749342 | 23 projects, 0 reported vulnerable entries | 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a |

Final RED and GREEN have the same 117 distinct displayed names:
c2da7d166f37afb8c3d4981fca48f6bfd2d6a05e5f4580c1477461b6c2c0e41f.
Related-unit names: b6026f996fdded79fdc8e141984deea0fece74877750231b43408613e77ba0a0.
Integration names: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.
Total: **2401 distinct displayed post-repair passes**, not a whole-suite run.

Build: CodingAgent.slnx, Release, --no-restore -v minimal.
Tests: Release, --no-build --no-restore, console;verbosity=detailed.
New test selection: FullyQualifiedName~.ChangeOwnership_.
Related selection excludes .ChangeOwnership_. It runs each class below in full,
except DurableCommandExecutorTests, which selects only .ReceiptStructure_:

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
- DeveloperToolExecutorTests: 129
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

All frozen 705 (46), 706 (98), 707 (62) and 708 (82) ownership cases are included.
Synchronous Judge/Reviewer escalation remains Failed; ordinary fallback,
malformed-artifact quarantine, cancellation/durable priority and indexed denial
contracts remain covered. Integration selection: ApprovalGitOperationContractTests
7; AgentCommandApprovalSuspensionFactoryTests 2; DeveloperSessionCheckpointWiringTests
2. Wiring checks are local composition, NOT live SQL evidence.

Nine unchanged Gates passed at 06:08:09.768596 - 06:08:12.016953: repository text
hygiene (1631 source-inclusive files), SDK identity, NuGet restore boundary,
production-job shell, release shell, Replay preflight, release digest gate,
Kubernetes production contract and Azure verifier runtime. A preliminary wrapper
argument-index mistake stopped before any Gate ran; no validator was changed.
The doc-inclusive rerun passed all nine at 06:16:31.021712 - 06:16:33.252764
(1632 text files; text stdout SHA256
c4edf9302241ccf6be3969ff0bb537c0c65a73555ad721d72882fd9a8a082eb5).
The final evidence wording also receives a text check before staging.

Mandatory audit command retained --vulnerable --include-transitive --format json
--no-restore. All 23 cached asset hashes remained unchanged. NuGetAudit=true,
mode=all, level=low and TreatWarningsAsErrors=true remain. Advisory freshness is
**UNATTESTED**; zero cached findings do not establish current online completeness.
Existing SDK, build output, cache and runtime-scratch paths were reused. No raw logs,
TRX, archive/report directories, toolroots or extra tasks were created.

## Limits, publication and next work

- This does not make Dictionary thread-safe or copying atomic. Transient mutation
  restored before an observation, reentrant/concurrent use, malicious reflection
  and arbitrary process tampering are outside this contract.
- Canonical changes and detached views add bounded-per-patch duplication and checks;
  no new global memory/concurrency limit or benchmarked latency claim is made.
  Mutable options remain a separate issue.
- A physical edit or checkpoint completion may already have happened when callback
  tampering is detected. Failure does not promise rollback. The executor prevents
  successful publication/further dispatch; durable reconciliation remains necessary.
- Successor round 710 adds executor-owned workspace-snapshot custody and Restore
  drift checks; see developer-tool-workspace-snapshot-ownership.md for its distinct
  frozen tests and limits. ReadFiles, recovered-patch ownership, action graphs and
  whole-agent context remain separate. This document describes the 709 boundary.
- No tool schema, receipt format, checkpoint transition, lease rule, command
  arguments or journal schema was changed. Replay tuple remains:
  openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Parent 708 was pushed successfully. Its terminal exact-SHA CI run35059524666
  failed (3 failed jobs, 6 skipped, 0 step entries); sampled annotations had billing
  markers. Exact account cause and independent branch-ref readback were UNATTESTED.
  It was not repolled. This round's commit/push/new-SHA CI are separate subsequent
  publication evidence, not something this pre-commit document claims already done.
- Existing full-suite/TLS and other unresolved failures remain unresolved. GitHub,
  Azure, Kubernetes, SQL, OIDC, Sigstore and GHCR live acceptance is pending.

User/CRM, the three protected untracked files, AgentJobManager.cs and the round-700
seal/pointer remain untouched. That seal is not current HEAD. No archive scan,
cleanup or checkout/Git-metadata deletion was attempted. The cleanup trigger is
10,000,000,000 decimal bytes. Archive compliance and GitHub-only retention are NOT
established; inherited cleanup denials are not retried. The only transient source
removal above was the newly authored helper in this workspace, not archived/user data.
