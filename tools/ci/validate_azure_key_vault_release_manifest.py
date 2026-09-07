#!/usr/bin/env python3
"""Validate an approved, environment-bound Azure Key Vault release manifest."""

from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import os
import re
import stat
import sys
import urllib.parse
import uuid
from dataclasses import dataclass
from pathlib import Path
from types import ModuleType
from typing import Any

SCHEMA = "coding-agent-azure-key-vault-release-expectations/v1"
TOOLCHAIN_SCHEMA = "coding-agent-azure-key-vault-release-toolchain/v1"
VALIDATOR_RELATIVE_PATH = "tools/ci/validate_azure_key_vault_release_manifest.py"
OVERLAY_HELPER_RELATIVE_PATH = "tools/ci/validate_azure_key_vault_overlay.py"
MAX_EXPECTATIONS_BYTES = 64 * 1024
MAX_TOOLCHAIN_BYTES = 64 * 1024
MAX_TOOLCHAIN_SOURCE_BYTES = 1024 * 1024
MAX_MANIFEST_BYTES = 8 * 1024 * 1024
SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
SOURCE_COMMIT = re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$", re.ASCII)
CHANGE_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}$", re.ASCII)
DNS_LABEL = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", re.ASCII)
DNS_NAME = re.compile(r"^[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?$", re.ASCII)
KEY_NAME = re.compile(r"^[A-Za-z0-9-]{1,127}$", re.ASCII)
KEY_VERSION = re.compile(r"^[0-9a-f]{32,64}$", re.ASCII)
TRUST_SECRET = re.compile(
    r"^coding-agent-developer-receipt-trust-v[a-z0-9](?:[a-z0-9.-]{1,61}[a-z0-9])$",
    re.ASCII,
)

NAMESPACE = "coding-agent-system"
WORKER_DEPLOYMENT = "coding-agent-worker"
WORKER_SERVICE_ACCOUNT = "coding-agent-worker"
PROVIDER = "azure-key-vault"
TOKEN_AUDIENCE = "api://AzureADTokenExchange"
TOKEN_DIRECTORY = "/var/run/secrets/azure/tokens"
TOKEN_FILE_NAME = "azure-identity-token"
TOKEN_PATH = f"{TOKEN_DIRECTORY}/{TOKEN_FILE_NAME}"
TOKEN_EXPIRATION_SECONDS = 3600
TRUST_BUNDLE_PATH = "/opt/coding-agent/developer-receipt-trust/trust-bundle.json"
PLACEHOLDER_TENANT = "11111111-1111-1111-1111-111111111111"
PLACEHOLDER_CLIENT = "22222222-2222-2222-2222-222222222222"
ZERO_SHA256 = "0" * 64

EXPECTED_TOOLCHAIN_KEYS = frozenset(
    {
        "schema",
        "sourceCommit",
        "releaseExpectationsSchema",
        "validatorPath",
        "validatorSha256",
        "overlayHelperPath",
        "overlayHelperSha256",
    }
)

EXPECTED_KEYS = frozenset(
    {
        "schema",
        "sourceCommit",
        "changeId",
        "renderedManifestSha256",
        "namespace",
        "workerDeploymentName",
        "workerServiceAccountName",
        "federatedIdentitySubject",
        "tenantId",
        "clientId",
        "keyVaultKeyUri",
        "signingKeyId",
        "federatedTokenAudience",
        "federatedTokenFilePath",
        "federatedTokenExpirationSeconds",
        "egressProxyEndpoint",
        "trustBundleSecretName",
        "trustBundleSha256",
        "minimumTrustBundleSequence",
    }
)

EXPECTED_CONFIG_VALUES = {
    "DeveloperReceiptAuthentication__Enabled": "true",
    "DeveloperReceiptAuthentication__Provider": PROVIDER,
    "DeveloperReceiptAuthentication__AzureNetworkTimeoutSeconds": "5",
    "DeveloperReceiptAuthentication__AzureMaxRetries": "2",
    "DeveloperReceiptAuthentication__AzureRetryDelayMilliseconds": "200",
    "DeveloperReceiptAuthentication__AzureMaxRetryDelayMilliseconds": "2000",
    "DeveloperReceiptAuthentication__TrustBundlePath": TRUST_BUNDLE_PATH,
    "DeveloperReceiptAuthentication__ExpirationWarningSeconds": "604800",
    "DeveloperReceiptAuthentication__SignTimeoutSeconds": "10",
    "DeveloperReceiptAuthentication__SignCancellationGraceSeconds": "2",
    "DeveloperReceiptAuthentication__MaxConcurrentSignOperations": "2",
    "DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds": "30",
    "DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds": "30",
}

