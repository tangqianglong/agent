#!/usr/bin/env python3
"""Run one native process without a shell and enforce a hard wall-clock timeout."""

from __future__ import annotations

import argparse
import subprocess
import sys
from pathlib import Path

MAX_TIMEOUT_SECONDS = 3600.0
TIMEOUT_EXIT_CODE = 124
NOT_FOUND_EXIT_CODE = 127


def parse_args(argv: list[str]) -> tuple[float, list[str]]:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--timeout-seconds", required=True, type=float)
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args(argv)

    timeout_seconds = args.timeout_seconds
    if not 0 < timeout_seconds <= MAX_TIMEOUT_SECONDS:
        parser.error(
            f"--timeout-seconds must be greater than 0 and at most {MAX_TIMEOUT_SECONDS:g}"
        )

    command = list(args.command)
    if command and command[0] == "--":
        command.pop(0)
    if not command or not command[0].strip():
        parser.error("a command is required after --")

    return timeout_seconds, command


def write_captured(stdout: bytes, stderr: bytes) -> None:
    if stdout:
        sys.stdout.buffer.write(stdout)
        sys.stdout.buffer.flush()
    if stderr:
        sys.stderr.buffer.write(stderr)
        sys.stderr.buffer.flush()


def run(timeout_seconds: float, command: list[str]) -> int:
    executable_name = Path(command[0]).name or "native-process"
    try:
        process = subprocess.Popen(
            command,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            shell=False,
        )
    except FileNotFoundError:
        print(f"Bounded process executable was not found: {executable_name}", file=sys.stderr)
        return NOT_FOUND_EXIT_CODE
    except OSError as exc:
        print(
            f"Bounded process could not start {executable_name}: {type(exc).__name__}",
            file=sys.stderr,
        )
        return NOT_FOUND_EXIT_CODE

    try:
        stdout, stderr = process.communicate(timeout=timeout_seconds)
    except subprocess.TimeoutExpired:
        process.kill()
        stdout, stderr = process.communicate()
        write_captured(stdout, stderr)
        print(
            f"Bounded process timed out after {timeout_seconds:g} seconds: {executable_name}",
            file=sys.stderr,
        )
        return TIMEOUT_EXIT_CODE

    write_captured(stdout, stderr)
    return process.returncode if process.returncode >= 0 else 128 + abs(process.returncode)


def main(argv: list[str] | None = None) -> int:
    timeout_seconds, command = parse_args(sys.argv[1:] if argv is None else argv)
    return run(timeout_seconds, command)


if __name__ == "__main__":
    raise SystemExit(main())
