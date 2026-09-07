# GitHub merge queue production contract

Date: 2026-09-02

## Repository authority

`.github/workflows/production-ci.yml` listens to the exact event set `push`, `pull_request`, `merge_group` with `types: [checks_requested]`, and `workflow_dispatch`. The 75-minute `test-build-scan` job is named `Repository production validation`, retains exact `contents: read`, runs on Ubuntu 24.04, and has no job-level event gate, error suppression, or pull-request-only context.

The only stable required-check display name is `Repository production gate`, exposed by the five-minute `repository-production-gate` aggregate job. It has exact empty permissions, no checkout, no third-party action, and no network command. `if: ${{ always() }}` ensures it still reports a fail-closed conclusion after any upstream failure, cancellation, or skip rather than disappearing behind the default `needs` skip behavior.

Its local result matrix is exact:

- every event requires `test-build-scan == success`;
- `pull_request` requires both `dependency-review == success` and `dependency-license-admission == success`;
- `push`, `merge_group`, and `workflow_dispatch` require both PR-only dependency jobs to be exactly `skipped`;
- every unknown event or result fails.

Concurrency remains fail closed. Ordinary superseded runs sharing `production-ci-${{ github.ref }}` may be cancelled, but an in-progress `merge_group` run is never cancelled by this policy. The `Reject vulnerable dependency additions` display job remains strictly `pull_request`-only and retains its historical name for check-identity continuity, but now blocks vulnerable additions, licenses outside the exact `Apache-2.0, MIT` technical allowlist, and missing/unknown license metadata through a trusted output guard. Aggregation does not broaden its token or execution boundary and does not replace the mandatory NuGet direct/transitive vulnerability audit.

`tools/ci/validate_github_merge_queue_contract.py` pins the aggregate job bytes and rejects trigger drift, `pull_request_target`, merge-group cancellation, changed `needs`, weaker result handling, missing `always()`, non-empty permissions, checkout/action/network additions, error suppression, runner/timeout drift, noncanonical text, PR-only repository-validation context, or Dependency Review execution outside pull requests. It also scans every `.github/workflows/*.yml` and `*.yaml` authority: the accepted inventory is six regular non-symlink canonical UTF-8/LF files and 23 jobs, every job display name must be static and unambiguous, and only `production-ci.yml:repository-production-gate` may resolve to `Repository production gate`. Omitted names resolve to job IDs; dynamic expressions, duplicate job-level names, YAML block/anchor/alias forms, inline-comment ambiguity, quoted or Unicode-escaped collisions, and symlinked workflow files fail closed. Step names are not check identities. The validator is invoked by both `tools/ci/lint_github_actions.sh` and the release production validator. Python mutation tests and the C# hash-backed repository mirror independently pin the same boundary.

## Live configuration and acceptance

Repository operators must enable merge queue and configure the real GitHub ruleset to require exactly the aggregate `Repository production gate` check. Do not separately require `Reject vulnerable dependency additions`, because it is intentionally skipped for `merge_group`. The workflow must first exist on the repository default branch. Required-check selection must use the expected GitHub App/status identity and must not accept an unrelated check with the same display name.

Live acceptance must retain evidence for all of the following:

1. a clean pull request reports successful repository validation, Dependency Review producer, isolated license admission, and aggregate Gate;
2. vulnerable-dependency, disallowed-license, and missing/`NOASSERTION`-license PR canaries each make Dependency Review and the aggregate Gate fail and cannot merge;
3. a pull request enters the merge queue and GitHub emits `merge_group/checks_requested`;
4. the queued synthetic commit records successful repository validation, both PR-only dependency jobs skipped, and successful aggregate Gate;
5. a deliberate repository-validation failure or cancellation makes the aggregate Gate fail rather than disappear or pass;
6. the exact queued commit, ref, repository, workflow commit, run URL, check suite, GitHub App identity, and ruleset are retained;
7. two queued candidates exercise supersession while the active merge-group workflow is not cancelled;
8. an updated base branch causes the expected requeue/revalidation behavior;
9. the exact technical license allowlist and unknown-license guard remain unchanged, while organization/legal approval and exception governance are retained as external acceptance evidence;
10. bypass roles, timeout behavior, fork policy, and emergency rollback are reviewed;
11. post-merge NuGet direct/transitive audit remains effective.

Static validation cannot prove repository rulesets, merge-queue admission, GitHub-hosted runner behavior, GitHub App check identity, cancellation delivery, API availability, or protected-branch enforcement. Do not claim production acceptance from local workflow parsing alone.

Official references:

- <https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#merge_group>
- <https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_idneeds>
- <https://docs.github.com/en/actions/reference/workflows-and-actions/expressions#status-check-functions>
- <https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/configuring-pull-request-merges/managing-a-merge-queue>

Status: **repository/local contract passed; live production acceptance pending**

## Round 273 parser-ambiguity hardening

The PR-only Dependency Review prerequisite now rejects duplicate JSON object members before evaluating `unlicensed`, `unresolved`, or `forbidden`. This prevents a repeated later empty member from hiding an earlier populated rejection category. The merge-queue topology is unchanged: `Repository production gate` remains the only stable required check, and the PR-only dependency job must still be `success` on pull requests and exactly `skipped` on `merge_group`, `push`, and manual runs.

Repository contracts do not prove the live GitHub ruleset, event delivery, check identity, or hosted action output. **repository/local contract passed; live production acceptance pending**

## Round 274 isolated dependency admission prerequisite

The aggregate required job now needs both the read-only third-party Dependency Review producer and a separate empty-permission license consumer. Pull requests require both conclusions to be `success`; `push`, `merge_group`, and manual runs require both to be exactly `skipped`. Producer failure causes the consumer to skip, but `if: ${{ always() }}` on the aggregate still observes that pair and fails. This prevents a producer action from sharing `GITHUB_ENV`, `GITHUB_PATH`, Bash startup state, or PATH resolution with its parser.

Real GitHub job-output transport, hosted-runner isolation, ruleset identity, and merge queue behavior remain live acceptance work. **repository/local contract passed; live production acceptance pending**