FORBIDDEN_DEPLOYMENT_FRAGMENTS = (
    "materialize-developer-receipt-signing",
    "developer-receipt-signing-source",
    "developer-receipt-signing-material",
    "/opt/coding-agent/developer-receipt-signing",
    "coding-agent-developer-receipt-signing-",
    "HTTP_PROXY",
    "HTTPS_PROXY",
    "ALL_PROXY",
    "NO_PROXY",
    "AZURE_CLIENT_SECRET",
    "AzureClientSecret",
    "client-secret",
    "clientSecret",
    "AZURE_TENANT_ID",
    "AZURE_CLIENT_ID",
    "AZURE_FEDERATED_TOKEN_FILE",
    "AZURE_AUTHORITY_HOST",
)


class ReleaseContractError(ValueError):
    """Raised when approved expectations or the final manifest fail closed."""


def fail(message: str) -> None:
    raise ReleaseContractError(message)


@dataclass(frozen=True)
class FileSnapshot:
    path: Path
    payload: bytes
    identity: tuple[int, int, int, int, int, int]


@dataclass(frozen=True)
class ReleaseToolchain:
    source_commit: str
    manifest_sha256: str
    manifest_snapshot: FileSnapshot
    validator_snapshot: FileSnapshot
    overlay_helper_snapshot: FileSnapshot
    overlay_module: ModuleType


@dataclass(frozen=True)
class ReleaseExpectations:
    source_commit: str
    change_id: str
    rendered_manifest_sha256: str
    namespace: str
    worker_deployment_name: str
    worker_service_account_name: str
    federated_identity_subject: str
    tenant_id: str
    client_id: str
    key_vault_key_uri: str
    signing_key_id: str
    token_audience: str
    token_file_path: str
    token_expiration_seconds: int
    egress_proxy_endpoint: str
    trust_bundle_secret_name: str
    trust_bundle_sha256: str
    minimum_trust_bundle_sequence: int


def has_reparse_point(metadata: os.stat_result) -> bool:
    attributes = getattr(metadata, "st_file_attributes", 0)
    return stat.S_ISLNK(metadata.st_mode) or bool(
        attributes & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    )


def file_identity(metadata: os.stat_result) -> tuple[int, int, int, int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        metadata.st_size,
        metadata.st_mtime_ns,
        metadata.st_ctime_ns,
        metadata.st_nlink,
    )


def stable_read_regular_file(path: Path, maximum_bytes: int, context: str) -> FileSnapshot:
    absolute = Path(os.path.abspath(os.fspath(path)))
    try:
        before = absolute.lstat()
    except FileNotFoundError:
        fail(f"{context} is missing: {absolute}")
    if has_reparse_point(before):
        fail(f"{context} must not be a symlink or reparse point: {absolute}")
    if not stat.S_ISREG(before.st_mode):
        fail(f"{context} must be a regular file: {absolute}")
    if before.st_nlink != 1:
        fail(f"{context} must have exactly one hard link: {absolute}")
    if before.st_size <= 0 or before.st_size > maximum_bytes:
        fail(f"{context} is empty or exceeds the reviewed {maximum_bytes}-byte limit.")
    payload = absolute.read_bytes()
    after = absolute.lstat()
    if has_reparse_point(after) or not stat.S_ISREG(after.st_mode):
        fail(f"{context} changed file type during verification.")
    if file_identity(before) != file_identity(after) or len(payload) != before.st_size:
        fail(f"{context} changed during verification.")
    return FileSnapshot(absolute, payload, file_identity(after))


def verify_unchanged(snapshot: FileSnapshot, maximum_bytes: int, context: str) -> None:
    final = stable_read_regular_file(snapshot.path, maximum_bytes, context)
    if final.identity != snapshot.identity or final.payload != snapshot.payload:
        fail(f"{context} changed after validation.")


