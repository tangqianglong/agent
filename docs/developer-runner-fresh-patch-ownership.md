# Developer runner fresh-patch return ownership

## Status and scope

Round 715, 2026-09-16. Baseline: 1b1a78589ff6f7cc7bedaf4e183ed5a58fd2f389.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.

Successor to developer-runner-action-admission-ownership.md (714). This is one local
result-custody repair, not a full-suite seal, producer-validation redesign or live acceptance.

## Defect and adopted boundary

The runner awaited tool CreatePatchAsync, evaluated its return value, then awaited
CloseAsync in finally before the caller received that value. The return graph was still
owned by the tool provider. Cleanup could change any root field, list entry or FilePatch,
or retain a mutable alias to the caller's result after the method completed. The accepted
Finish action guard from 714 did not cover this distinct CodePatch object.

Both tool-produced result paths now capture an owned return graph before cleanup:

- A fresh Finish in a local or journal-managed session.
- An already accepted Finish restored from the durable step journal that still needs a
  tool-produced completion patch. This is distinct from an existing RecoveredPatch result.

The runner reuses the unchanged OrchestrationArtifactSnapshot.CapturePatch and SamePatch
helpers. It owns the root, ordered Changes, each FilePatch and SuggestedCommands. Immutable
strings are shared exactly, including line endings, whitespace, combining characters and
unpaired UTF-16 surrogates. No serialization roundtrip, normalization, field repair or
new identity authority is introduced. Equal-content graph replacement is accepted.

The owned result remains private until finally has finished. After successful cleanup,
existing cancellation and accepted-action/recovered-result checks run first; the provider's
patch is then compared with the private return graph. Observed drift throws the existing
terminal DeveloperSessionCompletionArtifactIntegrityException with fixed payload-free text:

Developer runner completion patch changed during physical cleanup.

A null tool result now fails before cleanup with the same exception category and fixed text:

Developer tool executor returned a null completion patch.

No model correction, abort checkpoint or additional journal write is introduced for these
integrity failures. Failed CreatePatchAsync/CloseAsync callbacks preserve the original
exception identity. A primary execution failure plus cleanup failure keeps the existing
ordered AggregateException. Silent cancellation wins over result drift or null admission.
714's accepted-Finish action check retains precedence when both action and result drift.

### Explicit limits and validation compatibility

This layer owns values; it is not a new semantic patch validator. Non-null fresh patches
retain the existing tool/checkpoint/orchestrator validation boundaries and size/count policy.
It does not apply the persisted completion protocol to every non-durable provider result,
invent an author/work-item identity, or silently repair malformed fields. A regression
control verifies exact malformed metadata survives copying and is still rejected by the
unchanged completion-artifact protocol. This is not a claim that the runner independently
rejects all initially malformed non-null fresh patches.

Capture adds one root, two list copies and one FilePatch per entry, sharing string storage.
It has no new pre-allocation graph-count cap, producer timeout or global memory budget.
Existing gates/budget selections pass, but this is not a performance or maximum-memory claim.
Concurrent mutation while synchronously copying/comparing is not atomic; transient mutation
restored before comparison can go unobserved. No perpetual post-return provider monitor is
added: detached graphs prevent later provider/caller writes from aliasing each other.

Effects or checkpoints may already be committed before a cleanup drift is detected. The
runner refuses a successful result; it does not roll back the workspace, reclassify a completed
checkpoint, or promise exactly-once execution. Completed RecoveredPatch custody from 711 and
the legacy tools-null CreatePatchAsync path are unchanged. Resumed-Finish action custody and
observation/receipt ownership remain separate gaps.

## Tests and honest RED/GREEN evidence

New frozen fixture: tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.FreshPatchOwnership.cs.
SHA256: 4a18cc5bf0c1f3b1d346fdb4585c7b335e983e6c682f8af1685537eeddd52985.
128 cases, unchanged from the final pristine RED through GREEN and selected regressions:

- 66 cleanup substitutions: 22 root/list/file mutations across local, durable fresh and
  accepted-Finish replay paths, including nulls, reorder and replacement.
- 6 detached-success/equal-graph controls, including post-return writes in both directions.
- 6 real awaited-cleanup rendezvous (3 mutation, 3 unchanged), each bounded to 10 seconds,
  with no sleep-based synchronization.
- 6 exact UTF-16/JSON-collision cases, 6 silent-cancellation priority cases.
- 24 throwing-callback primary-identity cases (IO, InvalidOperation, durable and cancellation).
- 3 null-result repair denials, 3 null-primary/cleanup aggregates, 3 producer/cleanup aggregates.
- 2 accepted-Finish action-priority controls, 3 non-repair/unchanged-validator controls.

The first replay fixture incorrectly rewrote V5 prompts to V4 while retaining V5 receipts;
it also reopened an empty RecordingTools change dictionary rather than the already edited
workspace. Initial RED was 24 passed/104 failed. Removing the version rewrite alone still
produced 24 passed/104 failed because the fake workspace remained empty. Both fixture issues
were corrected before any production change: preserve default V5 and rehydrate exact seed
changes on fake takeover. No case or outcome assertion was removed, and no production
validator/receipt/recovery contract was weakened. The seed persists the accepted Finish,
then its producer throws; replay uses zero model calls and does not rewrite the completion.
This is a local fake-workspace test, not a live SQL or physical-crash acceptance test.

