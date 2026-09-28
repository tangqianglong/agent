from __future__ import annotations

import copy
import importlib.util
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
import uuid
from datetime import datetime, timedelta, timezone
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

SCRIPT = Path(__file__).resolve().parents[1] / "verify_controlled_dotnet_task.py"
SPEC = importlib.util.spec_from_file_location("verify_controlled_dotnet_task", SCRIPT)
assert SPEC is not None and SPEC.loader is not None
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

REDACTIONS = [
    "job/run/conversation/source identifiers",
    "task, prompt, model response, and conversation text",
    "project, workspace, repository, and source identity paths",
    "event messages, work item identifiers, and role names",
    "plans, patches, reviews, and source code",
    "command file names, arguments, stdout, and stderr",
    "failure text, commit hashes, approval branches, and worktree metadata",
]
LIMITATIONS = [
    "ApplicationIntent=ReadOnly is an additional routing hint, not an authorization boundary; the SQL identity must have SELECT-only permissions.",
    "A terminal job is re-read after paging to detect concurrent source changes, but only a database snapshot or quiescent source can provide transaction-wide consistency.",
    "The artifact deliberately excludes raw prompts, messages, patches, paths, command lines, output, failure text, and durable identifiers.",
]


def command(*, tests: bool = False) -> dict[str, object]:
    return {
        "status": "Succeeded",
        "exitCode": 0,
        "durationMilliseconds": 100,
        "totalTests": 12 if tests else None,
        "passedTests": 12 if tests else None,
        "failedTests": 0 if tests else None,
        "skippedTests": 0 if tests else None,
    }


def event(sequence: int, status: str, category: str, approved: bool | None = None) -> dict[str, object]:
    return {
        "sequence": sequence,
        "elapsedMilliseconds": sequence * 100,
        "status": status,
        "category": category,
        "attempt": 1,
        "approved": approved,
    }


def valid_document() -> dict[str, object]:
    events = [
        event(1, "Pending", "Job"),
        event(2, "Planning", "Planning"),
        event(3, "Developing", "Development"),
        event(4, "Reviewing", "Review", True),
        event(5, "Validating", "Validation"),
        event(6, "Developing", "Development"),
        event(7, "Reviewing", "Review", True),
        event(8, "Validating", "Validation"),
        event(9, "Integrating", "Approval", True),
        event(10, "Succeeded", "Approval", True),
    ]
    count = len(events)
    return {
        "schemaVersion": "coding-agent-trajectory/v1",
        "redactionPolicyVersion": "coding-agent-trajectory-redaction/v1",
        "exportId": str(uuid.UUID("2a21d92a-3af2-4d11-b513-eb6b99f3532f")),
        "generatedAtUtc": datetime.now(timezone.utc).isoformat(),
        "provider": "SqlServer",
        "readOnly": True,
        "job": {
            "status": "Succeeded",
            "runStatus": "Succeeded",
            "attempt": 1,
            "cancellationRequested": False,
            "isTerminal": True,
            "durationMilliseconds": 1000,
            "commitRequested": True,
            "requiresHumanApproval": True,
            "approvalMode": "CherryPick",
            "result": {
                "status": "Succeeded",
                "llmCalls": 3,
                "reviewIterations": 2,
                "buildFixIterations": 1,
                "changeCount": 1,
                "reviewCount": 2,
                "patchSelectionCount": 0,
                "hasCommit": True,
                "hasFailureReason": False,
                "validation": {
                    "isSuccessful": True,
                    "restore": command(),
                    "build": command(),
                    "test": command(tests=True),
                    "qualityGateCount": 2,
                    "successfulQualityGates": 2,
                    "failedQualityGates": 0,
                    "otherQualityGates": 0,
                },
            },
        },
        "events": events,
        "integrity": {
            "expectedLastSequence": count,
            "observedLastSequence": count,
            "eventsExported": count,
            "missingSequences": 0,
            "duplicateOrOutOfOrderEvents": 0,
            "jobIdMismatches": 0,
            "timestampRegressions": 0,
            "oversizedPages": 0,
            "nonAdvancingPages": 0,
            "lastSequenceMismatch": False,
            "sourceChangedDuringExport": False,
            "nonTerminalSource": False,
            "insufficientSample": False,
            "malformedSource": False,
            "truncated": False,
            "isClean": True,
        },
        "redaction": {
            "rawTextExcluded": True,
            "excludedFieldClasses": list(REDACTIONS),
        },
        "limitations": list(LIMITATIONS),
    }


