# Git grep no-match evidence admission

## Contract

Repository safety may authorize a no-match result only when all four fields are
coherent: status `Failed` (the production ProcessRunner mapping for nonzero exit),
exit code `1`, exact empty standard output, and exact empty standard error.
Whitespace, truncation markers, contradictory output, missing/null captures and
nonterminal or inconsistent statuses are not affirmative safety evidence.

Previously any exit code1 authorized the repository, regardless of diagnostics
or status. Native Git can return1 after failing to read an input and reporting the
failure on stderr. A no-match result is therefore not established by exit alone.
The repair narrows only the success branch. Match rejection, other failure
construction and diagnostics, regexes, command flags/pathspecs, filesystem scans,
resource limits/environment/capabilities, production process capture and Replay
remain unchanged. All existing tests are byte-identical.

## Independent evidence

The frozen98-case regression first runs against unchanged production code:

-62inconsistent exit1 results cover six enum statuses and an unknown status, plus
  diagnostic/contradictory/whitespace/truncation/null captures, excluding the one
  valid completed empty no-match tuple.
-1valid completed empty no-match control.
-30other non-success controls retain rejection for null/negative/zero/2/128 exits.
-2Windows native read-failure cases: filter and merge assignments are independently
  recognized by native `check-attr`; readable native grep matches them with exit0.
  An exclusive handle on the exact owned file then causes native grep to return
  Failed/exit1/empty stdout/nonempty stderr through the actual production
  ProcessRunner. The public GitTool safety method must not authorize this result.
-3native readable controls retain safe no-match admission and risky-match rejection.

RED produced64false-safe admissions (62synthetic and2native),34passing controls,
no fixture/build failures. All5native preconditions passed. The same frozen bytes
and test identities must pass GREEN; no test correction or rerun of RED occurred.
A post-test classification helper initially assumed identical assertion-message
spacing; that parser-only correction changed no tests/source or test results and
is retained separately in the classified evidence.

## Scope and limits

Native tests use the same actual production grep expression and flags but adapt
HEAD input to `grep --no-index` over one tiny owned file. This proves read-failure
result admission, not native HEAD-tree selection, missing-object recovery,
checkout/driver execution, or live production acceptance. The native sharing-denial
cases are Windows-specific and are explicitly skipped on non-Windows platforms;
the portable synthetic and readable-native controls remain available there.

Fixtures create no repository, index, object, checkout, driver or configuration
file, and alter no ACL or directory permissions. The owned file is created with
CreateNew; the exclusive handle is disposed before verifying original bytes and
removing that file and its verified empty directory non-recursively. No user/CRM
files or Git metadata are deleted. ProcessRunner retains its bounded8192character
capture setting,15second command timeout and existing termination/drain contracts.
Production encoding is unchanged; probe paths and attribute values are ASCII.

## Primary reference

Git source-loading error paths: https://github.com/git/git/blob/master/grep.c

The classified round619 evidence includes a bounded verified-HTTPS content-hash
receipt without storing a source copy. No latest-release claim is made. Other
Git grammar/configuration/race/link issues, historical failures/skips, remote CI,
NuGet feed freshness and real production acceptance remain separate requirements.
