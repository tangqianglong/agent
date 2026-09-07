# Safe file read lock ownership and release

`SafeFileAccess` acquires Unix shared, nonblocking advisory admission on the same
owned no-follow file descriptor used for reading. The native acquisition is not
registered in .NET `SafeFileHandle`'s internal lock bookkeeping. Directory handles
do not acquire these locks. Flags, containment, file limits and reader shares are
unchanged.

## Read lifetime

SHA256, byte/text reads and bounded file copying explicitly unlock their owned
file admission before disposing the `FileStream` or closing its handle. The outer
handle owner remains responsible for closing the descriptor. Nested `finally`
blocks guarantee stream disposal even if unlocking throws, and handle disposal
even if stream disposal throws. Cleanup includes validation/argument/size failures
before stream construction, cancellation and destination errors. Admission stays
held through final handle/path validation. There is no second pathname open,
widened share, polling, sleep, GC dependence or lock-disable fallback. Windows
retains its native handle-sharing behavior.

Unlock failure is a sanitized read failure, not success; mandatory cleanup still
runs. This cannot guarantee successful unlock/close after an OS failure or abrupt
process death. Advisory admission is not a snapshot, immutability guarantee or
exclusion against writers ignoring locks. Destination bytes may already exist
when a copy fails; callers retain existing partial-output handling obligations.

## Regression scope

Portable tests cover early returns, validation/limits, cancellation and the
existing read/hash/copy sharing and disposal lifetimes. Source-contract cases
require each owning read to release admission before stream disposal and require
fail-closed native unlock without retry or fallback.

The new Linux theory pauses the actual asynchronous copy and duplicates its
owned source descriptor using `dup`. It requires exclusive open to fail during
the copy and succeed after success, cancellation or a controlled destination
error, while the alias remains open. It inspects only its owned fixture's
matching descriptor, does not reopen the source to create the alias, does not
fork, and does not mutate runtime-private state. Cleanup closes the alias and
drains the copy even if assertions fail. On non-Linux hosts the new Linux theory
is explicitly skipped; portable tests still execute. The fixture models shared
open-file-description lifetime, not how a descriptor escaped in a deployment.

Actual hosted475 recorded two post-completion exclusive-open failures. Their
cause is not established by this change. Hosted476 did not list these failures
in minimal console output, which is not named-case acceptance. The existing
close-on-exec flag was already present and is unchanged. Windows results cannot
establish Linux/macOS acceptance; inspect hosted mandatory results separately,
including the diagnostic projection added in round477.

## Primary references

- `https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/Microsoft/Win32/SafeHandles/SafeFileHandle.Unix.cs`
  proactively unlocks its own tracked flock before close. This pinned reference
  does not establish the hosted servicing version or cause of its failures.
- `https://man7.org/linux/man-pages/man2/flock.2.html` describes locks associated
  with open file descriptions, shared by duplicated descriptors, and explicit
  unlock versus closing every alias.
- `https://github.com/apple-oss-distributions/xnu/blob/main/bsd/man/man2/flock.2`
  documents Darwin advisory locks; Darwin was not executed locally.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
