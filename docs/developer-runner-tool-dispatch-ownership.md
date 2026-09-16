# Developer runner tool-dispatch ownership

## Status and scope

Round 713, 2026-09-16. Baseline commit: 8d8f414de8a2f03e294a60f44df343be1840c951.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall goal: **repository/local contract NOT passed; live production acceptance pending**.

This closes a specific successor gap to developer-tool-action-ownership.md: the runner's
outbound IDeveloperToolExecutor invocation, both a newly validated tool action and an accepted
edit replay. It is not ownership of the entire model-action lifecycle.
Round 714 adds fresh model-action admission and callback custody; see
developer-runner-action-admission-ownership.md. The historical 713 results below are unchanged.

## Defect and adopted boundary

The runner serialized/validated its action but passed the same mutable action graph to an
injected executor. An adapter could change its argument and return a plausible observation;
the runner could then associate that result with the earlier canonical journal payload.
Replay observation-hash equality alone also did not reject an adapter changing the action
while returning the accepted observation. The real executor's round-712 custody does not
protect the runner against mutations by other implementations or wrapping adapters.

ExecuteOwnedToolActionAsync now retains a private reference copy and sends a separate deep
copy to the executor. A private baseline is necessary: comparing only the model and dispatch
copies would miss an adapter changing both to the same new values. The original action and
dispatch copy are checked against that private reference before dispatch and after a successful
return. No private reference graph is passed to an injected provider.

Observed drift throws DeveloperSessionStepIntegrityException with the fixed, payload-free
message: Developer runner action changed during tool dispatch. It is outside the existing
model-correctable exception set. Fresh execution cannot complete the prepared round or report
its observation after that check fails; replay cannot use unchanged observation bytes to
conceal changed action input. A tool side effect can already have happened before the return
check. This is not rollback, replay elimination, or exactly-once execution.

The shared snapshot helper retains the round-712 default error unchanged and permits a fixed
runner-specific error. Its edit comparison is now null-safe on both graph sides because the
runner's dispatch copy, unlike the real executor's private copy, is exposed to its provider.
Both list shapes/counts are checked before traversal. All action fields, the base Reason,
ordered edit objects and all ten TextEdit fields retain direct ordinal value comparison.
No JSON serialize/deserialize cloning is used. Equal-value list/object replacements are
accepted; exact UTF-16, including distinct malformed surrogates, is preserved.

Both call sites still follow existing action validation and count admission. The existing
serializer, repeated-action fingerprint, path and count validators, execution counters,
durable operation derivation, recovery validation and observation-hash verification remain
unchanged. The real executor's count-first metadata/preparation budget is unchanged. The new
runner copies reuse string values rather than copying their character data; they are not a
new provider-input or whole-session allocation limit.

Cancellation is checked before copying/dispatch and before post-callback integrity checks.
Recoverable tool errors enter the unchanged outer correction path only after integrity and
cancellation checks succeed. No recoverable category is added or removed. Nonrecoverable
primary exceptions (including cancellation, durable and integrity failures) keep their identity;
the wrapper does not replace them with a drift failure. Existing abort and physical cleanup
handling remains unchanged. Silent cancellation wins over observed drift and correction.

## Frozen new oracle: 170 cases

File: tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.ToolDispatchOwnership.cs.
SHA256: d752165b679f660ebdad5ce1dd240ebfddc3d2f737d7228be6bf2e63b26fe776.
This exact fixture stayed unchanged from pristine RED through all repaired runs.

- 120 field-drift cases: 40 scalar/edit-graph mutations across tool, model and both aliases.
- 3 durable fresh-dispatch denials: the round remains Prepared, with no completion callback.
- 11 detached transport controls, covering every action dispatched to the tool interface.
- 3 equal-graph replacement controls with unchanged accepted action payload/hash.
- 1 malformed-surrogate distinction with identical JSON encoding but different UTF-16.
- 6 recoverable error controls: unchanged IOException/FileNotFoundException/InvalidOperationException
  keep correction semantics; changed action graphs cannot become corrections.
- 4 nonrecoverable primary-identity controls: cancellation, durable, integrity and unexpected.
- 2 silent-cancellation priority controls, including recoverable-error conversion.
- 2 real awaited callback rendezvous; 10-second bounds, no timing sleeps.
- 16 edit-replay drift cases returning otherwise accepted observations; no fresh model call.
- 2 zero/51-null-edit count controls: existing model-correctable rejection precedes copying.

