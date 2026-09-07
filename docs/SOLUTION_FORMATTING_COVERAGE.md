# Whole-solution formatting coverage

The production validation and release quality-gate workflows retain the same
fail-closed whole-solution command, under their reviewed Bash startup contracts:

```text
dotnet format CodingAgent.slnx --verify-no-changes --no-restore
```

The SDK stays pinned by `global.json`; `.editorconfig` is unchanged. Formatting
must verify the entire solution, not only the current patch. The local working
checkout, rather than per-round source copies, is the input to this verification.

## Observed failure and correction

On 2026-09-07, production-ci run 34106134572 successfully initialized the reviewed
SQL service and completed SQL readiness. It then failed `Verify formatting` with
391 WHITESPACE diagnostics in 38 files. The same pinned SDK on Windows reproduced
exactly the same multiset of file, line, column and diagnostic-code records. Both
original failures are retained; failures from later missing evidence are not proof
that the skipped downstream Gates passed.

A bounded whitespace-only editing command corrects those explicitly diagnosed
files. This bounded edit is not the acceptance command: verification still uses
the full solution with no include/exclude or diagnostic filters. The formatter
must not modify protected source, dependencies, workflow permissions, Replay or
runtime behavior. Review the diff and rerun inherited tests before publication.

## Regression scope

The two existing workflow contracts now invoke a shared exact-step assertion.
It requires a single `Verify formatting` step with the complete reviewed command,
not merely that the command prefix occurs somewhere in a workflow. New tests
exercise both actual workflows and 24 source mutations per workflow, rejecting:

- project or diagnostic narrowing, include/exclude filters, severity overrides,
  and replacing full formatting with only a formatting subcommand;
- omission of verification or no-restore, successful-exit substitutions, commands
  only present in comments/echo, or shell conditions that skip execution;
- conditional execution, continue-on-error, unreviewed step environment, duplicate,
  missing, renamed, commented or alternate block-scalar steps.

This contract intentionally admits the current reviewed step shape, not arbitrary
YAML or shell programs. A legitimate step-format change requires reviewing and
updating this contract; it must not silently narrow coverage or suppress failures.
The tests do not run a formatter or a shell and cannot substitute for the actual
full-solution command or hosted CI result. Existing shell startup and execution
contracts remain independently enforced.

Official command reference:

```text
https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-format
```

Passing formatting does not resolve inherited test failures, Code scanning feature
availability, deployment or live production acceptance. Do not skip those Gates,
enable paid repository features or change private-repository visibility to obtain
a green result. No source ZIP, duplicate version directory or binary backup is
needed for formatting or source-version storage.
