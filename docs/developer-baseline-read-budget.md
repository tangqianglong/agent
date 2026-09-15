# Developer-session baseline read budget

`DeveloperSessionBaselineFingerprintProvider` retains the
`developer-session-baseline/v1` manifest and schema version 1. The distinct
`WorkspaceFingerprintProvider` and Replay tuple are unchanged.

## Per-file content reads

After the file is opened, its admitted `stream.Length` is still checked against
`MaxWorkspaceFileBytes`; the checked accumulated admitted lengths are still
checked against `MaxWorkspaceBytes`. The content loop now tracks the remaining
admitted bytes and requests at most `min(buffer.Length, remaining + 1)` bytes.
The implementation compares before adding, so even a private-helper probe using
`long.MaxValue` cannot overflow the request calculation. This does not bypass
public per-file or total admission.

The request stays positive at the admitted boundary: one byte distinguishes EOF
from growth. Short reads continue normally. Zero denotes EOF, not a zero-length
request. A read containing an excess byte fails before that entire read is
hashed; the loop does not consume the rest of a growing file. At most the
admitted byte count plus one detection byte is returned by conforming stream
reads. This is a logical read budget, not a bound on native buffering/read-ahead,
physical I/O, or how long a blocked read can take.

The caller continues to reject short observed length, final length mismatch, and
last-write metadata mismatch. It still owns and asynchronously disposes the
file stream. The helper borrows the stream and hash only. The whole pooled
rental is erased before it is returned on normal and exceptional exits.

## Cancellation and unchanged identities

Cancellation is checked immediately before and after each awaited read,
including EOF, and before the final digest is computed. A cancellation already
observed at buffer rent cannot publish an empty-workspace digest. Token-ignoring
or suspended synthetic reads test the post-read boundary without claiming that
this forcibly interrupts underlying I/O. Cancellation concurrent with the final
check and return is not an atomic publication transaction.

Canonical paths, ordinal manifest ordering, canonical collision rejection,
link/reparse-point rejection, ignored directories, file/tree limits, framing,
per-file and total byte limits, and Replay remain unchanged. Stable inputs still
produce the same v1 digest. No atomic filesystem/content/identity/link snapshot,
native Windows file-append race proof, or global immutable `AgentOptions`
configuration guarantee is introduced.

## Verification boundaries

`DeveloperBaselineReadBudgetTests` uses a finite token-ignoring, non-seekable
stream with bounded test payloads and a finite read escape guard. The tests cover
exact and short reads, boundary-sized requests, excess/growing input, rejection
before hashing, pre-read/post-read/suspended-read cancellation, borrowed-stream
ownership, I/O failure propagation, overflow-safe arithmetic, public empty and
nonempty cancellation, independent v1 digests, and unchanged configured limits.
Public fixtures are tiny, owned, allowlisted files under the existing scratch
root. Cleanup validates their exact paths and ownership, uses no recursive
deletion, and checks a sibling canary.

The RED baseline is a documented mechanical private-method extraction of the
old loop, not pristine-parent RED. Existing controls validate that seam before
the new test bytes are frozen. Tests are not revised between RED and GREEN.
Local results do not constitute live production acceptance.

## Primary references

- [Stream.ReadAsync, .NET 10](https://learn.microsoft.com/en-us/dotnet/api/system.io.stream.readasync?view=net-10.0)
- [dotnet/runtime v10.0.0 Stream implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/IO/Stream.cs)

The runtime's `ReadAtLeastAsyncCore` is a reference for remaining-buffer slicing
and zero-read handling, not an implementation of this application's admitted
length, hash publication, or cancellation policy. No external project certifies
this Agent's production readiness.
