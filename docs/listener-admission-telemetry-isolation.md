# Listener admission telemetry isolation

Status: `productionAccepted=false`. This is a scoped local contract, not overall
repository or live production acceptance.

## Connection-path contract

Listener admission and operator security-rejection accounting update only a fixed
set of atomic cumulative totals: six plane/outcome series and three rejection-reason
series. They do not invoke metric measurement observers, log, dispatch a task or
queue telemetry work. A slow or throwing in-process MeterListener must not hold the
connection middleware before downstream dispatch or rejection disposal.

The totals saturate at Int64.MaxValue instead of wrapping. Readers do not reset them;
a failed collection does not consume increments, and a late subscriber sees the
provider instance's accumulated totals. Invalid rejection enum values create no new
series. No request, credential, host or exception text becomes a label.

The meter remains CodingAgent.ListenerConnections, version1.0.0. Instrument names,
connection unit and fixed tag vocabulary are unchanged:

- coding_agent.listener_connections.admission: plane=public/management/operator,
  outcome=accepted/rejected.
- coding_agent.operator_listener.security_rejection: reason=connection_limit/
  server_name/client_certificate.
- coding_agent.listener_connections.active remains its existing observable gauge.

The two count instruments are now ObservableCounter<long>, not synchronous
Counter<long>. Low-level MeterListener consumers must call RecordObservableInstruments
on their collection path. Each collection observes cumulative sums, not individual
+1 events; all nine fixed series may be reported as zero before use. This change is
intentional and must not be described as raw-listener event compatibility.

Per-plane capacity/CAS decisions, active counts, lease release authority, middleware
behavior, TLS validation and metric registration remain unchanged. Metric disposal
still leaves an existing connection lease releasable. No shutdown-admission policy,
listener lifecycle, public API, environment or Replay tuple changes.

## Reproduction and evidence

The frozen32 tests ran against byte-identical original production source, without
an extraction seam:3passed/29expected assertion failures/0fixture failures. Four of
those failures explicitly assert the new cumulative-storage saturation contract;
they are not four independent production bugs. Other cases cover no-inline observer
calls, cumulative/late/repeated collection, fixed labels, concurrent totals, collector
faults, compatibility metadata and lease release after meter disposal.

Six original middleware observations covered accepted and saturated connections on
all three planes. While the measurement callback was deliberately held, none of the
six operations settled: neither downstream dispatch nor rejection disposal occurred
before the fixture released the observer. Fixtures then released and awaited all
work; this is local in-process evidence, not an Internet load test.

## Scoped validation and consumer migration

After the repair, the identical frozen32 cases passed. The initial52 related cases
had46passes and6failures: their raw MeterListener assertions expected synchronous
measurement events without collection. Those failed results were retained. The
existing AgentOperatorListenerSecurityTests consumer was explicitly migrated to
collect cumulative measurements, require exactly three known reason series, require
the expected reason total to be one and both other totals to be zero. Its foreign-
instance assertion still permits exactly one nonzero series. TLS/handshake failure,
lease-release and no-sensitive-label assertions were not weakened.

The final source refinement preserves existing source-level label expressions and
non-authoritative telemetry comments through equivalent fixed-series enumeration.
Final verification passed32 new cases,52 related integration cases and13 unchanged
source-contract cases:97 distinct C# test identities, no skips. All six deliberately
blocked-collector middleware scenarios now settle before observer release, with one
downstream call when admitted or one disposal when rejected. The original32 and52
case identity/name sets were retained through all runs.

The listener policy validator and285 unchanged Python contract/mutation cases also
passed. Release build had zero warnings/errors; whitespace verification passed.
The two other related integration classes, listener/TLS production boundaries and
alert policy/validator source remained unchanged. These are scoped results, not a
claim that the historical full repository suite is passing.

## Limits and external acceptance

Collection callbacks themselves can still block or throw; meter construction and
meter disposal notification callbacks are outside this patch. Atomic totals are
individually consistent, not a global simultaneous snapshot. The change does not
bound a remote exporter, prove OpenTelemetry/Prometheus deployment compatibility,
change listener resource limits or prove live production acceptance. Existing real
loopback Kestrel and operator TLS tests are additional local regression coverage.

Microsoft instrumentation guidance, the first-party runtime Counter implementation
and MeterListener source were checked using bounded certificate-verified HTTPS;
hashes and exact phrase results are in classified round evidence. Reference bodies
were not retained. No unusable web citation marker is treated as evidence.
