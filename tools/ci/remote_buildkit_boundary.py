#!/usr/bin/env python3
"""Own an explicit BuildKit daemon for Buildx's remote driver.

Buildx v0.36.1 can inject network.host for docker-container builders. Release
workflows call this helper so daemon creation, inspection, evidence, and cleanup
remain explicit and fail closed without changing the Buildx action pin.
"""

from __future__ import annotations

import argparse
import errno
import json
import os
import re
import stat
import subprocess
import sys
from pathlib import Path
from typing import Sequence

if __package__:
    from .bounded_verifier_process import BoundedProcessError, run_bounded
else:
    from bounded_verifier_process import BoundedProcessError, run_bounded

BUILDKIT_IMAGE = (
    "moby/buildkit:v0.32.2@"
    "sha256:28a898719c18a33f4e8000685287fa36fd0dd9560c6440227d3a732d79bb41d8"
)
BUILDKIT_COMMAND = ("--log-format=text",)
FORBIDDEN_ENTITLEMENTS = (
    "allow-insecure-entitlement",
    "network.host",
    "security.insecure",
)
RESOURCE_NAME = re.compile(r"^[a-z0-9][a-z0-9_.-]{0,127}$")
CONTAINER_ID = re.compile(r"^[0-9a-f]{64}$")
EVIDENCE_COMPONENT = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$")


# Complete diagnostics per pipe, never a truncated success. The trusted Docker
# CLI remains responsible for its own internal allocations and descendants.
MAX_COMMAND_OUTPUT_BYTES = 4 * 1024 * 1024
COMMAND_TIMEOUT_SECONDS = 300
CONTAINER_INVENTORY = ("docker", "container", "ls", "--all", "--no-trunc", "--format", "{{json .Names}}")
BUILDER_INVENTORY = ("docker", "buildx", "ls", "--no-trunc", "--format", "json")
INVENTORY_CONTAINER_NAME = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*(?:/[A-Za-z0-9][A-Za-z0-9_.-]*)?$")


class BoundaryError(RuntimeError):
    """Raised when the explicit remote BuildKit boundary is not satisfied."""


def run(command: Sequence[str], *, check: bool = True) -> subprocess.CompletedProcess[str]:
    try:
        result = run_bounded(
            list(command), cwd=Path.cwd(), env=dict(os.environ),
            timeout=COMMAND_TIMEOUT_SECONDS, maximum=MAX_COMMAND_OUTPUT_BYTES,
        )
        stdout = result.stdout.decode("utf-8", errors="strict")
        stderr = result.stderr.decode("utf-8", errors="strict")
    except (BoundedProcessError, UnicodeDecodeError):
        raise BoundaryError("BuildKit command failed its complete bounded UTF-8 execution contract.") from None
    if check and result.returncode != 0:
        raise BoundaryError(f"BuildKit command failed (exit code {result.returncode}).")
    return subprocess.CompletedProcess(list(command), result.returncode, stdout, stderr)


def validate_name(value: str, label: str) -> str:
    if RESOURCE_NAME.fullmatch(value) is None:
        raise BoundaryError(f"{label} is not a bounded Docker resource name: {value!r}")
    return value


def require_absent(name: str) -> None:
    if resource_exists(("docker", "container", "inspect", name)):
        raise BoundaryError(f"Refusing to reuse pre-existing BuildKit container {name}.")


def write_github_output(path: Path, container: str) -> None:
    if not path.is_absolute():
        raise BoundaryError("GITHUB_OUTPUT must be an absolute runner-created path.")
    with path.open("a", encoding="utf-8", newline="\n") as stream:
        stream.write(f"container={container}\n")


def start(container: str, github_output: Path) -> None:
    validate_name(container, "BuildKit container")
    require_absent(container)
    result = run(
        (
            "docker",
            "run",
            "--detach",
            "--pull=always",
            "--name",
            container,
            "--privileged",
            "--network",
            "bridge",
            "--restart=no",
            BUILDKIT_IMAGE,
            *BUILDKIT_COMMAND,
        )
    )
    container_id = result.stdout.strip()
    if CONTAINER_ID.fullmatch(container_id) is None:
        raise BoundaryError("Explicit BuildKit daemon did not return a canonical container ID.")
    write_github_output(github_output, container)


