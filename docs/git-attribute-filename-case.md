# Git attribute filename case coverage

Repository admission must not treat an omitted attribute filename as evidence
that a tree has no `filter` or `merge` driver declarations.

## Failure and repair

On the verified case-insensitive Windows filesystem, native `git check-attr`
recognizes driver rules in `.GITATTRIBUTES` and `.GiTaTtRiBuTeS`, at the root and
in nested directories. The prior case-sensitive grep pathspecs omit those
filenames. If the current worktree lacks the file, its earlier filesystem scan
cannot compensate for omission in the HEAD scan.

`ValidateRepositorySafetyAsync` now uses `:(icase).gitattributes` and
`:(glob,icase)**/.gitattributes`. This conservatively includes case variants on
all hosts, including repositories that may later be used on case-insensitive
filesystems. It does not modify `core.ignoreCase`. The `-a` flag, regular
expression, raw HEAD input, result classification, environment restrictions,
command capabilities and Replay tuple are unchanged. No checkout or driver
execution is added to validation.

## Regression evidence and limits

`GitAttributeFilenameCaseTests` exercises 18 cases: root/nested directories,
lower/upper/mixed case filenames, both driver attributes, and safe controls.
All native preconditions passed on the current Windows filesystem. Before the
repair, eight uppercase/mixed-case driver cases were incorrectly admitted;
ten controls passed. The same corrected-and-frozen tests must pass after repair.
An initial test compilation error (the fixture interface name) was corrected
before any RED tests executed and is not counted as a product failure.

The fixture reads existing repository metadata with native `check-attr` and an
explicit owned worktree. It then preserves the production grep options and
pathspecs but substitutes a `--no-index` fixture content source for HEAD input.
This is **not native HEAD-tree, checkout or production acceptance**. It creates
no repository, index, object or source backup, installs no driver, and deletes
only its exact owned tiny file and verified empty directories, non-recursively.
On case-sensitive hosts the test distinguishes actual native attribute lookup
from the conservative cross-platform rejection contract.

The prior binary-attribute fixture has only its two exact expected pathspec
strings migrated. All of its binary/plain/safe assertions remain intact; its
22 cases are included in the related regression selection.

This change does not resolve broader attribute syntax coverage, filesystem or
configuration races, historical missing-directory checks, ancestor-link cases,
or other previously documented limitations.

## First-party references

- Git glossary: https://git-scm.com/docs/gitglossary.html (`pathspec`, `icase`, `glob`).
- Git configuration: https://git-scm.com/docs/git-config (`core.ignoreCase`).
- Git attributes: https://git-scm.com/docs/gitattributes.

Bounded HTTPS retrieval receipts and the native RED/GREEN results are retained
in the classified round615 report. Documentation term-check corrections are
recorded separately; no claim about the latest Git release is made.

Scoped acceptance after the required Gates pass:
`repository/local contract passed; live production acceptance pending`.
The overall repository still has unresolved historical failures and incomplete
live acceptance; this scoped repair does not certify production readiness.
