# Patch-set input admission

SourceIntegrationCoordinator uses PatchApplier.ApplyPatchSetAsync for both apply and rollback. That entry now admits the complete multi-patch input before manifest normalization/hashing, filesystem observation, or any durable-executor dispatch. This closes the gap left by the ordinary per-patch writer budget.

| Agent setting | Default | Inclusive valid range |
| --- | --- | --- |
| MaxPatchSetPreparationBytes | 16,000,000 | 1..64,000,000 |
| MaxPatchSetChanges | 1,000 | 1..100,000 |

Environment equivalents are Agent__MaxPatchSetPreparationBytes and Agent__MaxPatchSetChanges. Production registration validates both settings and supplies bound AgentOptions through the existing PatchApplier descriptor. One/two-argument direct constructors retain finite defaults; invalid directly supplied options also fail closed at the entry boundary. Limits are captured for each call, not reread after awaits.

## What is counted

Across every input FilePatch, charge two bytes per UTF16 code unit of FilePath, OriginalContentHash, OriginalContent, NewContent, UnifiedDiff and Reason, plus the exact proposed UTF8 byte count of OriginalContent and NewContent when present. Reserve using GetByteCount, not by allocating UTF8 byte arrays. Repeated/no-op paths, overwritten intermediate content, and create-then-delete sequences all count even if the final durable manifest collapses them to one or zero mutations. MaxPatchSetChanges counts operations across all patches, not distinct file paths. Since every valid patch is nonempty, the same maximum bounds the outer patch-list allocation.

The admitted private plan copies list shape and references to immutable string values before any await. No caller-owned FilePatch object is used later. Oversized input is rejected with a content/path-free preparation exception before any prefix writes or executor calls. This is an input admission guarantee, not a promise that all later filesystem or durable operations succeed atomically.

## Compatibility and recovery

Already-admitted valid inputs retain the same manifest construction, deterministic path ordering, relative-path/action identity, handler/schema versions, Apply/Rollback comparison semantics and durable recovery behavior. Replay remains openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec. Durable journal payloads and receipts are not changed.

The compatibility path without a durable executor also receives the whole-set input admission/freeze before its first ordinary call. Its existing MaxPatchPreparationBytes/MaxPatchFiles checks still apply separately to each patch, including physical before-state bytes; later physical-state overflow can still leave earlier compatibility calls completed. No restart-durable or all-files transaction claim is added.

This intentionally rejects oversized inputs that earlier versions admitted. Operators must assess saved/in-flight patch sets and worker concurrency before rollout. Raising a limit within the validated range may admit a previously over-limit request; it does not repair corrupt state. Do not truncate a patch set or split it into separately identified durable mutations to evade admission/recovery identity. Out-of-range settings cannot disable the boundary.

## Honest limits

This is logical input/work admission, NOT a peak managed-memory, RSS, native-memory, process-wide, cross-call, concurrent-worker or pre-deserialization limit. Input strings already exist upstream. Physical observations, hashing/normalization temporaries, manifests, encoded request copies, journal/executor objects and GC overhead can still allocate. UTF16/UTF8 accounting does not assert every transient byte is counted. Patch header strings, suggested commands, context and allow-list metadata are not counted. Existing opened-stream physical-observation bounds remain separate. Mutating caller collections concurrently before the snapshot finishes is not an atomic object-snapshot guarantee, but all admitted plan allocation counts are validated before use and no dispatch occurs until the snapshot completes.

The targeted recording-executor tests validate entry admission, exact request bytes/versions and file states; they do not establish live SQL journaling. Existing durable-executor and source-integration suites remain necessary. Local Gates are not GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR production acceptance.
