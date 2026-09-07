# Ordinary patch preparation budget

`Agent:MaxPatchPreparationBytes` defaults to **16,000,000 bytes**, with a validated range of **1..64,000,000**. Environment equivalent: `Agent__MaxPatchPreparationBytes`. It is separate from `Agent:MaxDeveloperEditPreparationBytes` (developer-tool preparation) and from workspace/index limits. `Agent:MaxPatchFiles` also limits the ordinary writer's operation count, including repeated paths; default20, valid1..100,000. Invalid values fail closed during host registration and at a directly constructed ordinary writer.

Production DI supplies the bound AgentOptions to PatchApplier. Existing one/two-argument direct constructors use the same finite defaults. This deliberately rejects oversized calls previously admitted; increasing the limit within its validated range requires the operator to assess worker concurrency and available memory. The exception does not contain file paths or contents.

## Accounting and behavior

Before any await or mutation, the writer freezes the bounded list and references to immutable change strings. It charges two bytes per UTF16 code unit of FilePath, OriginalContentHash, OriginalContent, NewContent, UnifiedDiff and Reason across all changes. For each operation it also charges every observed original file byte and every proposed UTF8 byte. Repeated and no-op changes are charged every time; returning one collapsed rollback snapshot does not refund preparation. Proposed bytes are reserved using GetByteCount before encoding. Existing files are read using the remaining capacity, with an opened-stream length precheck and an actual capacity+1 overflow probe; oversized is rejected, never interpreted as missing or empty. A Create rejected because the file already exists does not read that file.

This is incremental per-call logical payload/work admission. A later source-state overflow can happen after earlier operations committed; the existing conditional compensation restores the committed prefix only if observed state still matches known applied/original evidence. External drift and lease loss retain their fail-closed semantics. No all-files atomic preflight or atomic filesystem transaction is claimed.

## Limits

Input strings may already have been allocated upstream. Accepted reads, decoding/hash validation, temporary stream buffers, rollback snapshot clones and GC/runtime overhead still allocate memory. The configured value is **not** a peak-memory, RSS, native-memory, process-wide, cross-call or concurrent-worker cap. Patch header strings and unrelated request objects are not included. MaxPatchFiles bounds plan object count separately. Mutation before the first await from an unsynchronized concurrent thread is not an atomic object snapshot guarantee.

The durable ApplyPatchSet manifest/executor protocol and Replay tuple are unchanged. The compatibility path without a durable executor invokes the ordinary writer per patch, so this setting is not a whole-patch-set aggregate quota. Restart-durable recovery, authenticated rollback receipts, native no-follow and atomic compare-and-swap are not added. Legacy rollback tokens without applied-state evidence continue to fail closed.

Repository/local validation is not live production acceptance. Remaining full-suite failures and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance must remain visible.
