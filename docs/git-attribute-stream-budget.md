# Git attribute stream read budget

## Why metadata alone is insufficient

The Git safety scanner already rejected `.gitattributes` and common-directory
`info/attributes` whose observed `FileInfo.Length` exceeded the captured
`MaxIndexFileBytes`. A later unbounded `StreamReader.ReadLine` loop did not
itself enforce that ceiling or check cancellation during reads. Stale length
metadata, subsequent growth and a comment without a newline could therefore
make the amount consumed exceed the intended per-file budget.

## Enforced boundary

All root, nested and common-info attribute files now pass through one private
stream scanner. It limits each underlying read request to the remaining byte
budget plus at most one byte needed to distinguish exact-limit EOF from an
oversized stream. That detection byte is not delivered to the UTF-8 decoder.
Overflow rejects with the existing safety-limit diagnostic. A fresh budget is
created for every file and every invocation, including repeated use of one
GitTool instance. Remaining-plus-one arithmetic uses a wide integer.

The scanner never trusts `Length`, `Position` or seeking for this read budget.
Short reads are not EOF; an observed zero-byte read is. Cancellation is checked
before and after each underlying read and between lines, including buffered
lines and EOF. I/O/access failures still propagate to the existing fail-closed
public repository-safety handler. The stream scanner leaves the input stream
owned by its caller; the path entry point disposes its opened file on all exits.

Existing metadata rejection remains as an inexpensive early check. The two
captured policy integers, raw limit behavior, public constructors, directory
visit count, attribute coverage, path/link checks, UTF-8 and BOM behavior,
line/comment handling, driver regex, Git query/diagnostic/environment contracts,
and mutation authority are unchanged. Empty files at a zero limit still pass;
negative limits still reject. No clamp or global options validation is added.
Replay remains:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

## Explicit limits of this repair

This bounds bytes returned by the underlying stream to the scanner, not OS or
FileStream read-ahead, total filesystem activity, or the duration of an already
blocked synchronous read. Cancellation cannot forcibly interrupt that read.
A line can still allocate memory proportional to the configured byte limit;
this is not constant-space parsing or a newly smaller maximum option value.
The change does not make filesystem content/identity/link checks atomic, freeze
content after observed EOF, or make a later Git mutation transactional. It is
not a general elimination of filesystem TOCTOU or a live production acceptance.

## Deterministic evidence and baseline fidelity

A separately recorded mechanical extraction introduced the private Stream
scanner while retaining the old unbounded ReadLine behavior. Existing attribute
controls run on that extraction. The new tests then freeze, run RED on this
explicit seam-only baseline, and run identically after the behavioral repair.
This is NOT presented as executable RED against the pristine parent commit.

Synthetic streams exercise short reads, misleading/unavailable metadata,
finite-guarded continuous growth, cancellation before/during/at EOF, read errors,
caller ownership, exact boundaries, raw large limits, repeated calls, UTF-8,
BOM/binary content, CR/CRLF and driver tokens across buffer boundaries. These
are deterministic scanner tests, not a timed reproduction of a native filesystem
race. Additional public-path tests cover root/nested/info surfaces with tiny
GUID-owned scratch trees, exact fake read-only Git queries, and guarded cleanup.
No user/CRM files, real Git/SQL/remote fixture commands or repository copies.

Raw round684 TRX and validation records are authoritative for test counts and
outcomes. Inherited selected regressions, unchanged Gates and direct/transitive
NuGet audit remain required. Cached advisory data does not attest feed freshness.

## Primary-source comparison

Bounded direct HTTPS reads are recorded for official Git attribute docs,
Microsoft .NET StreamReader source and ASP.NET Core FileBufferingReadStream.
The latter checks a configured buffering limit against bytes actually read;
this is a conceptual read-budget comparison, not equivalent storage behavior
or imported implementation. Web-tool results were empty; the corrected direct
retrieval record supersedes premature preliminary attribution. No latest or
pinned upstream revision is claimed and no full source body is retained.

- [Git attributes](https://git-scm.com/docs/gitattributes)
- [.NET StreamReader](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/StreamReader.cs)
- [ASP.NET Core buffering](https://github.com/dotnet/aspnetcore/blob/main/src/Http/WebUtilities/src/FileBufferingReadStream.cs)

After recorded checks pass, scoped conclusion:
`repository/local contract passed; live production acceptance pending`.
Overall goal remains:
`repository/local contract NOT passed; live production acceptance pending`.
