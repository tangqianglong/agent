from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from types import ModuleType

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
FILES = (
    "tools/ci/install_verified_trivy.sh",
    "tools/ci/extract_verified_tool_archive.py",
    ".github/workflows/production-ci.yml",
    ".github/workflows/release-image.yml",
    ".github/workflows/release-csi-probe-image.yml",
    ".github/workflows/release-azure-key-vault-verifier-image.yml",
)


def load_module() -> ModuleType:
    path = REPOSITORY_ROOT / "tools/ci/validate_trivy_install_contract.py"
    spec = importlib.util.spec_from_file_location("trivy_install_contract", path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Could not load module from {path}.")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


contract = load_module()


class TrivyInstallContractTests(unittest.TestCase):
    def copy_repository_contract(self, root: Path) -> None:
        for relative in FILES:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    def mutate(self, relative: str, old: str, new: str) -> None:
        path = self.root / relative
        text = path.read_text(encoding="utf-8")
        self.assertEqual(1, text.count(old), f"mutation anchor drifted in {relative}")
        path.write_text(text.replace(old, new, 1), encoding="utf-8", newline="\n")

    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.copy_repository_contract(self.root)

    def assert_rejected(self, expected: str) -> None:
        with self.assertRaisesRegex(contract.TrivyInstallContractError, expected):
            contract.validate(self.root)

    def test_accepts_repository_contract(self) -> None:
        contract.validate(self.root)

    def test_rejects_installer_digest_drift(self) -> None:
        self.mutate("tools/ci/install_verified_trivy.sh", 'readonly TRIVY_VERSION="0.72.0"', 'readonly TRIVY_VERSION="0.72.1"')
        self.assert_rejected("digest drifted")

    def test_rejects_extractor_digest_drift(self) -> None:
        self.mutate("tools/ci/extract_verified_tool_archive.py", "MAX_EXPECTED_MEMBER_BYTES = 256", "MAX_EXPECTED_MEMBER_BYTES = 512")
        self.assert_rejected("digest drifted")

    def test_rejects_missing_direct_consumer(self) -> None:
        self.mutate(
            ".github/workflows/release-csi-probe-image.yml",
            "run: bash tools/ci/install_verified_trivy.sh",
            "run: echo skip-trivy-install",
        )
        self.assert_rejected("expected 3 occurrences")

    def test_rejects_raw_trivy_extraction(self) -> None:
        self.mutate(
            ".github/workflows/production-ci.yml",
            "run: bash tools/ci/install_verified_trivy.sh",
            "run: tar --extract --gzip trivy",
        )
        self.assert_rejected("expected 3 occurrences|raw Trivy tar extraction")

    def test_rejects_no_checkout_boundary_regression(self) -> None:
        self.mutate(
            ".github/workflows/release-image.yml",
            "      - name: Log in to GHCR for signing\n",
            "      - name: Unsafe checkout\n        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1\n\n      - name: Log in to GHCR for signing\n",
        )
        self.assert_rejected("no-checkout isolation drifted")

    def test_rejects_relaxed_artifact_digest_handling(self) -> None:
        self.mutate(
            ".github/workflows/release-image.yml",
            "          artifact-ids: ${{ needs.publish.outputs.trivy_tooling_artifact_id }}\n          path: ${{ runner.temp }}/release-trivy-tooling-${{ github.run_id }}-${{ github.run_attempt }}\n          merge-multiple: false\n          digest-mismatch: error\n",
            "          artifact-ids: ${{ needs.publish.outputs.trivy_tooling_artifact_id }}\n          path: ${{ runner.temp }}/release-trivy-tooling-${{ github.run_id }}-${{ github.run_attempt }}\n          merge-multiple: false\n          digest-mismatch: warn\n",
        )
        self.assert_rejected("digest-mismatch: error")

    def test_rejects_artifact_name_selection(self) -> None:
        self.mutate(
            ".github/workflows/release-azure-key-vault-verifier-image.yml",
            "          artifact-ids: ${{ needs.build_primary.outputs.trivy_tooling_artifact_id }}\n",
            "          name: azure-verifier-trivy-tooling\n",
        )
        self.assert_rejected("artifact-ids")

    def test_rejects_nonisolated_download_destination(self) -> None:
        self.mutate(
            ".github/workflows/release-image.yml",
            "          path: ${{ runner.temp }}/release-trivy-tooling-${{ github.run_id }}-${{ github.run_attempt }}\n",
            "          path: artifacts/release-trivy-tooling\n",
        )
        self.assert_rejected("path:.*runner.temp")

    def test_rejects_extra_file_guard_removal(self) -> None:
        self.mutate(
            ".github/workflows/release-image.yml",
            "          if set(entries) != set(expected):\n",
            "          if not set(expected).issubset(entries):\n",
        )
        self.assert_rejected(r"set\(entries\) != set\(expected\)")

    def test_rejects_symlink_guard_removal(self) -> None:
        self.mutate(
            ".github/workflows/release-azure-key-vault-verifier-image.yml",
            "              if not stat.S_ISREG(metadata.st_mode) or path.is_symlink() or metadata.st_nlink != 1:\n",
            "              if not stat.S_ISREG(metadata.st_mode):\n",
        )
        self.assert_rejected("metadata.st_nlink != 1")

    def test_rejects_minimum_actions_permission_removal(self) -> None:
        self.mutate(
            ".github/workflows/release-image.yml",
            "      actions: read # Download only the exact Trivy tooling artifact by immutable ID.\n",
            "",
        )
        self.assert_rejected("actions: read")

    def test_rejects_tooling_retention_drift(self) -> None:
        self.mutate(
            ".github/workflows/release-azure-key-vault-verifier-image.yml",
            "          retention-days: 1\n",
            "          retention-days: 90\n",
        )
        self.assert_rejected("retention-days: 1")

    def test_rejects_hardcoded_installer_hash_drift(self) -> None:
        self.mutate(
            ".github/workflows/release-image.yml",
            f'              "install_verified_trivy.sh": "{contract.INSTALLER_SHA256}",',
            f'              "install_verified_trivy.sh": "{"0" * 64}",',
        )
        self.assert_rejected(contract.INSTALLER_SHA256)

    def test_rejects_symlinked_contract_file(self) -> None:
        path = self.root / ".github/workflows/production-ci.yml"
        target = self.root / "workflow-target.yml"
        path.replace(target)
        try:
            path.symlink_to(target)
        except OSError as error:
            self.skipTest(f"symlinks unavailable: {error}")
        self.assert_rejected("regular non-symlink")


if __name__ == "__main__":
    unittest.main()