def require_linux_evidence_support() -> None:
    if sys.platform != "linux":
        raise BoundaryError("BuildKit evidence custody requires a Linux runner.")
    for name in ("O_DIRECTORY", "O_NOFOLLOW", "O_CLOEXEC"):
        if not hasattr(os, name):
            raise BoundaryError(f"Linux evidence custody is missing required flag {name}.")
    if os.open not in os.supports_dir_fd or os.mkdir not in os.supports_dir_fd:
        raise BoundaryError("Linux evidence custody requires openat/mkdirat dir_fd support.")
    if os.stat not in os.supports_dir_fd or os.stat not in os.supports_follow_symlinks:
        raise BoundaryError("Linux evidence custody requires no-follow fstatat support.")


def validate_evidence_component(value: str, label: str) -> str:
    if value in ("", ".", "..") or EVIDENCE_COMPONENT.fullmatch(value) is None:
        raise BoundaryError(f"{label} is not a bounded evidence path component: {value!r}")
    return value


def evidence_components(workspace: Path, evidence_dir: Path) -> tuple[tuple[str, ...], tuple[str, ...]]:
    if not workspace.is_absolute() or workspace.anchor != "/":
        raise BoundaryError("Evidence workspace must be an absolute canonical Linux path.")
    workspace_parts = tuple(workspace.parts[1:])
    if not workspace_parts:
        raise BoundaryError("Evidence workspace must not be the filesystem root.")
    if any(part in ("", ".", "..") for part in workspace_parts):
        raise BoundaryError("Evidence workspace must not contain traversal components.")
    if evidence_dir.is_absolute():
        raise BoundaryError("Evidence directory must be workspace-relative.")
    directory_parts = tuple(evidence_dir.parts)
    if not directory_parts:
        raise BoundaryError("Evidence directory must not be empty.")
    for part in directory_parts:
        validate_evidence_component(part, "Evidence directory component")
    return workspace_parts, directory_parts


def validate_directory_identity(parent_fd: int, name: str, child_fd: int) -> None:
    opened = os.fstat(child_fd)
    linked = os.stat(name, dir_fd=parent_fd, follow_symlinks=False)
    if not stat.S_ISDIR(opened.st_mode) or not stat.S_ISDIR(linked.st_mode):
        raise BoundaryError(f"Evidence path component is not a directory: {name!r}")
    if (opened.st_dev, opened.st_ino) != (linked.st_dev, linked.st_ino):
        raise BoundaryError(f"Evidence directory identity drifted while opening: {name!r}")


def open_evidence_directory(workspace: Path, evidence_dir: Path) -> int:
    require_linux_evidence_support()
    workspace_parts, directory_parts = evidence_components(workspace, evidence_dir)
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC
    current_fd = os.open("/", flags)
    try:
        for component in workspace_parts:
            next_fd = os.open(component, flags, dir_fd=current_fd)
            try:
                validate_directory_identity(current_fd, component, next_fd)
            except BaseException:
                os.close(next_fd)
                raise
            os.close(current_fd)
            current_fd = next_fd
        for component in directory_parts:
            try:
                os.mkdir(component, 0o700, dir_fd=current_fd)
            except FileExistsError:
                pass
            next_fd = os.open(component, flags, dir_fd=current_fd)
            try:
                validate_directory_identity(current_fd, component, next_fd)
            except BaseException:
                os.close(next_fd)
                raise
            os.close(current_fd)
            current_fd = next_fd
        return current_fd
    except BaseException:
        os.close(current_fd)
        raise


