#!/usr/bin/env python3
"""Fail closed when reviewed SDK, Dockerfile frontend, or base-image identities can drift."""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Any

EXPECTED_SDK_VERSION = "10.0.400"
EXPECTED_ROLL_FORWARD = "disable"
EXPECTED_ALLOW_PRERELEASE = False
EXPECTED_SETUP_DOTNET = "actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68"
EXPECTED_DOCKERFILE_FRONTEND = "docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e"
EXPECTED_DOCKERFILE_SYNTAX = f"# syntax={EXPECTED_DOCKERFILE_FRONTEND}"
EXPECTED_SDK_IMAGE = (
    "mcr.microsoft.com/dotnet/sdk:10.0.400-noble@"
    "sha256:e1ffd2a92ae84c1291bc1b6887501f8af98e6331e7af6d4c8d37168c5e87a64c"
)
EXPECTED_ASPNET_IMAGE = (
    "mcr.microsoft.com/dotnet/aspnet:10.0.11-noble@"
    "sha256:a4556ed033fa96f984bb7a8d348851cb2d36b1281dd2420070045f664fbb5f94"
)
EXPECTED_DOCKER_CLI_IMAGE = (
    "docker:28.3.3-cli@"
    "sha256:0135662b510037ea581d99c2e5929c5e01185139c0b86986a418bd4da0b98a44"
)
EXPECTED_PYTHON_IMAGE = (
    "python:3.12.11-slim-bookworm@"
    "sha256:519591d6871b7bc437060736b9f7456b8731f1499a57e22e6c285135ae657bf7"
)
EXPECTED_BASE_IMAGE_FROM_LINES = {
    Path("Dockerfile"): (
        f"FROM {EXPECTED_SDK_IMAGE} AS build",
        f"FROM {EXPECTED_DOCKER_CLI_IMAGE} AS docker-cli",
        f"FROM {EXPECTED_ASPNET_IMAGE} AS runtime",
    ),
    Path("Dockerfile.sandbox"): (
        f"FROM {EXPECTED_SDK_IMAGE} AS build",
        f"FROM {EXPECTED_SDK_IMAGE} AS sandbox",
    ),
    Path("Dockerfile.csi-probe"): (
        f"FROM {EXPECTED_SDK_IMAGE} AS build",
        f"FROM {EXPECTED_ASPNET_IMAGE} AS runtime",
    ),
    Path("Dockerfile.azure-key-vault-release-verifier"): (
        f"FROM {EXPECTED_PYTHON_IMAGE} AS verifier",
    ),
}
EXPECTED_OFFLINE_RUN_MARKERS = {
    Path("Dockerfile"): (
        "dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj",
        "chmod 0555 /usr/local/libexec/materialize-operator-tls",
    ),
    Path("Dockerfile.sandbox"): (
        "dotnet publish tools/CodingAgent.CommandCapture/CodingAgent.CommandCapture.csproj",
        "install -d -m 0755 -o 1654 -g 1654 /workspace /home/app",
        "dotnet tool uninstall PowerShell.Linux.x64 --tool-path /usr/share/powershell",
    ),
    Path("Dockerfile.csi-probe"): (
        "dotnet publish tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj",
        "find /app -type d -exec chmod 0555 {} +",
    ),
    Path("Dockerfile.azure-key-vault-release-verifier"): (
        "python3 -I -B -c 'import re,sys; value=sys.argv[1]",
    ),
}
# Keep the pinned SDK while removing its unused PowerShell tool, not individual DLLs.
# The complete offline command chain is reviewed: a token-only check could accept
# comments, short-circuit bypasses, changed paths, or an uninstall in the build stage.
EXPECTED_SANDBOX_TOOL_REMOVAL_RUN = (
    'RUN --network=none test "$(dotnet --version)" = "10.0.400"'
    ' && test -d /usr/share/powershell'
    ' && test ! -L /usr/share/powershell'
    ' && test -d /usr/share/powershell/.store'
    ' && test ! -L /usr/share/powershell/.store'
    ' && test -d /usr/share/powershell/.store/powershell.linux.x64'
    ' && test ! -L /usr/share/powershell/.store/powershell.linux.x64'
    ' && test -d /usr/share/powershell/.store/powershell.linux.x64/7.6.4'
    ' && test ! -L /usr/share/powershell/.store/powershell.linux.x64/7.6.4'
    ' && test -L /usr/bin/pwsh'
    ' && test "$(readlink /usr/bin/pwsh)" = "/usr/share/powershell/pwsh"'
    ' && dotnet tool uninstall PowerShell.Linux.x64 --tool-path /usr/share/powershell'
    ' && test -z "$(find /usr/share/powershell -mindepth 1 ! -type d -print -quit)"'
    ' && unlink /usr/bin/pwsh'
    ' && test ! -L /usr/bin/pwsh'
    ' && test "$(dotnet --version)" = "10.0.400"'
)

