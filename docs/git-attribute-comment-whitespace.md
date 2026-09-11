# Git filesystem attribute comment whitespace

## Admission contract

The filesystem scanner must not classify a valid Git attribute rule as a
comment merely because its pattern starts with non-Git whitespace and `#`.
Git's `attr.c` uses exactly space, horizontal tab, carriage return and newline
as its `blank` set before recognizing a comment. .NET's parameterless
`TrimStart()` also removes Unicode whitespace and ASCII vertical tab/form feed.
Consequently a rule such as `\u00A0#*.cs filter=driver` (with an actual U+00A0)
can apply in native Git but previously be skipped by the filesystem scanner.

The scanner now trims only `" \t\r\n"` using a read-only span and then checks
its first character for `#`. This avoids per-line trim-array/string allocations.
The same risky-attribute regex is applied to the remaining span. The UTF-8/BOM
reader, size/link/directory limits, HEAD `-a`/`icase` rules, result classification,
command environment/capabilities and Replay tuple are unchanged. This is not a
complete Git grammar implementation or a repair of every parser/race gap.

## Frozen regression matrix

`GitAttributeCommentWhitespaceTests` contains 243 native/public cases across
root, nested and common-info filesystem attribute locations:

- 126 driver cases: both `filter` and `merge`, 19 Unicode whitespace code points
  and ASCII VT/FF. Native Git recognizes each rule; the old trim skips it.
- 24 driver controls with Git's four indentation characters.
- 30 real comments, unindented or with Git indentation, with/without UTF-8 BOM.
- 63 safe text rules with the same non-Git-whitespace pattern prefixes.

The initial attempt failed 243 fixture assertions before the public call:
171 involved Windows decoding of unquoted UTF-8 native output; 72 involved the
repository's higher-priority `text=auto` overriding external attributes. Those
results are retained and are NOT product RED evidence. One fixture correction
uses ASCII C-quoted native output and a unique proof attribute instead of the
repository-overridden text state. Product admission assertions were not relaxed.

With production unchanged, the corrected frozen suite passed all 243 native
preconditions, then exposed 126 false-safe admissions; 117 controls passed.
The same corrected frozen bytes and test identities must pass after repair.
The proof attribute independently confirms pattern matching for safe rules;
real comments must leave it unspecified as well as leave both drivers absent.

## Scope and fixture safety

The read-only native `git check-attr` probe reads the exact tiny owned file via
process-local `core.attributesFile`; `core.quotePath=true` makes Unicode output
independent of Windows console encoding. Both overrides are test-only. The
public scanner then reads that file at its actual root/nested/info location.
The shell adapter returns an explicit synthetic no-driver HEAD result. This
is native grammar plus filesystem admission evidence, not native HEAD-tree,
checkout, driver execution or live production acceptance.

VT/FF tests use logical Git path arguments, not Windows files with forbidden
characters. Fixtures install no driver/config file and create no Git repository,
index, object, checkout or source backup. Cleanup verifies exact owned file
content and exact directory entries, then deletes only the owned file and its
verified empty directories non-recursively. Existing tests are not modified.

## First-party references

- Git `attr.c`: https://github.com/git/git/blob/master/attr.c
- .NET `MemoryExtensions.Trim`:
  https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/MemoryExtensions.Trim.cs
- .NET span-based `Regex.IsMatch`:
  https://github.com/dotnet/runtime/blob/main/src/libraries/System.Text.RegularExpressions/src/System/Text/RegularExpressions/Regex.Match.cs

Bounded verified HTTPS content-hash receipts are in the classified round617
report. No latest-release claim is made. Scoped results are recorded there;
historical failures/skips and live production acceptance remain unresolved.
