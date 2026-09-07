#!/usr/bin/env python3
"""Record and fail on Docker resources leaked by the isolated acceptance gate."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
import sys
from pathlib import Path

INSTANCE_RESOURCE_TOKEN_LENGTH = 24
MAX_ACCEPTANCE_EVIDENCE_BYTES = 1024 * 1024
ACCEPTANCE_EVIDENCE_SCHEMA = "coding-agent-docker-acceptance-evidence/v4"


def run(docker: str, *arguments: str, check: bool = True) -> subprocess.CompletedProcess[str]:
    result = subprocess.run(
        [docker, *arguments],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        timeout=60,
        check=False,
    )
    if check and result.returncode != 0:
        raise RuntimeError(
            f"{' '.join([docker, *arguments])} failed with exit {result.returncode}: "
            f"{result.stderr.strip() or result.stdout.strip()}"
        )
    return result


def safe_lines(value: str) -> list[str]:
    return [line.strip() for line in value.splitlines() if line.strip()]


def reject_duplicate_pairs(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Docker acceptance evidence contains duplicate property {key!r}.")
        result[key] = value
    return result


def read_acceptance_evidence(path: Path) -> object:
    if not path.is_file() or path.is_symlink():
        raise ValueError("Docker acceptance evidence is missing or not a regular file.")
    size = path.stat().st_size
    if size <= 0 or size > MAX_ACCEPTANCE_EVIDENCE_BYTES:
        raise ValueError("Docker acceptance evidence byte length is invalid.")
    raw = path.read_bytes()
    if len(raw) != size:
        raise ValueError("Docker acceptance evidence changed while being read.")
    if raw.startswith(b"\xef\xbb\xbf") or b"\x00" in raw:
        raise ValueError("Docker acceptance evidence contains forbidden BOM or NUL bytes.")
    return json.loads(raw.decode("utf-8", errors="strict"), object_pairs_hook=reject_duplicate_pairs)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--artifact-dir", required=True, type=Path)
    parser.add_argument("--instance-id", required=True)
    parser.add_argument("--acceptance-evidence", required=True, type=Path)
    parser.add_argument("--docker", default="docker")
    args = parser.parse_args()
    args.artifact_dir.mkdir(parents=True, exist_ok=True)

    if not re.fullmatch(r"[a-z0-9](?:[a-z0-9._-]{0,61}[a-z0-9])?", args.instance_id):
        print(
            "Docker acceptance leak audit requires a stable lower-case --instance-id of at most 63 characters.",
            file=sys.stderr,
        )
        return 2

    resource_token = hashlib.sha256(args.instance_id.encode("utf-8")).hexdigest()[
        :INSTANCE_RESOURCE_TOKEN_LENGTH
    ]
    try:
        evidence = read_acceptance_evidence(args.acceptance_evidence)
    except (OSError, UnicodeDecodeError, json.JSONDecodeError, ValueError) as error:
        print(f"Docker acceptance ownership evidence is unavailable or invalid: {error}", file=sys.stderr)
        return 2
    if (
        not isinstance(evidence, dict)
        or evidence.get("schema") != ACCEPTANCE_EVIDENCE_SCHEMA
        or evidence.get("instanceId") != args.instance_id
        or evidence.get("resourceToken") != resource_token
        or not isinstance(evidence.get("validationPassed"), bool)
    ):
        print(
            "Docker acceptance ownership evidence does not match --instance-id/resource token.",
            file=sys.stderr,
        )
        return 2

    container_name_prefix = f"codingagent-op-{resource_token}-"
    cache_volume_prefix = f"codingagent-cache-{resource_token}-"
    result_volume_prefix = f"codingagent-result-{resource_token}-"
    summary: dict[str, object] = {
        "schema": "coding-agent-docker-acceptance-leak-audit/v4",
        "instanceId": args.instance_id,
        "resourceToken": resource_token,
        "acceptanceEvidence": str(args.acceptance_evidence),
        "containers": [],
        "cacheVolumes": [],
        "resultVolumes": [],
        "volumes": [],
        "cleanup": [],
    }
    try:
        containers = safe_lines(
            run(
                args.docker,
                "ps",
                "--all",
                "--quiet",
                "--no-trunc",
                "--filter",
                "label=codingagent.managed=true",
                "--filter",
                f"label=codingagent.instance={args.instance_id}",
                "--filter",
                f"name={container_name_prefix}",
            ).stdout
        )
        all_volumes = safe_lines(run(args.docker, "volume", "ls", "--quiet").stdout)
        cache_volumes = [name for name in all_volumes if name.startswith(cache_volume_prefix)]
        result_volumes = [name for name in all_volumes if name.startswith(result_volume_prefix)]
        volumes = [*cache_volumes, *result_volumes]
        summary["containers"] = containers
        summary["cacheVolumes"] = cache_volumes
        summary["resultVolumes"] = result_volumes
        summary["volumes"] = volumes

        for container_id in containers:
            inspect = run(args.docker, "inspect", container_id, check=False)
            logs = run(args.docker, "logs", container_id, check=False)
            (args.artifact_dir / f"leaked-container-{container_id[:12]}-inspect.json").write_text(
                inspect.stdout or inspect.stderr,
                encoding="utf-8",
            )
            (args.artifact_dir / f"leaked-container-{container_id[:12]}-stdout.log").write_text(
                logs.stdout,
                encoding="utf-8",
            )
            (args.artifact_dir / f"leaked-container-{container_id[:12]}-stderr.log").write_text(
                logs.stderr,
                encoding="utf-8",
            )

        for container_id in containers:
            result = run(args.docker, "rm", "--force", container_id, check=False)
            summary["cleanup"].append(
                {
                    "kind": "container",
                    "identity": container_id,
                    "exitCode": result.returncode,
                    "stderr": result.stderr.strip()[:2000],
                }
            )
        for volume in volumes:
            result = run(args.docker, "volume", "rm", "--force", volume, check=False)
            summary["cleanup"].append(
                {
                    "kind": "volume",
                    "identity": volume,
                    "exitCode": result.returncode,
                    "stderr": result.stderr.strip()[:2000],
                }
            )
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        summary["auditError"] = str(error)
        (args.artifact_dir / "leak-audit.json").write_text(
            json.dumps(summary, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
        )
        print(f"Docker acceptance leak audit failed closed: {error}", file=sys.stderr)
        return 1

    (args.artifact_dir / "leak-audit.json").write_text(
        json.dumps(summary, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
    )
    if containers or cache_volumes or result_volumes:
        print(
            "Docker acceptance leaked managed resources; evidence was recorded and best-effort cleanup ran: "
            f"containers={len(containers)}, cacheVolumes={len(cache_volumes)}, "
            f"resultVolumes={len(result_volumes)}",
            file=sys.stderr,
        )
        return 1

    print(
        "Docker acceptance leak audit passed: no managed containers, cache volumes, or result volumes remain "
        f"for instance {args.instance_id}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