FORBIDDEN_IMAGE_ARGUMENTS = (
    "DOTNET_SDK_IMAGE",
    "DOTNET_ASPNET_IMAGE",
    "DOTNET_RUNTIME_IMAGE",
    "DOCKER_CLI_IMAGE",
    "PYTHON_IMAGE",
    "BUILDKIT_SYNTAX",
)
EXPECTED_SETUP_COUNTS = {
    Path(".github/workflows/production-ci.yml"): 2,
    Path(".github/workflows/publish-evaluation-fixture-registry.yml"): 2,
    Path(".github/workflows/release-image.yml"): 2,
}
VALIDATOR_STEP_NAME = "Validate deterministic .NET SDK identity"
VALIDATOR_COMMAND = "python3 tools/ci/validate_dotnet_sdk_identity.py ."
FORBIDDEN_WORKFLOW_TOKENS = (
    "dotnet_roll_forward",
    "dotnet_roll_forward_to_prerelease",
    "dotnet_msbuild_sdk_resolver_sdk_version",
    "dotnet_msbuild_sdk_resolver_sdk_dir",
    "msbuildsdkspath",
)
WINDOWS_PROCESSOR_ARCHITECTURES = frozenset({"AMD64", "ARM64", "X86", "ARM"})
WINDOWS_MACHINE_ENVIRONMENT_KEY = (
    r"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"
)
HOST_PROBE_TIMEOUT_SECONDS = 30


class DuplicateJsonKey(ValueError):
    pass


def _strict_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise DuplicateJsonKey(f"duplicate JSON member: {key}")
        result[key] = value
    return result


def _read_regular_utf8(root: Path, relative: Path) -> str:
    path = root / relative
    if not path.exists() or not path.is_file() or path.is_symlink():
        raise ValueError(f"required regular file is missing or linked: {relative.as_posix()}")
    try:
        raw = path.read_bytes()
        text = raw.decode("utf-8")
    except (OSError, UnicodeDecodeError) as exc:
        raise ValueError(f"cannot read strict UTF-8 file {relative.as_posix()}: {exc}") from exc
    if text.startswith("\ufeff"):
        raise ValueError(f"UTF-8 BOM is forbidden: {relative.as_posix()}")
    return text.replace("\r\n", "\n")


def _validate_global_json(root: Path) -> None:
    text = _read_regular_utf8(root, Path("global.json"))
    try:
        document = json.loads(
            text,
            object_pairs_hook=_strict_object,
            parse_constant=lambda value: (_ for _ in ()).throw(
                ValueError(f"non-finite JSON number: {value}")
            ),
        )
    except (json.JSONDecodeError, DuplicateJsonKey, ValueError) as exc:
        raise ValueError(f"global.json must be strict JSON: {exc}") from exc
    if not isinstance(document, dict) or set(document) != {"sdk"}:
        raise ValueError("global.json must contain exactly one top-level member: sdk")
    sdk = document["sdk"]
    if not isinstance(sdk, dict) or set(sdk) != {
        "version",
        "rollForward",
        "allowPrerelease",
    }:
        raise ValueError(
            "global.json sdk must contain exactly version, rollForward, and allowPrerelease"
        )
    expected = {
        "version": EXPECTED_SDK_VERSION,
        "rollForward": EXPECTED_ROLL_FORWARD,
        "allowPrerelease": EXPECTED_ALLOW_PRERELEASE,
    }
    if sdk != expected:
        raise ValueError(f"global.json SDK identity must be exactly {expected!r}")


def _active_dockerfile_lines(text: str) -> list[str]:
    return [
        line.strip()
        for line in text.splitlines()
        if line.strip() and not line.lstrip().startswith("#")
    ]


