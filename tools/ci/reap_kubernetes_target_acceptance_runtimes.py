#!/usr/bin/env python3
"""Safely reap dead Kubernetes target-acceptance private runtimes on Linux."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import run_kubernetes_target_acceptance as runner


def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    value.add_argument("--runtime-parent", required=True, type=Path)
    value.add_argument(
        "--minimum-age-seconds",
        type=int,
        default=runner.DEFAULT_STALE_RUNTIME_AGE_SECONDS,
    )
    value.add_argument(
        "--maximum-elapsed-seconds",
        type=int,
        default=runner.DEFAULT_STALE_RUNTIME_REAP_SECONDS,
    )
    return value


def main() -> int:
    args = parser().parse_args()
    try:
        summary = runner.reap_stale_private_runtimes(
            args.runtime_parent,
            minimum_age_seconds=args.minimum_age_seconds,
            maximum_elapsed_seconds=args.maximum_elapsed_seconds,
        )
    except runner.AcceptanceError as error:
        print(f"Kubernetes acceptance runtime reaper failed [{error.category}]: {error}", file=sys.stderr)
        return 1
    document = {
        "active": summary.active,
        "candidates": summary.candidates,
        "reaped": summary.reaped,
        "removedBytes": summary.removed_bytes,
        "retained": summary.retained,
        "retainedReasons": dict(summary.retained_reasons),
        "scannedEntries": summary.scanned_entries,
        "tooYoung": summary.too_young,
        "vanished": summary.vanished,
    }
    print(json.dumps(document, ensure_ascii=True, separators=(",", ":"), sort_keys=True))
    return 1 if summary.retained else 0


if __name__ == "__main__":
    raise SystemExit(main())

