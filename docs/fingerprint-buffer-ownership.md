# Fingerprint scratch-buffer ownership

## Contract

`WorkspaceFingerprintProvider` and `DeveloperSessionBaselineFingerprintProvider`
erase the **entire physical byte-array rental** with
`CryptographicOperations.ZeroMemory` in `finally`, immediately before returning
it to the pool. Erasure is performed while the provider still owns the memory,
not after `Return` and not delegated to the pool's optional `clearArray` flag.

This applies to successful hashing, empty inputs, cancellation after rental,
file-open failures and Developer baseline size-limit rejection. A failing pool
return cannot prevent the preceding erasure. The provider returns a successful
rental once and does not access it after transferring ownership. Public
constructors still select `ArrayPool<byte>.Shared`; internal constructors permit
an instrumented pool in regression tests without replacing real file I/O.

Fingerprinting includes private workspace payloads, not just files admitted for
model-readable tools. A dirty shared rental can retain those bytes beyond the
operation's ownership. This is an in-process scratch-memory confidentiality
boundary, **not evidence of external exfiltration**.

## Preserved behavior

- `workspace-input/v1`, `developer-session-baseline/v1`, and baseline schema `1`.
- Canonical path ordering, UTF-8/NUL framing, byte-length fields, raw content and
  per-file delimiters; unchanged inputs have the same SHA-256 manifest.
- Existing directory exclusions, canonical-path collision denial, link/reparse
  denial, file-count/size limits and final file-stability checks.
- Existing cancellation and exception propagation, including a pool-return
  exception superseding an earlier exception. No retry or fail-open fallback.
- Replay tuple:
  `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

The algorithm changes are limited to the pool seam and pre-return erasure.
No manifest, replay, configuration, package or deployment contract is redesigned.

## Deterministic regression coverage

`FingerprintBufferOwnershipTests` exercises 46 cases with newly owned real files:

- 24 success cases: both providers, four payload shapes, three pool-return modes.
- 12 failure cases: both providers, post-rent cancellation or an exclusively
  locked second file, and the same three pool-return modes.
- 6 baseline-limit cases: per-file or total-byte rejection after reading the
  first payload, crossed with the three pool-return modes.
- 4 controls: pre-cancelled tokens do not rent; unchanged public constructors
  agree with an independent v1 manifest oracle and preserve schema `1`.

The pool lends an oversized, prefilled 131,109-byte array, observes its entire
contents **at entry to Return**, then drops it, fills it with a new owner's
sentinel, or throws a specific synthetic exception. Tests require zero dirty
bytes before transfer, balanced ownership, unchanged fixture bytes, unchanged
errors and no writes to the new owner's sentinel. The manifest oracle does not
call the providers' hashing or normalization helpers. Multi-buffer fixtures
include binary and UTF-8 payloads and deliberately unsorted insertion order.

Before repair, with only a reversible internal pool seam added, the frozen suite
had 42 erasure failures and 4 passing controls. Twenty-four failing receipts
contained a synthetic marker from an actual file read; the other 18 demonstrated
uncleared prefilled rental contents. These are not 42 external disclosure events.

## Limits and acceptance

This erases the two providers' scratch rentals only. It does not guarantee
whole-process secret erasure, clear filesystem or OS caches, rewrite application
strings, erase hash/FileStream internals, prevent crash dumps, add general DLP,
or prove race-free filesystem snapshots. Cleanup still relies on normal
`finally` execution; abrupt process termination is not covered. A hostile pool
or concurrent unauthorized memory reader is outside this defense.

Targeted local regressions are not full-suite, cloud or live production
acceptance. Existing unresolved failures and live deployment requirements remain
independent release blockers.

## Primary references

Consulted with bounded, certificate-verified HTTPS; no reference bodies retained:

- [ArrayPool Return ownership and conditional clearing](https://learn.microsoft.com/en-us/dotnet/api/system.buffers.arraypool-1.return?view=net-10.0).
- [Pinned .NET runtime SharedArrayPool implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Buffers/SharedArrayPool.cs).
- [CryptographicOperations.ZeroMemory](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.cryptographicoperations.zeromemory?view=net-10.0).
