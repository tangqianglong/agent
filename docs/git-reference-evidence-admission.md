# Git reference inspection: evidence admission

`GitTool.InspectReferenceAsync` is a three-state recovery read. `Missing` is authoritative:
compare-delete callers may report idempotent completion or completed removal on that evidence.
Uncertainty must therefore remain `Failed`, not be inferred as absence from exit code alone.

## Contract

- Initial `show-ref --verify --quiet`: `Succeeded` + exit 0 + exactly empty stdout/stderr
  permits the hash read. Only `Failed` + exit 1 + exactly empty stdout/stderr proves absence.
- `show-ref --verify --hash`: `Succeeded`, exit 0 and empty stderr are required. Accept one
  nonzero full 40/64-character hexadecimal object ID with at most one LF or CRLF terminator.
  Normalize hexadecimal casing only; reject whitespace, extra rows, nulls and zero sentinels.
- A failed hash read can race a concurrent removal. An independent, clean quiet exit-1 re-probe
  still proves absence. Noisy, malformed, contradictory or missing re-probe evidence is failure.
  Cancelled/timed-out/rejected/skipped/unknown hash outcomes do not start that recovery probe.
- Existing safe-reference validation, command arguments, sanitized Git environment, host complete/
  strict UTF-8 output policy and the recovery re-probe cancellation transport policy are unchanged.
  No update-ref/deletion implementation or Replay contract changes are made here.

## Verification and limits

Failure-first tests invoke the real GitTool against a scripted shell. They cover initial/recovery
quiet probes, identity framing, statuses, nullable evidence, and compare-delete pre/postflight
propagation. Mutation-shaped fixture commands are intercepted, never executed. Three existing tests
now simulate native quiet absence with empty stderr, not an invented `missing` diagnostic; their
expected outcomes and test identities are unchanged. Local read-only native show-ref receipts
confirm clean found/hash/absent controls without creating or deleting any reference.

This is neither an atomic reference snapshot nor a new deadline mechanism. Clean reads can race
later mutations, so existing expected-object-ID fencing remains necessary. It is not proof of
live GitHub/provider/SQL/container deployment or whole-repository health.

repository/local contract passed; live production acceptance pending
