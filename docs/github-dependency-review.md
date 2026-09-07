# GitHub pull-request dependency review contract

Date: 2026-09-02

## Repository authority

`production-ci.yml` separates dependency admission into two PR-only trust domains. The `dependency-review` producer has exact `contents: read`, an Ubuntu 24.04 hosted-runner boundary, a ten-minute timeout, and one immutable `actions/dependency-review-action` invocation. Its only exported job output is `invalid-license-changes`. The downstream `dependency-license-admission` consumer needs a successful producer, has `permissions: {}`, a five-minute timeout, no checkout or third-party action, and no repository token. Neither job executes pull-request files or can continue on error.

The vulnerability policy is deliberately explicit and fail closed:

- vulnerability checking is enabled;
- `low`, `moderate`, `high`, and `critical` vulnerable additions are blocking;
- `unknown`, `runtime`, and `development` scopes are all blocking;
- warning-only behavior and snapshot-warning retry are disabled;
- GHSA, package, group, and configuration-file exceptions are absent.

The technical license admission policy is also explicit and fail closed:

- license checking is enabled with the exact ordered SPDX allowlist `Apache-2.0, MIT`;
- `deny-licenses`, per-package license exceptions, external configuration, and advisory exceptions are absent;
- the pinned action step has the exact ID `dependency_review`;
- the producer maps `${{ steps.dependency_review.outputs.invalid-license-changes }}` to one job output, and the consumer reads only `${{ needs.dependency-review.outputs.invalid-license-changes }}` through an environment value;
- the consumer uses `/usr/bin/bash --noprofile --norc -euo pipefail`, clears `BASH_ENV` and `ENV`, and invokes `/usr/bin/python3 -I -S` before requiring strict JSON no larger than 262144 UTF-8 bytes and exactly the `unlicensed`, `unresolved`, and `forbidden` arrays;
- a missing, empty, malformed, truncated/oversized, schema-drifted, non-array, or non-empty result fails the job.

The additional guard is required because the pinned v5 action blocks unresolved SPDX expressions and forbidden licenses but reports `unlicensed`/`NOASSERTION` changes without failing the action. The guard closes that upstream behavior without executing repository or pull-request code. The action itself remains authoritative for dependency snapshot acquisition and vulnerability/license classification; any action failure remains blocking and prevents a false success.

`tools/ci/validate_github_dependency_review_contract.py` treats the reviewed job bytes as authority and rejects malformed text, a missing or duplicate job, `pull_request_target`, mutable or changed action identity, broader permissions, weaker vulnerability or license policy, output-binding drift, exceptions, guard weakening, error suppression, extra steps, or pull-request code execution. Both the GitHub Actions quality gate and the release production validator invoke this contract. Python mutation and executable guard tests plus the C# production workflow contract independently pin the same boundary.

## License-policy boundary

The repository now enforces a deliberately narrow technical admission rule for new or changed dependencies: only SPDX expressions satisfied by `Apache-2.0` or `MIT` are admitted, and missing/unknown license metadata is blocked. This is not a legal opinion, does not retroactively certify the current dependency graph, and does not establish an organization-wide license policy. Owning-organization and legal approval, exception governance, renewal/expiry, notice/attribution obligations, source-offer obligations, and evidence retention remain live governance acceptance work. Broadening or reordering the allowlist, adding an exception, or introducing an external configuration file requires a separately reviewed contract and corresponding mutation tests.

The current locked package graph contains legacy packages whose local package metadata does not expose a usable SPDX expression. The PR guard applies to GitHub Dependency Review additions/changes; it does not silently grandfather a newly changed `NOASSERTION` dependency. Operators must evaluate existing inventory separately and must not interpret a clean PR result as legal approval.

## Required-check aggregation and operations

