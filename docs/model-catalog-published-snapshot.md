# Published model catalog snapshot integrity

`OpenAIModelCatalogService` shares one cached `OpenAIModelCatalog` record among
callers and concurrent refresh waiters. `AgentChatCompletionProvider` subsequently
routes using the snapshot's `Models` list. A read-only interface alone does not
prevent callers from mutating an underlying array or dictionary.

## Publication contract

The service publishes its normalized model IDs through an immutable list and its
role previews through an immutable dictionary with ordinal, case-insensitive keys.
Ordinary generic and non-generic collection writes cannot change the shared
snapshot. The service does not publish a builder or a mutable backing collection.
This also covers standard `ICollection.SyncRoot` aliases when that interface is
exposed, including the role dictionary's key and value views. Merely wrapping a
mutable collection in a read-only view is insufficient if a synchronization view
can still return writable backing state.

A caller may create its own mutable copies or a new record using a `with`
expression. Those caller-owned objects do not replace or mutate the service cache.
This contract applies to snapshots published by this service; it does not change
the public record's constructors or enforce immutability on arbitrary records
constructed elsewhere. Reflection and unsafe memory access are out of scope.

## Preserved behavior

- Model ID validation, maximum entry count, normalization, case-insensitive
  deduplication, and sorted list order are unchanged.
- Role keys remain case-insensitive; selection and routing policies are unchanged.
- JSON still contains a model array and a role object. Dictionary property order
  is not a contract.
- Cache hits and shared refresh waiters still reuse the same record. Refresh,
  UTC-based expiry, cancellation, timeout, disposal, and fallback behavior are
  unchanged. This change does not repair clock rollback/freshness behavior.
- Public signatures, credentials, dependencies/lock files, and Replay tuple are
  unchanged. No new package or network operation is required for publication.

## Regression evidence

`OpenAIModelCatalogSnapshotTests` contains 35 cases exercising collection writes,
subsequent provider routing, shared waiters, independent copies, normalization,
serialization, cancellation, disposal, and the maximum catalog size.
`OpenAIModelCatalogAliasSurfaceTests` adds four synchronization-view cases.
Both test sources were frozen and run against the original implementation before
changing production code: 11 passed and 28 failed across all 39 cases, with none
skipped. Three failures demonstrated routing to an unadvertised synthetic model
through a caller-mutated cached list; four demonstrated synchronization aliases.

The tests use an in-memory HTTP handler and a recording kernel factory, not a
remote attacker or a live completion provider. They establish a local collection
ownership/integrity failure, not a demonstrated remote exploit. Identical frozen
tests pass after the fix. The selected catalog/router/provider unit regressions
pass 201/201 (including those 39), and endpoint regressions pass 5/5. Release build,
format verification, nine static Gates, and the 23-project direct/transitive
cached-assets vulnerability audit pass. Audit-data freshness is not independently
attested. Known independent failures are not waived.

Overall acceptance remains: repository/local contract NOT passed; live production
acceptance pending. Local snapshot tests alone cannot establish production
acceptance.
