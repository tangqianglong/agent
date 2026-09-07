# Operator credential validity after central-revocation lookup

The operator authentication boundary must not return an authenticated credential
merely because it was inside its configured validity window before an asynchronous
central-revocation query started. The same check applies to a reused per-request
lookup task, including a task that has already completed.

## Return-time rule

After either lookup await succeeds, an authenticated central result is revalidated
through the existing request-scoped `Resolve` path before it is returned:

- `NotBeforeUtc` remains inclusive.
- `EffectiveEndUtc` (expiry or earlier configured revocation) remains exclusive.
- A request that has already observed an invalid credential remains invalid even
  when UTC moves back inside the window before the central query completes.
- An invalid result contains no actor, role, scope or authenticated partition.

The central result itself is never upgraded: a revoked credential stays rejected.
The existing source-unavailable exception, malformed-snapshot validation, cancellation
behavior and single lookup task per request are unchanged. There is no retry, new
ledger query, global credential cache, option change or authorization-contract change.
Configuration-only mode retains its existing immediate validation path.

## API consequences

The operator authentication middleware returns the existing 401 challenge without
invoking the next handler when the configured window becomes invalid during the
lookup. List, detail, grant and deny controller actions likewise reject the request
before calling the operator store. Source unavailability remains 503, not 401.

## Verification and limitations

`OperatorCredentialAwaitWindowTests` exercises the real resolver, middleware and
controller using a deferred in-memory ledger and an independently controlled clock.
It covers expiry, scheduled revocation, rollback below `NotBeforeUtc`, sticky invalid
request state, fresh and cached-task return branches, all four controller actions,
and valid boundary controls. The test code does not perform concurrent access to
`HttpContext.Items`; no new HttpContext thread-safety guarantee is made.

These are local authorization-boundary tests, not live SQL/OIDC or TLS acceptance.
The check observes time at return, not atomically across later handler/store work.
It does not establish trusted UTC, add source snapshot freshness semantics, or revoke
work already admitted. Keep host time synchronization and central ledger operations
healthy; do not bypass credential validity or central revocation to restore service.

Repository/local contract NOT passed; live production acceptance pending.
