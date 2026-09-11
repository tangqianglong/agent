# Git path evidence admission

Four GitTool path reads affect repository identification, safety scanning, or selection of
worktree-specific lock paths: `GetRepositoryRootAsync`, the root/common-directory reads in
`ValidateRepositorySafetyAsync`, and `AcquireWorktreeCustodyAsync`'s git-directory observation.
Their shared admission contract does not change the Git commands or the custody backend.

## Why path normalization is security-sensitive

A relative common directory may start with a space. Trimming ` metadata` into `metadata`
changes the directory whose `info/attributes` is checked. A clean-looking scan of the wrong
path can miss filter/merge-driver configuration. A regression test creates unsafe attributes
in an exactly owned leading-space fixture and requires the actual scanner to reject it.

Plausible path text is also insufficient when command status, exit code, or streams disagree.
All four observations require a non-null result, `Succeeded`, exit zero, non-null stdout and
exactly empty stderr. Invalid observations stop before downstream safety queries or the second
custody authority check. Failed scan commands retain their non-success outcomes; null or
contradictory successful observations are rejected. The public root reader returns null;
custody discovery throws its existing unavailable exception. Invalid path conversion is
handled as failed admission, not a usable fallback to the process working directory.

## Path data, framing and resolution

The existing `rev-parse` path forms print raw path data with a final newline. Remove at most
one optional final LF; on Windows, one CRLF is also accepted. Do not call `Trim()` and do not
reuse the branch-name parser. POSIX CR/LF characters can be filename data; in particular, a
POSIX path ending in CR followed by Git's LF must keep its CR. Tests distinguish these rules
from Windows invalid path characters. Their POSIX branches are not live Linux evidence when
only executed on Windows.

Paths must pass the platform's invalid-path-character check. Root and worktree git-directory
observations must be fully qualified before `Path.GetFullPath` canonicalization. Only the
common-directory observation may be relative, and then it is resolved against the observed
repository root, not the agent process's current directory. Partially rooted Windows forms
are rejected rather than completed using ambient drive state. Existing blank-path rejection
is preserved. Legitimate whitespace components and Unicode are not normalized away.

Caller cancellation is checked before/after observations and forwarded to the original shell
queries. Existing authority checks remain around custody discovery; this parser neither grants
a mutation lease nor replaces the custody backend's fencing/locking behavior.

## Verification boundaries

New tests call the real GitTool through a fake shell and assert authorized read-only commands,
working directory, token forwarding and early-stop behavior. Custody tests use an authority
sentinel that always stops at the second check, before any custody process or lock is started.
New filesystem fixtures are empty, non-Git, uniquely owned directories in the already configured
TEMP location. Cleanup checks absolute containment and removes only exact owned files and
nonrecursive empty directories. No new Git repository, branch or worktree mutation is needed.
Three separate native read-only probes observe path outputs in the existing checkout.

This contract does not prove an atomic/complete snapshot, path containment, symlink custody,
independent execution deadline, common-directory existence, or arbitrary stdout integrity.
Optional terminators retain existing complete-output compatibility; path syntax alone cannot
distinguish every noisy output from a legitimate POSIX filename. Transport completeness and
physical custody remain separate requirements. No mutation implementation, global ref policy,
Replay tuple or inherited test is changed. NuGet direct/transitive vulnerability audit remains
required; cached audit results do not prove feed freshness.

Scoped conclusion after verification: **repository/local contract passed; live production acceptance pending**.
Historical overall failures and live production acceptance remain unresolved.

## Primary evidence

- [Git rev-parse documentation](https://git-scm.com/docs/git-rev-parse).
- [Git v2.51.0 rev-parse implementation](https://github.com/git/git/blob/v2.51.0/builtin/rev-parse.c),
  including `print_path`, `--show-toplevel`, `--absolute-git-dir` and `--git-common-dir`.

Round649 records bounded in-memory HTTPS retrieval hashes and snippets. The web tool did not
return usable content. These references are not a claim about the latest Git release.
