#!/usr/bin/env python3
"""Read-only ExecStartPre check for the sandboxd *user* service.

This proves only a bounded, current cgroup/identity prerequisite. It neither starts
Docker nor proves container enforcement, mount isolation, TLS or task acceptance.
Account-level limits deliberately cover sibling container scopes as well as the
Docker service; limits on docker.service alone do not provide that boundary.
"""
from __future__ import annotations

import json
import os
from pathlib import Path
import re
import stat
import sys

CONTROLLERS = frozenset({"cpu", "memory", "pids"})
MAX_MEMORY = 2 * 1024 * 1024 * 1024
MAX_TASKS = 512
UNIT = "coding-agent-sandbox.service"


class AdmissionError(ValueError):
    pass


def require(condition: bool, reason: str) -> None:
    if not condition:
        raise AdmissionError(reason)


def unified_path(text: str, uid: int) -> str:
    lines = text.strip().splitlines()
    require(len(lines) == 1 and lines[0].startswith("0::/"), "unified-cgroup-required")
    path = lines[0][3:]
    require(re.fullmatch(r"/[A-Za-z0-9_.@/-]+", path) is not None, "invalid-cgroup-path")
    require(all(p not in ("", ".", "..") for p in path.split("/")[1:]), "invalid-cgroup-path")
    prefix = f"/user.slice/user-{uid}.slice/user@{uid}.service/"
    require(path.startswith(prefix) and path.endswith("/" + UNIT), "dedicated-user-service-required")
    return path


def positive_integer(value: str, reason: str) -> int:
    require(isinstance(value, str) and re.fullmatch(r"[1-9][0-9]{0,18}", value) is not None, reason)
    return int(value)


def validate_snapshot(data: dict) -> dict:
    uid = data["uid"]
    require(type(uid) is int and uid > 0 and data["name"] == "sandboxd", "sandboxd-nonroot-required")
    require(type(data["gid"]) is int and data["gid"] > 0 and data["groups"] == [data["gid"]],
            "dedicated-primary-group-required")
    path = unified_path(data["membership"], uid)
    require(data["membershipAfter"] == data["membership"], "cgroup-membership-changed")
    require(CONTROLLERS.issubset(set(data["controllers"].split())), "cpu-memory-pids-not-delegated")
    require(data["delegateWritable"] is True, "service-delegation-not-writable")
    require(data["accountLimitsRootOwned"] is True and data["accountLimitsWritable"] is False,
            "account-limits-must-be-administrator-owned")
    quota = data["cpuMax"].split()
    require(len(quota) == 2, "bounded-account-cpu-required")
    amount = positive_integer(quota[0], "bounded-account-cpu-required")
    period = positive_integer(quota[1], "bounded-account-cpu-required")
    require(1000 <= period <= 1000000 and amount <= 2 * period, "account-cpu-exceeds-two-cores")
    memory = positive_integer(data["memoryMax"], "bounded-account-memory-required")
    require(memory <= MAX_MEMORY, "account-memory-exceeds-two-gib")
    require(data["swapMax"] == "0", "account-swap-must-be-disabled")
    tasks = positive_integer(data["pidsMax"], "bounded-account-pids-required")
    require(tasks <= MAX_TASKS, "account-tasks-exceed-512")
    return {"schema": "coding-agent-rootless-cgroup-prerequisite/v1", "status": "passed",
            "scope": "identity-and-current-account-cgroup-only", "uid": uid,
            "serviceCgroup": path, "accountCgroup": f"/user.slice/user-{uid}.slice",
            "cpuQuota": amount, "cpuPeriod": period, "memoryMax": memory,
            "swapMax": 0, "pidsMax": tasks, "liveSandboxAcceptance": "pending"}


def read_small(path: Path) -> str:
    # Fixed kernel pseudo-files only, never caller-supplied configuration or secrets.
    with path.open(encoding="ascii") as stream:
        text = stream.read(4097)
    require(len(text) <= 4096, "cgroup-metadata-too-large")
    return text.strip()


def collect_snapshot() -> dict:
    require(sys.platform == "linux", "linux-required")
    import pwd

    uid = os.geteuid()
    entry = pwd.getpwuid(uid)
    require(uid > 0 and entry.pw_name == "sandboxd", "sandboxd-nonroot-required")
    require(os.getuid() == uid and os.getgid() == os.getegid() == entry.pw_gid,
            "identity-mismatch")
    membership_file = Path("/proc/self/cgroup")
    membership = read_small(membership_file)
    relative = unified_path(membership, uid)
    root = Path("/sys/fs/cgroup")
    service = root / relative.lstrip("/")
    account = root / f"user.slice/user-{uid}.slice"
    require(service.resolve(strict=True) == service and account.resolve(strict=True) == account,
            "noncanonical-cgroup-path")
    limits = [account / name for name in ("cpu.max", "memory.max", "memory.swap.max", "pids.max")]
    metadata = [p.stat(follow_symlinks=False) for p in limits]
    owner = account.stat(follow_symlinks=False)
    data = {"uid": uid, "name": entry.pw_name, "gid": entry.pw_gid,
            "groups": sorted(set(os.getgroups()) | {os.getegid()}), "membership": membership,
            "controllers": read_small(service / "cgroup.controllers"),
            "delegateWritable": all(os.access(service / name, os.W_OK, effective_ids=True)
                                     for name in ("cgroup.procs", "cgroup.subtree_control")),
            "accountLimitsRootOwned": (owner.st_uid == 0 and stat.S_ISDIR(owner.st_mode)
                                       and not owner.st_mode & 0o022
                                       and all(m.st_uid == 0 and stat.S_ISREG(m.st_mode)
                                               and not m.st_mode & 0o022 for m in metadata)),
            "accountLimitsWritable": any(os.access(p, os.W_OK, effective_ids=True)
                                          for p in [account, *limits]),
            "cpuMax": read_small(limits[0]), "memoryMax": read_small(limits[1]),
            "swapMax": read_small(limits[2]), "pidsMax": read_small(limits[3]),
            "membershipAfter": read_small(membership_file)}
    return data


def main() -> int:
    try:
        require(len(sys.argv) == 1, "arguments-not-supported")
        result = validate_snapshot(collect_snapshot())
    except (AdmissionError, OSError, ValueError, KeyError, TypeError) as error:
        # Do not print arbitrary exception text, environment, files or configuration.
        reason = str(error) if isinstance(error, AdmissionError) else type(error).__name__
        print(json.dumps({"schema": "coding-agent-rootless-cgroup-prerequisite/v1",
                          "status": "rejected", "reason": reason}), file=sys.stderr)
        return 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