### Development results and corrections

All times below are UTC on 2026-09-16. The final claim is not first-attempt green.

1. Pristine current-HEAD build: 10:16:35.925025-10:17:38.359472, exit 0, no warnings/errors.
   stdout SHA256: e6a713a0cd53a6ede8ef0f0cb6c12fda527ccda32a71037b438669911825e00c.
2. Frozen RED: 10:17:38.359472-10:17:46.461732, 158 failed / 12 passed / 0 skipped.
   stdout SHA256: 995e54627bb04e66ebcdc52121219fe277791a0ea147ac32137352ed7c92c24d.
3. Initial repair built without warnings/errors but ran 166 passed / 4 failed at
   10:20:37.626462-10:20:40.394749. The shared comparison still assumed its right-hand
   list/edit graph could not become null. Production gained symmetric null checks;
   no new-test assertion or test data changed.
   stdout SHA256: 143a86adeddb8375aa678b6d757824854ca789bf33633ac98d627259eff114dd.
4. Repaired build: 10:23:08.678795-10:23:15.576608, no warnings/errors.
   stdout SHA256: ffe58e07451fc3c51e307bcc4dc7b2b9b913cc2a3201f35c7b70f2549d578175.
   Frozen GREEN: 10:23:15.576608-10:23:18.182582, 170 passed / 0 failed / 0 skipped.
   stdout SHA256: e6b472cf02ecd521c930a00e85085ca5b85daf8a324599f968e3124f3d748a7f.
5. Initial related run: 10:24:57.791024-10:25:22.588955, 2726 passed / 60 failed.
   stdout SHA256: 8da9e08ca532972d1920e1e2c77960dd82d475754b0e3811506cf4d62fd141ac.
   The existing 60 portable-root correction cases asserted the corrected input and dispatched
   action were the same object. That assertion conflicts with detached dispatch. In
   DeveloperSessionRunnerTests.cs it is replaced by NotSame plus exact canonical payload
   equality; rejection-payload exclusion is added alongside the original exclusion. All root
   inputs, path-denial messages, correction behavior, action counts, finish and cleanup checks
   remain. No path rule is relaxed, no failure is filtered away, no frozen 705-712 fixture changes.
   Main fixture baseline SHA256: be8e71d3fe1622099a01cdd7712fae6c5abcccf02ed6003887810ff32d9bfb89.
   Updated main fixture SHA256: 6ce9c8b4d7ad11e77e35a8dd61ae8eee3861ffd52fd58d54f05a686a6b09e20b.

Frozen RED/GREEN identical displayed-name SHA256:
e07c6d7ccdb4a6d2626c82b402d6b583537c09d710ff3892e22e25f89bd04f9e.

## Final local verification

Final solution build after the legacy assertion update: 10:32:39.407673-10:32:47.003347 UTC,
exit 0, zero warnings/errors. stdout SHA256:
aa7c216e60864f915c2d5412f337b753e86bd8893e61f3157b777a7a7cdf950b.
The same final-source build supports the following selected runs:

- Unit contracts: 10:32:47.003347-10:33:06.596137 UTC, 2956 passed, zero failed/skipped.
  Includes the same frozen 170 cases, all 2786 related cases, and all updated 60 path-correction
  cases. All frozen 705-712 fixtures remain included and unchanged. Round-712 ActionOwnership
  contributes 93 cases; it is not excluded from this run.
  stdout SHA256: 1939fd13f62d61bf4368d80c3b07dfb62371b510040996b961f0f47074c118e3.
  Displayed-name SHA256: f7636a62443eee674de277f8146cc4c9d6c368943eed2ff434dd1d04bab26d63.
  Related 2786 names match the failed initial related run:
  ac17ba88e575c57555fe24f629dc838e7d1b50d6a7aa33866f61e9fb8413a960.
  Updated 60 case names SHA256:
  b6c42945d76899fe20e5bfdd51453838a902eb8d14bcd03e6715f3d21fd79e8e.
