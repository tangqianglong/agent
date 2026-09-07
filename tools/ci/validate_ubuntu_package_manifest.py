#!/usr/bin/env python3
"""Validate the immutable Ubuntu package manifest embedded in a production image."""

from __future__ import annotations

import argparse
import re
from pathlib import Path

SCHEMA = "coding-agent-ubuntu-package-manifest/v1"
SNAPSHOT = re.compile(r"^[0-9]{8}T[0-9]{6}Z$")
SHA256 = re.compile(r"^[0-9a-f]{64}$")
PACKAGE_NAME = re.compile(r"^[a-z0-9][a-z0-9+.-]*(?::[a-z0-9]+)?$")
ARCHITECTURE = re.compile(r"^[a-z0-9][a-z0-9-]*$")


def fail(message: str) -> None:
    raise ValueError(message)


def parse_expected_package(value: str) -> tuple[str, tuple[str, str]]:
    try:
        package_and_version, architecture = value.rsplit("@", 1)
        package, version = package_and_version.split("=", 1)
    except ValueError as error:
        raise argparse.ArgumentTypeError(
            "package must use PACKAGE=VERSION@ARCHITECTURE"
        ) from error
    if not PACKAGE_NAME.fullmatch(package) or not version or not ARCHITECTURE.fullmatch(architecture):
        raise argparse.ArgumentTypeError("package must use PACKAGE=VERSION@ARCHITECTURE")
    return package, (version, architecture)


def validate_manifest(
    path: Path,
    expected_snapshot: str,
    expected_packages: dict[str, tuple[str, str]],
) -> dict[str, object]:
    if not SNAPSHOT.fullmatch(expected_snapshot):
        fail(f"Expected snapshot is not canonical: {expected_snapshot!r}.")
    if not expected_packages:
        fail("At least one exact expected package is required.")

    lines = path.read_text(encoding="utf-8").splitlines()
    if not lines or any(not line for line in lines):
        fail("Ubuntu package manifest must be non-empty and contain no blank lines.")

    singleton: dict[str, str] = {}
    requested: dict[str, tuple[str, str]] = {}
    packages: dict[str, tuple[str, str]] = {}
    package_rows: list[str] = []
    allowed_singletons = {
        "schema",
        "snapshot",
        "source",
        "source-sha256",
        "signed-by",
        "check-valid-until",
        "allow-insecure",
        "allow-unauthenticated",
    }

    for line_number, line in enumerate(lines, start=1):
        fields = line.split("\t")
        record_type = fields[0]
        if record_type in allowed_singletons:
            if len(fields) != 2 or record_type in singleton:
                fail(f"Manifest line {line_number} has a duplicate or malformed {record_type!r} record.")
            singleton[record_type] = fields[1]
        elif record_type in {"requested", "package"}:
            if len(fields) != 4:
                fail(f"Manifest line {line_number} has a malformed {record_type!r} record.")
            name, version, architecture = fields[1:]
            if not PACKAGE_NAME.fullmatch(name) or not version or not ARCHITECTURE.fullmatch(architecture):
                fail(f"Manifest line {line_number} has an unsafe package identity.")
            target = requested if record_type == "requested" else packages
            if name in target:
                fail(f"Manifest contains duplicate {record_type} package {name!r}.")
            target[name] = (version, architecture)
            if record_type == "package":
                package_rows.append(line)
        else:
            fail(f"Manifest line {line_number} has an unknown record type {record_type!r}.")

    expected_singletons = {
        "schema": SCHEMA,
        "snapshot": expected_snapshot,
        "source": f"https://snapshot.ubuntu.com/ubuntu/{expected_snapshot}/",
        "signed-by": "/usr/share/keyrings/ubuntu-archive-keyring.gpg",
        "check-valid-until": "true",
        "allow-insecure": "false",
        "allow-unauthenticated": "false",
    }
    for key, expected in expected_singletons.items():
        if singleton.get(key) != expected:
            fail(f"Manifest {key!r} must be {expected!r}; observed {singleton.get(key)!r}.")
    source_sha256 = singleton.get("source-sha256", "")
    if not SHA256.fullmatch(source_sha256):
        fail("Manifest source-sha256 must be an exact lowercase SHA-256 value.")
    if requested != expected_packages:
        fail(f"Requested package set drifted: expected {expected_packages!r}; observed {requested!r}.")
    if package_rows != sorted(package_rows):
        fail("Installed package rows must be bytewise sorted.")
    if not packages:
        fail("Installed package inventory must not be empty.")

    for package, identity in expected_packages.items():
        package_identity = packages.get(package)
        if package_identity != identity:
            fail(
                f"Installed package {package!r} must match {identity!r}; observed {package_identity!r}."
            )

    return {
        "schema": SCHEMA,
        "snapshot": expected_snapshot,
        "sourceSha256": source_sha256,
        "requestedPackages": len(requested),
        "installedPackages": len(packages),
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--snapshot", required=True)
    parser.add_argument("--package", action="append", default=[], type=parse_expected_package)
    args = parser.parse_args()
    expected_packages: dict[str, tuple[str, str]] = {}
    for package, identity in args.package:
        if package in expected_packages:
            parser.error(f"duplicate expected package: {package}")
        expected_packages[package] = identity
    try:
        summary = validate_manifest(args.manifest, args.snapshot, expected_packages)
        print(
            "Ubuntu snapshot package manifest passed: "
            f"snapshot={summary['snapshot']}, requested={summary['requestedPackages']}, "
            f"installed={summary['installedPackages']}."
        )
        return 0
    except (OSError, ValueError) as error:
        print(f"Ubuntu snapshot package manifest failed: {error}", file=__import__("sys").stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
