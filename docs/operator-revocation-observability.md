# Central operator revocation lookup metrics

Status: **repository/local contract NOT passed; live production acceptance pending**.
This is local instrumentation, not live SQL, OIDC, Collector, TLS or production acceptance.

## Fixed metric contract

Both instruments use the existing `CodingAgent` Meter (version `1.0.0`), already selected by the API OpenTelemetry metrics configuration. Export remains optional; no new endpoint, exporter or dependency is added.

| Instrument | .NET type | Unit | Tags |
| --- | --- | --- | --- |
| `coding_agent.operator_revocation.lookups` | ObservableCounter<long> | `{lookup}` | `phase=queue|query`, `outcome=succeeded|deadline|caller_canceled|unavailable` |
| `coding_agent.operator_revocation.in_flight` | ObservableGauge<long> | `{lookup}` | `phase=queue|query` |

There are eight completion series (including the structurally zero `queue/succeeded` control) and two in-flight series per process. No credential ID, SQL address, connection string, exception text, request, scope, user or correlation label is collected. Completion totals saturate at Int64.MaxValue, survive reader replacement, and reset only on process replacement. SDK cumulative export is tested; a backend may normalize metric names. Do not sum replicas without preserving process identity and reset semantics.

## Boundaries and interpretation

- An attempt begins only after disposal/input/pre-cancellation checks and cancellation source construction. Invalid or already canceled calls do not start accounting.
- `queue` covers semaphore wait. `query` begins at admission and covers SQL open, all reads and awaited resource cleanup, including post-admission cancellation checks. It is not just a SQL command duration.
- Exactly one terminal outcome is counted in the outer finally after the actual operation settles. The original caller cancellation wins over the internal deadline, preserving its original token. Internal deadline remains revocation-unavailable/503 and readiness Unhealthy. Other escaping failures count as `unavailable` without changing their exception semantics. `succeeded` means a validated lookup returned, **not** that an operator was authorized or a decision committed.
- In-flight decrement/completion publication precedes semaphore release after query cleanup. Field transitions, cancellation observation, high-watermark writes, gate ownership and metric collection are not an atomic snapshot. Brief transition undercounts are possible; never use these metrics for correctness or authorization.
- Repeated `queue/deadline` increases suggest waiting/serialization pressure; `query/deadline` suggests budget spent after admission. `query/unavailable` includes provider and protocol failures. These are investigation clues, not proof of a network or database root cause. Watch rates alongside readiness/503 and sustained in-flight values; choose thresholds from real deployment load/SLO evidence rather than invented local defaults.
- The cooperative budget cannot forcibly terminate an uncooperative driver, listener, thread or cleanup. A retained in-flight call remains accounted until the actual query settles. No retry, cache, background detached query or extra SQL concurrency is introduced.

## Telemetry cannot become authentication authority

The source calls a standalone numeric state class containing only Interlocked/Volatile operations and fixed storage. It never references non-constant AgentDiagnostics members or creates a Meter. Instrument publication stays on the existing startup-owned diagnostics initializer. Observable collection reads numbers; listener code runs on the collector, not the lookup/cleanup path. A blocked or throwing collector does not hold the source gate. This isolates lookup behavior, not overall exporter availability; a hostile publication listener may still fail the existing startup barrier and require process replacement.

Regression coverage includes a cold child process with blocked/throwing instrument publication, a prewarmed negative control, blocked/throwing measurement collectors, queue cancellation/deadline and real SqlClient PRELOGIN loopback behavior. Test-only reflection verifies success counting and saturation; that is **not** successful live SQL evidence. Test collectors are explicitly released/joined, and local connections are canceled/closed and awaited before source disposal.

References retained with HTTP status and SHA256 in the classified Round418 research packet: Microsoft .NET metrics instrumentation and OpenTelemetry .NET core-1.14.0 metrics guide. Dependency locks, direct/transitive vulnerability auditing, existing skips, fail-closed contracts and Replay tuple are unchanged. Windows TLS24 remains unresolved; the Node candidate is not connected to the main API. CRM was not operated.
