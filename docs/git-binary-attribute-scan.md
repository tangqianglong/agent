# Git binary attribute scan admission

## Fail-closed HEAD inspection

Repository safety validation scans HEAD attribute blobs before operations that may
check out content or invoke merge drivers. The grep scan must not exclude a blob
merely because it contains a NUL byte. Git can still recognize a named `filter` or
`merge` attribute in those bytes.

The HEAD scan uses `git grep -a -n -E ... HEAD -- .gitattributes
:(glob)**/.gitattributes`. The `-a` flag processes binary input as text rather than
silently skipping it with `-I`. It does not enable textconv or external drivers.
The existing expression, root and nested attribute pathspecs, raw HEAD input,
command environment, capability policy and result classification remain unchanged.
No production `--no-index` capability is added. Commit pathname, result-framing and
existing-directory admission checks remain unchanged, as does the Replay tuple.

A matching driver is rejected even when it appears before, after, or on the same
line as a NUL byte. NUL alone is not a driver: binary input without filter/merge
matches retains the existing no-match behavior. Plain-text driver rejection is
also retained.

## Regression evidence and limits

The frozen regression suite has 22 cases:

- 12 named filter/merge inputs: three NUL placements, each with LF and CRLF.
- Four plain-text driver controls across both attributes and line endings.
- Six binary inputs with a `text` rule but no filter/merge driver.

Each driver case first runs real read-only `git check-attr` against a tiny external
attributes file, establishing that Git recognizes the driver in the exact bytes.
Real `git grep -I` skips the binary input with no-match exit code 1, whereas `-a`
finds the driver with exit code 0. The public ValidateRepositorySafetyAsync adapter
then runs that same grep binary flag and regex on the same file bytes.

The adapter substitutes `--no-index` file input for HEAD blob input. This preserves
the binary-matching contract without installing a Git object, index, repository,
checkout or driver. It is not an end-to-end native HEAD-tree acceptance test; the
existing repository-safety tests provide separate HEAD/pathspec regression coverage.
The production capability policy continues to deny `--no-index`.

Only read-only Git is physically dispatched by the new fixture. Synthetic root,
marker and common-directory responses isolate the public HEAD scan from the real
working tree. A tiny owned directory and CreateNew-owned file use the existing
TEMP root. Cleanup verifies containment, non-link identity, exact file bytes and
exclusive directory contents before removing only that file and the empty
fixture directory, never recursively. User files and Git metadata are not deleted.

Before the production edit, all native fixture preconditions passed. The frozen
public suite produced 10 passes and 12 false-safe admission failures; no compile or
fixture-oracle correction was needed. Same-frozen GREEN, related tests, Gates and
NuGet direct/transitive audit evidence are recorded in the round614 report.

This repair does not prove that every Git attribute syntax/configuration case is
covered by the existing regex. It does not close repository/configuration races,
path custody gaps, exit-status classification concerns, or other inherited
production-acceptance requirements. No atomic snapshot or live acceptance claim.

References: first-party Git Documentation/git-grep.adoc (`-a`, `-I`, input modes)
and Documentation/gitattributes.adoc. Verified bounded HTTPS content-hash receipts
are in the classified round614 evidence. The moving upstream branch is not claimed
to be an immutable release or the latest version. NUL behavior is native-test
observed, not inferred from prose documentation.

Scoped validation status is recorded in the round614 report.
Overall: repository/local contract NOT passed; live production acceptance pending.