def strict_utf8_text(snapshot: FileSnapshot, context: str) -> str:
    payload = snapshot.payload
    if payload.startswith(b"\xef\xbb\xbf"):
        fail(f"{context} must not contain a UTF-8 BOM.")
    if b"\r" in payload:
        fail(f"{context} must use LF-only line endings.")
    if b"\x00" in payload:
        fail(f"{context} must not contain NUL bytes.")
    if not payload.endswith(b"\n"):
        fail(f"{context} must end with a final LF.")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ReleaseContractError(f"{context} is not strict UTF-8.") from error


def reject_duplicate_pairs(
    pairs: list[tuple[str, Any]], context: str
) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            fail(f"{context} contains duplicate property {key!r}.")
        result[key] = value
    return result


def parse_json_object(
    text: str, *, context: str, expected_keys: frozenset[str]
) -> dict[str, Any]:
    try:
        value = json.loads(
            text,
            object_pairs_hook=lambda pairs: reject_duplicate_pairs(pairs, context),
            parse_constant=lambda token: fail(
                f"{context} contains non-finite value {token!r}."
            ),
        )
    except ReleaseContractError:
        raise
    except (json.JSONDecodeError, TypeError, ValueError) as error:
        raise ReleaseContractError(f"{context} is not strict JSON.") from error
    if not isinstance(value, dict) or set(value) != expected_keys:
        observed = sorted(value) if isinstance(value, dict) else type(value).__name__
        fail(f"{context} keys differ from the reviewed schema: {observed}.")
    return value


def parse_strict_json(text: str) -> dict[str, Any]:
    return parse_json_object(
        text,
        context="Azure release expectations",
        expected_keys=EXPECTED_KEYS,
    )


def require_string(document: dict[str, Any], key: str) -> str:
    value = document[key]
    if not isinstance(value, str) or not value:
        fail(f"Azure release expectation {key} must be a non-empty string.")
    return value


def require_sha256(value: object, context: str, *, reject_zero: bool = True) -> str:
    if not isinstance(value, str) or SHA256.fullmatch(value) is None:
        fail(f"{context} must be a lower-case SHA-256 value.")
    if reject_zero and value == ZERO_SHA256:
        fail(f"{context} must not use the all-zero placeholder.")
    return value


def canonical_uuid(value: object, context: str, placeholder: str) -> str:
    if not isinstance(value, str):
        fail(f"{context} must be a canonical UUID.")
    try:
        parsed = uuid.UUID(value)
    except (ValueError, AttributeError) as error:
        raise ReleaseContractError(f"{context} must be a canonical UUID.") from error
    if str(parsed) != value or parsed.int == 0:
        fail(f"{context} must be a lower-case canonical non-zero UUID.")
    if value == placeholder:
        fail(f"{context} must not use the reviewed example placeholder.")
    return value


def validate_key_uri(value: object) -> str:
    if not isinstance(value, str):
        fail("keyVaultKeyUri must be a canonical versioned Azure Key Vault HTTPS URI.")
    try:
        parsed = urllib.parse.urlsplit(value)
        port = parsed.port
    except ValueError as error:
        raise ReleaseContractError(
            "keyVaultKeyUri must be a canonical versioned Azure Key Vault HTTPS URI."
        ) from error
    host = parsed.hostname or ""
    if (
        parsed.scheme != "https"
        or parsed.username is not None
        or parsed.password is not None
        or port is not None
        or parsed.query
        or parsed.fragment
        or parsed.netloc != host
        or "%" in parsed.path
    ):
        fail("keyVaultKeyUri must not contain credentials, ports, encoding, query, or fragment.")
    suffix = ".vault.azure.net"
    if not host.endswith(suffix):
        fail("keyVaultKeyUri must use the public Azure Key Vault DNS suffix.")
    vault = host[: -len(suffix)]
    if (
        len(vault) < 3
        or len(vault) > 24
        or DNS_LABEL.fullmatch(vault) is None
        or "--" in vault
        or vault == "replacevault"
    ):
        fail("keyVaultKeyUri contains an invalid or placeholder vault name.")
    segments = parsed.path.split("/")
    if len(segments) != 4 or segments[0] != "" or segments[1] != "keys":
        fail("keyVaultKeyUri must identify one exact key version.")
    key_name, key_version = segments[2], segments[3]
    if KEY_NAME.fullmatch(key_name) is None or KEY_VERSION.fullmatch(key_version) is None:
        fail("keyVaultKeyUri must contain a canonical key name and lower-case version.")
    if set(key_version) == {"0"}:
        fail("keyVaultKeyUri must not use the all-zero key-version placeholder.")
    canonical = f"https://{host}/keys/{key_name}/{key_version}"
    if canonical != value:
        fail("keyVaultKeyUri must use its exact canonical representation.")
    return value


