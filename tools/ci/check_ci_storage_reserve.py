#!/usr/bin/env python3
"""Read-only Linux CI reserve admission; not a workload budget or ENOSPC recovery.

Check caller-available blocks/inodes, not root-reserved free capacity, and reject
read-only mounts. These fixed floors are an early rejection policy, not a claim
that the remaining job fits or that permissions and quotas allow future writes.
Only role labels and numeric counters are emitted, never paths or OS exceptions.
"""

from __future__ import annotations

import argparse
import datetime
import json
import os
from pathlib import Path

MIN_AVAILABLE_BYTES = 1_073_741_824
MIN_AVAILABLE_INODES = 10_000
VOLUME_ROLES = ("workspace", "runner-temp", "docker-root")
PHASES = ("before-restore", "before-mandatory-sql", "after-mandatory-sql", "before-image-build")
STAT_FIELDS = ("f_frsize", "f_blocks", "f_bfree", "f_bavail", "f_files", "f_ffree", "f_favail", "f_flag")


def _inspect_volume(role: str, raw_path: str) -> dict:
    unavailable = {"label": role, "status": "unavailable"}
    try:
        path = Path(raw_path)
        if not raw_path or not path.is_absolute() or not path.is_dir():
            return unavailable
        stats = os.statvfs(path)
        values = {field: getattr(stats, field) for field in STAT_FIELDS}
        if any(type(value) is not int or value < 0 for value in values.values()):
            return unavailable
        if (values["f_frsize"] == 0 or values["f_blocks"] == 0 or values["f_files"] == 0
                or not values["f_bavail"] <= values["f_bfree"] <= values["f_blocks"]
                or not values["f_favail"] <= values["f_ffree"] <= values["f_files"]):
            return unavailable
        # Available capacity does not imply a writable mount. Use the runtime's
        # flag rather than a guessed bit; unknown mount mode must not pass.
        readonly_flag = os.ST_RDONLY
        if (type(readonly_flag) is not int or readonly_flag <= 0
                or readonly_flag & (readonly_flag - 1)):
            return unavailable
        if values["f_flag"] & readonly_flag:
            return unavailable
        available_bytes = values["f_bavail"] * values["f_frsize"]
        available_inodes = values["f_favail"]
        sufficient = (available_bytes >= MIN_AVAILABLE_BYTES
                      and available_inodes >= MIN_AVAILABLE_INODES)
        return {
            "label": role,
            "status": "passed" if sufficient else "insufficient",
            "capacityBytes": values["f_blocks"] * values["f_frsize"],
            "availableBytes": available_bytes,
            "capacityInodes": values["f_files"],
            "availableInodes": available_inodes,
        }
    except (OSError, ValueError, TypeError, AttributeError, OverflowError):
        # Includes unsupported statvfs platforms. Never assume unknown means safe.
        return unavailable


def inspect_storage(paths: dict[str, str]) -> list[dict]:
    if set(paths) != set(VOLUME_ROLES):
        raise ValueError("CI storage volume roles must match the three required roles.")
    # Do not merge roles even when they currently share a filesystem: each supplied
    # directory must remain available and future mount changes must stay visible.
    return [_inspect_volume(role, paths[role]) for role in VOLUME_ROLES]


class _SanitizedParser(argparse.ArgumentParser):
    def error(self, message: str) -> None:
        self.exit(2, "CI storage reserve arguments invalid.\n")


def main(argv: list[str] | None = None) -> int:
    parser = _SanitizedParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--phase", choices=PHASES, required=True)
    for role in VOLUME_ROLES:
        parser.add_argument("--" + role, required=True)
    args = parser.parse_args(argv)
    volumes = inspect_storage({role: getattr(args, role.replace("-", "_")) for role in VOLUME_ROLES})
    report = {
        "schemaVersion": 1,
        "observedUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "phase": args.phase,
        "minimumAvailableBytes": MIN_AVAILABLE_BYTES,
        "minimumAvailableInodes": MIN_AVAILABLE_INODES,
        "volumes": volumes,
    }
    print(json.dumps(report, sort_keys=True, separators=(",", ":")))
    return 0 if all(volume["status"] == "passed" for volume in volumes) else 1


if __name__ == "__main__":
    raise SystemExit(main())
