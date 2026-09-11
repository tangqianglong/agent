# Git ancestry evidence for checkpoint recovery

## Local contract

`GitTool.IsAncestorAsync` must be usable under the existing default and exact
Production Worker command policies without expanding Git capabilities. The
`RepositoryIntegrated` recovery path uses this read when the current repository
HEAD differs from the persisted integration HEAD. A valid descendant permits
recovery to finish without repeating cherry-pick; unproven ancestry keeps the
existing manual-recovery decision and must not authorize workspace cleanup.

The former `merge-base --is-ancestor` command was outside the canonical Git verb
allowlist. The real `ShellTool` rejected it before backend dispatch, including
for valid fast-forward history. Adding the verb to the allowlist, bypassing the
shell, accepting a rejected command, or guessing from HEAD is not the repair.

## Authorized, commit-typed reachability query

After the unchanged safe hexadecimal revision checks, execute:

```text
git log --no-patch --no-show-signature -1 --format=%H A^{commit} ^B^{commit} --
```

This uses the already permitted `log` capability. Commits reachable from A but
not B form an empty set exactly when A is an ancestor of B (including A = B).
The explicit commit peeling is required on both revisions: tree objects and
missing objects must fail, not resemble a successful empty reachability set.
The end-of-options/path delimiter prevents revision/path ambiguity. Patch and
signature display are disabled explicitly; at most one commit ID is emitted.
This output bound is not a constant-time graph traversal guarantee. Existing
command timeout/cancellation and environment handling still apply.

Ancestry is admitted only if all four conditions hold:

- `CommandResult.IsSuccess` is true.
- Exit code is exactly zero.
- Standard output is exactly the non-null empty string.
- Standard error is exactly the non-null empty string.

Nonempty output means the queried difference is not empty. Diagnostics,
whitespace, truncation markers, null fields, rejected/failed/timed-out/cancelled
or unknown status, and missing/nonzero exit codes cannot prove ancestry. There
is no fallback query, capability expansion, retry or cleanup on uncertainty.
Cancellation propagates through the existing shell path.

No caller decision logic, revision validator, canonical policy, Git environment,
workspace custody rule, mutation route, or Replay tuple is changed.

## Reproducible verification

`GitAncestryPolicyRecoveryTests` exercises the real public GitTool/ShellTool/hard
policy pipeline under both policy profiles, denial boundaries, revision bounds,
strict result admission, cancellation and native read-only graph evidence.
The 59 frozen cases first produced 33 failures and 26 passing controls; the same
59 cases passed after the production-only repair.

Five native graph cases compare the bounded query to `merge-base --is-ancestor`
for self, parent, grandparent and reverse ancestry on the existing repository.
Three native object-error cases cover a tree in either operand and a missing
object. All eight preconditions passed before the production RED assertions and
again in GREEN. The native backend dispatches only the exact expected read via
the production ProcessRunner. No fixture repository, commit, ref, index, config,
checkout or Git metadata is created, changed or deleted by these tests.

Three additional frozen `AgentJobsEndpointTests` cases exercise actual endpoint
startup, persisted checkpoint recovery and terminal decisions, with real ancestry
GitTool/ShellTool/policy and a controlled read-only backend. They cover reachable,
unreachable and policy-denied evidence: no duplicate cherry-pick, exactly one
cleanup only on success, no cleanup on failure, and no backend dispatch on policy
denial. RED was two failures and one passing denial control; GREEN is three
passes. Other Git operations retain existing fakes; this is not live repository
integration or SQL acceptance. The optional ancestry reader preserves the exact
previous fake fallback when unset; all pre-existing endpoint assertions remain.

The related suite includes every existing endpoint test and the previous
project-aware unit/integration regression union. Build, formatting, static gates
and NuGet direct/transitive vulnerability audit remain required. A cached audit
with unchanged assets does not attest vulnerability-feed freshness.

## First-party design references

The inspected upstream Git documentation is pinned to `v2.51.0`, not claimed to
be the latest release:

- [Revision sets, exclusions and commit peeling](https://github.com/git/git/blob/v2.51.0/Documentation/revisions.adoc)
- [Commit output limit](https://github.com/git/git/blob/v2.51.0/Documentation/rev-list-options.adoc)
- [Ancestry oracle command](https://github.com/git/git/blob/v2.51.0/Documentation/git-merge-base.adoc)

## Acceptance boundary

Scoped conclusion: **repository/local contract passed; live production acceptance pending**.

The full production-hardening goal remains active. Historical failing or
unexecuted tests, vulnerability-feed freshness and real GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR/provider acceptance are not cleared by these selected tests.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
