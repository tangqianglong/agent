# Admission rejection observers do not own transport budget monitors

The actual request and response weighted FIFO budgets now commit queue-full rejection under
`_sync`, then notify the fixed-reason counter after releasing that monitor. A null waiter records
that decision: listener-driven release or cancellation does not cause the rejected attempt to be
retried, queued or granted. Initial/queued reservations, validation, timeout setup and cleanup,
FIFO dispatch, queued/reserved gauges, cancellation identity and exception messages are unchanged.

Request growth likewise checks ownership/capacity and performs successful accounting under the
same monitor. Only rejected growth falls through to its counter outside the monitor; it still
returns false even if an observer releases the original lease, admits a queued peer or changes
capacity. There is no detached scheduling, task/fault observation change, retry or fail-open path.

## Verification

Round436 adds29 actual-budget/MeterListener cases. Byte-identical435 production failed22 and
passed7; all22 failures captured the real rejection callback owning its budget monitor. The test
uses reflection only to observe that exact private monitor, not to inject production behavior.
Identical baseline/fixed test source is retained. Fixed-phase outcomes and full-suite comparisons
are recorded in the classified TRX and checkpoint, not assumed from the design.

With the rejection observer still blocked, an independent dedicated thread reads budget state,
releases held capacity, cancels queued work, or grows another request lease. The tests assert
physical completion, expected FIFO dispatch/cancellation identity and exact capacity before
unblocking the observer, then require the original rejection plus one unchanged fixed-reason
measurement. Returning and throwing observers are covered. Seven controls cover zero/normal
fast paths and foreign/disposed/zero-growth validation without rejection notification. Fixtures
open every gate, await each actual operation, drain all waiters and verify zero final capacity.

The first test-authoring build rejected Assert.Single(Where(...)) with xUnit2031. The predicate
overload correction and failed build are retained separately; it happened before any targeted
baseline. No analyzer was disabled and baseline/fixed test source is identical.

Pinned dotnet/runtime v10.0.0 Instrument.common.cs directly notifies listeners while recording a
measurement. ConcurrencyLimiter.cs separately defers cancellation-registration disposal until
after its monitor is released. These inspected first-party GitHub sources are design references,
not claims about the latest runtime or identical code paths.

## Boundaries

This isolates the two transport budget monitors from rejection callbacks. A noncooperative
synchronous observer can still delay its own rejected call indefinitely; arbitrary locks already
held by callers (including request writer synchronization) are not released by this change. Other
listeners can independently block other observations. This is not forced cancellation, deadlock
freedom for arbitrary host callbacks, a shutdown guarantee or universal telemetry isolation.

The denied431 catalog scheduling and410 native-load scopes remain untouched;14 unit and24
Windows TLS integration failures and all existing skips remain open. No CRM work, global runtime
installation, TLS/certificate changes, issuer supplementation, native/private TLS handles or fake
unencrypted TDS evidence is involved. Node candidate integration and live acceptance remain open.
NuGet direct/transitive vulnerability audit and strict lockfiles are preserved. Replay is unchanged:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
