#!/usr/bin/env python3
"""Validate the reviewed Azure Key Vault Workload Identity Kubernetes overlay."""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path
from typing import Iterable

OVERLAY_DIRECTORY = Path("deploy/kubernetes-overlays/azure-key-vault")
DEFAULT_RENDERED_PATH = Path("artifacts/kubernetes/rendered-azure-key-vault-overlay.yaml")
MAX_SOURCE_BYTES = 256 * 1024
MAX_RENDERED_BYTES = 8 * 1024 * 1024

CONFIG_MAP_NAME = "coding-agent-worker-config"
SERVICE_ACCOUNT_NAME = "coding-agent-worker"
DEPLOYMENT_NAME = "coding-agent-worker"
NAMESPACE = "coding-agent-system"
PROVIDER = "azure-key-vault"
TOKEN_AUDIENCE = "api://AzureADTokenExchange"
TOKEN_FILE_NAME = "azure-identity-token"
TOKEN_DIRECTORY = "/var/run/secrets/azure/tokens"
TOKEN_PATH = f"{TOKEN_DIRECTORY}/{TOKEN_FILE_NAME}"
TOKEN_EXPIRATION_SECONDS = "3600"
PROXY_ENDPOINT = "http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128"
TRUST_BUNDLE_PATH = "/opt/coding-agent/developer-receipt-trust/trust-bundle.json"
TRUST_BUNDLE_SECRET = "coding-agent-developer-receipt-trust-v0000"
ZERO_SHA256 = "0" * 64
UUID_PATTERN = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
KEY_URI_PATTERN = re.compile(
    r"^https://[a-z0-9-]+\.vault\.azure\.net/keys/[A-Za-z0-9-]+/[0-9a-fA-F]{32,64}$"
)
SHA256_PATTERN = re.compile(r"^[0-9a-f]{64}$")

EXPECTED_OVERLAY_FILES = frozenset(
    {
        "README.md",
        "configmap.patch.yaml",
        "kustomization.yaml",
        "serviceaccount.patch.yaml",
        "worker-deployment.patch.yaml",
    }
)

EXPECTED_KUSTOMIZATION = """apiVersion: kustomize.config.k8s.io/v1beta1
kind: Kustomization
namespace: coding-agent-system
resources:
  - ../../kubernetes
patches:
  - path: configmap.patch.yaml
    target:
      group: ""
      version: v1
      kind: ConfigMap
      name: coding-agent-worker-config
  - path: serviceaccount.patch.yaml
    target:
      group: ""
      version: v1
      kind: ServiceAccount
      name: coding-agent-worker
  - path: worker-deployment.patch.yaml
    target:
      group: apps
      version: v1
      kind: Deployment
      name: coding-agent-worker
"""

EXPECTED_PATCH_DATA_KEYS = frozenset(
    {
        "DeveloperReceiptAuthentication__Provider",
        "DeveloperReceiptAuthentication__SigningKeyPath",
        "DeveloperReceiptAuthentication__AzureKeyVaultKeyUri",
        "DeveloperReceiptAuthentication__AzureSigningKeyId",
        "DeveloperReceiptAuthentication__AzureTenantId",
        "DeveloperReceiptAuthentication__AzureClientId",
        "DeveloperReceiptAuthentication__AzureFederatedTokenFilePath",
        "DeveloperReceiptAuthentication__AzureEgressProxyEndpoint",
        "DeveloperReceiptAuthentication__AzureNetworkTimeoutSeconds",
        "DeveloperReceiptAuthentication__AzureMaxRetries",
        "DeveloperReceiptAuthentication__AzureRetryDelayMilliseconds",
        "DeveloperReceiptAuthentication__AzureMaxRetryDelayMilliseconds",
    }
)

EXPECTED_RETRY_VALUES = {
    "DeveloperReceiptAuthentication__AzureNetworkTimeoutSeconds": "5",
    "DeveloperReceiptAuthentication__AzureMaxRetries": "2",
    "DeveloperReceiptAuthentication__AzureRetryDelayMilliseconds": "200",
    "DeveloperReceiptAuthentication__AzureMaxRetryDelayMilliseconds": "2000",
}

