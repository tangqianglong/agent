# Developer-session claim heartbeat diagnostic isolation

## Failure and repair

A processing-claim timestamp refresh can fail with `IOException` or
`UnauthorizedAccessException`. Previously, the heartbeat called the configured
logger before marking the claim lost. A throwing logger could abort initial
heartbeat construction or fault the recurring loop while the deletion token was
still valid. A blocked logger could delay cancellation and hold sweep settlement.

The heartbeat now marks the claim lost before admitting a diagnostic. Missing-file
and missing-directory failures still lose the claim without an error log. An
initial refresh failure starts no recurring heartbeat. Successful stop does not
cancel the deletion token. Processing custody is retained for reconciliation;
a failed refresh is not counted as a successful deletion or settled retry.

Heartbeat error logging is best effort, not durable audit delivery:

- At most one queued/running heartbeat error callback is retained per cleanup
  service instance, shared across its claims and sweeps. Further diagnostics are
  dropped while that slot is occupied.
- Dispatch does not flow the caller's ExecutionContext. The original exception and
  existing message are preserved; this is not a redaction or global memory-erasure
  guarantee.
- Logging runs off the ownership/settlement path. Logger exceptions, including
  cancellation exceptions, cannot replace the custody outcome. Queue rejection
  drops the diagnostic; there is no inline fallback or recursive logging.
- Only physical callback return releases capacity. A permanently blocked provider
  can retain one callback and its exception until process exit; there is no forced
  termination, retry queue, or durable delivery guarantee.

## Scope and limits

This change covers heartbeat error logging, not every logger call in workspace
cleanup or the outer hosted reaper. Filesystem timestamp operations and cancellation
callbacks remain synchronous; a non-cooperative filesystem operation or token
callback can still block. Unexpected non-filesystem provider faults are not
reclassified by this repair. Existing cross-process reaper lease, custody schema,
checksums, retry budgets, path validation, cancellation propagation and Replay
contracts are unchanged. No real production directories are used by the new tests.

## Validation

Nineteen frozen public `ReapAsync` fault-injection cases cover initial/recurring
refresh failures, throwing and blocked loggers, original exception preservation,
missing claims, per-owner callback capacity across sweeps, caller context isolation,
and healthy heartbeat stop. The unchanged implementation failed fourteen cases and
passed five. The repaired implementation must pass all nineteen plus inherited
regression, workspace cleanup tests and existing repository Gates. Test fixtures use
only their own GUID directories under the configured scratch area, with a resolved
parent/reparse-point check before fixture removal.

The first inherited unit regression also exposed a separate pre-existing test
fixture race: all four admitted model requests succeeded, but an unsynchronized
`RecordingKernelFactory.CallCount++` reported three calls. The auxiliary factory
now uses an atomic counter and a concurrent lifetime queue with snapshot reads.
All existing assertions and production provider/cache code remain unchanged. The
failed first regression is retained in evidence; final regression follows this
explicit helper-only baseline migration, not a test exclusion or retry-only pass.

Scoped local validation is not hosted CI or live production acceptance. NuGet
vulnerability audit retains direct and transitive checks; cached audit results do
not independently attest feed freshness. Overall known failures and real
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/provider acceptance remain separate.

`repository/local contract passed; live production acceptance pending` is only a
scoped conclusion after the recorded Gates pass, not a production-accepted claim.