def validate_proxy_endpoint(value: object) -> str:
    if not isinstance(value, str):
        fail("egressProxyEndpoint must be a canonical explicit HTTP CONNECT proxy endpoint.")
    try:
        parsed = urllib.parse.urlsplit(value)
        port = parsed.port
    except ValueError as error:
        raise ReleaseContractError(
            "egressProxyEndpoint must be a canonical explicit HTTP CONNECT proxy endpoint."
        ) from error
    host = parsed.hostname or ""
    if (
        parsed.scheme != "http"
        or parsed.username is not None
        or parsed.password is not None
        or port is None
        or port == 80
        or not (1 <= port <= 65535)
        or parsed.path
        or parsed.query
        or parsed.fragment
        or parsed.netloc != f"{host}:{port}"
        or DNS_NAME.fullmatch(host) is None
        or "." not in host
    ):
        fail(
            "egressProxyEndpoint must be lower-case DNS plus an explicit non-default port "
            "without credentials, path, query, or fragment."
        )
    return value


def validate_trust_secret(value: object) -> str:
    if not isinstance(value, str) or TRUST_SECRET.fullmatch(value) is None:
        fail("trustBundleSecretName must be a versioned Developer receipt trust Secret name.")
    if value == "coding-agent-developer-receipt-trust-v0000":
        fail("trustBundleSecretName must not use the v0000 placeholder.")
    return value


def parse_expectations(
    text: str,
    *,
    expected_source_commit: str,
    expected_change_id: str,
) -> ReleaseExpectations:
    document = parse_strict_json(text)
    if document["schema"] != SCHEMA:
        fail("Azure release expectations use an unknown schema.")

    source_commit = require_string(document, "sourceCommit")
    if SOURCE_COMMIT.fullmatch(source_commit) is None or source_commit != expected_source_commit:
        fail("Azure release expectations do not bind the externally expected source commit.")
    change_id = require_string(document, "changeId")
    if CHANGE_ID.fullmatch(change_id) is None or change_id != expected_change_id:
        fail("Azure release expectations do not bind the externally expected change ID.")

    namespace = require_string(document, "namespace")
    deployment = require_string(document, "workerDeploymentName")
    service_account = require_string(document, "workerServiceAccountName")
    if namespace != NAMESPACE or deployment != WORKER_DEPLOYMENT or service_account != WORKER_SERVICE_ACCOUNT:
        fail("Azure release expectations changed the reviewed Worker namespace or workload identity.")

    subject = require_string(document, "federatedIdentitySubject")
    expected_subject = f"system:serviceaccount:{namespace}:{service_account}"
    if subject != expected_subject:
        fail("federatedIdentitySubject does not exactly bind namespace and ServiceAccount.")

    tenant = canonical_uuid(document["tenantId"], "tenantId", PLACEHOLDER_TENANT)
    client = canonical_uuid(document["clientId"], "clientId", PLACEHOLDER_CLIENT)
    if tenant == client:
        fail("tenantId and clientId must identify distinct reviewed objects.")

    token_audience = require_string(document, "federatedTokenAudience")
    token_path = require_string(document, "federatedTokenFilePath")
    token_expiration = document["federatedTokenExpirationSeconds"]
    if token_audience != TOKEN_AUDIENCE or token_path != TOKEN_PATH:
        fail("Azure release expectations changed the reviewed token audience or path.")
    if isinstance(token_expiration, bool) or token_expiration != TOKEN_EXPIRATION_SECONDS:
        fail("federatedTokenExpirationSeconds must be the reviewed 3600-second value.")

    minimum_sequence = document["minimumTrustBundleSequence"]
    if (
        isinstance(minimum_sequence, bool)
        or not isinstance(minimum_sequence, int)
        or minimum_sequence < 1
        or minimum_sequence > 9223372036854775807
    ):
        fail("minimumTrustBundleSequence must be a positive signed 64-bit integer.")

    return ReleaseExpectations(
        source_commit=source_commit,
        change_id=change_id,
        rendered_manifest_sha256=require_sha256(
            document["renderedManifestSha256"], "renderedManifestSha256"
        ),
        namespace=namespace,
        worker_deployment_name=deployment,
        worker_service_account_name=service_account,
        federated_identity_subject=subject,
        tenant_id=tenant,
        client_id=client,
        key_vault_key_uri=validate_key_uri(document["keyVaultKeyUri"]),
        signing_key_id=require_sha256(document["signingKeyId"], "signingKeyId"),
        token_audience=token_audience,
        token_file_path=token_path,
        token_expiration_seconds=token_expiration,
        egress_proxy_endpoint=validate_proxy_endpoint(document["egressProxyEndpoint"]),
        trust_bundle_secret_name=validate_trust_secret(document["trustBundleSecretName"]),
        trust_bundle_sha256=require_sha256(
            document["trustBundleSha256"], "trustBundleSha256"
        ),
        minimum_trust_bundle_sequence=minimum_sequence,
    )