FORBIDDEN_AMBIENT_PROXY_NAMES = ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY")
FORBIDDEN_IDENTITY_SECRETS = (
    "AZURE_CLIENT_SECRET",
    "AzureClientSecret",
    "AzureCredential",
    "client-secret",
    "clientSecret",
)
FORBIDDEN_LOCAL_SIGNING_FRAGMENTS = (
    "materialize-developer-receipt-signing",
    "developer-receipt-signing-source",
    "developer-receipt-signing-material",
    "/opt/coding-agent/developer-receipt-signing",
    "coding-agent-developer-receipt-signing-v0000",
)


class ContractError(ValueError):
    """Raised when the overlay or rendered output violates the reviewed contract."""


def fail(message: str) -> None:
    raise ContractError(message)


def read_strict_utf8(path: Path, context: str, maximum_bytes: int) -> str:
    try:
        payload = path.read_bytes()
    except FileNotFoundError:
        fail(f"{context} is missing: {path}")
    if len(payload) > maximum_bytes:
        fail(f"{context} exceeds the {maximum_bytes}-byte limit: {path}")
    if payload.startswith(b"\xef\xbb\xbf"):
        fail(f"{context} must not contain a UTF-8 BOM: {path}")
    try:
        text = payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        fail(f"{context} is not strict UTF-8: {error}")
    if "\r" in text:
        fail(f"{context} must use LF-only line endings: {path}")
    if not text.endswith("\n"):
        fail(f"{context} must end with a final LF: {path}")
    if "\x00" in text:
        fail(f"{context} must not contain NUL bytes: {path}")
    return text


def split_yaml_documents(source: str) -> list[str]:
    return [document.strip() + "\n" for document in re.split(r"(?m)^---\s*$", source) if document.strip()]


def document_named_kind(source: str, name: str, kind: str, context: str) -> str:
    matches = [
        document
        for document in split_yaml_documents(source)
        if re.search(rf"(?m)^kind: {re.escape(kind)}\s*$", document)
        and re.search(rf"(?m)^  name: {re.escape(name)}\s*$", document)
    ]
    if len(matches) != 1:
        fail(
            f"{context} must contain exactly one {kind} document named {name}; "
            f"observed {len(matches)}."
        )
    return matches[0]


def decode_scalar(raw_value: str, context: str) -> str | None:
    value = raw_value.strip()
    if value in {"null", "~"}:
        return None
    if value.startswith('"') or value.endswith('"'):
        if len(value) < 2 or not (value.startswith('"') and value.endswith('"')):
            fail(f"{context} contains an invalid quoted scalar: {raw_value!r}")
        value = value[1:-1]
    elif value.startswith("'") or value.endswith("'"):
        if len(value) < 2 or not (value.startswith("'") and value.endswith("'")):
            fail(f"{context} contains an invalid quoted scalar: {raw_value!r}")
        value = value[1:-1].replace("''", "'")
    return value


def mapping_block(
    source: str,
    header: str,
    header_indent: int,
    entry_indent: int,
    context: str,
) -> dict[str, str | None]:
    lines = source.splitlines()
    expected_header = " " * header_indent + header + ":"
    indexes = [index for index, line in enumerate(lines) if line == expected_header]
    if len(indexes) != 1:
        fail(f"{context} must contain exactly one {expected_header!r} mapping; observed {len(indexes)}.")
    start = indexes[0] + 1
    values: dict[str, str | None] = {}
    for line in lines[start:]:
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        indentation = len(line) - len(line.lstrip(" "))
        if indentation <= header_indent:
            break
        if indentation != entry_indent:
            fail(f"{context} contains a non-scalar or misindented entry under {header!r}: {line!r}")
        entry = line.strip()
        if ":" not in entry:
            fail(f"{context} contains an invalid mapping entry: {line!r}")
        key, raw_value = entry.split(":", 1)
        if not key or key in values:
            fail(f"{context} contains a missing or duplicate mapping key {key!r}.")
        values[key] = decode_scalar(raw_value, f"{context} key {key}")
    if not values:
        fail(f"{context} {header!r} mapping must not be empty.")
    return values


def require_count(source: str, fragment: str, expected: int, context: str) -> None:
    observed = source.count(fragment)
    if observed != expected:
        fail(f"{context} must contain {fragment!r} exactly {expected} time(s); observed {observed}.")


def reject_fragments(source: str, fragments: Iterable[str], context: str) -> None:
    lowered = source.lower()
    for fragment in fragments:
        if fragment.lower() in lowered:
            fail(f"{context} must not contain forbidden fragment {fragment!r}.")


