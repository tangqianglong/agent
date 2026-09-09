# Operator TLS stale-material deadline

The operator listener retains last-known-good TLS material only inside the configured
`MaximumStaleDurationSeconds` window. Both of the following limits apply, in addition
to the existing certificate `EarliestNotAfterUtc` check:

- UTC must be strictly before last successful validation UTC plus the stale window.
- Elapsed time from that validation's starting `TimeProvider.GetTimestamp()` must be
  nonnegative and strictly less than the stale window.

At equality, or a negative elapsed delta from a broken/custom time provider, the
provider fails closed. Certificate expiry still has `Expired` reason precedence;
otherwise deadline retirement reports `Stale`. UTC-forward rejection is unchanged.
The production maximum remains 120 seconds; this change adds no configuration.

## Reload and retirement

Only a successful material load refreshes both validation observations, including
successful same-identity revalidation and rotation. Failed reloads never refresh the
budget. The timestamp is captured before loading so validation I/O consumes budget.
Deadline enforcement remains at the existing status, lease acquisition and failed
reload entrypoints; this is not an autonomous hard-deadline revocation scheduler.
Successful loading itself does not introduce a new post-load deadline probe.

Retirement uses the existing synchronization, abort and lease cleanup paths: new
leases are rejected, registered connections are aborted, and held material is not
disposed until its connection leases and in-flight certificate validations have settled. Readiness observes the same provider status.
A successfully revalidated bundle can recover admission through the existing reload
flow; rolling UTC backward alone cannot recover a retired generation.

## Operations and limits

Keep host time synchronization healthy. Elapsed-time budgeting does not establish
trusted UTC or prove real-time certificate validity during wall-clock rollback.
It does not modify certificate stores, add issuers, lower TLS policy, or replace the
existing UTC certificate/stale checks. A blocked reload, suspended process or absent
entrypoint does not imply an exact wall-time connection-abort guarantee.

If readiness reports `Stale`, inspect material reload failures, version markers,
file availability and host time health; restore a valid material bundle through the
existing deployment/reload workflow. Do not bypass the bounded retention check.

## Regression scope

`OperatorTlsMonotonicStalenessTests` uses independent UTC/timestamp clocks and the
real provider/health check. It covers frozen and rolled-back UTC, failed reloads,
exact elapsed boundaries, successful same-identity/rotated revalidation, concurrent
retirement, negative timestamp deltas and the retained UTC controls. Recording
connection contexts are not live sockets or TLS wire-acceptance evidence.

Main Windows TLS failures and live production acceptance remain separate blockers.
Repository/local contract NOT passed; live production acceptance pending.

## Leased callback authority (round552)

A lease keeps its certificates alive; it does not preserve authentication authority
once its generation is superseded, the provider is disposed, or the lease is released.
The actual leased client-certificate callback now checks current-generation identity,
lease ownership, provider state and the existing UTC/monotonic acceptance window
before native chain validation and again before admitting its successful result.
Delayed reload/readiness polling cannot authorize an expired callback. Same-identity
successful reload and last-known-good inside the remaining window retain their
existing behavior. Trust roots, EKU/key-usage/strength checks and chain policy are
unchanged; retaining an old root never authorizes a new peer after rotation.

Native validation runs outside the provider state lock. A private per-generation
validation count protects certificates until every admitted validation exits, including
rejection and exceptions. Rotation, provider disposal and lease release may revoke
authority while validation is pending; they must not dispose its native certificates.
A retired generation is disposed only after both its connection leases and validations
settle. Existing active-lease metrics still count connections, not native validation
operations. This is not a new native-validation deadline or hard abort guarantee.

The new tests use real locally generated client certificates and the actual leased
callback, with deterministic completion-clock barriers for retirement/release races.
Recording Abort calls do not prove a completed wire handshake, socket teardown or
live acceptance. Keep all existing TLS wire and roots-only tests mandatory. The
Windows OTLP presentation/roots-only failures are not repaired by this change.
