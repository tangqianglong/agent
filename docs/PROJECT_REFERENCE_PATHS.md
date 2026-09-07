# Static project-reference path handling

The semantic index reads `ProjectReference Include` from the already admitted,
cached project XML. Both slash forms in the Include are converted to the native
separator before `Path.GetFullPath` resolves dot segments relative to the containing
project. Graph names remain repository-relative with forward slashes. Equivalent
references are deduplicated after normalization, with the existing comparer.

Only the logical Include is translated. The physical repository root is not
rewritten: a backslash can be part of a real directory name on Unix. Spaces and
Unicode path components are preserved. Windows retains its native path behavior.

This is a lightweight dependency graph, not MSBuild evaluation. It does not expand
properties, item lists, escapes, globs or conditions, run targets/tasks, load imports,
open referenced projects, or establish that a referenced project exists. Existing
outside-root metadata is not permission to read or execute outside the workspace.
Do not use this graph in place of a filesystem security/admission decision. Source
reads retain no-follow handles, canonical containment, bounds, sensitive-content
admission and snapshot hashes; this change does not alter those contracts.

## Regression evidence

The retained round472 actual Linux hosted failure emitted
`tests/../Sample.csproj` instead of `Sample.csproj` for a backslash Include.
Cross-platform public-index tests cover mixed separators, dot segments, nested
paths, spaces and Unicode, plus duplicate references and cached XML without file
reopening or build evaluation. Unix fixtures include a literal backslash in the
physical root. A source-order contract also detects the old ordering on Windows;
Windows behavior alone is not Linux/macOS acceptance.

## Primary reference

Pinned upstream source (not claimed to be latest):
`https://raw.githubusercontent.com/dotnet/msbuild/v17.14.8/src/Shared/FileUtilities.cs`.
MSBuild's `FixFilePath` explicitly translates backslashes on Unix. The agent does
not import its evaluator or claim complete MSBuild compatibility.

repository/local contract NOT passed; live production acceptance pending