def _dockerfile_instructions(text: str, relative: Path) -> list[str]:
    instructions: list[str] = []
    continuation: list[str] = []
    for raw_line in text.splitlines():
        line = raw_line.strip()
        if not continuation and (not line or line.startswith("#")):
            continue
        if not line:
            continue
        continued = line.endswith("\\")
        if continued:
            line = line[:-1].rstrip()
        continuation.append(line)
        if not continued:
            instructions.append(" ".join(continuation))
            continuation.clear()
    if continuation:
        raise ValueError(f"{relative.as_posix()} ends with an unterminated Dockerfile continuation")
    return instructions


def _validate_run_network_contract(relative: Path, text: str) -> int:
    instructions = _dockerfile_instructions(text, relative)
    run_instructions = [
        instruction for instruction in instructions if re.match(r"(?i)^RUN(?:\s|$)", instruction)
    ]
    for instruction in run_instructions:
        network_modes = re.findall(r"(?<!\S)--network=([^\s\\]+)", instruction)
        if len(network_modes) > 1:
            raise ValueError(
                f"{relative.as_posix()} RUN instruction must not contain duplicate network modes: "
                f"{instruction!r}"
            )
        if network_modes and network_modes != ["none"]:
            raise ValueError(
                f"{relative.as_posix()} RUN instruction uses a forbidden network mode "
                f"{network_modes!r}: {instruction!r}"
            )
        if "dotnet restore " in instruction:
            if network_modes:
                raise ValueError(
                    f"{relative.as_posix()} locked restore must retain default network access for "
                    f"package retrieval, signature/revocation checks, and audit: {instruction!r}"
                )
            if "dotnet publish " in instruction:
                raise ValueError(
                    f"{relative.as_posix()} restore and publish must remain separate network boundaries"
                )
        if "dotnet publish " in instruction:
            if not instruction.startswith("RUN --network=none "):
                raise ValueError(
                    f"{relative.as_posix()} post-restore publish must start with RUN --network=none: "
                    f"{instruction!r}"
                )
            publish_commands = [
                command
                for command in re.split(r"\s*&&\s*", instruction)
                if re.search(r"\bdotnet\s+publish\b", command)
            ]
            missing_no_restore = [
                command for command in publish_commands if not re.search(r"(?<!\S)--no-restore(?:\s|$)", command)
            ]
            if missing_no_restore:
                raise ValueError(
                    f"{relative.as_posix()} every offline publish must retain --no-restore: "
                    f"{missing_no_restore!r}"
                )

    isolated = 0
    for marker in EXPECTED_OFFLINE_RUN_MARKERS[relative]:
        matches = [instruction for instruction in run_instructions if marker in instruction]
        if len(matches) != 1 or not matches[0].startswith("RUN --network=none "):
            raise ValueError(
                f"{relative.as_posix()} reviewed local-only RUN must be uniquely isolated with "
                f"RUN --network=none for marker {marker!r}; got {matches!r}"
            )
        modes = re.findall(r"(?<!\S)--network=([^\s\\]+)", matches[0])
        if modes != ["none"]:
            raise ValueError(
                f"{relative.as_posix()} reviewed local-only RUN must contain exactly one "
                f"--network=none option: {matches[0]!r}"
            )
        isolated += 1
    return isolated


def _validate_dotnet_only_sandbox(relative: Path, text: str) -> None:
    instructions = _dockerfile_instructions(text, relative)
    if instructions.count(EXPECTED_SANDBOX_TOOL_REMOVAL_RUN) != 1:
        raise ValueError("Dockerfile.sandbox must retain the exact offline PowerShell removal contract")
    removal = instructions.index(EXPECTED_SANDBOX_TOOL_REMOVAL_RUN)
    preceding = instructions[:removal]
    stages = [line for line in preceding if line.startswith("FROM ")]
    users = [line for line in preceding if line.startswith("USER ")]
    if stages[-1:] != [f"FROM {EXPECTED_SDK_IMAGE} AS sandbox"] or users[-1:] != ["USER 0"]:
        raise ValueError("PowerShell removal must run as root in the final sandbox stage")
    if any(re.match(r"(?i)^SHELL(?:\s|$)", line) for line in instructions):
        raise ValueError("PowerShell removal requires the reviewed default shell semantics")
    allowed_tail = {"LABEL", "ENV", "WORKDIR", "USER", "CMD"}
    if any(line.split()[0] not in allowed_tail for line in instructions[removal + 1:]):
        raise ValueError("No filesystem mutation or stage may follow final sandbox PowerShell removal")