def parse_release_toolchain(
    text: str,
    *,
    expected_source_commit: str,
) -> dict[str, str]:
    document = parse_json_object(
        text,
        context="Azure release toolchain manifest",
        expected_keys=EXPECTED_TOOLCHAIN_KEYS,
    )
    if document["schema"] != TOOLCHAIN_SCHEMA:
        fail("Azure release toolchain manifest uses an unknown schema.")

    source_commit = document["sourceCommit"]
    if (
        not isinstance(source_commit, str)
        or SOURCE_COMMIT.fullmatch(source_commit) is None
        or set(source_commit) == {"0"}
        or source_commit != expected_source_commit
    ):
        fail(
            "Azure release toolchain manifest does not bind the externally expected "
            "source commit."
        )
    if document["releaseExpectationsSchema"] != SCHEMA:
        fail("Azure release toolchain manifest changed the release-expectations schema.")
    if document["validatorPath"] != VALIDATOR_RELATIVE_PATH:
        fail("Azure release toolchain manifest changed the validator entrypoint path.")
    if document["overlayHelperPath"] != OVERLAY_HELPER_RELATIVE_PATH:
        fail("Azure release toolchain manifest changed the overlay-helper path.")

    validator_sha256 = require_sha256(
        document["validatorSha256"], "Azure release validator SHA-256"
    )
    overlay_helper_sha256 = require_sha256(
        document["overlayHelperSha256"], "Azure release overlay-helper SHA-256"
    )
    return {
        "sourceCommit": source_commit,
        "validatorSha256": validator_sha256,
        "overlayHelperSha256": overlay_helper_sha256,
    }


def load_overlay_module(snapshot: FileSnapshot) -> ModuleType:
    source = strict_utf8_text(snapshot, "Azure release overlay-helper source")
    try:
        code = compile(
            source, os.fspath(snapshot.path), "exec", dont_inherit=True, optimize=0
        )
    except (SyntaxError, ValueError) as error:
        raise ReleaseContractError(
            "Azure release overlay-helper source could not be compiled."
        ) from error
    module = ModuleType("_coding_agent_release_overlay_validator")
    module.__file__ = os.fspath(snapshot.path)
    module.__package__ = ""
    try:
        exec(code, module.__dict__)
    except Exception as error:
        raise ReleaseContractError(
            "Azure release overlay-helper source could not be loaded."
        ) from error
    return module