def validate_identity_values(data: dict[str, str | None], context: str) -> tuple[str, str]:
    tenant = data.get("DeveloperReceiptAuthentication__AzureTenantId")
    client = data.get("DeveloperReceiptAuthentication__AzureClientId")
    if not isinstance(tenant, str) or UUID_PATTERN.fullmatch(tenant) is None:
        fail(f"{context} Azure tenant ID must be an explicit UUID.")
    if not isinstance(client, str) or UUID_PATTERN.fullmatch(client) is None:
        fail(f"{context} Azure client ID must be an explicit UUID.")
    return tenant, client


def validate_config_data(
    data: dict[str, str | None], context: str, *, rendered: bool
) -> tuple[str, str]:
    if data.get("DeveloperReceiptAuthentication__Provider") != PROVIDER:
        fail(f"{context} must select provider {PROVIDER!r}.")

    signing_key_path = data.get("DeveloperReceiptAuthentication__SigningKeyPath", "__missing__")
    if rendered:
        if signing_key_path != "__missing__":
            fail(f"{context} must remove DeveloperReceiptAuthentication__SigningKeyPath.")
    elif signing_key_path is not None:
        fail(f"{context} must atomically delete SigningKeyPath with a YAML null value.")

    key_uri = data.get("DeveloperReceiptAuthentication__AzureKeyVaultKeyUri")
    if not isinstance(key_uri, str) or KEY_URI_PATTERN.fullmatch(key_uri) is None:
        fail(f"{context} must pin a versioned HTTPS Azure Key Vault key URI.")
    key_id = data.get("DeveloperReceiptAuthentication__AzureSigningKeyId")
    if not isinstance(key_id, str) or SHA256_PATTERN.fullmatch(key_id) is None:
        fail(f"{context} Azure signing-key ID must be a lowercase SHA-256 value.")
    if data.get("DeveloperReceiptAuthentication__AzureFederatedTokenFilePath") != TOKEN_PATH:
        fail(f"{context} must pin the federated token file path to {TOKEN_PATH}.")
    if data.get("DeveloperReceiptAuthentication__AzureEgressProxyEndpoint") != PROXY_ENDPOINT:
        fail(f"{context} must pin the explicit CONNECT proxy endpoint to {PROXY_ENDPOINT}.")
    for key, expected in EXPECTED_RETRY_VALUES.items():
        if data.get(key) != expected:
            fail(f"{context} must pin {key} to {expected!r}.")

    lowered_keys = {key.lower() for key in data}
    for forbidden in (*FORBIDDEN_AMBIENT_PROXY_NAMES, *FORBIDDEN_IDENTITY_SECRETS):
        if forbidden.lower() in lowered_keys:
            fail(f"{context} must not configure ambient proxy or client-secret key {forbidden!r}.")
    return validate_identity_values(data, context)