def _validate_dockerfiles(root: Path) -> tuple[int, int]:
    base_image_count = 0
    isolated_run_count = 0
    forbidden_arg = re.compile(
        r"(?i)^ARG\s+(?:" + "|".join(map(re.escape, FORBIDDEN_IMAGE_ARGUMENTS)) + r")(?:=|\s|$)"
    )
    for relative, expected_from_lines in EXPECTED_BASE_IMAGE_FROM_LINES.items():
        text = _read_regular_utf8(root, relative)
        lines = text.splitlines()
        syntax_lines = [
            line
            for line in lines
            if re.match(r"(?i)^#\s*syntax\s*=", line.strip())
        ]
        if not lines or lines[0] != EXPECTED_DOCKERFILE_SYNTAX or syntax_lines != [
            EXPECTED_DOCKERFILE_SYNTAX
        ]:
            raise ValueError(
                f"{relative.as_posix()} Dockerfile frontend must be the sole first-line parser "
                f"directive {EXPECTED_DOCKERFILE_SYNTAX!r}; got {syntax_lines!r}"
            )
        isolated_run_count += _validate_run_network_contract(relative, text)
        if relative == Path("Dockerfile.sandbox"):
            _validate_dotnet_only_sandbox(relative, text)
        active = _active_dockerfile_lines(text)
        image_arguments = [line for line in active if forbidden_arg.match(line)]
        if image_arguments:
            raise ValueError(
                f"{relative.as_posix()} must not expose Docker build identity through ARG: {image_arguments!r}"
            )
        from_lines = [line for line in active if re.match(r"(?i)^FROM(?:\s|$)", line)]
        variable_sources = [line for line in from_lines if "$" in line]
        if variable_sources:
            raise ValueError(
                f"{relative.as_posix()} FROM sources must be literal and non-overridable: {variable_sources!r}"
            )
        if from_lines != list(expected_from_lines):
            raise ValueError(
                f"{relative.as_posix()} base-image inventory must be exactly {list(expected_from_lines)!r}; "
                f"got {from_lines!r}"
            )
        for line in from_lines:
            if not re.fullmatch(r"FROM\s+\S+@sha256:[0-9a-f]{64}\s+AS\s+[a-z][a-z0-9-]*", line):
                raise ValueError(
                    f"{relative.as_posix()} contains a non-canonical digest-pinned FROM instruction: {line!r}"
                )
        base_image_count += len(from_lines)
    return base_image_count, isolated_run_count


def _step_blocks(text: str) -> list[str]:
    starts = [match.start() for match in re.finditer(r"(?m)^      - (?:name|uses):", text)]
    return [
        text[start : starts[index + 1] if index + 1 < len(starts) else len(text)]
        for index, start in enumerate(starts)
    ]


def _is_validator_step(step: str) -> bool:
    active = [
        line.rstrip()
        for line in step.splitlines()
        if line.strip() and not line.lstrip().startswith("#")
    ]
    return (
        f"      - name: {VALIDATOR_STEP_NAME}" in active
        and f"        run: {VALIDATOR_COMMAND}" in active
        and len(active) == 2
    )


def _validate_setup_step(relative: Path, step: str) -> None:
    active = [
        line.rstrip()
        for line in step.splitlines()
        if line.strip() and not line.lstrip().startswith("#")
    ]
    uses = [line.strip() for line in active if line.strip().startswith("uses:")]
    if uses != [f"uses: {EXPECTED_SETUP_DOTNET}"]:
        raise ValueError(f"{relative.as_posix()} must pin setup-dotnet to the reviewed commit")
    if "        with:" not in active:
        raise ValueError(f"{relative.as_posix()} setup-dotnet step is missing with")
    inputs = [line.strip() for line in active if line.startswith("          ") and ":" in line]
    if inputs != ["global-json-file: global.json"]:
        raise ValueError(
            f"{relative.as_posix()} setup-dotnet inputs must contain only global-json-file: global.json"
        )


def _workflow_overrides_base_image(text: str) -> str | None:
    for name in FORBIDDEN_IMAGE_ARGUMENTS:
        patterns = (
            rf"(?im)--build-arg(?:=|\s+){re.escape(name)}(?:=|\s|$)",
            rf"(?im)^\s*{re.escape(name)}\s*=",
        )
        if any(re.search(pattern, text) for pattern in patterns):
            return name
    return None


