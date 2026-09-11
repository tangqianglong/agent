# Project memory lifetime

## Local contract

The built-in `IProjectMemory` registration is scoped, not singleton. The job
manager resolves the orchestrator inside its execution scope; the HTTP controller
uses the request scope. A project index therefore belongs to that run/request
scope rather than accumulating for every historical source path in the host.
Repeated resolution inside one scope returns the same memory. Different scopes
have independent entries even when their original project keys are identical.
This is lifecycle isolation, not an authorization boundary for arbitrary custom
providers or multiple tenants deliberately sharing a scope.

`InMemoryProjectMemory` implements `IDisposable`. The DI scope owns its disposal;
direct users must dispose their own instance. Reads, writes and disposal share
one synchronization lock. Disposal closes admission and clears cached references
under that lock, is idempotent, and prevents concurrent or subsequent writes from
repopulating the closed store. Reads and writes admitted after disposal throw
`ObjectDisposedException`, ahead of caller cancellation. An operation that wins
the lock before disposal may finish normally. Cancellation observed at admission
throws with the caller token and does not replace an entry or poison the store.

Scope validation can reject root resolution and captive singleton dependencies;
custom hosts must enable it and create/dispose appropriate scopes. Resolving
scoped memory from a root provider with validation disabled, retaining a live
scope indefinitely, or manually keeping an undisposed instance can still cause
long-lived retention. This change does not impose a per-scope entry/byte quota.

## Preserved behavior and limits

- `IProjectMemory.SetAsync` and `GetAsync` signatures are unchanged. Same-scope
  replacement and lookup use the existing `Path.GetFullPath` and case-insensitive
  comparer. This change makes no new filesystem-case or symlink identity claim.
- The original project key may differ from `ProjectIndex.ProjectPath`: the
  orchestrator builds the index from its isolated workspace and stores it under
  the original source key. No equality restriction is introduced.
- The conversation-memory implementation and registration, project indexer,
  orchestrator, other service registrations, dependencies and Replay tuple are
  unchanged. Durable conversations are not changed into per-run state.
- Disposal releases this store's references; it does not mutate or zeroize a
  caller-owned index, force production garbage collection, or revoke references
  already returned to another component. No global RSS bound, forced interruption,
  or whole-process memory-leak elimination is claimed.

## Verification

Frozen failure-first tests cover DI lifetime and root/captive validation,
cross-scope same-key isolation, synchronous/asynchronous scope disposal,
independent live scopes, read/write revocation, cancellation, idempotent concurrent
disposal, racing operations, retained-handle graph reclamation, and preserved
lookup/workspace-key behavior. The old implementation fails 16 of 24 cases
(8 controls pass). Reclamation tests keep the provider, disposed scopes and memory
handles reachable, using isolated weak references plus test-only collection;
joined-operation dictionary checks independently verify cache reference release.
No source directories or files are created by these tests. They are local .NET
contracts, not a live deployment or long-duration RSS acceptance test.

The upstream .NET DI scope implementation was reviewed for scoped disposable
ownership and retained scope references (not copied):
https://github.com/dotnet/runtime/blob/main/src/libraries/Microsoft.Extensions.DependencyInjection/src/ServiceLookup/ServiceProviderEngineScope.cs

A successful scoped test result means only:
`repository/local contract passed; live production acceptance pending`.
Historical unresolved repository failures and all unperformed provider/hosted
acceptance remain outstanding; this change does not establish production acceptance.
