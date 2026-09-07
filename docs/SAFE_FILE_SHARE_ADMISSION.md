# Safe workspace file sharing admission

`SafeFileAccess` reads bytes, decoded text, hashes and bounded workspace copies
through an owned no-follow file handle. On Unix, it must also acquire a shared,
nonblocking advisory lock on that **same handle** before returning it to a reader.

## Why this is separate from no-follow admission

An ordinary path-based .NET `FileStream` uses advisory `flock` sharing on Unix:
`FileShare.None` requests exclusive ownership. Wrapping a descriptor obtained from
`libc open` in `FileStream(SafeFileHandle, ...)` does not repeat that path-based
initialization. Before this repair, a locked test project could therefore be read
and included in a shell/durable test dispatch on Linux. The existing discovery
rejection tests exposed four such dispatches in actual hosted CI.

No-follow opens and canonical containment are still necessary. Sharing admission
does not replace them, re-open a path, or admit an otherwise rejected linked file.

## Contract

- Keep the existing no-follow, close-on-exec and nonblocking open flags.
- Acquire `LOCK_SH | LOCK_NB` on the owned regular-file candidate, not a separate
  probe handle; directory handles do not take this lock.
- A conflicting exclusive lock must fail immediately. Any other lock error,
  including unsupported filesystem locking, also fails closed. Do not retry,
  ignore the error, disable locking, or fall back to an ordinary pathname read.
- Dispose the owned handle on every exception before returning it. Preserve the
  original failure through the existing sanitized safe-read exception boundary.
- Hold the handle and sharing lock for the complete bounded read/hash/copy,
  including asynchronous destination writes. Disposal on success, cancellation or
  destination failure ends this ownership; no shared lock may leak after return.
- Preserve byte limits, canonical/path checks before and after reads, cancellation,
  content-hash admission and complete-tree-before-dispatch behavior.
- Windows native sharing flags and all other safe-read methods remain unchanged.

## Limits and operational consequences

These are **cooperative advisory locks**, not content immutability, a process
sandbox, or Windows-granular sharing on Unix. Noncooperating writers can still
modify a file; shared owners may coexist. Content-drift checks remain required.
Network and unusual filesystems need separate live acceptance. Filesystems that
cannot grant this lock are deliberately unavailable for safe reads; do not turn a
failed lock into permission to dispatch. macOS runtime acceptance is also pending.

## Regression evidence

`SafeFileShareAdmissionTests` covers exclusive-owner denial and subsequent release
for bytes/text/hash/copy, compatible shared readers, and lock lifetime/release on
successful, cancelled and failed asynchronous copies. The source contract guards
same-handle nonblocking admission and unconditional cleanup/rethrow. Existing
`DotnetTestDiscoveryAdmissionTests` must continue rejecting **all four** locked-file
variants with zero shell/durable dispatch; do not weaken or skip those tests.

Windows-local cases do not prove Unix runtime acceptance. The independent actual
Linux failures remain the runtime baseline until the new revision's hosted tests
finish. Overall repository and live production acceptance are not established.

## Primary implementation references

- dotnet/runtime `v10.0.0`, `SafeFileHandle.Unix.cs`, file-sharing initialization
  and descriptor ownership; `Interop.FLock.cs`, shared/nonblocking lock operations.
- Linux man-pages `flock(2)`, advisory semantics and open-file-description lifetime.
- Apple XNU `flock(2)`, shared/nonblocking lock behavior and descriptor lifetime.

Exact fetched URLs, byte lengths and hashes are retained in classified research
records. These reviewed sources are not a claim to the latest upstream version.
