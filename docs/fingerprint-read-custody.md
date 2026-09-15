# Fingerprint read custody

Both workspace-input/v1 and developer-session-baseline/v1 retain their existing canonical ordering, framing and digest bytes for admitted stable inputs. The Developer schema remains1. Replay versions and replay digest are unchanged.

## Read boundary

Safe tree enumeration is not permission to reopen a pathname without validation later. After enumeration and payload-buffer rental, both fingerprint providers validate the root and all its filesystem ancestors again, including an empty manifest. Each file is then consumed through SafeFileAccess.WithValidatedReadStreamAsync:

1. Validate the root, ancestors and the contained file path.
2. Open a no-follow root handle and obtain its canonical path; open a no-follow file handle.
3. Validate the opened file type and canonical containment, then revalidate the root/ancestors and file path before calling the internal consumer.
4. Read from that same opened handle. The fingerprint consumer keeps its existing bounded growth/EOF probe, cancellation checks, captured byte budgets, metadata checks and v1 hash framing. Initial and final timestamps are also obtained from the opened handle; the existing final pathname metadata check remains.
5. After the awaited consumer returns, check cancellation and revalidate the root/ancestors, opened handle and contained pathname. Before returning the digest, validate the root once more.
6. On every exit, release any Unix read lock before disposing the stream/descriptor. The provider continues to zero its entire rented buffer before returning ownership to the pool.

The internal callback borrows the stream for its awaited lifetime only. It must not dispose or retain a usable handle. This is an internal production composition boundary, not a new public API or an injected filesystem-race seam.

## Sharing and platform behavior

On Windows the fingerprint file handle retains FileShare.Read, with neither write nor delete sharing, plus OPEN_REPARSE_POINT, SEQUENTIAL_SCAN and OVERLAPPED. The FileStream is constructed with isAsync:true. Existing SafeFileAccess hash/read/copy callers retain their previous Read|Write/default synchronous-handle behavior; they are not silently tightened or loosened by this change.

On Linux/macOS the helper reuses the existing no-follow, regular-file validation and advisory lock/unlock implementation. The new runtime tests in this round were executed on Windows; they do not constitute Linux/macOS native acceptance, nor a claim of mandatory Unix writer exclusion.

Unauthorized path traversal during fingerprint reads maps to the providers' established fail-closed exception families. Existing ordinary budget-overflow IOException/InvalidOperationException behavior, cancellation token identity, buffer erasure and policy capture remain covered by inherited tests. No fallback follows a link or returns a digest after a validation failure.

## Evidence and limits

The frozen27-case regression file compiled against pristine production.10 cases demonstrated real provider digest admission after a deterministic ArrayPool.OnRent directory substitution:6 with payloads and4 empty manifests.7 additional failures were due to the new internal helper being absent, not demonstrated native-handle bypasses.10 controls passed. All27 identical frozen cases pass after the repair.

Tests use GUID-owned bounded fixtures, marker/canary checks, a10-second junction-creation deadline and allowlisted nonrecursive cleanup. Controls cover independent v1 digests at zero/small/multi-buffer lengths, unchanged empty manifests, cancellation, callback success/failure/cancellation, stream disposal and Windows writer-sharing denial. The no-delete share setting is source-reviewed; the second conflicting writer-open assertion is not an independent native DELETE-access probe.

The tests establish stable post-discovery substitutions and safe rejection, not nanosecond native race coverage, atomic whole-tree snapshots, hard-link alias isolation, mandatory Unix locks, blocked-I/O interruption, or protection against every same-size/same-timestamp in-root replacement. Root/path checks and canonical opened-handle checks are sequential observations. Further native adversarial and live deployment acceptance remains required.

Scoped conclusion after related regression/Gate validation: repository/local contract passed; live production acceptance pending.
Overall production objective: repository/local contract NOT passed; live production acceptance pending.