class ControlledDotnetTaskVerifierTests(unittest.TestCase):
    def setUp(self) -> None:
        self.directory = tempfile.TemporaryDirectory(prefix="controlled-dotnet-task-")
        self.addCleanup(self.directory.cleanup)
        self.path = (Path(self.directory.name) / "trajectory.json").resolve()

    def write(self, document: dict[str, object]) -> None:
        self.path.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")

    def verify(self, document: dict[str, object]):
        self.write(document)
        return MODULE.verify_trajectory_file(str(self.path))

    def test_valid_sql_trajectory_passes_and_cli_emits_bounded_receipt(self) -> None:
        summary = self.verify(valid_document())
        self.assertEqual(10, summary.events_verified)
        self.assertEqual(1, summary.build_fix_iterations)
        self.assertEqual(12, summary.tests_passed)
        self.assertEqual(2, summary.quality_gates_passed)

        process = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), "--trajectory", str(self.path)],
            capture_output=True,
            text=True,
            check=False,
            timeout=10,
        )
        self.assertEqual(0, process.returncode, process.stderr)
        receipt = json.loads(process.stdout)
        self.assertEqual("coding-agent-controlled-dotnet-task-verification/v1", receipt["schemaVersion"])
        self.assertEqual("passed", receipt["status"])
        self.assertEqual(64, len(receipt["trajectorySha256"]))
        self.assertEqual("", process.stderr)

    def test_rejects_export_metadata_the_dotnet_exporter_cannot_emit(self) -> None:
        cases = {
            "braced-uppercase-export-id": (
                "exportId",
                "{2A21D92A-3AF2-4D11-B513-EB6B99F3532F}",
                "exportId must use canonical lowercase UUID text",
            ),
            "hyphenless-export-id": (
                "exportId",
                "2a21d92a3af24d11b513eb6b99f3532f",
                "exportId must use canonical lowercase UUID text",
            ),
            "space-separated-timestamp": (
                "generatedAtUtc",
                datetime.now(timezone.utc).isoformat().replace("T", " ", 1),
                "generatedAtUtc must use the canonical exporter UTC format",
            ),
            "z-suffix-timestamp": (
                "generatedAtUtc",
                datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
                "generatedAtUtc must use the canonical exporter UTC format",
            ),
            "over-precise-timestamp": (
                "generatedAtUtc",
                datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.12345678+00:00"),
                "generatedAtUtc must use the canonical exporter UTC format",
            ),
        }
        for name, (field, value, expected) in cases.items():
            with self.subTest(name=name):
                document = valid_document()
                document[field] = value
                with self.assertRaisesRegex(MODULE.VerificationError, expected):
                    self.verify(document)

    def test_rejects_approval_decisions_outside_review_or_approval_events(self) -> None:
        cases = {
            "job": 0,
            "planning": 1,
            "development": 2,
            "validation": 4,
        }
        for name, event_index in cases.items():
            with self.subTest(name=name):
                document = valid_document()
                document["events"][event_index]["approved"] = True
                with self.assertRaisesRegex(
                    MODULE.VerificationError,
                    "approved is only valid for Review or Approval events",
                ):
                    self.verify(document)

    def test_accepts_rejected_review_before_a_completed_approved_review(self) -> None:
        document = valid_document()
        document["events"].insert(3, event(4, "Reviewing", "Review", False))
        for sequence, item in enumerate(document["events"], 1):
            item["sequence"] = sequence
        for field in ("expectedLastSequence", "observedLastSequence", "eventsExported"):
            document["integrity"][field] += 1
        self.verify(document)

    def test_accepts_canonical_dotnet_export_metadata_variants(self) -> None:
        observed_at = datetime(2026, 9, 24, 12, 34, 57, tzinfo=timezone.utc)
        for generated_at in (
            "2026-09-24T12:34:56+00:00",
            "2026-09-24T12:34:56.1+00:00",
            "2026-09-24T12:34:56.1234567+00:00",
        ):
            with self.subTest(generated_at=generated_at):
                document = valid_document()
                document["generatedAtUtc"] = generated_at
                with mock.patch.object(MODULE, "_utc_now", return_value=observed_at):
                    self.verify(document)

    def test_rejects_numeric_values_outside_dotnet_exporter_field_widths(self) -> None:
        too_large = 2_147_483_648

        def oversized_test_counts(document: dict[str, object]) -> None:
            document["job"]["result"]["validation"]["test"].update(
                totalTests=too_large,
                passedTests=too_large,
            )

        def oversized_quality_gate_counts(document: dict[str, object]) -> None:
            document["job"]["result"]["validation"].update(
                qualityGateCount=too_large,
                successfulQualityGates=too_large,
            )

        cases = {
            "job-attempt": lambda d: d["job"].update(attempt=too_large),
            "event-attempt": lambda d: d["events"][0].update(attempt=too_large),
            "result-count": lambda d: d["job"]["result"].update(llmCalls=too_large),
            "test-counts": oversized_test_counts,
            "quality-gate-counts": oversized_quality_gate_counts,
        }
        for name, mutate in cases.items():
            with self.subTest(name=name):
                document = valid_document()
                mutate(document)
                with self.assertRaisesRegex(MODULE.VerificationError, "must fit a signed 32-bit integer"):
                    self.verify(document)

    def test_accepts_dotnet_int64_duration_fields_above_int32(self) -> None:
        document = valid_document()
        above_int32 = 2_147_483_648
        document["job"]["durationMilliseconds"] = above_int32
        validation = document["job"]["result"]["validation"]
        for command_name in ("restore", "build", "test"):
            validation[command_name]["durationMilliseconds"] = above_int32
        for index, event_value in enumerate(document["events"]):
            event_value["elapsedMilliseconds"] = above_int32 + index
        self.verify(document)

    def test_optional_restore_may_be_absent_but_build_and_test_are_required(self) -> None:
        document = valid_document()
        document["job"]["result"]["validation"]["restore"] = None
        self.verify(document)
        document["job"]["result"]["validation"]["build"] = None
        with self.assertRaises(MODULE.VerificationError):
            self.verify(document)

    def test_rejects_validation_without_a_completed_approved_review(self) -> None:
        cases = {
            "all-review-decisions-missing": (None, None),
            "all-reviews-rejected": (False, False),
            "repair-review-started-only": (True, None),
            "repair-review-rejected": (True, False),
        }
        for name, (initial_approved, repair_approved) in cases.items():
            with self.subTest(name=name):
                document = valid_document()
                document["events"][3]["approved"] = initial_approved
                document["events"][6]["approved"] = repair_approved
                with self.assertRaisesRegex(
                    MODULE.VerificationError,
                    "trajectory lacks ordered Review/Reviewing evidence with approved=true",
                ):
                    self.verify(document)

    def test_rejects_missing_or_out_of_order_lifecycle_evidence(self) -> None:
        mutations = []

        def remove_event(value, index):
            del value["events"][index]
            for sequence, item in enumerate(value["events"], 1):
                item["sequence"] = sequence
            for field in ("expectedLastSequence", "observedLastSequence", "eventsExported"):
                value["integrity"][field] -= 1

        def no_queued_job_event(value):
            remove_event(value, 0)

        def no_repair_event(value):
            remove_event(value, 5)

        def approval_before_integration(value):
            value["events"][8], value["events"][9] = value["events"][9], value["events"][8]
            for index, item in enumerate(value["events"], 1):
                item["sequence"] = index

        def planning_status_mismatch(value):
            value["events"][1]["status"] = "Succeeded"

        def repair_status_mismatch(value):
            value["events"][5]["status"] = "Reviewing"

        def approval_integration_category_mismatch(value):
            value["events"][8]["category"] = "Integration"

        def approval_integration_rejected(value):
            value["events"][8]["approved"] = False

        def approval_integration_decision_missing(value):
            value["events"][8]["approved"] = None

        mutations.extend([
            no_queued_job_event,
            no_repair_event,
            approval_before_integration,
            planning_status_mismatch,
            repair_status_mismatch,
            approval_integration_category_mismatch,
            approval_integration_rejected,
            approval_integration_decision_missing,
        ])
        for mutation in mutations:
            with self.subTest(mutation=mutation.__name__):
                document = valid_document()
                mutation(document)
                with self.assertRaises(MODULE.VerificationError):
                    self.verify(document)

    def test_rejects_weakened_job_result_or_validation_contracts(self) -> None:
        cases = {
            "file-provider": lambda d: d.update(provider="File"),
            "not-read-only": lambda d: d.update(readOnly=False),
            "not-terminal": lambda d: d["job"].update(isTerminal=False),
            "cancelled": lambda d: d["job"].update(cancellationRequested=True),
            "no-human-approval": lambda d: d["job"].update(requiresHumanApproval=False),
            "commit-only": lambda d: d["job"].update(approvalMode="CommitOnly"),
            "no-commit": lambda d: d["job"]["result"].update(hasCommit=False),
            "no-repair": lambda d: d["job"]["result"].update(buildFixIterations=0),
            "one-review": lambda d: d["job"]["result"].update(reviewIterations=1),
            "failed-tests": lambda d: d["job"]["result"]["validation"]["test"].update(failedTests=1),
            "empty-tests": lambda d: d["job"]["result"]["validation"]["test"].update(totalTests=0, passedTests=0),
            "failed-gate": lambda d: d["job"]["result"]["validation"].update(successfulQualityGates=1, failedQualityGates=1),
        }
        for name, mutate in cases.items():
            with self.subTest(name=name):
                document = valid_document()
                mutate(document)
                with self.assertRaises(MODULE.VerificationError):
                    self.verify(document)

    def test_rejects_stale_or_future_trajectory_evidence(self) -> None:
        observed_at = datetime(2026, 9, 23, 12, 0, tzinfo=timezone.utc)
        cases = {
            "stale": (
                observed_at - MODULE.MAX_TRAJECTORY_AGE - timedelta(seconds=1),
                "older than the permitted freshness window",
            ),
            "future": (
                observed_at + MODULE.MAX_FUTURE_CLOCK_SKEW + timedelta(seconds=1),
                "beyond the permitted future clock skew",
            ),
        }
        for name, (generated_at, expected) in cases.items():
            with self.subTest(name=name):
                document = valid_document()
                document["generatedAtUtc"] = generated_at.isoformat()
                with mock.patch.object(MODULE, "_utc_now", return_value=observed_at):
                    with self.assertRaisesRegex(MODULE.VerificationError, expected):
                        self.verify(document)

        for generated_at in (
            observed_at - MODULE.MAX_TRAJECTORY_AGE,
            observed_at + MODULE.MAX_FUTURE_CLOCK_SKEW,
        ):
            with self.subTest(boundary=generated_at.isoformat()):
                document = valid_document()
                document["generatedAtUtc"] = generated_at.isoformat()
                with mock.patch.object(MODULE, "_utc_now", return_value=observed_at):
                    self.verify(document)

    def test_rejects_integrity_redaction_and_schema_drift(self) -> None:
        cases = {
            "not-clean": lambda d: d["integrity"].update(isClean=False),
            "truncated": lambda d: d["integrity"].update(truncated=True),
            "count-drift": lambda d: d["integrity"].update(eventsExported=9),
            "missing-redaction": lambda d: d["redaction"]["excludedFieldClasses"].pop(),
            "raw-text": lambda d: d["redaction"].update(rawTextExcluded=False),
            "unknown-field": lambda d: d.update(secret="unexpected"),
            "wrong-schema": lambda d: d.update(schemaVersion="coding-agent-trajectory/v2"),
            "non-utc-time": lambda d: d.update(generatedAtUtc="2026-09-23T08:00:00+08:00"),
            "unreviewed-limitations": lambda d: d.update(limitations=["one", "two", "three"]),
            "reordered-limitations": lambda d: d["limitations"].reverse(),
        }
        for name, mutate in cases.items():
            with self.subTest(name=name):
                document = valid_document()
                mutate(document)
                with self.assertRaises(MODULE.VerificationError):
                    self.verify(document)

    def test_cli_bounds_oversized_json_integer_failure(self) -> None:
        payload = json.dumps(valid_document(), separators=(",", ":"))
        payload = payload.replace('"attempt":1', '"attempt":' + ("9" * 5000), 1)
        self.path.write_text(payload, encoding="utf-8", newline="\n")

        process = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), "--trajectory", str(self.path)],
            capture_output=True,
            text=True,
            check=False,
            timeout=10,
        )
        self.assertEqual(MODULE.VERIFICATION_FAILURE_EXIT_CODE, process.returncode)
        self.assertEqual("", process.stdout)
        self.assertEqual(
            "controlled task verification failed: trajectory JSON is malformed or not strict UTF-8\n",
            process.stderr,
        )
        self.assertNotIn("Traceback", process.stderr)

        payload = json.dumps(valid_document(), separators=(",", ":"))
        payload = payload.replace('"attempt":1', '"attempt":9223372036854775808', 1)
        self.path.write_text(payload, encoding="utf-8", newline="\n")
        with self.assertRaisesRegex(MODULE.VerificationError, "malformed or not strict UTF-8"):
            MODULE.verify_trajectory_file(str(self.path))

    def test_cli_does_not_echo_untrusted_json_field_names(self) -> None:
        hostile_key = "UNTRUSTED\n" + ("x" * 100_000)
        payload = json.dumps(valid_document(), separators=(",", ":"))
        encoded_key = json.dumps(hostile_key)
        self.path.write_text(
            "{" + encoded_key + ":0," + encoded_key + ":1," + payload[1:],
            encoding="utf-8",
            newline="\n",
        )

        process = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), "--trajectory", str(self.path)],
            capture_output=True,
            text=True,
            check=False,
            timeout=10,
        )
        self.assertEqual(MODULE.VERIFICATION_FAILURE_EXIT_CODE, process.returncode)
        self.assertEqual("", process.stdout)
        self.assertEqual(
            "controlled task verification failed: trajectory JSON contains a duplicate object key\n",
            process.stderr,
        )
        self.assertNotIn("UNTRUSTED", process.stderr)
        self.assertLessEqual(len(process.stderr), 256)

        document = valid_document()
        document[hostile_key] = "unexpected"
        self.write(document)
        process = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), "--trajectory", str(self.path)],
            capture_output=True,
            text=True,
            check=False,
            timeout=10,
        )
        self.assertEqual(MODULE.VERIFICATION_FAILURE_EXIT_CODE, process.returncode)
        self.assertEqual("", process.stdout)
        self.assertEqual(
            "controlled task verification failed: trajectory fields differ from the required contract\n",
            process.stderr,
        )
        self.assertNotIn("UNTRUSTED", process.stderr)
        self.assertLessEqual(len(process.stderr), 256)

    def test_cli_maps_file_inspection_errors_to_bounded_failure(self) -> None:
        self.write(valid_document())
        real_stat = MODULE.os.stat

        def run_with_stat(side_effect):
            stdout = io.StringIO()
            stderr = io.StringIO()
            with mock.patch.object(MODULE.os, "stat", side_effect=side_effect):
                with redirect_stdout(stdout), redirect_stderr(stderr):
                    exit_code = MODULE.main(["--trajectory", str(self.path)])
            self.assertEqual(MODULE.VERIFICATION_FAILURE_EXIT_CODE, exit_code)
            self.assertEqual("", stdout.getvalue())
            self.assertNotIn("Traceback", stderr.getvalue())
            return stderr.getvalue()

        def fail_before(path, *args, **kwargs):
            if kwargs.get("follow_symlinks") is False:
                raise PermissionError("simulated pre-read inspection failure")
            return real_stat(path, *args, **kwargs)

        stderr = run_with_stat(fail_before)
        self.assertEqual(
            "controlled task verification failed: trajectory file could not be inspected before reading\n",
            stderr,
        )

        inspection_calls = 0

        def fail_after(path, *args, **kwargs):
            nonlocal inspection_calls
            if kwargs.get("follow_symlinks") is False:
                inspection_calls += 1
                if inspection_calls == 2:
                    raise PermissionError("simulated post-read inspection failure")
            return real_stat(path, *args, **kwargs)

        stderr = run_with_stat(fail_after)
        self.assertEqual(
            "controlled task verification failed: trajectory file could not be inspected after reading\n",
            stderr,
        )

        stdout = io.StringIO()
        stderr = io.StringIO()
        with mock.patch.object(MODULE, "verify_trajectory_file", side_effect=OSError("private OS detail")):
            with redirect_stdout(stdout), redirect_stderr(stderr):
                exit_code = MODULE.main(["--trajectory", str(self.path)])
        self.assertEqual(MODULE.VERIFICATION_FAILURE_EXIT_CODE, exit_code)
        self.assertEqual("", stdout.getvalue())
        self.assertEqual(
            "controlled task verification failed: trajectory file could not be read\n",
            stderr.getvalue(),
        )
        self.assertNotIn("private OS detail", stderr.getvalue())

    def test_rejects_open_handle_metadata_drift(self) -> None:
        self.write(valid_document())
        real_fstat = MODULE.os.fstat
        calls = 0

        def drifting_fstat(descriptor):
            nonlocal calls
            observed = real_fstat(descriptor)
            calls += 1
            if calls != 2:
                return observed
            fields = {
                name: getattr(observed, name)
                for name in (
                    "st_dev",
                    "st_ino",
                    "st_mode",
                    "st_nlink",
                    "st_size",
                    "st_mtime_ns",
                    "st_ctime_ns",
                )
            }
            fields["st_ctime_ns"] += 1
            return SimpleNamespace(**fields)

        with mock.patch.object(MODULE.os, "fstat", side_effect=drifting_fstat):
            with self.assertRaisesRegex(MODULE.VerificationError, "changed while it was read"):
                MODULE.verify_trajectory_file(str(self.path))

    def test_rejects_path_component_that_becomes_reparse_after_open(self) -> None:
        self.write(valid_document())
        real_lstat = MODULE.os.lstat
        inspected_component = self.path.parent
        component_calls = 0

        def changing_lstat(path):
            nonlocal component_calls
            observed = real_lstat(path)
            if Path(path) == inspected_component:
                component_calls += 1
                if component_calls == 2:
                    return SimpleNamespace(
                        st_mode=observed.st_mode,
                        st_file_attributes=getattr(observed, "st_file_attributes", 0)
                        | getattr(MODULE.stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400),
                    )
            return observed

        with mock.patch.object(MODULE.os, "lstat", side_effect=changing_lstat):
            with self.assertRaisesRegex(
                MODULE.VerificationError,
                "must not traverse a symlink or reparse point",
            ):
                MODULE.verify_trajectory_file(str(self.path))
        self.assertEqual(2, component_calls)

    def test_rejects_hardlinked_evidence_file(self) -> None:
        self.write(valid_document())
        alias = self.path.with_name("trajectory-hardlink.json")
        try:
            os.link(self.path, alias)
        except OSError:
            self.skipTest("hardlink creation is not available")
        with self.assertRaisesRegex(MODULE.VerificationError, "exactly one hard link"):
            MODULE.verify_trajectory_file(str(self.path))

    def test_rejects_duplicate_keys_bom_relative_path_and_symlink(self) -> None:
        payload = json.dumps(valid_document(), separators=(",", ":"))
        duplicate = payload.replace('"provider":"SqlServer"', '"provider":"SqlServer","provider":"SqlServer"', 1)
        self.path.write_text(duplicate, encoding="utf-8")
        with self.assertRaises(MODULE.VerificationError):
            MODULE.verify_trajectory_file(str(self.path))

        self.path.write_bytes(b"\xef\xbb\xbf" + json.dumps(valid_document()).encode("utf-8"))
        with self.assertRaises(MODULE.VerificationError):
            MODULE.verify_trajectory_file(str(self.path))

        with self.assertRaises(MODULE.VerificationError):
            MODULE.verify_trajectory_file("trajectory.json")

        self.write(valid_document())
        link = self.path.with_name("trajectory-link.json")
        try:
            link.symlink_to(self.path)
        except OSError:
            self.skipTest("symlink creation is not available")
        with self.assertRaises(MODULE.VerificationError):
            MODULE.verify_trajectory_file(str(link))


