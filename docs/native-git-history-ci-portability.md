# Native Git history portability in mandatory CI

## Defect and scope

The mandatory `test-build-scan` checkout used the pinned checkout action's default
fetch depth of one. The existing commit-message native tests require `HEAD~1`;
the ancestry native tests previously assumed `HEAD~2`. Those preconditions are
not satisfied by a depth-one checkout. Increasing depth alone is insufficient:
a synthetic PR merge can have root main as its first parent, so `HEAD~2` may not
exist even though another parent has usable ancestry.

Only the existing mandatory checkout gains `fetch-depth: 3`. Its immutable action
SHA, default event ref and `persist-credentials: false` remain unchanged. Other
jobs, permissions, restore/audit settings and the mandatory unfiltered full
solution test command with SQL integration remain unchanged. There is no extra
checkout, unbounded depth, ref override or test exclusion.

## Test-only bounded discovery

`NativeGitHistoryFixture` is not production execution policy. It reads the native
repository without writing objects, refs, config, index or shallow metadata:

1. Resolve `HEAD` to a full commit object ID.
2. Read its parent row with `rev-list --parents --max-count=1 <id> --`.
3. Inspect at most sixteen HEAD parents in order. A valid no-parent row permits
   trying the next parent. Missing, diagnostic or malformed evidence aborts;
   it must not silently fall back to another branch.
4. Select an actual parent/grandparent edge and verify the grandparent using
   `rev-parse --verify <id>^{commit}`, requiring exactly the same object ID.

Every row is a single newline-terminated line, at most 8192 characters. Reads
require successful status, exit zero and exactly empty, non-null stderr.
IDs are canonical nonzero lowercase full SHA-1 or SHA-256, with consistent lengths.
Rows must identify the requested child and contain no duplicate, self or
HEAD-cycle parent edges. Parent rows also have the sixteen-parent limit.
Discovery uses at most nineteen reads (eighteen for all-root HEAD parents), not a
graph-wide history walk. A linked fifteen-second deadline and `WaitAsync` bound
waiting even when an injected read delegate ignores cancellation. The real native
backend uses the existing sanitized Git environment and cancellable ProcessRunner.
The helper cannot terminate arbitrary uncooperative external delegates itself.

A missing two-edge path is an explicit fixture failure, never a skip. The five
existing ancestry graph cases now use semantic `head`/`parent`/`grandparent`
labels. Their expected outcomes, native merge-base oracle and production-policy
assertions are unchanged. The commit-message tests, production GitTool, canonical
capability policy, callers, environment policy and Replay tuple are unchanged.

## Evidence and limits (2026-09-11)

The legacy first-parent algorithm was retained for a real RED phase. The controlled
graph backend implements both legacy and repaired queries, including faithful
first-parent traversal; PR failures are not unsupported-query artifacts.

- New fixture/checkout suite: 94 cases; RED 58 failed / 36 passed; same frozen
  tests GREEN 94 passed.
- Adapted ancestry suite: all 59 cases passed before and after the repair.
- Cases cover linear SHA-1/SHA-256 paths, CRLF, root-first PR shapes, missing or
  shallow-boundary history, bounded parent counts, malformed/diagnostic responses,
  cancellation, actual native ancestor edges and actual native no-parent boundaries.
- The native root/boundary control uses a read-only, timeout/output-bounded Git
  root query. In a shallow checkout it can find a shallow boundary rather than a
  natural root. This control query is separate from the nineteen-read discovery
  algorithm; it is not a constant-time graph traversal guarantee.
- A repository contract test requires the exact bounded checkout step and exact
  mandatory full-solution SQL test step, with no skip/filter/continue-on-error.

No synthetic repository, Git-object fixture, shallow metadata or new checkout was
created. Controlled graph tests plus existing native history are not hosted shallow
push/PR execution evidence. Live GitHub CI execution is still pending; the previous
published SHA's only snapshot showed billing failure before test steps executed.
Full SQL, provider, identity, signing, registry and deployment acceptance remain
pending. Historical unrelated failures are not cured by this scoped repair.

Scoped conclusion: **repository/local contract passed; live production acceptance pending**.
Overall goal: **repository/local contract NOT passed; live production acceptance pending**.

## First-party references

- [Pinned checkout input definitions](https://github.com/actions/checkout/blob/3d3c42e5aac5ba805825da76410c181273ba90b1/action.yml)
  specify a default depth of one; zero requests all history.
- [Git rev-list documentation](https://git-scm.com/docs/git-rev-list) describes
  parent output and commit output limits. Output limits are not a blanket claim
  that graph traversal has constant computational cost.
