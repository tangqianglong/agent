# Azure Key Vault Developer receipt signer overlay

This overlay is an example and is deliberately not referenced by the production base. Do not apply
it unchanged. Release automation must replace the tenant ID, client ID, versioned Key Vault key URI,
signing-key ID, trust-bundle digest/sequence and any environment-specific proxy identity in one
reviewed rollout.

The overlay performs an atomic provider transition:

- selects `azure-key-vault` and removes `SigningKeyPath`;
- removes the local private-key init container, volume and application mount;
- projects a Worker-only service-account token with audience `api://AzureADTokenExchange`;
- pins the token path, tenant, client, versioned Key Vault key URI and explicit HTTP CONNECT proxy;
- retains the digest-pinned public trust bundle used for local signature verification;
- keeps `automountServiceAccountToken: false`; only the named projected token is mounted.

The federated credential must bind the exact subject
`system:serviceaccount:coding-agent-system:coding-agent-worker`. Grant only the Key Vault data-plane
sign action for the exact reviewed key and validate the rendered overlay before rollout. The egress
proxy remains the sole path to Microsoft Entra and Key Vault; do not authorize direct public egress or
use ambient `HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY` or `NO_PROXY` as an authorization source.

## Two distinct validation boundaries

`tools/ci/validate_azure_key_vault_overlay.py` validates the repository's reviewed example source
patches and the Kustomize-rendered example. That gate proves the provider switch and mount invariants,
but the example intentionally contains placeholder tenant, client, key, signing-key and trust values.
Its success is not approval to deploy the example artifact.

Before a production apply, the release orchestrator must run
`tools/ci/validate_azure_key_vault_release_manifest.py` against the final environment-bound rendered
manifest. The accompanying `coding-agent-azure-key-vault-release-expectations/v1` JSON must bind the
exact rendered-manifest SHA-256, source commit, change ID, Namespace, Worker Deployment and
ServiceAccount, federated subject, tenant/client UUIDs, versioned Key Vault URI, signing-key ID,
projected-token contract, explicit CONNECT proxy, and versioned trust Secret/digest/sequence.

The expectations file is not self-authorizing. A second strict
`coding-agent-azure-key-vault-release-toolchain/v1` manifest must bind the same source commit, the
release-expectations schema, the exact validator path/SHA-256 and the exact overlay-helper
path/SHA-256. The byte-level SHA-256 values for both manifests, the expected source commit, and the
change ID must be supplied independently by a protected change-control or release-control plane:

```bash
python3 tools/ci/validate_azure_key_vault_release_manifest.py \
  --manifest "$RELEASE_RENDERED_MANIFEST" \
  --expectations "$APPROVED_AZURE_EXPECTATIONS" \
  --toolchain-manifest "$APPROVED_AZURE_TOOLCHAIN" \
  --expected-expectations-sha256 "$APPROVED_EXPECTATIONS_SHA256" \
  --expected-toolchain-manifest-sha256 "$APPROVED_TOOLCHAIN_SHA256" \
  --expected-source-commit "$APPROVED_SOURCE_COMMIT" \
  --expected-change-id "$APPROVED_CHANGE_ID"
```

The release validator rejects placeholders, unversioned keys, unexpected Developer receipt settings,
local private-key material anywhere in the manifest, ambient proxy/client-secret injection, identity or
token drift, insecure token file mode, unstable/symlinked/reparse/hardlinked inputs, BOM/CRLF and
post-validation file replacement. It also hashes its entrypoint and overlay helper against the externally
pinned toolchain manifest, executes the helper directly from the verified snapshot bytes, and rechecks
all toolchain files before success. Retain the manifest, expectations bytes, toolchain-manifest bytes,
both external digests and the command result as one release record.

This in-process self-check is defense in depth, not its own root of trust: a protected launcher or pinned
verifier image must establish which entrypoint is executed and must verify or independently pin the
entrypoint/toolchain digest before trusting stdout. Never execute arbitrary workspace code first and
then treat that code's self-reported success as provenance.

This validator covers the Azure signer release boundary only. It does not approve the base manifest's
application/sandbox image digests, deployment-route artifacts, TLS Secrets, SQL endpoint, NetworkPolicy
expectations, storage class, or other environment placeholders; those still require their dedicated
release and target-cluster acceptance gates.
## Protected verifier OCI trust boundary

