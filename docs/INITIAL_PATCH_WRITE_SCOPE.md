# Initial patch write-scope admission

## Production boundary

PatchApplier is used by AgentOrchestrator for ordinary and repair changes and by SourceIntegrationCoordinator for durable apply/rollback. IReadOnlyCollection<string> restricts the callee interface; it does not make caller-owned lists/arrays immutable. Previously both entry paths first authorized their inputs after awaiting the mutation lease. A callback could broaden the caller collection during that wait and allow an operation that was outside the initial scope. Compatibility mode could also complete an authorized earlier patch before discovering a later unauthorized patch.

After the existing preparation budgets freeze FilePatch inputs, every input path now passes the existing NormalizeRelative and GlobMatcher rules synchronously, before the first await, path-validator resolution, physical observation, manifest processing or durable dispatch. The complete set is checked before any compatibility patch begins. Every operation is covered, including create/update/delete, repeated/intermediate edits and create-delete net no-ops. Both ordinary overloads and both patch-set phases use this admission.

An initially unauthorized input throws UnauthorizedAccessException with a content/path-free entry message. It cannot become authorized by broadening AllowedPaths inside an awaited lease callback. A later invalid/unauthorized member cannot cause a valid prefix to start. No new configuration, glob semantics, durable action identity, handler/schema, Replay tuple, manifest ordering or recovery format is introduced.

## Revocation and concurrency limitations

This is an additional complete-input admission pass, NOT snapshot-only authorization. All existing per-entry checks against the caller's live collection remain after their lease awaits. A list cleared or narrowed at those awaits must still reject; do not replace these checks with a permanently granted scope snapshot.

The caller must keep input construction synchronized. The synchronous preflight is not an atomic cross-thread collection snapshot, protection against arbitrary malicious in-process enumerable code, or a distributed authorization/revocation protocol. Existing code does not promise revocation observation at every later filesystem syscall or inside every durable-executor substep. A grant/revoke that changes and changes back between observations is not detected. Path containment, lease fencing, physical-state checks and conditional compensation remain separate required defenses. Do not describe this as filesystem CAS, OS-level no-follow, an atomic whole-set transaction, or complete production acceptance.

The preparation byte/count limits from the existing ordinary/whole-set contracts stay intact. This pass adds bounded-input path matching work, but is not a new aggregate pattern-count or global CPU budget. Do not claim that the allowed-path collection is included in the patch payload budget.

## Verification

InitialPatchWriteScopeTests exercise real file fixtures with a genuinely asynchronous lease callback and all six entry/phase combinations. Coverage includes mutable list/array/read-only-wrapper grants, preserved post-await scope revocation, authorized literal/glob create/update/delete, unauthorized later members across patch boundaries, malformed paths, net no-op edits, cancellation, unleased validator callbacks and the actual production DI descriptor. A tracking durable executor performs real local writes at the dispatch seam; this is not SQL journal, Linux filesystem or live distributed deployment acceptance.

The inherited whole-set allocation class measures process-wide GC.GetTotalAllocatedBytes and therefore runs in a nonparallel xUnit collection, like the ordinary preparation/physical-observation allocation classes. Its existing 1,048,576-byte ceiling, operation body and all assertions remain unchanged. The full parallel suite initially exposed cross-test measurement contamination; that failed run is retained separately from post-isolation results. This isolation does not change production scheduling or globally disable test parallelism, and it does not turn cumulative managed allocations into a peak/RSS measurement.

Baseline and final TRX evidence lives beneath the classified archive in gate-and-test-evidence/round460-initial-patch-write-scope-20260907. No changes to locks or test failure policy are authorized by this contract.

repository/local contract NOT passed; live production acceptance pending
