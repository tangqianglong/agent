# Commit-message recovery within the Git capability policy

## Defect and narrow repair

`GitTool.GetCommitMessageAsync` previously issued `git show -s --format=%B <revision>`.
The canonical command capability policy does not allow the `show` verb. The real
`ShellTool` hard-policy evaluator therefore rejected this request before backend
dispatch, and the public method returned `null` even for an existing valid commit.

That missing evidence prevents `AgentOrchestrator` from publishing or recovering
an approval candidate checkpoint. It also prevents the V2 candidate/integration
message identity checks in `AgentJobManager` from completing. Those callers must
continue to reject missing or mismatched evidence; they are not relaxed here.

The query is now `git log -1 --format=%B <revision> --`:

- `log` is already in the reviewed default and Production Worker allowlists.
- The supplied revision remains required to pass the existing 7-64 hex-character
  validation. There is no fallback to HEAD, symbolic refs, arbitrary options, or a
  second command on denial/failure.
- `-1` limits output to one commit; the terminating `--` separates revisions from
  paths. Reading a parent commit must not silently read HEAD instead.
- `%B` preserves the raw subject and body. The existing CRLF/CR-to-LF and trailing
  newline normalization is unchanged, as are all caller-side identity comparisons.
- The hardened Git environment, inherited-environment clearing, cancellation,
  executable kill switch, workspace containment and capability checks remain in
  the real public execution pipeline. `show` remains denied.

## Verification boundary

`GitCommitMessagePolicyRecoveryTests` freezes 40 tests before the repair:

- Default and exact Production Worker policy composition use real
  `GitTool -> ShellTool -> CommandHardPolicyEvaluator`, with a bounded recording
  backend for synthetic message/status cases.
- Four native cases read the existing HEAD and its first parent under both policy
  profiles. The production `ProcessRunner` proves that the former `show` query and
  revision-bounded `log` query produce identical nonempty raw messages, with exit
  zero and empty stderr. The original query is only a read-only test oracle, never
  a fallback or production-policy exception. The tested production backend accepts
  only the exact bounded `log` command.
- Native fixture code does not create/delete repositories, commits, refs, Git
  config, indexes or source checkouts. Each command has a 15-second timeout and a
  65,536-character capture bound. Existing hardened environment scratch ownership
  remains governed by the unchanged environment policy.
- Malformed revisions and the legacy `show` command remain undispatched. Kill
  switch, narrower capability and outside-workspace cases fail closed. Unsuccessful
  execution statuses produce no message and no retry; cancellation propagates.

Before repair: 21 failures and 19 passing controls. Failures comprise 14 lost-message
cases (including all four native cases), six unreachable terminal-result probes,
and one suppressed cancellation. All four native equivalence preconditions passed.
After the single query replacement: the same frozen 40 tests pass without a test
or assertion change. These are not 21 separate product defects.

Related gates retain the complete preceding three-TRX regression union and add
hard-policy and approval caller regressions. The V2 manager tests use controlled
in-memory stores/fakes, not a live SQL Server. Cached NuGet direct/transitive audit
is retained; a cached clean report does not attest feed freshness.

This repair does not establish behavior for every Git configuration/object type,
signed-object setup, native crash window, remote runner or live production system.
It does not resolve the previously recorded TLS, disposal, freshness, experimental
worker, archive-retention or external acceptance gaps. Replay tuple and all existing
fail-closed contracts are unchanged.

Scoped: **repository/local contract passed; live production acceptance pending**.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## First-party references

- [Git revision traversal limit](https://github.com/git/git/blob/master/Documentation/rev-list-options.adoc)
- [Git pretty formats (`%B` raw message)](https://github.com/git/git/blob/master/Documentation/pretty-formats.adoc)

Small TLS-verified fetch receipts and independent native evidence are retained in
round622's classified organization report. No assertion that upstream `master` is
an immutable or latest deployed version is made.