class ControlledDotnetFinalValidationTests(unittest.TestCase):
    """Metadata-only regression cases; no temporary files or live-service substitutes."""

    def verify_events(self, events: list[dict[str, object]]):
        document = valid_document()
        document["events"] = events
        for sequence, item in enumerate(events, start=1):
            item["sequence"] = sequence
            item["elapsedMilliseconds"] = sequence * 100
        document["job"]["durationMilliseconds"] = len(events) * 100
        document["integrity"].update(
            expectedLastSequence=len(events), observedLastSequence=len(events),
            eventsExported=len(events),
        )
        payload = json.dumps(document, separators=(",", ":")).encode("utf-8")
        with mock.patch.object(MODULE, "_read_stable_file", return_value=payload):
            return MODULE.verify_trajectory_file("in-memory-trajectory")

    @staticmethod
    def work_events():
        return (
            event(0, "Planning", "Planning"),
            event(0, "Developing", "Development"),
            event(0, "Reviewing", "Review"),
            event(0, "Reviewing", "Review", False),
            event(0, "Reviewing", "Review", True),
        )

    def test_rejects_work_after_last_validation(self) -> None:
        for work in self.work_events():
            with self.subTest(category=work["category"], approved=work["approved"]):
                events = valid_document()["events"]
                events.insert(8, work)
                with self.assertRaisesRegex(MODULE.VerificationError, "final validation"):
                    self.verify_events(events)

    def test_rejects_work_after_last_integration(self) -> None:
        for work in self.work_events():
            with self.subTest(category=work["category"], approved=work["approved"]):
                events = valid_document()["events"]
                events.insert(9, work)
                with self.assertRaisesRegex(MODULE.VerificationError, "final validation"):
                    self.verify_events(events)

    def test_rejects_revalidation_after_an_unfinished_or_rejected_review(self) -> None:
        for approved in (None, False):
            with self.subTest(approved=approved):
                events = valid_document()["events"]
                events[8:8] = [event(0, "Reviewing", "Review", approved),
                               event(0, "Validating", "Validation")]
                with self.assertRaisesRegex(MODULE.VerificationError, "final validation"):
                    self.verify_events(events)

    def test_accepts_another_repair_review_and_validation_before_integration(self) -> None:
        events = valid_document()["events"]
        events[8:8] = [event(0, "Developing", "Development"),
                       event(0, "Reviewing", "Review", True),
                       event(0, "Validating", "Validation")]
        self.assertEqual(13, self.verify_events(events).events_verified)

    def test_accepts_reviewed_patch_application_before_validation(self) -> None:
        # The exporter classifies patch.applied.to.workspace as Development.
        # Do not mistake application of an already-reviewed patch for a new review.
        events = valid_document()["events"]
        events.insert(7, event(0, "Developing", "Development"))
        events.insert(4, event(0, "Developing", "Development"))
        self.assertEqual(12, self.verify_events(events).events_verified)

    def test_accepts_source_validation_during_approval_integration(self) -> None:
        events = valid_document()["events"]
        events.insert(9, event(0, "Validating", "Validation"))
        self.assertEqual(11, self.verify_events(events).events_verified)

    def test_rejects_late_repair_and_revalidation_without_fresh_integration(self) -> None:
        events = valid_document()["events"]
        events[9:9] = [event(0, "Developing", "Development"),
                       event(0, "Reviewing", "Review", True),
                       event(0, "Validating", "Validation")]
        with self.assertRaisesRegex(MODULE.VerificationError, "final validation"):
            self.verify_events(events)

    def test_accepts_fresh_integration_after_late_repair_and_revalidation(self) -> None:
        events = valid_document()["events"]
        events[9:9] = [event(0, "Developing", "Development"),
                       event(0, "Reviewing", "Review", True),
                       event(0, "Validating", "Validation"),
                       event(0, "Integrating", "Approval", True)]
        self.assertEqual(14, self.verify_events(events).events_verified)

    def test_accepts_non_work_diagnostic_events_after_validation(self) -> None:
        events = valid_document()["events"]
        events.insert(8, event(0, "AwaitingApproval", "Job"))
        self.assertEqual(11, self.verify_events(events).events_verified)

    def test_cli_does_not_report_passed_for_stale_validation(self) -> None:
        document = valid_document()
        document["events"][8]["category"] = "Development"
        document["events"][8]["status"] = "Developing"
        document["events"][8]["approved"] = None
        document["events"].insert(9, event(10, "Integrating", "Approval", True))
        document["events"][10]["sequence"] = 11
        document["events"][10]["elapsedMilliseconds"] = 1100
        document["job"]["durationMilliseconds"] = 1100
        document["integrity"].update(expectedLastSequence=11, observedLastSequence=11, eventsExported=11)
        payload = json.dumps(document).encode("utf-8")
        stdout, stderr = io.StringIO(), io.StringIO()
        with mock.patch.object(MODULE, "_read_stable_file", return_value=payload), redirect_stdout(stdout), redirect_stderr(stderr):
            code = MODULE.main(["--trajectory", "in-memory-trajectory"])
        self.assertEqual(MODULE.VERIFICATION_FAILURE_EXIT_CODE, code)
        self.assertEqual("", stdout.getvalue())
        self.assertIn("final validation", stderr.getvalue())

if __name__ == "__main__":
    unittest.main()
