# Git worktree probe admission

`IGitTool.IsRepositoryAsync` probes whether the requested directory is inside a Git
worktree. A successful `git rev-parse --is-inside-work-tree` process is not itself
an affirmative answer: Git can return `false` with exit code zero, including when
run inside the repository's metadata directory.

## Admission contract

Return `true` only when all of the following hold:

- Command status is successful and its exit code is exactly zero.
- Standard error is exactly empty, not null or whitespace.
- Standard output is exactly `true`, `true` plus LF, or `true` plus CRLF.

Missing capture, `false`, unexpected casing, extra lines, leading/trailing
whitespace, a BOM, NUL or a truncation marker cannot authorize worktree behavior.
Do not use a broad `Trim()` to turn malformed output into affirmative evidence.
Cancellation and backend exceptions retain their existing propagation behavior;
the probe does not retry, mutate the repository or convert failure into success.
The command, hardened environment profile, caller interfaces and Replay tuple are
unchanged. Workspace and orchestration callers still apply their separate safety,
identity, locking and mutation checks; this probe does not replace those checks.

## Reproduction and regression coverage

The scoped tests exercise the public GitTool method with malformed output,
diagnostic-bearing results, invalid exit codes, non-success statuses, exact true
controls and cancellation. Native tests use the production ProcessRunner with a
15-second command deadline and an 8192-character capture cap:

- The existing repository root and a nested source directory report true.
- The discovered existing metadata directory reports false with exit zero.
- A process-only `core.bare=true` override from that metadata directory also
  reports false. This is not a newly created bare repository fixture.

Native preconditions are asserted before the public-method result. The fixture
admits only its read-only probe/discovery commands; it does not create or delete
Git metadata, objects, indexes, config files or checkouts. The initial bare
fixture incorrectly used the real worktree as its working directory, where the
configuration override alone still reported true. The retained correction only
selects the existing metadata directory for that case; expected values and
assertions were not weakened. The corrected test bytes are frozen for RED/GREEN.

Git's first-party `git-rev-parse` documentation specifies the true/false output
contract for `--is-inside-work-tree`. Native reproduction is independent of the
documentation and does not establish race freedom or live production acceptance.

Scoped conclusion after the associated Gates pass:
`repository/local contract passed; live production acceptance pending`.
The full production goal has additional unresolved Gates and live acceptance.
