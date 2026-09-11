# Git filesystem attribute BOM decoding

## Admission contract

The filesystem attribute scan must not decode away ASCII `filter` or `merge`
rules that native Git recognizes. This applies to working-tree `.gitattributes`
files at the root or nested paths and the common directory's `info/attributes`.

`File.ReadLines(path)` automatically selects UTF-16/32 decoding when the file
starts with the corresponding BOM. Git does not use those BOMs to transcode
attribute rules. A BOM-prefixed first line followed by an ordinary ASCII driver
rule therefore produced different text for the safety scanner and Git.

The scanner now uses a disposed `StreamReader` with `Encoding.UTF8` and
`detectEncodingFromByteOrderMarks: false`. This prevents the misleading UTF-16/32
switch while retaining normal UTF-8 handling, including UTF-8-preamble controls.
It does not claim to be a complete byte-for-byte Git attribute parser.

The regular expression, trimming and comment handling, link and size limits,
directory traversal, HEAD `-a` and `icase` pathspecs, result classification,
command environment/capabilities and Replay tuple are unchanged.

## Regression evidence

`GitAttributeBomDecodingTests` contains 54 frozen native/public cases:

- Both driver attributes across root, nested and common-info locations.
- Four misleading BOM prefixes: UTF-16 LE/BE and UTF-32 LE/BE.
- Plain and UTF-8 BOM driver controls.
- Safe non-driver content for all six prefix variants and all three locations.

Before repair, 24 misleading-prefix driver cases were incorrectly admitted;
30 controls passed. Every native precondition passed. The regression separately
confirms that native Git sees the driver while the legacy automatic-decoding
reader loses its token. No test/build fixture correction was needed.
After repair the same frozen cases must reject drivers before reaching the HEAD
scan, while safe controls must still complete the scan.

## Safety and proof scope

A read-only native `git check-attr` invocation reads the exact tiny owned file
through a process-local external-attributes override. The public filesystem
scanner then inspects that same file in its actual root/nested/info location.
The HEAD result is an explicit synthetic no-driver control: these tests do not
claim native HEAD-tree or checkout acceptance. Existing related native tests
remain independent and unchanged.

Fixtures create no Git repository, object, index, checkout, driver configuration
or source backup. Cleanup verifies the owned file bytes and exact directory
contents and deletes only that file and the now-empty owned directories,
non-recursively. Production capabilities and Git environment are not expanded.

Broader Unicode whitespace/comment grammar differences, regex/parser coverage,
filesystem/configuration races, historical directory and ancestor-link cases
are not solved by this BOM-decoding repair and require separate native proof.

## First-party references

- Git `attr.c`, including file-line reading and UTF-8 BOM handling:
  https://github.com/git/git/blob/master/attr.c
- .NET `StreamReader`, including encoding detection:
  https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/StreamReader.cs

Bounded verified HTTPS content-hash receipts are retained in the classified
round616 report; no claim about the latest Git or .NET release is made.
Scoped verification is recorded there. Overall production acceptance remains
pending; historical failing or skipped tests are not counted as passes.
