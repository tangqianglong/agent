from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_azure_key_vault_overlay.py"
SPEC = importlib.util.spec_from_file_location("azure_key_vault_overlay_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = contract
SPEC.loader.exec_module(contract)

TENANT_ID = "11111111-1111-1111-1111-111111111111"
CLIENT_ID = "22222222-2222-2222-2222-222222222222"
KEY_URI = "https://replacevault.vault.azure.net/keys/developer-receipt/00000000000000000000000000000000"
ZERO_SHA256 = "0" * 64

VALID_RENDERED = f"""apiVersion: v1
kind: ConfigMap
metadata:
  name: coding-agent-worker-config
  namespace: coding-agent-system
data:
  DeveloperReceiptAuthentication__AzureClientId: {CLIENT_ID}
  DeveloperReceiptAuthentication__AzureEgressProxyEndpoint: {contract.PROXY_ENDPOINT}
  DeveloperReceiptAuthentication__AzureFederatedTokenFilePath: {contract.TOKEN_PATH}
  DeveloperReceiptAuthentication__AzureKeyVaultKeyUri: {KEY_URI}
  DeveloperReceiptAuthentication__AzureMaxRetries: "2"
  DeveloperReceiptAuthentication__AzureMaxRetryDelayMilliseconds: "2000"
  DeveloperReceiptAuthentication__AzureNetworkTimeoutSeconds: "5"
  DeveloperReceiptAuthentication__AzureRetryDelayMilliseconds: "200"
  DeveloperReceiptAuthentication__AzureSigningKeyId: "{ZERO_SHA256}"
  DeveloperReceiptAuthentication__AzureTenantId: {TENANT_ID}
  DeveloperReceiptAuthentication__Enabled: "true"
  DeveloperReceiptAuthentication__MinimumTrustBundleSequence: "1"
  DeveloperReceiptAuthentication__Provider: azure-key-vault
  DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds: "30"
  DeveloperReceiptAuthentication__TrustBundlePath: {contract.TRUST_BUNDLE_PATH}
  DeveloperReceiptAuthentication__TrustBundleSha256: "{ZERO_SHA256}"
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
        - mountPath: {contract.TOKEN_DIRECTORY}
          name: azure-workload-identity-token
          readOnly: true
        - mountPath: {contract.TRUST_BUNDLE_PATH}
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
              audience: {contract.TOKEN_AUDIENCE}
              expirationSeconds: {contract.TOKEN_EXPIRATION_SECONDS}
              path: {contract.TOKEN_FILE_NAME}
      - name: developer-receipt-trust
        secret:
          defaultMode: 292
          items:
          - key: trust-bundle.json
            mode: 292
            path: trust-bundle.json
          optional: false
          secretName: {contract.TRUST_BUNDLE_SECRET}
"""


class AzureKeyVaultOverlayContractTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name) / "repository"
        overlay = self.root / contract.OVERLAY_DIRECTORY
        overlay.parent.mkdir(parents=True)
        shutil.copytree(REPOSITORY_ROOT / contract.OVERLAY_DIRECTORY, overlay)
        self.rendered = self.root / contract.DEFAULT_RENDERED_PATH
        self.rendered.parent.mkdir(parents=True)
        self.rendered.write_text(VALID_RENDERED, encoding="utf-8", newline="\n")

    def tearDown(self) -> None:
        self.temporary.cleanup()

    @staticmethod
    def replace_once(path: Path, old: str, new: str) -> None:
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {path}: expected one {old!r}, observed {text.count(old)}"
            )
        path.write_text(text.replace(old, new, 1), encoding="utf-8", newline="\n")

    def source(self, name: str) -> Path:
        return self.root / contract.OVERLAY_DIRECTORY / name

    def validate_mutation(self, mutation, message: str) -> None:
        mutation()
        with self.assertRaisesRegex(contract.ContractError, message):
            contract.validate(self.root, self.rendered)

    def test_accepts_reviewed_source_and_rendered_contract(self) -> None:
        contract.validate(self.root, self.rendered)

    def test_repository_source_accepts_the_real_kustomize_render(self) -> None:
        preview = REPOSITORY_ROOT / "artifacts/rendered-azure-key-vault-overlay-preview.yaml"
        if not preview.is_file():
            self.skipTest("local kustomize preview is not present")
        contract.validate(REPOSITORY_ROOT, preview)

    def test_rejects_kustomization_base_or_patch_drift(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.source("kustomization.yaml"), "  - ../../kubernetes\n", "  - ../kubernetes\n"
            ),
            "exact three reviewed patches",
        )

    def test_rejects_incomplete_atomic_provider_switch(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.source("configmap.patch.yaml"),
                "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n",
                "",
            ),
            "exact atomic provider switch key set",
        )

    def test_rejects_source_signing_path_that_is_not_deleted(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.source("configmap.patch.yaml"),
                "  DeveloperReceiptAuthentication__SigningKeyPath: null\n",
                "  DeveloperReceiptAuthentication__SigningKeyPath: /tmp/private.pem\n",
            ),
            "atomically delete SigningKeyPath",
        )

    def test_rejects_volume_mount_deletion_by_name_regression(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.source("worker-deployment.patch.yaml"),
                "            - mountPath: /opt/coding-agent/developer-receipt-signing\n              $patch: delete\n",
                "            - name: developer-receipt-signing-material\n              $patch: delete\n",
            ),
            "mountPath: /opt/coding-agent/developer-receipt-signing",
        )

    def test_rejects_source_identity_annotation_mismatch(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.source("serviceaccount.patch.yaml"), CLIENT_ID, "33333333-3333-3333-3333-333333333333"
            ),
            "annotations must exactly match",
        )

    def test_rejects_rendered_signing_key_path(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered,
                "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n",
                "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n"
                "  DeveloperReceiptAuthentication__SigningKeyPath: /tmp/private.pem\n",
            ),
            "must remove DeveloperReceiptAuthentication__SigningKeyPath",
        )

    def test_rejects_rendered_local_private_key_materializer(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered,
                "      containers:\n",
                "      initContainers:\n      - name: materialize-developer-receipt-signing\n"
                "      containers:\n",
            ),
            "forbidden local signing material",
        )

    def test_rejects_wrong_token_audience(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(self.rendered, contract.TOKEN_AUDIENCE, "api://wrong-audience"),
            "serviceAccountToken",
        )

    def test_rejects_wrong_token_expiration(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered, "              expirationSeconds: 3600\n", "              expirationSeconds: 7200\n"
            ),
            "serviceAccountToken",
        )

    def test_rejects_wrong_token_path(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered, "              path: azure-identity-token\n", "              path: default-token\n"
            ),
            "serviceAccountToken",
        )

    def test_rejects_rendered_identity_annotation_mismatch(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered,
                f"    azure.workload.identity/client-id: {CLIENT_ID}\n",
                "    azure.workload.identity/client-id: 33333333-3333-3333-3333-333333333333\n",
            ),
            "annotations must exactly match",
        )

    def test_rejects_ambient_proxy_configuration(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered,
                "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n",
                "  DeveloperReceiptAuthentication__Provider: azure-key-vault\n"
                "  HTTPS_PROXY: http://ambient-proxy.invalid:8080\n",
            ),
            "ambient proxy",
        )

    def test_rejects_client_secret_injection(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered,
                "      containers:\n",
                "      containers:\n      - name: AZURE_CLIENT_SECRET\n",
            ),
            "AZURE_CLIENT_SECRET",
        )

    def test_rejects_missing_public_trust_mount(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered,
                f"        - mountPath: {contract.TRUST_BUNDLE_PATH}\n"
                "          name: developer-receipt-trust\n"
                "          readOnly: true\n"
                "          subPath: trust-bundle.json\n",
                "",
            ),
            "developer-receipt-trust",
        )

    def test_rejects_missing_automount_disable(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.rendered,
                "      automountServiceAccountToken: false\n",
                "      automountServiceAccountToken: true\n",
            ),
            "automountServiceAccountToken: false",
        )

    def test_rejects_unversioned_key_vault_uri(self) -> None:
        self.validate_mutation(
            lambda: self.replace_once(
                self.source("configmap.patch.yaml"), KEY_URI, "https://replacevault.vault.azure.net/keys/developer-receipt"
            ),
            "versioned HTTPS Azure Key Vault key URI",
        )


if __name__ == "__main__":
    unittest.main()
