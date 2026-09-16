# Developer tool action invocation ownership

Round 712, 2026-09-16. Baseline HEAD: c3a67fdfe9e63922046599ee9b826434ab7c62c6.

Scope: **repository/local contract passed; live production acceptance pending**.
Overall goal: **repository/local contract NOT passed; live production acceptance pending**.
This is a bounded executor-boundary repair, not production acceptance or a full-suite seal.

## Defect and adopted boundary

ExecuteAsync retained a caller-owned DeveloperAction. ApplyTextEdits charged its metadata
before awaiting workspace fingerprinting, then regrouped that same mutable list. A callback
could replace paths, edits, operations or replacement text after admission. PreparedFileEdits
also retained the caller's TextEdit objects, allowing a mutation callback to rewrite patch
reasons after preparing and dispatching the actual bytes. Search retained mutable limits;
command and receipt callbacks could return successfully despite action metadata drift.

DeveloperToolActionSnapshot now owns an invocation-local copy. It explicitly copies all 15
registered action subtypes, the base Reason, and all ten TextEdit fields in list order. Strings
are retained as immutable values; list and edit objects are detached. No JSON round-trip is
used, so exact in-memory UTF-16 values, including unpaired surrogates, are preserved. Equality
is ordinal/value-based, not reference identity. Equal-content list/object replacement is
accepted; changed cardinality, null lists/items, reordering and changed fields are rejected.
The executor still does not implement team-message dispatch; cloning does not enable it.

Entry order remains cancellation, existing durable lease/operation checks, completed-session
re-entry denial, and existing session path/content/resource/custody checks. For edits, empty
batch rejection and the existing count-first preparation ledger run BEFORE cloning. The
same admitted ledger is passed into preparation: no doubled charging, raised limit or new
unbounded pre-admission clone. Checks of changed lists compare count before traversing them.
No public action/session schema, validator, serializer, journal, receipt or lease protocol is
changed. Replay tuple remains exactly:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

All dispatch uses the private copy. Source equality is checked on entry, at bounded read
boundaries, after successful source fingerprint callbacks, after preparation reads, before
file dispatch, after successful file mutation/read callbacks, and after post-edit fingerprints.
Restore/Build/Test callbacks and their post-command fingerprints are checked before subsequent
commands or accepted results. A final successful-return check is outside optional signing
fallback. Observed drift throws the existing DeveloperSessionStepIntegrityException with a
fixed non-payload message. The runner does not classify it as model-correctable input.

Checks do not run in a finally over a throwing collaborator: the original IO, cancellation or
durable failure keeps its identity. Silent cancellation has priority over action drift.
Existing session authorization/content/custody checks retain their order. Optional signing
InvalidOperationException/cryptographic/provider-unavailable fallback is unchanged; IOException
is NOT an optional fallback. A successful fallback result still cannot hide observed drift.

No rollback is claimed. Mutation-callback drift can be observed after the first file has been
written, but prevents recording a forged patch reason and prevents the next file dispatch.
Post-edit-fingerprint drift can leave the first canonical change recorded, but cannot advance
the snapshot or dispatch the second file. Ordinary second-file validation conflicts still
retain the first successful edit and its updated workspace snapshot, as before.

## Regression oracle and honest correction history

Final fixture: F:\kakou\tests\CodingAgent.UnitTests\DeveloperToolExecutorTests.ActionOwnership.cs.
Frozen final SHA256: 35296d85780b70d8b4178074561aea0d409c63585a06f07acc8a1ac17d97d054.
The final same 93 displayed cases run against pristine baseline production and the repair:

- 48 edit drift cases: 16 root/list/edit changes at pre-fingerprint, mutation and
  post-fingerprint boundaries; each asserts dispatch count, disk content and snapshot/change state.
- Three equal-content replacement controls, retaining original list/edit references and exact
  Unicode/CRLF reasons; one malformed-surrogate distinction regression.
- 12 command/fingerprint/signing boundaries, including stopping Build after Restore drift.
- Three optional-signing-fallback drift denials and three signer IOException identity controls.
- Nine throwing-callback IO/cancellation/durable identity controls; four silent-cancellation cases.
- Two real awaited fingerprint rendezvous cases, bounded by 10-second waits, without sleeps.
- Four inherited count/preparation admission cases (including 51 null edits); three entry-priority
  cases; one ordinary second-file-conflict/snapshot control.

