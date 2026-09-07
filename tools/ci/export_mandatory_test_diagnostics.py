#!/usr/bin/env python3
"""Project bounded VSTest results into payload-minimized diagnostics, never acceptance."""

from __future__ import annotations

import argparse
import collections
import hashlib
import io
import json
import os
import re
import stat
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
ASSEMBLIES = ("CodingAgent.IntegrationTests", "CodingAgent.UnitTests")
MAX_TRX_BYTES = 64 * 1024 * 1024
MAX_RESULTS = 100_000
MAX_XML_ELEMENTS = 1_000_000
MAX_XML_DEPTH = 32
OUTCOMES = ("Passed", "Failed", "NotExecuted")
GUID = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
CLASS_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)+")


class DiagnosticError(ValueError):
    """Messages must remain fixed diagnostics: never echo XML or private payloads."""


def _is_link(info: os.stat_result) -> bool:
    return stat.S_ISLNK(info.st_mode) or bool(
        getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    )


def _one(parent: ET.Element, name: str) -> ET.Element:
    matches = parent.findall(NS + name)
    if len(matches) != 1:
        raise DiagnosticError("Invalid TRX structure.")
    return matches[0]


def _guid(value: str | None) -> str:
    if value is None or GUID.fullmatch(value) is None:
        raise DiagnosticError("Invalid TRX identifier.")
    return value


def _assembly(value: str | None) -> str:
    # Never project codeBase/storage: these may contain hostnames, users and paths.
    basename = (value or "").replace("\\", "/").rsplit("/", 1)[-1].lower()
    for assembly in ASSEMBLIES:
        if basename == assembly.lower() + ".dll":
            return assembly
    raise DiagnosticError("Unexpected test assembly.")


def _read_trx(path: Path) -> tuple[bytes, ET.Element]:
    info = path.lstat()
    if _is_link(info) or not stat.S_ISREG(info.st_mode) or not 0 < info.st_size <= MAX_TRX_BYTES:
        raise DiagnosticError("TRX must be a bounded regular non-link file.")
    with path.open("rb") as stream:
        opened = os.fstat(stream.fileno())
        if (opened.st_dev, opened.st_ino, opened.st_size) != (info.st_dev, info.st_ino, info.st_size):
            raise DiagnosticError("TRX changed before reading.")
        raw = stream.read(MAX_TRX_BYTES + 1)
    if len(raw) != info.st_size or len(raw) > MAX_TRX_BYTES:
        raise DiagnosticError("TRX changed size or exceeded the byte limit.")
    try:
        text = raw.decode("utf-8-sig")
        if "\x00" in text or re.search(r"<!DOCTYPE|<!ENTITY", text, re.IGNORECASE):
            raise DiagnosticError("TRX declarations or encoding are not permitted.")
        declaration = re.match(r"<\?xml\b[^?]*\bencoding=[\"']([^\"']+)[\"']", text)
        if declaration and declaration[1].lower() not in ("utf-8", "utf8"):
            raise DiagnosticError("TRX declarations or encoding are not permitted.")
        depth = count = 0
        root = None
        for event, element in ET.iterparse(io.StringIO(text), events=("start", "end")):
            if event == "start":
                count += 1
                depth += 1
                if root is None:
                    root = element
                if count > MAX_XML_ELEMENTS or depth > MAX_XML_DEPTH:
                    raise DiagnosticError("TRX XML resource limit exceeded.")
            else:
                depth -= 1
        if root is None or root.tag != NS + "TestRun":
            raise DiagnosticError("Invalid TRX structure.")
        return raw, root
    except (UnicodeError, ET.ParseError):
        raise DiagnosticError("TRX must be well-formed UTF-8 XML.") from None


