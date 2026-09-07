# SSE heartbeat elapsed-time boundary

`AgentJobsController.Events` measures idle time using the injected `TimeProvider` timestamps and `GetElapsedTime`, defaulting to `TimeProvider.System`. The API already registers that provider. Wall-clock corrections must neither defer an overdue heartbeat nor cause one before the idle threshold. UTC timestamps in persisted/serialized progress events remain untouched.

## Preserved stream contract

- Heartbeats remain comment-only `: heartbeat\n\n`; they do not allocate event IDs or advance the replay cursor.
- The threshold remains strictly **greater than 10 seconds**, not greater-than-or-equal. Existing 300ms cancellable polling delay is unchanged.
- The initial idle timestamp is captured after stream setup. Successful event-page flushes and heartbeat flushes reset it after the awaited flush completes.
- Existing pages drain without polling delay. An empty page and missing/terminal job closes before heartbeat emission.
- Owner/scope authorization, cursor parsing, buffering and streaming headers, host shutdown/client cancellation, exception handling and close metrics are unchanged.
- The optional constructor parameter is appended for existing direct callers; normal DI activation resolves the existing singleton provider. Timestamp values are converted using that provider's frequency, not treated as TimeSpan ticks or UTC.

## Executed regression method

The clock tests exercise the real controller and `AgentJobManager` with a finite scripted durable-store test double and `DefaultHttpContext` memory response. Wall time and elapsed timestamps move independently. Baseline introduced only the injectable clock seam and retained the original wall-time subtraction; default System behavior was unchanged. This is an instrumented wall-clock algorithm baseline, not an OS-clock mutation or a live incident.

Twenty new cases cover backward/frozen/forward wall time at zero, one tick before, exactly at and one tick after 10seconds; three timestamp frequencies with a nonzero origin; successive heartbeat and event resets; unchanged event timestamp/enum and event cursor; terminal/missing precedence; and a provider rejecting UTC reads. Finite scripted termination is required independently of the test timeout. Existing SSE paging/lifecycle/construction cases run alongside them.

These tests do not prove network/proxy delivery, clock behavior across suspend or reboot, a hard heartbeat deadline, actual SQL availability or live infrastructure acceptance. Store reads, response backpressure and polling can delay emission. A stream-local monotonic timestamp is not persisted or shared across processes. No new timer, cancellation scheduler or fault-observer implementation is introduced.

Replay tuple, fail-closed admission, protected catalog contracts, dependency locks and direct/transitive NuGet audit remain unchanged.

repository/local contract NOT passed; live production acceptance pending
