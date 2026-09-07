# Repository status and version storage

Updated: 2026-09-07.

## Version storage policy

- Source version history belongs in `https://github.com/tangqianglong/agent.git`.
- Keep one active development checkout. Do not create per-round local source
  snapshots, duplicate version directories, source ZIPs, or binary backups.
  Git metadata is still required locally to commit and push; this is not a
  migration to a cloud-only development environment.
- Keep generated build output, caches, test evidence, and ordinary work notes
  classified in the existing generated-output archive, not in source commits.
  Reuse build output. Existing local archives and user files are not deleted
  by this change; any cleanup must first establish ownership and safety.
- Do not commit environment secrets, private keys, local credentials, or runtime
  data. Ignore rules are defense in depth, not a substitute for reviewing the
  exact staged files before every push.
- Push explicit branches after checking the remote state and validation results.
  Never force-push, create release tags, publish images, or deploy merely to
  store a source version. Production signing and release approval are separate.

## Initial source import

The initial import contains the round466 source state, plus this status, a README
notice, and repository ignore rules. Existing production source, tests, workflows,
23 dependency lockfiles, and Replay identities are unchanged from round466.
The unfinished round467 `DotnetTestDiscoveryAdmissionTests.cs` is not part of
this imported revision: it compiled locally, but has not yet been executed and
its production fix has not been implemented. It must not be presented as passed.

The initial import commit uses `[skip ci]` only for this archival transfer. The
existing default-branch workflow can automatically attest artifacts after its
validation job; source storage does not authorize that signing operation. No
workflow/Gate is disabled or altered. This import therefore supplies no new
GitHub Actions acceptance evidence. Subsequent development validation must run
without a skip directive, normally on a non-default work branch; default-branch
attestation/release requires a separately reviewed approval configuration.

## Last completed local verification: round466

- Strict locked restore and build completed; build: 0 warnings, 0 errors.
- NuGet direct/transitive vulnerability audit covered 23 projects and returned
  no vulnerable rows. This is the recorded round466 result, not a new audit or
  a guarantee against vulnerabilities disclosed later.
- Targeted round466 tests: 201 passed, including 48 new admission cases.
- Full Unit: 5,283 total; 5,265 passed, 14 failed, 4 individually NotExecuted.
  Inherited failure outcomes were retained, not suppressed or retried to green.
- Scoped Integration: 68 passed. This does not cover the 24 unresolved inherited
  Windows TLS Integration failures.
- Local NuGet boundary, Replay, text hygiene, and Windows Kubernetes
  render/schema/security checks passed.
- Node-to-main-API connection and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/
  GHCR production acceptance are not complete. A successful Git push is not
  production or CI acceptance. Only CRM integration is paused.

Replay tuple (unchanged):

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

**repository/local contract NOT passed; live production acceptance pending**