def validate_evidence_file_status(value: os.stat_result, filename: str) -> None:
    if not stat.S_ISREG(value.st_mode):
        raise BoundaryError(f"BuildKit evidence is not a regular file: {filename}")
    if value.st_nlink != 1:
        raise BoundaryError(f"BuildKit evidence has an unsafe link count: {filename}")
    if value.st_mode & 0o077:
        raise BoundaryError(f"BuildKit evidence grants group or other permissions: {filename}")


def write_evidence(workspace: Path, evidence_dir: Path, filename: str, content: str) -> None:
    validate_evidence_component(filename, "Evidence filename")
    directory_fd = open_evidence_directory(workspace, evidence_dir)
    file_fd: int | None = None
    try:
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC
        try:
            file_fd = os.open(filename, flags, 0o600, dir_fd=directory_fd)
        except OSError as error:
            if error.errno == errno.EEXIST:
                raise BoundaryError(
                    f"Refusing to replace pre-existing BuildKit evidence: {filename}"
                ) from error
            raise
        before = os.fstat(file_fd)
        validate_evidence_file_status(before, filename)
        payload = content.encode("utf-8", errors="strict")
        offset = 0
        while offset < len(payload):
            written = os.write(file_fd, payload[offset:])
            if written <= 0:
                raise BoundaryError(f"BuildKit evidence write made no progress: {filename}")
            offset += written
        os.fsync(file_fd)
        after = os.fstat(file_fd)
        validate_evidence_file_status(after, filename)
        if (before.st_dev, before.st_ino) != (after.st_dev, after.st_ino):
            raise BoundaryError(f"BuildKit evidence identity drifted during write: {filename}")
        if after.st_size != len(payload):
            raise BoundaryError(f"BuildKit evidence length mismatch after durable write: {filename}")
        linked = os.stat(filename, dir_fd=directory_fd, follow_symlinks=False)
        validate_evidence_file_status(linked, filename)
        if (after.st_dev, after.st_ino) != (linked.st_dev, linked.st_ino):
            raise BoundaryError(f"BuildKit evidence pathname identity drifted: {filename}")
        os.fsync(directory_fd)
    finally:
        if file_fd is not None:
            os.close(file_fd)
        os.close(directory_fd)


def load_single_inspection(source: str) -> dict[str, object]:
    try:
        value = json.loads(source)
    except json.JSONDecodeError as error:
        raise BoundaryError(f"Docker inspection output is not JSON: {error}") from error
    if not isinstance(value, list) or len(value) != 1 or not isinstance(value[0], dict):
        raise BoundaryError("Expected exactly one explicit BuildKit daemon inspection record.")
    return value[0]


def nested(value: dict[str, object], *keys: str) -> object:
    current: object = value
    for key in keys:
        if not isinstance(current, dict):
            return None
        current = current.get(key)
    return current


def validate_inspection(inspect_text: str, container_source: str) -> None:
    container = load_single_inspection(container_source)
    expected: dict[str, object] = {
        "Config.Image": BUILDKIT_IMAGE,
        "Config.Cmd": list(BUILDKIT_COMMAND),
        "HostConfig.Privileged": True,
        "HostConfig.NetworkMode": "bridge",
        "HostConfig.RestartPolicy.Name": "no",
        "HostConfig.RestartPolicy.MaximumRetryCount": 0,
        "State.Running": True,
    }
    observed: dict[str, object] = {
        "Config.Image": nested(container, "Config", "Image"),
        "Config.Cmd": nested(container, "Config", "Cmd"),
        "HostConfig.Privileged": nested(container, "HostConfig", "Privileged"),
        "HostConfig.NetworkMode": nested(container, "HostConfig", "NetworkMode"),
        "HostConfig.RestartPolicy.Name": nested(container, "HostConfig", "RestartPolicy", "Name"),
        "HostConfig.RestartPolicy.MaximumRetryCount": nested(
            container, "HostConfig", "RestartPolicy", "MaximumRetryCount"
        ),
        "State.Running": nested(container, "State", "Running"),
    }
    if observed != expected:
        raise BoundaryError(f"Explicit BuildKit daemon contract mismatch: {observed!r}")
    if re.search(r"(?m)^Driver:\s+remote\s*$", inspect_text) is None:
        raise BoundaryError("Buildx builder did not report the remote driver.")
    serialized = (inspect_text + "\n" + json.dumps(container, sort_keys=True)).lower()
    present = [token for token in FORBIDDEN_ENTITLEMENTS if token in serialized]
    if present:
        raise BoundaryError(f"Remote BuildKit boundary exposes forbidden entitlements: {present!r}")


