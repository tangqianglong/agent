# PostgreSQL password-file admission

## Model-file boundary

`SensitiveFilePolicy` rejects the exact basenames `.pgpass` and `pgpass.conf`,
case-insensitively, at any depth under an admitted project. This reuses the
existing shared filename denial rather than adding a content parser or relying
on an allowlist, file extension, or a previously readable index entry.

PostgreSQL libpq documents `.pgpass` in the Unix home directory and
`%APPDATA%\postgresql\pgpass.conf` on Windows. Its records are colon-delimited
`hostname:port:database:username:password` values. A real record need not contain
any literal key such as `password`, so the existing content-marker heuristic
alone cannot reliably identify it.

Primary reference: [PostgreSQL 18: The Password File](https://www.postgresql.org/docs/18/libpq-pgpass.html).

For the model-facing tools:

- FileTool rejects reads and content hashes with `UnauthorizedAccessException`
  and omits these names from file listings.
- Developer read and range-read reject them before physical content admission;
  search and listing omit them. A broad `AllowedPaths` pattern or stale
  `IsSensitive = false` index entry does not override the explicit denial.
- Rejected reads do not populate `DeveloperToolSession.ReadFiles` or mutate the
  file. Existing containment, size, decoding, sensitive-directory and
  content-marker checks are unchanged.

The normal ProjectIndexer already omits these default names through its
extension selection. The regression preserves that behavior; it is not evidence
of a newly repaired indexing leak. Existing shared-policy consumers inherit the
new exact names, but this change does not claim every consumer has independent
end-to-end coverage.

## Regression contract

`PostgreSqlPasswordFileAdmissionTests` uses only synthetic values and an
`.invalid` hostname. It covers standard and nested names, case variations and
both relative-path separators; FileTool read/hash/list; and Developer
read/range/search/list with an allowlist, a readable index, or both. It checks
that file bytes remain unchanged and successful-read bookkeeping is not granted
on rejection. Public-prose examples with near names remain accessible.

The 78 frozen cases include 10 preservation controls and 68 original-source
failures (60 explicit tool-boundary exposures and 8 direct policy failures).
No PostgreSQL connection, actual account, home-directory credential read,
provider request, command execution, or copied developer workspace is needed.

## Limits and operational guidance

This is a standard-filename defense, not general secret detection or DLP.
PostgreSQL permits `passfile` and `PGPASSFILE` to select arbitrary filenames;
those overrides, renamed copies, unknown secret formats and previously leaked
content are not comprehensively covered by this fix. The positive near-name
fixtures contain public prose, not renamed credentials.

Keep production credentials outside Agent-readable workspaces. Do not depend on
this filename rule to make arbitrary files or tool execution safe. It neither
changes the Replay tuple nor grants production acceptance. Repository-wide
known failures and real deployment/provider acceptance remain separate gates.
