# SQL lease verification admission

`SqlServerProjectLockLease.EnsureActiveAsync` proves ownership for a particular
caller only while its process-side lease state and caller admission remain valid.
A dependency completing successfully does not itself prove that cancellation was
observed. The verification path therefore checks the caller token:

- before entering the command gate;
- after successful gate acquisition, before starting an ownership probe;
- after a successful ownership probe;
- after successful command-gate release, before returning verification success.

At each checkpoint the existing lease-state check comes first. A connection-loss
or disposal state already visible at that checkpoint remains a lease-loss error,
not a recoverable caller cancellation. Caller cancellation by itself must not mark
an otherwise active lease lost: another uncancelled caller can still verify it.
A successful gate acquisition still owns exactly one release obligation even when
the next checkpoint rejects the caller. A failed gate acquisition owns none.

## Failure evidence and cleanup

The gate is released before the original pending verification failure is rethrown.
An already recorded probe/admission exception retains its original identity (or
the existing lease-loss wrapper); a later caller cancellation does not replace it.
If gate release also fails, the lease fails closed and preserves both the pending
verification cause and gate-release cause in the existing aggregate evidence.
The final checkpoint runs only after this existing failure handling. It cannot
hide a gate-release error behind a later cancellation or state check.

These changes do not alter SQL application-lock ownership, resource identity,
response validation, distributed coordination, monitor timing, cleanup dispatch,
cleanup deadlines, cancellation notification isolation, or Replay contracts.

## Local regression

`SqlServerProjectLockVerificationAdmissionTests` uses existing injected session,
command-gate and cleanup-dispatch interfaces; no live SQL Server is involved.
Its 23 deterministic cases cover synchronous/asynchronous successful dependencies
that cancel the caller while ignoring their own token, cancellation during gate
release, connection loss/disposal during gate release, state-loss precedence,
combined cancellation/release failure, original failure identity, permit accounting,
and reuse of healthy leases. Before this repair, 13 failed and 10 passed. Assertions
were frozen before modifying production code. An hour-long monitor interval keeps
these boundary tests independent of periodic probe scheduling; all leases are
cleaned up, including on assertion failure.

## Limits and acceptance

This is cooperative cancellation at observable boundaries, not forced interruption
of a provider that never returns. Nor is it an atomic guarantee against cancellation
or lease loss occurring after the last checkpoint. Consumers must continue honoring
lease-loss notification and their existing fail-closed mutation contracts.

The .NET cancellation model is documented by Microsoft in **Cancellation in Managed
Threads** (`learn.microsoft.com/dotnet/standard/threading/cancellation-in-managed-threads`).
No upstream code was copied and no dependency was added.

Local contracts are not live SQL failover or production acceptance. Successful local
validation must be reported as: **repository/local contract passed; live production
acceptance pending**. Unrelated known repository failures remain separately tracked.
