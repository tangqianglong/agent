# Patch preparation policy custody

## Local contract

`PatchApplier` captures four raw scalar limits when its primary constructor runs:

- `MaxPatchPreparationBytes`: ordinary patch preparation byte budget.
- `MaxPatchFiles`: ordinary patch file count.
- `MaxPatchSetPreparationBytes`: aggregate patch-set preparation byte budget.
- `MaxPatchSetChanges`: aggregate patch-set change count.

It no longer retains the caller-owned `AgentOptions` reference. Later edits to
that object cannot relax an existing instance's limits, unexpectedly tighten
admission, repair an initially invalid policy, or give instances constructed
from the same object a shared mutable policy. Construct a new instance to adopt
new limits. Concurrent edits during construction are not an atomic snapshot
contract; callers must stabilize configuration during construction.

The existing overloads, defaults, allowed ranges, null-option parameter name,
and use-time validation remain unchanged. Invalid raw limits are captured, not
clamped or rejected early: construction still succeeds, and the affected
preparation operation rejects them at the original validation point.

## Unchanged enforcement

The aggregate and ordinary preparation methods already copied limits into local
variables before awaiting work. Mutation after that per-call snapshot was
already protected and is a control, not a new defect. This change extends policy
ownership to the lifetime of the instance, including between separate calls.

Compatibility patch sets prepare aggregate input and then apply patches in
sequence. Each ordinary preparation now uses the instance's captured limits,
including when the caller mutates configuration while the first patch is
suspended at a real lease await. Previously, a later preparation could observe
a different budget. Source sequencing indicates a partial-write risk if the
first patch completes before the later patch rejects. The RED test observes
the unexpected execution error, not the old implementation's partial-file
contents. This is not a general whole-set transaction or rollback repair;
other compatibility failure paths can still need transaction-level handling.

Unchanged boundaries include:

- Whole-set input freezing, ordinary input copying and their allocation limits.
- UTF-16 preparation charges, byte accounting, file/change counts and ceilings.
- Exact preparation-limit exception types, messages and validation ordering.
- Path, hash, reparse-point and live write-scope checks.
- Lease authority checks, cancellation propagation and ordinary rollback.
- Durable dispatcher identity, handler/schema versions, journaling and receipts.
- Replay tuple:
  `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

No global `AgentOptions` immutability, options-monitor hot reload, concurrent
constructor atomicity, live SQL/KMS custody or external-material rotation is
claimed. No package, workflow, deployment or authorization setting changes.

## Regression coverage

`PatchPreparationPolicyCustodyTests` has 130 frozen cases:

| Cases | Purpose |
| ---: | --- |
| 20 | Ordinary byte/file policy edits, with and without a lease |
| 40 | Aggregate byte/change policy edits, compatibility/durable, inner/outer shapes |
| 24 | Initially invalid limits cannot be repaired through the caller object |
| 6 | Compatibility per-patch limits across an actual suspended lease await |
| 4 | Separate instances constructed from one mutable options object |
| 24 | Unchanged admitted/rejected policies and ordinary rollback controls |
| 6 | Existing per-call snapshots across an actual await |
| 3 | Cancellation before the first mutation in ordinary/compatibility/durable modes |
| 2 | Existing default constructors apply and roll back |
| 1 | Null options retain the `options` parameter name |

Mutations cover relaxation, tightening, zero, negative and above-maximum values;
fixtures use tiny payloads rather than large allocations. Rejections assert
exact errors, no lease calls, no durable dispatch and unchanged project files.
Successful ordinary cases also verify rollback after external policy mutation.

Fixtures use GUID-owned directories under the existing runtime scratch path,
an ownership marker and a synthetic canary. Cleanup validates canonical direct
ownership, ancestors and every entry for reparse points before fixture-only
recursive removal. They do not touch repository/user/CRM files or execute real
Git, SQL or remote commands. The durable recorder writes tiny synthetic files
and checks dispatcher constants; it is not a live durable SQL journal test.
Barrier coordination uses task completion sources, not sleeps.

## Evidence and acceptance limits

On the unchanged parent, executable RED selected all 130 cases: 94 failed and
36 controls passed. GREEN must use the identical frozen test bytes. The round's
raw TRX, exact identity/project comparisons, Release build, format, unchanged
static Gates and cached direct/transitive NuGet audit are recorded separately
in the round681 evidence directory; this document is not itself a Gate result.
Advisory feed freshness is not independently attested by the cached audit.

Validation of this scoped repair does not erase earlier failed, skipped,
excluded or unadopted tests. Historical full-suite failures and live production
acceptance remain unresolved. Repository-only validation, even with a verified
branch push, is not hosted CI execution or real production acceptance.

After the scoped evidence passes, its conclusion is only:
`repository/local contract passed; live production acceptance pending`.
The overall goal remains:
`repository/local contract NOT passed; live production acceptance pending`.
