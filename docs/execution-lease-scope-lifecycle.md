# Execution lease scope lifetime

`AgentExecutionLeaseAccessor` propagates a fenced execution-lease reference to
child tasks and captured execution contexts. Clearing only the caller's
`AsyncLocal` slot does not revoke those inherited references. The scope now
shares an atomic closed flag with every context holding that scope state.

## Admission contract

- `Current` on a live scope returns the same immutable lease object.
- `Current` on an inherited closed scope throws `ObjectDisposedException`. It
  must not return the old lease, or return `null` and accidentally choose a
  non-durable compatibility path. An actual no-scope caller still gets `null`.
- Closing the scope is an atomic shared-state transition; `Current` reads that
  state with acquire visibility. Reads concurrent with closure can return the
  lease if admitted before closure. Reads after closure reject. There are no
  asynchronous operations, blocking user callbacks, or external calls here.
- Disposal always closes its own state. Ambient restoration is context-local
  and occurs only if that context still points to that scope state. No global
  one-shot disposal flag can prevent another context restoring its own slot.
- Explicit restoration skips already-closed ancestors. An ancestor closing
  concurrently after the check remains closed and rejects reads; it is not
  reopened by restoration. Out-of-order/repeated disposal cannot overwrite a
  current independent scope, including scopes carrying the same lease object.
- Independent nested scopes remain independent, not hierarchically cancelled.
  Invalid `Push` inputs still fail before replacing any ambient state.

The lease DTO, accessor interface, identity/fence/attempt/version/token-budget
validation, durable fingerprints, consumer implementations and Replay tuple are
unchanged. This is local lifetime admission, **not** server-side lease revocation,
distributed fencing, remote cancellation or revocation of a lease object already
returned before closure. Durable stores must still enforce their existing fences.
Already-admitted work may complete or dispatch later; do not blindly retry an
indeterminate operation. Intentionally suppressing context flow or pushing a new
scope is outside this boundary.

## Real consumer coverage

Frozen tests exercise actual production consumers with existing in-memory
journal/provider/dispatcher fixtures, rather than only testing the accessor:

- `SemanticKernelJsonClient`: the logical-operation overload must reject an
  inherited closed scope with either a durable or disabled store and retry
  settings zero/three. No real budget scope is installed, so the lease boundary
  itself must prevent chat submission and dispatch authorization. Live controls
  dispatch once. Explicit legacy overloads that never read the accessor are not
  claimed to be protected by this change.
- `DurableCommandExecutor`: closed inherited scopes cannot dispatch commands,
  prepare/authorize journal operations, reconcile or clean up nonexistent
  dispatches. Both durable and disabled-store branches are covered, plus live
  controls. The fake dispatcher does not launch shell commands.
- `DurableFileMutationExecutor`: durable create/update/delete reject closed
  inherited scopes before journal preparation or physical mutation. Tests
  compare before/after bytes in exclusively owned temporary fixture directories;
  live controls perform each mutation. Non-durable file mode intentionally does
  not consult this accessor and is not claimed to have changed. Path/contract
  checks can still precede lease admission.

The standalone lifecycle cases cover captured-context replay, gated child tasks,
normal/out-of-order/cross-context/repeated disposal, closed-ancestor skipping,
shared lease-object scopes, invalid-push preservation, and bounded read/close
races. Race outcomes before closure are not artificially prescribed.

## Evidence and limits

Original production with the frozen40 tests:25failures/15passes. The same40
must pass after repair; no existing test is changed. Related regression must
retain all2,911 prior project-aware identities and outcomes, including the two
existing truncated display-name cases disambiguated by TRX testId. Existing
file/options/cleanup suites are also required. Release, whitespace, nine
unchanged repository Gates and the cached-assets NuGet direct/transitive
vulnerability audit remain mandatory. Cached results do not attest advisory
feed freshness. Unit/in-memory success is not live SQL or provider acceptance.

Reference basis: the previously fetched and sealed .NET runtime `v10.0.0`
`AsyncLocal.cs` / `ExecutionContext.cs` first-party receipts; no source was copied
and no fresh source retrieval is claimed in this round.

Scoped conclusion only after validation:
`repository/local contract passed; live production acceptance pending`.
Overall historical failures and real production acceptance remain unresolved.