- Local integration-project contracts: 10:33:06.602204-10:33:08.879875 UTC, 11 passed,
  zero failed/skipped: ApprovalGitOperationContractTests7, AgentCommandApprovalSuspensionFactoryTests2,
  DeveloperSessionCheckpointWiringTests2. Checkpoint wiring is composition, NOT live SQL acceptance.
  stdout SHA256: 53a09cc520a34d9a2f6bd932a396c7cef819db8efa846e168866edcfe642ec73.
  Displayed-name SHA256: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.

This is **2967 distinct displayed local passes**, not a full-suite pass or a new sealed
production evidence set. Selected class counts are listed below. DurableCommandExecutorTests
selects ONLY ReceiptStructure_ (214), not the entire class. Other named classes select their
fully qualified class prefix, including all their partial fixtures. No additional negative
name filter is applied to these selected classes.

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
- DeveloperSessionRunnerTests: 487
- DeveloperToolDependencyInjectionTests: 19
- DeveloperToolExecutorTests: 545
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

Nine unchanged static Gates passed at 10:27:05.392262-10:27:15.287423 UTC: text hygiene
(1643 text files), SDK identity, NuGet restore boundary, production-job shell, release shell,
Replay preflight, release pushed-digest production gate, Kubernetes production contract,
Azure verifier runtime. Text stdout SHA256:
5650b819e2f8b76e844d636ef1847c4be1327432d18071c2258feed2c9114b16.
All nine also passed with this documentation at 10:37:52.603513-10:37:54.895597 UTC
(1644 text files; text stdout SHA256:
5c9866604c0859fb69cd45b78ebcdfcefbf7e66e56ea61bea9eb2f5cdd8ee93a).
This final evidence wording receives a text check before staging.

Mandatory cached NuGet direct/transitive vulnerability audit completed at
10:27:15.704183-10:27:19.222140 UTC, exit 0: 23 projects, zero reported vulnerability entries,
23 cached asset hashes unchanged and equal to inherited hashes. stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
NuGetAudit=true, mode=all, level=low, locked restore, trusted sources/signers and warnings-as-errors
remain unchanged. Advisory freshness is **UNATTESTED**, not a fresh-advisory assurance.
Build used --no-restore; test used --no-build --no-restore and the detailed console logger;
audit used --vulnerable --include-transitive --format json --no-restore. Python launchers and
Gates use -B -W error -X utf8, inherited explicit environment and existing caches/scratch.
No raw log or TRX file is created.

## Remaining boundary and operational constraints

This is a per-dispatch, point-in-time integrity boundary, not atomic/thread-safe capture,
provider sandboxing, a callback timeout, a global memory bound, or persistent session poisoning.
Concurrent changes during capture/comparison can race; a mutation restored before observation
is not detected. There is no performance/peak-memory benchmark claim. It does not prove a
provider performed the claimed operation or returned an honest observation.

The runner still retains model-owned actions outside this wrapper: completion/prompt-memory
lease disposal, initial serialization/validation/rejection, finish/abort, conversation actions,
verification/journal/progress callbacks after dispatch, and final result custody require separate
work. Tool-result/observation ownership is also separate. Do not expand the scoped result into
whole-lifecycle journal consistency. Legacy CreatePatchAsync mode is unchanged.

No public action schema, canonical serializer, journal/receipt/lease contract, option limit,
NuGet policy, Gate or workflow changes. Replay tuple remains exactly:
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

Parent 712 was already committed and pushed. One bounded, four-request exact-SHA CI snapshot
at 10:02:12.925644 UTC observed run35082143146 completed/failure: 3 failed jobs, 6 skipped,
zero step entries. Two sampled annotations had billing/payment/spending markers; the exact
account condition is UNATTESTED. No terminal ancestor run is repolled. Publication and CI for
this round's eventual new SHA are subsequent facts, not pre-claimed by this document.

Full-suite TLS and inherited unresolved failures remain unresolved. GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR live production acceptance remains pending. User/CRM, protected untracked3,
AgentJobManager and frozen 705-712 tests remain untouched. No archive scan/cleanup, new log/TRX/
report directory, source backup, checkout or Git metadata deletion is attempted. Existing build,
SDK, package and scratch paths are reused. Archive cleanup trigger remains 10,000,000,000 decimal
bytes; current archive capacity/compliance is UNATTESTED. GitHub-only retention is incomplete.
Inherited denied operations are not retried. The round-700 seal/pointer is unchanged and is not
this HEAD. No external project code or online source is imported in this round.
