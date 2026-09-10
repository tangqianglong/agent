#!/usr/bin/env python3
"""Fail-closed validation that a pulled Docker image is the exact pushed OCI digest."""

from __future__ import annotations

import argparse
import json
import math
import re
import sys
from pathlib import Path

MAX_INSPECT_BYTES = 4 * 1024 * 1024
MAX_INSPECT_DEPTH = 64

SHA256 = re.compile(r"^sha256:[0-9a-f]{64}$")
REPOSITORY_COMPONENT = re.compile(r"^[a-z0-9]+(?:[._-]+[a-z0-9]+)*$")


def fail(message: str) -> None:
    raise ValueError(message)


def write_summary(path: Path, summary: dict[str, object]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(summary, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def parse_ghcr_reference(reference: str) -> tuple[str, str]:
    if reference != reference.lower():
        fail("Pushed image reference must be lower-case.")
    if reference.count("@") != 1:
        fail("Pushed image reference must contain exactly one digest separator.")

    repository, digest = reference.split("@", maxsplit=1)
    if not SHA256.fullmatch(digest):
        fail("Pushed image reference must end in an exact lower-case sha256 digest.")
    if not repository.startswith("ghcr.io/"):
        fail("Pushed image reference must use the expected ghcr.io registry.")

    path = repository.removeprefix("ghcr.io/")
    components = path.split("/")
    if len(components) < 2 or any(
        not REPOSITORY_COMPONENT.fullmatch(component) for component in components
    ):
        fail("Pushed image reference has an invalid GHCR repository path.")
    return repository, digest


def _unique_object(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for name, value in pairs:
        if name in result:
            # Check decoded names at every depth, including ignored metadata.
            # Do not echo the key or value: Docker metadata can contain secrets.
            fail("Docker image inspect evidence contains duplicate JSON member names.")
        result[name] = value
    return result


def _reject_constant(value: str) -> object:
    fail("Docker image inspect evidence contains a non-finite JSON number.")


def _finite_float(value: str) -> float:
    parsed = float(value)
    if not math.isfinite(parsed):
        _reject_constant(value)
    return parsed


def _check_json_depth(raw: bytes) -> None:
    # Count containers before materializing JSON. UTF-8 continuation bytes cannot
    # be ASCII delimiters. This is only a resource preflight; json.loads still
    # validates all syntax, escaping and container matching afterward.
    depth = 0
    quoted = escaped = False
    for value in raw:
        if quoted:
            if escaped:
                escaped = False
            elif value == 92:  # backslash
                escaped = True
            elif value == 34:  # quote
                quoted = False
        elif value == 34:
            quoted = True
        elif value in (91, 123):  # [ {
            depth += 1
            if depth > MAX_INSPECT_DEPTH:
                fail("Docker image inspect evidence exceeds the JSON nesting limit.")
        elif value in (93, 125):  # ] }
            depth -= 1


def _read_inspect_json(path: Path) -> object:
    # Bound the actual read, not just a pre-read stat that can become stale.
    with path.open("rb") as stream:
        raw = stream.read(MAX_INSPECT_BYTES + 1)
    if len(raw) > MAX_INSPECT_BYTES:
        fail("Docker image inspect evidence exceeds the JSON byte limit.")
    _check_json_depth(raw)
    try:
        return json.loads(
            raw.decode("utf-8"),
            object_pairs_hook=_unique_object,
            parse_constant=_reject_constant,
            parse_float=_finite_float,
        )
    except (UnicodeError, json.JSONDecodeError, RecursionError):
        fail("Docker image inspect evidence must be well-formed bounded UTF-8 JSON.")


def validate_inspect(path: Path, expected_reference: str) -> dict[str, object]:
    if not path.is_file():
        fail(f"Docker image inspect evidence is missing: {path}")

    repository, digest = parse_ghcr_reference(expected_reference)
    payload = _read_inspect_json(path)
    if not isinstance(payload, list) or len(payload) != 1 or not isinstance(payload[0], dict):
        fail("Docker image inspect evidence must contain exactly one image object.")

    image = payload[0]
    image_id = str(image.get("Id", "")).lower()
    if not SHA256.fullmatch(image_id):
        fail("Docker image inspect evidence has no immutable local image content ID.")

    raw_repo_digests = image.get("RepoDigests")
    if not isinstance(raw_repo_digests, list) or not raw_repo_digests:
        fail("Docker image inspect evidence has no registry digest identities.")
    if any(not isinstance(item, str) for item in raw_repo_digests):
        fail("Docker image inspect registry digest identities are invalid.")

    repo_digests = [item.lower() for item in raw_repo_digests]
    if len(repo_digests) != len(set(repo_digests)):
        fail("Docker image inspect evidence contains duplicate registry digest identities.")
    if expected_reference not in repo_digests:
        fail(
            "Pulled Docker image does not expose the exact pushed registry digest: "
            f"expected={expected_reference}, observed={repo_digests}."
        )

    if image.get("Os") != "linux":
        fail(f"Docker acceptance image OS must be linux, observed {image.get('Os')!r}.")
    if image.get("Architecture") != "amd64":
        fail(
            "Docker acceptance image architecture must match the GitHub-hosted amd64 gate, "
            f"observed {image.get('Architecture')!r}."
        )

    root_fs = image.get("RootFS")
    if (
        not isinstance(root_fs, dict)
        or root_fs.get("Type") != "layers"
        or not isinstance(root_fs.get("Layers"), list)
        or not root_fs["Layers"]
    ):
        fail("Docker image inspect evidence has no non-empty layered root filesystem.")

    return {
        "repository": repository,
        "registryDigest": digest,
        "exactReference": expected_reference,
        "localImageId": image_id,
        "repoDigestVerified": True,
        "repoDigests": repo_digests,
        "os": image["Os"],
        "architecture": image["Architecture"],
        "rootFsLayerCount": len(root_fs["Layers"]),
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--image-inspect", required=True, type=Path)
    parser.add_argument("--expected-reference", required=True)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()

    summary: dict[str, object] = {
        "schema": "coding-agent-pushed-image-reference-evidence/v1",
        "expectedReference": args.expected_reference,
        "validationPassed": False,
    }
    try:
        # Persist the expected immutable subject even if later parsing fails.
        write_summary(args.output, summary)
        summary["image"] = validate_inspect(args.image_inspect, args.expected_reference)
        summary["validationPassed"] = True
        write_summary(args.output, summary)
        print(
            "Pushed image reference evidence passed: "
            f"{summary['image']['exactReference']} -> {summary['image']['localImageId']}."
        )
        return 0
    except (json.JSONDecodeError, OSError, ValueError) as error:
        # Persistence failure must not leave a success-shaped failure receipt.
        summary["validationPassed"] = False
        summary.pop("image", None)
        summary["validationError"] = str(error)
        try:
            write_summary(args.output, summary)
        except OSError as write_error:
            print(
                f"Pushed image reference failure evidence could not be persisted: {write_error}",
                file=sys.stderr,
            )
        print(f"Pushed image reference evidence validation failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
