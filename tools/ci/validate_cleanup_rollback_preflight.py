#!/usr/bin/env python3
"""Fail-closed static production contract for cleanup rollback preflight."""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

TOOL_PROJECT = "tools/CodingAgent.DeveloperSessionCleanupPreflight/CodingAgent.DeveloperSessionCleanupPreflight.csproj"
TOOL_ROOT = "tools/CodingAgent.DeveloperSessionCleanupPreflight"
TOOL_DLL = "CodingAgent.DeveloperSessionCleanupPreflight.dll"
IMAGE_TOOL_ROOT = "/opt/coding-agent/tools/developer-session-cleanup-preflight"
ARTIFACT_ROOT = "artifacts/developer-session-cleanup-preflight"
OPERATION_JOB = "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml"
ZERO_DIGEST_IMAGE = re.compile(r"^[^\s@]+@sha256:0{64}$", re.ASCII)


def fail(message: str) -> None:
    raise ValueError(message)


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def reject(source: str, fragment: str, context: str) -> None:
    if fragment in source:
        fail(f"{context} contains forbidden fragment: {fragment}")


def require_count(source: str, fragment: str, expected: int, context: str) -> None:
    observed = source.count(fragment)
    if observed != expected:
        fail(
            f"{context} must contain {expected} occurrence(s) of {fragment!r}; "
            f"observed {observed}."
        )


def require_before(source: str, first: str, second: str, context: str) -> None:
    first_index = source.find(first)
    second_index = source.find(second)
    if first_index < 0 or second_index < 0:
        fail(f"{context} is missing required ordering fragments.")
    if first_index >= second_index:
        fail(f"{context} must place {first!r} before {second!r}.")


def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required production-contract file is missing: {relative}")
    return path.read_text(encoding="utf-8")


