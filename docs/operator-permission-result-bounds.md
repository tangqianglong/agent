# Operator permission result cardinality

The isolated command-approval operator SQL admission path now bounds the application rows
retained for result sets with an **existing exact-cardinality contract**:

| Result set | Maximum retained rows |
| --- | --- |
| Database effective-role tokens | Two: `public` and the documented operator role |
| Server effective-role tokens, supported engine | One: `public` |
| Server effective-role tokens, unsupported server-token scan | Zero |
| Permission rule results | Exact length of the existing engine-specific permission manifest |

The SQL query and permission manifest are unchanged. The permission reader and validator
use the same manifest-selection helper. Missing rows, reordered/duplicated/tampered tuples,
invalid grants and forbidden roles still reach the existing fail-closed validators.

## Reject, do not silently truncate

After retaining the expected maximum, the reader must perform one more `ReadAsync` to
establish end-of-set. If another row exists, admission throws a contract failure **before
accessing any value in that excess row**, and makes no further explicit reads in that
collector. It never returns an accepted prefix or silently discards additional permissions.
A later read failure after exactly the expected rows is not treated as successful EOF.
The original cancellation token is forwarded on every read and checked immediately before
and after the awaited read, including EOF and the first excess row.

Only role and fixed permission-rule results use this collector. Database/login principal
impersonation scans, metadata visibility and elevated-server-permission checks retain their
original loops. In particular, there is **no arbitrary row cap on legitimate principal
scans**. If an earlier role/rule contract already fails, startup rejects rather than skipping
that failure and continuing toward admission.

## Resource and validation boundaries

The bound is on the number of application-materialized role/rule records, not their total
byte size, provider buffers, all direct calls to internal manifest-validation helpers, or SQL
server work. One provider field can still allocate before parsing. The current diagnostic
collector continues to bound retained messages independently.

Reader and command ownership remains with the existing `await using` scopes. The collector
does not dispose a caller-owned reader, cancel a shared command, retry, or detach work.
Provider cleanup can still consume unread protocol data or exceed a cooperative timeout;
this change does not promise hard network termination. Existing command and whole-startup
deadlines are unchanged.

Regression cases exercise the exact production collectors through a deterministic
`DbDataReader` contract double and real generated permission manifests, including first
excess row, infinite-row sentinel, nullable fields, late provider failures, cancellation and
unchanged validator rejection. They do **not** prove live SQL Server admission or provider
cleanup timing. The existing Windows TLS failures and live production acceptance remain open.

**repository/local contract NOT passed; live production acceptance pending**
