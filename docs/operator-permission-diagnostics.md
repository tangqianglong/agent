# Operator SQL permission diagnostics

The isolated command-approval operator permission validator keeps at most **32 diagnostic
messages**, each at most **512 UTF-16 characters**, followed by one stable overflow marker.
Overflow never clears an earlier violation or permits startup. Small, ordinary diagnostics
retain their existing text; an oversized message explicitly ends with `[truncated]`.

Database-provided identity, role, and principal names are quoted with doubled apostrophes.
Their formatted content is bounded to **256 UTF-16 characters** before interpolation (plus
outer quotes). Control characters, Unicode format characters, and line/paragraph separators
are escaped, including CR/LF, terminal escape, and bidi controls. The complete retained
messages are sanitized as well, including scope and server-permission text. Truncation does
not split Unicode scalar values or generated escape sequences. This is a character budget,
not a UTF-8 byte budget; diagnostic strings are not machine-readable identity keys.

## Security checks are not truncated

All existing result-set shape, engine capability, role membership, permission tuple,
impersonation, metadata-visibility, and elevated-permission checks remain fail-closed.
The diagnostic collector consumes all inputs even after the report is full. Database/login
principal scans retain their original full enumeration: no arbitrary principal count limit,
no sampling, and no acceptance based on a truncated report. Late SQL/cancellation/protocol
errors still propagate to the existing startup policy. SQL text, permission rules, command
timeout60, and the separately enforced whole-startup deadline are unchanged.

The buffer itself bounds **retained diagnostics only**. The SQL reader separately rejects
excess role/rule rows under the [result-cardinality contract](operator-permission-result-bounds.md).
Neither bound limits provider allocation, field byte size, legitimate principal counts, or SQL
work. Direct internal manifest-validator calls are not a global allocation boundary. One row's
materialization and interpolation can still allocate before reaching the diagnostic buffer.
There is no new retry, detached validation, permission bypass, or global logging policy.

## Verification boundaries

Same-source regression cases exercise the actual manifest validators, identifier formatter,
collector overflow, Unicode boundaries, full enumeration and late exceptions. Principal-scan
cases call the extracted production row evaluator; they are not real SQL Server permission
admission tests. Existing SQL-dependent skips remain skips. This change does not resolve the
24 Windows TLS integration failures or connect the Node candidate to the main API.

Overall status remains **repository/local contract NOT passed; live production acceptance pending**.
Real SQL/GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR acceptance is still required.