def verify(container: str, builder: str, workspace: Path, evidence_dir: Path, label: str) -> None:
    validate_name(container, "BuildKit container")
    validate_name(builder, "Buildx builder")
    inspect_result = run(("docker", "buildx", "inspect", builder, "--bootstrap"))
    container_result = run(("docker", "container", "inspect", container))
    logs_result = run(("docker", "container", "logs", container))
    write_evidence(workspace, evidence_dir, f"buildx-{label}-bootstrap.txt", inspect_result.stdout)
    write_evidence(workspace, evidence_dir, f"buildkit-{label}-bootstrap.json", container_result.stdout)
    write_evidence(
        workspace,
        evidence_dir,
        f"buildkit-{label}-bootstrap.log",
        logs_result.stdout + logs_result.stderr,
    )
    validate_inspection(inspect_result.stdout, container_result.stdout)


def capture(container: str, builder: str, workspace: Path, evidence_dir: Path, label: str) -> None:
    validate_name(container, "BuildKit container")
    validate_name(builder, "Buildx builder")
    commands = (
        (f"buildx-{label}-final.txt", ("docker", "buildx", "inspect", builder)),
        (f"buildkit-{label}-final.json", ("docker", "container", "inspect", container)),
        (f"buildkit-{label}-final.log", ("docker", "container", "logs", container)),
    )
    for filename, command in commands:
        result = run(command, check=False)
        write_evidence(workspace, evidence_dir, filename, result.stdout + result.stderr)