def validate_source(repository_root: Path) -> tuple[str, str, dict[str, str | None]]:
    overlay = repository_root / OVERLAY_DIRECTORY
    try:
        observed_files = frozenset(path.name for path in overlay.iterdir() if path.is_file())
    except FileNotFoundError:
        fail(f"Azure Key Vault overlay directory is missing: {overlay}")
    if observed_files != EXPECTED_OVERLAY_FILES:
        fail(
            "Azure Key Vault overlay must contain the exact reviewed file set; "
            f"expected {sorted(EXPECTED_OVERLAY_FILES)}, observed {sorted(observed_files)}."
        )

    sources = {
        name: read_strict_utf8(overlay / name, f"Azure overlay {name}", MAX_SOURCE_BYTES)
        for name in EXPECTED_OVERLAY_FILES
    }
    if sources["kustomization.yaml"].strip() + "\n" != EXPECTED_KUSTOMIZATION:
        fail("Azure overlay kustomization must reference the base and exact three reviewed patches.")

    config = sources["configmap.patch.yaml"]
    require_count(config, "apiVersion: v1", 1, "Azure ConfigMap patch")
    require_count(config, "kind: ConfigMap", 1, "Azure ConfigMap patch")
    require_count(config, f"  name: {CONFIG_MAP_NAME}", 1, "Azure ConfigMap patch")
    data = mapping_block(config, "data", 0, 2, "Azure ConfigMap patch")
    if frozenset(data) != EXPECTED_PATCH_DATA_KEYS:
        fail(
            "Azure ConfigMap patch must perform the exact atomic provider switch key set; "
            f"expected {sorted(EXPECTED_PATCH_DATA_KEYS)}, observed {sorted(data)}."
        )
    tenant, client = validate_config_data(data, "Azure ConfigMap patch", rendered=False)

    service_account = sources["serviceaccount.patch.yaml"]
    require_count(service_account, "kind: ServiceAccount", 1, "Azure ServiceAccount patch")
    require_count(service_account, f"  name: {SERVICE_ACCOUNT_NAME}", 1, "Azure ServiceAccount patch")
    annotations = mapping_block(service_account, "annotations", 2, 4, "Azure ServiceAccount patch")
    expected_annotations = {
        "azure.workload.identity/tenant-id": tenant,
        "azure.workload.identity/client-id": client,
    }
    if annotations != expected_annotations:
        fail("Azure ServiceAccount tenant/client annotations must exactly match the ConfigMap identity.")

    deployment = sources["worker-deployment.patch.yaml"]
    require_count(deployment, "kind: Deployment", 1, "Azure Worker Deployment patch")
    require_count(deployment, f"  name: {DEPLOYMENT_NAME}", 1, "Azure Worker Deployment patch")
    require_count(
        deployment,
        "coding-agent.openai.com/developer-receipt-signing-provider: azure-key-vault",
        1,
        "Azure Worker Deployment patch",
    )
    require_count(
        deployment,
        "- name: materialize-developer-receipt-signing\n          $patch: delete",
        1,
        "Azure Worker Deployment patch",
    )
    require_count(
        deployment,
        "- mountPath: /opt/coding-agent/developer-receipt-signing\n              $patch: delete",
        1,
        "Azure Worker Deployment patch",
    )
    require_count(
        deployment,
        f"- mountPath: {TOKEN_DIRECTORY}\n              name: azure-workload-identity-token\n              readOnly: true",
        1,
        "Azure Worker Deployment patch",
    )
    require_count(
        deployment,
        "- name: developer-receipt-signing-source\n          $patch: delete",
        1,
        "Azure Worker Deployment patch",
    )
    require_count(
        deployment,
        "- name: developer-receipt-signing-material\n          $patch: delete",
        1,
        "Azure Worker Deployment patch",
    )
    require_count(
        deployment,
        "- name: azure-workload-identity-token\n          projected:\n            defaultMode: 292\n            sources:\n              - serviceAccountToken:\n"
        f"                  audience: {TOKEN_AUDIENCE}\n"
        f"                  expirationSeconds: {TOKEN_EXPIRATION_SECONDS}\n"
        f"                  path: {TOKEN_FILE_NAME}",
        1,
        "Azure Worker Deployment patch",
    )
    reject_fragments(deployment, FORBIDDEN_AMBIENT_PROXY_NAMES, "Azure Worker Deployment patch")
    reject_fragments(deployment, FORBIDDEN_IDENTITY_SECRETS, "Azure Worker Deployment patch")
    if "secretKeyRef:" in deployment or re.search(r"(?m)^\s+secret:\s*$", deployment):
        fail("Azure Worker Deployment patch must not inject a client secret or private-key Secret.")

    readme = sources["README.md"]
    for fragment in (
        "Do not apply\nit unchanged",
        "automountServiceAccountToken: false",
        TOKEN_AUDIENCE,
        "do not authorize direct public egress",
    ):
        if fragment not in readme:
            fail(f"Azure overlay README must retain reviewed warning {fragment!r}.")
    return tenant, client, data


