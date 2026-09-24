# Reviewed Node/helper bundle staging (Windows candidate)

This stages a complete, source-pinned bundle; it does not activate the candidate,
modify the main API transport, or establish production acceptance.

**repository/local contract passed; live production acceptance pending**

## Invocation and trust inputs

Run `tools/ci/stage_node_helper_bundle.py` with Python 3.12+ on Windows, passing
all eight absolute paths: `--image`, `--worker`, `--manifest`, `--signature`,
`--keyring`, `--gpgv`, `--scratch`, and `--destination-root`. The last two
must already exist and be private, trusted directories. Do not use a drive root
as the destination. The stager does not fetch tools or accept pin overrides.

The Node release, image length/hash, signed checksum manifest, keyring commit
and bytes, signer/primary fingerprint, and signature timestamp are fixed by
`validate_node_release_distribution.py`. The helper and detached signature
lengths/hashes are additionally fixed in the staging source. Changing a pin
requires review, tests, and fresh release-identity evidence; a caller-provided
JSON receipt, environment setting, or checksum sidecar cannot authorize it.

Exactly six members are published: `node.exe`, `agent-otlp-node-worker.cjs`,
`SHASUMS256.txt`, `SHASUMS256.txt.sig`, `nodejs-keyring.kbx`, and a deterministic
`bundle-manifest.json`. The directory name is derived from that generated
manifest, not from caller input. The reviewed helper is supplied from the tracked main API transport source;
the fixed digest prevents a caller from substituting the inherited experimental candidate.

## Transaction and failure behavior

1. Admit regular, non-reparse, non-hardlinked input files and their ancestors.
   Require a fixed local NTFS destination, not UNC/network/removable media.
   Require the final Node path to match the candidate's Windows path grammar
   and 240 **UTF-16-code-unit** limit, including C0/C1 control rejection.
2. If the deterministic target already exists, do not create, rename, replace,
   or delete anything. Require the exact six-member inventory and pinned bytes,
   rerun the signed-release verifier on that directory, validate its typed receipt,
   recheck every member, and produce fresh evidence. Only this exact state is
   recoverable; a file, reparse point, extra/missing member, digest drift, invalid
   signature, or bad evidence directory fails closed and remains untouched.
3. Otherwise create an owned `.node-otlp-staging-*` directory directly in the
   destination. Copy with bounded reads, exact length/hash checks, exclusive
   creation, before/after source identity checks, and per-file flush/fsync.
4. Check the exact six members, invoke the release verifier on **staged copies**,
   validate its typed receipt, and recheck every staged member after verification.
5. Publish by same-parent Windows `os.rename`, never replace or copy-and-delete.
   Validate resolved absolute source/target containment before that move.
   An existing target, including a competing publisher, must not be overwritten.
6. Revalidate the published directory before emitting a success JSON receipt.
   A new publication reports `publicationDisposition: published` and
   `publicationPerformed: true`; exact-target recovery reports
   `publicationDisposition: verified-existing` and `publicationPerformed: false`.
   Both explicitly report `activationPerformed: false` and
   `productionAccepted: false`.

A pre-publication error retains this invocation's incomplete staging directory
for inspection and does not publish it. Retry uses a fresh staging directory.
A crash or error **after** rename can still prevent that invocation from emitting
its receipt, but a retry no longer overwrites or blindly trusts the target: it
performs the complete exact-content and signed-release verification above and
emits a recovery-specific receipt only on success. There is no automatic rollback,
deletion, replacement, or acceptance based on existence alone. A race that wins
between the initial absence check and no-replace rename can fail the current call;
a later retry uses the same full recovery check. Errors emit a fixed redacted
diagnostic and no successful receipt.

## Deliberately limited guarantee

- This is complete-directory publication on a trusted Windows/NTFS namespace,
  not a power-loss-durable transaction, hostile same-token race defense, or
  directory ACL provisioning. External mutation after validation is outside
  the staging guarantee; the separate runtime lease remains necessary.
- Trust the OS, drive namespace, destination and scratch ownership, supplied
  `gpgv`, and native dependencies. The stager does not authenticate all DLLs.
- An official Node detached signature plus a source-pinned helper is **not**
  an independently signed complete deployment. Current key lifecycle/revocation,
  runtime vulnerabilities, supply-chain approval, and deployment policy remain
  separate checks. `gpgv` verification is not current-key-lifecycle acceptance.
- No Node execution, TLS connection, private/native TLS handles, global runtime
  installation, certificate-store write, input deletion, activation, or main
  Replay change is part of staging. Keep existing NuGet direct/transitive audit.
- Windows TLS24 failures and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR
  acceptance are not resolved by this tool. Never infer production acceptance.

## Validation and implementation references

`tools/ci/tests/test_node_helper_bundle_staging.py` exercises transaction ordering,
all pinned members, invalid receipts, no-overwrite races, retained failures,
post-commit exact-target recovery, failed recovery preservation, post-verifier
mutation, path boundaries, and platform admission. It is discovered
by the existing production CI Python unittest discovery without a workflow change.
Synthetic orchestration tests do not replace actual Windows staging/CLI and
candidate compatibility evidence.

For the no-replace implementation, review CPython v3.12.10
`Modules/posixmodule.c` (`internal_rename`: Windows flags 0 for rename, versus
`MOVEFILE_REPLACE_EXISTING` for replace), and Microsoft's `MoveFileExW` and
`GetVolumeInformationW` documentation. Round409 archives the official source
snapshots, source URLs, retrieval times, and hashes. These references do not
establish crash/power-loss durability or production deployment acceptance.
