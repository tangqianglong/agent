# Git attribute assignment admission

## Contract and defect

Repository safety admission rejects `filter` and `merge` attributes without
trying to determine whether a particular value would execute a host driver.
The former filesystem and HEAD expressions required a nonempty, regex-defined
non-whitespace value after `=`. Git can recognize an empty assignment and values
containing bytes that are not delimiters in its four-character attribute blank
set. These assignments could therefore evade one or both scanners.

The filesystem expression is now `(^|\s)[-!]?(filter|merge)(=|\s|$)`.
The native HEAD expression is now
`(^|[[:space:]])[-!]?(filter|merge)(=|[[:space:]]|$)`.
Both reject the assignment marker itself, independently of value interpretation.
The native command still uses `-a`, `-n`, `-E`, HEAD and the same `icase` pathspecs.

This is a conservative extension, not a weakening: every old match with an
assignment matches the new equals branch; every old match without an assignment
matches the retained whitespace/end branch. Prefixes, optional `-`/`!`, attribute
names, regex options and existing conservative bare/unset/reset rejection remain.
BOM-safe decoding, Git-specific comment indentation, limits, traversal, result
classification, capabilities/environment and Replay tuple are unchanged.

## Frozen native/public evidence

228 cases cover both driver attributes, four scanner paths and controls:

-184 assignments: empty, ordinary ASCII, VT/FF and19Unicode whitespace values,
  across actual filesystem root/nested/common-info and a native grep adapter.
-20 unrelated attribute-name controls (`filtering`, `filter-extra`, `myfilter`,
  `mergeable`, `text`), with an independent proof attribute for pattern matching.
-24 conservative bare/unset/reset controls that must remain rejected.

The initial build had two xUnit2008 assertion-API diagnostics and ran no tests.
Its log/freeze are retained; it is not product RED evidence. One correction used
equivalent `Assert.Matches`/`Assert.DoesNotMatch` APIs without relaxing assertions.
With production and existing tests unchanged, corrected228native preconditions
passed, then138false-safe admissions and90passing controls were observed:
132filesystem failures and6native-grep failures (empty,VT,FF for both attributes).
The same corrected frozen test bytes and identities must pass after repair.

Four existing Git test files change only their expected native regex string;
their remaining bytes, test names, fixtures, binary/pathspec checks and admission
assertions reconstruct exactly. No existing test is deleted or disabled.

## Proof and resource boundaries

A bounded, test-only native Git adapter explicitly decodes UTF-8; attribute values
are unquoted bytes and must not be corrupted by Windows console decoding. It has
15second process/read deadlines,8192character per-stream output limits, and bounded
process termination on failure. Production process encoding is not changed here.

Native `check-attr` reads the exact owned file via process-local external
attributes configuration. Filesystem modes then invoke the real public scanner
on that file and use an explicit synthetic safe HEAD result. The HEAD adapter
passes the actual production regex to native `grep --no-index -a -n -E` over the
identical bytes. It substitutes only the input source; it does not prove native
HEAD-tree selection, checkout or live driver execution. Attribute assignments
being rejected is the contract; external process execution is not claimed.

Fixtures create no Git repository,index,object,checkout,driver or config file.
They verify exact owned file bytes and directory entries before deleting only
that file and its verified empty directories, non-recursively. Existing artifact,
cache and temp roots are reused. User/CRM files and protected untracked files
remain untouched; no archive cleanup or capacity claim is made.

## First-party reference

Git attribute parser and its value/blank handling:
https://github.com/git/git/blob/master/attr.c

A bounded verified HTTPS content-hash receipt is in the classified round618
report. No latest-release claim is made. Other grammar/configuration/race/output
encoding gaps, historical failures/skips, remote CI and live acceptance remain
separate requirements. Full production acceptance has not been achieved.
