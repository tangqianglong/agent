#!/usr/bin/env python3
"""Calculate reviewed ConfigMap data digests for the target-cluster acceptance Gate.

Inputs must come from the protected release-rendering path. Calculating these values from the
already-deployed target cluster would be circular and is not release approval evidence.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

import validate_kubernetes_target_acceptance as contract

MAX_CONFIG_MAP_BYTES = 2 * 1024 * 1024
CONFIG_MAP_INPUTS = (
    ("shared", "coding-agent-config"),
    ("api", "coding-agent-api-config"),
    ("worker", "coding-agent-worker-config"),
)
OUTPUT_SCHEMA = "coding-agent-kubernetes-target-config-digests/v1"


def reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for key, item in pairs:
        if key in value:
            raise ValueError(f"ConfigMap JSON contains duplicate property: {key}")
        value[key] = item
    return value


def read_config_map(path: Path, expected_name: str) -> dict[str, str]:
    if not path.is_absolute():
        raise ValueError(f"ConfigMap JSON path must be absolute: {path}")
    if path.is_symlink() or not path.is_file():
        raise ValueError(f"ConfigMap JSON path must be a regular non-symlink file: {path}")
    size = path.stat().st_size
    if size <= 0 or size > MAX_CONFIG_MAP_BYTES:
        raise ValueError(f"ConfigMap JSON path has an invalid size: {path}")
    raw = path.read_bytes()
    if len(raw) != size or raw.startswith(b"\xef\xbb\xbf"):
        raise ValueError(f"ConfigMap JSON changed while reading or contains a UTF-8 BOM: {path}")
    try:
        document = json.loads(raw.decode("utf-8"), object_pairs_hook=reject_duplicate_keys)
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ValueError(f"ConfigMap JSON must be strict UTF-8 JSON: {path}") from error
    if not isinstance(document, dict):
        raise ValueError(f"ConfigMap JSON must contain one Kubernetes object: {path}")
    if document.get("apiVersion") != "v1" or document.get("kind") != "ConfigMap":
        raise ValueError(f"ConfigMap JSON has an unexpected apiVersion or kind: {path}")
    metadata = document.get("metadata")
    if not isinstance(metadata, dict):
        raise ValueError(f"ConfigMap JSON metadata is malformed: {path}")
    if metadata.get("name") != expected_name or metadata.get("namespace") != "coding-agent-system":
        raise ValueError(f"ConfigMap JSON identity differs from the reviewed production object: {path}")
    if "binaryData" in document:
        raise ValueError(f"Reviewed production ConfigMaps must not contain binaryData: {path}")
    data = document.get("data")
    if not isinstance(data, dict) or not data or not all(
        isinstance(key, str) and isinstance(value, str)
        for key, value in data.items()
    ):
        raise ValueError(f"ConfigMap JSON data must contain only string keys and values: {path}")
    return data


def calculate(paths: dict[str, Path]) -> dict[str, str]:
    expected_keys = {key for key, _ in CONFIG_MAP_INPUTS}
    if set(paths) != expected_keys:
        raise ValueError("Exactly the shared, API, and Worker ConfigMap JSON paths are required.")
    result: dict[str, str] = {}
    for key, name in CONFIG_MAP_INPUTS:
        result[f"{key}ConfigSha256"] = contract.config_map_data_sha256(
            name,
            read_config_map(paths[key], name),
        )
    return result


def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    for key, _ in CONFIG_MAP_INPUTS:
        value.add_argument(f"--{key}-configmap-json", required=True, type=Path)
    return value


def main() -> int:
    args = parser().parse_args()
    try:
        digests = calculate({
            key: getattr(args, f"{key}_configmap_json")
            for key, _ in CONFIG_MAP_INPUTS
        })
    except (OSError, UnicodeError, ValueError) as error:
        print(f"Kubernetes target ConfigMap digest calculation failed: {error}", file=sys.stderr)
        return 1
    output = {"schema": OUTPUT_SCHEMA, **digests}
    print(json.dumps(output, ensure_ascii=True, separators=(",", ":"), sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())