def validate(root: Path) -> None:
    solution = read(root, "CodingAgent.slnx")
    unit_project = read(root, "tests/CodingAgent.UnitTests/CodingAgent.UnitTests.csproj")
    project = read(root, TOOL_PROJECT)
    contracts = read(root, f"{TOOL_ROOT}/DeveloperSessionCleanupRollbackPreflightContracts.cs")
    scanner = read(root, f"{TOOL_ROOT}/DeveloperSessionCleanupRollbackPreflightScanner.cs")
    command = read(root, f"{TOOL_ROOT}/DeveloperSessionCleanupRollbackPreflightCommand.cs")
    program = read(root, f"{TOOL_ROOT}/Program.cs")
    scanner_tests = read(
        root,
        "tests/CodingAgent.UnitTests/DeveloperSessionCleanupRollbackPreflightTests.cs",
    )
    command_tests = read(
        root,
        "tests/CodingAgent.UnitTests/DeveloperSessionCleanupRollbackPreflightCommandTests.cs",
    )
    dockerfile = read(root, "Dockerfile")
    workflow = read(root, ".github/workflows/production-ci.yml")
    operation_job = read(root, OPERATION_JOB)
    kustomization = read(root, "deploy/kubernetes/kustomization.yaml")
    kubernetes_gate = read(root, "tools/ci/validate_kubernetes_manifests.sh")
    kubernetes_windows_gate = read(root, "tools/ci/validate_kubernetes_manifests.ps1")

    require(
        solution,
        '<Project Path="tools/CodingAgent.DeveloperSessionCleanupPreflight/'
        'CodingAgent.DeveloperSessionCleanupPreflight.csproj" />',
        "solution",
    )
    require(
        unit_project,
        '<ProjectReference Include="..\\..\\tools\\CodingAgent.DeveloperSessionCleanupPreflight\\'
        'CodingAgent.DeveloperSessionCleanupPreflight.csproj" />',
        "unit-test project",
    )
    require(project, "<OutputType>Exe</OutputType>", "cleanup preflight project")
    require(project, '<InternalsVisibleTo Include="CodingAgent.UnitTests" />', "cleanup preflight project")
    reject(project, "PackageReference", "cleanup preflight project")
    require(
        program,
        "DeveloperSessionCleanupRollbackPreflightCommand.RunAsync",
        "cleanup preflight entry point",
    )

    for code in (
        "WorkspaceRootMissing",
        "UnsafeWorkspaceRoot",
        "UnsafeAdministrativeLayout",
        "EntryLimitExceeded",
        "EnumerationFailed",
        "SnapshotChangedDuringScan",
        "UnexpectedFailure",
    ):
        require(contracts, code, "cleanup preflight failure-code contract")
    for code in (
        "ActiveSessionEntries",
        "QuarantineEntries",
        "PendingCustodyRecords",
        "ProcessingCustodyRecords",
        "SettlingCustodyRecords",
        "PreparedSettlementArtifacts",
        "ExhaustedCustodyRecords",
        "InvalidCursorArtifacts",
        "UnknownAdministrativeArtifacts",
    ):
        require(contracts, code, "cleanup preflight issue-code contract")
    require(contracts, "DefaultMaximumEntries = 100_000", "cleanup preflight limits")
    require(contracts, "DefaultStabilityDelayMilliseconds = 1_000", "cleanup preflight limits")
    require(contracts, "MaximumPendingCursorBytes = 128", "cleanup preflight limits")
    require(contracts, "MaximumAdministrativeCursorBytes = 256", "cleanup preflight limits")

    require_count(scanner, "CaptureSnapshotAsync(options, cancellationToken)", 2, "cleanup scanner")
    require(scanner, "CryptographicOperations.FixedTimeEquals", "cleanup scanner")
    require(scanner, "SnapshotChangedDuringScan", "cleanup scanner")
    require(scanner, "Directory.EnumerateFileSystemEntries", "cleanup scanner")
    require(scanner, "accumulator.AddEntry();", "cleanup scanner")
    require(scanner, "EntryLimitExceeded", "cleanup scanner")
    require(scanner, "maximumBytes + 1", "cleanup scanner")
    require(scanner, "throwOnInvalidBytes: true", "cleanup scanner")
    require(scanner, "FileShare.ReadWrite | FileShare.Delete", "cleanup scanner")
    require(scanner, "FileAttributes.ReparsePoint", "cleanup scanner")
    require(scanner, "SearchOption.TopDirectoryOnly", "cleanup scanner")
    require(scanner, "IsCanonicalPendingRecordFileName", "cleanup scanner")
    require(scanner, "IsSafeAdministrativeCursor", "cleanup scanner")
    for forbidden in (
        "Directory.CreateDirectory",
        "Directory.Delete",
        "File.WriteAll",
        "File.Create(",
        "File.Delete",
        "File.Move",
        "File.Replace",
        "FileMode.Create",
        "FileMode.OpenOrCreate",
        "FileAccess.Write",
    ):
        reject(scanner, forbidden, "read-only cleanup scanner")

    for fragment in (
        "public const int CleanExitCode = 0",
        "public const int UsageErrorExitCode = 2",
        "public const int BlockedExitCode = 3",
        "public const int ScanIncompleteExitCode = 4",
        "Path.IsPathFullyQualified",
        '"--workspace-root is required."',
        '"--stability-delay-ms"',
        '"--max-entries"',
        "report.Issues.Count == 0 ? CleanExitCode : BlockedExitCode",
    ):
        require(command, fragment, "cleanup preflight command")
    for forbidden in (
        "exception.Message",
        "exception.ToString",
        "options.WorkspaceRoot}",
        "report.WorkspaceRoot",
    ):
        reject(command, forbidden, "redacted cleanup preflight command")
    require(
        command,
        "never creates a missing directory or emits workspace paths, session identities, custody names, or exception details",
        "cleanup preflight usage contract",
    )

    for test_name in (
        "EmptyWorkspaceRoot_IsCleanAndDoesNotCreateAdministrativeDirectories",
        "MissingWorkspaceRoot_IsIncomplete",
        "WorkspaceRootFile_IsRejected",
        "WorkspaceRootReparsePoint_IsRejected",
        "KnownArtifact_BlocksRollback",
        "CustodyJson_BlocksWithoutParsingOrTrustingItsPayload",
        "UnknownAdministrativeArtifact_BlocksRollback",
        "KnownCursorArtifacts_AreAllowedWhenStrictlyValid",
        "MalformedOrUnsafeCursor_BlocksRollback",
        "EntryLimitExceeded_IsIncompleteWithoutUnboundedEnumeration",
        "MutationBetweenSnapshots_FailsClosedAsUnstable",
        "ReparsePointInsideAdministrativeTree_IsRejected",
    ):
        require(scanner_tests, test_name, "cleanup scanner regression tests")
    for test_name in (
        "InvalidArguments_ReturnUsageErrorWithoutEchoingInput",
        "DuplicateOption_ReturnsUsageErrorWithoutEchoingWorkspacePath",
        "BlockedOutput_DoesNotLeakWorkspacePathOrArtifactName",
        "ScanFailure_UsesOnlyFixedFailureCodeAndDoesNotLeakException",
        "UnexpectedFailure_IsFailClosedAndRedacted",
        "Cancellation_ReturnsIncompleteWithoutPartialAuthorization",
    ):
        require(command_tests, test_name, "cleanup command regression tests")

    for fragment in (
        f"COPY {TOOL_PROJECT} {TOOL_ROOT}/packages.lock.json {TOOL_ROOT}/",
        f"dotnet restore {TOOL_PROJECT} --nologo --configfile NuGet.Config --locked-mode",
        f"COPY {TOOL_ROOT}/ {TOOL_ROOT}/",
        f"dotnet publish {TOOL_PROJECT}",
        "--output /cleanup-preflight",
        f"/cleanup-preflight/ {IMAGE_TOOL_ROOT}/",
    ):
        require(dockerfile, fragment, "application Dockerfile cleanup preflight packaging")
    require_before(
        dockerfile,
        f"dotnet restore {TOOL_PROJECT}",
        f"dotnet publish {TOOL_PROJECT}",
        "application Dockerfile cleanup preflight packaging",
    )

    for fragment in (
        "Publish Developer-session cleanup rollback preflight tool",
        f"dotnet publish {TOOL_PROJECT}",
        f"--output {ARTIFACT_ROOT}",
        f"dotnet {ARTIFACT_ROOT}/{TOOL_DLL} --help",
        "python3 tools/ci/validate_cleanup_rollback_preflight.py .",
        "Verify cleanup rollback preflight in the exact production image",
        f"{IMAGE_TOOL_ROOT}/{TOOL_DLL}",
        f"{ARTIFACT_ROOT}/image-help.txt",
        f"{ARTIFACT_ROOT}/",
    ):
        require(workflow, fragment, "production CI cleanup preflight contract")
    require_before(
        workflow,
        "Build production image",
        "Verify cleanup rollback preflight in the exact production image",
        "production CI cleanup preflight image smoke",
    )

    images = re.findall(r"(?m)^\s+image:\s+([^\s#]+)\s*$", operation_job)
    if len(images) != 1 or ZERO_DIGEST_IMAGE.fullmatch(images[0]) is None:
        fail("cleanup rollback preflight Job must contain one fail-closed exact digest image placeholder.")
    for fragment in (
        "kind: Job",
        "name: coding-agent-cleanup-rollback-preflight",
        "namespace: coding-agent-system",
        "backoffLimit: 0",
        "restartPolicy: Never",
        "serviceAccountName: coding-agent-worker",
        "automountServiceAccountToken: false",
        "enableServiceLinks: false",
        "runAsNonRoot: true",
        "seccompProfile:",
        "type: RuntimeDefault",
        "allowPrivilegeEscalation: false",
        "readOnlyRootFilesystem: true",
        'drop: ["ALL"]',
        f"- {IMAGE_TOOL_ROOT}/{TOOL_DLL}",
        "- --workspace-root",
        "- /workspace",
        "- --max-entries",
        "- --stability-delay-ms",
        "- --json",
        "claimName: coding-agent-workspace",
    ):
        require(operation_job, fragment, "cleanup rollback preflight Kubernetes Job")
    require_count(operation_job, "readOnly: true", 2, "cleanup rollback preflight Kubernetes Job")
    require_count(operation_job, "mountPath: /workspace", 1, "cleanup rollback preflight Kubernetes Job")
    require_count(operation_job, "persistentVolumeClaim:", 1, "cleanup rollback preflight Kubernetes Job")

    operation_context = "cleanup rollback preflight Kubernetes Job pod failure policy"
    expected_policy = (
        "  podFailurePolicy:\n"
        "    rules:\n"
        "      - action: FailJob\n"
        "        onExitCodes:\n"
        "          containerName: preflight\n"
        "          operator: In\n"
        "          values: [2]\n"
        "      - action: Ignore\n"
        "        onPodConditions:\n"
        "          - type: DisruptionTarget\n"
        "  podReplacementPolicy: Failed\n"
    )
    require_count(operation_job, expected_policy, 1, operation_context)
    for fragment, expected in (
        ("  backoffLimit: 0\n", 1),
        ("  activeDeadlineSeconds: 900\n", 1),
        ("  ttlSecondsAfterFinished: 86400\n", 1),
        ("  podFailurePolicy:\n", 1),
        ("      - action:", 2),
        ("      - action: FailJob\n", 1),
        ("        onExitCodes:\n", 1),
        ("          containerName: preflight\n", 1),
        ("          operator: In\n", 1),
        ("          values: [2]\n", 1),
        ("      - action: Ignore\n", 1),
        ("        onPodConditions:\n", 1),
        ("          - type: DisruptionTarget\n", 1),
        ("  podReplacementPolicy: Failed\n", 1),
        ("      restartPolicy: Never\n", 1),
    ):
        require_count(operation_job, fragment, expected, operation_context)
    require_before(operation_job, "      - action: FailJob", "      - action: Ignore", operation_context)
    require_before(operation_job, "  ttlSecondsAfterFinished:", "  podFailurePolicy:", operation_context)
    require_before(operation_job, "  podFailurePolicy:", "  template:", operation_context)
    reject(operation_job, "      - action: Count", operation_context)
    reject(operation_job, "      - action: FailIndex", operation_context)
    reject(operation_job, "  podReplacementPolicy: TerminatingOrFailed", operation_context)

    for forbidden in (
        "hostPath:",
        "privileged: true",
        "allowPrivilegeEscalation: true",
        "readOnlyRootFilesystem: false",
        "automountServiceAccountToken: true",
        "hostNetwork: true",
        "hostPID: true",
        "hostIPC: true",
    ):
        reject(operation_job, forbidden, "cleanup rollback preflight Kubernetes Job")
    reject(
        kustomization,
        "developer-session-cleanup-rollback-preflight-job.yaml",
        "base kustomization",
    )
    require(
        kubernetes_gate,
        OPERATION_JOB,
        "Linux Kubernetes strict schema/lint input",
    )
    require(
        kubernetes_windows_gate,
        OPERATION_JOB,
        "Windows Kubernetes strict schema/lint input",
    )


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("repository_root", nargs="?", default=".")
    arguments = parser.parse_args(argv)
    try:
        validate(Path(arguments.repository_root).resolve())
    except (OSError, UnicodeError, ValueError) as exception:
        print(f"Cleanup rollback preflight production contract failed: {exception}", file=sys.stderr)
        return 1
    print("Cleanup rollback preflight production contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
