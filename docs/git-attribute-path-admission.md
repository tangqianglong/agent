# Git attribute pathname admission

## Contract

`GitTool.CommitAsync` (with or without a mutation lease) and
`GitTool.CreateCommitObjectAsync` must inspect the same normalized relative paths
that they intend to stage. Git's `check-attr` accepts **pathnames**, not pathspec
magic. Passing `:(literal)src/A.cs` asks about that prefixed pathname instead of
`src/A.cs`; a rule anchored to `/src/A.cs` need not apply to it.

The inspection invocation is therefore:

```text
git check-attr -z filter merge -- src/A.cs
```

Mutation commands still receive `:(literal)src/A.cs` after `--`. This preserves
literal staging/commit scope for option-like names, wildcard characters, spaces
and Unicode. Existing normalization, duplicate handling, reserved marker rejection,
lease checks and `git-hardened/v1` environment isolation are unchanged. The object
creation path must reject unsafe attributes before its first `read-tree` request.
No fingerprint version, Replay tuple, dependency or package lock is changed.

## Regression evidence

`GitAttributePathAdmissionTests` covers all three public entry paths:

- 24 native Git cases: filter/merge attributes, root/nested/space/Unicode names.
  Each establishes that the exact pathname sees the dangerous attribute and that
  its prefixed counterpart does not. The public method then uses the same real
  read-only `check-attr` implementation. Missing Git or broken fixture setup fails
  the test; there is no silent skip.
- 18 request-contract cases: raw inspection paths, unchanged literal mutations,
  slash normalization and deduplication, including option-like and wildcard names.
- 12 existing-contract controls: unspecified/unset admission and invalid/reserved
  path rejection without dispatch.

Before the production repair, 54 tests executed: 12 passed and 42 failed. The 24
native cases each admitted one mutation request (add, or read-tree for object
creation); the adapter blocked it. The remaining 18 failures were inspection
argument mismatches, not fixture errors. After the repair the same frozen 54 tests
all passed. A disjoint related suite passed 500 tests; four pre-existing Unix-only
cases were not executed on Windows (they are not counted as passes). The pre-existing GitTool argument test changes only its check-attr oracle;
its literal add/commit expectations remain unchanged.

The native adapter creates only a tiny, unique external attributes file under the
existing temporary directory and removes that exact owned file. It temporarily
selects the fixture using a command-line `core.attributesFile` option **only in the
read-only test process**. No real driver is installed, and no add/read-tree/commit
process is dispatched. The checkout, index, Git configuration files and production
environment policy are not modified. This is pathname-admission evidence, not proof
of a driver execution exploit or a completed production Git workflow.

## Boundaries

This repair does not redesign check-attr output parsing, solve concurrent attribute
changes, or independently attest live GitHub/SQL/OIDC/Sigstore/GHCR/Kubernetes
acceptance. NuGet direct/transitive auditing remains enabled; a cached-assets audit
alone does not establish vulnerability-feed freshness.

Scoped acceptance, after the associated tests and gates succeed:
`repository/local contract passed; live production acceptance pending`.
Historical failing suites and unfinished live checks keep the overall production
goal incomplete.

## Primary reference

The upstream Git documentation distinguishes pathnames from pathspecs and documents
the NUL-delimited `-z` output:
<https://git-scm.com/docs/git-check-attr>.
The round evidence records a bounded HTTPS read of upstream Git's corresponding
source documentation and the native Git version; no external source was copied.