def _validate_workflows(root: Path) -> int:
    workflow_root = root / ".github" / "workflows"
    if not workflow_root.is_dir() or workflow_root.is_symlink():
        raise ValueError(".github/workflows must be a physical directory")
    actual_counts: dict[Path, int] = {}
    total = 0
    for path in sorted((*workflow_root.glob("*.yml"), *workflow_root.glob("*.yaml"))):
        relative = path.relative_to(root)
        text = _read_regular_utf8(root, relative)
        lowered = text.lower()
        for token in FORBIDDEN_WORKFLOW_TOKENS:
            if token in lowered:
                raise ValueError(
                    f"{relative.as_posix()} contains forbidden SDK resolver override: {token}"
                )
        image_override = _workflow_overrides_base_image(text)
        if image_override is not None:
            raise ValueError(
                f"{relative.as_posix()} overrides reviewed Docker build identity: {image_override}"
            )
        blocks = _step_blocks(text)
        validator_indexes = [
            index for index, block in enumerate(blocks) if _is_validator_step(block)
        ]
        setup_indexes = [
            index for index, block in enumerate(blocks) if "actions/setup-dotnet@" in block
        ]
        if len(validator_indexes) != len(setup_indexes):
            raise ValueError(
                f"{relative.as_posix()} must contain exactly one SDK identity validator per setup-dotnet step"
            )
        if setup_indexes:
            actual_counts[relative] = len(setup_indexes)
        for index in setup_indexes:
            if index == 0 or not _is_validator_step(blocks[index - 1]):
                raise ValueError(
                    f"{relative.as_posix()} must run the exact SDK identity validator immediately before setup-dotnet"
                )
            _validate_setup_step(relative, blocks[index])
            total += 1
    if actual_counts != EXPECTED_SETUP_COUNTS:
        raise ValueError(
            f"setup-dotnet workflow inventory drifted: expected {EXPECTED_SETUP_COUNTS!r}, got {actual_counts!r}"
        )
    return total


def validate(repository_root: Path) -> dict[str, int | str]:
    root = repository_root.resolve(strict=True)
    if not root.is_dir() or root.is_symlink():
        raise ValueError("repository root must be a physical directory")
    _validate_global_json(root)
    base_images, isolated_runs = _validate_dockerfiles(root)
    setup_steps = _validate_workflows(root)
    return {
        "sdkVersion": EXPECTED_SDK_VERSION,
        "dockerfiles": len(EXPECTED_BASE_IMAGE_FROM_LINES),
        "dockerfileFrontends": len(EXPECTED_BASE_IMAGE_FROM_LINES),
        "baseImages": base_images,
        "offlineBuildRuns": isolated_runs,
        "setupDotnetSteps": setup_steps,
    }


def _normalize_windows_processor_architecture(value: str | None, source: str) -> str:
    if value is None:
        raise ValueError(f"{source} PROCESSOR_ARCHITECTURE is unavailable")
    normalized = value.strip().upper()
    if normalized not in WINDOWS_PROCESSOR_ARCHITECTURES:
        raise ValueError(f"{source} PROCESSOR_ARCHITECTURE is unsupported")
    return normalized


def _prepare_windows_dotnet_environment(
    environment: dict[str, str],
    machine_architecture: str | None,
) -> tuple[dict[str, str], str, str]:
    matches = [
        (name, value)
        for name, value in environment.items()
        if name.casefold() == "processor_architecture"
    ]
    if len(matches) > 1:
        normalized_values = {
            _normalize_windows_processor_architecture(value, "process")
            for _, value in matches
        }
        if len(normalized_values) != 1:
            raise ValueError("process PROCESSOR_ARCHITECTURE aliases conflict")

    if matches:
        architecture = _normalize_windows_processor_architecture(matches[0][1], "process")
        source = "process"
    else:
        architecture = _normalize_windows_processor_architecture(machine_architecture, "machine")
        source = "machine"

    child_environment = {
        name: value
        for name, value in environment.items()
        if name.casefold() != "processor_architecture"
    }
    child_environment["PROCESSOR_ARCHITECTURE"] = architecture
    return child_environment, source, architecture


