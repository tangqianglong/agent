#!/usr/bin/env python3
"""Fail-closed verifier for one controlled, human-approved .NET Agent task.

Consumes only metadata JSON emitted by CodingAgent.TrajectoryExport. It writes no
receipt and never accesses SQL, source files, or command output. Passing proves
the supplied trajectory contract only; it is not proof that a live run occurred.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import stat
import sys
import uuid
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, NoReturn

TRAJECTORY_SCHEMA = "coding-agent-trajectory/v1"
REDACTION_SCHEMA = "coding-agent-trajectory-redaction/v1"
VERIFICATION_SCHEMA = "coding-agent-controlled-dotnet-task-verification/v1"
MAX_TRAJECTORY_BYTES = 4 * 1024 * 1024
MAX_TRAJECTORY_AGE = timedelta(hours=24)
MAX_FUTURE_CLOCK_SKEW = timedelta(minutes=5)
VERIFICATION_FAILURE_EXIT_CODE = 3
INT32_MAX = 2_147_483_647
EXPORTER_UTC_TIMESTAMP_PATTERN = re.compile(
    r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?\+00:00",
    flags=re.ASCII,
)

TOP_KEYS = {"schemaVersion", "redactionPolicyVersion", "exportId", "generatedAtUtc", "provider", "readOnly", "job", "events", "integrity", "redaction", "limitations"}
JOB_KEYS = {"status", "runStatus", "attempt", "cancellationRequested", "isTerminal", "durationMilliseconds", "commitRequested", "requiresHumanApproval", "approvalMode", "result"}
RESULT_KEYS = {"status", "llmCalls", "reviewIterations", "buildFixIterations", "changeCount", "reviewCount", "patchSelectionCount", "hasCommit", "hasFailureReason", "validation"}
VALIDATION_KEYS = {"isSuccessful", "restore", "build", "test", "qualityGateCount", "successfulQualityGates", "failedQualityGates", "otherQualityGates"}
COMMAND_KEYS = {"status", "exitCode", "durationMilliseconds", "totalTests", "passedTests", "failedTests", "skippedTests"}
EVENT_KEYS = {"sequence", "elapsedMilliseconds", "status", "category", "attempt", "approved"}
INTEGRITY_KEYS = {"expectedLastSequence", "observedLastSequence", "eventsExported", "missingSequences", "duplicateOrOutOfOrderEvents", "jobIdMismatches", "timestampRegressions", "oversizedPages", "nonAdvancingPages", "lastSequenceMismatch", "sourceChangedDuringExport", "nonTerminalSource", "insufficientSample", "malformedSource", "truncated", "isClean"}
REDACTION_KEYS = {"rawTextExcluded", "excludedFieldClasses"}
EXPECTED_REDACTIONS = {
    "job/run/conversation/source identifiers",
    "task, prompt, model response, and conversation text",
    "project, workspace, repository, and source identity paths",
    "event messages, work item identifiers, and role names",
    "plans, patches, reviews, and source code",
    "command file names, arguments, stdout, and stderr",
    "failure text, commit hashes, approval branches, and worktree metadata",
}
EXPECTED_SQL_LIMITATIONS = (
    "ApplicationIntent=ReadOnly is an additional routing hint, not an authorization boundary; the SQL identity must have SELECT-only permissions.",
    "A terminal job is re-read after paging to detect concurrent source changes, but only a database snapshot or quiescent source can provide transaction-wide consistency.",
    "The artifact deliberately excludes raw prompts, messages, patches, paths, command lines, output, failure text, and durable identifiers.",
)
RUN_STATUSES = {"Pending", "Planning", "Developing", "Reviewing", "Validating", "Integrating", "AwaitingApproval", "Succeeded", "Failed", "TimedOut", "Cancelled", "MaxIterationsExceeded"}
CATEGORIES = {"Job", "Approval", "Planning", "Development", "Review", "Validation", "Integration", "Selection", "Other"}
DECISION_CATEGORIES = {"Review", "Approval"}


class VerificationError(ValueError):
    pass


@dataclass(frozen=True)
class VerificationSummary:
    trajectory_sha256: str
    events_verified: int
    build_fix_iterations: int
    tests_passed: int
    quality_gates_passed: int


def _fail(message: str) -> NoReturn:
    raise VerificationError(message)


def _strict_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            _fail("trajectory JSON contains a duplicate object key")
        result[key] = value
    return result


def _bounded_json_integer(text: str) -> int:
    digits = text[1:] if text.startswith("-") else text
    if len(digits) > 19:
        raise ValueError("JSON integer exceeds the signed 64-bit domain")
    value = int(text)
    if value < -9_223_372_036_854_775_808 or value > 9_223_372_036_854_775_807:
        raise ValueError("JSON integer exceeds the signed 64-bit domain")
    return value


def _object(value: Any, name: str, keys: set[str]) -> dict[str, Any]:
    if not isinstance(value, dict):
        _fail(f"{name} must be an object")
    actual = set(value)
    if actual != keys:
        _fail(f"{name} fields differ from the required contract")
    return value


def _boolean(value: Any, name: str, expected: bool | None = None) -> bool:
    if type(value) is not bool:
        _fail(f"{name} must be a boolean")
    if expected is not None and value is not expected:
        _fail(f"{name} must be {str(expected).lower()}")
    return value


def _integer(value: Any, name: str, minimum: int = 0) -> int:
    if type(value) is not int or value < minimum:
        _fail(f"{name} must be an integer >= {minimum}")
    return value


def _string(value: Any, name: str, exact: str | None = None) -> str:
    if not isinstance(value, str) or not value or len(value) > 4096:
        _fail(f"{name} must be a non-empty bounded string")
    if exact is not None and value != exact:
        _fail(f"{name} must equal {exact}")
    return value


def _int32(value: Any, name: str, minimum: int = 0) -> int:
    result = _integer(value, name, minimum)
    if result > INT32_MAX:
        _fail(f"{name} must fit a signed 32-bit integer")
    return result


def _nullable_int32(value: Any, name: str) -> int | None:
    return None if value is None else _int32(value, name)


def _is_reparse(st: os.stat_result) -> bool:
    return bool(getattr(st, "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400))


def _path_identity(value: os.stat_result) -> tuple[int, int, int, int, int, int]:
    return (
        value.st_dev,
        value.st_ino,
        value.st_mode,
        value.st_nlink,
        value.st_size,
        value.st_mtime_ns,
    )


def _open_file_identity(value: os.stat_result) -> tuple[int, int, int, int, int, int, int]:
    return (*_path_identity(value), value.st_ctime_ns)


def _assert_plain_path_components(resolved: Path) -> None:
    current = Path(resolved.anchor)
    for part in resolved.parts[1:]:
        current /= part
        try:
            inspected = os.lstat(current)
        except OSError as exc:
            raise VerificationError("trajectory path component cannot be inspected") from exc
        if stat.S_ISLNK(inspected.st_mode) or _is_reparse(inspected):
            _fail("trajectory path must not traverse a symlink or reparse point")


def _read_stable_file(path_value: str) -> bytes:
    supplied = Path(path_value)
    if not supplied.is_absolute():
        _fail("trajectory path must be absolute")
    try:
        resolved = supplied.resolve(strict=True)
    except (OSError, RuntimeError) as exc:
        raise VerificationError("trajectory path cannot be resolved") from exc
    if resolved != supplied:
        _fail("trajectory path must already be canonical")
    _assert_plain_path_components(resolved)
    try:
        before = os.stat(resolved, follow_symlinks=False)
    except OSError as exc:
        raise VerificationError("trajectory file could not be inspected before reading") from exc
    if not stat.S_ISREG(before.st_mode):
        _fail("trajectory path must name a regular file")
    if before.st_nlink != 1:
        _fail("trajectory file must have exactly one hard link")
    if before.st_size <= 0 or before.st_size > MAX_TRAJECTORY_BYTES:
        _fail(f"trajectory file must contain 1..{MAX_TRAJECTORY_BYTES} bytes")

    flags = os.O_RDONLY
    for flag_name in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        flags |= getattr(os, flag_name, 0)
    descriptor: int | None = None
    try:
        descriptor = os.open(resolved, flags)
        opened = os.fstat(descriptor)
        if not stat.S_ISREG(opened.st_mode) or opened.st_nlink != 1:
            _fail("trajectory file must remain a single-link regular file")
        if _path_identity(opened) != _path_identity(before):
            _fail("trajectory file changed before it was read")

        chunks: list[bytes] = []
        total = 0
        while total <= MAX_TRAJECTORY_BYTES:
            chunk = os.read(descriptor, min(64 * 1024, MAX_TRAJECTORY_BYTES + 1 - total))
            if not chunk:
                break
            chunks.append(chunk)
            total += len(chunk)
        payload = b"".join(chunks)
        after_open = os.fstat(descriptor)
        if after_open.st_nlink != 1 or _open_file_identity(after_open) != _open_file_identity(opened):
            _fail("trajectory file changed while it was read")
        _assert_plain_path_components(resolved)
    except OSError as exc:
        raise VerificationError("trajectory file could not be read") from exc
    finally:
        if descriptor is not None:
            try:
                os.close(descriptor)
            except OSError as exc:
                raise VerificationError("trajectory file handle could not be closed") from exc

    try:
        after_path = os.stat(resolved, follow_symlinks=False)
    except OSError as exc:
        raise VerificationError("trajectory file could not be inspected after reading") from exc
    if len(payload) != opened.st_size or len(payload) > MAX_TRAJECTORY_BYTES:
        _fail("trajectory file size changed while it was read")
    if after_path.st_nlink != 1 or _path_identity(after_path) != _path_identity(after_open):
        _fail("trajectory file changed while it was read")
    return payload


def _parse(payload: bytes) -> dict[str, Any]:
    if payload.startswith(b"\xef\xbb\xbf"):
        _fail("trajectory JSON must not contain a UTF-8 BOM")
    try:
        text = payload.decode("utf-8", errors="strict")
        value = json.loads(text, object_pairs_hook=_strict_object, parse_int=_bounded_json_integer)
    except VerificationError:
        raise
    except (UnicodeDecodeError, json.JSONDecodeError, RecursionError, ValueError) as exc:
        raise VerificationError("trajectory JSON is malformed or not strict UTF-8") from exc
    return _object(value, "trajectory", TOP_KEYS)


def _utc_now() -> datetime:
    return datetime.now(timezone.utc)


def _timestamp(value: Any) -> datetime:
    text = _string(value, "generatedAtUtc")
    if EXPORTER_UTC_TIMESTAMP_PATTERN.fullmatch(text) is None:
        _fail("generatedAtUtc must use the canonical exporter UTC format")
    try:
        parsed = datetime.fromisoformat(text)
    except ValueError as exc:
        raise VerificationError("generatedAtUtc is not an ISO-8601 timestamp") from exc
    return parsed.astimezone(timezone.utc)


def _command(value: Any, name: str, require_tests: bool) -> dict[str, Any]:
    command = _object(value, name, COMMAND_KEYS)
    _string(command["status"], f"{name}.status", "Succeeded")
    if _nullable_int32(command["exitCode"], f"{name}.exitCode") != 0:
        _fail(f"{name}.exitCode must be 0")
    _integer(command["durationMilliseconds"], f"{name}.durationMilliseconds")
    counts = [_nullable_int32(command[field], f"{name}.{field}") for field in ("totalTests", "passedTests", "failedTests", "skippedTests")]
    if require_tests:
        if any(item is None for item in counts):
            _fail(f"{name} must include all test counts")
        total, passed, failed, skipped = (int(item) for item in counts)
        if total <= 0 or passed <= 0 or failed != 0 or total != passed + failed + skipped:
            _fail(f"{name} test counts do not prove a successful non-empty suite")
    elif any(item is not None for item in counts):
        _fail(f"{name} must not report test counts")
    return command


def _events(value: Any) -> list[dict[str, Any]]:
    if not isinstance(value, list) or not value or len(value) > 100_000:
        _fail("events must be a non-empty bounded array")
    result: list[dict[str, Any]] = []
    previous_elapsed = -1
    for index, raw in enumerate(value, start=1):
        event = _object(raw, f"events[{index-1}]", EVENT_KEYS)
        if _integer(event["sequence"], f"events[{index-1}].sequence", 1) != index:
            _fail("event sequences must be contiguous and start at 1")
        elapsed = _integer(event["elapsedMilliseconds"], f"events[{index-1}].elapsedMilliseconds")
        if elapsed < previous_elapsed:
            _fail("event elapsed time must be monotonic")
        previous_elapsed = elapsed
        if _string(event["status"], f"events[{index-1}].status") not in RUN_STATUSES:
            _fail(f"events[{index-1}].status is unknown")
        category = _string(event["category"], f"events[{index-1}].category")
        if category not in CATEGORIES:
            _fail(f"events[{index-1}].category is unknown")
        if event["attempt"] is not None:
            _int32(event["attempt"], f"events[{index-1}].attempt", 1)
        if event["approved"] is not None:
            _boolean(event["approved"], f"events[{index-1}].approved")
            if category not in DECISION_CATEGORIES:
                _fail(f"events[{index-1}].approved is only valid for Review or Approval events")
        result.append(event)
    return result


def _integrity(value: Any, count: int) -> None:
    integrity = _object(value, "integrity", INTEGRITY_KEYS)
    if _integer(integrity["missingSequences"], "integrity.missingSequences") != 0:
        _fail("integrity.missingSequences must be zero")
    for field in ("duplicateOrOutOfOrderEvents", "jobIdMismatches", "timestampRegressions", "oversizedPages", "nonAdvancingPages"):
        if _int32(integrity[field], f"integrity.{field}") != 0:
            _fail(f"integrity.{field} must be zero")
    for field in ("lastSequenceMismatch", "sourceChangedDuringExport", "nonTerminalSource", "insufficientSample", "malformedSource", "truncated"):
        _boolean(integrity[field], f"integrity.{field}", False)
    _boolean(integrity["isClean"], "integrity.isClean", True)
    for field in ("expectedLastSequence", "observedLastSequence"):
        if _integer(integrity[field], f"integrity.{field}", 1) != count:
            _fail("integrity sequence/count fields must equal the exported event count")
    if _int32(integrity["eventsExported"], "integrity.eventsExported", 1) != count:
        _fail("integrity sequence/count fields must equal the exported event count")


def _next(
    events: list[dict[str, Any]],
    category: str,
    status: str,
    after: int,
    approved: bool | None = None,
) -> int:
    for index in range(after + 1, len(events)):
        event = events[index]
        if (
            event["category"] == category
            and event["status"] == status
            and (approved is None or event["approved"] is approved)
        ):
            return index
    approval_requirement = "" if approved is None else f" with approved={str(approved).lower()}"
    _fail(f"trajectory lacks ordered {category}/{status} evidence{approval_requirement}")


def _lifecycle(events: list[dict[str, Any]]) -> None:
    first = events[0]
    if first["category"] != "Job" or first["status"] != "Pending":
        _fail("trajectory must begin with queued Job/Pending evidence")
    planning = _next(events, "Planning", "Planning", 0)
    development = _next(events, "Development", "Developing", planning)
    review = _next(events, "Review", "Reviewing", development, approved=True)
    initial_validation = _next(events, "Validation", "Validating", review)
    repair = _next(events, "Development", "Developing", initial_validation)
    repair_review = _next(events, "Review", "Reviewing", repair, approved=True)
    final_validation = _next(events, "Validation", "Validating", repair_review)
    # CherryPick approval-side integration is emitted as approval.* and the exporter
    # classifies that prefix as Approval before considering the Integrating status.
    integration = _next(events, "Approval", "Integrating", final_validation, approved=True)
    approval = next((i for i in range(integration + 1, len(events)) if events[i]["category"] == "Approval" and events[i]["approved"] is True and events[i]["status"] == "Succeeded"), None)
    if approval is None:
        _fail("trajectory lacks final successful human approval after integration")
    if approval != len(events) - 1:
        _fail("final successful human approval must be the terminal event")

    # An ordered historical subsequence is not authority for the final revision.
    # Later planning/development/review requires validation followed by fresh
    # approval-side integration. A reviewed patch may be applied before validation,
    # and integration may itself emit source validation; both remain legitimate.
    latest_integration = max(
        index for index, event in enumerate(events[:approval])
        if event["category"] == "Approval" and event["status"] == "Integrating"
        and event["approved"] is True
    )
    latest_validation = max(
        index for index, event in enumerate(events[:latest_integration])
        if event["category"] == "Validation" and event["status"] == "Validating"
    )
    latest_review = max(
        index for index, event in enumerate(events[:latest_validation])
        if event["category"] == "Review" and event["status"] == "Reviewing"
    )
    if events[latest_review]["approved"] is not True:
        _fail("final validation must have a current completed approved review")
    work_stages = {("Planning", "Planning"), ("Development", "Developing"), ("Review", "Reviewing")}
    if any((event["category"], event["status"]) in work_stages
           for event in events[latest_validation + 1:approval]):
        _fail("final validation must follow the latest work or review before approval-side integration")


def verify_trajectory_file(path_value: str) -> VerificationSummary:
    payload = _read_stable_file(path_value)
    document = _parse(payload)
    _string(document["schemaVersion"], "schemaVersion", TRAJECTORY_SCHEMA)
    _string(document["redactionPolicyVersion"], "redactionPolicyVersion", REDACTION_SCHEMA)
    export_id_text = _string(document["exportId"], "exportId")
    try:
        export_id = uuid.UUID(export_id_text)
    except ValueError as exc:
        raise VerificationError("exportId must be a UUID") from exc
    if export_id.int == 0:
        _fail("exportId must not be empty")
    if export_id_text != str(export_id):
        _fail("exportId must use canonical lowercase UUID text")
    generated_at = _timestamp(document["generatedAtUtc"])
    observed_at = _utc_now()
    if generated_at > observed_at + MAX_FUTURE_CLOCK_SKEW:
        _fail("generatedAtUtc is beyond the permitted future clock skew")
    if generated_at < observed_at - MAX_TRAJECTORY_AGE:
        _fail("trajectory evidence is older than the permitted freshness window")
    _string(document["provider"], "provider", "SqlServer")
    _boolean(document["readOnly"], "readOnly", True)

    redaction = _object(document["redaction"], "redaction", REDACTION_KEYS)
    _boolean(redaction["rawTextExcluded"], "redaction.rawTextExcluded", True)
    classes = redaction["excludedFieldClasses"]
    if not isinstance(classes, list) or any(not isinstance(item, str) for item in classes) or len(classes) != len(set(classes)) or set(classes) != EXPECTED_REDACTIONS:
        _fail("redaction exclusions do not match the reviewed trajectory contract")
    limitations = document["limitations"]
    if not isinstance(limitations, list) or tuple(limitations) != EXPECTED_SQL_LIMITATIONS:
        _fail("SQL trajectory limitations do not match the reviewed exporter contract")

    events = _events(document["events"])
    _integrity(document["integrity"], len(events))
    _lifecycle(events)

    job = _object(document["job"], "job", JOB_KEYS)
    _string(job["status"], "job.status", "Succeeded")
    _string(job["runStatus"], "job.runStatus", "Succeeded")
    _int32(job["attempt"], "job.attempt", 1)
    _boolean(job["cancellationRequested"], "job.cancellationRequested", False)
    _boolean(job["isTerminal"], "job.isTerminal", True)
    _integer(job["durationMilliseconds"], "job.durationMilliseconds", 1)
    _boolean(job["commitRequested"], "job.commitRequested", True)
    _boolean(job["requiresHumanApproval"], "job.requiresHumanApproval", True)
    _string(job["approvalMode"], "job.approvalMode", "CherryPick")

    result = _object(job["result"], "job.result", RESULT_KEYS)
    _string(result["status"], "job.result.status", "Succeeded")
    _int32(result["llmCalls"], "job.result.llmCalls", 1)
    _int32(result["reviewIterations"], "job.result.reviewIterations", 2)
    repairs = _int32(result["buildFixIterations"], "job.result.buildFixIterations", 1)
    _int32(result["changeCount"], "job.result.changeCount", 1)
    _int32(result["reviewCount"], "job.result.reviewCount", 2)
    _int32(result["patchSelectionCount"], "job.result.patchSelectionCount")
    _boolean(result["hasCommit"], "job.result.hasCommit", True)
    _boolean(result["hasFailureReason"], "job.result.hasFailureReason", False)

    validation = _object(result["validation"], "job.result.validation", VALIDATION_KEYS)
    _boolean(validation["isSuccessful"], "job.result.validation.isSuccessful", True)
    if validation["restore"] is not None:
        _command(validation["restore"], "job.result.validation.restore", False)
    _command(validation["build"], "job.result.validation.build", False)
    test = _command(validation["test"], "job.result.validation.test", True)
    gate_count = _int32(validation["qualityGateCount"], "job.result.validation.qualityGateCount", 1)
    successful = _int32(validation["successfulQualityGates"], "job.result.validation.successfulQualityGates", 1)
    failed = _int32(validation["failedQualityGates"], "job.result.validation.failedQualityGates")
    other = _int32(validation["otherQualityGates"], "job.result.validation.otherQualityGates")
    if failed != 0 or other != 0 or successful != gate_count:
        _fail("all quality gates must have succeeded")

    return VerificationSummary(hashlib.sha256(payload).hexdigest(), len(events), repairs, int(test["passedTests"]), successful)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify one SQL-backed, repaired, reviewed, tested, integrated, human-approved .NET task.")
    parser.add_argument("--trajectory", required=True, help="Canonical absolute path to trajectory JSON")
    try:
        args = parser.parse_args(argv)
        summary = verify_trajectory_file(args.trajectory)
    except VerificationError as exc:
        print(f"controlled task verification failed: {exc}", file=sys.stderr)
        return VERIFICATION_FAILURE_EXIT_CODE
    except OSError:
        print("controlled task verification failed: trajectory file could not be read", file=sys.stderr)
        return VERIFICATION_FAILURE_EXIT_CODE
    print(json.dumps({"schemaVersion": VERIFICATION_SCHEMA, "status": "passed", "trajectorySha256": summary.trajectory_sha256, "eventsVerified": summary.events_verified, "buildFixIterations": summary.build_fix_iterations, "testsPassed": summary.tests_passed, "qualityGatesPassed": summary.quality_gates_passed}, sort_keys=True, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
