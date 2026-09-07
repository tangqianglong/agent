from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
TOOLS_DIRECTORY = REPOSITORY_ROOT / "tools/ci"
if str(TOOLS_DIRECTORY) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIRECTORY))

import calculate_kubernetes_target_config_digests as calculator
import validate_kubernetes_target_acceptance as validator


class KubernetesTargetConfigDigestTests(unittest.TestCase):
    def write_config_map(
        self,
        root: Path,
        name: str,
        data: dict[str, str],
        *,
        namespace: str = "coding-agent-system",
        binary_data: dict[str, str] | None = None,
    ) -> Path:
        document: dict[str, object] = {
            "apiVersion": "v1",
            "kind": "ConfigMap",
            "metadata": {"name": name, "namespace": namespace},
            "data": data,
        }
        if binary_data is not None:
            document["binaryData"] = binary_data
        path = root / f"{name}.json"
        path.write_text(
            json.dumps(document, ensure_ascii=False, separators=(",", ":"), sort_keys=True),
            encoding="utf-8",
            newline="\n",
        )
        return path

    def test_calculates_all_three_domain_separated_digests(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            paths = {
                "shared": self.write_config_map(root, "coding-agent-config", {"B": "2", "A": "1"}),
                "api": self.write_config_map(root, "coding-agent-api-config", {"A": "1"}),
                "worker": self.write_config_map(root, "coding-agent-worker-config", {"A": "1"}),
            }
            observed = calculator.calculate(paths)
        self.assertEqual(
            validator.config_map_data_sha256("coding-agent-config", {"A": "1", "B": "2"}),
            observed["sharedConfigSha256"],
        )
        self.assertNotEqual(observed["apiConfigSha256"], observed["workerConfigSha256"])
        self.assertTrue(all(len(value) == 64 for value in observed.values()))

    def test_rejects_relative_path_wrong_identity_and_binary_data(self) -> None:
        with self.assertRaisesRegex(ValueError, "absolute"):
            calculator.read_config_map(Path("relative.json"), "coding-agent-config")
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            wrong = self.write_config_map(root, "coding-agent-config", {"A": "1"}, namespace="other")
            with self.assertRaisesRegex(ValueError, "identity"):
                calculator.read_config_map(wrong, "coding-agent-config")
            binary = self.write_config_map(
                root,
                "coding-agent-worker-config",
                {"A": "1"},
                binary_data={"payload": "AA=="},
            )
            with self.assertRaisesRegex(ValueError, "binaryData"):
                calculator.read_config_map(binary, "coding-agent-worker-config")

    def test_rejects_duplicate_properties_bom_and_non_string_data(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            duplicate = root / "duplicate.json"
            duplicate.write_text(
                '{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"coding-agent-config","namespace":"coding-agent-system"},"data":{"A":"1","A":"2"}}',
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "duplicate"):
                calculator.read_config_map(duplicate, "coding-agent-config")
            bom = root / "bom.json"
            bom.write_bytes(b"\xef\xbb\xbf{}")
            with self.assertRaisesRegex(ValueError, "BOM"):
                calculator.read_config_map(bom, "coding-agent-config")
            invalid = self.write_config_map(root, "coding-agent-api-config", {"A": "1"})
            document = json.loads(invalid.read_text(encoding="utf-8"))
            document["data"]["Count"] = 1
            invalid.write_text(json.dumps(document), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, "string keys and values"):
                calculator.read_config_map(invalid, "coding-agent-api-config")

    def test_rejects_missing_or_extra_config_map_input(self) -> None:
        with self.assertRaisesRegex(ValueError, "Exactly"):
            calculator.calculate({})
        with self.assertRaisesRegex(ValueError, "Exactly"):
            calculator.calculate({
                "shared": Path("C:/missing"),
                "api": Path("C:/missing"),
                "worker": Path("C:/missing"),
                "extra": Path("C:/missing"),
            })


if __name__ == "__main__":
    unittest.main()