#!/usr/bin/env python3
"""Calculate the reviewed production NetworkPolicy spec digest from protected release JSON.

The input must come from the protected release-rendering path. Deriving this expectation from
an already-deployed target cluster would be circular and is not release approval evidence.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import kubernetes_network_policy_contract as network_policy_contract

OUTPUT_SCHEMA = "coding-agent-kubernetes-target-network-policy-digest/v1"


def calculate(path: Path, namespace: str) -> str:
    normalized = network_policy_contract.read_rendered_network_policy_json(path, namespace)
    return network_policy_contract.network_policy_specs_sha256(namespace, normalized)


def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    value.add_argument("--network-policies-json", required=True, type=Path)
    value.add_argument("--namespace", required=True)
    return value


def main() -> int:
    args = parser().parse_args()
    try:
        digest = calculate(args.network_policies_json, args.namespace)
    except (OSError, UnicodeError, ValueError) as error:
        print(f"Kubernetes target NetworkPolicy digest calculation failed: {error}", file=sys.stderr)
        return 1
    print(json.dumps({"schema": OUTPUT_SCHEMA, "specsSha256": digest}, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
