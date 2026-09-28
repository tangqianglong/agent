#!/usr/bin/env python3
"""Read-only, bounded snapshot of this checkout's artifacts/current build budget.

Exit 0 permits the next observation/step; any other exit requires the build owner
not to start, or to stop its own workload. No creation, deletion or process control
is performed here. This is logical-size sampling, NOT an atomic snapshot, filesystem
quota, allocated-block measurement or isolation boundary against hostile writers.
The deadline is cooperative and cannot interrupt a blocked filesystem syscall.
"""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import stat
import time

MIB = 1_048_576
# User-requested 10 GB output-policy ceiling (2026-09-28), in decimal bytes,
# not 10 GiB. Assign the expansion only to build capacity; retain the 512 MiB
# stop reserve, every non-build cap and all scan-safety bounds. No disk resize.
TOTAL_BUDGET_BYTES = 10_000_000_000
STOP_AT_BYTES = TOTAL_BUDGET_BYTES - 512 * MIB
ROLE_LIMITS = {"build": TOTAL_BUDGET_BYTES - 640 * MIB,
               "tmp": 256 * MIB, "home": 64 * MIB,
               "nuget-http": 128 * MIB, "evidence": 192 * MIB}
ROOT_DIRECTORY_ROLES = {
    "build": "build",
    "tmp": "tmp",
    "runtime": "tmp",
    "home": "home",
    "nuget-http": "nuget-http",
    "evidence": "evidence",
    "test-results": "evidence",
}
MAX_ENTRIES = 50_000
MAX_DEPTH = 64
MAX_SCAN_SECONDS = 5.0


class _Unavailable(Exception):
    pass


def _kind(info) -> str:
    attributes = info.st_file_attributes if os.name == "nt" else getattr(info, "st_file_attributes", 0)
    if (type(info.st_mode) is not int or info.st_mode < 0
            or type(attributes) is not int or attributes < 0
            or attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or stat.S_ISLNK(info.st_mode)):
        raise _Unavailable("unsafe-entry")
    if stat.S_ISDIR(info.st_mode):
        return "directory"
    if stat.S_ISREG(info.st_mode):
        return "file"
    raise _Unavailable("unsafe-entry")


def _add_reclaim_diagnostics(report: dict) -> None:
    """Report the minimum logical bytes that must be removed before admission.

    Role excesses are disjoint, so they add. Total-threshold cleanup can overlap
    that role cleanup, so the actionable lower bound is the larger requirement.
    These diagnostics are emitted only after a complete bounded measurement.
    """
    role_required = 0
    for role, limit in ROLE_LIMITS.items():
        observed = report["roles"][role]["observedBytes"]
        required = max(0, observed - limit + 1)
        report["roles"][role]["requiredReclaimBytes"] = required
        role_required += required
    total_required = max(0, report["observedBytes"] - STOP_AT_BYTES + 1)
    report["requiredReclaimBytes"] = max(total_required, role_required)


def inspect_budget(root: Path) -> dict:
    report = {
        "schemaVersion": 1, "status": "unavailable", "reason": "observation-unavailable",
        "measurementComplete": False, "observedBytes": 0, "filesObserved": 0,
        "entriesObserved": 0, "totalBudgetBytes": TOTAL_BUDGET_BYTES,
        "stopAtBytes": STOP_AT_BYTES,
        "roles": {name: {"limitBytes": limit, "observedBytes": 0}
                  for name, limit in ROLE_LIMITS.items()},
    }
    started = time.monotonic()

    def check_scan_limit(depth: int) -> None:
        if (report["entriesObserved"] > MAX_ENTRIES or depth > MAX_DEPTH
                or time.monotonic() - started >= MAX_SCAN_SECONDS):
            raise _Unavailable("scan-limit")

    try:
        if not root.is_absolute() or ".." in root.parts:
            raise _Unavailable("invalid-root")
        # Do not resolve links; reject them. Inspect only ancestor metadata, never
        # enumerate ancestors or other roots. Repeat directory checks before open.
        for ancestor in (*reversed(root.parents), root):
            if _kind(ancestor.lstat()) != "directory":
                raise _Unavailable("invalid-root")
        pending = [(root, None, 0)]
        seen_root_entries: set[str] = set()
        while pending:
            directory, role, depth = pending.pop()
            check_scan_limit(depth)
            if _kind(directory.lstat()) != "directory":
                raise _Unavailable("unsafe-entry")
            with os.scandir(directory) as entries:
                for entry in entries:
                    report["entriesObserved"] += 1
                    check_scan_limit(depth)
                    info = entry.stat(follow_symlinks=False)
                    kind = _kind(info)
                    child_role = role
                    if role is None:
                        if kind == "file":
                            # Canonical deployment receipts and diagnostics are
                            # intentionally stored as regular files at this root.
                            # Count them against the bounded evidence role rather
                            # than silently excluding or rejecting valid evidence.
                            child_role = "evidence"
                        elif (kind == "directory"
                              and entry.name in ROOT_DIRECTORY_ROLES
                              and entry.name not in seen_root_entries):
                            child_role = ROOT_DIRECTORY_ROLES[entry.name]
                            seen_root_entries.add(entry.name)
                        else:
                            raise _Unavailable("unexpected-root-entry")
                    if kind == "directory":
                        pending.append((directory / entry.name, child_role, depth + 1))
                        continue
                    if type(info.st_size) is not int or info.st_size < 0:
                        raise _Unavailable("invalid-file-size")
                    report["observedBytes"] += info.st_size
                    report["filesObserved"] += 1
                    report["roles"][child_role]["observedBytes"] += info.st_size
        # A breached threshold still denies the next workload, but a safe scan that
        # remains inside its fixed bounds must finish so operators receive complete
        # cleanup diagnostics rather than an arbitrary traversal-order lower bound.
        check_scan_limit(0)
        report["measurementComplete"] = True
        _add_reclaim_diagnostics(report)
        if report["observedBytes"] >= STOP_AT_BYTES:
            report.update(status="stop", reason="total-stop-threshold")
        elif any(
            report["roles"][role]["observedBytes"] >= limit
            for role, limit in ROLE_LIMITS.items()
        ):
            report.update(status="stop", reason="role-limit")
        else:
            report.update(status="continue", reason="within-budget")
    except _Unavailable as error:
        report["reason"] = str(error)
    except (OSError, ValueError, TypeError, AttributeError, OverflowError) as error:
        # Classification is diagnostic only: never retry, skip an entry, or turn
        # partial observations into a complete measurement. Use fixed labels,
        # not exception text, class names, errno payloads, or filesystem paths.
        if isinstance(error, FileNotFoundError):
            report["observationError"] = "missing-entry"
        elif isinstance(error, PermissionError):
            report["observationError"] = "access-denied"
        elif isinstance(error, OSError):
            report["observationError"] = "io-error"
        else:
            report["observationError"] = "invalid-metadata"
    return report


class _Parser(argparse.ArgumentParser):
    def error(self, message: str) -> None:
        self.exit(2, "Local build budget arguments invalid. No configurable root or limits.\n")


def main(argv: list[str] | None = None) -> int:
    parser = _Parser(description=__doc__, allow_abbrev=False)
    parser.parse_args(argv)
    root = Path(__file__).absolute().parents[2] / "artifacts" / "current"
    report = inspect_budget(root)
    print(json.dumps(report, sort_keys=True, separators=(",", ":")))
    return 0 if report["status"] == "continue" else 1


if __name__ == "__main__":
    raise SystemExit(main())