def validate_release_toolchain(
    toolchain_manifest_path: Path,
    *,
    expected_toolchain_manifest_sha256: str,
    expected_source_commit: str,
) -> ReleaseToolchain:
    approved_manifest_sha256 = require_sha256(
        expected_toolchain_manifest_sha256,
        "Externally expected Azure release toolchain-manifest SHA-256",
    )
    manifest_snapshot = stable_read_regular_file(
        toolchain_manifest_path,
        MAX_TOOLCHAIN_BYTES,
        "Azure release toolchain manifest",
    )
    observed_manifest_sha256 = hashlib.sha256(manifest_snapshot.payload).hexdigest()
    if not hmac.compare_digest(observed_manifest_sha256, approved_manifest_sha256):
        fail(
            "Azure release toolchain-manifest bytes do not match the externally approved SHA-256."
        )
    manifest_text = strict_utf8_text(manifest_snapshot, "Azure release toolchain manifest")
    document = parse_release_toolchain(
        manifest_text,
        expected_source_commit=expected_source_commit,
    )

    executing_validator_path = Path(os.path.abspath(__file__))
    repository_root = executing_validator_path.parents[2]
    expected_validator_path = repository_root / Path(VALIDATOR_RELATIVE_PATH)
    expected_overlay_helper_path = repository_root / Path(OVERLAY_HELPER_RELATIVE_PATH)
    if executing_validator_path != expected_validator_path:
        fail("Azure release validator is not executing from its reviewed repository path.")

    validator_snapshot = stable_read_regular_file(
        executing_validator_path,
        MAX_TOOLCHAIN_SOURCE_BYTES,
        "Azure release validator source",
    )
    observed_validator_sha256 = hashlib.sha256(validator_snapshot.payload).hexdigest()
    if not hmac.compare_digest(observed_validator_sha256, document["validatorSha256"]):
        fail(
            "Executing Azure release validator bytes do not match the approved "
            "toolchain digest."
        )

    overlay_helper_snapshot = stable_read_regular_file(
        expected_overlay_helper_path,
        MAX_TOOLCHAIN_SOURCE_BYTES,
        "Azure release overlay-helper source",
    )
    observed_overlay_helper_sha256 = hashlib.sha256(
        overlay_helper_snapshot.payload
    ).hexdigest()
    if not hmac.compare_digest(
        observed_overlay_helper_sha256, document["overlayHelperSha256"]
    ):
        fail("Azure release overlay-helper bytes do not match the approved toolchain digest.")

    return ReleaseToolchain(
        source_commit=document["sourceCommit"],
        manifest_sha256=approved_manifest_sha256,
        manifest_snapshot=manifest_snapshot,
        validator_snapshot=validator_snapshot,
        overlay_helper_snapshot=overlay_helper_snapshot,
        overlay_module=load_overlay_module(overlay_helper_snapshot),
    )