def validate_rendered(
    rendered_path: Path,
    source_tenant: str,
    source_client: str,
    source_data: dict[str, str | None],
) -> None:
    rendered = read_strict_utf8(
        rendered_path, "rendered Azure Key Vault overlay", MAX_RENDERED_BYTES
    )
    config = document_named_kind(
        rendered, CONFIG_MAP_NAME, "ConfigMap", "rendered Azure overlay"
    )
    service_account = document_named_kind(
        rendered, SERVICE_ACCOUNT_NAME, "ServiceAccount", "rendered Azure overlay"
    )
    deployment = document_named_kind(
        rendered, DEPLOYMENT_NAME, "Deployment", "rendered Azure overlay"
    )

    config_data = mapping_block(config, "data", 0, 2, "rendered Worker ConfigMap")
    tenant, client = validate_config_data(config_data, "rendered Worker ConfigMap", rendered=True)
    if tenant != source_tenant or client != source_client:
        fail("Rendered Azure tenant/client identity must exactly match the reviewed source patch.")
    for key in EXPECTED_PATCH_DATA_KEYS - {"DeveloperReceiptAuthentication__SigningKeyPath"}:
        if config_data.get(key) != source_data.get(key):
            fail(f"Rendered Worker ConfigMap changed reviewed Azure setting {key}.")
    expected_trust = {
        "DeveloperReceiptAuthentication__Enabled": "true",
        "DeveloperReceiptAuthentication__TrustBundlePath": TRUST_BUNDLE_PATH,
        "DeveloperReceiptAuthentication__TrustBundleSha256": ZERO_SHA256,
        "DeveloperReceiptAuthentication__MinimumTrustBundleSequence": "1",
        "DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds": "30",
    }
    for key, expected in expected_trust.items():
        if config_data.get(key) != expected:
            fail(f"Rendered Worker ConfigMap must retain public trust setting {key}={expected!r}.")

    require_count(
        service_account,
        "automountServiceAccountToken: false",
        1,
        "rendered Worker ServiceAccount",
    )
    annotations = mapping_block(
        service_account, "annotations", 2, 4, "rendered Worker ServiceAccount"
    )
    expected_annotations = {
        "azure.workload.identity/client-id": source_client,
        "azure.workload.identity/tenant-id": source_tenant,
    }
    if annotations != expected_annotations:
        fail("Rendered Worker ServiceAccount annotations must exactly match tenant/client configuration.")

    require_count(deployment, f"  namespace: {NAMESPACE}", 1, "rendered Worker Deployment")
    require_count(
        deployment,
        "automountServiceAccountToken: false",
        1,
        "rendered Worker Deployment",
    )
    require_count(
        deployment,
        f"serviceAccountName: {SERVICE_ACCOUNT_NAME}",
        1,
        "rendered Worker Deployment",
    )
    require_count(
        deployment,
        "coding-agent.openai.com/developer-receipt-signing-provider: azure-key-vault",
        1,
        "rendered Worker Deployment",
    )
    for fragment in FORBIDDEN_LOCAL_SIGNING_FRAGMENTS:
        if fragment in deployment:
            fail(f"Rendered Worker Deployment retained forbidden local signing material {fragment!r}.")
    reject_fragments(deployment, FORBIDDEN_AMBIENT_PROXY_NAMES, "rendered Worker Deployment")
    reject_fragments(deployment, FORBIDDEN_IDENTITY_SECRETS, "rendered Worker Deployment")

    require_count(
        deployment,
        f"- mountPath: {TOKEN_DIRECTORY}\n          name: azure-workload-identity-token\n          readOnly: true",
        1,
        "rendered Worker Deployment",
    )
    require_count(
        deployment,
        "- name: azure-workload-identity-token\n        projected:\n          defaultMode: 292\n          sources:\n          - serviceAccountToken:\n"
        f"              audience: {TOKEN_AUDIENCE}\n"
        f"              expirationSeconds: {TOKEN_EXPIRATION_SECONDS}\n"
        f"              path: {TOKEN_FILE_NAME}",
        1,
        "rendered Worker Deployment",
    )
    require_count(
        deployment,
        f"- mountPath: {TRUST_BUNDLE_PATH}\n"
        "          name: developer-receipt-trust\n"
        "          readOnly: true\n"
        "          subPath: trust-bundle.json",
        1,
        "rendered Worker Deployment",
    )
    require_count(
        deployment,
        "- name: developer-receipt-trust\n"
        "        secret:\n"
        "          defaultMode: 292\n"
        "          items:\n"
        "          - key: trust-bundle.json\n"
        "            mode: 292\n"
        "            path: trust-bundle.json\n"
        "          optional: false\n"
        f"          secretName: {TRUST_BUNDLE_SECRET}",
        1,
        "rendered Worker Deployment",
    )


def validate(repository_root: Path, rendered_path: Path | None = None) -> None:
    root = repository_root.resolve()
    source_tenant, source_client, source_data = validate_source(root)
    target = rendered_path or root / DEFAULT_RENDERED_PATH
    if not target.is_absolute():
        target = root / target
    validate_rendered(target, source_tenant, source_client, source_data)


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path("."))
    parser.add_argument("--rendered", type=Path, default=DEFAULT_RENDERED_PATH)
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)
    try:
        validate(args.repository_root, args.rendered)
    except (ContractError, OSError, UnicodeError) as error:
        print(f"Azure Key Vault overlay contract failed: {error}", file=sys.stderr)
        return 1
    print("Azure Key Vault overlay source and rendered contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
