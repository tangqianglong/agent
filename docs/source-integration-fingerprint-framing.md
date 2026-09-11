# Source-integration fingerprint encoding boundary

`SourceIntegrationFingerprintProvider` binds the complete patch set and affected-path
pre/post trees to the durable source-integration journal. The production coordinator
computes this fingerprint before its initial `GetOrCreateAsync` journal admission.
This change hardens that existing provider; it does not replace the journal or
introduce a different dispatch/recovery path.

## Reproduced gap

The original field writer used `Encoding.UTF8.GetBytes(string)`. In executable tests
of the public provider, 30 malformed WorkItemId/BaseCommitSha inputs and 10 malformed
relative-path inputs were admitted with exactly the same PatchSetHash as valid text
containing the encoder's replacement characters. These are lossy encoding identity
collisions, not a cryptographic SHA-256 collision or proof of a live exploit.
Original/NewContent already had strict validation in TextContentHasher; 30 controls
confirm that pre-existing rejection. No filesystem access to malformed paths occurs
in these Create tests.

The original writer also allocated an entire UTF-8 byte array for each field. Twelve
pre-created 512-Ki UTF-16-code-unit fields (ASCII, BMP and supplementary characters;
WorkItemId, BaseCommitSha, NewContent, OriginalContent) exceeded a 128-KiB per-call
managed temporary-allocation budget. Input construction and warm-up are excluded.
This does not measure total process memory, native allocations, upstream input
retention or an attacker's ability to reach the provider with such payloads.

## Contract

- Strict UTF-8 rejects malformed UTF-16 rather than substituting U+FFFD. Valid U+FFFD
  remains valid and is not removed, normalized or forbidden.
- The entire field is counted/validated before its header is appended. No complete
  fingerprint is returned for invalid input. Failure remains a generic
  InvalidDataException with no source characters, inner exception or exception Data.
- Versions remain `source-patch-set/v1` and `source-affected-tree/v1`. Every field is
  still either byte `00` for null, or byte `01`, a signed 32-bit big-endian UTF-8 byte
  length, and the exact UTF-8 payload. Empty and null remain different; embedded NUL
  bytes and BOM characters are payload, not delimiters.
- Existing ordering, case canonicalization, hash casing, patch simulation, original
  evidence validation and affected-path count constraints are unchanged.
- Encoding uses a 4096-byte stack scratch region and at most 1024 UTF-16 code units
  per chunk. A per-field Encoder preserves split surrogate pairs and flushes at the
  final chunk. Scratch is zeroed in finally. No whole-field UTF-8 byte array remains
  in the production field writer.
- Legitimate supplementary Unicode retains its exact old fingerprint. A test-only
  legacy binary-frame reference plus independently calculated golden patch/pre/post
  digests guard compatibility, including all three operations and uppercase hashes.

For the golden fixture in SourceIntegrationFingerprintProviderTests:

```text
PatchSetHash 938404f095b0c620084a855f8facb37c1640cd1fc5e715110de9c93af28b7afd
PreTreeHash  85ac4e2a9b2a08f31dff7466e85068d8e3bc90698c3a1b7f44a50bb0c5ebae27
PostTreeHash 94df4668990ccafb347971d27e49c920dc4d3cc81d48a334f371936cf9101771
```

## Limits and operations

This is not an overall input-size, CPU, wall-clock, RSS, journal-storage or collection
cardinality budget. The provider still receives caller-owned strings and constructs
its existing collections. UTF-8 prevalidation adds a linear pass. Caller mutability
and concurrent access contracts are not changed. No Unicode normalization or a new
JSON canonicalization format is introduced.

Previously persisted malformed-UTF-16 payloads are intentionally no longer admitted
by this provider. Do not reinterpret them as replacement text, rewrite a journal or
bypass rejection to resume a task; use the existing operator investigation/recovery
process. The tests do not prove that any such journal records exist.

Coordinator, journal implementations, PatchApplier, shared TextContentHasher and Replay
are unchanged. No live SQL/provider/GitHub Actions/Azure/Kubernetes/OIDC/Sigstore/GHCR
acceptance is implied by repository tests. NuGet direct/transitive audit is retained;
cached asset auditing does not independently attest vulnerability-feed freshness.

Replay remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

Scoped completion requires the frozen tests, related regressions and local Gates:
`repository/local contract passed; live production acceptance pending`.
This does not erase other known repository failures or establish production acceptance.

## Primary references

- Microsoft UTF8Encoding: replacement fallback and strict error detection:
  https://learn.microsoft.com/en-us/dotnet/api/system.text.utf8encoding?view=net-10.0
- Microsoft UTF8Encoding.GetEncoder: preserving state across consecutive blocks:
  https://learn.microsoft.com/en-us/dotnet/api/system.text.utf8encoding.getencoder?view=net-10.0

These are encoding/API references, not a claim that this custom binary v1 frame is
JSON Canonicalization Scheme, or that .NET 10 is the latest runtime.