def validate_manifest(
    text: str, expected: ReleaseExpectations, overlay: ModuleType
) -> None:
    context = "approved Azure Key Vault release manifest"
    overlay.reject_fragments(text, FORBIDDEN_DEPLOYMENT_FRAGMENTS, context)
    config_map = overlay.document_named_kind(
        text, "coding-agent-worker-config", "ConfigMap", context
    )
    service_account = overlay.document_named_kind(
        text, expected.worker_service_account_name, "ServiceAccount", context
    )
    deployment = overlay.document_named_kind(
        text, expected.worker_deployment_name, "Deployment", context
    )

    overlay.require_count(
        config_map, f"  namespace: {expected.namespace}", 1, "release Worker ConfigMap"
    )
    config = overlay.mapping_block(config_map, "data", 0, 2, "release Worker ConfigMap")
    if "DeveloperReceiptAuthentication__SigningKeyPath" in config:
        fail("Release Worker ConfigMap must completely remove SigningKeyPath.")
    required_config = {
        **EXPECTED_CONFIG_VALUES,
        "DeveloperReceiptAuthentication__AzureTenantId": expected.tenant_id,
        "DeveloperReceiptAuthentication__AzureClientId": expected.client_id,
        "DeveloperReceiptAuthentication__AzureKeyVaultKeyUri": expected.key_vault_key_uri,
        "DeveloperReceiptAuthentication__AzureSigningKeyId": expected.signing_key_id,
        "DeveloperReceiptAuthentication__AzureFederatedTokenFilePath": expected.token_file_path,
        "DeveloperReceiptAuthentication__AzureEgressProxyEndpoint": expected.egress_proxy_endpoint,
        "DeveloperReceiptAuthentication__TrustBundleSha256": expected.trust_bundle_sha256,
        "DeveloperReceiptAuthentication__MinimumTrustBundleSequence": str(
            expected.minimum_trust_bundle_sequence
        ),
    }
    developer_receipt_config = {
        key: value
        for key, value in config.items()
        if key.startswith("DeveloperReceiptAuthentication__")
    }
    if set(developer_receipt_config) != set(required_config):
        fail(
            "Release Worker ConfigMap DeveloperReceiptAuthentication key set differs "
            "from the reviewed Azure provider contract."
        )
    for key, value in required_config.items():
        if developer_receipt_config.get(key) != value:
            fail(f"Release Worker ConfigMap does not exactly bind reviewed setting {key}.")

    overlay.require_count(
        service_account,
        f"  namespace: {expected.namespace}",
        1,
        "release Worker ServiceAccount",
    )
    overlay.require_count(
        service_account,
        "automountServiceAccountToken: false",
        1,
        "release Worker ServiceAccount",
    )
    annotations = overlay.mapping_block(
        service_account, "annotations", 2, 4, "release Worker ServiceAccount"
    )
    if annotations != {
        "azure.workload.identity/client-id": expected.client_id,
        "azure.workload.identity/tenant-id": expected.tenant_id,
    }:
        fail("Release Worker ServiceAccount annotations differ from approved tenant/client identity.")

    overlay.require_count(
        deployment,
        f"  namespace: {expected.namespace}",
        1,
        "release Worker Deployment",
    )
    overlay.require_count(
        deployment,
        "coding-agent.openai.com/developer-receipt-signing-provider: azure-key-vault",
        1,
        "release Worker Deployment",
    )
    overlay.require_count(
        deployment,
        "automountServiceAccountToken: false",
        1,
        "release Worker Deployment",
    )
    overlay.require_count(
        deployment,
        f"serviceAccountName: {expected.worker_service_account_name}",
        1,
        "release Worker Deployment",
    )
    overlay.reject_fragments(
        deployment, FORBIDDEN_DEPLOYMENT_FRAGMENTS, "release Worker Deployment"
    )

    overlay.require_count(
        deployment,
        f"- mountPath: {TOKEN_DIRECTORY}\n"
        "          name: azure-workload-identity-token\n"
        "          readOnly: true",
        1,
        "release Worker Deployment",
    )
    overlay.require_count(
        deployment, "name: azure-workload-identity-token", 2, "release Worker Deployment"
    )
    overlay.require_count(
        deployment,
        "- name: azure-workload-identity-token\n"
        "        projected:\n"
        "          defaultMode: 292\n"
        "          sources:\n"
        "          - serviceAccountToken:\n"
        f"              audience: {expected.token_audience}\n"
        f"              expirationSeconds: {expected.token_expiration_seconds}\n"
        f"              path: {TOKEN_FILE_NAME}",
        1,
        "release Worker Deployment",
    )
    overlay.require_count(
        deployment, "serviceAccountToken:", 1, "release Worker Deployment"
    )
    overlay.require_count(
        deployment,
        f"- mountPath: {TRUST_BUNDLE_PATH}\n"
        "          name: developer-receipt-trust\n"
        "          readOnly: true\n"
        "          subPath: trust-bundle.json",
        1,
        "release Worker Deployment",
    )
    overlay.require_count(
        deployment,
        f"secretName: {expected.trust_bundle_secret_name}",
        1,
        "release Worker Deployment",
    )
    overlay.require_count(
        deployment,
        "- name: developer-receipt-trust\n"
        "        secret:\n"
        "          defaultMode: 292\n"
        "          items:\n"
        "          - key: trust-bundle.json\n"
        "            mode: 292\n"
        "            path: trust-bundle.json\n"
        "          optional: false\n"
        f"          secretName: {expected.trust_bundle_secret_name}",
        1,
        "release Worker Deployment",
    )


