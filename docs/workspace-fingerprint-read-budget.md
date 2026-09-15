# Workspace fingerprint stream read budget

`WorkspaceFingerprintProvider.ComputeAsync` now bounds each file's logical payload reads by its admitted length plus one detection byte. A growing file is rejected without waiting for EOF. This is a fail-closed input fingerprint change, not a change to the Replay tuple or `workspace-input/v1`.

## Contract

- Capture file length and last-write time under the existing file-open policy. Keep the 250,000-file, 1,000,000-tree-entry and 20 GiB total admitted-length limits.
- Request at most the buffer capacity or remaining admitted bytes plus one, whichever is smaller. Use a positive one-byte EOF/growth probe when remaining is zero; avoid overflowing `remaining + 1`.
- A read that crosses the admitted length throws the existing file-changed `IOException` **before that entire read is appended to the hash**. The helper does not drain the source or perform another read after detecting excess.
- Continue through legitimate short reads. EOF with too few observed bytes still reaches the caller's unchanged length mismatch rejection. Final file length and last-write metadata checks remain.
- Check cancellation before and after each awaited read, including EOF, and before publishing the digest. A token canceled during a read is observed when that read completes even if the stream ignores the token. Empty workspaces also receive the publication check.
- The caller still owns/disposes the file stream and zeroes the entire pooled buffer before returning it, including exception/cancellation paths.
- Valid manifests retain ordinal canonical-path order, collision/link admission, exclusions, UTF8/NUL framing, decimal length fields and lowercase SHA256.

## Verification and limits

The test seam is a private mechanical extraction of the original loop, not a new public stream injection API. Existing fingerprint controls passed before the behavioral change. Frozen tests were run RED on this explicitly documented seam baseline, **not pristine-parent RED**, then unchanged GREEN after the repair. Tests use finite synthetic streams (including a finite escape guard), requested/returned-byte accounting, hash oracles, cancellation before/during/after reads, read failures, short EOF, borrowed-stream ownership and a `long.MaxValue` arithmetic probe. Tiny GUID-owned public fixtures verify independent v1 bytes, repeated calls, pooled-buffer erasure and cancellation triggered by the existing internal pool seam. Fixture cleanup validates owner/canary, canonical direct-child paths, ancestors and all entries before deleting only the owned fixture.

This bounds bytes delivered to the fingerprint loop, **not** native or buffered FileStream read-ahead. It does not forcibly interrupt a blocked OS read, establish an atomic filesystem/content/identity/link snapshot, prevent same-size same-timestamp substitution, or prove a Windows native append race. Cancellation racing after the final publication check remains outside an atomic guarantee. The total budget is still admitted file lengths; this is not a smaller global quota.

The `long.MaxValue` helper probe does not bypass the public 20 GiB limit or short-length rejection. Existing link tests may depend on host support; a passing test alone is not native-platform acceptance. Direct official Stream API/runtime reads informed short-read/cancellation review; no upstream implementation was imported or equivalent upstream budget asserted.

Scoped verification can establish only: `repository/local contract passed; live production acceptance pending`. Overall acceptance still depends on unresolved historical failures and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance. NuGet direct/transitive cached-assets auditing remains required; advisory-feed freshness is not inferred.
