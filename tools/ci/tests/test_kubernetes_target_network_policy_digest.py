from __future__ import annotations

import copy
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
TOOLS_DIRECTORY = REPOSITORY_ROOT / "tools/ci"
if str(TOOLS_DIRECTORY) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIRECTORY))

import calculate_kubernetes_target_network_policy_digest as calculator
import kubernetes_network_policy_contract as contract


class KubernetesTargetNetworkPolicyDigestTests(unittest.TestCase):
    namespace = contract.PRODUCTION_NAMESPACE

    @staticmethod
    def document(sql_cidr: str = "192.0.2.0/24") -> dict[str, object]:
        specs = contract.reviewed_network_policy_specs(sql_cidr)
        return {
            "apiVersion": "v1",
            "kind": "List",
            "items": [
                {
                    "apiVersion": "networking.k8s.io/v1",
                    "kind": "NetworkPolicy",
                    "metadata": {"name": name, "namespace": contract.PRODUCTION_NAMESPACE},
                    "spec": copy.deepcopy(specs[name]),
                }
                for name in sorted(specs)
            ],
        }

    @staticmethod
    def write_document(root: Path, document: object, name: str = "network-policies.json") -> Path:
        path = root / name
        path.write_text(
            json.dumps(document, ensure_ascii=False, separators=(",", ":"), sort_keys=True),
            encoding="utf-8",
            newline="\n",
        )
        return path

    def test_calculates_domain_separated_digest_and_ignores_semantic_order(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            first_document = self.document()
            second_document = copy.deepcopy(first_document)
            second_document["items"].reverse()
            worker = next(
                item
                for item in second_document["items"]
                if item["metadata"]["name"] == "allow-worker-egress"
            )
            worker["spec"]["egress"].reverse()
            dns = next(rule for rule in worker["spec"]["egress"] if len(rule["ports"]) == 2)
            dns["ports"].reverse()
            first = calculator.calculate(self.write_document(root, first_document, "first.json"), self.namespace)
            second = calculator.calculate(self.write_document(root, second_document, "second.json"), self.namespace)

        self.assertEqual(first, second)
        self.assertEqual(64, len(first))
        self.assertNotEqual("0" * 64, first)

    def test_consistent_reviewed_cidr_change_produces_a_distinct_release_expectation(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            original = calculator.calculate(self.write_document(root, self.document(), "original.json"), self.namespace)
            changed = calculator.calculate(
                self.write_document(root, self.document("198.51.100.0/24"), "changed.json"),
                self.namespace,
            )
        self.assertNotEqual(original, changed)

    def test_rejects_missing_extra_duplicate_and_wrong_identity_objects(self) -> None:
        mutations = []
        missing = self.document()
        missing["items"].pop()
        mutations.append(("missing", missing))
        extra = self.document()
        extra["items"].append(copy.deepcopy(extra["items"][0]))
        mutations.append(("extra", extra))
        duplicate = self.document()
        duplicate["items"][-1] = copy.deepcopy(duplicate["items"][0])
        mutations.append(("duplicate", duplicate))
        wrong_api = self.document()
        wrong_api["items"][0]["apiVersion"] = "networking.k8s.io/v1beta1"
        mutations.append(("api", wrong_api))
        wrong_namespace = self.document()
        wrong_namespace["items"][0]["metadata"]["namespace"] = "other-system"
        mutations.append(("namespace", wrong_namespace))
        metadata_drift = self.document()
        metadata_drift["items"][0]["metadata"]["labels"] = {"unexpected": "value"}
        mutations.append(("metadata", metadata_drift))

        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            for label, document in mutations:
                with self.subTest(label=label):
                    path = self.write_document(root, document, f"{label}.json")
                    with self.assertRaises(contract.NetworkPolicyContractError):
                        calculator.calculate(path, self.namespace)

    def test_rejects_unreviewed_spec_and_inconsistent_sql_cidr(self) -> None:
        unreviewed = self.document()
        api_ingress = next(
            item for item in unreviewed["items"]
            if item["metadata"]["name"] == "allow-api-ingress"
        )
        api_ingress["spec"]["ingress"][0]["ports"][0]["port"] = 8443
        inconsistent = self.document()
        migration = next(
            item for item in inconsistent["items"]
            if item["metadata"]["name"] == "allow-sql-migration-egress"
        )
        sql_rule = next(rule for rule in migration["spec"]["egress"] if "ipBlock" in rule["to"][0])
        sql_rule["to"][0]["ipBlock"]["cidr"] = "198.51.100.0/24"

        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            for label, document in (("unreviewed", unreviewed), ("inconsistent", inconsistent)):
                with self.subTest(label=label):
                    path = self.write_document(root, document, f"{label}.json")
                    with self.assertRaises(contract.NetworkPolicyContractError):
                        calculator.calculate(path, self.namespace)

    def test_rejects_relative_symlink_hardlink_bom_and_duplicate_json_property(self) -> None:
        with self.assertRaisesRegex(contract.NetworkPolicyContractError, "absolute"):
            calculator.calculate(Path("network-policies.json"), self.namespace)

        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            source = self.write_document(root, self.document(), "source.json")
            symlink = root / "symlink.json"
            try:
                symlink.symlink_to(source)
            except OSError:
                symlink = None
            if symlink is not None:
                with self.assertRaisesRegex(contract.NetworkPolicyContractError, "regular non-link"):
                    calculator.calculate(symlink, self.namespace)

            hardlink = root / "hardlink.json"
            try:
                os.link(source, hardlink)
            except OSError:
                hardlink = None
            if hardlink is not None:
                with self.assertRaisesRegex(contract.NetworkPolicyContractError, "regular non-link"):
                    calculator.calculate(source, self.namespace)
                hardlink.unlink()

            bom = root / "bom.json"
            bom.write_bytes(b"\xef\xbb\xbf{}")
            with self.assertRaisesRegex(contract.NetworkPolicyContractError, "BOM"):
                calculator.calculate(bom, self.namespace)

            duplicate_property = root / "duplicate-property.json"
            duplicate_property.write_text(
                '{"apiVersion":"v1","apiVersion":"v1","kind":"List","items":[]}',
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(contract.NetworkPolicyContractError, "duplicate property"):
                calculator.calculate(duplicate_property, self.namespace)

    def test_rejects_non_list_top_level_and_wrong_requested_namespace(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            wrong_kind = self.document()
            wrong_kind["kind"] = "NetworkPolicyList"
            path = self.write_document(root, wrong_kind)
            with self.assertRaisesRegex(contract.NetworkPolicyContractError, "Kubernetes v1 List"):
                calculator.calculate(path, self.namespace)
            valid = self.write_document(root, self.document(), "valid.json")
            with self.assertRaisesRegex(contract.NetworkPolicyContractError, "exactly"):
                calculator.calculate(valid, "other-system")


if __name__ == "__main__":
    unittest.main()
