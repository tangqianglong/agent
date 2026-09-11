# Fail-closed admission of Git attribute inspection results

## Why successful exit status is insufficient

The commit admission boundary uses `git check-attr -z filter merge -- <paths>`
to decide whether a host-side Git mutation may invoke a configured external
filter or merge driver. Git can return exit code zero and complete `unspecified`
records when an attributes source could not be read. The read failure is reported
on stderr. Such records describe missing evidence, not an authoritative absence
of drivers.

`GitTool.CheckFiltersAsync` must therefore require all of the following before
admitting a commit operation:

- Completed `Succeeded` status and exit code exactly zero.
- Captured stderr exactly empty (not null, whitespace, a warning or a truncation
  marker). Even otherwise benign diagnostics make this safety evidence ambiguous.
- Non-null stdout containing the existing complete NUL-terminated protocol.
- Exactly one `filter` and one `merge` record per exact requested pathname,
  with only the existing ordinal `unspecified` or `unset` safe markers.

This applies to both `CommitAsync` overloads and `CreateCommitObjectAsync`.
Rejected or incomplete inspection evidence cannot authorize `add`, `read-tree`,
`write-tree`, `commit-tree`, or `commit`. Existing directory/path checks, leases,
command environment and capabilities, result coverage rules, and Replay remain
unchanged. The repository-safety grep exit-one contract is separate and unchanged.

## Regression evidence and limits

`GitCheckAttributeDiagnosticAdmissionTests` covers inconsistent success envelopes,
null captures, non-success statuses, valid diagnostic-free controls and all three
public commit entry points. Every physical mutation request is blocked by the
fixture, including positive admission controls.

Six Windows native cases use the actual production `ProcessRunner` and a tiny
CreateNew-owned external attributes file selected only for read-only test Git
invocations. Before locking, Git reports the configured driver plus a unique proof
attribute. With `FileShare.None`, Git reports success/exit zero, `unspecified`, and
stderr diagnostics. After releasing the handle, the same bytes report the driver
again. This is a native read-failure/recovery proof, not a synthetic warning alone.
Readable native controls cover safe absent/unset drivers and a rejected named driver.

Only the exact owned file is verified and removed; no ACL changes, directory
cleanup, driver execution, Git config/index/object writes, or new checkout is
required. The external attribute override adapts the input source for the test;
it does not relax the production environment. It does not establish worktree or
index fallback precedence, eliminate races after inspection, test other platforms'
read-failure behavior, or constitute live production acceptance.

Source context: Git's `attr.c`, `read_attr_from_file` and `warn_on_fopen_errors`;
independent native observations and SHA-256 reference receipts are retained with
the classified round620 local validation evidence. No latest-version claim.

Scoped conclusion requires the retained Gates; overall historical and live
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remains pending.
