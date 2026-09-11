# Provider client creation lifecycle

The process-scoped AgentChatCompletionProvider owns its model transports. A slow
synchronous kernel factory must not hold the global cache lock across external
code, block warm-cache reads, or prevent shutdown closing admission. A factory
that returns after shutdown must not resurrect the cache or leak its transport.

## Ownership and admission

- Model creation reserves a case-insensitive, endpoint-bound key under the cache
  lock. Published clients plus in-flight reservations share the existing
  MaxCachedModelClients bound; a new key at capacity fails closed.
- The factory executes outside the cache lock. Same-key callers share one pending
  completion, but retain their own normalized selection reason and cancellation
  token. Factory failure releases the reservation; it is not cached as a client.
- Caller cancellation does not cancel a shared synchronous factory or destroy a
  transport another caller may use. The provider owns successful initialization
  until shutdown, even if the initiating caller cancels. Waiters may cancel
  independently and must not receive a context after observing cancellation.
- Dispose atomically closes admission, removes pending/published entries, and
  rejects pending waiters. Existing and late returned transports are disposed
  exactly once by their respective owner, outside the cache lock. Cleanup and
  logger failures cannot reopen admission or replace the shutdown result.
- Route admission is checked before catalog access, after catalog completion,
  before fallback logging and after route logging. A logger closing the provider
  cannot cause a disposed context to be returned after that callback.
  A live catalog retains cancellation reporting, including the original exception
  identity. A pre-cancelled live call may therefore enter that catalog; it cannot
  construct a client after the catalog returns or attempts fallback. Closed
  providers never enter the catalog. A live catalog ignoring its token can still
  delay its caller; this repair does not force cancellation of catalog work.

The factory API is synchronous and has no cancellation contract. Its owning
caller can still be blocked inside that callback; this change neither forcibly
aborts it nor creates an unbounded detached-thread workaround. A permanently
stuck factory retains its reservation while the provider is live. Only keys and
transports are bounded here, not arbitrary external callers. Same-key recursive
synchronous waits on one's own creation are not a supported factory behavior.
Already-admitted contexts are not per-call lifetime leases; shutdown may dispose
them after handout. This is not remote cancellation, distributed fencing or
provider execution/charging acknowledgement.

## Verification

Failure-first tests cover blocked construction/shutdown, prompt same-key joins
and caller cancellation, cache hits/capacity under a blocked factory, shared
success/failure and retry, reentrant shutdown/cleanup failures, route admission
and logging boundaries. Every test-owned gate is released and tasks are joined
on failure. The real SemanticKernel/OpenAI adapter is exercised with an in-memory
HttpMessageHandler: shutdown from the actual kernel factory's handler callback
must cause zero HTTP dispatch and exactly-once late handler disposal; live
controls must complete. No remote service or shell is used by these new tests.

The existing provider tests and logging-boundary suite remain unchanged and are
included with all prior 3,337 regression identities/outcomes/project assignments.
Release/whitespace, nine unchanged repository Gates and the NuGet direct plus
transitive audit remain required. Cached audit results do not prove advisory
feed freshness. The public provider/factory/context contracts, real SDK/factory
transport setup, model catalog/router, consumers, cache option and Replay tuple
are unchanged.

Reference basis: pinned .NET runtime v10.0.0 TaskCompletionSource and SemaphoreSlim
source receipts for shared task completion and asynchronous waiter continuations;
no upstream implementation copied. This does not claim hosted or live acceptance.

Scoped conclusion only after verification:
`repository/local contract passed; live production acceptance pending`.
Overall historical failures and live production acceptance remain unresolved.
