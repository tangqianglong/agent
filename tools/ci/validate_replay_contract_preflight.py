#!/usr/bin/env python3
"""Fail-closed static contract for the replay compatibility deployment preflight."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from pathlib import Path
from typing import Any

MANIFEST_PATH = Path("deploy/replay-contract-manifests/coding-agent-worker-v1.json")
EXPECTED_MANIFEST_SHA256 = "bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec"
PROJECT_PATH = "tools/CodingAgent.ReplayContractPreflight/CodingAgent.ReplayContractPreflight.csproj"
SOURCE_PATH = Path("tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs")
SCANNER_PATH = Path("tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs")
CONTRACTS_PATH = Path("tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightContracts.cs")
MANIFEST_LOADER_PATH = Path(
    "tools/CodingAgent.ReplayContractPreflight/ReplayContractManifestLoader.cs"
)
COMMAND_PATH = Path("tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs")
SQL_SCHEMA_PATH = Path("docs/sql-server-schema.sql")
DURABLE_STORE_PATH = Path("src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs")
DURABLE_COMMAND_CONTRACT_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/DurableCommandExecutionContract.cs"
)
COMMAND_TARGET_ENVIRONMENT_CONTRACT_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentContract.cs"
)
TARGET_ENVIRONMENT_EVIDENCE_LOADER_PATH = Path(
    "tools/CodingAgent.ReplayContractPreflight/ReplayCommandTargetEnvironmentEvidenceLoader.cs"
)
TARGET_ENVIRONMENT_ATTESTATION_ADMISSION_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentAttestationAdmission.cs"
)
DURABLE_COMMAND_EXECUTOR_PATH = Path(
    "src/CodingAgent.Infrastructure/Execution/DurableCommandExecutor.cs"
)
COMMAND_CAPTURE_CONTRACT_PATH = Path(
    "src/CodingAgent.Application/Execution/CommandCaptureContract.cs"
)
DEVELOPER_TOOL_SESSION_CONTRACT_PATH = Path(
    "src/CodingAgent.Application/Abstractions/DeveloperToolSessionContract.cs"
)
SCHEMA_VALIDATOR_PATH = Path("src/CodingAgent.Api/Journal/SqlServerActionJournalSchemaValidator.cs")
WRITER_IDENTITY_PROTOCOL_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactIdentity.cs"
)
WRITER_IDENTITY_CALCULATOR_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactIdentityCalculator.cs"
)
WRITER_IDENTITY_PROVIDER_PATH = Path(
    "src/CodingAgent.Api/Jobs/AgentWriterArtifactIdentityProvider.cs"
)
WRITER_COMPATIBILITY_POLICY_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs"
)
WRITER_COMPATIBILITY_EVALUATION_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityEvaluation.cs"
)
WRITER_COMPATIBILITY_ADMISSION_PATH = Path(
    "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs"
)
WRITER_COMPATIBILITY_POLICY_PROVIDER_PATH = Path(
    "src/CodingAgent.Api/Jobs/AgentWriterArtifactCompatibilityPolicyProvider.cs"
)
JOB_MANAGER_PATH = Path("src/CodingAgent.Api/Jobs/AgentJobManager.cs")
ACTION_JOURNAL_MODELS_PATH = Path("src/CodingAgent.Api/Journal/ActionJournalModels.cs")
ACTION_JOURNAL_REPOSITORY_PATH = Path(
    "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs"
)
PROGRAM_PATH = Path("src/CodingAgent.Api/Program.cs")
ADMISSION_LOADER_PATH = Path(
    "tools/CodingAgent.ReplayContractPreflight/ReplayWriterArtifactAdmissionLoader.cs"
)
ARTIFACT_DIRECTORY = "artifacts/replay-contract-preflight"
IMAGE_TOOL_DIRECTORY = "/opt/coding-agent/tools/replay-contract-preflight/"
IMAGE_MANIFEST_PATH = "/opt/coding-agent/replay-contract-manifests/coding-agent-worker-v1.json"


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
    if first_index < 0:
        fail(f"{context} is missing required fragment: {first}")
    if second_index < 0:
        fail(f"{context} is missing required fragment: {second}")
    if first_index >= second_index:
        fail(f"{context} must place {first!r} before {second!r}.")


def reject_duplicate_properties(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for key, item in pairs:
        if key in value:
            fail(f"reviewed replay manifest contains duplicate JSON property: {key}")
        value[key] = item
    return value


def extract_query(source: str) -> str:
    match = re.search(
        r'internal const string Query = """\s*(.*?)\s*""";',
        source,
        flags=re.DOTALL,
    )
    if match is None:
        fail("SQL record source must expose one reviewable raw-string Query constant.")
    return match.group(1)


def extract_create_table(source: str, table: str) -> str:
    match = re.search(
        rf"CREATE TABLE agent\.{re.escape(table)}\s*\(\s*(.*?)\s*\);\s*END;",
        source,
        flags=re.DOTALL | re.IGNORECASE,
    )
    if match is None:
        fail(f"SQL schema must expose a reviewable CREATE TABLE body for agent.{table}.")
    return match.group(1)


def extract_validator_constraint(
    source: str,
    table: str,
    constraint: str,
) -> str:
    pattern = (
        rf'new\(\s*"{re.escape(table)}"\s*,\s*"{re.escape(constraint)}"\s*,'
        rf'\s*NormalizePredicate\("""\s*(.*?)\s*"""\)\s*\)'
    )
    matches = re.findall(pattern, source, flags=re.DOTALL)
    if len(matches) != 1:
        fail(
            f"SQL schema validator must expose exactly one reviewable predicate for "
            f"{table}.{constraint}."
        )
    return matches[0]


def extract_checked_constraint(
    source: str,
    table: str,
    constraint: str,
) -> str:
    pattern = (
        rf"ALTER TABLE agent\.{re.escape(table)} WITH CHECK\s+"
        rf"ADD\s+CONSTRAINT {re.escape(constraint)} CHECK\s*(\(.*?\n\s*\));"
    )
    matches = re.findall(pattern, source, flags=re.DOTALL | re.IGNORECASE)
    if len(matches) != 1:
        fail(
            f"SQL schema must define exactly one trusted upgrade predicate for "
            f"agent.{table}.{constraint}; observed {len(matches)}."
        )
    return matches[0]


def reject_writer_identity_backfill(
    source: str,
    table: str,
    columns: tuple[str, ...],
    context: str,
) -> None:
    update_pattern = rf"\bUPDATE\s+agent\.{re.escape(table)}\b(.*?);"
    for match in re.finditer(update_pattern, source, flags=re.DOTALL | re.IGNORECASE):
        statement = match.group(0)
        if any(re.search(rf"\b{re.escape(column)}\b", statement, re.IGNORECASE) for column in columns):
            fail(f"{context} must not fake-backfill historical writer identity in agent.{table}.")


def validate_manifest(root: Path) -> None:
    path = root / MANIFEST_PATH
    raw = path.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        fail("reviewed replay manifest must be UTF-8 without BOM.")
    digest = hashlib.sha256(raw).hexdigest()
    if digest != EXPECTED_MANIFEST_SHA256:
        fail(
            "reviewed replay manifest SHA-256 drifted; review the exact bytes and update "
            "the pinned contract deliberately."
        )
    manifest = json.loads(raw, object_pairs_hook=reject_duplicate_properties)
    if manifest.get("schemaVersion") != "coding-agent-replay-contract-manifest/v2":
        fail("reviewed replay manifest schemaVersion drifted.")
    if manifest.get("manifestId") != "coding-agent-worker-v1":
        fail("reviewed replay manifest ID drifted.")
    if manifest.get("targetOrchestratorVersion") != "agent-orchestrator/v1":
        fail("reviewed replay manifest target orchestrator drifted.")
    if manifest.get("targetWorkerVersion") != "coding-agent-worker/v1":
        fail("reviewed replay manifest target Worker protocol drifted.")
    contracts = manifest.get("contracts")
    if not isinstance(contracts, list) or len(contracts) != 7:
        fail("reviewed replay manifest must contain the seven exact v1 action contracts.")
    contract_ids = [contract.get("contractId") for contract in contracts]
    if contract_ids != sorted(contract_ids) or len(set(contract_ids)) != len(contract_ids):
        fail("reviewed replay manifest contract IDs must be unique and ordinal-sorted.")

    command_contracts = [
        contract for contract in contracts if contract.get("actionType") == "process/command"
    ]
    if len(command_contracts) != 1:
        fail("reviewed replay manifest must contain exactly one command action contract.")
    expected_execution_contract = {
        "schemaVersion": 8,
        "environmentSchemaVersion": 2,
        "backend": "docker",
        "environmentDescriptorContractId": "command-execution-environment/docker/v11",
        "backendContractId": "command-execution/docker/v5",
        "lifecycleContractId": "command-execution-lifecycle/docker-durable-container/v5",
        "captureContractId": "codingagent-command-capture/v1",
        "routingContractId": "command-execution-routing/dotnet-docker-otherwise-host/v1",
        "toolContractId": "dotnet-tool-command/v3",
        "toolArtifactSchemaVersion": 1,
        "toolArtifactBinding": "target-writer-artifact/v1",
    }
    if command_contracts[0].get("commandExecutionContract") != expected_execution_contract:
        fail("reviewed replay manifest command execution contract must be the exact Docker production descriptor.")
    if command_contracts[0].get("actionHandlerVersion") != expected_execution_contract["toolContractId"]:
        fail("reviewed replay manifest command tool contract must match the action handler exactly.")
    if any(
        "commandExecutionContract" in contract
        for contract in contracts
        if contract.get("actionType") != "process/command"
    ):
        fail("reviewed replay manifest must not attach command execution evidence to non-command actions.")

    expected_llm_contracts = [
        {
            "contractId": "llm.code-patch",
            "actionType": "llm/json-completion",
            "handlerVersion": "semantic-kernel-json/v10",
            "responseContractId": "code-patch",
            "responseContractVersion": 1,
            "parserVersion": "strict-json-single-object/v1",
            "validatorVersion": "code-patch-validator/v1",
        },
        {
            "contractId": "llm.developer-action",
            "actionType": "llm/json-completion",
            "handlerVersion": "semantic-kernel-json/v10",
            "responseContractId": "developer-action",
            "responseContractVersion": 1,
            "parserVersion": "strict-json-single-object/v1",
            "validatorVersion": "developer-action-validator/v1",
        },
        {
            "contractId": "llm.patch-judge-decision",
            "actionType": "llm/json-completion",
            "handlerVersion": "semantic-kernel-json/v10",
            "responseContractId": "patch-judge-decision",
            "responseContractVersion": 1,
            "parserVersion": "strict-json-single-object/v1",
            "validatorVersion": "patch-judge-decision-validator/v1",
        },
        {
            "contractId": "llm.review-result",
            "actionType": "llm/json-completion",
            "handlerVersion": "semantic-kernel-json/v10",
            "responseContractId": "review-result",
            "responseContractVersion": 1,
            "parserVersion": "strict-json-single-object/v1",
            "validatorVersion": "review-result-validator/v1",
        },
        {
            "contractId": "llm.task-plan",
            "actionType": "llm/json-completion",
            "handlerVersion": "semantic-kernel-json/v10",
            "responseContractId": "task-plan",
            "responseContractVersion": 1,
            "parserVersion": "strict-json-single-object/v1",
            "validatorVersion": "task-plan-validator/v1",
        },
    ]
    if manifest.get("llmContracts") != expected_llm_contracts:
        fail("reviewed replay manifest must contain the five exact strict LLM replay contracts.")


def validate_dockerfile(root: Path) -> None:
    source = (root / "Dockerfile").read_text(encoding="utf-8")
    context = "application Dockerfile replay preflight contract"
    required = (
        f"COPY {PROJECT_PATH} tools/CodingAgent.ReplayContractPreflight/packages.lock.json tools/CodingAgent.ReplayContractPreflight/",
        f"dotnet restore {PROJECT_PATH} --nologo --configfile NuGet.Config --locked-mode",
        "COPY tools/CodingAgent.ReplayContractPreflight/ tools/CodingAgent.ReplayContractPreflight/",
        f"dotnet publish {PROJECT_PATH}",
        "--output /replay-preflight",
        f"COPY --from=build --chown=1654:1654 /replay-preflight/ {IMAGE_TOOL_DIRECTORY}",
        f"COPY --chown=1654:1654 {MANIFEST_PATH.as_posix()} {IMAGE_MANIFEST_PATH}",
        "find /opt/coding-agent -type f -exec chmod 0444 {} +",
    )
    for fragment in required:
        require(source, fragment, context)
    require_before(source, f"dotnet restore {PROJECT_PATH}", f"dotnet publish {PROJECT_PATH}", context)
    require_before(source, f"dotnet publish {PROJECT_PATH}", "AS docker-cli", context)
    require_before(source, "/replay-preflight/", IMAGE_MANIFEST_PATH, context)


def validate_workflow(root: Path) -> None:
    source = (root / ".github/workflows/production-ci.yml").read_text(encoding="utf-8")
    context = "production CI replay preflight contract"
    required = (
        "- name: Publish replay contract preflight tool",
        f"dotnet publish {PROJECT_PATH}",
        f"--output {ARTIFACT_DIRECTORY}",
        MANIFEST_PATH.as_posix(),
        f"{ARTIFACT_DIRECTORY}/manifests/coding-agent-worker-v1.json",
        f"sha256sum {ARTIFACT_DIRECTORY}/manifests/coding-agent-worker-v1.json",
        f"dotnet {ARTIFACT_DIRECTORY}/CodingAgent.ReplayContractPreflight.dll --help",
        'CODING_AGENT_REQUIRE_SQL_TESTS: "true"',
        "dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo",
        "python3 tools/ci/validate_replay_contract_preflight.py .",
        "- name: Verify replay preflight in the exact production image",
        "docker run --rm --network none --read-only",
        f"{IMAGE_TOOL_DIRECTORY}CodingAgent.ReplayContractPreflight.dll",
        IMAGE_MANIFEST_PATH,
        "cmp --silent",
        f"{ARTIFACT_DIRECTORY}/image-manifest.json",
        "            artifacts/developer-session-result-preflight/\n"
        "            artifacts/developer-session-cleanup-preflight/\n"
        "            artifacts/replay-contract-preflight/\n"
        "            artifacts/docker-acceptance/",
    )
    for fragment in required:
        require(source, fragment, context)
    require_count(source, "- name: Publish replay contract preflight tool", 1, context)
    require_count(source, "- name: Verify replay preflight in the exact production image", 1, context)
    require_before(source, "Build release with warnings as errors", "Publish replay contract preflight tool", context)
    require_before(source, "Publish replay contract preflight tool", "Run all tests with mandatory SQL integration", context)
    require_before(source, "Build production image", "Verify replay preflight in the exact production image", context)
    require_before(source, "Verify replay preflight in the exact production image", "Scan production image", context)
    require_before(source, "Validate replay contract preflight production contract", "Build production image", context)


def validate_solution(root: Path) -> None:
    solution = (root / "CodingAgent.slnx").read_text(encoding="utf-8")
    require(solution, PROJECT_PATH, "solution replay preflight contract")


def validate_sql_source(root: Path) -> None:
    source = (root / SOURCE_PATH).read_text(encoding="utf-8")
    query = extract_query(source)
    context = "replay preflight aggregate SQL"
    required = (
        "FROM agent.AgentRunAttempts AS run_record",
        "LEFT JOIN agent.AgentJobs AS job_record",
        "ON job_record.JobId = run_record.JobId",
        "job_record.DeploymentRouteSchemaVersion",
        "job_record.DeploymentRouteSha256 COLLATE Latin1_General_100_BIN2 AS DeploymentRouteSha256",
        """WHERE run_record.Status = 0
           OR run_record.Status NOT BETWEEN 0 AND 4""",
        "FROM agent.AgentNodeExecutions AS node_record",
        "LEFT JOIN agent.AgentRunAttempts AS run_record",
        """WHERE node_record.Status IN (0, 1)
           OR node_record.Status NOT BETWEEN 0 AND 5""",
        "FROM agent.AgentActionOperations AS operation_record",
        "LEFT JOIN agent.AgentNodeExecutions AS node_record",
        "LEFT JOIN agent.AgentRunAttempts AS run_record",
        "OUTER APPLY",
        "FROM agent.AgentActionObservations AS observation_row",
        "WHERE observation_row.OperationId = operation_record.OperationId",
        """WHERE operation_record.Status IN (0, 1, 2)
           OR operation_record.Status NOT BETWEEN 0 AND 5""",
        "FROM agent.AgentLlmOperations AS llm_record",
        "LEFT JOIN agent.AgentRunAttempts AS run_record",
        "ON run_record.RunAttemptId = llm_record.RunAttemptId",
        "llm_record.ActionType COLLATE Latin1_General_100_BIN2 AS ActionType",
        "llm_record.HandlerVersion COLLATE Latin1_General_100_BIN2 AS HandlerVersion",
        "llm_record.ResponseContractId COLLATE Latin1_General_100_BIN2 AS ResponseContractId",
        "llm_record.ResponseContractVersion",
        "llm_record.ParserVersion COLLATE Latin1_General_100_BIN2 AS ParserVersion",
        "llm_record.ValidatorVersion COLLATE Latin1_General_100_BIN2 AS ValidatorVersion",
        """WHERE llm_record.Status IN (0, 1, 2, 3)
           OR llm_record.Status NOT BETWEEN 0 AND 5""",
        "FROM agent.AgentDeveloperSessionCheckpoints AS session_checkpoint",
        "INNER JOIN agent.AgentRunAttempts AS run_record",
        "ON run_record.RunAttemptId = session_checkpoint.RunAttemptId",
        "CROSS APPLY",
        """WHERE session_checkpoint.State IN (0, 1)
          AND (run_record.Status = 0 OR run_record.Status NOT BETWEEN 0 AND 4)""",
        "COLLATE Latin1_General_100_BIN2",
        "COUNT_BIG(*) AS RecordCount",
        "COUNT_BIG(*) AS ObservationCount",
        "CONVERT(bit, CASE WHEN operation_record.ExternalIdentity IS NULL THEN 0 ELSE 1 END)",
        "operation_record.ExpectedReceiptSchemaVersion",
    )
    for fragment in required:
        require(query, fragment, context)
    require_count(query, "COUNT_BIG(*)", 6, context)
    require_count(query, "LEFT JOIN", 5, context)
    require_count(query, "INNER JOIN", 1, context)
    require_count(query, "OUTER APPLY", 1, context)
    require_count(query, "CROSS APPLY", 1, context)
    require_count(query, "operation_record.ExternalIdentity", 2, context)
    require_count(query, "operation_record.ExpectedReceiptSchemaVersion", 2, context)
    require_count(query, "operation_record.PreparedWriterArtifactSchemaVersion", 2, context)
    require_count(query, "operation_record.PreparedWriterArtifactSha256", 2, context)
    require_count(query, "operation_record.DispatchWriterArtifactSchemaVersion", 2, context)
    require_count(query, "operation_record.DispatchWriterArtifactSha256", 2, context)
    require_count(query, "observation_row.WriterArtifactSchemaVersion", 8, context)
    require_count(query, "observation_row.WriterArtifactSha256", 9, context)
    require_count(query, "run_record.WriterArtifactSchemaVersion", 8, context)
    require_count(query, "run_record.WriterArtifactSha256", 8, context)
    require_count(query, "job_record.DeploymentRouteSchemaVersion", 2, context)
    require_count(query, "job_record.DeploymentRouteSha256", 2, context)
    require_count(
        query,
        "job_record.DeploymentRouteSha256 COLLATE Latin1_General_100_BIN2 AS DeploymentRouteSha256",
        1,
        context,
    )
    require_count(
        query,
        "run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2 AS WriterArtifactSha256",
        4,
        context,
    )
    llm_column_counts = {
        "llm_record.Status": 4,
        "llm_record.ActionType": 2,
        "llm_record.HandlerVersion": 2,
        "llm_record.ResponseContractId": 2,
        "llm_record.ResponseContractVersion": 2,
        "llm_record.ParserVersion": 2,
        "llm_record.ValidatorVersion": 2,
    }
    for fragment, expected in llm_column_counts.items():
        require_count(query, fragment, expected, context)
    command_column_counts = {
        "operation_record.CommandExecutionContractSchemaVersion": 8,
        "operation_record.CommandEnvironmentSchemaVersion": 5,
        "operation_record.CommandEnvironmentSha256": 6,
        "operation_record.CommandExecutionBackend": 5,
        "operation_record.CommandEnvironmentDescriptorContractId": 5,
        "operation_record.CommandBackendContractId": 5,
        "operation_record.CommandLifecycleContractId": 5,
        "operation_record.CommandCaptureContractId": 5,
        "operation_record.CommandRoutingContractId": 5,
        "operation_record.CommandToolContractId": 5,
        "operation_record.CommandTargetEnvironmentSchemaVersion": 8,
        "operation_record.CommandTargetEnvironmentDescriptorContractId": 8,
        "operation_record.CommandTargetEnvironmentSha256": 11,
        "operation_record.CommandToolArtifactSchemaVersion": 2,
        "operation_record.CommandToolArtifactSha256": 2,
    }
    for fragment, expected in command_column_counts.items():
        require_count(query, fragment, expected, context)
    for fragment in (
        "MissingCommandExecutionContractCount",
        "PartialCommandExecutionContractCount",
        "InvalidCommandEnvironmentDigestCount",
        "MissingCommandTargetEnvironmentContractCount",
        "PartialCommandTargetEnvironmentContractCount",
        "InvalidCommandTargetEnvironmentContractCount",
        "CommandTargetEnvironmentMismatchCount",
        "@TargetCommandExecutionContractSchemaVersion",
        "@TargetCommandEnvironmentSchemaVersion",
        "@TargetCommandEnvironmentDescriptorContractId",
        "@TargetCommandEnvironmentSha256",
    ):
        require(query, fragment, context)
    for alias in (
        "AS MissingCommandTargetEnvironmentContractCount",
        "AS PartialCommandTargetEnvironmentContractCount",
        "AS InvalidCommandTargetEnvironmentContractCount",
        "AS CommandTargetEnvironmentMismatchCount",
    ):
        require(query, alias, context)
    reject(query, "AS CommandEnvironmentSha256", context)
    reject(query, "AS CommandTargetEnvironmentSha256", context)
    require(
        query,
        """operation_record.ActionType COLLATE Latin1_General_100_BIN2 <> 'process/command'
                    AND (
                        operation_record.CommandTargetEnvironmentSchemaVersion IS NOT NULL OR
                        operation_record.CommandTargetEnvironmentDescriptorContractId IS NOT NULL OR
                        operation_record.CommandTargetEnvironmentSha256 IS NOT NULL
                    )""",
        context,
    )

    result_sets = [
        result_set.strip()
        for result_set in query.split(";")
        if result_set.strip()
    ]
    if len(result_sets) != 5:
        fail(f"{context} must expose exactly five result sets; observed {len(result_sets)}.")
    for result_set in result_sets[:4]:
        require(result_set, "GROUP BY", context)
    action_grouping = result_sets[2].rsplit("GROUP BY", 1)[-1]
    reject(action_grouping, "operation_record.CommandEnvironmentSha256", context)
    reject(action_grouping, "operation_record.CommandTargetEnvironmentSha256", context)
    require(action_grouping, "operation_record.CommandToolArtifactSchemaVersion", context)
    require(action_grouping, "operation_record.CommandToolArtifactSha256", context)

    llm_result = result_sets[3]
    llm_projection = llm_result.split("FROM", 1)[0]
    llm_grouping = llm_result.rsplit("GROUP BY", 1)[-1]
    for fragment in (
        "llm_record.Status AS OperationStatus",
        "llm_record.ActionType COLLATE Latin1_General_100_BIN2 AS ActionType",
        "llm_record.HandlerVersion COLLATE Latin1_General_100_BIN2 AS HandlerVersion",
        "llm_record.ResponseContractId COLLATE Latin1_General_100_BIN2 AS ResponseContractId",
        "llm_record.ResponseContractVersion",
        "llm_record.ParserVersion COLLATE Latin1_General_100_BIN2 AS ParserVersion",
        "llm_record.ValidatorVersion COLLATE Latin1_General_100_BIN2 AS ValidatorVersion",
        "COUNT_BIG(*) AS RecordCount",
    ):
        require(llm_projection, fragment, context)
    for fragment in (
        "llm_record.Status",
        "llm_record.ActionType COLLATE Latin1_General_100_BIN2",
        "llm_record.HandlerVersion COLLATE Latin1_General_100_BIN2",
        "llm_record.ResponseContractId COLLATE Latin1_General_100_BIN2",
        "llm_record.ResponseContractVersion",
        "llm_record.ParserVersion COLLATE Latin1_General_100_BIN2",
        "llm_record.ValidatorVersion COLLATE Latin1_General_100_BIN2",
    ):
        require(llm_grouping, fragment, context)
    for forbidden in (
        "OperationId",
        "NodeKey",
        "ActionKey",
        "SystemPrompt",
        "UserPrompt",
        "ParsedResponse",
        "ModelRoute",
        "Payload",
    ):
        reject(llm_result, forbidden, context)

    tool_session_result = result_sets[4]
    reject(tool_session_result, "GROUP BY", context)
    tool_session_projection = tool_session_result.split("FROM", 1)[0]
    reject(tool_session_projection, "session_checkpoint.", context)
    reject(tool_session_projection, "ToolCatalogSha256", context)
    require_count(tool_session_projection, "COUNT_BIG", 5, context)
    normalized_projection = " ".join(tool_session_projection.split())
    tool_session_aggregates = (
        "COUNT_BIG(*) AS RecordCount",
        "COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 0 THEN 1 END) AS MissingDeveloperToolSessionContractCount",
        "COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 1 THEN 1 END) AS PartialDeveloperToolSessionContractCount",
        "COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 2 THEN 1 END) AS InvalidDeveloperToolSessionContractCount",
        "COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 3 THEN 1 END) AS UnsupportedDeveloperToolSessionContractCount",
    )
    for fragment in tool_session_aggregates:
        require(normalized_projection, fragment, context)
    for first, second in zip(tool_session_aggregates, tool_session_aggregates[1:]):
        require_before(normalized_projection, first, second, context)

    normalized_tool_session_result = " ".join(tool_session_result.split())
    classification_branches = (
        "WHEN session_checkpoint.ToolSessionContractSchemaVersion IS NULL AND session_checkpoint.ToolSessionProtocolId IS NULL AND session_checkpoint.ToolSessionProviderId IS NULL AND session_checkpoint.ToolCatalogSha256 IS NULL THEN 0",
        "WHEN session_checkpoint.ToolSessionContractSchemaVersion IS NULL OR session_checkpoint.ToolSessionProtocolId IS NULL OR session_checkpoint.ToolSessionProviderId IS NULL OR session_checkpoint.ToolCatalogSha256 IS NULL THEN 1",
        "WHEN session_checkpoint.ToolSessionContractSchemaVersion <= 0 OR DATALENGTH(session_checkpoint.ToolSessionProtocolId) = 0 OR session_checkpoint.ToolSessionProtocolId COLLATE Latin1_General_100_BIN2 LIKE '%[^-a-z0-9._/]%' OR DATALENGTH(session_checkpoint.ToolSessionProviderId) = 0 OR session_checkpoint.ToolSessionProviderId COLLATE Latin1_General_100_BIN2 LIKE '%[^-a-z0-9._/]%' OR DATALENGTH(session_checkpoint.ToolCatalogSha256) <> 64 OR session_checkpoint.ToolCatalogSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%' THEN 2",
        "WHEN session_checkpoint.ToolSessionContractSchemaVersion <> @TargetToolSessionContractSchemaVersion OR session_checkpoint.ToolSessionProtocolId COLLATE Latin1_General_100_BIN2 <> @TargetToolSessionProtocolId OR session_checkpoint.ToolSessionProviderId COLLATE Latin1_General_100_BIN2 <> @TargetToolSessionProviderId OR session_checkpoint.ToolCatalogSha256 COLLATE Latin1_General_100_BIN2 <> @TargetToolCatalogSha256 THEN 3",
        "ELSE 4",
    )
    for fragment in classification_branches:
        require(normalized_tool_session_result, fragment, context)
    for first, second in zip(classification_branches, classification_branches[1:]):
        require_before(normalized_tool_session_result, first, second, context)
    require_count(tool_session_result, "SELECT CASE", 1, context)
    require_count(tool_session_result, "END AS ContractClassification", 1, context)
    require_count(tool_session_result, "toolSessionContract.ContractClassification", 4, context)
    tool_session_column_counts = {
        "session_checkpoint.ToolSessionContractSchemaVersion": 4,
        "session_checkpoint.ToolSessionProtocolId": 5,
        "session_checkpoint.ToolSessionProviderId": 5,
        "session_checkpoint.ToolCatalogSha256": 5,
    }
    for fragment, expected in tool_session_column_counts.items():
        require_count(tool_session_result, fragment, expected, context)

    require_count(query, "%[^-a-z0-9._/]%", 2, context)
    reject(query, "%[^a-z0-9._/-]%", context)
    require_count(query, "COLLATE Latin1_General_100_BIN2", 104, context)
    for forbidden in (
        "ReceiptJson",
        "NodeKey",
        "ActionKey",
        "InputHash",
        "OutputHash",
        "VerificationHash",
        "LeaseOwner",
        "FencingToken",
        "Payload",
        "SystemPrompt",
        "UserPrompt",
        "ParsedResponse",
        "ModelRoute",
        "CommandText",
        "SessionId",
        "ProviderEndpoint",
    ):
        reject(query, forbidden, context)
    for pattern in (
        r"\bTOP\b",
        r"\bOFFSET\b",
        r"\bFETCH\s+NEXT\b",
        r"\bLIMIT\b",
        r"(?m)^\s*operation\.OperationId\s*(?:AS|,)",
        r"(?m)^\s*run\.RunAttemptId\s*(?:AS|,)",
        r"(?m)^\s*node\.NodeExecutionId\s*(?:AS|,)",
        r"(?m)^\s*checkpoint\.ToolCatalogSha256\s*(?:AS|,)",
        r"(?m)^\s*checkpoint\.ToolSessionProtocolId\s*(?:AS|,)",
        r"(?m)^\s*checkpoint\.ToolSessionProviderId\s*(?:AS|,)",
    ):
        if re.search(pattern, query, flags=re.IGNORECASE):
            fail(f"{context} contains forbidden projection/truncation pattern: {pattern}")

    source_required = (
        "IsolationLevel.Serializable",
        "CommandBehavior.Default",
        "ApplicationIntent = ApplicationIntent.ReadOnly",
        "Pooling = false",
        "ConnectRetryCount = 0",
        "Enlist = false",
        "MultipleActiveResultSets = false",
        "MaximumAggregateGroupsPerResultSet",
        "ReplayContractScanFailureCode.ResultLimitExceeded",
        "public async Task<ReplayContractScanSnapshot> ReadAsync(\n        CommandTargetEnvironmentFingerprint targetEnvironment,",
        "CommandTargetEnvironmentContractProtocol.IsCurrent(targetEnvironment)",
        "ReplayContractScanFailureCode.SourceConfigurationInvalid",
        "var targetToolSessionContract = DeveloperToolSessionContractProtocol.Current;",
        '"@TargetToolSessionContractSchemaVersion"',
        '"@TargetToolSessionProtocolId"',
        '"@TargetToolSessionProviderId"',
        '"@TargetToolCatalogSha256"',
        "Value = targetToolSessionContract.SchemaVersion",
        "Value = targetToolSessionContract.ProtocolId",
        "Value = targetToolSessionContract.ProviderId",
        "Value = targetToolSessionContract.ToolCatalogSha256",
        '"@TargetCommandExecutionContractSchemaVersion"',
        '"@TargetCommandEnvironmentSchemaVersion"',
        '"@TargetCommandEnvironmentDescriptorContractId"',
        '"@TargetCommandEnvironmentSha256"',
        "Value = DurableCommandExecutionContractProtocol.CurrentSchemaVersion",
        "Value = targetEnvironment.SchemaVersion",
        "Value = targetEnvironment.DescriptorContractId",
        "Value = targetEnvironment.Sha256",
        "await ReadDeveloperToolSessionsAsync(",
        """return new ReplayContractScanSnapshot(
                runs,
                nodes,
                actions,
                developerToolSessions,
                llmOperations);""",
        """reader.GetInt64(9),
                    WriterArtifactSchemaVersion: GetNullableInt16(reader, 5),
                    WriterArtifactSha256: GetNullableString(reader, 6),
                    DeploymentRouteSchemaVersion: GetNullableInt16(reader, 7),
                    DeploymentRouteSha256: GetNullableString(reader, 8)""",
        """reader.GetInt64(11),
                    WriterArtifactSchemaVersion: GetNullableInt16(reader, 5),
                    WriterArtifactSha256: GetNullableString(reader, 6)""",
        """reader.GetInt64(59),
                    WriterArtifactSchemaVersion: GetNullableInt16(reader, 5),
                    WriterArtifactSha256: GetNullableString(reader, 6),
                    PreparedWriterArtifactSchemaVersion: GetNullableInt16(reader, 29),
                    PreparedWriterArtifactSha256: GetNullableString(reader, 30),
                    DispatchWriterArtifactSchemaVersion: GetNullableInt16(reader, 31),
                    DispatchWriterArtifactSha256: GetNullableString(reader, 32),
                    MinimumObservationWriterArtifactSchemaVersion: GetNullableInt16(reader, 33),
                    MaximumObservationWriterArtifactSchemaVersion: GetNullableInt16(reader, 34),
                    MinimumObservationWriterArtifactSha256: GetNullableString(reader, 35),
                    MaximumObservationWriterArtifactSha256: GetNullableString(reader, 36),
                    MissingObservationWriterArtifactIdentityCount: GetNullableInt64(reader, 37),
                    PartialObservationWriterArtifactIdentityCount: GetNullableInt64(reader, 38),
                    UnsupportedObservationWriterArtifactIdentitySchemaCount: GetNullableInt64(reader, 39),
                    InvalidObservationWriterArtifactIdentityDigestCount: GetNullableInt64(reader, 40),
                    CommandExecutionContractSchemaVersion: GetNullableInt16(reader, 41),
                    CommandEnvironmentSchemaVersion: GetNullableInt16(reader, 42),
                    CommandExecutionBackend: GetNullableString(reader, 43),
                    CommandEnvironmentDescriptorContractId: GetNullableString(reader, 44),
                    CommandBackendContractId: GetNullableString(reader, 45),
                    CommandLifecycleContractId: GetNullableString(reader, 46),
                    CommandCaptureContractId: GetNullableString(reader, 47),
                    CommandRoutingContractId: GetNullableString(reader, 48),
                    CommandToolContractId: GetNullableString(reader, 49),
                    CommandToolArtifactSchemaVersion: GetNullableInt16(reader, 50),
                    CommandToolArtifactSha256: GetNullableString(reader, 51),
                    MissingCommandExecutionContractCount: GetNullableInt64(reader, 52),
                    PartialCommandExecutionContractCount: GetNullableInt64(reader, 53),
                    InvalidCommandEnvironmentDigestCount: GetNullableInt64(reader, 54),
                    MissingCommandTargetEnvironmentContractCount: GetNullableInt64(reader, 55),
                    PartialCommandTargetEnvironmentContractCount: GetNullableInt64(reader, 56),
                    InvalidCommandTargetEnvironmentContractCount: GetNullableInt64(reader, 57),
                    CommandTargetEnvironmentMismatchCount: GetNullableInt64(reader, 58)))""",
    )
    for fragment in source_required:
        require(source, fragment, "replay preflight SQL record source")
    reject(
        source,
        "CommandBehavior.SequentialAccess",
        "replay preflight SQL record source",
    )
    require_count(
        source,
        "if (!await NextResultAsync(reader, cancellationToken))",
        4,
        "replay preflight SQL record source",
    )
    require_count(
        source,
        "if (await NextResultAsync(reader, cancellationToken))",
        1,
        "replay preflight SQL record source",
    )

    reader_start_marker = (
        "private static async Task<ReplayDeveloperToolSessionAggregateRecord> "
        "ReadDeveloperToolSessionsAsync("
    )
    reader_end_marker = "\n    private static async Task<bool> ReadAsync("
    reader_start = source.find(reader_start_marker)
    reader_end = source.find(reader_end_marker, reader_start)
    if reader_start < 0 or reader_end < 0:
        fail("replay preflight SQL record source is missing the Developer tool-session reader.")
    tool_session_reader = source[reader_start:reader_end]
    require(
        tool_session_reader,
        """record = new ReplayDeveloperToolSessionAggregateRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4));""",
        "replay preflight Developer tool-session reader ordinals",
    )
    require_count(
        tool_session_reader,
        "reader.GetInt64(",
        5,
        "replay preflight Developer tool-session reader ordinals",
    )
    require_count(
        tool_session_reader,
        "if (!await ReadAsync(reader, cancellationToken))",
        1,
        "replay preflight Developer tool-session singleton result shape",
    )
    require_count(
        tool_session_reader,
        "if (await ReadAsync(reader, cancellationToken))",
        1,
        "replay preflight Developer tool-session singleton result shape",
    )
    require_count(
        tool_session_reader,
        "ReplayContractScanFailureCode.InvalidSourceShape",
        3,
        "replay preflight Developer tool-session singleton result shape",
    )

def validate_persisted_expected_receipt_contract(root: Path) -> None:
    schema = (root / SQL_SCHEMA_PATH).read_text(encoding="utf-8")
    store = (root / DURABLE_STORE_PATH).read_text(encoding="utf-8")
    validator = (root / SCHEMA_VALIDATOR_PATH).read_text(encoding="utf-8")
    contracts = (root / CONTRACTS_PATH).read_text(encoding="utf-8")

    schema_context = "durable expected-receipt SQL schema"
    for fragment in (
        "ExpectedReceiptSchemaVersion smallint NULL",
        "IF COL_LENGTH(N'agent.AgentActionOperations', N'ExpectedReceiptSchemaVersion') IS NULL",
        "WHERE ExpectedReceiptSchemaVersion IS NOT NULL",
        "AND ExpectedReceiptSchemaVersion <= 0",
        "CK_AgentActionOperations_ExpectedReceiptSchemaVersion",
        "ExpectedReceiptSchemaVersion IS NULL OR ExpectedReceiptSchemaVersion > 0",
        "ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT",
    ):
        require(schema, fragment, schema_context)
    reject(schema, "ExpectedReceiptSchemaVersion smallint NOT NULL", schema_context)
    reject(schema, "ExpectedReceiptSchemaVersion smallint NULL DEFAULT", schema_context)
    require_count(schema, "ExpectedReceiptSchemaVersion smallint NULL", 2, schema_context)

    store_context = "durable expected-receipt runtime contract"
    for fragment in (
        "ExpectedReceiptSchemaVersion, PreparedWriterArtifactSchemaVersion,",
        "@WorkerVersion, @HandlerVersion, @SchemaVersion, @ExpectedReceiptSchemaVersion,",
        "Value = definition.ReceiptSchemaVersion",
        "operation.ExpectedReceiptSchemaVersion != definition.ReceiptSchemaVersion",
        "current.ExpectedReceiptSchemaVersion != receiptSchemaVersion",
        "AND o.ExpectedReceiptSchemaVersion = @ReceiptSchemaVersion",
        "does not contain a positive frozen expected receipt schema version",
        "o.ExpectedReceiptSchemaVersion",
    ):
        require(store, fragment, store_context)

    validator_context = "durable expected-receipt startup schema validator"
    for fragment in (
        'new("AgentActionOperations", "ExpectedReceiptSchemaVersion", "smallint", 2, 0, true)',
        '"CK_AgentActionOperations_ExpectedReceiptSchemaVersion"',
        '"expectedreceiptschemaversionisnullorexpectedreceiptschemaversion>0"',
    ):
        require(validator, fragment, validator_context)

    contracts_context = "replay expected-receipt issue-code contract"
    require(contracts, "MissingExpectedReceiptContract", contracts_context)
    require(contracts, "ExpectedReceiptContractMismatch", contracts_context)


def validate_writer_artifact_identity_contract(root: Path) -> None:
    schema = (root / SQL_SCHEMA_PATH).read_text(encoding="utf-8")
    validator = (root / SCHEMA_VALIDATOR_PATH).read_text(encoding="utf-8")
    protocol = (root / WRITER_IDENTITY_PROTOCOL_PATH).read_text(encoding="utf-8")
    calculator = (root / WRITER_IDENTITY_CALCULATOR_PATH).read_text(encoding="utf-8")
    provider = (root / WRITER_IDENTITY_PROVIDER_PATH).read_text(encoding="utf-8")
    compatibility_policy = (root / WRITER_COMPATIBILITY_POLICY_PATH).read_text(encoding="utf-8")
    compatibility_evaluation = (root / WRITER_COMPATIBILITY_EVALUATION_PATH).read_text(encoding="utf-8")
    compatibility_admission = (root / WRITER_COMPATIBILITY_ADMISSION_PATH).read_text(encoding="utf-8")
    compatibility_provider = (root / WRITER_COMPATIBILITY_POLICY_PROVIDER_PATH).read_text(encoding="utf-8")
    manager = (root / JOB_MANAGER_PATH).read_text(encoding="utf-8")
    models = (root / ACTION_JOURNAL_MODELS_PATH).read_text(encoding="utf-8")
    store = (root / DURABLE_STORE_PATH).read_text(encoding="utf-8")
    repository = (root / ACTION_JOURNAL_REPOSITORY_PATH).read_text(encoding="utf-8")
    program = (root / PROGRAM_PATH).read_text(encoding="utf-8")
    source = (root / SOURCE_PATH).read_text(encoding="utf-8")
    scanner = (root / SCANNER_PATH).read_text(encoding="utf-8")
    contracts = (root / CONTRACTS_PATH).read_text(encoding="utf-8")
    command = (root / COMMAND_PATH).read_text(encoding="utf-8")
    project = (root / PROJECT_PATH).read_text(encoding="utf-8")
    admission_loader = (root / ADMISSION_LOADER_PATH).read_text(encoding="utf-8")

    schema_context = "durable writer-artifact SQL schema"
    table_columns = {
        "AgentRunAttempts": (
            "WriterArtifactSchemaVersion smallint NULL",
            "WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
        ),
        "AgentActionOperations": (
            "PreparedWriterArtifactSchemaVersion smallint NULL",
            "PreparedWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
            "DispatchWriterArtifactSchemaVersion smallint NULL",
            "DispatchWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
        ),
        "AgentActionObservations": (
            "WriterArtifactSchemaVersion smallint NULL",
            "WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
        ),
    }
    identity_column_names = {
        "AgentRunAttempts": ("WriterArtifactSchemaVersion", "WriterArtifactSha256"),
        "AgentActionOperations": (
            "PreparedWriterArtifactSchemaVersion",
            "PreparedWriterArtifactSha256",
            "DispatchWriterArtifactSchemaVersion",
            "DispatchWriterArtifactSha256",
        ),
        "AgentActionObservations": ("WriterArtifactSchemaVersion", "WriterArtifactSha256"),
    }
    for table, columns in table_columns.items():
        table_body = extract_create_table(schema, table)
        for column in columns:
            require_count(table_body, column, 1, f"{schema_context} agent.{table} create table")
            reject(table_body, column.replace(" NULL", " NOT NULL"), schema_context)
            column_name = column.split(" ", 1)[0]
            require(
                schema,
                f"IF COL_LENGTH(N'agent.{table}', N'{column_name}') IS NULL",
                schema_context,
            )
            column_pattern = r"\s+".join(re.escape(part) for part in column.split())
            if re.search(
                rf"ALTER TABLE agent\.{re.escape(table)} ADD\s+{column_pattern}",
                schema,
                flags=re.IGNORECASE,
            ) is None:
                fail(
                    f"{schema_context} is missing the nullable migration for "
                    f"agent.{table}.{column_name}."
                )
            if re.search(
                rf"\b{re.escape(column_name)}\b[^\r\n,;]*\bDEFAULT\b",
                schema,
                flags=re.IGNORECASE,
            ):
                fail(f"{schema_context} must not manufacture {column_name} through a DEFAULT.")
        reject_writer_identity_backfill(
            schema,
            table,
            identity_column_names[table],
            schema_context,
        )

    constraint_specs = (
        (
            "AgentRunAttempts",
            "CK_AgentRunAttempts_WriterArtifactIdentity",
            "WriterArtifactSchemaVersion",
            "WriterArtifactSha256",
        ),
        (
            "AgentActionOperations",
            "CK_AgentActionOperations_PreparedWriterArtifactIdentity",
            "PreparedWriterArtifactSchemaVersion",
            "PreparedWriterArtifactSha256",
        ),
        (
            "AgentActionOperations",
            "CK_AgentActionOperations_DispatchWriterArtifactIdentity",
            "DispatchWriterArtifactSchemaVersion",
            "DispatchWriterArtifactSha256",
        ),
        (
            "AgentActionObservations",
            "CK_AgentActionObservations_WriterArtifactIdentity",
            "WriterArtifactSchemaVersion",
            "WriterArtifactSha256",
        ),
    )
    for table, constraint, schema_column, digest_column in constraint_specs:
        predicate = extract_checked_constraint(schema, table, constraint)
        for fragment in (
            f"{schema_column} IS NULL AND {digest_column} IS NULL",
            f"{schema_column} IS NOT NULL",
            f"{digest_column} IS NOT NULL",
            f"{schema_column} = 1",
            f"{digest_column} NOT LIKE '%[^0-9a-f]%'",
            "COLLATE Latin1_General_100_BIN2",
        ):
            require(predicate, fragment, f"{schema_context} {constraint}")
        require(schema, f"DROP CONSTRAINT {constraint}", schema_context)
        trusted_statements = re.findall(
            rf"ALTER TABLE agent\.{re.escape(table)} WITH CHECK CHECK CONSTRAINT\s+(.*?);",
            schema,
            flags=re.DOTALL | re.IGNORECASE,
        )
        if not any(constraint in statement for statement in trusted_statements):
            fail(
                f"{schema_context} must WITH CHECK CHECK trusted constraint "
                f"agent.{table}.{constraint}."
            )
    for fragment in (
        "THROW 51038",
        "THROW 51039",
        "THROW 51040",
    ):
        require(schema, fragment, schema_context)

    validator_context = "writer-artifact startup schema validator"
    for fragment in (
        'new("AgentRunAttempts", "WriterArtifactSchemaVersion", "smallint", 2, 0, true)',
        'new("AgentRunAttempts", "WriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2")',
        'new("AgentActionOperations", "PreparedWriterArtifactSchemaVersion", "smallint", 2, 0, true)',
        'new("AgentActionOperations", "PreparedWriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2")',
        'new("AgentActionOperations", "DispatchWriterArtifactSchemaVersion", "smallint", 2, 0, true)',
        'new("AgentActionOperations", "DispatchWriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2")',
        'new("AgentActionObservations", "WriterArtifactSchemaVersion", "smallint", 2, 0, true)',
        'new("AgentActionObservations", "WriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2")',
        'new("AgentRunAttempts", "CK_AgentRunAttempts_WriterArtifactIdentity", NormalizePredicate',
        'new("AgentActionOperations", "CK_AgentActionOperations_PreparedWriterArtifactIdentity", NormalizePredicate',
        'new("AgentActionOperations", "CK_AgentActionOperations_DispatchWriterArtifactIdentity", NormalizePredicate',
        'new("AgentActionObservations", "CK_AgentActionObservations_WriterArtifactIdentity", NormalizePredicate',
    ):
        require(validator, fragment, validator_context)

    protocol_context = "writer-artifact identity protocol"
    for fragment in (
        "public sealed record AgentWriterArtifactIdentity(short SchemaVersion, string Sha256);",
        "public const short CurrentSchemaVersion = 1;",
        "identity.SchemaVersion == CurrentSchemaVersion",
        "value is { Length: 64 }",
        "character is >= '0' and <= '9' or >= 'a' and <= 'f'",
    ):
        require(protocol, fragment, protocol_context)

    calculator_context = "shared content-addressed writer-artifact calculator"
    for fragment in (
        'Encoding.ASCII.GetBytes("coding-agent-writer-artifact/v1")',
        "public static AgentWriterArtifactIdentity Compute(string artifactRoot)",
        "IncrementalHash.CreateHash(HashAlgorithmName.SHA256)",
        "StrictUtf8.GetBytes(file.RelativePath)",
        "fileHash = SHA256.HashData(stream)",
        "AppendBytes(contentTree, relativePathBytes)",
        "AppendInt64(contentTree, before.Length)",
        "AppendBytes(contentTree, fileHash)",
        "EnsureSameTreeSnapshot(files, EnumerateFilesFailClosed(root))",
        "AppendInt32(contentTree, files.Count)",
        "AppendInt64(contentTree, totalBytes)",
        "StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath)",
        "if ((attributes & FileAttributes.ReparsePoint) != 0)",
        "if ((attributes & FileAttributes.Device) != 0)",
        "directory.LinkTarget is not null",
        "file.LinkTarget is not null",
        "Convert.ToHexString(contentTree.GetHashAndReset()).ToLowerInvariant()",
    ):
        require(calculator, fragment, calculator_context)
    reject(calculator, "Environment.GetEnvironmentVariable", calculator_context)
    reject(calculator, "Environment.GetEnvironmentVariables", calculator_context)

    provider_context = "API writer-artifact calculator binding"
    for fragment in (
        "() => AgentWriterArtifactIdentityCalculator.Compute(AppContext.BaseDirectory)",
        "AgentWriterArtifactIdentityCalculator.Compute(artifactRoot)",
    ):
        require(provider, fragment, provider_context)
    require_count(provider, "AgentWriterArtifactIdentityCalculator.Compute(", 2, provider_context)
    reject(provider, "Environment.GetEnvironmentVariable", provider_context)
    reject(provider, "Environment.GetEnvironmentVariables", provider_context)

    project_context = "replay preflight shared evaluator project reference"
    require(
        project,
        r'<ProjectReference Include="..\..\src\CodingAgent.Application\CodingAgent.Application.csproj" />',
        project_context,
    )

    evaluation_context = "structured writer-artifact compatibility decision"
    for fragment in (
        "public enum CompatibilityDecisionCode",
        "ExactIdentity",
        "ReviewedGrant",
        "InvalidSourceIdentity",
        "InvalidTargetIdentity",
        "InvalidPhase",
        "EvaluationTimeNotUtc",
        "ReviewedPolicyRequired",
        "PolicyTargetMismatch",
        "PolicyNotYetValid",
        "PolicyExpired",
        "GrantNotFound",
        "public sealed record CompatibilityEvaluationContext(",
        "public sealed record CompatibilityDecision",
        "internal CompatibilityDecision(CompatibilityDecisionCode code, Guid? policyId)",
        "Code = code;",
        "public CompatibilityDecisionCode Code { get; }",
        "public Guid? PolicyId { get; }",
        "public bool IsCompatible =>",
        "Code is CompatibilityDecisionCode.ExactIdentity or CompatibilityDecisionCode.ReviewedGrant;",
    ):
        require(compatibility_evaluation, fragment, evaluation_context)
    for forbidden in (
        "public CompatibilityDecision(bool",
        "bool isCompatible",
        "SourceSha256",
        "TargetSha256",
    ):
        reject(compatibility_evaluation, forbidden, evaluation_context)

    policy_context = "reviewed writer-artifact compatibility policy"
    for fragment in (
        'public const string CurrentSchemaVersion =',
        '"coding-agent-writer-artifact-compatibility-policy/v1"',
        "public const int MaximumPolicyBytes = 1024 * 1024;",
        "public const int MaximumGrants = 256;",
        "public const int MaximumLimitations = 64;",
        "TimeSpan.FromDays(31)",
        "PropertyNameCaseInsensitive = false",
        "PropertyNamingPolicy = JsonNamingPolicy.CamelCase",
        "UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow",
        "public static AgentWriterArtifactCompatibilityPolicy ExactMatchOnly",
        "public long? PolicySequence { get; }",
        "document.PolicySequence <= 0",
        "internal static void VerifyContentAddress(",
        "internal static AgentWriterArtifactCompatibilityPolicy LoadVerified(",
        "public CompatibilityDecision Evaluate(CompatibilityEvaluationContext context)",
        "Decision(CompatibilityDecisionCode.InvalidSourceIdentity)",
        "Decision(CompatibilityDecisionCode.InvalidTargetIdentity)",
        "Decision(CompatibilityDecisionCode.InvalidPhase)",
        "Decision(CompatibilityDecisionCode.EvaluationTimeNotUtc)",
        "Decision(CompatibilityDecisionCode.ExactIdentity, includePolicyId: false)",
        "Decision(CompatibilityDecisionCode.ReviewedPolicyRequired)",
        "Decision(CompatibilityDecisionCode.PolicyTargetMismatch)",
        "Decision(CompatibilityDecisionCode.PolicyNotYetValid)",
        "Decision(CompatibilityDecisionCode.PolicyExpired)",
        "context.EvaluatedAtUtc > validUntilUtc",
        "Decision(CompatibilityDecisionCode.GrantNotFound)",
        "Decision(CompatibilityDecisionCode.ReviewedGrant)",
        "context.EvaluatedAtUtc.Offset != TimeSpan.Zero",
        "nowUtc < document.ValidFromUtc",
        "nowUtc > document.ValidUntilUtc",
        "_grants.Contains(new GrantKey(source, target, context.Phase))",
        "policyBytes.Length is <= 0 or > MaximumPolicyBytes",
        "AgentWriterArtifactIdentityProtocol.IsCanonicalSha256(expectedPolicySha256)",
        "Convert.FromHexString(expectedPolicySha256)",
        "SHA256.HashData(policyBytes)",
        "CryptographicOperations.FixedTimeEquals(expectedDigest, actualDigest)",
        "AllowTrailingCommas = false",
        "CommentHandling = JsonCommentHandling.Disallow",
        "MaxDepth = 16",
        "EnsureNoDuplicateProperties(json.RootElement);",
        "document.ValidUntilUtc - document.ValidFromUtc > MaximumPolicyLifetime",
        "document.Grants is not { Count: > 0 and <= MaximumGrants }",
        "document.Limitations.Count > MaximumLimitations",
        "grant.Phases is not { Count: > 0 and <= 4 }",
        "source == target",
        "target != currentTarget",
        "var phases = new HashSet<AgentWriterArtifactPhase>();",
        "!phases.Add(phase)",
        "!grants.Add(new GrantKey(source, target, phase))",
        '"run-attempt" => AgentWriterArtifactPhase.RunAttempt',
        '"prepare" => AgentWriterArtifactPhase.Prepare',
        '"dispatch" => AgentWriterArtifactPhase.Dispatch',
        '"observation" => AgentWriterArtifactPhase.Observation',
        "new HashSet<string>(StringComparer.Ordinal)",
        "AgentWriterArtifactCompatibilityPolicyFailureCode.DuplicateJsonProperty",
    ):
        require(compatibility_policy, fragment, policy_context)
    reject(
        compatibility_policy,
        "_grants.Contains(new GrantKey(target, source, phase))",
        policy_context,
    )
    reject(
        compatibility_policy,
        "_grants.Contains(new GrantKey(target, source, context.Phase))",
        policy_context,
    )
    reject(compatibility_policy, "JsonUnmappedMemberHandling.Skip", policy_context)
    reject(compatibility_policy, "AllowTrailingCommas = true", policy_context)
    reject(compatibility_policy, "JsonCommentHandling.Skip", policy_context)
    reject(compatibility_policy, "public bool IsCompatible(", policy_context)
    reject(compatibility_policy, "if (source == target) return true;", policy_context)
    require_count(
        compatibility_policy,
        "new GrantKey(source, target, phase)",
        1,
        policy_context,
    )
    require_count(
        compatibility_policy,
        "new GrantKey(source, target, context.Phase)",
        1,
        policy_context,
    )

    trust_context = "writer-artifact detached-signature trust admission"
    for fragment in (
        '"coding-agent-writer-artifact-compatibility-signature/v1"',
        '"coding-agent-writer-artifact-compatibility-trust-bundle/v1"',
        'public const string Algorithm = "ecdsa-p256-sha256-p1363";',
        '"CODING-AGENT-WRITER-ARTIFACT-COMPATIBILITY-SIGNATURE-V1"u8',
        "CreateSignatureInput(",
        "WriteField(writer, Domain);",
        "AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion",
        "WriteField(writer, Encoding.ASCII.GetBytes(keyId));",
        "WriteField(writer, exactPolicyBytes);",
        "SHA256.HashData(subjectPublicKeyInfo)",
        "UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow",
        "MaximumSignatureEnvelopeBytes = 16 * 1024",
        "MaximumTrustBundleBytes = 256 * 1024",
        "AgentWriterArtifactCompatibilityPolicy.VerifyContentAddress(",
        "InvalidPinnedTrustBundleDigest",
        "TrustBundleDigestMismatch",
        "CryptographicOperations.FixedTimeEquals(expectedTrustDigest, actualTrustDigest)",
        "DuplicateSignatureProperty",
        "DuplicateTrustBundleProperty",
        "UnsupportedSignatureAlgorithm",
        "UnknownKeyId",
        "KeyNotYetValid",
        "KeyExpired",
        "KeyRevoked",
        "PolicyRevoked",
        "SignatureInvalid",
        "PolicySequenceBelowMinimum",
        "TrustBundleSequenceBelowMinimum",
        """if (trustedKey.RevokedAtUtc is DateTimeOffset revokedAtUtc && nowUtc >= revokedAtUtc)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.KeyRevoked);""",
        """var effectiveMinimumPolicySequence = Math.Max(
            minimumPolicySequence,
            trustBundle.MinimumPolicySequence);""",
        "if (policy.PolicySequence < effectiveMinimumPolicySequence)",
        "bundle.BundleSequence < minimumTrustBundleSequence",
        "trustBundle.RevokedPolicyIds!.Contains(policy.PolicyId!.Value)",
        "ECDsa.Create()",
        "ImportSubjectPublicKeyInfo(publicKeyBytes, out var bytesRead)",
        'private const string P256Oid = "1.2.840.10045.3.1.7";',
        "HashAlgorithmName.SHA256",
        "DSASignatureFormat.IeeeP1363FixedFieldConcatenation",
        "key.VerifyData(",
        "EnsureNoDuplicateProperties(",
        "Convert.ToBase64String(bytes), value",
    ):
        require(compatibility_admission, fragment, trust_context)
    for forbidden in (
        "ImportPkcs8PrivateKey",
        "ImportECPrivateKey",
        "ExportECPrivateKey",
        "ExportPkcs8PrivateKey",
        "SignData(",
        "HMACSHA256",
        "exception.Message",
    ):
        reject(compatibility_admission, forbidden, trust_context)
    reject(
        compatibility_policy,
        "public static AgentWriterArtifactCompatibilityPolicy Load(",
        trust_context,
    )

    policy_provider_context = "writer-artifact compatibility policy provider"
    for fragment in (
        'public const string SectionName = "AgentWriterArtifactCompatibility";',
        'public const string PolicyPathKey = SectionName + ":PolicyPath";',
        'public const string PolicySha256Key = SectionName + ":PolicySha256";',
        'public const string SignaturePathKey = SectionName + ":SignaturePath";',
        'public const string TrustBundlePathKey = SectionName + ":TrustBundlePath";',
        'public const string TrustBundleSha256Key = SectionName + ":TrustBundleSha256";',
        'public const string MinimumPolicySequenceKey = SectionName + ":MinimumPolicySequence";',
        'SectionName + ":MinimumTrustBundleSequence"',
        "if (configuredCount == 0)",
        "return AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly;",
        "if (configuredCount != configured.Length)",
        "minimumPolicySequence <= 0",
        "minimumTrustBundleSequence <= 0",
        "Path.IsPathFullyQualified(policyPath)",
        "Path.IsPathFullyQualified(signaturePath)",
        "Path.IsPathFullyQualified(trustBundlePath)",
        "ReadStableFile(",
        "AgentWriterArtifactCompatibilityPolicy.MaximumPolicyBytes",
        "AgentWriterArtifactCompatibilitySignatureProtocol.MaximumSignatureEnvelopeBytes",
        "AgentWriterArtifactCompatibilitySignatureProtocol.MaximumTrustBundleBytes",
        "FileMode.Open",
        "FileAccess.Read",
        "FileShare.Read",
        "FileOptions.SequentialScan",
        "stream.ReadExactly(bytes);",
        "if (stream.ReadByte() != -1)",
        "CryptographicOperations.FixedTimeEquals(",
        "SHA256.HashData(first)",
        "SHA256.HashData(second)",
        "AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(",
        "minimumPolicySequence",
        "minimumTrustBundleSequence",
        "catch (AgentWriterArtifactCompatibilityTrustException exception)",
        "exception.FailureCode",
        "if (!File.Exists(path))",
        "(current.Attributes & FileAttributes.ReparsePoint) != 0",
        "(directory.Attributes & FileAttributes.ReparsePoint) != 0",
    ):
        require(compatibility_provider, fragment, policy_provider_context)
    for fragment in (
        "exception.Message",
        '"{path}"',
        '"{policyPath}"',
        '"{policySha256}"',
        '"{signaturePath}"',
        '"{trustBundlePath}"',
        '"{trustBundleSha256}"',
    ):
        reject(compatibility_provider, fragment, policy_provider_context)

    runtime_context = "durable writer-artifact runtime contract"
    for fragment in (
        "short? WriterArtifactSchemaVersion = null",
        "string? WriterArtifactSha256 = null",
    ):
        require(models, fragment, runtime_context)
    for fragment in (
        "_writerArtifactIdentity = writerArtifactIdentity ?? AgentWriterArtifactIdentityProvider.Shared;",
        "AgentWriterArtifactIdentityProtocol.IsValid(_writerArtifactIdentity)",
        "WriterArtifactSchemaVersion: _writerArtifactIdentity.SchemaVersion",
        "WriterArtifactSha256: _writerArtifactIdentity.Sha256",
    ):
        require(manager, fragment, runtime_context)

    program_policy_registration = """builder.Services.AddSingleton(sp =>
    AgentWriterArtifactCompatibilityPolicyProvider.Load(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<AgentWriterArtifactIdentity>(),
        sp.GetRequiredService<TimeProvider>().GetUtcNow()));"""
    repository_runtime_dependencies = """            sp.GetRequiredService<AgentWriterArtifactCompatibilityPolicy>(),
            sp.GetRequiredService<TimeProvider>(),
            validateRuntimePermissions: true));"""
    durable_store_runtime_dependencies = """            sp.GetRequiredService<AgentWriterArtifactCompatibilityPolicy>(),
            sp.GetRequiredService<TimeProvider>())));"""
    for fragment in (
        "builder.Services.TryAddSingleton<TimeProvider>(TimeProvider.System);",
        "builder.Services.AddSingleton(_ => AgentWriterArtifactIdentityProvider.Shared);",
        program_policy_registration,
    ):
        require(program, fragment, runtime_context)
    require_count(program, "sp.GetRequiredService<AgentWriterArtifactIdentity>()", 4, runtime_context)
    require_count(program, "sp.GetRequiredService<AgentWriterArtifactCompatibilityPolicy>()", 2, runtime_context)
    for fragment in (
        repository_runtime_dependencies,
        durable_store_runtime_dependencies,
    ):
        require(program, fragment, runtime_context)

    for fragment in (
        "AgentWriterArtifactIdentity writerArtifactIdentity,",
        "AgentWriterArtifactCompatibilityPolicy writerArtifactCompatibilityPolicy,",
        "TimeProvider timeProvider) : IDurableOperationStore",
        "AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,",
        "TimeProvider.System)",
        "writerArtifactCompatibilityPolicy ?? throw new ArgumentNullException(nameof(writerArtifactCompatibilityPolicy))",
        "timeProvider ?? throw new ArgumentNullException(nameof(timeProvider))",
        "@PreparedWriterArtifactSchemaVersion, @PreparedWriterArtifactSha256, NULL, NULL,",
        'AddWriterArtifactIdentity(command, "Prepared", _writerArtifactIdentity);',
        "DispatchWriterArtifactSchemaVersion = @DispatchWriterArtifactSchemaVersion",
        "DispatchWriterArtifactSha256 = @DispatchWriterArtifactSha256",
        'AddWriterArtifactIdentity(update, "Dispatch", _writerArtifactIdentity);',
        "WriterArtifactSchemaVersion, WriterArtifactSha256, CapturedAt",
        "@ObservationWriterArtifactSchemaVersion, @ObservationWriterArtifactSha256, @Now",
        'AddWriterArtifactIdentity(command, "Observation", _writerArtifactIdentity);',
        "EnsureWriterArtifactCompatibility(operation);",
        "private async Task ValidateLeaseAndAttemptAsync(",
        "SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
        "EnsureRunAttemptWriterArtifactCompatibility(",
        "AgentWriterArtifactPhase.RunAttempt",
        "_writerArtifactCompatibilityPolicy.Evaluate(",
        "new CompatibilityEvaluationContext(",
        "decision.IsCompatible",
        "decision.Code",
        "AgentWriterArtifactPhase.Prepare",
        "AgentWriterArtifactPhase.Dispatch",
        "AgentWriterArtifactPhase.Observation",
        "writer-artifact compatibility was denied: {decision.Code}",
        "requireWriterArtifactCompatibility: false",
        "ToSnapshot(current, requireWriterArtifactCompatibility: false);",
        "if (!requireWriterArtifactCompatibility)",
    ):
        require(store, fragment, runtime_context)
    require_count(store, "_writerArtifactCompatibilityPolicy.Evaluate(", 2, runtime_context)
    require_count(store, "new CompatibilityEvaluationContext(", 2, runtime_context)
    require_count(store, "decision.IsCompatible", 2, runtime_context)
    require_count(store, "decision.Code", 2, runtime_context)
    require_count(store, "AgentWriterArtifactPhase.RunAttempt", 1, runtime_context)
    require_count(store, "AgentWriterArtifactPhase.Prepare", 1, runtime_context)
    require_count(store, "AgentWriterArtifactPhase.Dispatch", 1, runtime_context)
    require_count(store, "AgentWriterArtifactPhase.Observation", 1, runtime_context)
    require_count(store, "_timeProvider.GetUtcNow()", 2, runtime_context)
    require_count(store, "ValidateLeaseAndAttemptAsync(", 6, runtime_context)
    require_count(store, "requireWriterArtifactCompatibility: true", 7, runtime_context)
    require_count(store, "requireWriterArtifactCompatibility: false", 3, runtime_context)
    require_count(
        store,
        "SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
        1,
        runtime_context,
    )

    for fragment in (
        "AgentWriterArtifactIdentity writerArtifactIdentity,",
        "AgentWriterArtifactCompatibilityPolicy writerArtifactCompatibilityPolicy,",
        "TimeProvider timeProvider,",
        "AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,",
        "TimeProvider.System,",
        "_writerArtifactCompatibilityPolicy = writerArtifactCompatibilityPolicy",
        "_timeProvider = timeProvider",
        "EnsureRunAttemptDefinitionUsesCurrentWriterArtifact(definition);",
        "if (supplied != _writerArtifactIdentity)",
        "Value = _writerArtifactIdentity.SchemaVersion",
        "Value = _writerArtifactIdentity.Sha256",
        "EnsureRunAttemptWriterArtifactCompatibility(existing);",
        "private void EnsureRunAttemptWriterArtifactCompatibility(PersistedRunAttempt runAttempt)",
        "_writerArtifactCompatibilityPolicy.Evaluate(",
        "new CompatibilityEvaluationContext(",
        "decision.IsCompatible",
        "decision.Code",
        "AgentWriterArtifactPhase.RunAttempt",
        "EnsureRunAttemptWriterArtifactCompatibility(current);",
        "if (finalization.TargetStatus != RunAttemptStatus.ManualRecovery)",
        "if (transition.TargetStatus != RunAttemptStatus.ManualRecovery)",
        "ValidateNodeRunAttemptWriterArtifact",
        "ValidateActionNodeRunAttemptWriterArtifact",
        "ValidateActionOperationRunAttemptWriterArtifact",
        "private async Task ValidateChildMutationRunAttemptWriterArtifactAsync(",
        "SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
        "var requireWriterArtifactCompatibility =",
        "transition.TargetStatus != ActionOperationStatus.ManualRecovery;",
        "EnsureOperationWriterArtifactCompatibility(current, requireWriterArtifactCompatibility);",
        "if (!requireWriterArtifactCompatibility)",
        "PreparedWriterArtifactSchemaVersion, PreparedWriterArtifactSha256,",
        "DispatchWriterArtifactSchemaVersion, DispatchWriterArtifactSha256,",
        "@PreparedWriterArtifactSchemaVersion, @PreparedWriterArtifactSha256, NULL, NULL,",
        'AddWriterArtifactIdentity(insert, "Prepared", _writerArtifactIdentity);',
        "WHEN @TargetStatus = 1 THEN @DispatchWriterArtifactSchemaVersion",
        "WHEN @TargetStatus = 1 THEN @DispatchWriterArtifactSha256",
        'AddWriterArtifactIdentity(update, "Dispatch", _writerArtifactIdentity);',
        "private void EnsureWriterArtifactCompatibility(",
        "AgentWriterArtifactPhase.Prepare",
        "AgentWriterArtifactPhase.Dispatch",
        "_timeProvider.GetUtcNow()",
        "writer-artifact compatibility was denied: {decision.Code}",
    ):
        require(repository, fragment, runtime_context)
    require_count(repository, "_writerArtifactCompatibilityPolicy.Evaluate(", 2, runtime_context)
    require_count(repository, "new CompatibilityEvaluationContext(", 2, runtime_context)
    require_count(repository, "decision.IsCompatible", 2, runtime_context)
    require_count(repository, "decision.Code", 2, runtime_context)
    require_count(repository, "AgentWriterArtifactPhase.RunAttempt", 1, runtime_context)
    require_count(repository, "AgentWriterArtifactPhase.Prepare", 1, runtime_context)
    require_count(repository, "AgentWriterArtifactPhase.Dispatch", 1, runtime_context)
    require_count(repository, "_timeProvider.GetUtcNow()", 2, runtime_context)
    require_count(repository, "EnsureRunAttemptWriterArtifactCompatibility(current);", 2, runtime_context)
    require_count(repository, "ValidateChildMutationRunAttemptWriterArtifactAsync(", 4, runtime_context)
    require_count(
        repository,
        "SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
        3,
        runtime_context,
    )
    require_count(repository, "requireWriterArtifactCompatibility: true", 3, runtime_context)
    require_count(repository, "if (!requireWriterArtifactCompatibility)", 2, runtime_context)
    for forbidden in (
        "existing.WriterArtifactSchemaVersion != definition.WriterArtifactSchemaVersion",
        "existing.WriterArtifactSha256,\n                definition.WriterArtifactSha256",
        "different physical writer artifact {",
        "Sha256}",
    ):
        reject(repository, forbidden, runtime_context)
    for forbidden in (
        "different physical writer artifact {",
        "Sha256}",
    ):
        reject(store, forbidden, runtime_context)

    require_count(
        repository,
        "r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
        9,
        runtime_context,
    )
    require_count(
        repository,
        "o.PreparedWriterArtifactSchemaVersion, o.PreparedWriterArtifactSha256",
        3,
        runtime_context,
    )
    require_count(
        repository,
        "o.DispatchWriterArtifactSchemaVersion, o.DispatchWriterArtifactSha256",
        3,
        runtime_context,
    )
    require_count(
        store,
        "o.PreparedWriterArtifactSchemaVersion, o.PreparedWriterArtifactSha256",
        1,
        runtime_context,
    )
    require_count(
        store,
        "o.DispatchWriterArtifactSchemaVersion, o.DispatchWriterArtifactSha256",
        1,
        runtime_context,
    )

    preflight_context = "writer-artifact replay preflight contract"
    for fragment in (
        "MissingWriterArtifactIdentity",
        "UnsupportedWriterArtifactIdentitySchema",
        "InvalidWriterArtifactIdentity",
        "MissingOperationPrepareWriterArtifactIdentity",
        "UnsupportedOperationPrepareWriterArtifactIdentitySchema",
        "InvalidOperationPrepareWriterArtifactIdentity",
        "MissingOperationDispatchWriterArtifactIdentity",
        "UnsupportedOperationDispatchWriterArtifactIdentitySchema",
        "InvalidOperationDispatchWriterArtifactIdentity",
        "MissingObservationWriterArtifactIdentity",
        "UnsupportedObservationWriterArtifactIdentitySchema",
        "InvalidObservationWriterArtifactIdentity",
    ):
        require(contracts, fragment, preflight_context)
    for fragment in (
        "record.PreparedWriterArtifactSchemaVersion",
        "record.PreparedWriterArtifactSha256",
        "record.DispatchWriterArtifactSchemaVersion",
        "record.DispatchWriterArtifactSha256",
        "record.MissingObservationWriterArtifactIdentityCount",
        "record.PartialObservationWriterArtifactIdentityCount",
        "record.UnsupportedObservationWriterArtifactIdentitySchemaCount",
        "record.InvalidObservationWriterArtifactIdentityDigestCount",
        "ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity",
        "ReplayContractPreflightIssueCode.UnsupportedOperationPrepareWriterArtifactIdentitySchema",
        "ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity",
        "ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity",
        "ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema",
        "ReplayContractPreflightIssueCode.InvalidOperationDispatchWriterArtifactIdentity",
        "ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity",
        "ReplayContractPreflightIssueCode.UnsupportedObservationWriterArtifactIdentitySchema",
        "ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity",
        "target/source artifact compatibility, deployment routing, or the",
        "exact environment contract required for safe active cross-build handoff.",
    ):
        require(scanner, fragment, preflight_context)
    scanner_issue_counts = {
        "ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity": 2,
        "ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema": 2,
        "ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity": 2,
        "ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity": 2,
        "ReplayContractPreflightIssueCode.UnsupportedOperationPrepareWriterArtifactIdentitySchema": 2,
        "ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity": 2,
        "ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity": 2,
        "ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema": 3,
        "ReplayContractPreflightIssueCode.InvalidOperationDispatchWriterArtifactIdentity": 3,
        "ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity": 4,
        "ReplayContractPreflightIssueCode.UnsupportedObservationWriterArtifactIdentitySchema": 4,
        "ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity": 5,
    }
    for issue_fragment, expected_count in scanner_issue_counts.items():
        require_count(scanner, issue_fragment, expected_count, preflight_context)

    compatibility_issue_codes = (
        "WriterArtifactCompatibilityInvalidSourceIdentity",
        "WriterArtifactCompatibilityInvalidTargetIdentity",
        "WriterArtifactCompatibilityInvalidPhase",
        "WriterArtifactCompatibilityEvaluationTimeNotUtc",
        "WriterArtifactCompatibilityReviewedPolicyRequired",
        "WriterArtifactCompatibilityPolicyTargetMismatch",
        "WriterArtifactCompatibilityPolicyNotYetValid",
        "WriterArtifactCompatibilityPolicyExpired",
        "WriterArtifactCompatibilityGrantNotFound",
    )
    for issue_code in compatibility_issue_codes:
        require(contracts, issue_code, preflight_context)
        require(
            scanner,
            f"ReplayContractPreflightIssueCode.{issue_code}",
            preflight_context,
        )
    compatibility_issue_mappings = {
        "InvalidSourceIdentity": "WriterArtifactCompatibilityInvalidSourceIdentity",
        "InvalidTargetIdentity": "WriterArtifactCompatibilityInvalidTargetIdentity",
        "InvalidPhase": "WriterArtifactCompatibilityInvalidPhase",
        "EvaluationTimeNotUtc": "WriterArtifactCompatibilityEvaluationTimeNotUtc",
        "ReviewedPolicyRequired": "WriterArtifactCompatibilityReviewedPolicyRequired",
        "PolicyTargetMismatch": "WriterArtifactCompatibilityPolicyTargetMismatch",
        "PolicyNotYetValid": "WriterArtifactCompatibilityPolicyNotYetValid",
        "PolicyExpired": "WriterArtifactCompatibilityPolicyExpired",
        "GrantNotFound": "WriterArtifactCompatibilityGrantNotFound",
    }
    for decision_code, issue_code in compatibility_issue_mappings.items():
        require(
            scanner,
            f"CompatibilityDecisionCode.{decision_code} =>\n"
            f"                    ReplayContractPreflightIssueCode.{issue_code}",
            preflight_context,
        )
    for fragment in (
        "AgentWriterArtifactCompatibilityPolicy compatibilityPolicy",
        "AgentWriterArtifactIdentity targetWriterArtifact",
        "TimeProvider timeProvider",
        "_compatibilityPolicy.Evaluate(",
        "new CompatibilityEvaluationContext(",
        "decision.IsCompatible",
        "decision.Code switch",
        "AgentWriterArtifactPhase.RunAttempt",
        "AgentWriterArtifactPhase.Prepare",
        "AgentWriterArtifactPhase.Dispatch",
        "AgentWriterArtifactPhase.Observation",
    ):
        require(scanner, fragment, preflight_context)
    require_count(scanner, "_compatibilityPolicy.Evaluate(", 1, preflight_context)
    require_count(scanner, "AgentWriterArtifactPhase.RunAttempt", 1, preflight_context)
    require_count(scanner, "AgentWriterArtifactPhase.Prepare", 1, preflight_context)
    require_count(scanner, "AgentWriterArtifactPhase.Dispatch", 1, preflight_context)
    require_count(scanner, "AgentWriterArtifactPhase.Observation", 1, preflight_context)

    admission_context = "replay writer-artifact deployment admission"
    for fragment in (
        "AgentWriterArtifactIdentityCalculator.Compute(targetArtifactRoot)",
        "ReplayWriterArtifactAdmissionFailureCode.TargetArtifactRejected",
        "if (configuredCount == 0)",
        "if (configuredCount != configured.Length",
        "minimumPolicySequence is not long acceptedMinimumPolicySequence",
        "minimumTrustBundleSequence is not long acceptedMinimumTrustBundleSequence",
        "Path.IsPathFullyQualified(policyPath!)",
        "Path.IsPathFullyQualified(signaturePath!)",
        "Path.IsPathFullyQualified(trustBundlePath!)",
        "ReadStableFile(",
        "AgentWriterArtifactCompatibilityPolicy.MaximumPolicyBytes",
        "AgentWriterArtifactCompatibilitySignatureProtocol.MaximumSignatureEnvelopeBytes",
        "AgentWriterArtifactCompatibilitySignatureProtocol.MaximumTrustBundleBytes",
        "stream.ReadExactly(bytes);",
        "CryptographicOperations.FixedTimeEquals(",
        "AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(",
        "ReplayWriterArtifactAdmissionFailureCode.TrustRejected",
        "trustFailureCode: exception.FailureCode",
        "ReplayWriterArtifactAdmissionFailureCode.SignatureReparsePoint",
        "ReplayWriterArtifactAdmissionFailureCode.TrustBundleReparsePoint",
        "exception.FailureCode",
    ):
        require(admission_loader, fragment, admission_context)
    for forbidden in (
        "exception.Message",
        '"{targetArtifactRoot}"',
        '"{policyPath}"',
        '"{policySha256}"',
        '"{signaturePath}"',
        '"{trustBundlePath}"',
        '"{trustBundleSha256}"',
    ):
        reject(admission_loader, forbidden, admission_context)

    command_context = "replay writer-artifact admission CLI"
    for fragment in (
        'case "--target-artifact-root":',
        'case "--compatibility-policy":',
        'case "--compatibility-policy-sha256":',
        'case "--compatibility-signature":',
        'case "--compatibility-trust-bundle":',
        'case "--compatibility-trust-bundle-sha256":',
        'case "--minimum-policy-sequence":',
        'case "--minimum-trust-bundle-sequence":',
        "--target-artifact-root is required",
        "if (!showHelp && (string.IsNullOrWhiteSpace(targetArtifactRoot) ||",
        "!Path.IsPathFullyQualified(targetArtifactRoot)))",
        "compatibilityInputCount != compatibilityInputs.Length",
        "Compatibility policy, signature, and trust bundle paths must be absolute immutable file paths.",
        "admissionTimeUtc = timeProvider.GetUtcNow();",
        "admission = admissionLoader(options, admissionTimeUtc);",
        "compatibility_error: {exception.FailureCode}",
        "compatibility_policy_error: {exception.PolicyFailureCode}",
        "compatibility_trust_error: {exception.TrustFailureCode}",
        "ReplayWriterArtifactAdmissionFailureCode.TrustRejected ? 3 : 4",
    ):
        require(command, fragment, command_context)
    require_before(
        command,
        "admission = admissionLoader(options, admissionTimeUtc);",
        "targetEnvironment = targetEnvironmentLoader(",
        command_context,
    )
    for forbidden in (
        "exception.Message",
        "options.TargetArtifactRoot}",
        "options.CompatibilityPolicyPath}",
        "options.CompatibilityPolicySha256}",
        "options.CompatibilitySignaturePath}",
        "options.CompatibilityTrustBundlePath}",
        "options.CompatibilityTrustBundleSha256}",
    ):
        reject(command, forbidden, command_context)

    require_count(source, "run_record.WriterArtifactSchemaVersion", 8, preflight_context)
    require_count(source, "run_record.WriterArtifactSha256", 8, preflight_context)
    reject(scanner, "operation/observation provenance remains unproven", preflight_context)
    reject(command, "WriterArtifactSha256", preflight_context)
    reject(command, "writer_artifact_sha256", preflight_context)

def validate_command_execution_contract(root: Path) -> None:
    schema = (root / SQL_SCHEMA_PATH).read_text(encoding="utf-8")
    store = (root / DURABLE_STORE_PATH).read_text(encoding="utf-8")
    schema_validator = (root / SCHEMA_VALIDATOR_PATH).read_text(encoding="utf-8")
    protocol = (root / DURABLE_COMMAND_CONTRACT_PATH).read_text(encoding="utf-8")
    target_protocol = (root / COMMAND_TARGET_ENVIRONMENT_CONTRACT_PATH).read_text(encoding="utf-8")
    target_loader = (root / TARGET_ENVIRONMENT_EVIDENCE_LOADER_PATH).read_text(encoding="utf-8")
    target_attestation_admission = (
        root / TARGET_ENVIRONMENT_ATTESTATION_ADMISSION_PATH
    ).read_text(encoding="utf-8")
    executor = (root / DURABLE_COMMAND_EXECUTOR_PATH).read_text(encoding="utf-8")
    capture_protocol = (root / COMMAND_CAPTURE_CONTRACT_PATH).read_text(encoding="utf-8")
    scanner = (root / SCANNER_PATH).read_text(encoding="utf-8")
    contracts = (root / CONTRACTS_PATH).read_text(encoding="utf-8")
    command = (root / COMMAND_PATH).read_text(encoding="utf-8")
    context = "durable command execution contract"

    columns = (
        "CommandExecutionContractSchemaVersion smallint NULL",
        "CommandEnvironmentSchemaVersion smallint NULL",
        "CommandEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandExecutionBackend nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandBackendContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandLifecycleContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandCaptureContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandRoutingContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandToolContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandTargetEnvironmentSchemaVersion smallint NULL",
        "CommandTargetEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandTargetEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
        "CommandToolArtifactSchemaVersion smallint NULL",
        "CommandToolArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
    )
    table_body = extract_create_table(schema, "AgentActionOperations")
    for column in columns:
        require_count(table_body, column, 1, context)
        column_name = column.split(" ", 1)[0]
        require(schema, f"IF COL_LENGTH(N'agent.AgentActionOperations', N'{column_name}') IS NULL", context)
        require(schema_validator, f'"{column_name}"', context)
        if re.search(
            rf"\b{re.escape(column_name)}\b[^\r\n,;]*\bDEFAULT\b",
            schema,
            flags=re.IGNORECASE,
        ):
            fail(f"{context} must not manufacture {column_name} through a DEFAULT.")

    predicate = extract_checked_constraint(
        schema,
        "AgentActionOperations",
        "CK_AgentActionOperations_CommandExecutionContract",
    )
    validator_predicate = extract_validator_constraint(
        schema_validator,
        "AgentActionOperations",
        "CK_AgentActionOperations_CommandExecutionContract",
    )
    command_contract_predicates = (table_body, predicate, validator_predicate)
    for fragment in (
        "ActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'",
        "ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'",
        "CommandEnvironmentSchemaVersion = 2",
        "CommandEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'",
        "CommandExecutionBackend = N'host'",
        "CommandExecutionBackend = N'docker'",
        "command-execution-environment/host/v3",
        "command-execution-environment/host/v4",
        "command-execution-environment/host/v5",
        "command-execution-environment/docker/v7",
        "command-execution-environment/docker/v8",
        "command-execution-environment/docker/v9",
        "command-execution-environment/docker/v10",
        "command-execution-environment/docker/v11",
        "CommandExecutionContractSchemaVersion IN (4, 5, 6, 7, 8)",
        "command-execution/host/v1",
        "command-execution/docker/v5",
        "command-execution-lifecycle/host-process/v1",
        "command-execution-lifecycle/docker-durable-container/v5",
        "command-capture/host-process/v1",
        "codingagent-command-capture/v1",
        "command-execution-routing/dotnet-docker-otherwise-host/v1",
        "CommandExecutionContractSchemaVersion = 1",
        "CommandTargetEnvironmentSchemaVersion IS NULL",
        "CommandTargetEnvironmentDescriptorContractId IS NULL",
        "CommandTargetEnvironmentSha256 IS NULL",
        "CommandExecutionContractSchemaVersion = 2",
        "CommandTargetEnvironmentSchemaVersion = 1",
        "CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'",
        "CommandTargetEnvironmentSha256 IS NOT NULL",
        "CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'",
        "CommandExecutionContractSchemaVersion = 3",
        "CommandExecutionContractSchemaVersion = 4",
        "CommandTargetEnvironmentSchemaVersion = 2",
        "CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v2'",
        "CommandExecutionContractSchemaVersion = 5",
        "CommandTargetEnvironmentSchemaVersion = 3",
        "CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v3'",
        "CommandExecutionContractSchemaVersion = 6",
        "CommandTargetEnvironmentSchemaVersion = 4",
        "CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v4'",
        "CommandExecutionContractSchemaVersion = 7",
        "CommandTargetEnvironmentSchemaVersion = 5",
        "CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v5'",
        "CommandExecutionContractSchemaVersion = 8",
        "CommandTargetEnvironmentSchemaVersion = 6",
        "CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v6'",
        "CommandToolArtifactSchemaVersion IS NULL",
        "CommandToolArtifactSha256 IS NULL",
        "CommandToolArtifactSchemaVersion = 1",
        "CommandToolArtifactSha256 IS NOT NULL",
        "CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'",
    ):
        for contract_predicate in command_contract_predicates:
            require(contract_predicate, fragment, context)
    exact_version_pairs = (
        "CommandExecutionContractSchemaVersion IN (4, 5, 6, 7, 8) "
        "AND CommandEnvironmentDescriptorContractId = "
        "N'command-execution-environment/host/v5'",
        "CommandExecutionContractSchemaVersion = 4 "
        "AND CommandEnvironmentDescriptorContractId = "
        "N'command-execution-environment/docker/v7'",
        "CommandExecutionContractSchemaVersion = 5 "
        "AND CommandEnvironmentDescriptorContractId = "
        "N'command-execution-environment/docker/v8'",
        "CommandExecutionContractSchemaVersion = 6 "
        "AND CommandEnvironmentDescriptorContractId = "
        "N'command-execution-environment/docker/v9'",
        "CommandExecutionContractSchemaVersion = 7 "
        "AND CommandEnvironmentDescriptorContractId = "
        "N'command-execution-environment/docker/v10'",
        "CommandExecutionContractSchemaVersion = 8 "
        "AND CommandEnvironmentDescriptorContractId = "
        "N'command-execution-environment/docker/v11'",
        "CommandExecutionContractSchemaVersion = 4 "
        "AND CommandTargetEnvironmentSchemaVersion = 2 "
        "AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v2'",
        "CommandExecutionContractSchemaVersion = 5 "
        "AND CommandTargetEnvironmentSchemaVersion = 3 "
        "AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v3'",
        "CommandExecutionContractSchemaVersion = 6 "
        "AND CommandTargetEnvironmentSchemaVersion = 4 "
        "AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v4'",
        "CommandExecutionContractSchemaVersion = 7 "
        "AND CommandTargetEnvironmentSchemaVersion = 5 "
        "AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v5'",
        "CommandExecutionContractSchemaVersion = 8 "
        "AND CommandTargetEnvironmentSchemaVersion = 6 "
        "AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v6'",
    )
    for contract_predicate in command_contract_predicates:
        normalized_predicate = " ".join(contract_predicate.split())
        for version_pair in exact_version_pairs:
            require(normalized_predicate, version_pair, context)

    require(
        schema,
        "ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT\n    CK_AgentActionOperations_CommandExecutionContract;",
        context,
    )
    for column_name in (column.split(" ", 1)[0] for column in columns):
        update_pattern = rf"\bUPDATE\s+agent\.AgentActionOperations\b(.*?);"
        for match in re.finditer(update_pattern, schema, flags=re.DOTALL | re.IGNORECASE):
            if re.search(rf"\b{re.escape(column_name)}\b", match.group(0), re.IGNORECASE):
                fail(f"{context} must not backfill legacy command evidence.")

    protocol_required = (
        "public const short LegacySchemaVersion = 1;",
        "public const short TargetEnvironmentSchemaVersion = 2;",
        "public const short PreviousSchemaVersion = 3;",
        "public const short PreviousCurrentSchemaVersion = 4;",
        "public const short PreviousDockerExecutableIdentitySchemaVersion = 5;",
        "public const short PreviousDockerClientProfileIdentitySchemaVersion = 6;",
        "public const short PreviousDockerClientMaterialIdentitySchemaVersion = 7;",
        "public const short CurrentSchemaVersion = 8;",
        "CommandTargetEnvironmentFingerprint targetEnvironment",
        "CommandTargetEnvironmentContractProtocol.IsCurrent(targetEnvironment)",
        "targetEnvironment.SchemaVersion",
        "targetEnvironment.DescriptorContractId",
        "targetEnvironment.Sha256",
        "contract.TargetEnvironmentSchemaVersion is null",
        "contract.TargetEnvironmentDescriptorContractId is null",
        "contract.TargetEnvironmentSha256 is null",
        "CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion",
        "CommandTargetEnvironmentContractProtocol.DescriptorContractId",
        "CommandCaptureContract.IsLowerSha256(contract.TargetEnvironmentSha256)",
        "AgentWriterArtifactIdentity toolArtifact",
        "AgentWriterArtifactIdentityProtocol.IsValid(toolArtifact)",
        "contract.ToolArtifactSchemaVersion is null",
        "contract.ToolArtifactSha256 is null",
        "AgentWriterArtifactIdentityProtocol.IsValid(",
        'public const string TargetWriterArtifactBinding = "target-writer-artifact/v1";',
        "public const string HostBackend = \"host\";",
        "public const string DockerBackend = \"docker\";",
        "command-execution-environment/host/v3",
        "command-execution-environment/host/v4",
        "command-execution-environment/host/v5",
        "command-execution-environment/docker/v7",
        "command-execution-environment/docker/v8",
        "command-execution-environment/docker/v9",
        "command-execution-environment/docker/v10",
        "command-execution-environment/docker/v11",
        "command-execution/host/v1",
        "command-execution/docker/v5",
        "command-execution-lifecycle/host-process/v1",
        "command-execution-lifecycle/docker-durable-container/v5",
        "command-capture/host-process/v1",
        "public const string DockerCaptureContractId = CommandCaptureContract.Schema;",
        "command-execution-routing/dotnet-docker-otherwise-host/v1",
        "CommandCaptureContract.IsLowerSha256(contract.EnvironmentSha256)",
    )
    for fragment in protocol_required:
        require(protocol, fragment, context)
    for fragment in (
        "public const short LegacySchemaVersion = 1;",
        'public const string LegacyDescriptorContractId = "command-target-environment/v1";',
        "public const short PreviousSchemaVersion = 2;",
        'public const string PreviousDescriptorContractId = "command-target-environment/v2";',
        "public const short PreviousCurrentSchemaVersion = 3;",
        'public const string PreviousCurrentDescriptorContractId = "command-target-environment/v3";',
        "public const short PreviousDockerExecutableIdentitySchemaVersion = 4;",
        "public const string PreviousDockerExecutableIdentityDescriptorContractId =\n"
        '        "command-target-environment/v4";',
        "public const short PreviousDockerClientMaterialIdentitySchemaVersion = 5;",
        "public const string PreviousDockerClientMaterialIdentityDescriptorContractId =\n"
        '        "command-target-environment/v5";',
        "public const short CurrentSchemaVersion = 6;",
        'public const string DescriptorContractId = "command-target-environment/v6";',
        "public static CommandTargetEnvironmentFingerprint Create(",
        "ValidateProductionDescriptor(descriptor);",
        "SHA256.HashData(canonical)",
        "public static bool IsCurrent(CommandTargetEnvironmentFingerprint? fingerprint)",
    ):
        require(target_protocol, fragment, "command target-environment contract")
    require(
        capture_protocol,
        'public const string Schema = "codingagent-command-capture/v1";',
        context,
    )

    store_required = (
        "AddCommandExecutionContract(command, definition.CommandExecutionContract);",
        "GetCommandExecutionContract(operation)",
        "definition.CommandExecutionContract",
        "if (!hasAnyField)\n            return null;",
        'throw Integrity(operation, "contains a partial command execution contract envelope");',
        'throw Integrity(operation, "does not contain an immutable command execution contract envelope");',
        'throw Integrity(operation, "contains an unexpected command execution contract envelope");',
        "DurableCommandExecutionContractProtocol.IsStructurallyValid(",
        "DurableCommandExecutionContractProtocol.IsCurrent(",
        "CommandTargetEnvironmentSchemaVersion",
        "CommandTargetEnvironmentDescriptorContractId",
        "CommandTargetEnvironmentSha256",
        '"@CommandTargetEnvironmentSchemaVersion"',
        '"@CommandTargetEnvironmentDescriptorContractId"',
        '"@CommandTargetEnvironmentSha256"',
        "CommandToolArtifactSchemaVersion",
        "CommandToolArtifactSha256",
        "CommandToolArtifactSchemaVersion, CommandToolArtifactSha256,",
        "@CommandToolArtifactSchemaVersion, @CommandToolArtifactSha256,",
        '"@CommandToolArtifactSchemaVersion"',
        '"@CommandToolArtifactSha256"',
    )
    for fragment in store_required:
        require(store, fragment, context)
    for fragment in (
        "private static bool FrozenCommandExecutionContractMatches(",
        "var persisted = GetCommandExecutionContract(operation);",
        "if (Equals(persisted, expected))\n            return true;",
        "var isTerminal = operation.Status is DurableOperationStatus.Verified or",
        "DurableOperationStatus.Failed or DurableOperationStatus.ManualRecovery;",
        "return isTerminal &&",
        "persisted?.SchemaVersion is DurableCommandExecutionContractProtocol.LegacySchemaVersion or",
        "DurableCommandExecutionContractProtocol.TargetEnvironmentSchemaVersion",
        "DurableCommandExecutionContractProtocol.IsStructurallyValid(\n                persisted,\n                operation.HandlerVersion);",
    ):
        require(store, fragment, context)
    for forbidden in (
        "persisted?.SchemaVersion != DurableCommandExecutionContractProtocol.LegacySchemaVersion",
        "persisted.EnvironmentSha256, expected.EnvironmentSha256, StringComparison.Ordinal",
        "persisted.ToolContractId, expected.ToolContractId, StringComparison.Ordinal",
    ):
        reject(store, forbidden, context)
    require(
        executor,
        "DurableCommandExecutionContractProtocol.Create(\n                executionEnvironment,\n                targetEnvironment,\n                request.HandlerVersion,\n                toolArtifactIdentity ?? throw new DurableOperationIntegrityException(",
        context,
    )

    for fragment in (
        "ReplayCommandExecutionContract? CommandExecutionContract",
        "MissingCommandExecutionContract",
        "PartialCommandExecutionContract",
        "InvalidCommandExecutionContract",
        "UnsupportedCommandExecutionContract",
        "UnexpectedCommandExecutionContract",
        "MissingCommandTargetEnvironmentContract",
        "PartialCommandTargetEnvironmentContract",
        "InvalidCommandTargetEnvironmentContract",
        "CommandTargetEnvironmentMismatch",
        "MissingCommandToolArtifactIdentity",
        "PartialCommandToolArtifactIdentity",
        "InvalidCommandToolArtifactIdentity",
        "CommandToolArtifactMismatch",
        "CommandTargetEnvironmentFingerprint targetEnvironment",
    ):
        require(contracts, fragment, context)

    scanner_required = (
        "AgentWriterArtifactIdentity targetWriterArtifact",
        "CommandTargetEnvironmentFingerprint targetEnvironment",
        "CommandTargetEnvironmentContractProtocol.IsCurrent(targetEnvironment)",
        "ReplayContractScanFailureCode.SourceConfigurationInvalid",
        "source.ReadAsync(targetEnvironment, cancellationToken)",
        "ValidateCommandExecutionContract(record, contract, rowIssues, aggregateIssueCounts);",
        "Dictionary<ReplayContractPreflightIssueCode, long> aggregateIssueCounts",
        "record.MissingCommandExecutionContractCount > 0",
        "record.PartialCommandExecutionContractCount > 0",
        "record.InvalidCommandEnvironmentDigestCount > 0",
        "record.MissingCommandTargetEnvironmentContractCount > 0",
        "record.PartialCommandTargetEnvironmentContractCount > 0",
        "record.InvalidCommandTargetEnvironmentContractCount > 0",
        "record.CommandTargetEnvironmentMismatchCount > 0",
        "targetCounts.Sum(value => (decimal)value!.Value) > record.Count",
        "AddAggregateIssue(",
        "IsStructurallyValidCommandExecutionContract(record)",
        "MatchesReviewedCommandExecutionContract(record, reviewed)",
        "ReplayContractPreflightIssueCode.MissingCommandExecutionContract",
        "ReplayContractPreflightIssueCode.PartialCommandExecutionContract",
        "ReplayContractPreflightIssueCode.InvalidCommandExecutionContract",
        "ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract",
        "ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract",
        "ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract",
        "ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract",
        "ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract",
        "ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch",
        "ValidateCommandToolArtifactIdentity(record, rowIssues);",
        "ReplayContractPreflightIssueCode.MissingCommandToolArtifactIdentity",
        "ReplayContractPreflightIssueCode.PartialCommandToolArtifactIdentity",
        "ReplayContractPreflightIssueCode.InvalidCommandToolArtifactIdentity",
        "ReplayContractPreflightIssueCode.CommandToolArtifactMismatch",
        "if (!Equals(toolArtifact, _targetWriterArtifact))",
        "record.CommandToolArtifactSchemaVersion == reviewed.ToolArtifactSchemaVersion",
        """string.Equals(
                reviewed.ToolArtifactBinding,
                DurableCommandExecutionContractProtocol.TargetWriterArtifactBinding,
                StringComparison.Ordinal)""",
    )
    for fragment in scanner_required:
        require(scanner, fragment, context)

    command_issue_branches = (
        """if (record.MissingCommandExecutionContractCount > 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.MissingCommandExecutionContract);""",
        """if (record.PartialCommandExecutionContractCount > 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.PartialCommandExecutionContract);""",
        """if (record.InvalidCommandEnvironmentDigestCount > 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);""",
        """record.InvalidCommandEnvironmentDigestCount > 0)
                {
                    Add(rowIssues, ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract);
                }""",
        """if (reviewedActionContract?.CommandExecutionContract is not { } reviewed ||
                !MatchesReviewedCommandExecutionContract(record, reviewed))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract);
            }""",
        """ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract,
                    record.MissingCommandTargetEnvironmentContractCount.Value""",
        """ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract,
                    record.PartialCommandTargetEnvironmentContractCount.Value""",
        """ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract,
                    record.InvalidCommandTargetEnvironmentContractCount.Value""",
        """ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch,
                    record.CommandTargetEnvironmentMismatchCount.Value""",
        "Add(rowIssues, ReplayContractPreflightIssueCode.MissingCommandToolArtifactIdentity);",
        "Add(rowIssues, ReplayContractPreflightIssueCode.PartialCommandToolArtifactIdentity);",
        "Add(rowIssues, ReplayContractPreflightIssueCode.InvalidCommandToolArtifactIdentity);",
        "Add(rowIssues, ReplayContractPreflightIssueCode.CommandToolArtifactMismatch);",
    )
    for fragment in command_issue_branches:
        require(scanner, fragment, context)
    reject(scanner, "CommandEnvironmentSha256", context)

    target_cli_context = "replay signed target-environment CLI admission"
    for fragment in (
        'case "--target-environment-evidence":',
        'case "--target-environment-evidence-sha256":',
        'case "--target-image-digest":',
        'case "--target-environment-attestation-signature":',
        'case "--target-environment-attestation-trust-bundle":',
        'case "--target-environment-attestation-trust-bundle-sha256":',
        'case "--minimum-target-environment-attestation-sequence":',
        'case "--minimum-target-environment-trust-bundle-sequence":',
        "Target-environment evidence, detached signature, digest-pinned trust bundle, exact image digest, and both external sequence floors are required together",
        "string.IsNullOrWhiteSpace(targetEnvironmentEvidencePath)",
        "!Path.IsPathFullyQualified(targetEnvironmentEvidencePath)",
        "!CommandCaptureContract.IsLowerSha256(targetEnvironmentEvidenceSha256)",
        "string.IsNullOrWhiteSpace(targetEnvironmentAttestationSignaturePath)",
        "!Path.IsPathFullyQualified(targetEnvironmentAttestationSignaturePath)",
        "string.IsNullOrWhiteSpace(targetEnvironmentAttestationTrustBundlePath)",
        "!Path.IsPathFullyQualified(targetEnvironmentAttestationTrustBundlePath)",
        "targetEnvironmentAttestationTrustBundleSha256)",
        "IsCanonicalTargetImageDigest(\n                 targetImageDigest)",
        "minimumTargetEnvironmentAttestationSequence is null or <= 0",
        "minimumTargetEnvironmentTrustBundleSequence is null or <= 0",
        "ReplayCommandTargetEnvironmentEvidenceLoader.Load(",
        "options.TargetEnvironmentEvidencePath!",
        "options.TargetEnvironmentEvidenceSha256!",
        "options.TargetEnvironmentAttestationSignaturePath!",
        "options.TargetEnvironmentAttestationTrustBundlePath!",
        "options.TargetEnvironmentAttestationTrustBundleSha256!",
        "options.TargetImageDigest!",
        "options.MinimumTargetEnvironmentAttestationSequence!.Value",
        "options.MinimumTargetEnvironmentTrustBundleSequence!.Value",
        "admissionTimeUtc = timeProvider.GetUtcNow();",
        "admission = admissionLoader(options, admissionTimeUtc);",
        "targetEnvironment = targetEnvironmentLoader(",
        "admission.Target,",
        "admissionTimeUtc);",
        "target_environment_error: {exception.FailureCode}",
        "target_environment_trust_error: {exception.TrustFailureCode}",
        "IsTargetEnvironmentReadFailure(exception.FailureCode) ? 4 : 3",
        "targetEnvironment.Fingerprint",
    ):
        require(command, fragment, target_cli_context)
    require_count(command, "timeProvider.GetUtcNow()", 1, target_cli_context)
    require_before(
        command,
        "admission = admissionLoader(options, admissionTimeUtc);",
        "targetEnvironment = targetEnvironmentLoader(",
        target_cli_context,
    )
    require_before(
        command,
        "targetEnvironment = targetEnvironmentLoader(",
        "                sourceFactory(\n                    options.ConnectionStringEnvironmentVariable,",
        target_cli_context,
    )
    for forbidden in (
        "exception.Message",
        "options.TargetEnvironmentEvidencePath}",
        "options.TargetEnvironmentEvidenceSha256}",
        "options.TargetImageDigest}",
        "options.TargetEnvironmentAttestationSignaturePath}",
        "options.TargetEnvironmentAttestationTrustBundlePath}",
        "options.TargetEnvironmentAttestationTrustBundleSha256}",
        "options.MinimumTargetEnvironmentAttestationSequence}",
        "options.MinimumTargetEnvironmentTrustBundleSequence}",
    ):
        reject(command, forbidden, target_cli_context)
    reject(command, "CommandTargetEnvironmentSha256", "replay target-environment report secrecy")

    target_loader_context = "replay signed target-environment evidence loader"
    for fragment in (
        "public const short CurrentSchemaVersion =",
        "CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion",
        "MaximumEvidenceBytes",
        "string signaturePath,",
        "string trustBundlePath,",
        "string trustBundleSha256,",
        "string expectedTargetImageDigest,",
        "long minimumAttestationSequence,",
        "long minimumTrustBundleSequence,",
        "DateTimeOffset nowUtc,",
        "ValidateConfiguration(",
        "FileKind.Evidence",
        "var signatureBytes = ReadStableFile(",
        "FileKind.Signature",
        "var trustBundleBytes = ReadStableFile(",
        "FileKind.TrustBundle",
        "SignatureChangedDuringRead",
        "TrustBundleChangedDuringRead",
        "StableReadDriftException",
        "EnsureNoReparsePoints(path, kind);",
        "CryptographicOperations.FixedTimeEquals(",
        "EvidenceDigestPinInvalid",
        "EvidenceDigestMismatch",
        "CommandTargetEnvironmentDocumentAdmission.Admit(",
        "evidenceBytes,",
        "evidenceSha256,",
        "signatureBytes,",
        "trustBundleBytes,",
        "trustBundleSha256,",
        "expectedTargetImageDigest,",
        "minimumAttestationSequence,",
        "minimumTrustBundleSequence,",
        "TargetImageMismatch",
        "ReplayManifestMismatch",
        "TargetWriterArtifactMismatch",
        "TargetDescriptorRejected",
        "admitted.DeploymentRoute",
        "admitted.Fingerprint",
    ):
        require(target_loader, fragment, target_loader_context)
    require_count(target_loader, "string signaturePath,", 3, target_loader_context)
    require_count(target_loader, "string trustBundlePath,", 3, target_loader_context)
    for forbidden in (
        "CommandTargetEnvironmentAttestationAdmission.Verify(",
        "CommandTargetEnvironmentContractProtocol.Create(evidence.Descriptor)",
        "exception.Message",
    ):
        reject(target_loader, forbidden, target_loader_context)

    target_trust_context = "command target-environment detached-signature trust admission"
    for fragment in (
        "public const short CurrentAttestationSchemaVersion = 2;",
        '"coding-agent-command-target-environment-signature/v1"',
        '"coding-agent-command-target-environment-trust-bundle/v1"',
        'public const string Algorithm = "ecdsa-p256-sha256-p1363";',
        '"CODING-AGENT-COMMAND-TARGET-ENVIRONMENT-SIGNATURE-V1"u8',
        "CreateSignatureInput(",
        "WriteField(writer, Domain);",
        "WriteField(writer, exactAttestationBytes);",
        "SHA256.HashData(subjectPublicKeyInfo)",
        "MaximumSignatureEnvelopeBytes = 16 * 1024",
        "MaximumTrustBundleBytes = 256 * 1024",
        "InvalidPinnedTrustBundleDigest",
        "TrustBundleDigestMismatch",
        "CryptographicOperations.FixedTimeEquals(expectedTrustDigest, actualTrustDigest)",
        "DuplicateSignatureProperty",
        "DuplicateTrustBundleProperty",
        "UnsupportedSignatureAlgorithm",
        "UnknownKeyId",
        "KeyNotYetValid",
        "KeyExpired",
        "KeyRevoked",
        "AttestationRevoked",
        "SignatureInvalid",
        "AttestationSequenceBelowMinimum",
        "TrustBundleSequenceBelowMinimum",
        "trustBundle.RevokedAttestationIds!.Contains(attestation.AttestationId)",
        "var effectiveMinimumAttestationSequence = Math.Max(",
        "minimumAttestationSequence,",
        "trustBundle.MinimumAttestationSequence);",
        "if (attestation.AttestationSequence < effectiveMinimumAttestationSequence)",
        "VerifySignature(\n            exactAttestationBytes,",
        "FixedTimeImageDigestEquals(attestation.TargetImageDigest, expectedTargetImageDigest)",
        "FixedTimeImageDigestEquals(attestation.TargetImageDigest, descriptorDigest)",
        "AgentExecutionOptions.IsDigestPinnedDockerImage(descriptor.Docker.DockerImage)",
        "ECDsa.Create()",
        "ImportSubjectPublicKeyInfo(publicKeyBytes, out var bytesRead)",
        "ExportSubjectPublicKeyInfo()",
        'private const string P256Oid = "1.2.840.10045.3.1.7";',
        "HashAlgorithmName.SHA256",
        "DSASignatureFormat.IeeeP1363FixedFieldConcatenation",
        "key.VerifyData(",
    ):
        require(target_attestation_admission, fragment, target_trust_context)
    for forbidden in (
        "coding-agent-writer-artifact-compatibility-signature/v1",
        "coding-agent-writer-artifact-compatibility-trust-bundle/v1",
        "CODING-AGENT-WRITER-ARTIFACT-COMPATIBILITY-SIGNATURE-V1",
        "ImportPkcs8PrivateKey",
        "ImportECPrivateKey",
        "ExportECPrivateKey",
        "ExportPkcs8PrivateKey",
        "SignData(",
        "HMACSHA256",
        "exception.Message",
    ):
        reject(target_attestation_admission, forbidden, target_trust_context)
def validate_developer_tool_session_contract(root: Path) -> None:
    protocol = (root / DEVELOPER_TOOL_SESSION_CONTRACT_PATH).read_text(encoding="utf-8")
    source = (root / SOURCE_PATH).read_text(encoding="utf-8")
    scanner = (root / SCANNER_PATH).read_text(encoding="utf-8")
    contracts = (root / CONTRACTS_PATH).read_text(encoding="utf-8")
    command = (root / COMMAND_PATH).read_text(encoding="utf-8")
    context = "replay preflight Developer tool-session contract"

    for fragment in (
        "public const short CurrentSchemaVersion = 1;",
        'public const string ProtocolId = "codingagent-tool-session/v1";',
        'public const string ProviderId = "codingagent-developer-tools/in-process/v1";',
        "public static string ToolCatalogSha256 { get; }",
        "public static DurableToolSessionContract Current { get; }",
    ):
        require(protocol, fragment, context)
    require(source, "DeveloperToolSessionContractProtocol.Current", context)
    reject(source, '"codingagent-tool-session/v1"', context)
    reject(source, '"codingagent-developer-tools/in-process/v1"', context)

    for fragment in (
        "ReplayDeveloperToolSessionAggregateRecord",
        "DeveloperToolSessionRecordsScanned",
        "CompatibleDeveloperToolSessionRecords",
        "MissingDeveloperToolSessionContract",
        "PartialDeveloperToolSessionContract",
        "InvalidDeveloperToolSessionContract",
        "UnsupportedDeveloperToolSessionContract",
    ):
        require(contracts, fragment, context)
    for forbidden in (
        "ToolCatalogSha256",
        "ToolSessionProtocolId",
        "ToolSessionProviderId",
        "SessionId",
        "ProviderEndpoint",
    ):
        reject(contracts, forbidden, context)

    scanner_required = (
        "accumulator.Inspect(snapshot.DeveloperToolSessions);",
        "record.MissingContractCount +",
        "record.PartialContractCount +",
        "record.InvalidContractCount +",
        "record.UnsupportedContractCount > record.RecordCount",
        "record.RecordCount -",
        "ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract",
        "ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract",
        "ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract",
        "ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract",
    )
    for fragment in scanner_required:
        require(scanner, fragment, context)
    issue_branches = (
        """if (record.MissingContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract,
                    record.MissingContractCount);
            }""",
        """if (record.PartialContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract,
                    record.PartialContractCount);
            }""",
        """if (record.InvalidContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract,
                    record.InvalidContractCount);
            }""",
        """if (record.UnsupportedContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract,
                    record.UnsupportedContractCount);
            }""",
    )
    for fragment in issue_branches:
        require(scanner, fragment, context)
    for forbidden in (
        "ToolCatalogSha256",
        "ToolSessionProtocolId",
        "ToolSessionProviderId",
        "SessionId",
        "ProviderEndpoint",
    ):
        reject(scanner, forbidden, context)

    for fragment in (
        "developer_tool_session_records_scanned:",
        "compatible_developer_tool_session_records:",
        "seven required durable tables",
    ):
        require(command, fragment, context)
    reject(command, "ToolCatalogSha256", context)


def validate_llm_replay_contract(root: Path) -> None:
    source = (root / SOURCE_PATH).read_text(encoding="utf-8")
    scanner = (root / SCANNER_PATH).read_text(encoding="utf-8")
    contracts = (root / CONTRACTS_PATH).read_text(encoding="utf-8")
    loader = (root / MANIFEST_LOADER_PATH).read_text(encoding="utf-8")
    command = (root / COMMAND_PATH).read_text(encoding="utf-8")
    context = "durable LLM replay preflight contract"

    for fragment in (
        'public const string CurrentSchemaVersion = "coding-agent-replay-contract-manifest/v2";',
        'public const string CurrentSchemaVersion = "coding-agent-replay-contract-preflight/v2";',
        "ReplayLlmContractManifestEntry",
        "ReplayLlmOperationAggregateRecord",
        "LlmOperationGroupsScanned",
        "LlmOperationRecordsScanned",
        "CompatibleLlmOperationRecords",
        "InvalidLlmOperationAggregate",
        "UnsupportedLlmOperationContract",
    ):
        require(contracts, fragment, context)

    for fragment in (
        '"llmContracts"',
        "LlmContractProperties",
        "EnsurePropertySet(contract, LlmContractProperties);",
        "manifest.LlmContracts.Count is 0 or > ReplayContractManifestProtocol.MaximumContracts",
        "var llmTuples = new HashSet<ReplayLlmContractTuple>();",
        "!llmTuples.Add(new ReplayLlmContractTuple(",
        "!VersionRegex().IsMatch(contract.ParserVersion)",
        "!VersionRegex().IsMatch(contract.ValidatorVersion)",
        "contract.ResponseContractVersion <= 0",
    ):
        require(loader, fragment, context)

    source_required = (
        "var llmOperations = new List<ReplayLlmOperationAggregateRecord>();",
        "await ReadLlmOperationsAsync(reader, llmOperations, cancellationToken);",
        "private static async Task ReadLlmOperationsAsync(",
        "OperationStatus: GetNullableByte(reader, 7)",
        "ActionType: GetNullableString(reader, 8)",
        "HandlerVersion: GetNullableString(reader, 9)",
        "ResponseContractId: GetNullableString(reader, 10)",
        "ResponseContractVersion: GetNullableInt32(reader, 11)",
        "ParserVersion: GetNullableString(reader, 12)",
        "ValidatorVersion: GetNullableString(reader, 13)",
        "Count: reader.GetInt64(14)",
        "WriterArtifactSchemaVersion: GetNullableInt16(reader, 5)",
        "WriterArtifactSha256: GetNullableString(reader, 6)",
        """developerToolSessions,
                llmOperations""",
    )
    for fragment in source_required:
        require(source, fragment, context)
    require_count(source, "if (!await NextResultAsync(reader, cancellationToken))", 4, context)
    require_before(
        source,
        "await ReadLlmOperationsAsync(reader, llmOperations, cancellationToken);",
        "developerToolSessions = await ReadDeveloperToolSessionsAsync(",
        context,
    )

    scanner_required = (
        "snapshot.LlmOperations is null",
        "snapshot.LlmOperations.Count > ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet",
        "foreach (var llmOperation in snapshot.LlmOperations)",
        "private readonly HashSet<LlmContractKey> _llmContracts;",
        "_llmContracts = manifest.LlmContracts",
        "record.OperationStatus is >= 0 and <= 3",
        "record.ResponseContractVersion is > 0",
        "!string.IsNullOrWhiteSpace(record.ParserVersion)",
        "!string.IsNullOrWhiteSpace(record.ValidatorVersion)",
        "else if (!_llmContracts.Contains(new LlmContractKey(",
        "record.ResponseContractVersion!.Value",
        "Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract);",
        "_compatibleLlmOperationRecords + record.Count",
    )
    for fragment in scanner_required:
        require(scanner, fragment, context)
    key_fragment = """private sealed record LlmContractKey(
            string ActionType,
            string HandlerVersion,
            string ResponseContractId,
            int ResponseContractVersion,
            string ParserVersion,
            string ValidatorVersion);"""
    require(scanner, key_fragment, context)

    for fragment in (
        "llm_operation_groups_scanned:",
        "llm_operation_records_scanned:",
        "compatible_llm_operation_records:",
        "seven required durable tables",
    ):
        require(command, fragment, context)
    for forbidden in (
        "ResponseContractId",
        "ParserVersion",
        "ValidatorVersion",
        "HandlerVersion",
        "ParsedResponse",
        "SystemPrompt",
        "UserPrompt",
        "ModelRoute",
    ):
        reject(command, forbidden, context)



def validate_fail_closed_scanner(root: Path) -> None:
    scanner = (root / SCANNER_PATH).read_text(encoding="utf-8")
    command = (root / COMMAND_PATH).read_text(encoding="utf-8")
    require(
        scanner,
        "Add(rowIssues, ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);",
        "replay preflight scanner",
    )
    require(
        scanner,
        "Persisted run/operation/observation provenance is necessary evidence, but is not",
        "replay preflight scanner",
    )
    for fragment in (
        "Add(rowIssues, ReplayContractPreflightIssueCode.MissingExpectedReceiptContract);",
        "Add(rowIssues, ReplayContractPreflightIssueCode.ExpectedReceiptContractMismatch);",
        "record.MinimumReceiptSchemaVersion != record.ExpectedReceiptSchemaVersion",
        "record.MaximumReceiptSchemaVersion != record.ExpectedReceiptSchemaVersion",
    ):
        require(scanner, fragment, "replay preflight expected-receipt scanner")
    require(
        command,
        "if (!report.ScanCompleted)\n            return 4;\n        return report.Issues.Count == 0 ? 0 : 3;",
        "replay preflight exit-code contract",
    )
    reject(command, "return report.ScanCompleted ? 0", "replay preflight exit-code contract")


def validate(root: Path) -> None:
    validate_manifest(root)
    validate_solution(root)
    validate_dockerfile(root)
    validate_workflow(root)
    validate_sql_source(root)
    validate_persisted_expected_receipt_contract(root)
    validate_writer_artifact_identity_contract(root)
    validate_command_execution_contract(root)
    validate_developer_tool_session_contract(root)
    validate_llm_replay_contract(root)
    validate_fail_closed_scanner(root)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).resolve())
    except (OSError, UnicodeError, json.JSONDecodeError, ValueError) as exception:
        print(f"Replay contract preflight validation failed: {exception}", file=sys.stderr)
        return 1
    print("Replay contract preflight production contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())