Final timestamps below are UTC on 2026-09-16:

| Run | UTC interval | Result | Stdout SHA256 |
| --- | --- | --- | --- |
| Pristine baseline build | 11:59:37.506467-11:59:41.368178 | 0 warnings/errors | e4940083c5c1e24c1f401a3f66394687a822e5937f21a9fdcb60316fe1ff4df2 |
| Frozen pristine RED | 11:59:41.368178-11:59:44.092901 | 35 passed / 93 failed | 5898f07ef5f75bd683c3a7dca0c75bb3b8f41b9f90303dfe0ca12fec5402ad9c |
| Repaired solution build | 12:01:53.523382-12:02:00.292154 | 0 warnings/errors | 0c11f8340a48b13e4111abad93e5571f4cea3cd98aeda9167367f349a1c5d4cf |
| Frozen GREEN | 12:02:00.292154-12:02:03.202053 | 128 passed | 7e34392acb03f6a8e2c26e76895bbd143065f640fe2a909e978ebc5d2206eab3 |
| Selected unit regression | 12:03:08.533080-12:03:23.049290 | 3303 passed | 006b943f7801e6d6b15887f766c8c8922ae4aa4638e95da4dbaf2fb480f134fe |
| Local integration | 12:03:23.049290-12:03:27.965662 | 11 passed | c935924f8b68594682b733a05f97c7108f2318693a260aa537eebdca8153f778 |

GREEN/regression selections have zero failed/skipped cases. Final adopted count is
**3303 unit + 11 integration = 3314 distinct displayed passes**. The standalone 128 are
already included in 3303; do not count them again. Displayed-name SHA256 values:

- Frozen RED/GREEN 128: e214d0fa5ce62f5a2e4b8f8c18e61fb7fb683f963043a52455f381615f370f66.
- Selected unit 3303: dd172df078ad0d44cad380bb81499d0a1d05de3244e3d606037fca9beb8d5619.
- Local integration 11: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2.

The unit filter retains all 43 class selections from 714 (including only
DurableCommandExecutorTests.ReceiptStructure_, not that entire class), adds the 52-case
AgentPromptPolicySnapshotTests class, and includes this fixture through the existing runner
selection. Runner now has 764 cases; executor 545 and orchestrator 395 remain unchanged.
Integration retains ApprovalGitOperationContractTests (7), AgentCommandApprovalSuspensionFactoryTests
(2), and DeveloperSessionCheckpointWiringTests (2). Host composition is not live SQL.

## Gates and supply-chain audit

Nine unchanged Gates passed at 12:04:08.838198-12:04:11.049302 UTC: text hygiene (1647 files,
before this document), SDK identity, NuGet restore boundary, production-job shell, release
shell, Replay preflight, release production gate, Kubernetes production, Azure verifier runtime.
All nine also passed after documentation at 12:06:18.145648-12:06:20.369182 UTC. Text hygiene
covered 1648 files; stdout SHA256 f6d620512f015e6782b7f96a6bd7c8097556cfa9c7fbf11c3b6d3aedfa86dd05.

Mandatory NuGet direct/transitive cached-assets audit passed at 12:04:11.052752-12:04:14.058957
UTC: 23 projects, zero reported vulnerability entries, all 23 asset hashes unchanged and matching
inherited values. Stdout SHA256: 031c0bcc5c55ca748e87c9b1efbb6f42577e09570eabe7b581f0d3aace3ead7e.
**Advisory freshness is UNATTESTED**; cached results do not certify a current vulnerability feed.
NuGetAudit=true, mode all, level low, and warnings-as-errors are unchanged. Existing SDK,
artifacts, package cache, CLI home and temporary paths were reused. No restore or new raw-log,
TRX, archive, source backup or tool-root directory was created for this round.

Build: CodingAgent.slnx -c Release --no-restore -v minimal. Test: --no-build --no-restore with
explicit filters and console detailed logging. Audit: list CodingAgent.slnx package
--vulnerable --include-transitive --format json --no-restore.

No shared snapshot helper, validator, public schema, checkpoint/journal contract, receipt format,
workflow, dependency, action budget or Replay tuple changes. Replay remains:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

## Remaining work and operational constraints

Next inspect provider-owned DeveloperObservation/CommandResult/receipt graphs across recording
and progress callbacks before considering whole-lifecycle journal consistency closed. This
round does not guard resumed-Finish action graphs, legacy tool-less output, global mutable
options, live KMS/material rotation or the inherited full-suite TLS/unadopted failures.
Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remains pending.

The parent SHA's terminal GitHub run 35091546081 was not repolled. Any new-SHA publication/CI
outcome must be independently reported; local passes cannot stand in for remote execution.
User/CRM files, protected untracked3, AgentJobManager and frozen 705-714 fixtures are untouched.
No archive scan/cleanup or Gitmetadata deletion was retried. The user cleanup threshold remains
10,000,000,000 decimal bytes; archive size/compliance is currently unattested after earlier
denials. The working checkout remains; GitHub-only retention is not claimed complete.
No extra agent, worktree, source backup, tool root or scheduled task was created.

## Successor boundary

Round 716 adds fresh observation/command/receipt custody during recording; see
developer-runner-observation-ownership.md. It does not expand this patch-return
acceptance into a full lifecycle or live production claim.
