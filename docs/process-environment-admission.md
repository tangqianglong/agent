# Explicit process environment admission

## Boundary and repair

`ProcessEnvironmentPolicy.Apply` now captures and validates one enumeration of the
explicit environment map before clearing or changing `ProcessStartInfo.Environment`.
It rejects null/empty names, names containing `=` or NUL, and non-null values
containing NUL. Rejection is a fixed `ArgumentException` naming
`environmentVariables`; supplied names/values are not echoed, normalized or escaped.

The captured entries, not a second read of the caller's map, are then applied.
Late invalid input or an enumeration failure therefore cannot partially clear or
update the destination. A source enumerating the destination itself is captured
before clearing. This is admission atomicity, not a rollback guarantee for an
allocation failure or arbitrary concurrent mutation during the apply phase.

Existing ProcessRunner and Host dispatch use this shared policy before native
process launch; the Git worktree guard start-info factory uses the same boundary.
No new backend wiring, public API or executable-identity seam was added.

## Reproduced native behavior

The identical 40-case test source was frozen on pristine parent production.
RED was 33 Failed / 7 Passed: 18 invalid-map/atomicity cases, 2 failing-enumeration
cases, 1 source-alias case, 8 native entry cases and 4 Git guard factory cases
exposed the missing boundary. Seven valid/null-input controls passed.

On this Windows environment, four real Runner/Host cases with NUL in a value
created an extra `AGENT_ENV_CANARY_INJECTED=appeared` child variable that was not a
separate entry in the managed map. Two equals-sign name cases became a different
native name/value pairing. These six children returned Succeeded/exit0. Two NUL
name cases instead returned the existing process OS error (native=87), not a
policy `ArgumentException`; no successful launch is claimed for those two.
Children printed only fixed fixture environment values and exited. No file
canaries or process-wide environment modifications were used.

## Confirmed local GREEN

All 40 same-frozen cases pass after the repair. All eight malformed Runner/Host
inputs now throw the fixed policy `ArgumentException` before native launch; both
valid native controls still succeed. All 18 invalid-map cases preserve the
destination unchanged, and enumeration-failure, source-alias and Git guard
factory regressions pass. Release build reports zero warnings and zero errors.
These are scoped local results, not live deployment acceptance.

## Preserved semantics and limits

- Valid raw values, including empty strings, equals signs, whitespace, line breaks
  and Unicode, remain unchanged. This repair is not Unicode/NFC admission.
- A null value still removes that name. A null map retains the existing optional
  clear behavior. Source enumeration occurs once; no source Count/Keys/indexer
  dependency was added.
- This validates explicit overrides, not inherited OS environment entries. It
  does not establish an environment-variable allowlist or make loader/runtime
  variables, credential inheritance or arbitrary shell behavior safe.
- The original NUL-only repair did not add entry-count/aggregate-size bounds.
  The subsequent bounded-capture contract below supersedes that limitation.
  Neither repair guarantees arbitrary producer termination, a concurrency
  transaction, or complete command security.
- No Replay tuple, NuGet direct/transitive audit, Gate, production settings,
  process cleanup contract or Git custody protocol changes.
- Native behavior above was observed locally on Windows. Portable test branches
  are present but Linux/macOS and deployed runtime behavior are not attested.

Microsoft's official Win32 environment documentation was consulted for the
NUL-separated `name=value` representation. The reference does not attest this
repository's deployment or the safety of individual variable names.

Scoped conclusion is conditional on recorded tests and Gates:
**repository/local contract passed; live production acceptance pending**.
Overall repository contracts and live production acceptance remain incomplete.

## Bounded explicit environment capture

The shared native boundary now limits the **actual captured enumeration**, not
caller-supplied `Count`: 128 entries, 256 UTF-16 code units per name, and 65,536 per
non-null value. These per-entry limits reuse the existing durable command limits.
A separate raw-input budget is 131,072 UTF-16 code units, charging
`name.Length + (value?.Length ?? 0) + 2` for each entry. The two units conservatively
account for name/value and entry separation. This is not canonical JSON byte size,
UTF-8 size, a guarantee of OS acceptance, or a limit on the inherited OS block.
Duplicate entries and deletions consume the same input budget: repeatedly replacing
one key cannot turn bounded output into unbounded capture work or retention.

Capture calls `GetEnumerator` once and never depends on caller `Count`, `Keys`,
`Values`, or indexers. At the count boundary it performs at most 129 `MoveNext`
checks and reads at most 128 `Current` values. The extra check detects overflow
without reading its value. Length limits precede scanning content, and the
remaining-budget comparison occurs before retaining the entry. All admission and
enumerator disposal complete before clearing or changing the destination. Fixed
`ArgumentException` messages name `environmentVariables` without echoing input.

Raw values, original order, last-write/null-removal behavior, clear semantics,
source-alias capture, and producer-exception propagation remain unchanged for
admitted input. This bounds work between producer callbacks; it cannot terminate
arbitrary blocking `GetEnumerator`/`MoveNext`/`Current`/`Dispose` implementations.
It is not an allocation-failure rollback or a concurrent mutation transaction.
The native environment allowlist, cleanup and Git custody behavior are unchanged.

### Frozen regression evidence

44 tests were frozen against pristine production and documentation: 21 failed,
23 passed. Four controlled Runner/Host children really launched with 129 explicit
entries in RED. Four poison-producer cases exposed reads beyond the allowed
boundary without running an actual endless producer. Tests also cover oversized
names, values and aggregate input, unchanged destination on rejection, exact
boundaries, dishonest/unsupported `Count`, Git factory admission and source aliases.
The same frozen cases are used for GREEN; no canary files or parent-environment
mutations are needed. Children use a fixed command with absolute system `cmd.exe`
and `/d`, printing only fixture data. Fixture identity is not executable supply-chain
attestation, and portable POSIX branches are not local POSIX acceptance.

Limits apply to explicit overrides only. Replay tuple, dependency audit and Gates
are not changed. Scoped acceptance requires the recorded local tests and Gates;
**repository/local contract passed; live production acceptance pending** does not
mean overall repository contracts or real production deployment were accepted.
