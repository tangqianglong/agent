# Strict UTF-8 admission for Host Git process output

## Contract

Verified canonical Host Git now requires both complete retention and strict UTF-8
for stdout and stderr. This is an internal execution requirement, not a caller
option. Canonical aliases are resolved by the existing executable identity
provider. Git remains on Host even when the configured backend isolates dotnet
in Docker.

The process reader consumes each freshly redirected, unread base stream with a
strict `UTF8Encoding(false, true)` decoder. BOM auto-detection is disabled, and
there is no encoding preamble to strip. Therefore a valid UTF-8 BOM is retained
as literal U+FEFF; it is not silently removed. UTF-16/UTF-32 BOMs do not change
the decoder. Invalid leading bytes, continuations, overlong forms, surrogate
encodings, out-of-range scalars and incomplete EOF sequences reject the result.
A correctly encoded literal U+FFFD remains valid text; rejection is based on
bytes, not searching the decoded output for replacement characters.

Only the strict wrapper is owned by its read task. It leaves the original base
stream open, so Process retains stream/handle ownership. The original redirected
reader is never used before wrapping. The task disposes its wrapper when reading
settles, including faults; existing bounded drain and late observation paths
remain responsible for pending reads during abnormal process settlement.

Decoder failures become sanitized IO failures without the decoder exception or
its byte payload attached. Existing termination confirmation, independent stream
drain, cleanup admission/bounds, fixed diagnostics and indeterminate outcome
handling remain in force. An invalid stream cannot return the other stream as
successful evidence. Pooled character arrays are erased in their entirety before
return, including on decoding failures. This does not claim erasure of every
framework-private decoder buffer or immutable managed string.

## Compatibility and limitations

- Non-Git output keeps its existing platform decoder, BOM behavior and bounded
  excerpts. Complete-output retention and the eight-times character transfer
  bound remain unchanged. Character limits count UTF-16 code units, not bytes
  or Unicode scalar values.
- No public `ShellCommand`, serialized `CommandResult`, durable fingerprint,
  canonical Git arguments, hardened Git environment profile or Replay tuple
  changed. `RequireUtf8Output` is an internal invocation flag; adding an
  environment variable with that name cannot disable admission.
- The supported Host Git output protocol is UTF-8. Repository configuration can
  influence Git output encoding; non-UTF-8 configuration is not silently repaired
  or retried. This change rejects malformed UTF-8, not every byte string produced
  under a wrong declared encoding: some other encodings overlap valid UTF-8.
  Valid UTF-8 alone does not attest the original message encoding, authorship,
  repository configuration, semantic authenticity or historical/custom backend
  result provenance. Existing evidence/content checks are still required.
- A command may have mutated the repository before output admission fails.
  **Never blindly retry a mutation.** Reconcile through existing validated state
  and recovery policy; failure is not proof that no side effect occurred.

## Verification

The byte-exact fixture writes raw stdout/stderr rather than relying on its own
console encoding. It covers malformed sequences and encoding-switch BOMs, valid
supplementary/decomposed Unicode, literal U+FFFD/U+FEFF/NUL, exact retention,
multibuffer prefixes, all canonical executable aliases, attempted caller opt-out,
non-Git compatibility, termination/drain/cleanup/indeterminate behavior and pool
erasure. Fragmented-stream controls split UTF-8 sequences across reads and test
incomplete EOF. GitTool controls exercise real hard policy and Host/Docker routing
without changing command arguments or the authorized environment profile.

The prior complete-output fixture changes only its Windows synthetic producer's
encoding to UTF-8. Its existing test names, data and assertions remain unchanged;
its historical roundtrippable Unicode payload is retained. The new tests add the
full supplementary Unicode requirement. The prior eight read-only native Git
controls remain part of the regression union; no new repository is created.

TDD and command receipts are maintained in the classified round628 evidence
report, alongside the inherited test/project/outcome union and cached direct plus
transitive NuGet vulnerability audit. A cached audit cannot independently attest
advisory-feed freshness. Local controls are not live production acceptance.

## First-party references

The following pinned sources were read over HTTPS; no upstream implementation
was copied into this repository:

- dotnet/runtime v10.0.0, `System.IO.StreamReader` constructor/detection behavior:
  https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/IO/StreamReader.cs
- dotnet/runtime v10.0.0, Windows redirected-process stream creation:
  https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.Windows.cs
- git/git v2.51.0, pretty options `--encoding` and verbatim fallback:
  https://github.com/git/git/blob/v2.51.0/Documentation/pretty-options.adoc
- git/git v2.51.0, `i18n.logOutputEncoding`:
  https://github.com/git/git/blob/v2.51.0/Documentation/config/i18n.adoc

The scoped acceptance statement is valid only after its recorded gates pass:
`repository/local contract passed; live production acceptance pending`.
Inherited full-repository failures and all outstanding live acceptance still
prevent an overall production-acceptance claim.
