# Submission admission: isolate diagnostic observers

## Status and scope

This change hardens the **in-process submission admission gate**, not the complete
production deployment. Repository/local evidence is separate from live acceptance.
The overall repository still has known failing/blocked contracts; GitHub, Azure,
Kubernetes, SQL, OIDC, Sigstore, GHCR, Docker and provider acceptance remain pending.
No production-accepted claim is made.

## Failure mechanism

Catching an exception from `ILogger` or a metrics listener does not protect against
a callback that never returns. Previously, those synchronous callbacks could hold
cache publication, deadline denial or a request's return. A refresh histogram
listener could delay the first waiter even when another caller saw the published
cache. This is an observer-liveness problem, not evidence of fail-open admission.

The frozen 19-case regression suite ran against the original source: 3 healthy
compatibility cases passed, 8 held-callback cases failed their before-release
assertions, and 8 new storage/dispatcher structural contracts failed because the
new fields did not yet exist. These are not 16 independent production defects.
Original related tests passed before the repair.

## Decision-critical path

- Decisions increment a fixed three-element atomic total: `open`, `frozen`,
  `unavailable`. Abandonments increment a separate atomic total. These increments
  do not invoke observers, enqueue diagnostics, retry delivery or read request tags.
- The totals saturate at `long.MaxValue`; they never wrap negative. A collector
  gets cumulative, non-resetting per-instance totals, not per-call deltas.
- Logging and refresh-delay histogram delivery each have their own bounded
  dispatcher. Enqueueing only admits a callback under a short internal lock;
  arbitrary logger/listener code runs outside all dispatcher/admission locks.
- A full, closed or recursively invoked dispatcher drops the callback. There is
  no inline fallback, retry loop or per-event `Task.Run`.
- Exception diagnostics capture the type-name string before enqueueing, not an
  exception/message/stack/payload object in the diagnostic closure. Existing
  constant templates and levels remain unchanged. This is not global secret
  erasure: the refresh coordinator/source can still own its own exception state.

State validation, version/timestamp regression rejection, monotonic cache age,
shortening-only jitter, hard-deadline decisions, caller cancellation, and physical
refresh ownership are unchanged. A timed-out non-cooperative physical refresh
continues retaining the one refresh slot until it actually settles. A blocked
observer does not entitle a second source read to start. The existing jitter-fault
fallback can still publish an already-authorized open decision; it does not
synthesize authorization when the source is unavailable.

## Bounded dispatch and lifetime

Each gate owns two persistent consumers: **logs** and **histogram**. Each plane can
retain at most **64 callbacks, including its active callback**, not 64 queued plus
one running. Separate budgets prevent one blocked logger from occupying the
histogram's delivery budget, and vice versa.

Worker creation suppresses caller `ExecutionContext` flow, including when flow is
already suppressed. Every callback runs inside a restored neutral execution
context, so a previous observer's `AsyncLocal`/`Activity` mutation does not poison
the next callback. A shared async-local delivery marker rejects same-plane,
cross-plane and normally flowed asynchronous recursive diagnostic dispatch.
Observers that deliberately suppress flow or spawn unrelated external work are
outside this in-process recursion guarantee.

Closing a dispatcher rejects new callbacks and discards all unclaimed callbacks.
A claimed callback remains charged to capacity until its physical `finally` runs,
even after gate disposal. Settled delegate references are cleared before the slot
is released, rather than being held across the next idle await. Disposal does not
wait for a diagnostic callback to return; constructor-failure cleanup also closes
any dispatchers already created before disposing the meter.

## Metrics and consumer migration

Meter: `CodingAgent.SubmissionAdmission` (existing version `1.0.0`).

