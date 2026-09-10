# Shared Docker admission background context

`DockerDaemonRuntimeOperationAdmissionGate` owns one daemon probe shared across
callers. The physical probe and its transition/failure diagnostics must not inherit
the first caller's request/tenant `AsyncLocal`, `Activity.Current`, or logger scopes.
A canceled logical caller does not own or cancel that shared physical operation.

## Scheduling boundary

The gate schedules the **entire** `RunSharedProbeAsync` operation with `Task.Run`
while ExecutionContext flow is suppressed. If flow is already suppressed, it is
left that way. Suppression is restored synchronously before `CheckAsync` registers
its caller-specific await. There is no await inside the suppression scope.

Suppression alone does not clear ambient values in synchronous code. The callback
is always queued, including when `ProbeAsync` completes or throws synchronously.
Moving the scheduling boundary to the complete shared owner also detaches the
continuations, transition logs, unexpected-failure logs, and cache publication;
only detaching the physical probe would leave the outer diagnostics in the caller's
context. The redundant inner Task.Run is removed: synchronously blocking probe
startup is still isolated from the logical caller.

The callback captures only the gate and existing shared completion/task references,
not a request token or request object. The physical probe still uses explicit daemon
configuration and CancellationToken.None; its existing physical timeout is unchanged.

## Contracts deliberately retained

- Identity/status mapping, input validation, monotonic cache/freshness rules,
  single-flight ownership and shared completion behavior are unchanged.
- **A failed transition log still produces a denied/unavailable decision.** Successful
  transition logging is still required before remembering that status. This is not
  a best-effort rewrite of the existing fail-closed logging policy.
- Caller cancellation still stops only that caller's wait, with its original token.
  A surviving caller continues on the same probe; cancellation does not release or
  replace the physical operation.
- Denial metrics remain caller-owned and retain their bounded operation/reason tags.
  Caller ambient values and prior flow-suppression state are restored, not erased.
- No new dependencies, public signatures, credential handling, retry categories,
  lease rules, cleanup permission or deployment policy are introduced.

## Regression evidence

The 24 new `DockerAdmissionExecutionContextTests` cases cover:

- Eight shared-operation cases: normal/already-suppressed scheduling, synchronous
  blocking/asynchronous startup, canceled/surviving first caller, single physical
  ownership and detached probe/transition contexts.
- Eight immediate-completion/failure cases: normal/already-suppressed flow, throwing
  and nonthrowing probe/logger combinations, detached failure diagnostics, original
  denial decisions and sanitized exception reporting.
- Eight complete status-map cases with detached probe/log contexts and caller-owned
  denial metric context/tags. Accepted statuses do not emit denial measurements.

The frozen test source produced an actual original-source baseline of 8 passed /
16 failed; the same frozen source and test IDs then passed 24/24. The related run
passed 287 unit and 76 transition-recovery cases (387 distinct passing test IDs in
total, with no skipped cases). Release build reported zero warnings/errors.
Tests use bounded managed probes and always release fixture gates; they
are not live Docker, TLS or distributed-system acceptance. Existing transition
failure/recovery tests remain unchanged and are part of the related regression run.

Pinned official dotnet/runtime v10.0.0 ExecutionContext.cs and Task.cs were inspected
via bounded certificate-verified HTTPS receipts: Capture honors flow suppression,
and Task captures ExecutionContext. This is implementation context only; the local
frozen tests establish the selected gate behavior. No unsupported web citation or
source-line claim is used.

This does not establish heap-retention measurements, clear explicit references held
by injected services, bound a noncooperative probe/log sink, or isolate every shared
background component in the application. It does not repair historical TLS tests,
GitHub billing restrictions, archive retention or other pending live acceptance.

Replay is unchanged:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