The real repository ruleset must require only the stable aggregate check `Repository production gate`; it must not separately require the PR-only display check `Reject vulnerable dependency additions`. The display name is retained for required-check identity continuity even though the job now enforces both vulnerability and license admission. A merge-queue `merge_group` run intentionally skips the PR-only job, so requiring that job independently would create an event-incompatible required-check topology.

For a pull request, the aggregate job needs `test-build-scan`, `dependency-review`, and `dependency-license-admission` and succeeds only when all three report `success`. For `push`, `merge_group`, and `workflow_dispatch`, repository validation must report `success` while both PR-only dependency jobs report exactly `skipped`. Unknown events, failed/cancelled/skipped repository validation, unexpected dependency-job results, and missing upstream results remain blocking.

Operators must retain negative canaries for: a known vulnerable dependency at every supported scope, a dependency with a disallowed SPDX license, and a dependency whose license is missing or `NOASSERTION`. Each canary must make both the Dependency Review job and aggregate required check fail and must block merge. Retain the run URL, check identity, immutable workflow commit, dependency diff, and observed action/guard output. API errors, unavailable dependency snapshots, absent outputs, or action failures must remain blocking; do not convert the job to warning-only, add `continue-on-error`, or add an exception source.

Repository validation cannot prove GitHub Dependency Graph availability, repository security settings, organization/legal policy approval, organization rulesets, hosted-runner behavior, merge-queue event delivery, required-check identity, or branch-protection enforcement. Those checks remain live acceptance work.

Status: **repository/local contract passed; live production acceptance pending**

## Duplicate-member ambiguity boundary (Round 273)

RFC 8259 states that JSON object member names should be unique and notes that duplicate-name behavior is unpredictable across implementations. Python deliberately exposes object member pairs through `object_pairs_hook`; without that hook, ordinary `json.loads` keeps one value for a repeated name. That behavior could turn an upstream payload such as a populated `unlicensed` member followed by an empty duplicate into an apparent clean result.

The trusted license guard now installs `reject_duplicate_members` for every parsed object. A repeated member raises a generic fail-closed error before schema or category evaluation, and the error does not echo attacker-controlled member names or values. Executable negative tests cover a hidden populated `unlicensed`, `unresolved`, and `forbidden` member, while mutation tests reject removal of the hook or duplicate comparison. The exact job bytes, workflow digest, Python validator, release bridge, and C# workflow mirror all bind this behavior.

References: [RFC 8259 section 4](https://www.rfc-editor.org/rfc/rfc8259#section-4), [Python `json` decoder hooks](https://docs.python.org/3/library/json.html#json.JSONDecoder), and the immutable [Dependency Review action source](https://github.com/actions/dependency-review-action/tree/a1d282b36b6f3519aa1f3fc636f609c47dddb294).

This remains a repository parser and workflow contract. Real GitHub output, ruleset enforcement, Dependency Graph availability, organization/legal approval, and live negative canaries still require external acceptance. **repository/local contract passed; live production acceptance pending**

## Producer/consumer trust-domain isolation (Round 274)

GitHub Actions command files such as `GITHUB_PATH` and `GITHUB_ENV` can affect later steps in the same job. A third-party producer and its supposedly independent parser therefore cannot share a job without also sharing mutable execution state. Round 274 moves the license parser to a fresh hosted-runner job. The consumer has empty token permissions, executes no action, reads the producer only through an explicit job output, uses absolute Bash and Python paths, disables Bash startup files, and runs Python in isolated/no-site mode. Exact-byte validators and mutations reject moving the guard back, adding checkout or any `uses:`, weakening `needs`/producer-success binding, restoring PATH lookup, removing `-I` or `-S`, or populating `BASH_ENV`/`ENV`.

The stable aggregate check now verifies both PR-only jobs: both must succeed for `pull_request` and both must be skipped for non-PR events. This is repository-local supply-chain isolation, not proof of GitHub-hosted runner integrity or live ruleset enforcement. **repository/local contract passed; live production acceptance pending**
