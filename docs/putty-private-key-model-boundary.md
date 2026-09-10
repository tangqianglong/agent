# PuTTY private-key model-read boundary

The shared sensitive-file policy treats `.ppk` files as credentials, regardless of
filename casing or whether their body is complete. File listing, explicit reads,
hashing and indexing reject or omit these paths. The extension rule precedes the
indexer's `README*` shortcut.

PPK uses a non-PEM versioned header. A case-insensitive `PuTTY-User-Key-File-`
marker anywhere in decoded content now denies explicit model reads and hashes,
and marks indexed content sensitive before preview truncation and semantic
analysis. Search omits sensitive entries. No key decoding, decryption, format
version allowlist or usable key material is necessary for this decision. Existing
strict Unicode handling applies; this does not introduce a permissive decoder.
The generic denial message does not contain the original content or project root.

Tests use **deliberately invalid synthetic material**, not generated private keys:
versions 2, 3 and a future-version sentinel, encrypted/plain metadata, six supported
Unicode encodings, mixed casing, a header after the model-preview boundary, opaque
`.ppk` paths and the README indexing shortcut. Public SSH/SSH2 material and ordinary
PuTTY documentation without a private-file header remain readable under the
existing policy. The original file bytes must not change during rejection.

## Limits

This is a conservative heuristic, not universal secret detection or a PPK parser.
A document quoting the private-file header is deliberately classified sensitive.
An unrecognized or transformed secret without a protected name/header can still
escape detection. Path listing does not inspect the body of arbitrary renamed
files; sensitive indexed files retain existing path/hash metadata while content
and semantic/search output are redacted. No metadata policy, Replay identity,
filesystem custody, provider security or process isolation contract changes.

Reference reviewed: PuTTY 0.83 manual, Appendix C (PPK private key file format),
fetched from its official distribution documentation over verified HTTPS. This
is a pinned-version reference, not a claim about the newest PuTTY release.

Scoped result: repository/local contract passed; live production acceptance pending.
Overall acceptance remains incomplete; this change alone is not production acceptance.