def _project_trx(path: Path) -> dict:
    raw, root = _read_trx(path)
    definitions_node = _one(root, "TestDefinitions")
    results_node = _one(root, "Results")
    summary = _one(root, "ResultSummary")
    counters = _one(summary, "Counters")
    if not 0 < len(results_node) <= MAX_RESULTS or not 0 < len(definitions_node) <= MAX_RESULTS:
        raise DiagnosticError("Missing or excessive test results/definitions.")
    definitions: dict[str, tuple[str, str]] = {}
    assembly = None
    for definition in definitions_node:
        if definition.tag != NS + "UnitTest":
            raise DiagnosticError("Invalid TRX structure.")
        test_id = _guid(definition.get("id"))
        if test_id in definitions:
            raise DiagnosticError("Duplicate test definition.")
        method = _one(definition, "TestMethod")
        current = _assembly(definition.get("storage"))
        if current != _assembly(method.get("codeBase")) or assembly not in (None, current):
            raise DiagnosticError("Inconsistent test assembly.")
        assembly = current
        class_name, method_name = method.get("className", ""), method.get("name", "")
        if (not 0 < len(class_name) <= 512 or CLASS_NAME.fullmatch(class_name) is None
                or not class_name.startswith(assembly + ".")
                or not 0 < len(method_name) <= 512 or IDENTIFIER.fullmatch(method_name) is None):
            raise DiagnosticError("Invalid test method identifier.")
        definitions[test_id] = (class_name, method_name)
    results = []
    used_ids: set[str] = set()
    executions: set[str] = set()
    counts: collections.Counter[str] = collections.Counter()
    for result in results_node:
        if result.tag != NS + "UnitTestResult":
            raise DiagnosticError("Invalid TRX structure.")
        test_id, execution_id = _guid(result.get("testId")), _guid(result.get("executionId"))
        if test_id not in definitions:
            raise DiagnosticError("Result has no test definition.")
        if execution_id in executions:
            raise DiagnosticError("Duplicate result execution identifier.")
        executions.add(execution_id)
        used_ids.add(test_id)
        outcome = result.get("outcome")
        if outcome not in OUTCOMES:
            raise DiagnosticError("Unexpected test outcome.")
        counts[outcome] += 1
        class_name, method_name = definitions[test_id]
        # Do not use display names: theory arguments may contain credentials or private paths.
        # Repeated testId values are valid; preserve every distinct execution and its outcome.
        results.append(dict(testId=test_id, executionId=execution_id, className=class_name,
                            methodName=method_name, outcome=outcome))
    if used_ids != definitions.keys():
        raise DiagnosticError("Unrepresented test definition.")
    expected = {"total": len(results), "executed": counts["Passed"] + counts["Failed"],
                "passed": counts["Passed"], "failed": counts["Failed"]}
    for name, value in expected.items():
        supplied = counters.get(name, "")
        if re.fullmatch(r"0|[1-9][0-9]{0,6}", supplied) is None or int(supplied) != value:
            raise DiagnosticError("Inconsistent TRX counters.")
    # The xUnit/VSTest logger leaves Counters.notExecuted at zero even for skipped cases.
    # Preserve NotExecuted directly from each result instead of silently losing those cases.
    run_outcome = summary.get("outcome")
    if run_outcome not in ("Completed", "Passed", "Failed") or (counts["Failed"] and run_outcome != "Failed"):
        raise DiagnosticError("Inconsistent run outcome.")
    results.sort(key=lambda row: (row["className"], row["methodName"], row["testId"], row["executionId"]))
    return dict(assembly=assembly, rawTrxSha256=hashlib.sha256(raw).hexdigest(), rawTrxBytes=len(raw),
                runOutcome=run_outcome, counts=dict(total=len(results), passed=counts["Passed"],
                failed=counts["Failed"], notExecuted=counts["NotExecuted"]), results=results)


def project_results(directory: Path, head_sha: str, run_id: str, run_attempt: str) -> dict:
    if re.fullmatch(r"[0-9a-f]{40}", head_sha) is None or any(
        re.fullmatch(r"[1-9][0-9]{0,19}", value) is None for value in (run_id, run_attempt)
    ):
        raise DiagnosticError("Invalid source run coordinates.")
    info = directory.lstat()
    if _is_link(info) or not stat.S_ISDIR(info.st_mode):
        raise DiagnosticError("Results directory must be a non-link directory.")
    files = []
    for path in directory.iterdir():
        if path.suffix.lower() == ".trx":
            files.append(path)
            if len(files) > len(ASSEMBLIES):
                raise DiagnosticError("Expected exactly two solution TRX files.")
    if len(files) != len(ASSEMBLIES):
        raise DiagnosticError("Expected exactly two solution TRX files.")
    projects = sorted((_project_trx(path) for path in files), key=lambda row: row["assembly"])
    if tuple(row["assembly"] for row in projects) != ASSEMBLIES:
        raise DiagnosticError("Missing or duplicate solution test assemblies.")
    return dict(schema="mandatory-test-diagnostics/v1", purpose="diagnostic-only; not production acceptance",
                sourceRun=dict(headSha=head_sha, runId=run_id, runAttempt=run_attempt), projects=projects)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results-directory", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--head-sha", required=True)
    parser.add_argument("--run-id", required=True)
    parser.add_argument("--run-attempt", required=True)
    args = parser.parse_args()
    try:
        report = project_results(args.results_directory, args.head_sha, args.run_id, args.run_attempt)
        if args.output.resolve().is_relative_to(args.results_directory.resolve()):
            raise DiagnosticError("Output must be separate from the raw TRX directory.")
        # Create exclusively after all input checks. A write failure cannot authorize upload.
        with args.output.open("x", encoding="utf-8", newline="\n") as stream:
            json.dump(report, stream, indent=2)
            stream.write("\n")
    except DiagnosticError as error:
        print("Mandatory diagnostic export failed: " + str(error), file=sys.stderr)
        return 1
    except OSError:
        print("Mandatory diagnostic export failed: input/output unavailable or output already exists.", file=sys.stderr)
        return 1
    print("Exported payload-minimized diagnostics; not test success and not production acceptance.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