Production verification must use the checkout-independent workflow
`.github/workflows/verify-azure-key-vault-release.yml`; invoking the repository validator directly is
not the final trust boundary. The verifier image is released only by
`.github/workflows/release-azure-key-vault-verifier-image.yml` from a protected
`azure-verifier-v*` tag. The release uses an exact five-job topology: source contract, two build jobs,
comparison/scan, and attestation/signing. The two no-cache builds run in distinct GitHub-hosted Ubuntu
jobs/runners with pinned Buildx/BuildKit and no OIDC/attestation permission. Each uploads immutable
build evidence by artifact ID. The checkout-free, read-only coordinator revalidates both evidence objects,
requires identical OCI digests and distinct job identities, fails closed on HIGH/CRITICAL Trivy findings,
and publishes CycloneDX plus reproducibility evidence. The protected attestation/signing job downloads the
coordinator candidate and independently redownloads both original build artifacts by immutable ID. It requires
archive-digest verification, all three `SHA256SUMS`, semantic validation of both original build evidence files,
and byte equality between each candidate copy and its original artifact. Before signing, it also queries the
canonical GitHub Artifact REST endpoint with the job token. Before network I/O, it revalidates an explicit `GET`, an absent request body, and an exact four-header set: `Accept`, bearer `Authorization`, the fixed `User-Agent`, and `X-GitHub-Api-Version`. The client disables ambient proxies, rejects every
redirect, requires the final response URL to remain exact, and rejects `SSLKEYLOGFILE` plus OpenSSL CA file/path
environment overrides before creating a TLS context. That context requires TLS 1.2 or newer, certificate and
hostname verification, no key logging and a non-empty CA store. An HTTP 200 response must have exactly one
supported JSON `Content-Type`, an absent or UTF-8 charset, and no content coding other than optional `identity`.
Duplicate or coexisting `Content-Length`/`Transfer-Encoding` values are rejected; framing must be a canonical bounded
content length or a single `chunked` value, and any declared length must equal the bounded body before JSON decode.
The response must exact-match the service-side
artifact ID, archive digest, name, expiry, positive size, API/archive URL, workflow run, head SHA and repository
identity. The resulting `artifact-metadata.json` is covered by the final release inventory. Only after those checks rebind all three artifact
ID/digest pairs and the exact image digest may it publish GitHub SLSA/CycloneDX attestations and a keyless Cosign
signature. The final `release-inventory.json` is then signed with keyless `cosign sign-blob`, verified
against the exact GitHub OIDC issuer and protected workflow identity, and uploaded with its bundle, signature
and verification record.

Configure the protected `production-azure-key-vault-release-verification` environment with these
exact variables copied from the reviewed verifier release inventory:

```text
AZURE_KEY_VAULT_RELEASE_VERIFIER_IMAGE=ghcr.io/...@sha256:<64-lowercase-hex>
AZURE_KEY_VAULT_RELEASE_VERIFIER_CERTIFICATE_IDENTITY=https://github.com/<owner>/<repo>/.github/workflows/release-azure-key-vault-verifier-image.yml@refs/tags/azure-verifier-v<semver>
AZURE_KEY_VAULT_RELEASE_VERIFIER_SOURCE_COMMIT=<40-lowercase-hex>
AZURE_KEY_VAULT_RELEASE_VERIFIER_SOURCE_REF=refs/tags/azure-verifier-v<semver>
```

The verification workflow must receive the reviewed three-file release artifact by exact workflow run ID
and immutable numeric artifact ID, plus four independent approval values: expectations SHA-256,
toolchain-manifest SHA-256, application source commit and change ID. It must select the artifact with
`artifact-ids` and exact repository/run bindings, keep `merge-multiple: false` and `digest-mismatch: error`,
and reject artifact-name or pattern selection. It verifies the exact Cosign certificate identity and GitHub OIDC issuer, then verifies the
registry-published SLSA and CycloneDX attestations against the exact verifier source ref, source commit
and signer workflow. It pulls only the configured digest and fails closed unless Docker inspection reports exactly
`linux/amd64`, the sole `RepoDigests` entry is the configured digest reference, the runtime user and
exec-form entrypoint are fixed, no image volume is declared, CMD is absent or exec-form, and the OCI
`source`, `revision` and `version` labels exactly match the current repository URL, protected verifier
source commit and protected verifier tag version. It then runs as UID/GID `65532:65532` with
`--pull=never`, no network, a read-only root filesystem, all capabilities dropped,
`no-new-privileges`, bounded PID/memory/CPU resources and only the exact three-file input directory
mounted read-only at `/inputs`. The job does not check out or mount the repository workspace. The
validated platform, RepoDigest, config and label values are persisted in
`verifier-image-metadata.json` and embedded in schema
`coding-agent-azure-key-vault-release-verifier-runtime/v2` `runtime-evidence.json`, which binds the exact
`evidenceRunId`/`evidenceArtifactId` tuple and contains no mutable artifact-name selector.

Retain both immutable build-evidence artifacts, their artifact IDs/digests, the coordinator
`reproducibility.json`, candidate artifact ID/digest, `artifact-metadata.json`, the attested verifier release inventory,
its Cosign blob bundle/signature/verification, image Cosign verification, both GitHub attestation verification records, image inspection, input hashes, runtime
evidence, workflow run ID and protected-environment approval as one immutable release record. Any verifier image
digest, certificate identity, verifier source commit/ref, release input byte, external approval value or
workflow identity change requires a new approval. A repository contract passing locally does not prove
that the GitHub Artifact REST comparison, GHCR publication, protected-environment approval, image and inventory keyless signing, registry attestation retrieval or the hardened container execution has run successfully; those remain mandatory live
release gates. The four release-workflow evidence uploads and the isolated runtime evidence upload are statically
required to use `if-no-files-found: error`, `include-hidden-files: false`, `overwrite: false`, and
`retention-days: 90`; missing evidence, hidden-file inclusion, delete-and-recreate overwrite, or shorter retention
is contract drift. This remains a local workflow contract, not live GitHub artifact-custody acceptance.

The latest local contract evidence is `130 ran / 1 skipped / 0 failed` for the verifier runtime module,
`180 ran / 3 skipped / 0 failed` for the combined Azure suites, and `1074 ran / 30 skipped / 0 failed`
(`1044 passed`) for full Python discovery. Repository text hygiene validated 763 files, and Replay, Kubernetes
production/target acceptance evidence and all workflow actionlint checks passed. The Artifact REST request-shape/response-media/framing/transport/TLS
coverage is synthetic and local; it is not a live GitHub protected-environment release result.
