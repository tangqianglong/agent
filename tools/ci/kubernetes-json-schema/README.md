# Vendored Kubernetes JSON schema bundle

This directory contains the exact strict JSON schemas required by the current production manifests.

- Upstream: `https://github.com/yannh/kubernetes-json-schema`
- Upstream commit: `c8f4e61c63bc529749125ac566bccc6986e08d45`
- Kubernetes version: `1.36.0`
- Schema directory: `v1.36.0-standalone-strict`
- Manifest SHA-256: `550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2`

The bundle is intentionally minimal. It contains exactly thirteen resource schemas (1,760,519 bytes) rendered by the base deployment plus the SQL migration and cleanup rollback-preflight Jobs, including the cluster-scoped scheduling.k8s.io/v1 PriorityClass contract. Adding a new Kubernetes kind must fail closed until its exact strict schema is added, pinned in `schema-manifest.json`, and reflected in `tools/ci/verify_kubernetes_schema_bundle.py`.

`validate_kubernetes_manifests.sh` and `validate_kubernetes_manifests.ps1` verify this bundle before invoking kubeconform with a local schema path. kubeconform must not download schemas during the production manifest gate. The `{{.KindSuffix}}` template component is required so a resource resolves to its exact group/version-aware file, for example `deployment-apps-v1.json` rather than the nonexistent `deployment.json`.

The files are derived from upstream generated schemas and retain the upstream license in `LICENSE.upstream`.
