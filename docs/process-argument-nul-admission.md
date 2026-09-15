# Raw process argument NUL admission

## Contract

Raw process argument vectors and their formatted diagnostic text must not contain NUL (`\0`). The existing Unicode and size checks run first; then a fixed, non-echoing `ArgumentException` identifies the argument index or formatted boundary. Input is never truncated, escaped, normalized, or rewritten into another command.

`ProcessRunner` already validates both logical and physical invocation vectors before creating/starting a process, formatting diagnostic arguments, or acquiring a cleanup reservation. Its raw formatter uses the same vector/formatted transport checks. `HostCommandExecutionBackend` inherits this boundary through the real runner. No runner ordering, constructor, backend routing, timeout, cleanup, or output-capture code changed.

The check is deliberately in **raw transport**, not in canonical identity admission. Existing hard-policy control-character rejection and reason precedence remain unchanged. Well-formed non-NFC text required by internal Git evidence probes remains allowed at raw transport. Other previously admissible raw characters, size limits, canonical/durable formats and the Replay tuple are unchanged.

## Reproduction and verification

The frozen 31-case suite covers leading, interior, trailing, sole and multiple NULs; vector and formatted admission; logical vs physical invocation; real Host wiring; exact safe canary dispatch; non-NFC/Unicode preservation; and existing validation precedence. Test identities use integers so NUL-containing data does not depend on TRX parameter serialization.

Against pristine production on the local Windows host:20 failed and11 controls passed. Ten failures were direct transport admission; ten exercised real child dispatch. Nine real cases returned success/exit0, including a `NUL-CANARY\0ignored-suffix` argument that produced only `NUL-CANARY`. One Host-leading-NUL case started the child but returned an output-read failure; its exact cause was not isolated. That is not prelaunch rejection. The canary only writes stdout and exits; it creates no files. Child execution and test waits are bounded. The identical frozen repaired suite passed all31 cases; inherited regression/Gate/audit verification is recorded separately in the round evidence.

## Limits

This is a fail-closed managed-to-native **argument** boundary, not a shell-command escaping redesign, environment/executable/working-directory validator, or proof of complete command security. The real executable identity fixture tests dispatch wiring, not supply-chain identity authentication. Windows truncation was reproduced locally; Linux/native variants and live deployment acceptance are not attested by these results. No new subprocess injection seam was added. Untrusted collection ownership, wider mutable configuration, live host controls and external acceptance retain their existing separate contracts and limitations.

Reference: pinned official `dotnet/runtime` v10.0.0 `Process.Windows.cs` (native command-line construction/launch), fetched with default verified TLS; URL/hash and short excerpts are in the round evidence. This is a design reference, not proof of the latest or deployed runtime version.

Scoped conclusion after GREEN/regression verification: `repository/local contract passed; live production acceptance pending`.
Overall production acceptance remains pending; this repair does not clear historical unrelated failures.