Corrections are not hidden or represented as a first-attempt green run:

1. Initial test-only build passed; preliminary 90-case RED was 66 failed/24 passed. One session
   fixture used an empty FilePatch.FilePath, so the pre-existing path guard correctly threw
   UnauthorizedAccessException before change-view integrity. Only its fixture path was set to
   src/Update.cs; expected integrity assertions stayed unchanged. Pristine recheck: 65 failed/25
   passed. Initial fixture SHA256: 13fdd51a84cf31ae7ee771a1d92380071b3a6f49c9f3c938c5a46621b85cc541.
   Superseding 90-case SHA256: b6e69c969e10c262fd517bcf96ede3e427830fd636d234b0d0c5975fce8d02fc.
2. An in-memory patch builder first used the wrong static-method end marker, before writing
   production. Resuming it retained stale lexical text; the first production build consequently
   reported six missing-overload errors (09:07:54.225497-09:07:58.728474 UTC, stdout SHA256
   3b0639e99059142dd5d9a77d138ace81d99bedd0259bccfcefa2ec9e7e1606dc). Callee signatures/guards were
   reapplied to shared in-memory state. No assertion, validator or error policy was relaxed.
3. The intermediate build passed, but 90-case execution was 87 passed/3 failed (stdout SHA256
   d7fb7ff863b51fbc29df428a07bb76e02bf4d4ff24e2490c86faae479f2277bf). These three optional-signing
   fixtures incorrectly threw IOException. Existing production intentionally propagates that
   error rather than falling back. The fixture now throws the existing fallback class
   InvalidOperationException, retaining its same drift assertions; three explicit IOException
   identity controls were added. The production fallback set was NOT changed to fit a test.
4. For a fresh final RED, the executor was restored to exact baseline HEAD and only this round's
   newly created helper was removed, then recreated from memory. No user/archive file or older
   production baseline was used. All final 93 tests are unchanged from this final RED to GREEN.

## Final local evidence

All times below are UTC on 2026-09-16. Output is captured in memory, not new raw-log/TRX/archive
folders. Existing SDK/build/cache/scratch locations are reused.

| Gate | Time interval | Result | stdout SHA256 |
| --- | --- | --- | --- |
| Final pristine Release build, no restore | 09:35:46.293389-09:36:05.345223 | 0 warnings/errors | 89ce98e9ba2f64b88b445d5b5e2017ceb80ce1457d9d40df371d37fe6583d29f |
| Final RED | 09:36:05.345223-09:36:09.264667 | 65 failed, 28 passed, 0 skipped | 140fce6b62a1a4e7def032d022a46ee49925a56c9ffef6da48afc7e83d896793 |
| Repaired Release build, no restore | 09:39:37.389171-09:39:50.047557 | 0 warnings/errors | f1cc66a071976db305ae47fbf5431a7b54e8c6ff016329853316e448cb79203d |
| Final GREEN | 09:39:50.047557-09:39:53.567765 | 93 passed, 0 failed/skipped | 5f28b5ebeef3a00e00efa8dfd4fd9db5efa8b9aaa7cb22a8dbf13e436fca34f6 |
| Related units, excluding new ActionOwnership cases | 09:44:58.169962-09:45:12.992315 | 2693 passed, 0 failed/skipped | cd667c89330cae34e769432d70bb27e000569e799fc303cbbf667b31b3a6a065 |
| Integration-project local contracts | 09:45:13.000667-09:45:17.779610 | 11 passed, 0 failed/skipped | ba654bce04f02e8750af626c9f612b4b9fdeb8644b15dfee840051f0d245ade7 |

Final RED/GREEN identical sorted displayed-name SHA256:
fe09af2f794edcd927fe346e60dcb872a63336be6a948f732758986d4b789ada.
Related units name SHA256: e046fb6841c24e75e0baacdb78e881a59134ea2f9f8d151ace6f958f98a17e3a.
Integration name SHA256: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.
There are **2797 distinct displayed post-repair passes**, NOT a full suite/seal/live acceptance.
Related units include unchanged frozen 705/706/707/708/709/710/711 groups:
46/98/62/82/117/146/157 cases. DeveloperToolExecutorTests452 and DeveloperSessionRunnerTests317
exclude the new 93 cases. DeveloperActionPayloadSerializationTests47 and
DeveloperActionPathAdmissionTests182 are included. DurableCommandExecutorTests214 means ONLY
its ReceiptStructure_ selection, not the complete class. The remaining per-class counts are
listed below to make selection scope explicit:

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
- DeveloperSessionRunnerTests: 317
- DeveloperToolDependencyInjectionTests: 19
- DeveloperToolExecutorTests: 452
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