def inventory_object(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for key, value in pairs:
        if key in result:
            raise BoundaryError("Docker resource inventory contains duplicate JSON keys.")
        result[key] = value
    return result


def reject_inventory_constant(_value: str) -> None:
    raise BoundaryError("Docker resource inventory contains a non-JSON constant.")


def inventory_names(payload: str, *, builder: bool) -> set[str]:
    # Docker formatter emits one JSON value and LF per complete record. Empty
    # container inventory is legitimate; Buildx always includes a context builder.
    if not payload:
        if builder:
            raise BoundaryError("Buildx resource inventory unexpectedly contains no builders.")
        return set()
    if not payload.endswith("\n"):
        raise BoundaryError("Docker resource inventory has incomplete record framing.")
    names: set[str] = set()
    for line in payload[:-1].split("\n"):
        try:
            record = json.loads(line, object_pairs_hook=inventory_object,
                                parse_constant=reject_inventory_constant)
        except (ValueError, RecursionError):
            raise BoundaryError("Docker resource inventory is not complete strict JSON.") from None
        if builder:
            if (not isinstance(record, dict) or type(record.get("Current")) is not bool
                    or not isinstance(record.get("Name"), str) or not record["Name"]
                    or any(ord(c) < 32 or ord(c) == 127 or 0xD800 <= ord(c) <= 0xDFFF
                           for c in record["Name"])):
                raise BoundaryError("Buildx resource inventory has an invalid builder record.")
            # The JSON formatter emits builders only, unlike name templates that
            # also emit node names. Err/Nodes affect health, not name membership.
            record_names = [record["Name"]]
        else:
            if not isinstance(record, str):
                raise BoundaryError("Docker resource inventory has an invalid container record.")
            # --no-trunc Names includes primary name and optional parent/link
            # aliases. An alias suffix must never match a primary resource name.
            record_names = record.split(",")
            if (any(INVENTORY_CONTAINER_NAME.fullmatch(name) is None for name in record_names)
                    or sum("/" not in name for name in record_names) != 1):
                raise BoundaryError("Docker resource inventory has ambiguous container names.")
        for name in record_names:
            if name in names:
                raise BoundaryError("Docker resource inventory contains duplicate resource names.")
            names.add(name)
    return names


def resource_exists(command: Sequence[str]) -> bool:
    command = tuple(command)
    if len(command) != 4 or command[:3] not in (
        ("docker", "buildx", "inspect"), ("docker", "container", "inspect")
    ):
        raise BoundaryError("Resource inspection command is outside the reviewed inventory contract.")
    name = validate_name(command[3], "Docker resource")
    builder = command[1] == "buildx"
    result = run(BUILDER_INVENTORY if builder else CONTAINER_INVENTORY, check=False)
    # A failed inspect/list cannot distinguish missing from socket, permission,
    # context or daemon failure. Only a complete successful inventory proves absence.
    if result.returncode != 0:
        raise BoundaryError(f"Docker resource inventory failed (exit code {result.returncode}).")
    return name in inventory_names(result.stdout, builder=builder)


def cleanup(container: str, builder: str) -> None:
    validate_name(container, "BuildKit container")
    validate_name(builder, "Buildx builder")
    # Remote builder metadata and the privileged daemon have independent lifetimes.
    # One operational failure must not strand the other resource or skip its final
    # absence check. Unknown state never authorizes removing that resource.
    failures: list[str] = []
    try:
        if resource_exists(("docker", "buildx", "inspect", builder)):
            run(("docker", "buildx", "rm", builder))
    except (BoundaryError, OSError, subprocess.SubprocessError):
        failures.append("builder cleanup")
    try:
        if resource_exists(("docker", "container", "inspect", container)):
            run(("docker", "container", "rm", "--force", container))
    except (BoundaryError, OSError, subprocess.SubprocessError):
        failures.append("container cleanup")
    try:
        if resource_exists(("docker", "buildx", "inspect", builder)):
            failures.append(f"Remote Buildx builder survived explicit cleanup: {builder}")
    except (BoundaryError, OSError, subprocess.SubprocessError):
        failures.append("builder absence verification")
    try:
        if resource_exists(("docker", "container", "inspect", container)):
            failures.append(f"Explicit BuildKit container survived cleanup: {container}")
    except (BoundaryError, OSError, subprocess.SubprocessError):
        failures.append("container absence verification")
    if failures:
        # Preserve any earlier failure even if a later inventory proves absence.
        # Never include raw daemon/CLI diagnostics, exception arguments or paths.
        raise BoundaryError("Remote BuildKit cleanup failed: " + "; ".join(failures)) from None


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    subparsers = parser.add_subparsers(dest="command", required=True)
    start_parser = subparsers.add_parser("start")
    start_parser.add_argument("--container", required=True)
    start_parser.add_argument("--github-output", required=True, type=Path)
    for command in ("verify", "capture"):
        subparser = subparsers.add_parser(command)
        subparser.add_argument("--container", required=True)
        subparser.add_argument("--builder", required=True)
        subparser.add_argument("--workspace", required=True, type=Path)
        subparser.add_argument("--evidence-dir", required=True, type=Path)
        subparser.add_argument("--label", required=True, choices=("primary", "repro", "verification"))
    cleanup_parser = subparsers.add_parser("cleanup")
    cleanup_parser.add_argument("--container", required=True)
    cleanup_parser.add_argument("--builder", required=True)
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = parse_args(argv)
    try:
        if args.command == "start":
            start(args.container, args.github_output)
        elif args.command == "verify":
            verify(args.container, args.builder, args.workspace, args.evidence_dir, args.label)
        elif args.command == "capture":
            capture(args.container, args.builder, args.workspace, args.evidence_dir, args.label)
        else:
            cleanup(args.container, args.builder)
        return 0
    except (BoundaryError, OSError, subprocess.SubprocessError) as error:
        print(f"Remote BuildKit boundary failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
