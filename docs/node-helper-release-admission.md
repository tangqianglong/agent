# Node helper release identity admission (Windows candidate)

This check authenticates the **reviewed Node v24.20.0 win-x64/node.exe** against
its official signed release checksum manifest. It does not install or run Node,
select a "latest" release, or enable the experimental OTLP transport in the API.
The existing production CI unittest discovery includes its regression tests.

## Reviewed trust anchors

`tools/ci/validate_node_release_distribution.py` pins all of the following in
source, not caller JSON, command options, an environment variable, or a checksum
file shipped beside the executable:

- Node release and artifact identity, expected image length and SHA-256.
- Exact SHA-256 of the signed `SHASUMS256.txt` (binds the version even though the
  individual Windows artifact name is simply `win-x64/node.exe`).
- Exact SHA-256 of the official Node release keyring, from commit
  `5b7f55f4a7e35d1176d27a6b81b0c3c3b794216b` of `nodejs/release-keys`.
- Full signing and primary fingerprints
  `5BE8A3F6C8A5C01D106C0AD820B1A390B168D356`, and the reviewed signature time.

Official sources for review (the verifier never downloads these):

- `https://nodejs.org/dist/v24.20.0/SHASUMS256.txt`
- `https://nodejs.org/dist/v24.20.0/SHASUMS256.txt.sig`
- `https://github.com/nodejs/release-keys/tree/5b7f55f4a7e35d1176d27a6b81b0c3c3b794216b`
- `https://github.com/gpg/gnupg/blob/master/doc/DETAILS`

Changing the release requires reviewing the official release identity, signer
and key lifecycle, then updating and testing these source pins together. This is
an offline reviewed snapshot, **not current revocation or vulnerability status**.
Do not fetch an unreviewed new key merely because verification failed.
`gpgv` assumes the supplied keys are trusted and explicitly does **not** check
key expiration or revocation. Rejecting error statuses is defense in depth, not
proof of those key-lifecycle checks; they remain a separate release review.
See `https://www.gnupg.org/documentation/manuals/gnupg/gpgv.html`.

## Before packaging the candidate

Supply six absolute paths with no traversal, symbolic links or junctions:

```text
python -B tools/ci/validate_node_release_distribution.py \
  --image <reviewed-node.exe> --manifest <SHASUMS256.txt> \
  --signature <SHASUMS256.txt.sig> --keyring <reviewed-pubring.kbx> \
  --gpgv <trusted-gpgv-executable> --scratch <existing-private-evidence-directory>
```

The caller must control the scratch directory, OS, namespace and `gpgv` tool plus
its native dependencies. The gate hashes the verifier before/after execution for
custody; this does not bootstrap trust in an arbitrary caller-supplied verifier.
It snapshots bounded metadata, uses an isolated keyring/home and no shell, and
requires process exit 0 **and** exactly one authorized `GOODSIG`/`VALIDSIG` pair.
It rejects weak/expired-signature/error/unknown statuses (including revoked-key
status if emitted), foreign primary/subkeys,
ambiguous checksum entries, wrong versions and modified/incorrect images.
A 30-second timeout kills and waits for the verifier process. This is not a
sandbox or a generic hostile process-tree/output containment facility.

Success emits a JSON receipt to stdout. Failure emits a redacted message to
stderr with exit 1, and emits no successful receipt. Each verification retains
its bounded snapshots and raw gpgv diagnostics under the supplied scratch root;
these diagnostics are untrusted data. There is no global key import, user-keyring
lookup, runtime installation, deletion, certificate-store write or network fetch.
MSYS gpgv on Windows needs relative keyring paths inside that private working
directory; an absolute `F:` keyring path is interpreted as a key-resource URL.

## Boundaries still open

This is a prerequisite for candidate packaging, **not** a signed/atomic deployer
and not proof that a later reopened executable is unchanged. The candidate's
reviewed runtime handle lease remains required at eventual launch. File stat /
no-follow checks in this packaging gate do not claim safety against hostile
same-token namespace mutation. Keep packaging inputs and scratch private.

Do not promote the candidate on this receipt alone. Main Windows full-chain TLS
failures, helper signed/atomic deployment, native DLL provenance, Node/OpenSSL
SBOM/license/vulnerability review, and real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR/Collector acceptance remain separate requirements.

**repository/local contract NOT passed; live production acceptance pending**