The 11 local integration-project contracts are ApprovalGitOperationContractTests7,
AgentCommandApprovalSuspensionFactoryTests2, DeveloperSessionCheckpointWiringTests2.
The last group is composition testing, NOT a live SQL deployment acceptance.

Nine unchanged static Gates passed at 09:45:31.627125-09:45:33.929227 UTC: text hygiene
(1641 files), SDK identity, NuGet restore boundary, production-job shell, release shell,
Replay preflight, release pushed-digest gate, Kubernetes production contract and Azure verifier
runtime. Source-inclusive text stdout SHA256:
d785a32d61d13b53929cc198f0d75afc459f1d5f01306791630cf29906dbef8b.
All nine also passed with this documentation at 09:50:46.342594-09:50:48.650101 UTC
(1642 text files; text stdout SHA256:
ca1204e48ff034de32707e64a4557c85923fa91a90633ef0d7cdaf92fc2f8a9c).
No Gate/workflow is edited. This final evidence wording receives a text check before staging.

Mandatory NuGet --vulnerable --include-transitive --format json --no-restore completed at
09:45:33.933061-09:45:37.142885 UTC, exit 0: 23 projects, zero reported vulnerability entries,
23 cached asset hashes unchanged and matching inherited values. stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
NuGetAudit=true, mode=all, level=low and TreatWarningsAsErrors=true remain unchanged.
Advisory freshness is **UNATTESTED**; cached results are not a fresh-advisory attestation.

## Limits and next work

The coherent boundary here is the real executor's single invocation, not the whole model
lifecycle. DeveloperAgent still retains model actions before execution and after callbacks:
model-client retention, prompt-memory disposal, validation/rejection, progress, finish/abort,
conversation actions and accepted/replayed journal payload consistency need separate ownership
work. This boundary is deliberately not claimed fixed by an executor copy. Preserve serializer
wire bytes, initial count/resource rejection semantics and Replay identities in that follow-up.
No change was made to DeveloperAgent or the public action schema in this round.

This is not thread-safe or atomic. Concurrent mutation during capture/comparison may race;
mutation restored before observation is not detected. Owned values stop later callback aliases
from rewriting already captured execution data, but do not sandbox reflection, dishonest injected
providers or filesystem tampering. Checks are point-in-time, not locks, cancellation guarantees,
producer timeouts, pre-allocation/global limits or peak-memory bounds. Copy/comparison cost has
not been benchmarked. Integrity loss is per invocation, not a new persistent session poison.
No external project code or online source is imported; evidence is repository/local behavior.

Parent 711 is already pushed; its exact-SHA CI run35073495443 is terminal failure with three
failed jobs, six skipped and zero step entries. Two sampled annotations had billing markers;
exact account condition is UNATTESTED. No terminal parent CI run is repolled. This round's
commit/push/new-SHA CI are subsequent evidence, not pre-claimed by this pre-commit document.

Full-suite TLS and historical unresolved failures remain unresolved. GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR live acceptance remains pending. User/CRM, protected untracked files,
AgentJobManager and frozen 705-711 fixtures remain unchanged. Round-700 seal/pointer is unchanged
and is not current HEAD. No archive scan/cleanup, backup tree, extra checkout or Git metadata
deletion is attempted. The cleanup trigger is still 10,000,000,000 decimal bytes; archive
compliance and GitHub-only retention are unestablished. Inherited denials are not retried.

## Successor boundary: runner tool dispatch

The next round, documented in developer-runner-tool-dispatch-ownership.md, adds a private
reference plus a separate provider dispatch copy for validated fresh tools and accepted edit
replay in DeveloperAgent. It checks model and provider aliases before journal continuation,
preserves cancellation/nonrecoverable exception priority, and denies changed-input replay even
when observation bytes match. This does not close prompt-memory disposal, validation/rejection,
finish/abort, conversation, later verification/journal/progress callbacks or observation custody.
The round-712 frozen 93-case oracle and real-executor default integrity message remain unchanged.
