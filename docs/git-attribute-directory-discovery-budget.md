# Git attribute directory discovery budget

## Production gap

The working-tree attribute scan counted a directory when it was popped for
scanning, but first pushed every eligible child of its parent. A wide directory
could therefore grow the pending stack beyond the captured directory limit
before rejection. Child enumeration also lacked cancellation checks.

## Boundary

Discovery now checks the sum of visited and already pending directories before
adding another eligible child. At the limit it rejects without pushing that
child; the first over-limit eligible entry is detection evidence. Arithmetic is
wide, and a fresh stack remains owned by each working-tree scan. This bounds
pending eligible path entries by the configured directory allowance, rather
than allocating all children before enforcing that allowance.

The existing root count and raw captured policy values are preserved, including
nonpositive root rejection and exact-limit admission. Case-insensitive `.git`
names and entries rejected by the existing link/type check are still excluded
before budget accounting. They do not newly consume directory allowance.
Within an admitted static tree, child order and LIFO traversal are unchanged.
Over-budget trees can reject earlier than reaching a different failure in an
already queued child; failure precedence for such rejected trees is not promised.

Cancellation is checked before and after each enumeration MoveNext, including
EOF, and before scheduling a candidate. Enumerators are disposed on success,
limit rejection, cancellation and I/O failure. Existing enumeration/access
errors still reach the public repository-safety fail-closed handler.

## Limits, not a filesystem snapshot

This is not a global smaller option ceiling, a bound on bytes in path strings,
constant-space traversal, or an atomic filesystem identity/content/link check.
It does not count every excluded entry or bound their total number without
cancellation. It cannot interrupt an already-blocked synchronous MoveNext or
bound native enumeration read-ahead. A later filesystem mutation or Git command
remains outside this scan's snapshot guarantees.

Attribute-file actual byte budgets and cancellation from the preceding repair
are retained. Public constructors, captured policy custody, path/marker checks,
UTF-8/BOM/driver rules, Git query/protocol/environment and mutation authority
remain unchanged. Replay remains:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

## Evidence

A mechanical private-helper extraction retains the old unbounded queue behavior
and first runs inherited attribute controls. New tests then freeze and run RED
on that documented seam-only baseline, followed by identical GREEN after the
behavioral repair. This is not RED against the pristine parent.

Deterministic enumerable probes use tiny owned directories and finite counts or
escape guards; repeated existing paths represent scheduling slots, not a claim
of a native million-directory race. Checks cover pending backlog, detection
bounds, exact limits, cancellation, excluded entries, iterator disposal,
enumeration failures, ordering and raw large limits. Tiny public repository
fixtures retain the real scan path with exact fake read-only Git queries.
No real Git/SQL/remote fixture commands or repository copies are used.

Round685 raw TRX and validation records are authoritative for final counts.
Inherited regression outcomes, unchanged Gates and direct/transitive NuGet
audit remain required. Cached advisory data does not attest feed freshness.

## Primary references

Bounded direct HTTPS observations are recorded for the official .NET directory
enumeration documentation and runtime FileSystemEnumerableFactory source.
They provide deferred-enumeration and directory-filtering context, not an
assertion of an equivalent pending-stack limit. Empty web-tool results were
not treated as evidence. No upstream implementation was imported, full body
retained, or latest/pinned upstream revision claimed.

- [Directory enumeration](https://learn.microsoft.com/en-us/dotnet/api/system.io.directory.enumeratedirectories?view=net-10.0)
- [Runtime directory filtering](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/Enumeration/FileSystemEnumerableFactory.cs)

After recorded checks pass, scoped conclusion:
`repository/local contract passed; live production acceptance pending`.
Overall goal remains:
`repository/local contract NOT passed; live production acceptance pending`.
