"""Fail-closed contract for the test-only cold telemetry child-process fault gate."""
from __future__ import annotations

import argparse
import hashlib
import stat
import sys
from pathlib import Path
from xml.etree import ElementTree

from validate_telemetry_pipeline_health_policy import _shutdown_tokens

# Reviewed test-only entry dispatch and native identity observation: executable drift fails closed.
# Include the Windows test helper dependency and its validation/no-partial-write regressions.
# Pinning only its caller would leave helper/fixture mutations outside this fail-closed review.
# Reviewed f721f3e: exact SQL test-probe switch dispatch only; cold/startup paths unchanged.
REVIEWED = {
    "tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs": "3339c8ef823bbf947facc0de7d71c5a6571313421bf051942c8ffbfedfa5f765",
    "tests/CodingAgent.IntegrationTests/ColdTelemetryProcessTests.cs": "094fa3587913b98dd914947741af21ea23292af7922ed746692e9fac4e410659",
    "tests/CodingAgent.IntegrationTests/OtlpClientIdentityProbe.cs": "279d5758bd459dc863f72ea5f2d771950bd1403cdaa9536d3a032b88bc23f12c",
    "tests/CodingAgent.IntegrationTests/OtlpClientIdentityProcessTests.cs": "e909248d106f172ed5774b2a6967a514e85b71eee300ac36bff969dd32c80e3a",
    "tests/CodingAgent.IntegrationTests/WindowsOtlpTestTransport.cs": "e70a706d371b683d8042f160447a0bf9561c8d6085e2a0703f711c5f1991cb4e",
    "tests/CodingAgent.IntegrationTests/WindowsOtlpTestTransportTests.cs": "ccff1ed01bce3a0536f517b53e52238f29f4366574e46b82ed1b8b618f9692cc",
}
PROJECT = "tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj"
DOCS = ("docs/operations-runbook.md", "deploy/observability/README.md")


def read(root: Path, relative: str) -> str:
    try:
        path = root
        for segment in (None, *Path(relative).parts):
            if segment is not None:
                path = path / segment
            metadata = path.lstat()
            if stat.S_ISLNK(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & 0x400:
                raise ValueError("cold telemetry source reparse/symlink rejected")
        if not stat.S_ISREG(metadata.st_mode):
            raise ValueError("cold telemetry source must be regular")
        return path.read_text(encoding="utf-8-sig")
    except (OSError, UnicodeError) as error:
        raise ValueError("cold telemetry source missing or unreadable") from error


def validate(root: Path) -> None:
    for relative, expected in REVIEWED.items():
        digest = hashlib.sha256(_shutdown_tokens(read(root, relative)).encode("utf-8")).hexdigest()
        if digest != expected:
            raise ValueError("cold telemetry executable changed; review cold arming, real SDK, child ownership, negative controls, cleanup receipts and no false recovery")
    try:
        project = ElementTree.fromstring(read(root, PROJECT))
    except ElementTree.ParseError as error:
        raise ValueError("cold telemetry project XML invalid") from error
    for name, value in (("GenerateProgramFile", "false"), ("StartupObject", "CodingAgent.IntegrationTests.ColdTelemetryProbe")):
        entries = list(project.iter(name))
        groups = [group for group in project if any(item.tag == name for item in group)]
        if len(entries) != 1 or len(groups) != 1 or entries[0].attrib or groups[0].attrib or entries[0].text != value:
            raise ValueError("cold telemetry test executable entry point must be unconditional and unique")
    for relative in DOCS:
        text = read(root, relative)
        for phrase in ("test-only fresh-process probe", "prewarmed negative control must fail", "static initialization poisoning", "not an automatic replacement", "live production acceptance pending"):
            if phrase not in text:
                raise ValueError("cold telemetry operational scope missing: " + phrase)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).absolute())
    except ValueError as error:
        print(str(error), file=sys.stderr)
        return 1
    print("cold telemetry process policy passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
