# Remote BuildKit resource inventory and command budgets

The release helper `tools/ci/remote_buildkit_boundary.py` must not confuse a
failed resource lookup with proof that a privileged daemon or builder is gone.
Docker exit code 1 alone is not an absence protocol: connection, permission and
context failures can prevent observation. Start and all four cleanup membership
checks now require complete, successful inventories.

## Membership contract

- Containers: `docker container ls --all --no-trunc --format '{{json .Names}}'`.
  Stopped containers remain visible. Each line is one JSON string containing the
  primary name and optional comma-separated `parent/link` aliases. Require exactly
  one primary name per record; compare exact full names, never alias suffixes or
  substrings. A successful empty inventory proves current absence.
- Builders: `docker buildx ls --no-trunc --format json`. The pinned Buildx v0.36.1
  JSON formatter emits builder records only, unlike name templates that also emit
  nodes. Read the exact `Name` and require boolean `Current`; do not append/remove
  table current markers. Node names cannot establish builder membership. A listed
  builder remains present when it has an `Err` or an unreachable node. Require a
  nonempty builder inventory because Docker contexts include a default builder.
- Parse the entire newline-framed inventory before deciding membership. Reject
  every nonzero status, malformed/truncated JSON or framing, duplicate keys at any
  depth, non-JSON numeric constants, invalid identity types and duplicate names.
  An early matching record does not authorize ignoring a malformed trailing one.
- Inventory errors are unknown state and exit failure, not success or permission
  to start a privileged daemon. Error messages do not echo Docker stderr or JSON.
  Genuine successful absence remains usable: start may create its new daemon and
  cleanup may confirm already-removed resources without pretending failure is absence.

## Execution contract

Every helper command uses the existing shared bounded subprocess collector:
300 seconds per invocation for launch, process exit and both pipe EOFs, plus its
separate five-second owned-child cleanup allowance. Retain at most 4 MiB on each
of stdout/stderr. Exact-limit results succeed; an extra byte, pipe failure,
deadline failure or invalid UTF-8 rejects the result, including `check=False`.
Default nonzero command failures are redacted; diagnostic capture can preserve a
complete bounded nonzero result without treating it as acceptance.

These are fail-closed release-tool budgets, not a promise that all deployments
fit. There is no `--tail` or silent truncation: final log capture must fit the
budget or fail. Large log history can therefore require operator investigation.
No shell, inherited stdin or unrestricted `subprocess.run` capture is introduced.
The main, CSI and Azure static release Gates check this helper's delegation and
the shared collector's stdin/shell, byte-limit, monotonic and cleanup contracts. Mutation
tests reject removal of those requirements. Existing daemon image/digest,
privilege/network/restart requirements and Linux descriptor-based evidence custody
are unchanged.

## Cleanup fault isolation

Remote Buildx metadata and the explicit privileged BuildKit daemon have independent
lifetimes. The remote driver's removal method does not stop that daemon. A builder
lookup/removal failure must therefore not prevent the separately observed container
from being removed, or prevent either final absence inventory from being checked.

Cleanup validates both names before any command, then independently attempts builder
cleanup, container cleanup, builder absence verification and container absence
verification. Expected boundary, OS and subprocess errors are retained as fixed,
redacted stage labels. Unknown initial inventory never authorizes deletion of that
resource. A survivor is also recorded. After all four stages, any recorded failure
still causes nonzero exit, even if a removal failed after taking effect and later
inventory proves absence. This is best-effort teardown with a **fail-closed result**,
not permission to continue publishing after an operational error.

There are no automatic deletion retries or new shell/force options. Existing per-
command budgets remain in force; the sequence can use four inventory and two removal
budgets, not one shared 300-second total. Process termination, cancellation and
programming errors can still interrupt the sequence; this is not guaranteed cleanup
after SIGKILL or runner loss. Point-in-time name/ownership limitations below remain.

Deterministic collector-boundary simulations exercise all 63 nonempty combinations
of six command failure points, malformed inventories, OS/subprocess/budget errors,
independent final checks, already-absent resources, survivors, redaction and removal
with an uncertain result. Three release Gates retain their existing checks and add
cleanup-isolation mutation controls. These simulations do not replace real Docker
failure injection or live release-runner acceptance.

## Limits and acceptance

The Docker executable, daemon, local context and builder store remain trusted.
Successful enumeration is a point-in-time observation, not an atomic lock against
external concurrent creation/replacement, ownership proof, or a process-tree
sandbox. Budgets bound parent-retained output, not Docker's internal memory or all
operation time; multi-command cleanup has multiple invocation budgets. Buildx may
probe node health while listing. Its store enumeration propagates non-not-found
store errors; its own stale missing-entry housekeeping remains upstream behavior.

Deterministic tests exercise simulated Docker inventories and real Python child
processes for byte limits, UTF-8, nonzero status and timeout. They do **not** prove
Linux Docker/Buildx/GHCR operation. This change needs actual pinned-Buildx release
runner validation, including socket/permission failures and stopped-daemon cleanup.
NuGet direct/transitive audit settings, the 23 lockfiles and Replay tuple are not
changed. Broader repository failures and live acceptance are still open:
**repository/local contract NOT passed; live production acceptance pending**.

## Reviewed primary sources

The CLI grammar was checked against these upstream source versions, not inferred
from human-formatted output. The Docker CLI source version is a compatibility
reference, not an added runtime pin or a claim about the installed runner CLI.

- Buildx v0.36.1 `commands/ls.go`: JSON rendering skips node rows and adds `Current`.
  https://github.com/docker/buildx/blob/v0.36.1/commands/ls.go
- Buildx v0.36.1 `builder/builder.go`: builder JSON `Name`; enumeration of store
  instances and contexts with store-instance name precedence.
  https://github.com/docker/buildx/blob/v0.36.1/builder/builder.go
- Buildx v0.36.1 `store/store.go`: non-not-found enumeration errors propagate.
  https://github.com/docker/buildx/blob/v0.36.1/store/store.go
- Docker CLI v29.3.1 formatter: untruncated primary/alias names and JSON record LF.
  https://github.com/docker/cli/blob/v29.3.1/cli/command/formatter/container.go
  https://github.com/docker/cli/blob/v29.3.1/cli/command/formatter/formatter.go
- Buildx v0.36.1 remote driver: removal is a no-op for the separately managed daemon.
  https://github.com/docker/buildx/blob/v0.36.1/driver/remote/driver.go
- Buildx v0.36.1 builder removal: client-store and driver operations can fail.
  https://github.com/docker/buildx/blob/v0.36.1/commands/rm.go
