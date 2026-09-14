# Workspace configuration custody

## Effective policy belongs to a manager instance

`WorkspaceManager` captures its canonical base root and four restricted-copy limits
when its terminal constructor runs:

- `WorkspaceRoot` is resolved with the existing rooted/relative rule.
- `MaxWorkspaceFiles` bounds copied files.
- `MaxWorkspaceTreeEntries` bounds enumerated entries, including ignored entries.
- `MaxWorkspaceFileBytes` bounds one copied file.
- `MaxWorkspaceBytes` bounds completed and in-flight aggregate copy bytes.

These values are private readonly scalar fields, not a retained mutable
`AgentOptions` reference. Relative roots retain the existing resolution beneath
`Path.GetTempPath()` and `CodingAgent`, followed by canonical normalization.
The effective root is resolved once, not merely copied as an unresolved string.
Construction does not create directories or claim that a path remains safe forever.
Malformed roots that cannot be normalized now fail at construction, before work.

Every existing use-time directory creation, existence check, `SafePathGuard`
validation and direct-run-child check is retained. Capturing a path is not a
replacement for filesystem validation. Existing source containment, reparse-point
rejection, bounded enumeration, copy streaming, cancellation, diagnostics and
cleanup implementations are unchanged.

## Why the boundary matters

Previously, each operation read the shared mutable options again. Mutations could
relax an originally strict resource limit, reject an already admitted copy, or
change the root between creation, durable recovery and cleanup. In particular,
changing the configured root could authorize legacy cleanup outside the root with
which that manager had originally been constructed.

A real filesystem regression demonstrates the latter using only a test-owned
source directory and forged handle. The unmodified implementation deletes that
synthetic directory rather than rejecting the handle. The repaired instance
retains its original authorization root and rejects the forged cleanup target.
This is a configuration-custody guarantee, not an isolation boundary against
arbitrary malicious code already executing in the host process.

Configuration changes require a new appropriately scoped manager instance.
An existing instance intentionally does not hot-reload these five values.
Operators must preserve access to the original root and the correctly configured
manager for outstanding durable recovery and cleanup. A new manager with a
conflicting root does not gain permission to rewrite a durable definition.

## Executable regression

`WorkspaceManagerConfigurationCustodyTests` has 103 frozen cases:

- 64 resource-policy mutations: four limits, relaxation/tightening/zero/negative,
  legacy/durable paths, before admission or across an actual suspended repository
  probe await before restricted-copy materialization.
- 12 creation-root mutations: alternate test-owned root, null or malformed root;
  legacy/durable paths, before admission or across that same await.
- Six post-creation cleanup-root mutations and three durable takeovers checking
  stable root, marker bytes, workspace identity, generation and retained content.
- Two independent-instance snapshots, one forged-cleanup authorization regression
  and one construction-time malformed-root regression.
- 14 unchanged controls: all strict limits, exact resource limits with relative
  roots, outside-root rejection, cancellation and null options.

Frozen executable RED: 89 failed, 14 passed. The identical frozen test bytes pass
all 103 cases after the production repair. Limit rejection checks exact errors;
legacy failure removes only its partial run directory; durable incomplete creation
retains the directory, marks `ManualRecovery` with `workspace-creation-incomplete`
and never publishes a marker. Successful durable cleanup reaches `Cleaned`.

The probe uses the existing `IGitTool` interface and returns false after a test
barrier. It performs no real Git operation and rejects other interface calls.
The checkpoint store is `LocalWorkspaceCheckpointStore`, not a SQL substitute
claimed as live acceptance. Sources contain only two four-byte synthetic files.
Each fixture has a unique ownership marker in existing runtime scratch; cleanup
preflights the exact canonical owned root and all entries for reparse points
before deleting that fixture. No repository, user files or archive directories
are copied or cleaned. Tests do not mutate current directory or environment.

An initial evidence-authoring assertion aborted before the production write;
the following batch nevertheless ran an unpatched GREEN-labelled attempt, which
repeated the same 89 failures. Its raw outputs are retained and not accepted as
GREEN. The accepted run is explicitly named `GREEN-FINAL-UNIT`; no test bytes
were revised and no .NET compile failure occurred.

## Limits and acceptance

The caller must provide stable options during construction; capture is not an
atomic multi-property transaction against simultaneous mutation during that
constructor. This repair does not validate every `AgentOptions` relationship,
freeze other consumers, close filesystem TOCTOU races, change Git recovery,
change durable marker/checkpoint schema, alter Replay, or claim live SQL/cloud
acceptance. Repository source and executable regressions are the evidence;
official documentation retrieval returned no usable content in this round, so
no newly verified external implementation or copied external code is claimed.

The round retains all inherited selected outcomes and exclusions, unchanged
static Gates and the exact cached direct/transitive NuGet vulnerability audit.
Advisory-feed freshness remains UNATTESTED; cached absence of findings is not a
fresh-feed or complete supply-chain attestation.

Validated scope only: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
