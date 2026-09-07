#!/usr/bin/env python3
"""Mutation tests for the environment-bound Azure Key Vault release manifest contract."""

from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_azure_key_vault_release_manifest.py"
OVERLAY_HELPER_PATH = REPOSITORY_ROOT / "tools/ci/validate_azure_key_vault_overlay.py"
MODULE_NAME = "azure_release_manifest_validator"
SPEC = importlib.util.spec_from_file_location(MODULE_NAME, VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
validator = importlib.util.module_from_spec(SPEC)
sys.modules[MODULE_NAME] = validator
SPEC.loader.exec_module(validator)

SOURCE_COMMIT = "a" * 40
CHANGE_ID = "CHG-2026-0001"
TENANT_ID = "6f9619ff-8b86-d011-b42d-00c04fc964ff"
CLIENT_ID = "12345678-1234-4abc-8def-1234567890ab"
KEY_URI = (
    "https://prodvault01.vault.azure.net/keys/developer-receipt/"
    "abcdef0123456789abcdef0123456789"
)
SIGNING_KEY_ID = "1" * 64
TRUST_BUNDLE_SHA256 = "2" * 64
TRUST_SECRET = "coding-agent-developer-receipt-trust-v0001"
PROXY = "http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128"


class AzureKeyVaultReleaseManifestContractTests(unittest.TestCase):
    maxDiff = None

    def manifest(self) -> str:
        return f"""apiVersion: v1
kind: ConfigMap
metadata:
  name: coding-agent-worker-config
  namespace: coding-agent-system
data:
  DeveloperReceiptAuthentication__Enabled: \"true\"
  DeveloperReceiptAuthentication__Provider: azure-key-vault
  DeveloperReceiptAuthentication__AzureTenantId: {TENANT_ID}
  DeveloperReceiptAuthentication__AzureClientId: {CLIENT_ID}
  DeveloperReceiptAuthentication__AzureKeyVaultKeyUri: {KEY_URI}
  DeveloperReceiptAuthentication__AzureSigningKeyId: \"{SIGNING_KEY_ID}\"
  DeveloperReceiptAuthentication__AzureFederatedTokenFilePath: /var/run/secrets/azure/tokens/azure-identity-token
  DeveloperReceiptAuthentication__AzureEgressProxyEndpoint: {PROXY}
  DeveloperReceiptAuthentication__AzureNetworkTimeoutSeconds: \"5\"
  DeveloperReceiptAuthentication__AzureMaxRetries: \"2\"
  DeveloperReceiptAuthentication__AzureRetryDelayMilliseconds: \"200\"
  DeveloperReceiptAuthentication__AzureMaxRetryDelayMilliseconds: \"2000\"
  DeveloperReceiptAuthentication__TrustBundlePath: /opt/coding-agent/developer-receipt-trust/trust-bundle.json
  DeveloperReceiptAuthentication__TrustBundleSha256: \"{TRUST_BUNDLE_SHA256}\"
  DeveloperReceiptAuthentication__MinimumTrustBundleSequence: \"3\"
  DeveloperReceiptAuthentication__ExpirationWarningSeconds: \"604800\"
  DeveloperReceiptAuthentication__SignTimeoutSeconds: \"10\"
  DeveloperReceiptAuthentication__SignCancellationGraceSeconds: \"2\"
  DeveloperReceiptAuthentication__MaxConcurrentSignOperations: \"2\"
  DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds: \"30\"
  DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds: \"30\"
---
apiVersion: v1
automountServiceAccountToken: false
kind: ServiceAccount
metadata:
  annotations:
    azure.workload.identity/client-id: {CLIENT_ID}
    azure.workload.identity/tenant-id: {TENANT_ID}
  name: coding-agent-worker
  namespace: coding-agent-system
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: coding-agent-worker
  namespace: coding-agent-system
spec:
  template:
    metadata:
      annotations:
        coding-agent.openai.com/developer-receipt-signing-provider: azure-key-vault
    spec:
      automountServiceAccountToken: false
      containers:
      - name: coding-agent
        volumeMounts:
        - mountPath: /var/run/secrets/azure/tokens
          name: azure-workload-identity-token
          readOnly: true
        - mountPath: /opt/coding-agent/developer-receipt-trust/trust-bundle.json
          name: developer-receipt-trust
          readOnly: true
          subPath: trust-bundle.json
      serviceAccountName: coding-agent-worker
      volumes:
      - name: azure-workload-identity-token
        projected:
          defaultMode: 292
          sources:
          - serviceAccountToken:
              audience: api://AzureADTokenExchange
              expirationSeconds: 3600
              path: azure-identity-token
      - name: developer-receipt-trust
        secret:
          defaultMode: 292
          items:
          - key: trust-bundle.json
            mode: 292
            path: trust-bundle.json
          optional: false
          secretName: {TRUST_SECRET}
"""

    def expectations(self, manifest_bytes: bytes) -> dict[str, object]:
        return {
            "schema": validator.SCHEMA,
            "sourceCommit": SOURCE_COMMIT,
            "changeId": CHANGE_ID,
            "renderedManifestSha256": hashlib.sha256(manifest_bytes).hexdigest(),
            "namespace": "coding-agent-system",
            "workerDeploymentName": "coding-agent-worker",
            "workerServiceAccountName": "coding-agent-worker",
            "federatedIdentitySubject": (
                "system:serviceaccount:coding-agent-system:coding-agent-worker"
            ),
            "tenantId": TENANT_ID,
            "clientId": CLIENT_ID,
            "keyVaultKeyUri": KEY_URI,
            "signingKeyId": SIGNING_KEY_ID,
            "federatedTokenAudience": "api://AzureADTokenExchange",
            "federatedTokenFilePath": (
                "/var/run/secrets/azure/tokens/azure-identity-token"
            ),
            "federatedTokenExpirationSeconds": 3600,
            "egressProxyEndpoint": PROXY,
            "trustBundleSecretName": TRUST_SECRET,
            "trustBundleSha256": TRUST_BUNDLE_SHA256,
            "minimumTrustBundleSequence": 3,
        }

    def toolchain(self) -> dict[str, object]:
        return {
            "schema": validator.TOOLCHAIN_SCHEMA,
            "sourceCommit": SOURCE_COMMIT,
            "releaseExpectationsSchema": validator.SCHEMA,
            "validatorPath": validator.VALIDATOR_RELATIVE_PATH,
            "validatorSha256": hashlib.sha256(VALIDATOR_PATH.read_bytes()).hexdigest(),
            "overlayHelperPath": validator.OVERLAY_HELPER_RELATIVE_PATH,
            "overlayHelperSha256": hashlib.sha256(
                OVERLAY_HELPER_PATH.read_bytes()
            ).hexdigest(),
        }

    def write_case(
        self,
        directory: Path,
        *,
        manifest: str | bytes | None = None,
        expectation_mutator=None,
        raw_expectations: bytes | None = None,
        bind_manifest: bool = True,
        toolchain_mutator=None,
        raw_toolchain: bytes | None = None,
    ) -> tuple[Path, Path, str, Path, str]:
        manifest_value = self.manifest() if manifest is None else manifest
        manifest_bytes = (
            manifest_value.encode("utf-8")
            if isinstance(manifest_value, str)
            else manifest_value
        )
        manifest_path = directory / "rendered-release.yaml"
        manifest_path.write_bytes(manifest_bytes)

        document = self.expectations(manifest_bytes)
        if not bind_manifest:
            document["renderedManifestSha256"] = "f" * 64
        if expectation_mutator is not None:
            expectation_mutator(document)
        expectations_bytes = raw_expectations
        if expectations_bytes is None:
            expectations_bytes = (
                json.dumps(document, indent=2, sort_keys=True, ensure_ascii=True) + "\n"
            ).encode("utf-8")
        expectations_path = directory / "expectations.json"
        expectations_path.write_bytes(expectations_bytes)

        toolchain_document = self.toolchain()
        if toolchain_mutator is not None:
            toolchain_mutator(toolchain_document)
        toolchain_bytes = raw_toolchain
        if toolchain_bytes is None:
            toolchain_bytes = (
                json.dumps(
                    toolchain_document,
                    indent=2,
                    sort_keys=True,
                    ensure_ascii=True,
                )
                + "\n"
            ).encode("utf-8")
        toolchain_path = directory / "release-toolchain.json"
        toolchain_path.write_bytes(toolchain_bytes)
        return (
            manifest_path,
            expectations_path,
            hashlib.sha256(expectations_bytes).hexdigest(),
            toolchain_path,
            hashlib.sha256(toolchain_bytes).hexdigest(),
        )

    def validate_case(
        self,
        manifest_path: Path,
        expectations_path: Path,
        expectations_sha256: str,
        toolchain_path: Path,
        toolchain_sha256: str,
        *,
        source_commit: str = SOURCE_COMMIT,
        change_id: str = CHANGE_ID,
    ):
        return validator.validate(
            manifest_path,
            expectations_path,
            toolchain_path,
            expected_expectations_sha256=expectations_sha256,
            expected_toolchain_manifest_sha256=toolchain_sha256,
            expected_source_commit=source_commit,
            expected_change_id=change_id,
        )

    def assert_rejected(self, **case_options) -> str:
        with tempfile.TemporaryDirectory() as temp:
            paths = self.write_case(Path(temp), **case_options)
            with self.assertRaises(validator.ReleaseContractError) as raised:
                self.validate_case(*paths)
            return str(raised.exception)

    def test_accepts_approved_environment_bound_manifest(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            paths = self.write_case(Path(temp))
            result = self.validate_case(*paths)
        self.assertEqual(CHANGE_ID, result.change_id)
        self.assertEqual(SOURCE_COMMIT, result.source_commit)
        self.assertEqual(TRUST_SECRET, result.trust_bundle_secret_name)

    def test_rejects_expectations_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            manifest, expectations, _, toolchain, toolchain_digest = self.write_case(
                Path(temp)
            )
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "externally approved SHA-256"
            ):
                self.validate_case(
                    manifest, expectations, "e" * 64, toolchain, toolchain_digest
                )

    def test_rejects_toolchain_manifest_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            manifest, expectations, digest, toolchain, _ = self.write_case(Path(temp))
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "toolchain-manifest bytes"
            ):
                self.validate_case(
                    manifest, expectations, digest, toolchain, "e" * 64
                )

    def test_rejects_zero_external_toolchain_manifest_digest(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            manifest, expectations, digest, toolchain, _ = self.write_case(Path(temp))
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "all-zero placeholder"
            ):
                self.validate_case(
                    manifest, expectations, digest, toolchain, "0" * 64
                )

    def test_rejects_duplicate_toolchain_property(self) -> None:
        document = self.toolchain()
        normal = json.dumps(document, sort_keys=True)[1:]
        raw = (
            f'{{"schema":"{validator.TOOLCHAIN_SCHEMA}",'
            f'"schema":"{validator.TOOLCHAIN_SCHEMA}",' + normal + "\n"
        ).encode("utf-8")
        message = self.assert_rejected(raw_toolchain=raw)
        self.assertIn("duplicate property", message)

    def test_rejects_unreviewed_toolchain_property(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__("unreviewed", True)
        )
        self.assertIn("keys differ", message)

    def test_rejects_toolchain_schema_drift(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__(
                "schema", "coding-agent-azure-key-vault-release-toolchain/v2"
            )
        )
        self.assertIn("unknown schema", message)

    def test_rejects_toolchain_source_commit_drift(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__("sourceCommit", "b" * 40)
        )
        self.assertIn("externally expected source commit", message)

    def test_rejects_toolchain_expectations_schema_drift(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__(
                "releaseExpectationsSchema",
                "coding-agent-azure-key-vault-release-expectations/v2",
            )
        )
        self.assertIn("release-expectations schema", message)

    def test_rejects_toolchain_validator_path_drift(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__(
                "validatorPath", "tools/ci/unreviewed_validator.py"
            )
        )
        self.assertIn("validator entrypoint path", message)

    def test_rejects_toolchain_overlay_helper_path_drift(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__(
                "overlayHelperPath", "tools/ci/unreviewed_helper.py"
            )
        )
        self.assertIn("overlay-helper path", message)

    def test_rejects_executing_validator_digest_drift(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__(
                "validatorSha256", "e" * 64
            )
        )
        self.assertIn("Executing Azure release validator bytes", message)

    def test_rejects_overlay_helper_digest_drift(self) -> None:
        message = self.assert_rejected(
            toolchain_mutator=lambda value: value.__setitem__(
                "overlayHelperSha256", "e" * 64
            )
        )
        self.assertIn("overlay-helper bytes", message)

    def test_rejects_crlf_toolchain_manifest(self) -> None:
        document = self.toolchain()
        raw = (
            json.dumps(document, indent=2, sort_keys=True, ensure_ascii=True) + "\n"
        ).replace("\n", "\r\n").encode("utf-8")
        message = self.assert_rejected(raw_toolchain=raw)
        self.assertIn("LF-only", message)

    def test_rejects_toolchain_manifest_without_final_lf(self) -> None:
        raw = json.dumps(
            self.toolchain(), indent=2, sort_keys=True, ensure_ascii=True
        ).encode("utf-8")
        message = self.assert_rejected(raw_toolchain=raw)
        self.assertIn("final LF", message)

    def test_rejects_rendered_manifest_digest_mismatch(self) -> None:
        message = self.assert_rejected(bind_manifest=False)
        self.assertIn("approved rendered-manifest SHA-256", message)

    def test_rejects_duplicate_expectation_property(self) -> None:
        manifest = self.manifest().encode("utf-8")
        document = self.expectations(manifest)
        normal = json.dumps(document, sort_keys=True)[1:]
        raw = (
            f'{{"schema":"{validator.SCHEMA}","schema":"{validator.SCHEMA}",' + normal + "\n"
        ).encode("utf-8")
        message = self.assert_rejected(manifest=manifest, raw_expectations=raw)
        self.assertIn("duplicate property", message)

    def test_rejects_unreviewed_expectation_property(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__("unreviewed", True)
        )
        self.assertIn("keys differ", message)

    def test_rejects_placeholder_tenant(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "tenantId", validator.PLACEHOLDER_TENANT
            )
        )
        self.assertIn("example placeholder", message)

    def test_rejects_placeholder_client(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "clientId", validator.PLACEHOLDER_CLIENT
            )
        )
        self.assertIn("example placeholder", message)

    def test_rejects_same_tenant_and_client(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__("clientId", TENANT_ID)
        )
        self.assertIn("distinct reviewed objects", message)

    def test_rejects_placeholder_vault(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "keyVaultKeyUri",
                "https://replacevault.vault.azure.net/keys/developer-receipt/"
                + "a" * 32,
            )
        )
        self.assertIn("placeholder vault", message)

    def test_rejects_zero_key_version(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "keyVaultKeyUri",
                "https://prodvault01.vault.azure.net/keys/developer-receipt/"
                + "0" * 32,
            )
        )
        self.assertIn("all-zero key-version", message)

    def test_rejects_unversioned_key_uri(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "keyVaultKeyUri",
                "https://prodvault01.vault.azure.net/keys/developer-receipt",
            )
        )
        self.assertIn("exact key version", message)

    def test_rejects_zero_signing_key_id(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "signingKeyId", "0" * 64
            )
        )
        self.assertIn("all-zero placeholder", message)

    def test_rejects_proxy_credentials(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "egressProxyEndpoint", "http://user:pass@proxy.example.internal:3128"
            )
        )
        self.assertIn("without credentials", message)

    def test_rejects_placeholder_trust_secret(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "trustBundleSecretName",
                "coding-agent-developer-receipt-trust-v0000",
            )
        )
        self.assertIn("v0000 placeholder", message)

    def test_rejects_zero_trust_bundle_digest(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "trustBundleSha256", "0" * 64
            )
        )
        self.assertIn("all-zero placeholder", message)

    def test_rejects_non_positive_trust_sequence(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "minimumTrustBundleSequence", 0
            )
        )
        self.assertIn("positive signed 64-bit", message)

    def test_rejects_federated_subject_drift(self) -> None:
        message = self.assert_rejected(
            expectation_mutator=lambda value: value.__setitem__(
                "federatedIdentitySubject",
                "system:serviceaccount:coding-agent-system:other-worker",
            )
        )
        self.assertIn("does not exactly bind", message)

    def test_rejects_external_source_commit_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            paths = self.write_case(Path(temp))
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "externally expected source commit"
            ):
                self.validate_case(*paths, source_commit="b" * 40)

    def test_rejects_all_zero_external_source_commit(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            paths = self.write_case(Path(temp))
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "all-zero placeholder"
            ):
                self.validate_case(*paths, source_commit="0" * 40)

    def test_rejects_external_change_id_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            paths = self.write_case(Path(temp))
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "externally expected change ID"
            ):
                self.validate_case(*paths, change_id="CHG-2026-9999")

    def test_rejects_rendered_signing_path_residue(self) -> None:
        mutated = self.manifest().replace(
            "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n",
            "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n"
            "  DeveloperReceiptAuthentication__SigningKeyPath: /private/key.pem\n",
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("completely remove SigningKeyPath", message)

    def test_rejects_unreviewed_developer_receipt_setting(self) -> None:
        mutated = self.manifest().replace(
            "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n",
            "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n"
            "  DeveloperReceiptAuthentication__UnreviewedControl: forbidden\n",
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("key set differs", message)

    def test_rejects_service_account_identity_drift(self) -> None:
        mutated = self.manifest().replace(
            f"azure.workload.identity/client-id: {CLIENT_ID}",
            "azure.workload.identity/client-id: 87654321-4321-4abc-8def-1234567890ab",
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("annotations differ", message)

    def test_rejects_wrong_projected_token_audience(self) -> None:
        mutated = self.manifest().replace(
            "audience: api://AzureADTokenExchange", "audience: api://wrong-audience"
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("audience: api://AzureADTokenExchange", message)

    def test_rejects_projected_token_default_mode_drift(self) -> None:
        mutated = self.manifest().replace(
            "          defaultMode: 292\n          sources:\n",
            "          defaultMode: 420\n          sources:\n",
            1,
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("defaultMode: 292", message)

    def test_rejects_local_private_key_material(self) -> None:
        mutated = self.manifest().replace(
            "      containers:\n",
            "      initContainers:\n"
            "      - name: materialize-developer-receipt-signing\n"
            "      containers:\n",
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("forbidden fragment", message)

    def test_rejects_local_private_key_secret_outside_deployment(self) -> None:
        mutated = self.manifest() + """---
apiVersion: v1
kind: Secret
metadata:
  name: coding-agent-developer-receipt-signing-v0001
  namespace: coding-agent-system
"""
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("coding-agent-developer-receipt-signing-", message)

    def test_rejects_rendered_trust_secret_drift(self) -> None:
        mutated = self.manifest().replace(TRUST_SECRET, "coding-agent-developer-receipt-trust-v0002")
        message = self.assert_rejected(manifest=mutated)
        self.assertIn(TRUST_SECRET, message)

    def test_rejects_rendered_trust_digest_drift(self) -> None:
        mutated = self.manifest().replace(TRUST_BUNDLE_SHA256, "3" * 64)
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("TrustBundleSha256", message)

    def test_rejects_ambient_proxy_injection(self) -> None:
        mutated = self.manifest().replace(
            "      containers:\n",
            "      containers:\n"
            "      - env:\n"
            "        - name: HTTPS_PROXY\n"
            "          value: http://unreviewed.example:8080\n",
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("HTTPS_PROXY", message)

    def test_rejects_client_secret_injection(self) -> None:
        mutated = self.manifest().replace(
            "      containers:\n",
            "      containers:\n"
            "      - env:\n"
            "        - name: AZURE_CLIENT_SECRET\n"
            "          value: forbidden\n",
        )
        message = self.assert_rejected(manifest=mutated)
        self.assertIn("AZURE_CLIENT_SECRET", message)

    def test_rejects_crlf_manifest(self) -> None:
        message = self.assert_rejected(manifest=self.manifest().replace("\n", "\r\n").encode())
        self.assertIn("LF-only", message)

    def test_rejects_manifest_without_final_lf(self) -> None:
        message = self.assert_rejected(manifest=self.manifest().rstrip("\n"))
        self.assertIn("final LF", message)

    def test_rejects_symlinked_expectations_when_supported(self) -> None:
        if not hasattr(os, "symlink"):
            self.skipTest("symlinks are unavailable")
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            manifest, expectations, digest, toolchain, toolchain_digest = (
                self.write_case(directory)
            )
            target = directory / "expectations-target.json"
            expectations.replace(target)
            try:
                expectations.symlink_to(target.name)
            except OSError as error:
                self.skipTest(f"symlink creation is unavailable: {error}")
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "symlink or reparse point"
            ):
                self.validate_case(
                    manifest, expectations, digest, toolchain, toolchain_digest
                )

    def test_rejects_symlinked_toolchain_manifest_when_supported(self) -> None:
        if not hasattr(os, "symlink"):
            self.skipTest("symlinks are unavailable")
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            manifest, expectations, digest, toolchain, toolchain_digest = (
                self.write_case(directory)
            )
            target = directory / "release-toolchain-target.json"
            toolchain.replace(target)
            try:
                toolchain.symlink_to(target.name)
            except OSError as error:
                self.skipTest(f"symlink creation is unavailable: {error}")
            with self.assertRaisesRegex(
                validator.ReleaseContractError, "symlink or reparse point"
            ):
                self.validate_case(
                    manifest, expectations, digest, toolchain, toolchain_digest
                )

    def test_rejects_toolchain_manifest_change_after_semantic_validation(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            paths = self.write_case(Path(temp))
            original = validator.validate_manifest

            def mutate_after_validation(text, expected, overlay):
                original(text, expected, overlay)
                paths[3].write_text(
                    paths[3].read_text(encoding="utf-8") + " ",
                    encoding="utf-8",
                    newline="\n",
                )

            with mock.patch.object(validator, "validate_manifest", mutate_after_validation):
                with self.assertRaisesRegex(
                    validator.ReleaseContractError, "changed after validation"
                ):
                    self.validate_case(*paths)

    def test_rejects_manifest_change_after_semantic_validation(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            paths = self.write_case(Path(temp))
            original = validator.validate_manifest

            def mutate_after_validation(text, expected, overlay):
                original(text, expected, overlay)
                paths[0].write_text(text + "# drift\n", encoding="utf-8", newline="\n")

            with mock.patch.object(validator, "validate_manifest", mutate_after_validation):
                with self.assertRaisesRegex(
                    validator.ReleaseContractError, "changed after validation"
                ):
                    self.validate_case(*paths)


if __name__ == "__main__":
    unittest.main()