| Instrument | Kind | Unit | Labels |
| --- | --- | --- | --- |
| `coding_agent.submission_admission.decisions` | ObservableCounter<long> | `{decision}` | `outcome=open|frozen|unavailable` |
| `coding_agent.submission_admission.refresh_abandonments` | ObservableCounter<long> | `{refresh}` | none |
| `coding_agent.submission_admission.refresh_delay` | Histogram<double> | `ms` | none |
| `coding_agent.submission_admission.refreshes.active` | ObservableUpDownCounter<long> | `{refresh}` | none |
| `coding_agent.submission_admission.refreshes.abandoned_retained` | ObservableUpDownCounter<long> | `{refresh}` | none |
| `coding_agent.submission_admission.observers.retained` | ObservableUpDownCounter<long> | `{callback}` | `plane=logs|histogram` |
| `coding_agent.submission_admission.observers.dropped` | ObservableCounter<long> | `{callback}` | `plane=logs|histogram` |
| `coding_agent.submission_admission.observers.faulted` | ObservableCounter<long> | `{callback}` | `plane=logs|histogram` |

Decision and abandonment names/units/labels are preserved, but **their raw .NET
instrument kind changes from push Counter to pull ObservableCounter**. Raw
`MeterListener` consumers must explicitly collect observable instruments and
interpret results as cumulative totals. Repeated collection does not reset them.
Concurrent outcomes are sampled individually, not as one transactionally atomic
multi-outcome snapshot. New gate instances start new zero-based totals.

Histogram distribution semantics are preserved, but samples are asynchronously
best-effort. A listener must already be enabled at publication to enqueue a sample;
late subscription is not historical replay. A slow/throwing observer can lose
histogram or log events, and repeated callbacks are not retried. Alert on growing
`observers.dropped` / `observers.faulted` and sustained `observers.retained` pressure.
The observer counters are cumulative/saturating; retained is current queued plus
active custody. Decision and abandonment totals are **not** lost when diagnostic
queues fill, although collection/export itself can still fail.

One existing raw-metric consumer initially failed after repair because it expected
an immediate push abandonment sample. Its migration explicitly collects the
counter and boundedly awaits the histogram; exact 1600 ms / one abandonment /
zero-tag assertions are preserved, with physical fixture release in `finally`.
This measured incompatibility is retained in local evidence, not hidden by
rewriting the original regression suite.

## Verification boundaries

The original frozen tests cover blocked decisions/histogram/abandonment observers,
five blocked logger paths, cache compatibility, physical refresh custody, bounded
queue admission/closing, fault recovery, context detachment and saturating storage.
Additional contracts cover exact concurrent cumulative collection, fixed metric
labels/kinds, independent delivery under logger saturation, observable pressure,
cross-plane/flowed recursion, context poisoning and diagnostic-total saturation.

These local tests do not establish:

- isolation from `MeterListener.InstrumentPublished` during construction or from
  `MeasurementsCompleted` during meter disposal; those remain outside this scope;
- safe unbounded shutdown of arbitrary providers, callback cancellation, hard
  real-time latency, or immunity to global thread-pool/CPU/memory exhaustion;
- a global process/thread/RSS bound: a permanently blocked callback retains its
  per-gate worker, and arbitrary in-process observer code can spawn its own work;
- lossless logs/histograms, transactional metric snapshots, exporter compatibility
  in a real collector, fresh vulnerability-feed attestation, or live CI success.

No Replay tuple, production authorization policy, SQL source, provider credentials,
workflow permissions, deployment settings, user files or CRM integration changed.

## Primary reference review

Reviewed the official `dotnet/runtime` **v10.0.0** sources for
`System.Diagnostics.Metrics.Counter`, `Instrument.common` and `MeterListener`.
The recording path notifies subscribed listeners directly; observable collection
is initiated by the listener. This is a version-pinned review, not a claim about
the latest runtime. Verified-HTTPS hash receipts are retained locally; source
bodies were not downloaded into the repository or archived as source backups.
The existing repository's bounded self-diagnostic dispatcher was also examined
as a local design comparison, without changing its contracts.
