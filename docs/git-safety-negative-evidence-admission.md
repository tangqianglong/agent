# Git safety: negative evidence must be trustworthy

Repository safety admission can authorize subsequent workspace/checkout operations. A missing
reserved marker and a no-match attribute scan are separate negative observations, not defaults
that may be inferred from absent or contradictory command output.

## Reserved marker in HEAD

The existing read-only `ls-tree -z --name-only HEAD -- :(top,literal).coding-agent-workspace.json`
query is unchanged. A listing can establish absence only when its result is non-null, status is
`Succeeded`, exit code is zero, stdout is non-null and stderr is exactly empty. After those
checks, only exactly empty stdout means the reserved marker was not listed. Any nonempty output,
including malformed/NUL/whitespace-only output, remains rejected rather than normalized away.

Previously, `IsSuccess` together with `string.IsNullOrEmpty(stdout)` could let a null capture or
contradictory successful result pass this gate. The regression fixture demonstrates that a
subsequent clean-looking grep could then return overall safety success without trusted marker
absence evidence. Invalid successful evidence now yields a rejected result before downstream
scans or queries. Existing non-success marker results retain their exact original object,
status, exit code, diagnostics and duration; no retry or success fallback is added.

## Final attribute evidence and caller cancellation

The inherited no-match rule is unchanged: only `Failed`, exit one, and exactly empty stdout and
stderr can establish a clean attribute scan. Diagnostic-bearing exit one is still not safe;
successful grep results remain rejected. Other inherited result handling is unchanged. A null
grep result now returns a deterministic rejection instead of throwing `NullReferenceException`.

Caller cancellation is checked immediately after the marker observation and before/after final
grep. Cancellation after an observation wins before its result is interpreted, including null,
matching, nonmatching and failed responses. In particular, a clean-looking no-match result cannot
produce safety admission when the caller was cancelled during that observation. This is not an
independent deadline or an atomic guarantee against cancellation arriving after the final check.

## Verification and limits

New tests invoke the real public GitTool through a scripted shell, checking exact read-only
arguments, authorized environment, working directory, cancellation-token forwarding and the
point where execution stops. They cover incoherent marker evidence, exact preservation of failed
marker results, nonempty listings, final-result controls, and cancellation at both observations.
The failure-first test file is frozen before production changes. Existing tests remain unchanged.

Fixtures create only uniquely owned empty non-Git directories in the existing configured TEMP.
Absolute containment is checked before deleting exact empty directories nonrecursively. No new
Git repository, metadata lock, branch, worktree, native mutation or checkout is created. Separate
native read-only existing-checkout controls observe marker absence, a NUL-terminated README
listing and failure for a nonexistent tree object. These are not live deployment evidence.

This change does not modify path/ref/object/worktree/branch parsing, working-tree traversal,
commands, environment, mutation authority, custody backends or the Replay tuple. It does not
prove atomic snapshots, complete transport capture, HEAD existence recovery, physical custody,
symlink containment or independent command deadlines. No observed error is treated as absence.
NuGet direct/transitive vulnerability audit remains required; cached findings do not establish
vulnerability-feed freshness. Historical overall failures and live acceptance remain unresolved.

After this scoped contract is verified: **repository/local contract passed; live production acceptance pending**.
The full repository/production goal must not be declared complete on these selected tests alone.

## Primary references

- [Git ls-tree documentation](https://git-scm.com/docs/git-ls-tree).
- [Git v2.51.0 ls-tree implementation](https://github.com/git/git/blob/v2.51.0/builtin/ls-tree.c).

Round650 records bounded in-memory retrieval hashes and native read-only observations. The
fixed implementation reference is not a claim about the latest Git release.
