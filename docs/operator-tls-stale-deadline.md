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
disposed until its leases are released. Readiness observes the same provider status.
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