def _read_windows_machine_processor_architecture() -> str:
    if os.name != "nt":
        raise ValueError("the Windows dotnet host probe is only available on Windows")
    try:
        import winreg

        access = winreg.KEY_READ
        if hasattr(winreg, "KEY_WOW64_64KEY"):
            access |= winreg.KEY_WOW64_64KEY
        with winreg.OpenKey(
            winreg.HKEY_LOCAL_MACHINE,
            WINDOWS_MACHINE_ENVIRONMENT_KEY,
            0,
            access,
        ) as key:
            value, value_type = winreg.QueryValueEx(key, "PROCESSOR_ARCHITECTURE")
        if value_type not in (winreg.REG_SZ, winreg.REG_EXPAND_SZ) or not isinstance(value, str):
            raise ValueError("machine PROCESSOR_ARCHITECTURE has an invalid registry type")
        return value
    except ValueError:
        raise
    except OSError as exc:
        raise ValueError("machine PROCESSOR_ARCHITECTURE could not be read") from exc


def _run_dotnet_probe(
    executable: Path,
    arguments: list[str],
    repository_root: Path,
    environment: dict[str, str],
) -> subprocess.CompletedProcess[str]:
    try:
        return subprocess.run(
            [str(executable), *arguments],
            cwd=repository_root,
            env=environment,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=HOST_PROBE_TIMEOUT_SECONDS,
            check=False,
        )
    except (OSError, subprocess.SubprocessError) as exc:
        raise ValueError("dotnet host probe could not complete") from exc


def probe_windows_host_dotnet(
    repository_root: Path,
    *,
    environment: dict[str, str] | None = None,
    machine_architecture: str | None = None,
    dotnet_executable: Path | None = None,
) -> dict[str, str]:
    if os.name != "nt":
        raise ValueError("the Windows dotnet host probe is only available on Windows")
    root = repository_root.resolve(strict=True)
    if not root.is_dir() or root.is_symlink():
        raise ValueError("repository root must be a physical directory")

    current_environment = dict(os.environ if environment is None else environment)
    has_process_architecture = any(
        name.casefold() == "processor_architecture" for name in current_environment
    )
    machine_value = machine_architecture
    if not has_process_architecture and machine_value is None:
        machine_value = _read_windows_machine_processor_architecture()
    child_environment, source, architecture = _prepare_windows_dotnet_environment(
        current_environment,
        machine_value,
    )

    if dotnet_executable is None:
        located = shutil.which("dotnet", path=child_environment.get("PATH"))
        if located is None:
            raise ValueError("dotnet host is unavailable on PATH")
        dotnet_executable = Path(located)
    try:
        executable = dotnet_executable.resolve(strict=True)
    except OSError as exc:
        raise ValueError("dotnet host could not be resolved") from exc
    if not executable.is_file() or executable.is_symlink():
        raise ValueError("dotnet host must resolve to a physical file")

    version = _run_dotnet_probe(executable, ["--version"], root, child_environment)
    if version.returncode != 0 or version.stderr or version.stdout.strip() != EXPECTED_SDK_VERSION:
        raise ValueError("dotnet host did not select the repository-pinned SDK")
    information = _run_dotnet_probe(executable, ["--info"], root, child_environment)
    if information.returncode != 0 or information.stderr:
        raise ValueError("dotnet --info failed under the effective Windows child environment")
    return {
        "sdkVersion": EXPECTED_SDK_VERSION,
        "processorArchitecture": architecture,
        "processorArchitectureSource": source,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    parser.add_argument(
        "--probe-windows-host",
        action="store_true",
        help=(
            "run bounded dotnet --version/--info probes in a child environment; when the "
            "process variable is absent, recover only PROCESSOR_ARCHITECTURE from HKLM"
        ),
    )
    args = parser.parse_args(argv)
    try:
        result = validate(Path(args.repository_root))
        host_probe = (
            probe_windows_host_dotnet(Path(args.repository_root))
            if args.probe_windows_host
            else None
        )
    except (OSError, ValueError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    print(
        "Validated deterministic .NET SDK, Dockerfile frontend, and literal production "
        "base-image identities: "
        f"version={result['sdkVersion']}, dockerfiles={result['dockerfiles']}, "
        f"frontend directives={result['dockerfileFrontends']}, "
        f"base images={result['baseImages']}, offline build RUNs={result['offlineBuildRuns']}, "
        f"setup-dotnet steps={result['setupDotnetSteps']}."
    )
    if host_probe is not None:
        print(
            "Validated bounded Windows dotnet host execution: "
            f"version={host_probe['sdkVersion']}, "
            f"processor architecture={host_probe['processorArchitecture']}, "
            f"source={host_probe['processorArchitectureSource']}."
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
