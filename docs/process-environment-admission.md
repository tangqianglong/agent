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
- No entry-count/aggregate-size bound, arbitrary producer termination guarantee,
  concurrency transaction or complete command-security claim is introduced.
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