def validate(
    manifest_path: Path,
    expectations_path: Path,
    toolchain_manifest_path: Path,
    *,
    expected_expectations_sha256: str,
    expected_toolchain_manifest_sha256: str,
    expected_source_commit: str,
    expected_change_id: str,
) -> ReleaseExpectations:
    if SHA256.fullmatch(expected_expectations_sha256) is None:
        fail("Externally expected expectations SHA-256 must be lower-case hexadecimal.")
    if SOURCE_COMMIT.fullmatch(expected_source_commit) is None:
        fail("Externally expected source commit must be a lower-case 40- or 64-hex value.")
    if set(expected_source_commit) == {"0"}:
        fail("Externally expected source commit must not use the all-zero placeholder.")
    if CHANGE_ID.fullmatch(expected_change_id) is None:
        fail("Externally expected change ID is not canonical.")

    toolchain = validate_release_toolchain(
        toolchain_manifest_path,
        expected_toolchain_manifest_sha256=expected_toolchain_manifest_sha256,
        expected_source_commit=expected_source_commit,
    )

    expectations_snapshot = stable_read_regular_file(
        expectations_path, MAX_EXPECTATIONS_BYTES, "Azure release expectations"
    )
    observed_expectations_sha256 = hashlib.sha256(expectations_snapshot.payload).hexdigest()
    if not hmac.compare_digest(observed_expectations_sha256, expected_expectations_sha256):
        fail("Azure release expectations bytes do not match the externally approved SHA-256.")
    expectations_text = strict_utf8_text(expectations_snapshot, "Azure release expectations")
    expected = parse_expectations(
        expectations_text,
        expected_source_commit=expected_source_commit,
        expected_change_id=expected_change_id,
    )

    manifest_snapshot = stable_read_regular_file(
        manifest_path, MAX_MANIFEST_BYTES, "Azure release manifest"
    )
    observed_manifest_sha256 = hashlib.sha256(manifest_snapshot.payload).hexdigest()
    if not hmac.compare_digest(observed_manifest_sha256, expected.rendered_manifest_sha256):
        fail("Azure release manifest bytes do not match the approved rendered-manifest SHA-256.")
    manifest_text = strict_utf8_text(manifest_snapshot, "Azure release manifest")
    try:
        validate_manifest(manifest_text, expected, toolchain.overlay_module)
    except ReleaseContractError:
        raise
    except ValueError as error:
        raise ReleaseContractError(str(error)) from error

    verify_unchanged(
        toolchain.manifest_snapshot,
        MAX_TOOLCHAIN_BYTES,
        "Azure release toolchain manifest",
    )
    verify_unchanged(
        toolchain.validator_snapshot,
        MAX_TOOLCHAIN_SOURCE_BYTES,
        "Azure release validator source",
    )
    verify_unchanged(
        toolchain.overlay_helper_snapshot,
        MAX_TOOLCHAIN_SOURCE_BYTES,
        "Azure release overlay-helper source",
    )
    verify_unchanged(
        expectations_snapshot, MAX_EXPECTATIONS_BYTES, "Azure release expectations"
    )
    verify_unchanged(manifest_snapshot, MAX_MANIFEST_BYTES, "Azure release manifest")
    return expected


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", required=True, type=Path)
    parser.add_argument("--expectations", required=True, type=Path)
    parser.add_argument("--toolchain-manifest", required=True, type=Path)
    parser.add_argument("--expected-expectations-sha256", required=True)
    parser.add_argument("--expected-toolchain-manifest-sha256", required=True)
    parser.add_argument("--expected-source-commit", required=True)
    parser.add_argument("--expected-change-id", required=True)
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)
    try:
        expected = validate(
            args.manifest,
            args.expectations,
            args.toolchain_manifest,
            expected_expectations_sha256=args.expected_expectations_sha256,
            expected_toolchain_manifest_sha256=args.expected_toolchain_manifest_sha256,
            expected_source_commit=args.expected_source_commit,
            expected_change_id=args.expected_change_id,
        )
    except (OSError, UnicodeError, ValueError) as error:
        print(f"Azure Key Vault release manifest contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "Azure Key Vault release manifest contract passed: "
        f"change={expected.change_id} source={expected.source_commit} "
        f"manifest-sha256={expected.rendered_manifest_sha256} "
        f"toolchain-sha256={args.expected_toolchain_manifest_sha256}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
