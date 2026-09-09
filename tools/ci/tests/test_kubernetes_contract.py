from __future__ import annotations

import importlib.util
import re
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest import mock


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_kubernetes_production_contract.py"
SPEC = importlib.util.spec_from_file_location("kubernetes_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
kubernetes_contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(kubernetes_contract)


class KubernetesProductionContractTests(unittest.TestCase):
    files = (
        ".gitattributes",
        "Dockerfile",
        "Dockerfile.csi-probe",
        "tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj",
        "tools/CodingAgent.CsiProbe/CsiProbeCommand.cs",
        "tests/CodingAgent.UnitTests/CsiProbeCommandTests.cs",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
        ".github/workflows/release-csi-probe-image.yml",
        "tools/ci/csi_probe_release_inventory.py",
        "tools/ci/remote_buildkit_boundary.py",
        "tools/ci/tests/test_csi_probe_release_inventory.py",
        "deploy/kubernetes/namespace.yaml",
        "deploy/kubernetes/namespace-resource-governance.yaml",
        "deploy/kubernetes/namespace-resource-governance-policy.json",
        "deploy/kubernetes/priority-classes.yaml",
        "deploy/kubernetes/serviceaccounts.yaml",
        "deploy/kubernetes/configmap.yaml",
        "deploy/kubernetes/secret.example.yaml",
        "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
        "deploy/kubernetes/persistent-volume-claims.yaml",
        "deploy/kubernetes/services.yaml",
        "deploy/kubernetes/api-deployment.yaml",
        "deploy/kubernetes/horizontal-pod-autoscaler.yaml",
        "deploy/kubernetes/worker-deployment.yaml",
        "deploy/kubernetes/pod-disruption-budgets.yaml",
        "deploy/kubernetes/network-policies.yaml",
        "deploy/kubernetes/kustomization.yaml",
        "deploy/kubernetes/sql-migration-job.yaml",
        "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
        "deploy/kubernetes/operations/submission-admission-control-job.yaml",
        "deploy/kubernetes/operations/target-acceptance-rbac.yaml",
        "deploy/kubernetes/operations/workspace-csi-lifecycle-acceptance-rbac.yaml",
        "tools/ci/lint_shell_scripts.sh",
        "tools/runtime/materialize-operator-tls.sh",
        "tools/ci/tests/test_operator_tls_materializer.py",
        "tools/ci/validate_kubernetes_manifests.sh",
        "tools/ci/validate_kubernetes_manifests.ps1",
        "deploy/kubernetes-overlays/azure-key-vault/kustomization.yaml",
        "deploy/kubernetes-overlays/azure-key-vault/configmap.patch.yaml",
        "deploy/kubernetes-overlays/azure-key-vault/serviceaccount.patch.yaml",
        "deploy/kubernetes-overlays/azure-key-vault/worker-deployment.patch.yaml",
        "deploy/kubernetes-overlays/azure-key-vault/README.md",
        "tools/ci/validate_azure_key_vault_overlay.py",
        "tools/ci/tests/test_azure_key_vault_overlay.py",
        "tools/ci/validate_azure_key_vault_release_manifest.py",
        "tools/ci/tests/test_azure_key_vault_release_manifest.py",
        "tools/ci/verify_kubernetes_schema_bundle.py",
        "tools/ci/kubernetes_artifact_contract.py",
        "tools/ci/tests/test_kubernetes_artifact_contract.py",
        "tools/ci/kubernetes_cluster_admission_artifact_contract.py",
        "tools/ci/tests/test_kubernetes_cluster_admission_artifact_contract.py",
        "tools/ci/kubernetes-json-schema/README.md",
        "tools/ci/kubernetes-json-schema/LICENSE.upstream",
        "tools/ci/kubernetes-json-schema/schema-manifest.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/configmap-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/deployment-apps-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/horizontalpodautoscaler-autoscaling-v2.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/job-batch-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/limitrange-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/namespace-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/networkpolicy-networking-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/persistentvolumeclaim-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/poddisruptionbudget-policy-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/priorityclass-scheduling-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/resourcequota-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/service-v1.json",
        "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/serviceaccount-v1.json",
        "tools/ci/run_bounded_process.py",
        "tools/ci/bounded_verifier_process.py",
        "tools/ci/validate_kubernetes_cluster_admission.sh",
        "tools/ci/run_kubernetes_target_acceptance.py",
        "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py",
        "tools/ci/validate_kubernetes_workspace_csi_lifecycle_acceptance.py",
        "tools/ci/tests/test_kubernetes_workspace_csi_lifecycle_acceptance.py",
        "tools/ci/tests/test_kubernetes_workspace_csi_lifecycle_contract.py",
        "tools/ci/reap_kubernetes_target_acceptance_runtimes.py",
        "tools/ci/manage_kubernetes_target_acceptance_identity.py",
        "tools/ci/validate_kubernetes_target_acceptance.py",
        "tools/ci/calculate_kubernetes_target_config_digests.py",
        "tools/ci/kubernetes_network_policy_contract.py",
        "tools/ci/calculate_kubernetes_target_network_policy_digest.py",
        "tools/ci/tests/test_kubernetes_target_network_policy_digest.py",
        "tools/ci/tests/test_kubernetes_target_acceptance_contract.py",
        "tools/ci/tests/test_kubernetes_target_acceptance_runtime_reaper_contract.py",
        "tools/ci/tests/test_kubernetes_target_acceptance_identity_contract.py",
        "tools/ci/tests/test_kubernetes_target_config_digests.py",
        "README.md",
        "docs/operations-runbook.md",
        "docs/production-deployment.md",
        "docs/production-agent-reference-review.md",
        "docs/github-agent-comparison.md",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected one {old!r}, observed {text.count(old)}"
            )
        path.write_text(text.replace(old, new), encoding="utf-8", newline="\n")

    @staticmethod
    def replace_once_between(
        root: Path,
        relative: str,
        start_marker: str,
        end_marker: str,
        old: str,
        new: str,
    ) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(start_marker) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: "
                f"expected one start marker {start_marker!r}, observed {text.count(start_marker)}"
            )
        start = text.index(start_marker)
        end = text.find(end_marker, start + len(start_marker))
        if end < 0:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: end marker {end_marker!r} was not found"
            )
        block = text[start:end]
        if block.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected one {old!r} in scoped block, "
                f"observed {block.count(old)}"
            )
        block = block.replace(old, new, 1)
        path.write_text(text[:start] + block + text[end:], encoding="utf-8", newline="\n")

    @staticmethod
    def swap_once(root: Path, relative: str, first: str, second: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(first) != 1 or text.count(second) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: swap fragments are not unique"
            )
        first_index = text.index(first)
        second_index = text.index(second)
        if first_index >= second_index:
            raise AssertionError(f"Mutation precondition failed for {relative}: fragments are out of order")
        sentinel = "__CODING_AGENT_MUTATION_SWAP_SENTINEL__"
        if sentinel in text:
            raise AssertionError(f"Mutation precondition failed for {relative}: sentinel collision")
        text = text.replace(first, sentinel, 1).replace(second, first, 1).replace(sentinel, second, 1)
        path.write_text(text, encoding="utf-8", newline="\n")

    @staticmethod
    def swap_workflow_steps_once(
        root: Path, relative: str, job_name: str, first_name: str, second_name: str
    ) -> None:
        path = root / relative
        lines = path.read_text(encoding="utf-8").splitlines(keepends=True)

        def reject_precondition(detail: str) -> None:
            raise AssertionError(f"Mutation precondition failed for {relative}: {detail}")

        jobs_headers = [i for i, line in enumerate(lines) if line == "jobs:\n"]
        if len(jobs_headers) != 1:
            reject_precondition("expected exactly one jobs mapping")
        jobs_start = jobs_headers[0] + 1
        jobs_end = next(
            (i for i in range(jobs_start, len(lines)) if re.match(r"[A-Za-z_][\w-]*:", lines[i])),
            len(lines),
        )
        job_headers = [
            i for i in range(jobs_start, jobs_end)
            if re.fullmatch(r"  [A-Za-z_][A-Za-z0-9_-]*:\n", lines[i])
        ]
        matches = [i for i in job_headers if lines[i] == f"  {job_name}:\n"]
        if len(matches) != 1:
            reject_precondition(f"expected exactly one {job_name!r} job")
        job_start = matches[0]
        job_end = next((i for i in job_headers if i > job_start), jobs_end)

        def step_span(name: str) -> tuple[int, int]:
            matches = [
                i for i in range(job_start + 1, job_end)
                if lines[i] == f"      - name: {name}\n"
            ]
            if len(matches) != 1:
                reject_precondition(f"expected exactly one {name!r} step in {job_name!r}")
            start = matches[0]
            end = next(
                (i for i in range(start + 1, job_end) if lines[i].startswith("      - ")),
                job_end,
            )
            return start, end

        first_start, first_end = step_span(first_name)
        second_start, second_end = step_span(second_name)
        if first_start >= second_start:
            reject_precondition("steps must be distinct and in the expected initial order")
        # Swap complete blocks, independent of production validator parsing and step arguments.
        mutated = (
            lines[:first_start] + lines[second_start:second_end]
            + lines[first_end:second_start] + lines[first_start:first_end] + lines[second_end:]
        )
        path.write_text("".join(mutated), encoding="utf-8", newline="\n")

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, message):
                kubernetes_contract.validate(root)

    def test_accepts_repository_contract(self) -> None:
        kubernetes_contract.validate(REPOSITORY_ROOT)

    def test_csi_release_non_remote_buildx_driver_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Set up primary CSI probe remote Docker Buildx client\n",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "          driver: remote\n",
                "          driver: docker-container\n",
            ),
            "forbidden fragment: driver: docker-container",
        )

    def test_csi_release_buildx_binary_cache_reenablement_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Set up primary CSI probe remote Docker Buildx client\n",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "          cache-binary: false\n",
                "          cache-binary: true\n",
            ),
            "cache-binary: false",
        )

    def test_csi_release_setup_action_cleanup_defense_removal_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Set up primary CSI probe remote Docker Buildx client\n",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "          cleanup: true\n",
                "          cleanup: false\n",
            ),
            "cleanup: true",
        )

    def test_csi_release_insecure_buildkit_entitlement_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/remote_buildkit_boundary.py",
                'BUILDKIT_COMMAND = ("--log-format=text",)',
                'BUILDKIT_COMMAND = ("--log-format=text", "--allow-insecure-entitlement=network.host")',
            ),
            "remote BuildKit boundary helper",
        )

    def test_csi_release_missing_evidence_workspace_custody_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "      - name: Log in to GHCR for digest-only publication\n",
                '          --workspace "${GITHUB_WORKSPACE}"\n',
                "",
            ),
            "CSI probe independent builders",
        )

    def test_csi_release_direct_github_expression_for_container_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Start primary CSI probe explicit entitlement-free BuildKit daemon\n",
                "      - name: Set up primary CSI probe remote Docker Buildx client\n",
                '--container "${BUILDKIT_CONTAINER}"',
                '--container "${{ env.BUILDKIT_CONTAINER }}"',
            ),
            "BUILDKIT_CONTAINER",
        )

    def test_csi_release_missing_verify_environment_binding_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "      - name: Log in to GHCR for digest-only publication\n",
                "          BUILDKIT_CONTAINER: ${{ steps.buildkit-primary.outputs.container }}\n",
                "",
            ),
            "trusted environment binding",
        )

    def test_csi_release_wrong_verify_environment_source_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "      - name: Log in to GHCR for digest-only publication\n",
                "          BUILDX_BUILDER: ${{ steps.buildx-primary.outputs.name }}\n",
                "          BUILDX_BUILDER: ${{ steps.buildx-verification.outputs.name }}\n",
            ),
            "trusted environment binding",
        )

    def test_csi_release_direct_step_output_in_verify_shell_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "      - name: Log in to GHCR for digest-only publication\n",
                '--container "${BUILDKIT_CONTAINER}"',
                '--container "${{ steps.buildkit-primary.outputs.container }}"',
            ),
            "BUILDKIT_CONTAINER",
        )

    def test_csi_release_unquoted_verify_builder_variable_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Verify primary CSI probe remote BuildKit entitlement boundary\n",
                "      - name: Log in to GHCR for digest-only publication\n",
                '--builder "${BUILDX_BUILDER}"',
                '--builder ${BUILDX_BUILDER}',
            ),
            "BUILDX_BUILDER",
        )

    def test_csi_release_evidence_no_replace_contract_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/remote_buildkit_boundary.py",
                "os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC",
                "os.O_WRONLY | os.O_CREAT | os.O_NOFOLLOW | os.O_CLOEXEC",
            ),
            "remote BuildKit boundary helper",
        )

    def test_csi_release_build_request_allow_is_rejected(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Build and push untagged unattested CSI probe candidate by digest\n",
                "      - name: Start independent CSI probe verification explicit entitlement-free BuildKit daemon\n",
                "          pull: true\n",
                "          pull: true\n          allow: security.insecure\n",
            ),
            "contains forbidden fragment: allow:",
        )

    def test_rejects_csi_probe_dockerfile_frontend_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                kubernetes_contract.EXPECTED_DOCKERFILE_SYNTAX,
                "# syntax=docker/dockerfile:1.7.2@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e",
            ),
            "CSI probe image Dockerfile frontend",
        )

    def test_rejects_csi_probe_buildkit_syntax_argument(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                kubernetes_contract.EXPECTED_DOCKERFILE_SYNTAX,
                kubernetes_contract.EXPECTED_DOCKERFILE_SYNTAX
                + "\nARG BUILDKIT_SYNTAX=attacker.invalid/frontend:latest",
            ),
            "CSI probe image Dockerfile.*ARG BUILDKIT_SYNTAX",
        )

    def test_rejects_csi_probe_publish_without_network_isolation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "RUN --network=none dotnet publish",
                "RUN dotnet publish",
            ),
            "CSI probe image Dockerfile.*RUN --network=none dotnet publish",
        )

    def test_rejects_csi_probe_publish_with_host_network(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "RUN --network=none dotnet publish",
                "RUN --network=host dotnet publish",
            ),
            "CSI probe image Dockerfile.*RUN --network=none dotnet publish",
        )

    def test_rejects_csi_probe_finalization_without_network_isolation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "RUN --network=none find /app -type d -exec chmod 0555 {} +",
                "RUN find /app -type d -exec chmod 0555 {} +",
            ),
            "CSI probe image Dockerfile.*RUN --network=none find /app",
        )

    def test_rejects_csi_probe_finalization_with_host_network(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "RUN --network=none find /app -type d -exec chmod 0555 {} +",
                "RUN --network=host find /app -type d -exec chmod 0555 {} +",
            ),
            "CSI probe image Dockerfile.*RUN --network=none find /app",
        )

    def test_rejects_csi_probe_restore_with_network_none(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "RUN test ! -e /tmp/coding-agent-nuget",
                "RUN --network=none test ! -e /tmp/coding-agent-nuget",
            ),
            "CSI probe image Dockerfile.*--network=none.*observed 3",
        )

    def test_rejects_csi_probe_sdk_base_image_argument_indirection(self) -> None:
        literal = (
            "FROM mcr.microsoft.com/dotnet/sdk:10.0.400-noble@sha256:"
            "e1ffd2a92ae84c1291bc1b6887501f8af98e6331e7af6d4c8d37168c5e87a64c AS build"
        )
        image = literal.removeprefix("FROM ").removesuffix(" AS build")
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                literal,
                f"ARG DOTNET_SDK_IMAGE={image}\nFROM ${{DOTNET_SDK_IMAGE}} AS build",
            ),
            "CSI probe image Dockerfile.*ARG DOTNET_SDK_IMAGE",
        )

    def test_rejects_csi_probe_runtime_base_digest_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "a4556ed033fa",
                "01126d438ccc",
            ),
            "CSI probe image Dockerfile.*FROM mcr.microsoft.com/dotnet/aspnet",
        )

    def test_rejects_unbounded_sql_source_mutation_lock_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  SourceMutationLock__SqlAcquireTimeoutSeconds: "30"\n',
                '  SourceMutationLock__SqlAcquireTimeoutSeconds: "-1"\n',
            ),
            "bounded SQL source mutation lock production contract.*"
            "SourceMutationLock__SqlAcquireTimeoutSeconds.*reviewed production value '30'",
        )

    def test_rejects_unbounded_sql_source_mutation_lock_cleanup_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  SourceMutationLock__SqlCleanupTimeoutSeconds: "15"\n',
                '  SourceMutationLock__SqlCleanupTimeoutSeconds: "0"\n',
            ),
            "bounded SQL source mutation lock production contract.*"
            "SourceMutationLock__SqlCleanupTimeoutSeconds.*reviewed production value '15'",
        )

    def test_rejects_role_override_of_sql_source_mutation_lock_cleanup_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  SourceMutationLock__RequireGitWorktreeCustody: "true"\n',
                '  SourceMutationLock__RequireGitWorktreeCustody: "true"\n'
                '  SourceMutationLock__SqlCleanupTimeoutSeconds: "15"\n',
            ),
            "bounded SQL source mutation lock production contract Worker role override.*"
            "SourceMutationLock__SqlCleanupTimeoutSeconds",
        )

    def test_rejects_role_override_of_sql_source_mutation_lock_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  SourceMutationLock__RequireGitWorktreeCustody: "true"\n',
                '  SourceMutationLock__RequireGitWorktreeCustody: "true"\n'
                '  SourceMutationLock__SqlAcquireTimeoutSeconds: "30"\n',
            ),
            "bounded SQL source mutation lock production contract Worker role override.*"
            "SourceMutationLock__SqlAcquireTimeoutSeconds",
        )

    def test_rejects_azure_release_validator_stability_recheck_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_azure_key_vault_release_manifest.py",
                "def verify_unchanged(",
                "def verify_unbound(",
            ),
            "environment-bound Azure Key Vault release manifest validator is missing required fragment",
        )

    def test_rejects_azure_release_validator_toolchain_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_azure_key_vault_release_manifest.py",
                'TOOLCHAIN_SCHEMA = "coding-agent-azure-key-vault-release-toolchain/v1"',
                'TOOLCHAIN_SCHEMA = "coding-agent-azure-key-vault-release-toolchain/removed"',
            ),
            "environment-bound Azure Key Vault release manifest validator is missing required fragment",
        )

    def test_rejects_azure_release_validator_helper_digest_test_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_azure_key_vault_release_manifest.py",
                "test_rejects_overlay_helper_digest_drift",
                "test_removed_overlay_helper_digest_drift",
            ),
            "environment-bound Azure Key Vault release manifest mutation tests is missing required fragment",
        )

    def test_rejects_azure_release_validator_digest_mutation_test_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_azure_key_vault_release_manifest.py",
                "test_rejects_expectations_digest_mismatch",
                "test_removed_expectations_digest_mismatch",
            ),
            "environment-bound Azure Key Vault release manifest mutation tests is missing required fragment",
        )

    def test_rejects_azure_release_documentation_scope_boundary_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes-overlays/azure-key-vault/README.md",
                "This validator covers the Azure signer release boundary only.",
                "This validator covers every production release boundary.",
            ),
            "Azure Key Vault overlay release documentation is missing required fragment",
        )

    def test_rejects_azure_release_toolchain_trust_root_boundary_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/production-agent-reference-review.md",
                "外部信任根边界",
                "内部自证即可",
            ),
            "Azure Key Vault reference review is missing required fragment",
        )

    def test_rejects_workspace_csi_lifecycle_protected_uid_cli_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_workspace_csi_lifecycle_acceptance.py",
                '    parser.add_argument("--expected-target-node-uid", required=True)\n',
                "",
            ),
            "workspace CSI lifecycle evidence validator.*expected-target-node-uid",
        )

    def test_rejects_workspace_csi_lifecycle_attachment_identity_compare_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py",
                "    if target_attachment_uid == source_attachment_uid:\n",
                "    if False:\n",
            ),
            "workspace CSI lifecycle acceptance runner.*target_attachment_uid",
        )

    def test_rejects_workspace_csi_lifecycle_canary_exact_compare_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py",
                '    if target_probe["canarySha256"] != source_probe["canarySha256"]:\n',
                "    if False:\n",
            ),
            "workspace CSI lifecycle acceptance runner.*canarySha256",
        )

    def test_rejects_workspace_csi_lifecycle_target_create_before_source_detach(self) -> None:
        self.validate_mutation(
            lambda root: self.swap_once(
                root,
                "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py",
                '    timeline.record("source-detached")\n',
                '        name=state.target_pod_name,\n',
            ),
            "workspace CSI lifecycle source detach and target create ordering",
        )

    def test_rejects_workspace_csi_lifecycle_retained_custody_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py",
                '            "pvcRetainedForCustody": retained,\n',
                '            "pvcRetainedForCustody": False,\n',
            ),
            "workspace CSI lifecycle acceptance runner.*pvcRetainedForCustody",
        )

    def test_rejects_workspace_csi_lifecycle_raw_evidence_guard_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_workspace_csi_lifecycle_acceptance.py",
                "def validate_no_raw_inputs(value: object, expected: EvidenceExpectations) -> None:\n",
                "def allow_raw_inputs(value: object, expected: EvidenceExpectations) -> None:\n",
            ),
            "workspace CSI lifecycle evidence validator.*validate_no_raw_inputs",
        )

    def test_rejects_workspace_csi_lifecycle_node_control_mutation_rbac(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/operations/workspace-csi-lifecycle-acceptance-rbac.yaml",
                '    resources: ["nodes"]\n',
                '  - apiGroups: [""]\n    resources: ["persistentvolumes"]',
                '    verbs: ["get", "list"]\n',
                '    verbs: ["get", "list", "watch", "delete"]\n',
            ),
            "workspace CSI lifecycle acceptance RBAC.*forbidden",
        )

    def test_rejects_workspace_csi_lifecycle_custody_acknowledgement_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py",
                '    value.add_argument("--acknowledge-retained-volume-custody", required=True, choices=("yes",))\n',
                '    value.add_argument("--acknowledge-retained-volume-custody", required=True)\n',
            ),
            "workspace CSI lifecycle acceptance runner.*acknowledge-retained-volume-custody",
        )

    def test_rejects_workspace_csi_lifecycle_pre_post_pvc_failure_custody_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_workspace_csi_lifecycle_acceptance.py",
                "    if manual_cleanup != pvc_retained:\n",
                "    if False:\n",
            ),
            "workspace CSI lifecycle evidence validator.*manual_cleanup",
        )

    def test_rejects_csi_probe_release_without_second_independent_build(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Independently rebuild and push CSI probe candidate by digest\n",
                "      - name: Require exact independent digest reproducibility\n",
                "        uses: docker/build-push-action@10e90e3645eae34f1e60eeb005ba3a3d33f178e8\n",
                "        run: echo verification build removed\n",
            ),
            "CSI probe independent builds",
        )

    def test_rejects_csi_probe_release_without_exact_digest_equality(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                '          if [[ "${VERIFICATION_DIGEST}" != "${PRIMARY_DIGEST}" ]]; then\n',
                '          if [[ "${VERIFICATION_DIGEST}" == "${PRIMARY_DIGEST}" ]]; then\n',
            ),
            "CSI probe exact digest reproducibility gate",
        )

    def test_rejects_csi_probe_scan_drifting_from_digest_to_tag(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Scan exact CSI probe digest for HIGH and CRITICAL vulnerabilities\n",
                "      - name: Generate CycloneDX SBOM for exact CSI probe digest\n",
                '            "${CSI_PROBE_IMAGE}@${CSI_PROBE_DIGEST}"\n',
                '            "${CSI_PROBE_IMAGE}:${GITHUB_REF_NAME}"\n',
            ),
            "CSI probe exact-digest vulnerability scan",
        )

    def test_rejects_csi_probe_scan_without_high_critical_exit_gate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "            --exit-code 1 \\\n",
                "            --exit-code 0 \\\n",
            ),
            "CSI probe exact-digest vulnerability scan",
        )

    def test_rejects_csi_probe_release_without_cyclonedx_sbom(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "            --format cyclonedx \\\n",
                "            --format json \\\n",
            ),
            "CSI probe exact-digest SBOM evidence",
        )

    def test_rejects_csi_probe_build_job_with_oidc_permission(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "  build_scan:\n",
                "  attest_inventory:\n",
                "      packages: write # Push only untagged CSI probe candidates for comparison.\n",
                "      packages: write # Push only untagged CSI probe candidates for comparison.\n      id-token: write # forbidden privilege regression\n",
            ),
            "CSI probe build/scan job permissions must be exactly",
        )

    def test_rejects_csi_probe_attestation_job_without_scan_dependency(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "    needs: build_scan\n",
                "    # scan dependency removed\n",
            ),
            "CSI probe attestation job dependency",
        )

    def test_rejects_csi_probe_attestation_subject_digest_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Attest exact CSI probe build provenance\n",
                "      - name: Attest exact CSI probe CycloneDX SBOM\n",
                "          subject-digest: ${{ env.CSI_PROBE_DIGEST }}\n",
                "          subject-digest: sha256:0000000000000000000000000000000000000000000000000000000000000000\n",
            ),
            "CSI probe exact-subject attestations",
        )

    def test_rejects_csi_probe_release_without_registry_attestation_verification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "              --bundle-from-oci \\\n",
                "              --bundle \"${bundle}\" \\\n",
            ),
            "CSI probe current and registry attestation verification",
        )

    def test_rejects_csi_probe_inventory_without_protected_expected_source_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                '            --expected-source-commit "${SOURCE_COMMIT}" \\\n',
                "",
            ),
            "CSI probe protected release inventory binding",
        )

    def test_rejects_csi_probe_mutable_tag_publication(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                ".github/workflows/release-csi-probe-image.yml",
                "      - name: Build and push untagged unattested CSI probe candidate by digest\n",
                "      - name: Start independent CSI probe verification explicit entitlement-free BuildKit daemon\n",
                "          file: Dockerfile.csi-probe\n",
                "          file: Dockerfile.csi-probe\n          tags: ${{ steps.image.outputs.repository }}:${{ steps.source.outputs.version }}\n",
            ),
            "forbidden mutable image tag publication",
        )

    def test_rejects_workspace_pvc_without_reviewed_storage_class(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/persistent-volume-claims.yaml",
                "  storageClassName: coding-agent-workspace-rwop\n",
                "",
            ),
            "workspace PVC.*storageClassName.*coding-agent-workspace-rwop",
        )

    def test_rejects_workspace_pvc_storage_class_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/persistent-volume-claims.yaml",
                "  storageClassName: coding-agent-workspace-rwop\n",
                "  storageClassName: unreviewed-workspace-class\n",
            ),
            "workspace PVC.*storageClassName.*coding-agent-workspace-rwop",
        )

    def test_rejects_workspace_pvc_read_write_many(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/persistent-volume-claims.yaml",
                "    - ReadWriteOncePod\n",
                "    - ReadWriteMany\n",
            ),
            "workspace PVC.*ReadWriteOncePod",
        )

    def test_rejects_workspace_pvc_read_write_once_node_scope(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/persistent-volume-claims.yaml",
                "    - ReadWriteOncePod\n",
                "    - ReadWriteOnce\n",
            ),
            "workspace PVC.*ReadWriteOncePod",
        )

    def test_rejects_api_deployment_replica_ownership_conflict(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "spec:\n  # Replica ownership belongs exclusively to coding-agent-api HPA.",
                "spec:\n  replicas: 2\n  # Replica ownership belongs exclusively to coding-agent-api HPA.",
            ),
            "API Deployment must omit spec.replicas",
        )

    def test_rejects_hpa_scale_target_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/horizontal-pod-autoscaler.yaml",
                "    name: coding-agent-api\n  minReplicas: 2",
                "    name: coding-agent-worker\n  minReplicas: 2",
            ),
            "API HorizontalPodAutoscaler must match",
        )

    def test_rejects_hpa_replica_bound_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/horizontal-pod-autoscaler.yaml",
                "  maxReplicas: 8\n",
                "  maxReplicas: 80\n",
            ),
            "API HorizontalPodAutoscaler must match",
        )

    def test_rejects_hpa_cpu_target_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/horizontal-pod-autoscaler.yaml",
                "          averageUtilization: 65\n",
                "          averageUtilization: 95\n",
            ),
            "API HorizontalPodAutoscaler must match",
        )

    def test_rejects_hpa_scale_down_stabilization_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/horizontal-pod-autoscaler.yaml",
                "      stabilizationWindowSeconds: 600\n",
                "      stabilizationWindowSeconds: 0\n",
            ),
            "API HorizontalPodAutoscaler must match",
        )

    def test_rejects_missing_hpa_kustomization_resource(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/kustomization.yaml",
                "  - horizontal-pod-autoscaler.yaml\n",
                "",
            ),
            "Kustomization.*horizontal-pod-autoscaler.yaml",
        )

    def test_rejects_missing_priority_class_kustomization_resource(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/kustomization.yaml",
                "  - priority-classes.yaml\n",
                "",
            ),
            "Kustomization.*priority-classes.yaml",
        )

    def test_rejects_api_priority_class_reference_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "      priorityClassName: coding-agent-api-critical\n",
                "      priorityClassName: coding-agent-worker-critical\n",
            ),
            "API Deployment must reference PriorityClass coding-agent-api-critical",
        )

    def test_rejects_worker_priority_class_reference_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "      priorityClassName: coding-agent-worker-critical\n",
                "      priorityClassName: coding-agent-api-critical\n",
            ),
            "Worker Deployment must reference PriorityClass coding-agent-worker-critical",
        )

    def test_rejects_global_default_priority_class(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/priority-classes.yaml",
                "  name: coding-agent-api-critical\n",
                "---\n",
                "globalDefault: false\n",
                "globalDefault: true\n",
            ),
            "coding-agent-api-critical must declare globalDefault: false",
        )

    def test_rejects_preempting_priority_class(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/priority-classes.yaml",
                "  name: coding-agent-api-critical\n",
                "---\n",
                "preemptionPolicy: Never\n",
                "preemptionPolicy: PreemptLowerPriority\n",
            ),
            "coding-agent-api-critical must declare preemptionPolicy: Never",
        )

    def test_rejects_priority_class_value_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/priority-classes.yaml",
                "  name: coding-agent-worker-critical\n",
                "description: Non-preempting priority for the durable execution worker.\n",
                "value: 90000\n",
                "value: 110000\n",
            ),
            "coding-agent-worker-critical must declare value 90000",
        )

    def test_rejects_namespaced_priority_class(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/priority-classes.yaml",
                "  name: coding-agent-api-critical\n",
                "---\n",
                "  name: coding-agent-api-critical\n",
                "  name: coding-agent-api-critical\n  namespace: coding-agent-system\n",
            ),
            "cluster-scoped and must not declare metadata.namespace",
        )

    def test_orders_kubernetes_yaml_scan_by_repository_relative_posix_path(self) -> None:
        root = Path("fixture")
        unordered = [
            root / "z-overlay" / "workload.yaml",
            root / "horizontal-pod-autoscaler.yaml",
            root / "a-base" / "workload.yaml",
        ]
        with mock.patch.object(Path, "rglob", return_value=unordered):
            observed = kubernetes_contract.ordered_kubernetes_yaml_paths(root)

        self.assertEqual(
            [path.relative_to(root).as_posix() for path in observed],
            [
                "a-base/workload.yaml",
                "horizontal-pod-autoscaler.yaml",
                "z-overlay/workload.yaml",
            ],
        )

    def test_rejects_additional_worker_hpa_manifest(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "deploy/kubernetes/worker-horizontal-pod-autoscaler.yaml"
            path.write_text(
                "apiVersion: autoscaling/v2\nkind: HorizontalPodAutoscaler\nmetadata:\n"
                "  name: coding-agent-worker\nspec:\n  scaleTargetRef:\n"
                "    apiVersion: apps/v1\n    kind: Deployment\n    name: coding-agent-worker\n"
                "  minReplicas: 1\n  maxReplicas: 2\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "Worker HorizontalPodAutoscaler is forbidden")

    def test_rejects_multiple_workers_before_distributed_cleanup_custody_exists(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "  replicas: 1\n",
                "  replicas: 2\n",
            ),
            "Worker Deployment.*exactly one replica",
        )

    def test_rejects_worker_workspace_claim_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: workspace\n          persistentVolumeClaim:\n",
                "        # The Worker uses a distinct OTLP client identity",
                "            claimName: coding-agent-workspace\n",
                "            claimName: coding-agent-workspace-other\n",
            ),
            "Worker Deployment workspace.*coding-agent-workspace",
        )

    def test_rejects_cleanup_rollback_preflight_workspace_claim_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "            claimName: coding-agent-workspace\n",
                "            claimName: coding-agent-workspace-other\n",
            ),
            "cleanup rollback preflight workspace.*coding-agent-workspace",
        )

    def test_rejects_cleanup_preflight_missing_pod_failure_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  podFailurePolicy:\n",
                "  removedPodFailurePolicy:\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_non_failing_usage_error(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "      - action: FailJob\n",
                "      - action: Count\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_wrong_policy_container(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "          containerName: preflight\n",
                "          containerName: worker\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_broadened_permanent_exit_codes(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "          values: [2]\n",
                "          values: [2, 3, 4]\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_disruption_counting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "      - action: Ignore\n",
                "      - action: Count\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_wrong_disruption_condition(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "          - type: DisruptionTarget\n",
                "          - type: Ready\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_reordered_failure_policy(self) -> None:
        expected = """  podFailurePolicy:
    rules:
      - action: FailJob
        onExitCodes:
          containerName: preflight
          operator: In
          values: [2]
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
  podReplacementPolicy: Failed
"""
        reordered = """  podFailurePolicy:
    rules:
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
      - action: FailJob
        onExitCodes:
          containerName: preflight
          operator: In
          values: [2]
  podReplacementPolicy: Failed
"""
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                expected,
                reordered,
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_eager_pod_replacement(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  podReplacementPolicy: Failed\n",
                "  podReplacementPolicy: TerminatingOrFailed\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_retry_budget_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  backoffLimit: 0\n",
                "  backoffLimit: 1\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_deadline_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  activeDeadlineSeconds: 900\n",
                "  activeDeadlineSeconds: 1800\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_ttl_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  ttlSecondsAfterFinished: 86400\n",
                "  ttlSecondsAfterFinished: 0\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_cleanup_preflight_container_restart(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "      restartPolicy: Never\n",
                "      restartPolicy: OnFailure\n",
            ),
            "cleanup rollback preflight pod failure policy",
        )

    def test_rejects_readiness_timeout_without_application_margin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            timeoutSeconds: 7\n",
                "            timeoutSeconds: 5\n",
            ),
            "API Deployment readinessProbe timeoutSeconds must exceed the 6-second application readiness deadline",
        )

    def test_rejects_readiness_timeout_at_probe_cadence(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            timeoutSeconds: 7\n",
                "            timeoutSeconds: 10\n",
            ),
            "Worker Deployment readinessProbe timeoutSeconds must remain below periodSeconds",
        )

    def test_rejects_missing_readiness_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            timeoutSeconds: 7\n",
                "",
            ),
            "API Deployment readinessProbe must declare exactly one timeoutSeconds; observed 0",
        )

    def test_rejects_unreviewed_readiness_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            timeoutSeconds: 7\n",
                "            timeoutSeconds: 8\n",
            ),
            "Worker Deployment readinessProbe timeoutSeconds must be exactly '7'",
        )

    def test_rejects_health_probe_on_public_application_listener(self) -> None:
        for deployment, context in (
            ("deploy/kubernetes/api-deployment.yaml", "API"),
            ("deploy/kubernetes/worker-deployment.yaml", "Worker"),
        ):
            with self.subTest(deployment=deployment):
                startup_probe = (
                    "          startupProbe:\n"
                    "            httpGet:\n"
                    "              path: /health/live\n"
                    "              port: management-http\n"
                )
                self.validate_mutation(
                    lambda root, deployment=deployment, startup_probe=startup_probe: self.replace_once(
                        root,
                        deployment,
                        startup_probe,
                        startup_probe.replace("port: management-http", "port: http"),
                    ),
                    "must contain 3 occurrence.*port: management-http.*observed 2",
                )

    def test_rejects_public_service_exposure_of_management_listener(self) -> None:
        public_port = (
            "    - name: http\n"
            "      port: 80\n"
            "      targetPort: http\n"
            "      protocol: TCP\n"
            "      appProtocol: http\n"
        )
        management_port = (
            "    - name: management-http\n"
            "      port: 8081\n"
            "      targetPort: management-http\n"
            "      protocol: TCP\n"
            "      appProtocol: http\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/services.yaml",
                "  name: coding-agent\n",
                "---\n",
                public_port,
                public_port + management_port,
            ),
            "public Service.*(?:8081|management-http|port: )",
        )

    def test_rejects_network_policy_exposure_of_management_listener(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "  name: allow-api-ingress\n",
                "---\n",
                "        - protocol: TCP\n          port: 8080\n",
                "        - protocol: TCP\n          port: 8080\n"
                "        - protocol: TCP\n          port: 8081\n",
            ),
            "API ingress NetworkPolicy.*forbidden fragment: port: 8081",
        )

    def test_rejects_role_override_of_management_listener(self) -> None:
        marker = '  AgentApi__RequireApiKey: "true"\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentManagementListener__Port: "8082"\n',
            ),
            "management listener production contract API role override.*AgentManagementListener__Port",
        )

    def test_rejects_workload_override_of_management_listener(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: AgentManagementListener__Enabled\n"
                + '              value: "false"\n',
            ),
            "management listener production contract Worker workload override.*AgentManagementListener__Enabled",
        )

    def test_rejects_missing_application_readiness_deadline(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentReadiness__HardDeadlineSeconds: "6"\n',
                "",
            ),
            "AgentReadiness__HardDeadlineSeconds",
        )

    def test_rejects_missing_readiness_waiter_limit(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentReadiness__MaximumConcurrentWaiters: "64"\n',
                "",
            ),
            "AgentReadiness__MaximumConcurrentWaiters",
        )

    def test_rejects_unreviewed_readiness_waiter_limit(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentReadiness__MaximumConcurrentWaiters: "64"',
                '  AgentReadiness__MaximumConcurrentWaiters: "65"',
            ),
            "AgentReadiness__MaximumConcurrentWaiters.*reviewed production value 64",
        )

    def test_rejects_application_readiness_deadline_without_dependency_margin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentReadiness__HardDeadlineSeconds: "6"',
                '  AgentReadiness__HardDeadlineSeconds: "5"',
            ),
            "reviewed production value 6",
        )

    def test_rejects_application_readiness_deadline_at_kubelet_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentReadiness__HardDeadlineSeconds: "6"',
                '  AgentReadiness__HardDeadlineSeconds: "7"',
            ),
            "reviewed production value 6",
        )

    def test_rejects_role_override_of_application_readiness_deadline(self) -> None:
        marker = '  AgentApi__RequireApiKey: "true"\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentReadiness__HardDeadlineSeconds: "7"\n',
            ),
            "API role ConfigMap.*forbidden.*AgentReadiness",
        )

    def test_rejects_workload_override_of_application_readiness_deadline(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: AgentReadiness__HardDeadlineSeconds\n"
                + '              value: "5"\n',
            ),
            "Worker Deployment.*forbidden.*AgentReadiness",
        )

    def test_rejects_missing_otlp_insecure_endpoint_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  OpenTelemetry__Otlp__AllowInsecureEndpoint: "false"\n',
                "",
            ),
            "OpenTelemetry__Otlp__AllowInsecureEndpoint",
        )

    def test_rejects_plaintext_otlp_endpoint(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "OpenTelemetry__Otlp__Endpoint: https://otel-collector.observability.svc.cluster.local:4317",
                "OpenTelemetry__Otlp__Endpoint: http://otel-collector.observability.svc.cluster.local:4317",
            ),
            "OpenTelemetry__Otlp__Endpoint.*reviewed production value https",
        )

    def test_rejects_enabled_otlp_insecure_endpoint_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                'OpenTelemetry__Otlp__AllowInsecureEndpoint: "false"',
                'OpenTelemetry__Otlp__AllowInsecureEndpoint: "true"',
            ),
            "AllowInsecureEndpoint.*reviewed production value false",
        )

    def test_rejects_role_otlp_insecure_endpoint_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__Backend: Docker\n",
                '  OpenTelemetry__Otlp__AllowInsecureEndpoint: "false"\n'
                "  AgentExecution__Backend: Docker\n",
            ),
            "Worker role ConfigMap.*forbidden.*AllowInsecureEndpoint",
        )

    def test_rejects_workload_otlp_insecure_endpoint_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OpenTelemetry__Otlp__AllowInsecureEndpoint\n"
                + '              value: "false"\n',
            ),
            "Worker Deployment.*forbidden.*AllowInsecureEndpoint",
        )

    def test_rejects_missing_otlp_compression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  OpenTelemetry__Otlp__Compression: None\n",
                "",
            ),
            "OpenTelemetry__Otlp__Compression",
        )

    def test_rejects_gzip_otlp_compression_in_reviewed_baseline(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "OpenTelemetry__Otlp__Compression: None",
                "OpenTelemetry__Otlp__Compression: Gzip",
            ),
            "OpenTelemetry__Otlp__Compression.*reviewed production value None",
        )

    def test_rejects_role_otlp_compression_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__Backend: Docker\n",
                "  OpenTelemetry__Otlp__Compression: None\n"
                "  AgentExecution__Backend: Docker\n",
            ),
            "Worker role ConfigMap.*forbidden.*OpenTelemetry__Otlp__Compression",
        )

    def test_rejects_workload_otlp_compression_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OpenTelemetry__Otlp__Compression\n"
                + "              value: None\n",
            ),
            "Worker Deployment.*forbidden.*OpenTelemetry__Otlp__Compression",
        )

    def test_rejects_standard_otlp_compression_environment_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OTEL_EXPORTER_OTLP_COMPRESSION\n"
                + "              value: gzip\n",
            ),
            "Worker Deployment.*forbidden.*OTEL_EXPORTER_OTLP_COMPRESSION",
        )


    def test_rejects_empty_or_top_level_wildcard_allowed_hosts(self) -> None:
        reviewed = (
            "coding-agent;coding-agent.coding-agent-system.svc;coding-agent-operator;"
            "coding-agent-operator.coding-agent-system.svc;coding-agent-worker;"
            "coding-agent-worker.coding-agent-system.svc;coding-agent.example.internal"
        )
        invalid_values = (
            (";", "non-empty explicit allowlist"),
            (f"*;{reviewed}", "top-level wildcard"),
            (f"0.0.0.0;{reviewed}", "top-level wildcard"),
            (f"[::];{reviewed}", "top-level wildcard"),
        )
        for value, expected_error in invalid_values:
            with self.subTest(value=value):
                self.validate_mutation(
                    lambda root, replacement=value: self.replace_once(
                        root,
                        "deploy/kubernetes/configmap.yaml",
                        f"  AllowedHosts: {reviewed}\n",
                        f"  AllowedHosts: {replacement}\n",
                    ),
                    rf".*AllowedHosts.*{expected_error}",
                )
    def test_rejects_ambient_forwarded_headers_environment(self) -> None:
        variable_names = (
            "ASPNETCORE_FORWARDEDHEADERS_ENABLED",
            "DOTNET_FORWARDEDHEADERS_ENABLED",
            "ForwardedHeaders_Enabled",
        )
        for variable_name in variable_names:
            with self.subTest(variable=variable_name, source="configmap"):
                self.validate_mutation(
                    lambda root, name=variable_name: self.replace_once(
                        root,
                        "deploy/kubernetes/configmap.yaml",
                        '  ASPNETCORE_HTTP_PORTS: "8080"\n',
                        f'  ASPNETCORE_HTTP_PORTS: "8080"\n  {name}: true\n',
                    ),
                    rf"Kubernetes ConfigMap manifest.*forbidden.*{variable_name}",
                )
            with self.subTest(variable=variable_name, source="workload"):
                marker = "            - name: AgentHost__Role\n              value: Worker\n"
                self.validate_mutation(
                    lambda root, name=variable_name: self.replace_once(
                        root,
                        "deploy/kubernetes/worker-deployment.yaml",
                        marker,
                        marker + f"            - name: {name}\n              value: true\n",
                    ),
                    rf"Worker Deployment.*forbidden.*{variable_name}",
                )

    def test_rejects_mutable_env_from_configmaps(self) -> None:
        for name in (
            "coding-agent-config",
            "coding-agent-api-config",
            "coding-agent-worker-config",
        ):
            with self.subTest(configmap=name):
                self.validate_mutation(
                    lambda root, configmap=name: self.replace_once(
                        root,
                        "deploy/kubernetes/configmap.yaml",
                        f"  name: {configmap}\n  namespace: coding-agent-system\nimmutable: true\n",
                        f"  name: {configmap}\n  namespace: coding-agent-system\n",
                    ),
                    f"{name} envFrom ConfigMap immutability contract.*immutable: true",
                )

    def test_rejects_runtime_profiler_environment_in_configmap(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  OpenTelemetry__Otlp__Compression: None\n",
                "  OpenTelemetry__Otlp__Compression: None\n"
                "  CORECLR_PROFILER_PATH: /private/tenant-profiler.so\n",
            ),
            "Kubernetes ConfigMap manifest.*forbidden.*CORECLR_PROFILER_PATH",
        )

    def test_rejects_runtime_auto_instrumentation_prefix_in_role_configmap(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__Backend: Docker\n",
                "  OTEL_DOTNET_AUTO_HOME: /private/otel-auto\n"
                "  AgentExecution__Backend: Docker\n",
            ),
            "Kubernetes ConfigMap manifest.*forbidden runtime instrumentation.*OTEL_DOTNET_AUTO_",
        )

    def test_rejects_runtime_startup_hook_environment_in_workload(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: DOTNET_STARTUP_HOOKS\n"
                + "              value: /private/tenant-hook.dll\n",
            ),
            "Worker Deployment.*forbidden.*DOTNET_STARTUP_HOOKS",
        )

    def test_rejects_runtime_auto_instrumentation_prefix_in_workload(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Api\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                marker,
                marker
                + "            - name: OTEL_DOTNET_EXPERIMENTAL_HTTPCLIENT_ENABLE_TRACE_CONTEXT_PROPAGATION\n"
                + '              value: "true"\n',
            ),
            "API Deployment.*forbidden runtime instrumentation.*OTEL_DOTNET_EXPERIMENTAL_",
        )

    def test_rejects_standard_otlp_headers_environment_in_configmap(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  OpenTelemetry__Otlp__Compression: None\n",
                "  OpenTelemetry__Otlp__Compression: None\n"
                "  OTEL_EXPORTER_OTLP_HEADERS: Authorization=Bearer%20secret\n",
            ),
            "Kubernetes ConfigMap manifest.*forbidden.*OTEL_EXPORTER_OTLP_HEADERS",
        )

    def test_rejects_signal_otlp_protocol_environment_in_workload(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OTEL_EXPORTER_OTLP_TRACES_PROTOCOL\n"
                + "              value: http/protobuf\n",
            ),
            "Worker Deployment.*forbidden.*OTEL_EXPORTER_OTLP_TRACES_PROTOCOL",
        )

    def test_rejects_standard_otlp_timeout_environment_in_role_configmap(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__Backend: Docker\n",
                "  OTEL_EXPORTER_OTLP_TIMEOUT: '1'\n"
                "  AgentExecution__Backend: Docker\n",
            ),
            "Kubernetes ConfigMap manifest.*forbidden.*OTEL_EXPORTER_OTLP_TIMEOUT",
        )

    def test_rejects_otlp_custom_ca_environment_in_configmap(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  OpenTelemetry__Otlp__Compression: None\n",
                "  OpenTelemetry__Otlp__Compression: None\n"
                "  OTEL_EXPORTER_OTLP_CERTIFICATE: /private/collector-ca.pem\n",
            ),
            "Kubernetes ConfigMap manifest.*forbidden.*OTEL_EXPORTER_OTLP_CERTIFICATE",
        )

    def test_rejects_otlp_client_certificate_environment_in_role_configmap(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__Backend: Docker\n",
                "  OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE: /private/client.pem\n"
                "  AgentExecution__Backend: Docker\n",
            ),
            "Kubernetes ConfigMap manifest.*forbidden.*OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE",
        )

    def test_rejects_otlp_client_key_environment_in_workload(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OTEL_EXPORTER_OTLP_CLIENT_KEY\n"
                + "              value: /private/client.key\n",
            ),
            "Worker Deployment.*forbidden.*OTEL_EXPORTER_OTLP_CLIENT_KEY",
        )

    def test_rejects_missing_otlp_mutual_tls_requirement(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  OpenTelemetry__RequireMutualTlsInProduction: "true"\n',
                "",
            ),
            "OTLP client mTLS materialization contract.*RequireMutualTlsInProduction",
        )

    def test_rejects_disabled_otlp_mutual_tls_requirement(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                'OpenTelemetry__RequireMutualTlsInProduction: "true"',
                'OpenTelemetry__RequireMutualTlsInProduction: "false"',
            ),
            "OTLP client mTLS materialization contract.*RequireMutualTlsInProduction",
        )

    def test_rejects_missing_otlp_client_key_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  OpenTelemetry__Otlp__TlsClientKeyPath: "
                "/var/run/secrets/coding-agent/otlp-client/key.pem\n",
                "",
            ),
            "OTLP client mTLS materialization contract.*TlsClientKeyPath",
        )

    def test_rejects_unreviewed_otlp_client_certificate_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "/var/run/secrets/coding-agent/otlp-client/cert.pem",
                "/private/unreviewed-client.pem",
            ),
            "OTLP client mTLS materialization contract.*TlsClientCertificatePath",
        )

    def test_rejects_role_override_of_otlp_tls_material_path(self) -> None:
        marker = '  AgentApi__RequireApiKey: "true"\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker
                + "  OpenTelemetry__Otlp__TlsCaCertificatePath: "
                + "/private/role-ca.pem\n",
            ),
            "API role ConfigMap.*forbidden.*TlsCaCertificatePath",
        )

    def test_rejects_workload_override_of_otlp_tls_material_path(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OpenTelemetry__Otlp__TlsClientKeyPath\n"
                + "              value: /private/workload.key\n",
            ),
            "Worker OTLP client mTLS materialization contract.*TlsClientKeyPath",
        )

    def test_rejects_missing_api_otlp_tls_materializer(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-otlp-client-tls\n",
                "        - name: disabled-otlp-client-tls\n",
            ),
            "API OTLP client mTLS materialization contract.*reviewed materializers",
        )

    def test_rejects_worker_otlp_tls_materializer_image_drift(self) -> None:
        image = "registry.example.invalid/coding-agent-api@sha256:" + ("0" * 64)
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: materialize-otlp-client-tls\n",
                "      containers:\n",
                image,
                "registry.example.invalid/coding-agent-api@sha256:" + ("1" * 64),
            ),
            "Worker .*same exact digest-pinned image",
        )

    def test_rejects_group_readable_materialized_otlp_private_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-otlp-client-tls\n",
                "        - name: materialize-operator-server-tls\n",
                '                install -m 0400 -- "${source_path}" "${destination_path}"\n',
                '                install -m 0440 -- "${source_path}" "${destination_path}"\n',
            ),
            "API OTLP client mTLS materialization contract.*command",
        )

    def test_rejects_application_mounting_projected_otlp_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            - name: otlp-client-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/otlp-client\n"
                "              readOnly: true\n",
                "            - name: otlp-client-tls-source\n"
                "              mountPath: /var/run/secrets/coding-agent/otlp-client\n"
                "              readOnly: true\n",
            ),
            "API OTLP client mTLS materialization contract",
        )

    def test_rejects_writable_application_otlp_tls_snapshot_mount(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            - name: otlp-client-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/otlp-client\n"
                "              readOnly: true\n",
                "            - name: otlp-client-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/otlp-client\n"
                "              readOnly: false\n",
            ),
            "API OTLP client mTLS materialization contract",
        )

    def test_rejects_disk_backed_otlp_tls_material_snapshot(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: otlp-client-tls-material\n"
                "          emptyDir:\n"
                "            medium: Memory\n"
                "            sizeLimit: 4Mi\n",
                "        - name: otlp-client-tls-material\n"
                "          emptyDir:\n"
                "            sizeLimit: 4Mi\n",
            ),
            "API OTLP client mTLS materialization contract.*emptyDir",
        )

    def test_rejects_cross_role_otlp_client_identity(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "secretName: coding-agent-worker-otlp-client-tls-v0000",
                "secretName: coding-agent-api-otlp-client-tls-v0000",
            ),
            "Worker OTLP client mTLS materialization contract",
        )

    def test_rejects_mutable_api_otlp_tls_secret_example(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  name: coding-agent-api-otlp-client-tls-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n"
                "immutable: true\n",
                "  name: coding-agent-api-otlp-client-tls-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n",
            ),
            "API OTLP client mTLS materialization contract.*immutable: true",
        )

    def test_rejects_broader_projected_otlp_private_key_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            secretName: coding-agent-api-otlp-client-tls-v0000\n"
                "            optional: false\n"
                "            defaultMode: 288\n"
                "            items:\n"
                "              - key: ca.pem\n"
                "                path: ca.pem\n"
                "                mode: 288\n"
                "              - key: cert.pem\n"
                "                path: cert.pem\n"
                "                mode: 288\n"
                "              - key: key.pem\n"
                "                path: key.pem\n"
                "                mode: 288\n",
                "            secretName: coding-agent-api-otlp-client-tls-v0000\n"
                "            optional: false\n"
                "            defaultMode: 288\n"
                "            items:\n"
                "              - key: ca.pem\n"
                "                path: ca.pem\n"
                "                mode: 288\n"
                "              - key: cert.pem\n"
                "                path: cert.pem\n"
                "                mode: 288\n"
                "              - key: key.pem\n"
                "                path: key.pem\n"
                "                mode: 292\n",
            ),
            "API OTLP client mTLS materialization contract.*key.pem",
        )

    def test_rejects_disabled_operator_listener(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentOperatorListener__Enabled: "true"\n',
                '  AgentOperatorListener__Enabled: "false"\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract.*AgentOperatorListener__Enabled",
        )

    def test_rejects_operator_listener_port_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentOperatorListener__Port: "8443"\n',
                '  AgentOperatorListener__Port: "9443"\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract.*AgentOperatorListener__Port",
        )

    def test_rejects_missing_operator_tls_materializer(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "        - name: disabled-operator-server-tls\n",
            ),
            "reviewed materializers",
        )

    def test_rejects_missing_operator_tls_materializer_behavioral_test(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_operator_tls_materializer.py",
                "class OperatorTlsMaterializerTests(unittest.TestCase):",
                "class DisabledOperatorTlsMaterializerTests(unittest.TestCase):",
            ),
            "dedicated operator mTLS listener Kubernetes contract behavioral regression test.*OperatorTlsMaterializerTests",
        )

    def test_rejects_operator_tls_materializer_behavioral_test_using_shell(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_operator_tls_materializer.py",
                "            shell=False,\n",
                "            shell=True,\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract behavioral regression test.*shell=False",
        )

    def test_rejects_operator_tls_materializer_without_native_sidecar_restart_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "          restartPolicy: Always\n",
                "          restartPolicy: Never\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*restartPolicy: Always",
        )

    def test_rejects_operator_tls_materializer_command_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "            - /usr/local/libexec/materialize-operator-tls\n",
                "            - /bin/sleep\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*command",
        )

    def test_rejects_operator_tls_materializer_without_startup_probe(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "          startupProbe:\n",
                "          disabledStartupProbe:\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*startupProbe",
        )

    def test_rejects_operator_tls_materializer_without_runtime_default_seccomp(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "            seccompProfile:\n              type: RuntimeDefault\n",
                "            seccompProfile:\n              type: Unconfined\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*securityContext",
        )

    def test_rejects_operator_tls_materializer_running_as_root(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "            runAsUser: 1654\n",
                "            runAsUser: 0\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*securityContext",
        )

    def test_rejects_operator_tls_materializer_without_bounded_resources(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "              memory: 64Mi\n",
                "              memory: 1Gi\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*resources",
        )

    def test_rejects_operator_tls_materializer_mounting_api_secrets(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "            - name: operator-server-tls-material\n"
                "              mountPath: /var/run/coding-agent/operator-server\n",
                "            - name: operator-server-tls-material\n"
                "              mountPath: /var/run/coding-agent/operator-server\n"
                "            - name: api-secret-files\n"
                "              mountPath: /var/run/coding-agent/api-secrets\n"
                "              readOnly: true\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*native sidecar",
        )

    def test_rejects_operator_tls_materializer_environment_overrides(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-operator-server-tls\n",
                "      containers:\n",
                "          imagePullPolicy: IfNotPresent\n",
                "          imagePullPolicy: IfNotPresent\n"
                "          env:\n"
                "            - name: OPERATOR_TLS_MAX_FILE_BYTES\n"
                "              value: '999999999'\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*forbidden fragment.*env",
        )

    def test_rejects_application_mounting_projected_operator_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            - name: operator-server-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/operator-server\n"
                "              readOnly: true\n",
                "            - name: operator-server-tls-source\n"
                "              mountPath: /var/run/secrets/coding-agent/operator-server\n"
                "              readOnly: true\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract",
        )

    def test_rejects_writable_operator_tls_snapshot_mount(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            - name: operator-server-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/operator-server\n"
                "              readOnly: true\n",
                "            - name: operator-server-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/operator-server\n"
                "              readOnly: false\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract",
        )

    def test_rejects_disk_backed_operator_tls_snapshot(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: operator-server-tls-material\n"
                "          emptyDir:\n"
                "            medium: Memory\n"
                "            sizeLimit: 4Mi\n",
                "        - name: operator-server-tls-material\n"
                "          emptyDir:\n"
                "            sizeLimit: 4Mi\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*emptyDir",
        )

    def test_rejects_operator_listener_secret_reuse(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "secretName: coding-agent-operator-server-tls",
                "secretName: coding-agent-api-otlp-client-tls-v0000",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*operator-server-tls-source",
        )

    def test_rejects_immutable_operator_listener_rotation_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  name: coding-agent-operator-server-tls\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n",
                "  name: coding-agent-operator-server-tls\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n"
                "immutable: true\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract mutable rotation Secret",
        )

    def test_rejects_versioned_operator_listener_rotation_secret(self) -> None:
        def mutate(root: Path) -> None:
            self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "secretName: coding-agent-operator-server-tls",
                "secretName: coding-agent-operator-server-tls-v0001",
            )
            self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  name: coding-agent-operator-server-tls\n",
                "  name: coding-agent-operator-server-tls-v0001\n",
            )

        self.validate_mutation(
            mutate,
            "dedicated operator mTLS listener Kubernetes contract",
        )

    def test_rejects_operator_listener_certificate_path_without_current_generation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "/operator-server/current/cert.pem\n",
                "/operator-server/cert.pem\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*ServerCertificatePath",
        )

    def test_rejects_operator_listener_generation_marker_path_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "/operator-server/current/generation\n",
                "/operator-server/current/identity\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*MaterialGenerationPath",
        )

    def test_rejects_operator_listener_tls_handshake_timeout_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentOperatorListener__TlsHandshakeTimeoutSeconds: "5"\n',
                '  AgentOperatorListener__TlsHandshakeTimeoutSeconds: "10"\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract.*TlsHandshakeTimeoutSeconds",
        )

    def test_rejects_operator_listener_reload_interval_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentOperatorListener__ReloadIntervalSeconds: "5"\n',
                '  AgentOperatorListener__ReloadIntervalSeconds: "30"\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract.*ReloadIntervalSeconds",
        )

    def test_rejects_operator_listener_stale_window_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentOperatorListener__MaximumStaleDurationSeconds: "120"\n',
                '  AgentOperatorListener__MaximumStaleDurationSeconds: "3600"\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract.*MaximumStaleDurationSeconds",
        )

    def test_rejects_operator_listener_expiry_warning_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentOperatorListener__ExpiryWarningSeconds: "900"\n',
                '  AgentOperatorListener__ExpiryWarningSeconds: "60"\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract.*ExpiryWarningSeconds",
        )

    def test_rejects_operator_tls_materializer_without_runtime_identity_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                "MATERIALIZER_UID=$(id -u) || exit 1\n",
                "MATERIALIZER_UID=1654\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*MATERIALIZER_UID",
        )

    def test_rejects_operator_tls_materializer_allowing_root_runtime(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                '[ "${MATERIALIZER_UID}" -gt 0 ] || exit 1\n',
                ': # root runtime accepted\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*MATERIALIZER_UID",
        )

    def test_rejects_operator_tls_materializer_behavioral_test_with_shared_log_offset(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_operator_tls_materializer.py",
                "        return self.log_path.read_bytes()\n",
                "        return b""\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract behavioral regression test.*log_path",
        )

    def test_rejects_operator_tls_materializer_without_graceful_signal_exit(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                "trap terminate HUP INT TERM\n",
                "trap cleanup_staging HUP INT TERM\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*trap terminate",
        )

    def test_rejects_operator_tls_materializer_without_copied_content_verification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                '[ "${observed_digest}" = "${expected_digest}" ] || return 1\n',
                ': # copied content digest not checked\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*observed_digest",
        )

    def test_rejects_operator_tls_materializer_behavioral_test_that_skips_missing_tools(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_operator_tls_materializer.py",
                "            self.fail(f\"missing required POSIX command(s): {', '.join(MISSING_COMMANDS)}\")\n",
                '            self.skipTest("missing tools")\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract behavioral regression test.*missing required POSIX",
        )

    def test_rejects_operator_tls_materializer_behavioral_test_hashing_different_manifest(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_operator_tls_materializer.py",
                '        manifest = "\\n".join(\n',
                '        manifest = "".join(\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract behavioral regression test.*manifest",
        )

    def test_rejects_operator_tls_materializer_without_projected_generation_pin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                '    projected_generation=$(readlink "${SOURCE_DIRECTORY}/..data") || return 1\n',
                '    projected_generation=..unsafe\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*readlink",
        )

    def test_rejects_operator_tls_materializer_without_size_limit(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                "validate_source_file() {\n",
                "file_sha256() {\n",
                '    [ "${size}" -le "${MAX_FILE_BYTES}" ] || return 1\n',
                '    test "${size}" -gt 0 || return 1\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*MAX_FILE_BYTES",
        )

    def test_rejects_group_readable_materialized_operator_private_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                "            install -m 0400 -- \\\n",
                "            install -m 0440 -- \\\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*install -m 0400",
        )

    def test_rejects_operator_tls_materializer_without_generation_marker(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                '        printf \'%s\\n\' "${generation}" > "${STAGING_PATH}/generation" || return 1\n',
                '        printf \'%s\\n\' "${generation}" > "${STAGING_PATH}/identity" || return 1\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*generation",
        )

    def test_rejects_non_atomic_operator_tls_current_switch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                '    mv -Tf -- "${temporary_link}" "${DESTINATION_DIRECTORY}/current" || return 1\n',
                '    rm -f -- "${DESTINATION_DIRECTORY}/current" && mv -- "${temporary_link}" "${DESTINATION_DIRECTORY}/current"\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*mv -Tf",
        )

    def test_rejects_unbounded_operator_tls_retry_backoff(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                '        if [ "${backoff}" -gt "${MAX_BACKOFF_SECONDS}" ]; then\n',
                '        if false; then\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*MAX_BACKOFF_SECONDS",
        )

    def test_rejects_unbounded_operator_tls_generation_retention(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/runtime/materialize-operator-tls.sh",
                '            | awk -v retained="${RETAINED_OLD_GENERATIONS}" \'NR > retained { print $2 }\'\n',
                '            | awk \'{ print nothing }\'\n',
            ),
            "dedicated operator mTLS listener Kubernetes contract atomic TLS materializer.*RETAINED_OLD_GENERATIONS",
        )

    def test_rejects_operator_tls_materializer_missing_from_image(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "COPY --chown=0:0 tools/runtime/materialize-operator-tls.sh /usr/local/libexec/materialize-operator-tls\n",
                "COPY --chown=0:0 tools/runtime/materialize-operator-tls.sh /tmp/materialize-operator-tls\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract materializer image packaging",
        )

    def test_rejects_writable_operator_tls_materializer_in_image(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "RUN --network=none chmod 0555 /usr/local/libexec/materialize-operator-tls \\\n",
                "RUN --network=none chmod 0755 /usr/local/libexec/materialize-operator-tls \\\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract materializer image packaging.*0555",
        )

    def test_rejects_public_service_exposing_operator_port(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/services.yaml",
                "      appProtocol: http\n\n\n---\n",
                "      appProtocol: http\n"
                "    - name: operator-https\n"
                "      port: 8443\n"
                "      targetPort: operator-https\n"
                "      protocol: TCP\n"
                "      appProtocol: https\n\n\n---\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract public Service",
        )

    def test_rejects_operator_service_targeting_public_listener(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/services.yaml",
                "      targetPort: operator-https\n",
                "      targetPort: http\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract operator Service",
        )

    def test_rejects_operator_service_opening_public_port(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/services.yaml",
                "  name: coding-agent-operator\n",
                "# No Service selects coding-agent Worker Pods",
                "      port: 8443\n",
                "      port: 8080\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract operator Service",
        )

    def test_rejects_health_probe_on_operator_listener(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "          startupProbe:\n            httpGet:\n",
                "          readinessProbe:\n",
                "              port: management-http\n",
                "              port: operator-https\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract",
        )

    def test_rejects_operator_ingress_without_namespace_selector(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "        - namespaceSelector:\n"
                "            matchLabels:\n"
                "              kubernetes.io/metadata.name: coding-agent-operator-gateway\n",
                "",
            ),
            "Operator ingress NetworkPolicy",
        )

    def test_rejects_operator_ingress_without_pod_selector(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "          podSelector:\n"
                "            matchLabels:\n"
                "              app.kubernetes.io/name: coding-agent-operator-gateway\n"
                "              app.kubernetes.io/component: gateway\n",
                "",
            ),
            "Operator ingress NetworkPolicy",
        )

    def test_rejects_operator_ingress_selector_split_into_or_peers(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "          podSelector:\n"
                "            matchLabels:\n"
                "              app.kubernetes.io/name: coding-agent-operator-gateway\n",
                "        - podSelector:\n"
                "            matchLabels:\n"
                "              app.kubernetes.io/name: coding-agent-operator-gateway\n",
            ),
            "Operator ingress NetworkPolicy",
        )

    def test_rejects_operator_ingress_wildcard_selector(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "          podSelector:\n"
                "            matchLabels:\n"
                "              app.kubernetes.io/name: coding-agent-operator-gateway\n"
                "              app.kubernetes.io/component: gateway\n",
                "          podSelector: {}\n",
            ),
            "Operator ingress NetworkPolicy",
        )

    def test_rejects_operator_ingress_opening_public_port(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "  name: allow-operator-ingress\n",
                "  name: allow-api-egress\n",
                "          port: 8443\n",
                "          port: 8080\n",
            ),
            "Operator ingress NetworkPolicy",
        )

    def test_rejects_public_ingress_opening_operator_port(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "  name: allow-api-ingress\n",
                "  name: allow-operator-ingress\n",
                "          port: 8080\n",
                "          port: 8443\n",
            ),
            "API ingress NetworkPolicy",
        )

    def test_rejects_missing_operator_port_exposure(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "EXPOSE 8080\nEXPOSE 8081\nEXPOSE 8443\n",
                "EXPOSE 8080\nEXPOSE 8081\n",
            ),
            "dedicated operator mTLS listener Kubernetes contract.*EXPOSE 8443",
        )

    def test_rejects_non_strict_api_supplemental_groups(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        supplementalGroupsPolicy: Strict\n",
                "",
            ),
            "API OTLP client mTLS materialization contract.*supplementalGroupsPolicy",
        )

    def test_rejects_missing_metric_temporality_preference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  OpenTelemetry__Otlp__MetricTemporalityPreference: Cumulative\n",
                "",
            ),
            "OpenTelemetry__Otlp__MetricTemporalityPreference",
        )

    def test_rejects_delta_metric_temporality_in_production(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "OpenTelemetry__Otlp__MetricTemporalityPreference: Cumulative",
                "OpenTelemetry__Otlp__MetricTemporalityPreference: Delta",
            ),
            "MetricTemporalityPreference.*reviewed production value Cumulative",
        )

    def test_rejects_standard_metric_temporality_environment_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE\n"
                + "              value: delta\n",
            ),
            "Worker Deployment.*forbidden.*OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE",
        )

    def test_rejects_missing_default_histogram_aggregation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  OpenTelemetry__Otlp__MetricDefaultHistogramAggregation: ExplicitBucketHistogram\n",
                "",
            ),
            "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation",
        )

    def test_rejects_exponential_default_histogram_aggregation_in_production(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation: ExplicitBucketHistogram",
                "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation: Base2ExponentialBucketHistogram",
            ),
            "MetricDefaultHistogramAggregation.*reviewed production value ExplicitBucketHistogram",
        )

    def test_rejects_role_default_histogram_aggregation_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__Backend: Docker\n",
                "  OpenTelemetry__Otlp__MetricDefaultHistogramAggregation: ExplicitBucketHistogram\n"
                "  AgentExecution__Backend: Docker\n",
            ),
            "Worker role ConfigMap.*forbidden.*MetricDefaultHistogramAggregation",
        )

    def test_rejects_workload_default_histogram_aggregation_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OpenTelemetry__Otlp__MetricDefaultHistogramAggregation\n"
                + "              value: ExplicitBucketHistogram\n",
            ),
            "Worker Deployment.*forbidden.*MetricDefaultHistogramAggregation",
        )

    def test_rejects_standard_default_histogram_aggregation_environment_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION\n"
                + "              value: base2_exponential_bucket_histogram\n",
            ),
            "Worker Deployment.*forbidden.*OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION",
        )

    def test_rejects_missing_sql_migration_pod_failure_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "  podFailurePolicy:\n",
                "  removedPodFailurePolicy:\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_static_config_exit_code_counting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "      - action: FailJob\n",
                "      - action: Count\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_failure_policy_container_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "          containerName: sqlcmd\n",
                "          containerName: copy-schema\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_failure_policy_operator_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "          operator: In\n",
                "          operator: NotIn\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_failure_policy_missing_exit_code_64(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "          values: [64]\n",
                "          values: [65]\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_failure_policy_generic_permanent_exit_code(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "          values: [64]\n",
                "          values: [1, 64]\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_failure_policy_disruption_condition_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "          - type: DisruptionTarget\n",
                "          - type: Ready\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_failure_policy_disruption_counting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "      - action: Ignore\n",
                "      - action: Count\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_sql_migration_failure_policy_rule_reordering(self) -> None:
        expected = """  podFailurePolicy:
    rules:
      - action: FailJob
        onExitCodes:
          containerName: sqlcmd
          operator: In
          values: [64]
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
  podReplacementPolicy: Failed
"""
        reordered = """  podFailurePolicy:
    rules:
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
      - action: FailJob
        onExitCodes:
          containerName: sqlcmd
          operator: In
          values: [64]
  podReplacementPolicy: Failed
"""
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                expected,
                reordered,
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_ambiguous_duplicate_sql_migration_failure_rule(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "          values: [64]\n",
                "          values: [64]\n"
                "      - action: FailJob\n"
                "        onExitCodes:\n"
                "          containerName: sqlcmd\n"
                "          operator: In\n"
                "          values: [70]\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_loosened_sql_migration_backoff_limit(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "  backoffLimit: 2\n",
                "  backoffLimit: 3\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_loosened_sql_migration_active_deadline(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "  activeDeadlineSeconds: 1800\n",
                "  activeDeadlineSeconds: 3600\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_eager_sql_migration_pod_replacement(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "  podReplacementPolicy: Failed\n",
                "  podReplacementPolicy: TerminatingOrFailed\n",
            ),
            "SQL migration pod failure policy contract",
        )

    def test_rejects_missing_submission_operation_pod_failure_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  podFailurePolicy:\n",
                "  removedPodFailurePolicy:\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_submission_operation_failure_policy_action_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "      - action: FailJob\n",
                "      - action: Count\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_submission_operation_failure_policy_container_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          containerName: sqlcmd\n",
                "          containerName: helper\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_submission_operation_failure_policy_exit_code_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          values: [64]\n",
                "          values: [1, 64]\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_submission_operation_failure_policy_disruption_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          - type: DisruptionTarget\n",
                "          - type: Ready\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_submission_operation_failure_policy_rule_reordering(self) -> None:
        expected = """  podFailurePolicy:
    rules:
      - action: FailJob
        onExitCodes:
          containerName: sqlcmd
          operator: In
          values: [64]
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
  podReplacementPolicy: Failed
"""
        reordered = """  podFailurePolicy:
    rules:
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
      - action: FailJob
        onExitCodes:
          containerName: sqlcmd
          operator: In
          values: [64]
  podReplacementPolicy: Failed
"""
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                expected,
                reordered,
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_duplicate_submission_operation_failure_rule(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          values: [64]\n",
                "          values: [64]\n"
                "      - action: FailJob\n"
                "        onExitCodes:\n"
                "          containerName: sqlcmd\n"
                "          operator: In\n"
                "          values: [70]\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_eager_submission_operation_pod_replacement(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  podReplacementPolicy: Failed\n",
                "  podReplacementPolicy: TerminatingOrFailed\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_loosened_submission_operation_deadline(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  activeDeadlineSeconds: 300\n",
                "  activeDeadlineSeconds: 600\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_loosened_submission_operation_ttl(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  ttlSecondsAfterFinished: 86400\n",
                "  ttlSecondsAfterFinished: 172800\n",
            ),
            "submission admission operation pod failure policy contract",
        )

    def test_rejects_submission_operation_static_exit_code_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "                echo \"EXPECTED_VERSION must be a positive decimal integer.\" >&2\n"
                "                exit 64\n",
                "                echo \"EXPECTED_VERSION must be a positive decimal integer.\" >&2\n"
                "                exit 65\n",
            ),
            "exactly three static operator-validation exits as 64",
        )

    def test_rejects_non_optional_legacy_owner_migration_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "                  key: agent-legacy-owner-tenant-id-sha256\n"
                "                  optional: true\n",
                "                  key: agent-legacy-owner-tenant-id-sha256\n"
                "                  optional: false\n",
            ),
            "SQL migration legacy owner same-session contract.*AGENT_LEGACY_OWNER_TENANT_ID_SHA256.*observed 0",
        )

    def test_rejects_missing_legacy_owner_migration_secret_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  agent-legacy-owner-principal-id-sha256: REPLACE_WITH_CANONICAL_LOWERCASE_LEGACY_OWNER_PRINCIPAL_ID_SHA256_OR_REMOVE_BOTH_KEYS\n",
                "",
            ),
            "SQL migration legacy owner same-session contract.*agent-legacy-owner-principal-id-sha256.*observed 0",
        )

    def test_rejects_uppercase_compatible_legacy_owner_migration_digest_validation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                '[[ ! "${legacy_owner_tenant}" =~ ^[0-9a-f]{64}$ ]]',
                '[[ ! "${legacy_owner_tenant}" =~ ^[0-9A-Fa-f]{64}$ ]]',
            ),
            "SQL migration legacy owner same-session contract.*legacy_owner_tenant",
        )

    def test_rejects_legacy_owner_migration_without_read_only_session_context(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                "                  @value = N'${legacy_owner_principal}',\n"
                "                  @read_only = 1;\n",
                "                  @value = N'${legacy_owner_principal}';\n",
            ),
            "SQL migration legacy owner same-session contract.*@read_only = 1;.*observed 1",
        )

    def test_rejects_legacy_owner_migration_schema_in_separate_sqlcmd_input(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/sql-migration-job.yaml",
                '-i "${MIGRATION_WRAPPER}"',
                "-i /migration/sql-server-schema.sql",
            ),
            "SQL migration legacy owner same-session contract.*MIGRATION_WRAPPER",
        )

    def test_rejects_legacy_unscoped_agent_api_env(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "AgentApi__Credentials__0__ApiKey",
                "AgentApi__ApiKeys__0",
            ),
            "scoped Agent API credential contract.*forbidden.*ApiKeys",
        )

    def test_rejects_missing_agent_api_scope(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentApi__Credentials__0__Scopes__2: JobsControl\n",
                "",
            ),
            "scoped Agent API credential contract.*missing.*Scopes__2",
        )

    def test_rejects_changed_agent_api_scope(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "AgentApi__Credentials__1__Scopes__4: ConversationsWrite",
                "AgentApi__Credentials__1__Scopes__4: ConversationsRead",
            ),
            "scoped Agent API credential contract.*Scopes__4.*must be exactly 'ConversationsWrite'",
        )

    def test_rejects_mismatched_agent_api_credential_secret_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "agent-api-credential-1-principal-id-sha256",
                "agent-api-credential-1-tenant-id-sha256",
            ),
            "scoped Agent API credential contract.*PrincipalIdSha256.*observed 0",
        )

    def test_rejects_missing_agent_api_credential_id_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  agent-api-credential-0-credential-id-sha256: REPLACE_WITH_CANONICAL_LOWERCASE_UNIQUE_CREDENTIAL_0_ID_SHA256\n",
                "",
            ),
            "scoped Agent API credential contract.*credential-id-sha256.*observed 0",
        )

    def test_rejects_legacy_unscoped_command_approval_operator_env(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "AgentCommandApprovalOperator__Credentials__0__ApiKey",
                "AgentCommandApprovalOperator__ApiKeys__0",
            ),
            "scoped command-approval operator contract.*forbidden.*ApiKeys",
        )

    def test_rejects_unreviewed_command_approval_operator_role(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "AgentCommandApprovalOperator__Credentials__0__Role: Approver",
                "AgentCommandApprovalOperator__Credentials__0__Role: Reader",
            ),
            "scoped command-approval operator contract.*Role.*must be exactly 'Approver'",
        )

    def test_rejects_unreviewed_command_approval_project_scope_placeholder(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "REPLACE_WITH_CANONICAL_LOWERCASE_PROJECT_SCOPE_SHA256",
                "0" * 64,
            ),
            "scoped command-approval operator contract.*ProjectScopeSha256.*must be exactly",
        )

    def test_rejects_mismatched_command_approval_operator_secret_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "command-approval-operator-credential-0-api-key",
                "command-approval-operator-api-key",
            ),
            "scoped command-approval operator contract.*must contain 1 occurrence",
        )

    def test_rejects_missing_command_approval_operator_credential_id(self) -> None:
        credential_id_env = (
            "            - name: AgentCommandApprovalOperator__Credentials__0__CredentialIdSha256\n"
            "              valueFrom:\n"
            "                secretKeyRef:\n"
            "                  name: coding-agent-api-secrets\n"
            "                  key: command-approval-operator-credential-0-credential-id-sha256\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                credential_id_env,
                "",
            ),
            "scoped command-approval operator contract.*CredentialIdSha256.*observed 0",
        )

    def test_rejects_mismatched_command_approval_operator_credential_id_secret_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "command-approval-operator-credential-0-credential-id-sha256",
                "command-approval-operator-credential-0-actor-sha256",
            ),
            "scoped command-approval operator contract.*CredentialIdSha256.*observed 0",
        )

    def test_rejects_missing_command_approval_operator_actor(self) -> None:
        actor_env = (
            "            - name: AgentCommandApprovalOperator__Credentials__0__ActorSha256\n"
            "              valueFrom:\n"
            "                secretKeyRef:\n"
            "                  name: coding-agent-api-secrets\n"
            "                  key: command-approval-operator-credential-0-actor-sha256\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                actor_env,
                "",
            ),
            "scoped command-approval operator contract.*ActorSha256.*observed 0",
        )

    def test_rejects_mismatched_command_approval_operator_actor_secret_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "command-approval-operator-credential-0-actor-sha256",
                "command-approval-operator-credential-0-api-key",
            ),
            "scoped command-approval operator contract.*ActorSha256.*observed 0",
        )

    def test_rejects_missing_command_approval_operator_not_before(self) -> None:
        not_before_env = (
            "            - name: AgentCommandApprovalOperator__Credentials__0__NotBeforeUtc\n"
            "              valueFrom:\n"
            "                secretKeyRef:\n"
            "                  name: coding-agent-api-secrets\n"
            "                  key: command-approval-operator-credential-0-not-before-utc\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                not_before_env,
                "",
            ),
            "scoped command-approval operator contract.*NotBeforeUtc.*observed 0",
        )

    def test_rejects_missing_command_approval_operator_expiry(self) -> None:
        expiry_env = (
            "            - name: AgentCommandApprovalOperator__Credentials__0__ExpiresAtUtc\n"
            "              valueFrom:\n"
            "                secretKeyRef:\n"
            "                  name: coding-agent-api-secrets\n"
            "                  key: command-approval-operator-credential-0-expires-at-utc\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                expiry_env,
                "",
            ),
            "scoped command-approval operator contract.*ExpiresAtUtc.*observed 0",
        )

    def test_rejects_missing_command_approval_operator_revoked_at(self) -> None:
        revoked_at_env = (
            "            - name: AgentCommandApprovalOperator__Credentials__0__RevokedAtUtc\n"
            "              valueFrom:\n"
            "                secretKeyRef:\n"
            "                  name: coding-agent-api-secrets\n"
            "                  key: command-approval-operator-credential-0-revoked-at-utc\n"
            "                  optional: true\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                revoked_at_env,
                "",
            ),
            "scoped command-approval operator contract.*RevokedAtUtc.*observed 0",
        )

    def test_rejects_required_command_approval_operator_revoked_at_secret_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "                  optional: true\n            - name: SourceMutationLock__BindingSigningKeys__0",
                "                  optional: false\n            - name: SourceMutationLock__BindingSigningKeys__0",
            ),
            "scoped command-approval operator contract.*RevokedAtUtc.*observed 0",
        )

    def test_rejects_mismatched_command_approval_operator_revoked_at_secret_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "command-approval-operator-credential-0-revoked-at-utc",
                "command-approval-operator-credential-0-expires-at-utc",
            ),
            "scoped command-approval operator contract.*RevokedAtUtc.*observed 0",
        )

    def test_rejects_missing_command_approval_operator_revocation_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentCommandApprovalOperator__CredentialRevocationMode: SqlServer\n",
                "",
            ),
            "scoped command-approval operator contract.*missing.*CredentialRevocationMode",
        )

    def test_rejects_configuration_only_command_approval_operator_revocation_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "AgentCommandApprovalOperator__CredentialRevocationMode: SqlServer",
                "AgentCommandApprovalOperator__CredentialRevocationMode: ConfigurationOnly",
            ),
            "scoped command-approval operator contract.*CredentialRevocationMode.*must be exactly 'SqlServer'",
        )

    def test_rejects_unknown_command_approval_operator_revocation_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "AgentCommandApprovalOperator__CredentialRevocationMode: SqlServer",
                "AgentCommandApprovalOperator__CredentialRevocationMode: CachedSqlServer",
            ),
            "scoped command-approval operator contract.*CredentialRevocationMode.*must be exactly 'SqlServer'",
        )

    def test_rejects_api_deployment_revocation_mode_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Api\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                marker,
                marker
                + "            - name: AgentCommandApprovalOperator__CredentialRevocationMode\n"
                + "              value: ConfigurationOnly\n",
            ),
            "scoped command-approval operator contract API Deployment.*forbidden",
        )

    def test_rejects_secret_revocation_mode_override(self) -> None:
        marker = (
            "stringData:\n"
            "  # Scoped Agent API current/next credentials. The two API keys and credential-instance IDs must be\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                marker,
                "stringData:\n"
                + "  AgentCommandApprovalOperator__CredentialRevocationMode: ConfigurationOnly\n"
                + "  # Scoped Agent API current/next credentials. The two API keys and credential-instance IDs must be\n",
            ),
            "scoped command-approval operator contract Kubernetes Secret example.*forbidden",
        )

    def test_rejects_unreviewed_command_approval_operator_expiry_warning(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                'AgentCommandApprovalOperator__CredentialExpiryWarningSeconds: "900"',
                'AgentCommandApprovalOperator__CredentialExpiryWarningSeconds: "300"',
            ),
            "scoped command-approval operator contract.*CredentialExpiryWarningSeconds.*must be exactly '900'",
        )

    def test_rejects_command_approval_operator_configuration_on_worker(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Worker\n"
        for property_name in (
            "ApiKey",
            "CredentialIdSha256",
            "ActorSha256",
            "NotBeforeUtc",
            "ExpiresAtUtc",
            "RevokedAtUtc",
        ):
            with self.subTest(property_name=property_name):
                self.validate_mutation(
                    lambda root, current_property=property_name: self.replace_once(
                        root,
                        "deploy/kubernetes/worker-deployment.yaml",
                        marker,
                        marker
                        + "            - name: AgentCommandApprovalOperator__Credentials__0__"
                        + current_property
                        + "\n"
                        + '              value: "forbidden-worker-operator-credential"\n',
                    ),
                    "scoped command-approval operator contract Worker Deployment.*forbidden",
                )

    def test_rejects_missing_submission_admission_refresh_jitter(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentSubmissionAdmission__RefreshJitterRatio: "0.2"\n',
                "",
            ),
            "submission admission production contract.*exactly the reviewed settings",
        )

    def test_rejects_changed_submission_admission_refresh_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentSubmissionAdmission__RefreshTimeoutSeconds: "5"',
                '  AgentSubmissionAdmission__RefreshTimeoutSeconds: "30"',
            ),
            "RefreshTimeoutSeconds must be exactly '5'",
        )

    def test_rejects_extra_submission_admission_setting(self) -> None:
        marker = '  AgentSubmissionAdmission__MaxFutureClockSkewSeconds: "30"\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentSubmissionAdmission__UnsafeFallback: "Open"\n',
            ),
            "submission admission production contract.*exactly the reviewed settings",
        )

    def test_rejects_shared_submission_admission_override(self) -> None:
        marker = '  AgentJobs__Provider: SqlServer\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentSubmissionAdmission__RefreshTimeoutSeconds: "30"\n',
            ),
            "shared ConfigMap.*forbidden",
        )

    def test_rejects_worker_submission_admission_override(self) -> None:
        marker = "  Agent__WorkspaceRoot: /workspace/.coding-agent/workspaces\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentSubmissionAdmission__RefreshJitterRatio: "0"\n',
            ),
            "Worker role ConfigMap.*forbidden",
        )

    def test_rejects_workload_submission_admission_override(self) -> None:
        marker = "            - name: AgentHost__Role\n              value: Api\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                marker,
                marker
                + "            - name: AgentSubmissionAdmission__RefreshTimeoutSeconds\n"
                + '              value: "30"\n',
            ),
            "API Deployment.*AgentSubmissionAdmission",
        )
    def test_rejects_missing_worker_admission_retry_jitter(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentJobs__WorkerAdmissionRetryJitterRatio: "0.2"\n',
                "",
            ),
            "WorkerAdmissionRetryJitterRatio",
        )

    def test_rejects_disabled_worker_admission_retry_jitter(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentJobs__WorkerAdmissionRetryJitterRatio: "0.2"',
                '  AgentJobs__WorkerAdmissionRetryJitterRatio: "0"',
            ),
            "reviewed production value 0.2",
        )

    def test_rejects_role_override_of_worker_admission_retry_jitter(self) -> None:
        marker = "  Agent__WorkspaceRoot: /workspace/.coding-agent/workspaces\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentJobs__WorkerAdmissionRetryJitterRatio: "0.5"\n',
            ),
            "Worker role ConfigMap.*forbidden",
        )

    def test_rejects_workload_override_of_worker_admission_retry_jitter(self) -> None:
        marker = '            - name: AgentJobs__MaxConcurrentJobs\n              value: "1"\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + '            - name: AgentJobs__WorkerAdmissionRetryJitterRatio\n'
                + '              value: "0"\n',
            ),
            "Worker Deployment.*WorkerAdmissionRetryJitterRatio",
        )

    def test_rejects_missing_worker_admission_check_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentJobs__WorkerAdmissionCheckTimeoutSeconds: "10"\n',
                "",
            ),
            "WorkerAdmissionCheckTimeoutSeconds",
        )

    def test_rejects_changed_worker_admission_check_timeout(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentJobs__WorkerAdmissionCheckTimeoutSeconds: "10"',
                '  AgentJobs__WorkerAdmissionCheckTimeoutSeconds: "60"',
            ),
            "reviewed production value 10",
        )

    def test_rejects_role_override_of_worker_admission_check_timeout(self) -> None:
        marker = "  Agent__WorkspaceRoot: /workspace/.coding-agent/workspaces\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentJobs__WorkerAdmissionCheckTimeoutSeconds: "60"\n',
            ),
            "Worker role ConfigMap.*forbidden.*WorkerAdmissionCheckTimeoutSeconds",
        )

    def test_rejects_workload_override_of_worker_admission_check_timeout(self) -> None:
        marker = '            - name: AgentJobs__MaxConcurrentJobs\n              value: "1"\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + "            - name: AgentJobs__WorkerAdmissionCheckTimeoutSeconds\n"
                + '              value: "60"\n',
            ),
            "Worker Deployment.*WorkerAdmissionCheckTimeoutSeconds",
        )

    def test_rejects_missing_worker_admission_refresh_jitter(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentJobs__WorkerAdmissionRefreshJitterRatio: "0.2"\n',
                "",
            ),
            "WorkerAdmissionRefreshJitterRatio",
        )

    def test_rejects_disabled_worker_admission_refresh_jitter(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentJobs__WorkerAdmissionRefreshJitterRatio: "0.2"',
                '  AgentJobs__WorkerAdmissionRefreshJitterRatio: "0"',
            ),
            "reviewed production value 0.2",
        )

    def test_rejects_role_override_of_worker_admission_refresh_jitter(self) -> None:
        marker = "  Agent__WorkspaceRoot: /workspace/.coding-agent/workspaces\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + '  AgentJobs__WorkerAdmissionRefreshJitterRatio: "0.5"\n',
            ),
            "Worker role ConfigMap.*forbidden.*WorkerAdmissionRefreshJitterRatio",
        )

    def test_rejects_workload_override_of_worker_admission_refresh_jitter(self) -> None:
        marker = '            - name: AgentJobs__MaxConcurrentJobs\n              value: "1"\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                marker,
                marker
                + '            - name: AgentJobs__WorkerAdmissionRefreshJitterRatio\n'
                + '              value: "0"\n',
            ),
            "Worker Deployment.*WorkerAdmissionRefreshJitterRatio",
        )

    def test_rejects_non_isolated_dotnet_command_capability(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentSecurity__CommandCapabilities__dotnet__RequireIsolation: "true"',
                '  AgentSecurity__CommandCapabilities__dotnet__RequireIsolation: "false"',
            ),
            "dotnet__RequireIsolation",
        )

    def test_rejects_missing_host_git_executable_pin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__HostExecutablePaths__git: /usr/bin/git\n",
                "",
            ),
            "HostExecutablePaths__git",
        )

    def test_rejects_relative_host_git_executable_pin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__HostExecutablePaths__git: /usr/bin/git",
                "  AgentExecution__HostExecutablePaths__git: bin/git",
            ),
            "canonical /usr/bin/git",
        )

    def test_rejects_inherited_docker_host_environment(self) -> None:
        marker = "  AgentExecution__DockerCliConfigDirectory: /opt/coding-agent/docker-cli-empty\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + "  DOCKER_HOST: tcp://unreviewed.example:2376\n",
            ),
            "Docker client profile.*DOCKER_HOST",
        )

    def test_rejects_missing_explicit_docker_tls_field(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__DockerTlsClientKeyPath: /var/run/secrets/coding-agent/docker-client/key.pem\n",
                "",
            ),
            "DockerTlsClientKeyPath",
        )

    def test_rejects_disabled_authenticated_developer_finish_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish: "true"\n',
                '  Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish: "false"\n',
            ),
            "authenticated Developer receipt production contract.*RequireAuthenticated",
        )

    def test_rejects_developer_receipt_provider_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  DeveloperReceiptAuthentication__Provider: local-pem",
                "  DeveloperReceiptAuthentication__Provider: azure-key-vault",
            ),
            "authenticated Developer receipt production contract.*Provider",
        )

    def test_rejects_missing_developer_receipt_provider(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  DeveloperReceiptAuthentication__Provider: local-pem\n",
                "",
            ),
            "authenticated Developer receipt production contract.*reviewed settings",
        )

    def test_rejects_developer_receipt_trust_digest_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__TrustBundleSha256: "' + ("0" * 64) + '"',
                '  DeveloperReceiptAuthentication__TrustBundleSha256: "' + ("1" * 64) + '"',
            ),
            "authenticated Developer receipt production contract.*TrustBundleSha256",
        )

    def test_rejects_developer_receipt_expiration_warning_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__ExpirationWarningSeconds: "604800"',
                '  DeveloperReceiptAuthentication__ExpirationWarningSeconds: "86400"',
            ),
            "authenticated Developer receipt production contract.*ExpirationWarningSeconds",
        )

    def test_rejects_missing_developer_receipt_expiration_warning(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__ExpirationWarningSeconds: "604800"\n',
                "",
            ),
            "authenticated Developer receipt production contract.*reviewed settings",
        )

    def test_rejects_developer_receipt_sign_timeout_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__SignTimeoutSeconds: "10"',
                '  DeveloperReceiptAuthentication__SignTimeoutSeconds: "30"',
            ),
            "authenticated Developer receipt production contract.*SignTimeoutSeconds",
        )

    def test_rejects_developer_receipt_cancellation_grace_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__SignCancellationGraceSeconds: "2"',
                '  DeveloperReceiptAuthentication__SignCancellationGraceSeconds: "5"',
            ),
            "authenticated Developer receipt production contract.*SignCancellationGraceSeconds",
        )

    def test_rejects_developer_receipt_max_concurrency_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__MaxConcurrentSignOperations: "2"',
                '  DeveloperReceiptAuthentication__MaxConcurrentSignOperations: "8"',
            ),
            "authenticated Developer receipt production contract.*MaxConcurrentSignOperations",
        )

    def test_rejects_developer_receipt_capacity_recovery_stability_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds: "30"',
                '  DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds: "5"',
            ),
            "authenticated Developer receipt production contract.*SignCapacityRecoveryStabilitySeconds",
        )

    def test_rejects_developer_receipt_provider_probe_interval_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds: "30"',
                '  DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds: "5"',
            ),
            "authenticated Developer receipt production contract.*ProviderProbeIntervalSeconds",
        )

    def test_rejects_missing_developer_receipt_provider_probe_interval(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds: "30"\n',
                "",
            ),
            "authenticated Developer receipt production contract.*reviewed settings",
        )

    def test_rejects_missing_developer_receipt_capacity_recovery_stability(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds: "30"\n',
                "",
            ),
            "authenticated Developer receipt production contract.*reviewed settings",
        )

    def test_rejects_missing_developer_receipt_sign_boundary_setting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  DeveloperReceiptAuthentication__SignTimeoutSeconds: "10"\n',
                "",
            ),
            "authenticated Developer receipt production contract.*reviewed settings",
        )

    def test_rejects_missing_developer_receipt_signing_materializer(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: materialize-developer-receipt-signing\n",
                "        - name: disabled-developer-receipt-signing\n",
            ),
            "authenticated Developer receipt production contract.*reviewed materializers",
        )

    def test_rejects_developer_receipt_materializer_image_drift(self) -> None:
        image = "registry.example.invalid/coding-agent-api@sha256:" + ("0" * 64)
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: materialize-developer-receipt-signing\n",
                "        - name: materialize-otlp-client-tls\n",
                image,
                "registry.example.invalid/coding-agent-api@sha256:" + ("1" * 64),
            ),
            "authenticated Developer receipt production contract.*same exact digest-pinned image",
        )

    def test_rejects_group_readable_materialized_developer_receipt_private_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: materialize-developer-receipt-signing\n",
                "        - name: materialize-otlp-client-tls\n",
                '              install -m 0400 -- "${source_path}" "${destination_path}"\n',
                '              install -m 0440 -- "${source_path}" "${destination_path}"\n',
            ),
            "authenticated Developer receipt production contract.*command",
        )

    def test_rejects_application_mounting_projected_developer_receipt_signing_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            - name: developer-receipt-signing-material\n"
                "              mountPath: /opt/coding-agent/developer-receipt-signing\n"
                "              readOnly: true\n",
                "            - name: developer-receipt-signing-source\n"
                "              mountPath: /opt/coding-agent/developer-receipt-signing\n"
                "              readOnly: true\n",
            ),
            "authenticated Developer receipt production contract",
        )

    def test_rejects_disk_backed_developer_receipt_signing_snapshot(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: developer-receipt-signing-material\n"
                "          emptyDir:\n"
                "            medium: Memory\n"
                "            sizeLimit: 1Mi\n",
                "        - name: developer-receipt-signing-material\n"
                "          emptyDir:\n"
                "            sizeLimit: 1Mi\n",
            ),
            "authenticated Developer receipt production contract.*emptyDir",
        )

    def test_rejects_mutable_developer_receipt_signing_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  name: coding-agent-developer-receipt-signing-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n"
                "immutable: true\n",
                "  name: coding-agent-developer-receipt-signing-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n",
            ),
            "authenticated Developer receipt production contract.*immutable: true",
        )

    def test_rejects_mutable_developer_receipt_trust_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  name: coding-agent-developer-receipt-trust-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n"
                "immutable: true\n",
                "  name: coding-agent-developer-receipt-trust-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n",
            ),
            "authenticated Developer receipt production contract.*immutable: true",
        )

    def test_rejects_private_key_in_developer_receipt_trust_bundle_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                '{"replace":"with exact digest-pinned developer receipt public trust-bundle bytes; never put a private key here"}',
                '-----BEGIN PRIVATE KEY----- public trust-bundle bytes',
            ),
            "authenticated Developer receipt production contract.*PRIVATE KEY",
        )

    def test_rejects_api_reference_to_developer_receipt_signing_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "  annotations:\n",
                "  annotations:\n"
                "    coding-agent.openai.com/forbidden-secret: "
                "coding-agent-developer-receipt-signing-v0000\n",
            ),
            "API Deployment.*coding-agent-developer-receipt-signing-v0000",
        )

    def test_rejects_unversioned_developer_receipt_signing_secret_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            secretName: coding-agent-developer-receipt-signing-v0000\n",
                "            secretName: coding-agent-developer-receipt-signing\n",
            ),
            "authenticated Developer receipt production contract.*secretName",
        )

    def test_rejects_missing_docker_tls_materializer(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "      initContainers:\n",
                "      disabledInitContainers:\n",
            ),
            "(?:authenticated Developer receipt production contract|Docker client TLS materialization contract).*initContainers",
        )

    def test_rejects_docker_tls_materializer_image_drift(self) -> None:
        original = (
            "        - name: materialize-docker-client-tls\n"
            "          image: registry.example.invalid/coding-agent-api@sha256:"
            + "0" * 64
        )
        changed = original[:-64] + "1" * 64
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                original,
                changed,
            ),
            "(?:authenticated Developer receipt production contract|Docker client TLS materialization contract).*same exact digest-pinned image",
        )

    def test_rejects_group_readable_materialized_docker_private_key(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: materialize-docker-client-tls\n",
                "        - name: materialize-developer-receipt-signing\n",
                '                install -m 0400 -- "${source_path}" "${destination_path}"\n',
                '                install -m 0440 -- "${source_path}" "${destination_path}"\n',
            ),
            "Docker client TLS materialization contract.*command",
        )

    def test_rejects_materializer_without_owner_mode_verification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: materialize-docker-client-tls\n",
                "        - name: materialize-developer-receipt-signing\n",
                "                test \"$(stat -c '%u:%g:%a' \"${destination_path}\")\" = \"1654:1654:400\"\n",
                "",
            ),
            "Docker client TLS materialization contract.*command",
        )

    def test_rejects_worker_mounting_projected_docker_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            - name: docker-client-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/docker-client\n"
                "              readOnly: true\n",
                "            - name: docker-client-tls-source\n"
                "              mountPath: /var/run/secrets/coding-agent/docker-client\n"
                "              readOnly: true\n",
            ),
            "Docker client TLS materialization contract",
        )

    def test_rejects_disk_backed_docker_tls_material_snapshot(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        - name: docker-client-tls-material\n"
                "          emptyDir:\n"
                "            medium: Memory\n"
                "            sizeLimit: 4Mi\n",
                "        - name: docker-client-tls-material\n"
                "          emptyDir:\n"
                "            sizeLimit: 4Mi\n",
            ),
            "Docker client TLS materialization contract.*emptyDir",
        )

    def test_rejects_unversioned_docker_tls_secret_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            secretName: coding-agent-docker-client-tls-v0000\n",
                "            secretName: coding-agent-docker-client-tls\n",
            ),
            "Docker client TLS materialization contract.*secretName",
        )

    def test_rejects_mutable_docker_tls_secret_example(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  name: coding-agent-docker-client-tls-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n"
                "immutable: true\n",
                "  name: coding-agent-docker-client-tls-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n",
            ),
            "Docker client TLS materialization contract.*immutable: true",
        )

    def test_rejects_broader_projected_docker_private_key_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            secretName: coding-agent-docker-client-tls-v0000\n"
                "            optional: false\n"
                "            defaultMode: 288\n"
                "            items:\n"
                "              - key: ca.pem\n"
                "                path: ca.pem\n"
                "                mode: 288\n"
                "              - key: cert.pem\n"
                "                path: cert.pem\n"
                "                mode: 288\n"
                "              - key: key.pem\n"
                "                path: key.pem\n"
                "                mode: 288\n",
                "            secretName: coding-agent-docker-client-tls-v0000\n"
                "            optional: false\n"
                "            defaultMode: 288\n"
                "            items:\n"
                "              - key: ca.pem\n"
                "                path: ca.pem\n"
                "                mode: 288\n"
                "              - key: cert.pem\n"
                "                path: cert.pem\n"
                "                mode: 288\n"
                "              - key: key.pem\n"
                "                path: key.pem\n"
                "                mode: 292\n",
            ),
            "Docker client TLS materialization contract.*key.pem",
        )

    def test_rejects_non_strict_worker_supplemental_groups(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "        supplementalGroupsPolicy: Strict\n",
                "",
            ),
            "Docker client TLS materialization contract.*supplementalGroupsPolicy",
        )

    def test_rejects_writable_application_docker_tls_snapshot_mount(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "            - name: docker-client-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/docker-client\n"
                "              readOnly: true\n",
                "            - name: docker-client-tls-material\n"
                "              mountPath: /var/run/secrets/coding-agent/docker-client\n"
                "              readOnly: false\n",
            ),
            "Docker client TLS materialization contract",
        )

    def test_rejects_relative_docker_executable(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__DockerExecutable: /usr/local/bin/docker",
                "  AgentExecution__DockerExecutable: docker",
            ),
            "DockerExecutable",
        )

    def test_rejects_missing_fixed_docker_cli_config_directory(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentExecution__DockerCliConfigDirectory: /opt/coding-agent/docker-cli-empty\n",
                "",
            ),
            "DockerCliConfigDirectory",
        )

    def test_rejects_docker_context_fallback(self) -> None:
        marker = "  AgentExecution__DockerCliConfigDirectory: /opt/coding-agent/docker-cli-empty\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + "  DOCKER_CONTEXT: mutable-context\n",
            ),
            "Docker client profile.*DOCKER_CONTEXT",
        )

    def test_rejects_process_proxy_fallback(self) -> None:
        marker = "  AgentExecution__DockerCliConfigDirectory: /opt/coding-agent/docker-cli-empty\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + "  HTTPS_PROXY: http://mutable-proxy.example:3128\n",
            ),
            "Docker client profile.*HTTPS_PROXY",
        )

    def test_rejects_missing_image_owned_empty_docker_cli_config_directory(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "      /opt/coding-agent/docker-cli-empty \\\n",
                "",
            ),
            "Docker CLI config directory",
        )

    def test_rejects_additional_dotnet_command_verb(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "AgentSecurity__CommandCapabilities__dotnet__AllowedVerbs: "
                "restore,build,test,format,--info,--version",
                "AgentSecurity__CommandCapabilities__dotnet__AllowedVerbs: "
                "restore,build,test,format,publish,--info,--version",
            ),
            "dotnet__AllowedVerbs",
        )

    def test_rejects_missing_git_dangerous_argument_deny(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentSecurity__CommandCapabilities__git__DeniedArgumentPrefixes: --no-index,--ext-diff,--textconv,--open-files-in-pager,--upload-pack,--receive-pack,--strategy,--strategy-option,--gpg-sign,--show-signature,--exec,--git-dir,--work-tree,--namespace,--config-env,-S",
                "  AgentSecurity__CommandCapabilities__git__DeniedArgumentPrefixes: --ext-diff,--textconv,--open-files-in-pager,--upload-pack,--receive-pack,--strategy,--strategy-option,--gpg-sign,--show-signature,--exec,--git-dir,--work-tree,--namespace,--config-env,-S",
            ),
            "git__DeniedArgumentPrefixes.*--no-index",
        )

    def test_rejects_non_contained_git_command_capability(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentSecurity__CommandCapabilities__git__RequireWorkspaceContainment: "true"',
                '  AgentSecurity__CommandCapabilities__git__RequireWorkspaceContainment: "false"',
            ),
            "git__RequireWorkspaceContainment",
        )

    def test_rejects_unreviewed_dotnet_command_environment_profile(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentSecurity__CommandCapabilities__dotnet__EnvironmentPolicy: none",
                "  AgentSecurity__CommandCapabilities__dotnet__EnvironmentPolicy: git-hardened/v1",
            ),
            "dotnet__EnvironmentPolicy",
        )

    def test_rejects_additional_command_capability(self) -> None:
        marker = (
            "  AgentSecurity__CommandCapabilities__git__DeniedArgumentPrefixes: "
            "--no-index,--ext-diff,--textconv,--open-files-in-pager,--upload-pack,--receive-pack,"
            "--strategy,--strategy-option,--gpg-sign,--show-signature,--exec,--git-dir,--work-tree,"
            "--namespace,--config-env,-S\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                marker,
                marker + "  AgentSecurity__CommandCapabilities__python__AllowedVerbs: --version\n",
            ),
            "exactly dotnet and git capabilities",
        )

    def test_rejects_additional_allowed_executable(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentSecurity__AllowedExecutables__1: git\n",
                "  AgentSecurity__AllowedExecutables__1: git\n"
                "  AgentSecurity__AllowedExecutables__2: python\n",
            ),
            "exactly indexed executables",
        )

    def test_rejects_shared_api_worker_service_account(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "serviceAccountName: coding-agent-worker",
                "serviceAccountName: coding-agent-api",
            ),
            "coding-agent-worker",
        )

    def test_rejects_drifting_pod_security_enforcement_version(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/namespace.yaml",
                "pod-security.kubernetes.io/enforce-version: v1.36",
                "pod-security.kubernetes.io/enforce-version: latest",
            ),
            "enforce-version",
        )

    def test_rejects_writable_worker_root_filesystem(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "          securityContext:\n"
                "            allowPrivilegeEscalation: false\n"
                "            readOnlyRootFilesystem: true\n",
                "          securityContext:\n"
                "            allowPrivilegeEscalation: false\n"
                "            readOnlyRootFilesystem: false\n",
            ),
            "readOnlyRootFilesystem",
        )

    def test_rejects_api_model_provider_egress(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "deploy/kubernetes/network-policies.yaml"
            text = path.read_text(encoding="utf-8")
            marker = "      ports:\n        - protocol: TCP\n          port: 4317\n"
            replacement = marker + "    - ports:\n        - protocol: TCP\n          port: 443\n"
            if text.count(marker) != 2:
                raise AssertionError("Expected API and Worker OTLP rules before mutation")
            api_index = text.index("  name: allow-api-egress")
            worker_index = text.index("  name: allow-worker-egress")
            api = text[api_index:worker_index]
            if api.count(marker) != 1:
                raise AssertionError("Expected one API OTLP rule before mutation")
            api = api.replace(marker, replacement)
            path.write_text(text[:api_index] + api + text[worker_index:], encoding="utf-8", newline="\n")

        self.validate_mutation(mutate, "API egress.*443")

    def test_rejects_same_namespace_api_ingress_wildcard(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "deploy/kubernetes/network-policies.yaml"
            text = path.read_text(encoding="utf-8")
            api_index = text.index("  name: allow-api-ingress")
            operator_index = text.index("  name: allow-operator-ingress")
            api = text[api_index:operator_index]
            marker = "  ingress:\n    - from:\n"
            if api.count(marker) != 1:
                raise AssertionError("Expected one API ingress rule before mutation")
            api = api.replace(marker, marker + "        - podSelector: {}\n")
            path.write_text(
                text[:api_index] + api + text[operator_index:],
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "API ingress.*podSelector")

    def test_rejects_api_ingress_selector_split_into_or_peers(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "          podSelector:\n            matchLabels:\n"
                "              app.kubernetes.io/name: ingress-nginx\n",
                "        - podSelector:\n            matchLabels:\n"
                "              app.kubernetes.io/name: ingress-nginx\n",
            ),
            "API ingress.*podSelector",
        )

    def test_rejects_worker_direct_public_model_egress(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "deploy/kubernetes/network-policies.yaml"
            text = path.read_text(encoding="utf-8")
            worker_index = text.index("  name: allow-worker-egress")
            sandbox_index = text.index("  name: allow-docker-sandbox-ingress")
            worker = text[worker_index:sandbox_index]
            marker = "      ports:\n        - protocol: TCP\n          port: 3128\n"
            replacement = marker + (
                "    - to:\n"
                "        - ipBlock:\n"
                "            cidr: 0.0.0.0/0\n"
                "      ports:\n"
                "        - protocol: TCP\n"
                "          port: 443\n"
            )
            if worker.count(marker) != 1:
                raise AssertionError("Expected one Worker egress proxy rule before mutation")
            worker = worker.replace(marker, replacement)
            path.write_text(
                text[:worker_index] + worker + text[sandbox_index:],
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "Worker egress|0.0.0.0/0")

    def test_rejects_worker_egress_proxy_identity_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/network-policies.yaml",
                "kubernetes.io/metadata.name: coding-agent-egress",
                "kubernetes.io/metadata.name: default",
            ),
            "Worker egress",
        )

    def test_rejects_worker_egress_proxy_disabled_in_config(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  OpenAI__RequireEgressProxy: "true"',
                '  OpenAI__RequireEgressProxy: "false"',
            ),
            "require explicit OpenAI egress proxying",
        )

    def test_rejects_worker_model_client_cache_limit_drift_upward(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  OpenAI__MaxCachedModelClients: "32"',
                '  OpenAI__MaxCachedModelClients: "128"',
            ),
            "OpenAI__MaxCachedModelClients.*reviewed production value 32",
        )

    def test_rejects_worker_model_client_cache_limit_disabled(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  OpenAI__MaxCachedModelClients: "32"',
                '  OpenAI__MaxCachedModelClients: "0"',
            ),
            "OpenAI__MaxCachedModelClients.*reviewed production value 32",
        )

    def test_rejects_model_client_cache_limit_in_api_role(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentApi__RequireApiKey: "true"\n',
                '  AgentApi__RequireApiKey: "true"\n'
                '  OpenAI__MaxCachedModelClients: "32"\n',
            ),
            "API role ConfigMap.*OpenAI__MaxCachedModelClients",
        )

    def test_rejects_model_client_cache_limit_in_shared_role(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentReadiness__HardDeadlineSeconds: "6"\n',
                '  AgentReadiness__HardDeadlineSeconds: "6"\n'
                '  OpenAI__MaxCachedModelClients: "32"\n',
            ),
            "shared role ConfigMap.*OpenAI__MaxCachedModelClients",
        )

    def test_rejects_worker_durable_token_budget_reviewed_value_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  OpenAI__MaxInputTokensPerCall: "1000000"',
                '  OpenAI__MaxInputTokensPerCall: "999999"',
            ),
            "OpenAI__MaxInputTokensPerCall.*reviewed production value 1000000",
        )

    def test_rejects_worker_durable_token_budget_zero(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  Agent__MaxOutputTokensPerRun: "1048576"',
                '  Agent__MaxOutputTokensPerRun: "0"',
            ),
            "Agent__MaxOutputTokensPerRun.*positive integer",
        )

    def test_rejects_worker_per_call_token_budget_above_per_run_ceiling(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  OpenAI__MaxInputTokensPerCall: "1000000"',
                '  OpenAI__MaxInputTokensPerCall: "32000001"',
            ),
            "per-call reservations must fit every corresponding per-run ceiling",
        )

    def test_rejects_worker_total_token_budget_above_dimension_sum(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  Agent__MaxTotalTokensPerRun: "33048576"',
                '  Agent__MaxTotalTokensPerRun: "33048577"',
            ),
            "total ceiling cannot exceed the sum of input and output ceilings",
        )

    def test_rejects_worker_durable_token_budget_signed_64_bit_overflow(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  Agent__MaxInputTokensPerRun: "32000000"',
                '  Agent__MaxInputTokensPerRun: "9223372036854775807"',
            ),
            "per-run input plus output ceilings overflow signed 64-bit accounting",
        )

    def test_rejects_missing_http_transport_setting(self) -> None:
        for setting, expected in kubernetes_contract.HTTP_TRANSPORT_PRODUCTION_SETTINGS:
            with self.subTest(setting=setting):
                self.validate_mutation(
                    lambda root, setting=setting, expected=expected: self.replace_once(
                        root,
                        "deploy/kubernetes/configmap.yaml",
                        f'  {setting}: "{expected}"\n',
                        "",
                    ),
                    f"HTTP transport production contract.*{setting}",
                )

    def test_rejects_http_transport_setting_drift(self) -> None:
        for setting, expected in kubernetes_contract.HTTP_TRANSPORT_PRODUCTION_SETTINGS:
            drifted = "1" if expected != "1" else "2"
            with self.subTest(setting=setting):
                self.validate_mutation(
                    lambda root, setting=setting, expected=expected, drifted=drifted: self.replace_once(
                        root,
                        "deploy/kubernetes/configmap.yaml",
                        f'  {setting}: "{expected}"\n',
                        f'  {setting}: "{drifted}"\n',
                    ),
                    f"shared ConfigMap.*{setting}.*{expected}",
                )

    def test_rejects_http_transport_setting_role_configmap_overrides(self) -> None:
        cases = (
            (
                '  AgentApi__RequireApiKey: "true"\n',
                "API role ConfigMap",
            ),
            (
                '  Agent__WorkspaceRoot: /workspace/.coding-agent/workspaces\n',
                "Worker role ConfigMap",
            ),
        )
        for setting, _ in kubernetes_contract.HTTP_TRANSPORT_PRODUCTION_SETTINGS:
            for marker, role_context in cases:
                with self.subTest(setting=setting, role=role_context):
                    self.validate_mutation(
                        lambda root, setting=setting, marker=marker: self.replace_once(
                            root,
                            "deploy/kubernetes/configmap.yaml",
                            marker,
                            marker + f'  {setting}: "1"\n',
                        ),
                        f"{role_context}.*AgentHttpTransport",
                    )

    def test_rejects_http_transport_setting_workload_overrides(self) -> None:
        cases = (
            (
                "deploy/kubernetes/api-deployment.yaml",
                "            - name: AgentHost__Role\n              value: Api\n",
                "API Deployment",
            ),
            (
                "deploy/kubernetes/worker-deployment.yaml",
                "            - name: AgentHost__Role\n              value: Worker\n",
                "Worker Deployment",
            ),
            (
                "deploy/kubernetes/sql-migration-job.yaml",
                "            - name: HOME\n              value: /tmp\n",
                "SQL migration Job",
            ),
            (
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "            - name: HOME\n              value: /tmp\n",
                "submission admission control Job",
            ),
        )
        for setting, _ in kubernetes_contract.HTTP_TRANSPORT_PRODUCTION_SETTINGS:
            for file_name, marker, workload_context in cases:
                with self.subTest(setting=setting, workload=workload_context):
                    self.validate_mutation(
                        lambda root, setting=setting, file_name=file_name, marker=marker: self.replace_once(
                            root,
                            file_name,
                            marker,
                            marker
                            + f"            - name: {setting}\n"
                            + '              value: "1"\n',
                        ),
                        f"{workload_context}.*AgentHttpTransport",
                    )

    def test_rejects_durable_token_budget_in_api_role(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentApi__RequireApiKey: "true"\n',
                '  AgentApi__RequireApiKey: "true"\n'
                '  Agent__MaxInputTokensPerRun: "32000000"\n',
            ),
            "API role ConfigMap.*Agent__MaxInputTokensPerRun",
        )

    def test_rejects_durable_token_budget_in_shared_role(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentReadiness__HardDeadlineSeconds: "6"\n',
                '  AgentReadiness__HardDeadlineSeconds: "6"\n'
                '  OpenAI__MaxOutputTokensPerCall: "32768"\n',
            ),
            "shared role ConfigMap.*OpenAI__MaxOutputTokensPerCall",
        )
    def test_rejects_durable_token_budget_workload_overrides(self) -> None:
        cases = (
            (
                "deploy/kubernetes/api-deployment.yaml",
                "            - name: AgentHost__Role\n              value: Api\n",
                "Agent__MaxInputTokensPerRun",
                "32000000",
                "API Deployment",
            ),
            (
                "deploy/kubernetes/worker-deployment.yaml",
                "            - name: AgentHost__Role\n              value: Worker\n",
                "Agent__MaxOutputTokensPerRun",
                "1048576",
                "Worker Deployment",
            ),
            (
                "deploy/kubernetes/sql-migration-job.yaml",
                "            - name: HOME\n              value: /tmp\n",
                "Agent__MaxTotalTokensPerRun",
                "33048576",
                "SQL migration Job",
            ),
            (
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "            - name: HOME\n              value: /tmp\n",
                "OpenAI__MaxOutputTokensPerCall",
                "32768",
                "submission admission control Job",
            ),
        )
        for file_name, marker, setting, value, workload_context in cases:
            with self.subTest(workload=workload_context, setting=setting):
                self.validate_mutation(
                    lambda root, file_name=file_name, marker=marker, setting=setting, value=value:
                        self.replace_once(
                            root,
                            file_name,
                            marker,
                            marker
                            + f"            - name: {setting}\n"
                            + f'              value: "{value}"\n',
                        ),
                    f"{workload_context}.*{setting}",
                )

    def test_rejects_worker_egress_proxy_setting_in_api_role(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentApi__RequireApiKey: "true"\n',
                '  AgentApi__RequireApiKey: "true"\n'
                '  OpenAI__EgressProxyEndpoint: http://attacker.invalid:3128\n',
            ),
            "API role ConfigMap.*OpenAI__EgressProxyEndpoint",
        )

    def test_rejects_cross_role_secret_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "name: coding-agent-worker-secrets\n                  key: openai-api-key",
                "name: coding-agent-api-secrets\n                  key: openai-api-key",
            ),
            "coding-agent-api-secrets",
        )

    def test_rejects_mutable_workload_image(self) -> None:
        image = "registry.example.invalid/coding-agent-api@sha256:" + ("0" * 64)
        self.validate_mutation(
            lambda root: self.replace_once_between(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "        - name: materialize-otlp-client-tls\n",
                "        - name: materialize-operator-server-tls\n",
                image,
                "registry.example.invalid/coding-agent-api:latest",
            ),
            "non-digest image",
        )

    def test_rejects_missing_deployment_route_artifact_mounts(self) -> None:
        for file_name in (
            "evidence.json",
            "signature.json",
            "trust-bundle.json",
            "replay-manifest.json",
        ):
            with self.subTest(file_name=file_name):
                block = (
                    "            - name: deployment-route-artifacts\n"
                    f"              mountPath: /opt/coding-agent/deployment-route/{file_name}\n"
                    f"              subPath: {file_name}\n"
                    "              readOnly: true\n"
                )
                self.validate_mutation(
                    lambda root, block=block: self.replace_once(
                        root,
                        "deploy/kubernetes/api-deployment.yaml",
                        block,
                        "",
                    ),
                    "API Deployment.*deployment-route-artifacts",
                )

    def test_rejects_route_artifact_without_subpath(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "              subPath: evidence.json\n",
                "",
            ),
            "Worker Deployment.*evidence.json",
        )

    def test_rejects_writable_route_artifact_mount(self) -> None:
        block = (
            "            - name: deployment-route-artifacts\n"
            "              mountPath: /opt/coding-agent/deployment-route/trust-bundle.json\n"
            "              subPath: trust-bundle.json\n"
            "              readOnly: true"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                block,
                block.replace("readOnly: true", "readOnly: false"),
            ),
            "Worker Deployment.*trust-bundle.json",
        )

    def test_rejects_api_worker_route_secret_mismatch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "secretName: coding-agent-deployment-route-v0000",
                "secretName: coding-agent-deployment-route-v0001",
            ),
            "Worker Deployment.*coding-agent-deployment-route-v0000",
        )

    def test_rejects_workload_route_override_from_mutable_metadata(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/api-deployment.yaml",
                "            - name: AgentHost__Role\n              value: Api\n",
                "            - name: AgentHost__Role\n"
                "              value: Api\n"
                "            - name: AgentDeploymentRoute__DevelopmentRouteSha256\n"
                "              valueFrom:\n"
                "                fieldRef:\n"
                "                  fieldPath: metadata.uid\n",
            ),
            "API Deployment.*AgentDeploymentRoute__",
        )

    def test_rejects_missing_replay_manifest_configuration(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentDeploymentRoute__ReplayManifestPath: "
                "/opt/coding-agent/deployment-route/replay-manifest.json\n",
                "",
            ),
            "ReplayManifestPath",
        )

    def test_rejects_route_target_image_different_from_worker_sandbox(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentDeploymentRoute__TargetImageDigest: sha256:" + ("0" * 64),
                "  AgentDeploymentRoute__TargetImageDigest: sha256:" + ("1" * 64),
            ),
            "target image must exactly match",
        )

    def test_rejects_replay_manifest_digest_drift(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "deploy/replay-contract-manifests/coding-agent-worker-v1.json"
            path.write_bytes(path.read_bytes() + b" ")

        self.validate_mutation(mutate, "replay manifest digest")

    def test_rejects_mutable_route_artifact_object(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  name: coding-agent-deployment-route-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n"
                "immutable: true\n",
                "  name: coding-agent-deployment-route-v0000\n"
                "  namespace: coding-agent-system\n"
                "type: Opaque\n"
                "immutable: false\n",
            ),
            "deployment-route example Secret.*immutable",
        )

    def test_rejects_worker_rolling_update_for_route_upgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "  strategy:\n    type: Recreate\n",
                "  strategy:\n    type: RollingUpdate\n",
            ),
            "Worker Deployment.*Recreate",
        )

    def test_rejects_missing_worker_cleanup_custody_schema_annotation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                '        coding-agent.openai.com/developer-session-cleanup-custody-schema: "2"\n',
                "",
            ),
            "cleanup custody schema annotation",
        )

    def test_rejects_worker_pre_stop_delay_before_durable_drain(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/worker-deployment.yaml",
                "          terminationMessagePolicy: FallbackToLogsOnError\n",
                "          terminationMessagePolicy: FallbackToLogsOnError\n"
                "          lifecycle:\n"
                "            preStop:\n"
                "              exec:\n"
                "                command: [\"/bin/sh\", \"-ec\", \"sleep 20\"]\n",
            ),
            "must not delay SIGTERM with a preStop hook",
        )

    def test_rejects_kustomize_archive_checksum_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                kubernetes_contract.KUSTOMIZE_LINUX_AMD64_SHA256,
                "0" * 64,
            ),
            "KUSTOMIZE_LINUX_AMD64_SHA256",
        )

    def test_rejects_windows_kustomize_archive_checksum_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                kubernetes_contract.KUSTOMIZE_WINDOWS_AMD64_SHA256,
                "0" * 64,
            ),
            "KUSTOMIZE_WINDOWS_AMD64_SHA256",
        )

    def test_rejects_missing_manifest_tool_cache_contract(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                "if [[ -n \"${CODING_AGENT_KUBERNETES_TOOL_CACHE:-}\" ]]; then",
                "if [[ -n \"${REMOVED_KUBERNETES_TOOL_CACHE:-}\" ]]; then",
            ),
            "CODING_AGENT_KUBERNETES_TOOL_CACHE",
        )

    def test_rejects_missing_windows_manifest_cache_publish_verification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                "published Kubernetes tool cache entry failed SHA-256 verification",
                "cache publish verification removed",
            ),
            "published Kubernetes tool cache entry failed SHA-256 verification",
        )

    def test_rejects_windows_manifest_cache_staging_that_repeats_long_cache_leaf(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                '$cacheTemporaryPath = Join-Path $cacheDirectory ("." + [guid]::NewGuid().ToString("N") + ".tmp")',
                '$cacheTemporaryPath = $CachePath + "." + [guid]::NewGuid().ToString("N") + ".tmp"',
            ),
            r"Join-Path \$cacheDirectory",
        )

    def test_rejects_schema_bundle_file_hash_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/namespace-v1.json",
                "Namespace provides a scope for Names.",
                "Namespace schema was mutated.",
            ),
            "Kubernetes schema identity mismatch for namespace-v1.json",
        )

    def test_rejects_priority_class_schema_hash_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/priorityclass-scheduling-v1.json",
                "PriorityClass defines mapping from a priority class name",
                "PriorityClass mutates mapping from a priority class name",
            ),
            "Kubernetes schema identity mismatch for priorityclass-scheduling-v1.json",
        )

    def test_rejects_missing_priority_class_schema(self) -> None:
        self.validate_mutation(
            lambda root: (
                root
                / "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/priorityclass-scheduling-v1.json"
            ).unlink(),
            "Kubernetes schema directory entries do not match the reviewed set",
        )

    def test_rejects_schema_bundle_manifest_hash_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes-json-schema/schema-manifest.json",
                '"strict": true',
                '"strict": false',
            ),
            "manifest SHA-256 mismatch",
        )

    def test_rejects_schema_bundle_readme_identity_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes-json-schema/README.md",
                "This directory contains the exact strict JSON schemas",
                "This directory mutates the exact strict JSON schemas",
            ),
            "README identity does not match",
        )

    def test_rejects_schema_bundle_verifier_without_strict_readme_validation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/verify_kubernetes_schema_bundle.py",
                'readme_payload, _ = read_strict_utf8(readme_path, "Kubernetes schema bundle README", MAX_MANIFEST_BYTES)',
                'readme_payload, _ = readme_path.read_bytes(), ""',
            ),
            "read_strict_utf8",
        )

    def test_rejects_bash_schema_template_without_kind_suffix(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                "{{.ResourceKind}}{{.KindSuffix}}.json",
                "{{.ResourceKind}}.json",
            ),
            r"KindSuffix|v1\.36\.0-standalone-strict",
        )

    def test_rejects_windows_schema_template_without_kind_suffix(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                "{{.ResourceKind}}{{.KindSuffix}}.json",
                "{{.ResourceKind}}.json",
            ),
            r"KindSuffix|v1\.36\.0-standalone-strict",
        )

    def test_rejects_remote_kubeconform_schema_location(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                'schema_location="${repository_root}/tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json"',
                'schema_location="${repository_root}/tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json"\n'
                '# forbidden fallback: https://raw.githubusercontent.com/yannh/kubernetes-json-schema/${KUBERNETES_SCHEMA_COMMIT}/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json',
            ),
            "raw.githubusercontent.com/yannh/kubernetes-json-schema",
        )

    def test_rejects_missing_schema_bundle_verifier(self) -> None:
        self.validate_mutation(
            lambda root: (root / "tools/ci/verify_kubernetes_schema_bundle.py").unlink(),
            "Required Kubernetes production contract files are missing",
        )

    def test_rejects_missing_bounded_process_runner(self) -> None:
        self.validate_mutation(
            lambda root: (root / "tools/ci/run_bounded_process.py").unlink(),
            "Required Kubernetes production contract files are missing",
        )

    def test_rejects_unbounded_bash_kubeconform_validation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                '--timeout-seconds "${KUBECONFORM_TIMEOUT_SECONDS}"',
                '--removed-timeout "${KUBECONFORM_TIMEOUT_SECONDS}"',
            ),
            "timeout-seconds",
        )

    def test_rejects_unbounded_windows_kubeconform_validation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                '"--timeout-seconds", $KUBECONFORM_TIMEOUT_SECONDS',
                '"--removed-timeout", $KUBECONFORM_TIMEOUT_SECONDS',
            ),
            "timeout-seconds",
        )

    def test_rejects_bounded_runner_without_timeout_kill(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/bounded_verifier_process.py",
                "                    transport.close()\n",
                "                    pass\n",
            ),
            r"transport\.close",
        )

    def test_rejects_missing_bounded_schema_timeout_documentation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/production-deployment.md",
                "超时返回 124",
                "超时返回失败",
            ),
            "超时返回 124",
        )

    def test_rejects_production_manifest_gate_after_full_dotnet_test(self) -> None:
        self.validate_mutation(
            lambda root: self.swap_workflow_steps_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "Validate Kubernetes v1.36 production manifest contract",
                "Run all tests with mandatory SQL integration",
            ),
            "must place.*validate_kubernetes_manifests.*before.*Run all tests with mandatory SQL integration",
        )

    def test_rejects_release_manifest_cross_run_cache_injection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "      - name: Validate Kubernetes v1.36 production manifest contract\n",
                "      - name: Restore cross-run release tool cache\n"
                "        uses: actions/cache@27d5ce7f107fe9357f9df03efb73ab90386fccae\n"
                "        with:\n"
                "          path: ${{ runner.temp }}/coding-agent-kubernetes-tool-cache\n"
                "          key: release-tool-cache\n\n"
                "      - name: Validate Kubernetes v1.36 production manifest contract\n",
            ),
            "actions/cache@27d5ce7f107fe9357f9df03efb73ab90386fccae",
        )

    def test_rejects_missing_release_workflow_gate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "        run: bash tools/ci/validate_kubernetes_manifests.sh .\n",
                "",
            ),
            "validate_kubernetes_manifests",
        )

    def test_rejects_manifest_gate_not_covered_by_shellcheck(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/lint_shell_scripts.sh",
                '  "tools/ci/validate_kubernetes_manifests.sh"\n',
                "",
            ),
            "shell script quality gate",
        )

    def test_rejects_bash_manifest_gate_without_artifact_prepare(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                "artifact_prepare_arguments=(\n",
                "removed_prepare_arguments=(\n",
            ),
            "artifact_prepare_arguments",
        )

    def test_rejects_bash_manifest_gate_without_artifact_complete(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                'artifact_contract_passed="true"\n',
                'removed_contract_passed="true"\n',
            ),
            "artifact_contract_passed",
        )

    def test_rejects_bash_manifest_gate_without_artifact_failure_finalization(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.sh",
                "--reason gate-failed; then\n",
                "--reason removed-gate-failed; then\n",
            ),
            "reason gate-failed",
        )

    def test_rejects_windows_manifest_gate_without_artifact_prepare(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                "$artifactPrepareArguments = @(\n",
                "$removedArtifactPrepareArguments = @(\n",
            ),
            "artifactPrepareArguments",
        )

    def test_rejects_windows_manifest_gate_without_artifact_complete(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                "$artifactContractPassed = $true\n",
                "$removedArtifactContractPassed = $true\n",
            ),
            "artifactContractPassed",
        )

    def test_rejects_windows_manifest_gate_without_artifact_failure_finalization(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_manifests.ps1",
                '"--reason", "gate-failed"\n',
                '"--reason", "removed-gate-failed"\n',
            ),
            '"--reason", "gate-failed"',
        )

    def test_rejects_artifact_contract_without_reparse_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_artifact_contract.py",
                "def metadata_has_reparse_point(path: Path, metadata: os.stat_result) -> bool:\n",
                "def removed_metadata_has_reparse_point(path: Path, metadata: os.stat_result) -> bool:\n",
            ),
            "metadata_has_reparse_point",
        )

    def test_rejects_artifact_contract_without_hardlink_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_artifact_contract.py",
                "    if metadata.st_nlink != 1:\n",
                "    if False:\n",
            ),
            "st_nlink",
        )

    def test_rejects_artifact_contract_without_digest_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_artifact_contract.py",
                '        "sha256": hashlib.sha256(payload).hexdigest(),\n',
                '        "sha256": "0" * 64,\n',
            ),
            r"hashlib\.sha256",
        )

    def test_rejects_workflow_without_kubernetes_artifact_attempt_identity(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "          CODING_AGENT_KUBERNETES_TOOL_CACHE: ${{ runner.temp }}/coding-agent-kubernetes-tool-cache\n"
                "          CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID: ${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}\n",
                "          CODING_AGENT_KUBERNETES_TOOL_CACHE: ${{ runner.temp }}/coding-agent-kubernetes-tool-cache\n"
                "          REMOVED_KUBERNETES_ARTIFACT_ATTEMPT_ID: ${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}\n",
            ),
            "CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID",
        )

    def test_rejects_workflow_without_kubernetes_artifact_finalizer(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "          python3 tools/ci/kubernetes_artifact_contract.py finalize\n",
                "          python3 tools/ci/kubernetes_artifact_contract.py removed-finalize\n",
            ),
            "kubernetes_artifact_contract.py finalize",
        )

    def test_rejects_bare_always_kubernetes_artifact_upload(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "        if: always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'\n",
                "        if: always()\n",
            ),
            "kubernetes_artifact_upload_contract.outcome",
        )

    def test_rejects_kubernetes_artifact_upload_without_success_outcome_condition(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "        if: always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'\n",
                "        if: always() && success()\n",
            ),
            "kubernetes_artifact_upload_contract.outcome",
        )

    def test_rejects_upload_artifact_action_version_rollback(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      - name: Upload verified Kubernetes manifest evidence\n"
                "        if: always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'\n"
                "        uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a\n",
                "      - name: Upload verified Kubernetes manifest evidence\n"
                "        if: always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'\n"
                "        uses: actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02\n",
            ),
            "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
        )

    def test_rejects_kubernetes_artifact_upload_with_warn_on_missing_files(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "          path: artifacts/kubernetes-cluster-admission/\n"
                "          if-no-files-found: error\n",
                "          path: artifacts/kubernetes-cluster-admission/\n"
                "          if-no-files-found: warn\n",
            ),
            "if-no-files-found: error",
        )

    def test_rejects_kubernetes_artifact_upload_with_hidden_files(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "          path: artifacts/kubernetes-cluster-admission/\n"
                "          if-no-files-found: error\n"
                "          include-hidden-files: false\n",
                "          path: artifacts/kubernetes-cluster-admission/\n"
                "          if-no-files-found: error\n"
                "          include-hidden-files: true\n",
            ),
            "include-hidden-files: false",
        )

    def test_rejects_kubernetes_artifact_finalizer_after_upload(self) -> None:
        finalizer = """      - name: Finalize and verify Kubernetes manifest evidence
        id: kubernetes_artifact_upload_contract
        if: always()
        env:
          CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID: ${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}
        run: >-
          python3 tools/ci/kubernetes_artifact_contract.py finalize
          --repository-root .
          --attempt-id "${CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID}"

"""
        upload = """      - name: Upload verified Kubernetes manifest evidence
        if: always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'
        uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a
        with:
          name: release-quality-kubernetes-evidence-${{ github.run_id }}-${{ github.run_attempt }}
          path: artifacts/kubernetes/
          if-no-files-found: error
          include-hidden-files: false
          overwrite: false
          retention-days: 30

"""
        self.validate_mutation(
            lambda root: self.swap_once(root, ".github/workflows/release-image.yml", finalizer, upload),
            "must place.*kubernetes_artifact_contract.py finalize.*before",
        )

    def test_rejects_cluster_artifact_contract_without_reparse_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_cluster_admission_artifact_contract.py",
                "def metadata_has_reparse_point(metadata: os.stat_result) -> bool:\n",
                "def removed_metadata_has_reparse_point(metadata: os.stat_result) -> bool:\n",
            ),
            "metadata_has_reparse_point",
        )

    def test_rejects_cluster_artifact_contract_without_hardlink_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_cluster_admission_artifact_contract.py",
                """    if metadata.st_nlink != 1:
        fail(f"{context} must have exactly one hard link, observed {metadata.st_nlink}: {path}")
""",
                """    if False:
        fail(f"{context} must have exactly one hard link, observed {metadata.st_nlink}: {path}")
""",
            ),
            "st_nlink",
        )

    def test_rejects_cluster_artifact_contract_without_digest_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_cluster_admission_artifact_contract.py",
                '        "sha256": hashlib.sha256(payload).hexdigest(),\n',
                '        "sha256": "0" * 64,\n',
            ),
            r"hashlib\.sha256",
        )

    def test_rejects_cluster_gate_without_artifact_prepare(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                "artifact_prepare_arguments=(\n  prepare\n",
                "artifact_prepare_arguments=(\n  removed-prepare\n",
            ),
            "artifact_prepare_arguments",
        )

    def test_rejects_cluster_gate_without_artifact_complete(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                'kubernetes_cluster_admission_artifact_contract.py" complete',
                'kubernetes_cluster_admission_artifact_contract.py" removed-complete',
            ),
            "artifact_contract.py.*complete",
        )

    def test_rejects_cluster_gate_without_failure_finalization(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                'kubernetes_cluster_admission_artifact_contract.py" fail',
                'kubernetes_cluster_admission_artifact_contract.py" removed-fail',
            ),
            "artifact_contract.py.*fail",
        )

    def test_rejects_cluster_workflow_without_attempt_identity(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "          CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID: "
                "${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}-cluster-admission\n"
                "        run: bash tools/ci/validate_kubernetes_cluster_admission.sh .\n",
                "          REMOVED_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID: "
                "${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}-cluster-admission\n"
                "        run: bash tools/ci/validate_kubernetes_cluster_admission.sh .\n",
            ),
            "CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID",
        )

    def test_rejects_cluster_workflow_without_finalizer(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "          python3 tools/ci/kubernetes_cluster_admission_artifact_contract.py finalize\n",
                "          python3 tools/ci/kubernetes_cluster_admission_artifact_contract.py removed-finalize\n",
            ),
            "kubernetes_cluster_admission_artifact_contract.py finalize",
        )

    def test_rejects_bare_always_cluster_artifact_upload(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "        if: always() && steps.kubernetes_cluster_admission_artifact_upload_contract.outcome == 'success'\n",
                "        if: always()\n",
            ),
            "kubernetes_cluster_admission_artifact_upload_contract.outcome",
        )

    def test_rejects_cluster_artifact_action_sha_rollback(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "      - name: Upload verified Kubernetes cluster admission evidence\n"
                "        if: always() && steps.kubernetes_cluster_admission_artifact_upload_contract.outcome == 'success'\n"
                "        uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a\n",
                "      - name: Upload verified Kubernetes cluster admission evidence\n"
                "        if: always() && steps.kubernetes_cluster_admission_artifact_upload_contract.outcome == 'success'\n"
                "        uses: actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02\n",
            ),
            "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
        )

    def test_rejects_kind_binary_checksum_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                kubernetes_contract.KIND_LINUX_AMD64_SHA256,
                "0" * 64,
            ),
            "KIND_LINUX_AMD64_SHA256",
        )

    def test_rejects_kubectl_binary_checksum_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                kubernetes_contract.KUBECTL_LINUX_AMD64_SHA256,
                "0" * 64,
            ),
            "KUBECTL_LINUX_AMD64_SHA256",
        )

    def test_rejects_kind_node_digest_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                kubernetes_contract.KIND_NODE_IMAGE,
                "kindest/node:latest",
            ),
            "KIND_NODE_IMAGE",
        )

    def test_rejects_client_side_only_cluster_dry_run(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                "    --dry-run=server \\\n",
                "    --dry-run=client\n",
            ),
            "dry-run=server",
        )

    def test_rejects_disabled_server_validation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                "    --dry-run=server \\\n    --field-manager \"${FIELD_MANAGER}\" \\\n",
                "    --dry-run=server \\\n    --validate=false \\\n    --field-manager \"${FIELD_MANAGER}\" \\\n",
            ),
            "--validate=false",
        )

    def test_rejects_unbounded_kind_cluster_creation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                "  timeout 600s \\\n  \"${kind_binary}\" create cluster \\\n",
                "  \"${kind_binary}\" create cluster \\\n",
            ),
            "timeout 600s",
        )

    def test_rejects_unbounded_kubectl_api_request(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "tools/ci/validate_kubernetes_cluster_admission.sh"
            text = path.read_text(encoding="utf-8")
            observed = text.count("    --request-timeout=30s \\\n")
            if observed != 1:
                raise AssertionError(f"Expected one admission request timeout, observed {observed}")
            path.write_text(
                text.replace("    --request-timeout=30s \\\n", ""),
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "request-timeout=30s")

    def test_rejects_namespace_persisted_after_workload_admission(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "tools/ci/validate_kubernetes_cluster_admission.sh"
            text = path.read_text(encoding="utf-8")
            if text.count('"namespace-apply"') != 1:
                raise AssertionError("Expected one Namespace apply marker before mutation")
            text = text.replace('"namespace-apply"', '"namespace-apply-before"')
            marker = 'run_server_side_admission "submission-admission-control" "${submission_admission_manifest}"\n'
            if text.count(marker) != 1:
                raise AssertionError("Expected submission admission marker before mutation")
            text = text.replace(marker, marker + '# "namespace-apply" moved after admissions\n')
            path.write_text(text, encoding="utf-8", newline="\n")

        self.validate_mutation(mutate, "must place.*namespace-apply.*before")

    def test_rejects_missing_cluster_runtime_tls_materialization_probe(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                'tls_probe_manifest="${artifacts_directory}/docker-tls-materialization-probe.yaml"\n',
                "",
            ),
            "docker-tls-materialization-probe.yaml",
        )

    def test_rejects_cluster_runtime_tls_materialization_probe_mode_broadening(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                '                install -m 0400 -- "\\${source_path}" "\\${destination_path}"\n',
                '                install -m 0440 -- "\\${source_path}" "\\${destination_path}"\n',
            ),
            "install -m 0400",
        )

    def test_rejects_cluster_runtime_tls_materialization_probe_without_init_owner_mode_check(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                '                test "\\$(stat -c \'%u:%g:%a\' "\\${destination_path}")" = "1654:1654:400"\n',
                "",
            ),
            "destination_path",
        )

    def test_rejects_cluster_runtime_tls_materialization_probe_without_tmpfs(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                "            medium: Memory\n",
                "",
            ),
            "medium: Memory",
        )

    def test_rejects_cluster_runtime_tls_materialization_probe_evidence_schema_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                '    "schema": "coding-agent-kubernetes-cluster-admission/v3",\n',
                '    "schema": "coding-agent-kubernetes-cluster-admission/v1",\n',
            ),
            "coding-agent-kubernetes-cluster-admission/v3",
        )

    def test_rejects_cluster_runtime_tls_materialization_probe_without_evidence_flag(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                '    "runtimeTlsMaterializationProbe": True,\n',
                "",
            ),
            "runtimeTlsMaterializationProbe",
        )

    def test_rejects_cluster_runtime_tls_materialization_probe_image_digest_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                kubernetes_contract.TLS_PROBE_IMAGE,
                "mcr.microsoft.com/dotnet/aspnet:latest",
            ),
            "TLS_PROBE_IMAGE",
        )

    def test_rejects_cluster_tls_probe_previous_runtime_image(self) -> None:
        previous = (
            "mcr.microsoft.com/dotnet/aspnet:10.0.10-noble@"
            "sha256:f1126d438ccc359f51cc6d4701a8deae513856cf10f5fe645d29ea6403dcac6b"
        )
        self.assertNotEqual(previous, kubernetes_contract.TLS_PROBE_IMAGE)
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                kubernetes_contract.TLS_PROBE_IMAGE,
                previous,
            ),
            "TLS_PROBE_IMAGE",
        )

    def test_rejects_cluster_tls_probe_previous_digest_under_current_tag(self) -> None:
        previous_digest = "f1126d438ccc359f51cc6d4701a8deae513856cf10f5fe645d29ea6403dcac6b"
        current = kubernetes_contract.TLS_PROBE_IMAGE
        previous = current.split("sha256:")[0] + "sha256:" + previous_digest
        self.assertNotEqual(previous, current)
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_cluster_admission.sh",
                current,
                previous,
            ),
            "TLS_PROBE_IMAGE",
        )

    def test_rejects_missing_release_cluster_admission_gate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "        run: bash tools/ci/validate_kubernetes_cluster_admission.sh .\n",
                "",
            ),
            "validate_kubernetes_cluster_admission",
        )

    def test_rejects_cluster_gate_before_static_manifest_gate(self) -> None:
        self.validate_mutation(
            lambda root: self.swap_once(
                root,
                ".github/workflows/production-ci.yml",
                "        run: bash tools/ci/validate_kubernetes_manifests.sh .\n",
                "        run: bash tools/ci/validate_kubernetes_cluster_admission.sh .\n",
            ),
            "must place.*before",
        )

    def test_rejects_missing_cluster_admission_evidence_upload(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "          path: artifacts/kubernetes-cluster-admission/\n",
                "",
            ),
            "artifacts/kubernetes-cluster-admission",
        )

    def test_rejects_cluster_gate_not_covered_by_shellcheck(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/lint_shell_scripts.sh",
                '  "tools/ci/validate_kubernetes_cluster_admission.sh"\n',
                "",
            ),
            "shell script quality gate",
        )

    def test_rejects_unsafe_nested_operation_manifest(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "          emptyDir:\n",
                "          hostPath:\n            path: /tmp\n",
            ),
            "operations.*hostPath",
        )

    def test_rejects_target_acceptance_runner_using_a_shell(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '            "shell": False,\n',
                '            "shell": True,\n',
            ),
            'target Kubernetes acceptance runner.*"shell": False',
        )

    def test_rejects_target_acceptance_without_exact_network_policy_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_network_policy_contract.py",
                "    if len(items) != len(REQUIRED_NETWORK_POLICIES):\n",
                "    if len(items) < len(REQUIRED_NETWORK_POLICIES):\n",
            ),
            "shared Kubernetes NetworkPolicy contract.*if len\\(items\\) != len\\(REQUIRED_NETWORK_POLICIES\\)",
        )

    def test_rejects_target_acceptance_without_exact_network_policy_spec_comparison(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_network_policy_contract.py",
                "    if normalized != reviewed:\n",
                "    if False:\n",
            ),
            "shared Kubernetes NetworkPolicy contract.*if normalized != reviewed",
        )

    def test_rejects_target_acceptance_worker_proxy_port_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_network_policy_contract.py",
                '"ports": [{"protocol": "TCP", "port": 3128}]',
                '"ports": [{"protocol": "TCP", "port": 443}]',
            ),
            "shared Kubernetes NetworkPolicy contract.*3128",
        )

    def test_rejects_target_acceptance_offline_network_policy_minimum_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                'if require_positive_int(policies["observedCount"], "observed NetworkPolicy count") != len(REQUIRED_NETWORK_POLICIES):',
                'if require_positive_int(policies["observedCount"], "observed NetworkPolicy count") < len(REQUIRED_NETWORK_POLICIES):',
            ),
            "target Kubernetes acceptance evidence validator.*observedCount",
        )

    def test_rejects_target_acceptance_without_network_policy_release_digest_comparison(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "    if observed_specs_sha256 != expected_specs_sha256:\n",
                "    if False:\n",
            ),
            "target Kubernetes acceptance runner.*observed_specs_sha256 != expected_specs_sha256",
        )

    def test_rejects_target_acceptance_without_offline_network_policy_digest_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                '    if policies["specsSha256"] != expected.network_policy_specs_sha256:\n',
                "    if False:\n",
            ),
            "target Kubernetes acceptance evidence validator.*specsSha256",
        )

    def test_rejects_network_policy_digest_domain_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/kubernetes_network_policy_contract.py",
                'NETWORK_POLICY_SPEC_DIGEST_DOMAIN = "coding-agent-kubernetes-network-policy-specs/v1"\n',
                'NETWORK_POLICY_SPEC_DIGEST_DOMAIN = "coding-agent-kubernetes-network-policy-specs/v2"\n',
            ),
            "shared Kubernetes NetworkPolicy contract.*network-policy-specs/v1",
        )

    def test_rejects_missing_expected_network_policy_digest_argument(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                '    parser.add_argument("--expected-network-policy-specs-sha256", required=True)\n',
                "",
            ),
            "target Kubernetes acceptance evidence validator.*expected-network-policy-specs-sha256",
        )

    def test_rejects_missing_expected_workspace_csi_provisioner_argument(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                '    parser.add_argument("--expected-workspace-csi-provisioner", required=True)\n',
                "",
            ),
            "target Kubernetes acceptance evidence validator.*expected-workspace-csi-provisioner",
        )

    def test_rejects_missing_expected_workspace_storage_class_uid_argument(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                '    parser.add_argument("--expected-workspace-storage-class-uid", required=True)\n',
                "",
            ),
            "target Kubernetes acceptance evidence validator.*expected-workspace-storage-class-uid",
        )

    def test_rejects_workspace_storage_class_uid_live_compare_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "    if uid != expected_uid:\n        raise AcceptanceError(\n            category,\n            \"Workspace StorageClass UID differs from the approved target identity; same-name replacement is blocked.\",\n        )\n",
                "",
            ),
            "target Kubernetes acceptance runner.*same-name replacement is blocked",
        )

    def test_rejects_workspace_storage_class_uid_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                '        "workspaceStorageClassUidToken": pseudonym(\n',
                '        "workspaceStorageClassUidTokenRemoved": pseudonym(\n',
            ),
            "target Kubernetes acceptance evidence validator.*workspaceStorageClassUidToken",
        )

    def test_rejects_target_acceptance_documentation_without_live_network_policy_spec_contract(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/production-deployment.md",
                "逐对象读取并严格比较 live NetworkPolicy spec",
                "只读取 NetworkPolicy 名称",
            ),
            "target acceptance deployment documentation.*live NetworkPolicy spec",
        )

    def test_rejects_target_acceptance_documentation_without_independent_network_policy_digest_expectation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/production-agent-reference-review.md",
                "独立发布期 NetworkPolicy digest expectation",
                "由 live cluster 自行生成 NetworkPolicy digest expectation",
            ),
            "target acceptance reference review.*独立发布期 NetworkPolicy digest expectation",
        )

    def test_rejects_target_acceptance_documentation_without_independent_finally_cleanup(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "独立 `finally`/post-job 必须在 acceptance runner 成败之外执行；",
                "cleanup 可以由 acceptance runner 内部按需执行；",
            ),
            "target acceptance operations documentation must contain 2 occurrence",
        )

    def test_rejects_target_acceptance_documentation_claiming_kubeconfig_delete_revokes_token(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "删除本地 acceptance kubeconfig 不是 token revoke",
                "删除本地 acceptance kubeconfig 即完成 token revoke",
            ),
            "target acceptance operations documentation.*删除本地 acceptance kubeconfig 不是 token revoke",
        )

    def test_rejects_target_acceptance_documentation_without_runtime_reaper_cli(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "python tools/ci/reap_kubernetes_target_acceptance_runtimes.py",
                "python tools/ci/runtime_reaper_command_removed.py",
            ),
            "target acceptance operations documentation.*reap_kubernetes_target_acceptance_runtimes.py",
        )

    def test_rejects_target_acceptance_documentation_without_future_clock_anomaly_boundary(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "runtime-owner-clock-invalid",
                "runtime-owner-clock-ignored",
            ),
            "target acceptance operations documentation.*runtime-owner-clock-invalid",
        )

    def test_rejects_target_acceptance_documentation_without_owner_marker_last_cleanup(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "owner marker 最后删除",
                "owner marker 可在 secret 文件之前删除",
            ),
            "target acceptance operations documentation.*owner marker 最后删除",
        )

    def test_rejects_target_acceptance_documentation_without_runtime_flock(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "立即对 runtime directory 获取 exclusive `flock`",
                "只记录 runtime directory path",
            ),
            "target acceptance operations documentation.*exclusive .*flock",
        )

    def test_rejects_target_acceptance_documentation_without_owner_incarnation_identity(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "PID start ticks",
                "PID number",
            ),
            "target acceptance operations documentation.*PID start ticks",
        )

    def test_rejects_target_acceptance_documentation_without_external_identity_cleanup_boundary(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/github-agent-comparison.md",
                "ServiceAccount/RBAC 的最终 cleanup 仍依赖外部 release orchestrator",
                "runner 自身保证全部 ServiceAccount/RBAC cleanup",
            ),
            "target acceptance GitHub comparison.*ServiceAccount/RBAC 的最终 cleanup",
        )

    def test_rejects_target_acceptance_identity_cleanup_without_uid_precondition(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/manage_kubernetes_target_acceptance_identity.py",
                '            "preconditions": {"uid": uid},\n',
                '            "preconditions": {},\n',
            ),
            "target Kubernetes acceptance identity manager.*preconditions",
        )

    def test_rejects_target_acceptance_identity_without_run_annotation_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/manage_kubernetes_target_acceptance_identity.py",
                '        metadata["annotations"] = {RUN_ANNOTATION: run_id}\n',
                '        metadata["annotations"] = {}\n',
            ),
            "target Kubernetes acceptance identity manager.*RUN_ANNOTATION",
        )
    def test_rejects_target_acceptance_without_named_workspace_pvc_get(self) -> None:
        stanza = (
            '  - apiGroups: [""]\n'
            '    resources: ["persistentvolumeclaims"]\n'
            '    resourceNames: ["coding-agent-workspace"]\n'
            '    verbs: ["get"]\n'
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/target-acceptance-rbac.yaml",
                stanza,
                "",
            ),
            "target Kubernetes acceptance RBAC.*persistentvolumeclaims",
        )

    def test_rejects_target_acceptance_without_named_workspace_storage_class_get(self) -> None:
        stanza = (
            '  - apiGroups: ["storage.k8s.io"]\n'
            '    resources: ["storageclasses"]\n'
            '    resourceNames: ["coding-agent-workspace-rwop"]\n'
            '    verbs: ["get"]\n'
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/target-acceptance-rbac.yaml",
                stanza,
                "",
            ),
            "target Kubernetes acceptance RBAC.*(?:storage.k8s.io|storageclasses)",
        )

    def test_rejects_workspace_storage_class_get_in_namespaced_role(self) -> None:
        stanza = (
            '  - apiGroups: ["storage.k8s.io"]\n'
            '    resources: ["storageclasses"]\n'
            '    resourceNames: ["coding-agent-workspace-rwop"]\n'
            '    verbs: ["get"]\n'
        )

        def mutate(root: Path) -> None:
            path = root / "deploy/kubernetes/operations/target-acceptance-rbac.yaml"
            source = path.read_text(encoding="utf-8")
            if source.count(stanza) != 1:
                raise AssertionError("StorageClass RBAC stanza must be unique")
            source = source.replace(stanza, "", 1)
            role_marker = 'rules:\n  - apiGroups: ["apps"]\n'
            if source.count(role_marker) != 1:
                raise AssertionError("namespaced Role marker must be unique")
            source = source.replace(
                role_marker,
                "rules:\n" + stanza + '  - apiGroups: ["apps"]\n',
                1,
            )
            path.write_text(source, encoding="utf-8", newline="\n")

        self.validate_mutation(
            mutate,
            "target Kubernetes acceptance ClusterRole named StorageClass read",
        )

    def test_rejects_target_acceptance_secret_or_mutation_permission(self) -> None:
        marker = '    resources: ["configmaps"]\n'
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/target-acceptance-rbac.yaml",
                marker,
                marker + '  # resources: ["secrets"]\n  # verbs: ["patch"]\n',
            ),
            "target Kubernetes acceptance RBAC.*forbidden fragment",
        )

    def test_rejects_target_acceptance_schema_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                'SCHEMA = "coding-agent-kubernetes-target-acceptance/v10"\n',
                'SCHEMA = "coding-agent-kubernetes-target-acceptance/v4"\n',
            ),
            "target Kubernetes acceptance evidence validator.*coding-agent-kubernetes-target-acceptance/v10",
        )

    def test_rejects_target_acceptance_without_private_input_snapshot(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        runtime = create_private_runtime(args.output_dir.parent, snapshot)\n",
                "        runtime = snapshot  # private snapshot materialization removed\n",
            ),
            "target Kubernetes acceptance runner.*create_private_runtime",
        )

    def test_rejects_target_acceptance_without_resolved_kubeconfig_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "            token_audit = audit_resolved_kubeconfig(expected, client, args.expected_token_audience)\n",
                "            token_audit = None  # resolved kubeconfig policy removed\n",
            ),
            "target Kubernetes acceptance runner.*audit_resolved_kubeconfig",
        )

    def test_rejects_target_acceptance_without_reviewed_static_token_header_shapes(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '    if header_keys not in ({"alg", "kid"}, {"alg", "kid", "typ"}):\n',
                "    if False:  # protected-header shape policy removed\n",
            ),
            r"target Kubernetes acceptance runner.*header_keys not in",
        )

    def test_rejects_target_acceptance_with_unreviewed_static_token_algorithm(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                'ALLOWED_TOKEN_ALGORITHMS = frozenset({"RS256", "ES256", "ES384", "ES512"})\n',
                'ALLOWED_TOKEN_ALGORITHMS = frozenset({"RS256", "ES256", "EdDSA"})\n',
            ),
            r"target Kubernetes acceptance runner.*ALLOWED_TOKEN_ALGORITHMS",
        )

    def test_rejects_target_acceptance_without_exact_static_token_audience(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "    if audiences != [expected_audience]:\n",
                "    if not audiences:  # exact audience binding removed\n",
            ),
            r"target Kubernetes acceptance runner.*audiences != \[expected_audience\]",
        )

    def test_rejects_target_acceptance_without_static_token_lifetime_bound(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "    if lifetime <= 0 or lifetime > MAX_TOKEN_LIFETIME_SECONDS:\n",
                "    if lifetime <= 0:  # maximum token lifetime removed\n",
            ),
            "target Kubernetes acceptance runner.*lifetime > MAX_TOKEN_LIFETIME_SECONDS",
        )

    def test_rejects_target_acceptance_without_static_token_credential_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "    validate_identity(client.whoami(), expected_credential_id)\n",
                "    validate_identity(client.whoami(), str(uuid.uuid4()))  # audited JTI binding removed\n",
            ),
            r"target Kubernetes acceptance runner.*validate_identity\(client.whoami\(\), expected_credential_id\)",
        )

    def test_rejects_missing_static_token_claim_negative_test(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_kubernetes_target_acceptance_contract.py",
                "test_resolved_kubeconfig_enforces_static_token_audience_freshness_and_unbound_identity",
                "test_resolved_kubeconfig_allows_unreviewed_token_claims",
            ),
            "target Kubernetes acceptance negative tests.*test_resolved_kubeconfig_enforces_static_token",
        )

    def test_rejects_target_acceptance_without_private_runtime_cleanup(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "            cleanup_private_runtime(runtime)\n",
                "            # private runtime cleanup removed\n",
            ),
            "target Kubernetes acceptance runner.*cleanup_private_runtime",
        )

    def test_rejects_target_acceptance_without_fd_scan_platform_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        or os.scandir not in os.supports_fd\n",
                "        or False  # fd-scan capability guard removed\n",
            ),
            "target Kubernetes acceptance runner.*os.scandir not in os.supports_fd",
        )

    def test_rejects_missing_posix_fd_primitive_negative_test(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_kubernetes_target_acceptance_contract.py",
                "test_production_entrypoint_requires_posix_fd_primitives",
                "test_production_entrypoint_requires_linux",
            ),
            "target Kubernetes acceptance negative tests.*test_production_entrypoint_requires_posix_fd_primitives",
        )

    def test_rejects_target_acceptance_without_posix_dirfd_cleanup_dispatch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                """        removed = cleanup_private_runtime_dirfd(
            runtime,
            allow_partial=allow_partial,
            maximum_total_bytes=maximum_total_bytes,
            deadline=deadline,
        )
""",
                """        removed = cleanup_private_runtime_path(
            runtime,
            allow_partial=allow_partial,
            maximum_total_bytes=maximum_total_bytes,
            deadline=deadline,
        )
""",
            ),
            "POSIX dirfd cleanup dispatch",
        )

    def test_rejects_target_acceptance_cleanup_with_path_unlink(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        os.unlink(parts[-1], dir_fd=parent_descriptor)\n",
                "        os.unlink(parts[-1])\n",
            ),
            "target Kubernetes acceptance runner.*os.unlink",
        )

    def test_rejects_target_acceptance_cleanup_with_path_rmdir(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        os.rmdir(parts[-1], dir_fd=parent_descriptor)\n",
                "        os.rmdir(parts[-1])\n",
            ),
            "target Kubernetes acceptance runner.*os.rmdir",
        )

    def test_rejects_target_acceptance_cleanup_without_directory_nofollow(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '''def private_directory_open_flags() -> int:
    flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    return flags
''',
                '''def private_directory_open_flags() -> int:
    return os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0)
''',
            ),
            "POSIX no-follow cleanup handles.*missing required fragment",
        )

    def test_rejects_target_acceptance_cleanup_without_post_unlink_handle_check(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        if os.fstat(file_descriptor).st_nlink != 0:\n",
                "        if False:\n",
            ),
            r"target Kubernetes acceptance runner.*os.fstat\(file_descriptor\).st_nlink",
        )

    def test_rejects_target_acceptance_cleanup_without_post_rmdir_handle_check(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        if os.fstat(child_descriptor).st_nlink != 0:\n",
                "        if False:\n",
            ),
            r"target Kubernetes acceptance runner.*os.fstat\(child_descriptor\).st_nlink",
        )

    def test_rejects_target_acceptance_cleanup_without_dirfd_no_delete_preflight(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        require_exact_dirfd_entries(runtime_descriptor, observed, runtime_metadata)\n",
                "        # dirfd no-delete preflight removed\n",
            ),
            "target Kubernetes acceptance runner.*require_exact_dirfd_entries",
        )

    def test_rejects_target_acceptance_cleanup_with_path_root_rmdir(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        os.rmdir(runtime.directory.name, dir_fd=parent_descriptor)\n",
                "        os.rmdir(runtime.directory)\n",
            ),
            r"target Kubernetes acceptance runner.*os.rmdir\(runtime.directory.name",
        )

    def test_rejects_missing_dirfd_cleanup_negative_test(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_kubernetes_target_acceptance_contract.py",
                "test_private_runtime_cleanup_uses_verified_dirfds_and_detects_name_replacement",
                "test_private_runtime_cleanup_uses_paths",
            ),
            "target Kubernetes acceptance negative tests.*test_private_runtime_cleanup_uses_verified_dirfds",
        )

    def test_rejects_target_acceptance_without_kuberc_isolation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '        self.environment["KUBECTL_KUBERC"] = "false"\n',
                '        # kuberc isolation removed\n',
            ),
            "target Kubernetes acceptance runner.*KUBECTL_KUBERC",
        )

    def test_rejects_target_acceptance_without_cleanup_identity_recheck(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "                stable_file_identity(current) != stable_file_identity(metadata)\n",
                "                False\n",
            ),
            "target Kubernetes acceptance runner.*stable_file_identity",
        )

    def test_rejects_target_acceptance_without_private_kubectl_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '            "--cache-dir", self._cache_argument,\n',
                "",
            ),
            "target Kubernetes acceptance runner.*cache-dir",
        )

    def test_rejects_target_acceptance_inheriting_parent_environment(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        self.environment = {\n",
                "        self.environment = os.environ.copy()\n        self.environment.update({\n",
            ),
            "target Kubernetes acceptance runner.*self.environment",
        )

    def test_rejects_target_acceptance_merging_parent_environment(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        # kuberc can inject per-command defaults before explicit CLI arguments are\n",
                "        self.environment.update(os.environ.copy())\n        # kuberc can inject per-command defaults before explicit CLI arguments are\n",
            ),
            "target Kubernetes acceptance runner.*os.environ.copy",
        )

    def test_rejects_target_acceptance_without_explicit_child_environment(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '            "env": self.environment,\n',
                "",
            ),
            'target Kubernetes acceptance runner.*"env": self.environment',
        )

    def test_rejects_target_acceptance_without_close_fds(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '            "close_fds": True,\n',
                '            "close_fds": False,\n',
            ),
            'target Kubernetes acceptance runner.*"close_fds": True',
        )

    def test_rejects_target_acceptance_without_passed_runtime_handles(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '            "pass_fds": self._descriptors,\n',
                "",
            ),
            'target Kubernetes acceptance runner.*"pass_fds": self._descriptors',
        )

    def test_rejects_target_acceptance_without_procfs_handle_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '        return tuple(f"/proc/self/fd/{descriptor}" for descriptor in (\n',
                "        return tuple(str(self._descriptor_paths[descriptor]) for descriptor in (\n",
            ),
            "target Kubernetes acceptance runner.*/proc/self/fd",
        )

    def test_rejects_target_acceptance_without_runner_platform_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "def require_production_platform() -> None:\n",
                "def check_production_platform() -> None:\n",
            ),
            "target Kubernetes acceptance runner.*require_production_platform",
        )

    def test_rejects_target_acceptance_without_validator_platform_guard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                "def require_production_platform() -> None:\n",
                "def check_production_platform() -> None:\n",
            ),
            "target Kubernetes acceptance evidence validator.*require_production_platform",
        )

    def test_rejects_target_acceptance_direct_passed_evidence_write(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "        publish_evidence(args.output_dir, document, expected, require_passed=True)\n",
                "        write_evidence(args.output_dir, document)\n",
            ),
            "target Kubernetes acceptance runner.*publish_evidence",
        )

    def test_rejects_target_acceptance_direct_failure_evidence_write(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "    publish_evidence(directory, document, expected, require_passed=False)\n",
                "    write_evidence(directory, document)\n",
            ),
            "target Kubernetes acceptance runner.*publish_evidence",
        )

    def test_rejects_target_acceptance_without_no_replace_directory_publish(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "def rename_directory_no_replace(parent_descriptor: int, source_name: str, destination_name: str) -> None:\n",
                "def rename_directory(parent_descriptor: int, source_name: str, destination_name: str) -> None:\n",
            ),
            "target Kubernetes acceptance runner.*rename_directory_no_replace",
        )

    def test_rejects_target_acceptance_without_post_semantic_stable_reread(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                "        or final_evidence_bytes != evidence_bytes\n",
                "        or False\n",
            ),
            "target Kubernetes acceptance evidence validator.*final_evidence_bytes",
        )

    def test_rejects_target_acceptance_validator_resolving_cli_path_early(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                "        validate_evidence_directory(args.evidence_dir, expected)\n",
                "        validate_evidence_directory(args.evidence_dir.resolve(), expected)\n",
            ),
            "target Kubernetes acceptance evidence validator.*validate_evidence_directory",
        )

    def test_rejects_missing_handle_binding_negative_test(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_kubernetes_target_acceptance_contract.py",
                "test_kubectl_uses_open_runtime_handles_and_detects_input_drift",
                "test_kubectl_runtime_inputs",
            ),
            "target Kubernetes acceptance negative tests.*test_kubectl_uses_open_runtime_handles",
        )

    def test_rejects_missing_atomic_publication_negative_test(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_kubernetes_target_acceptance_contract.py",
                "test_evidence_publication_is_atomic_no_replace_and_cleans_partial_staging",
                "test_evidence_publication",
            ),
            "target Kubernetes acceptance negative tests.*test_evidence_publication_is_atomic",
        )

    def test_rejects_target_acceptance_without_api_server_expectation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                '    parser.add_argument("--expected-api-server", required=True)\n',
                "",
            ),
            "target Kubernetes acceptance evidence validator.*expected-api-server",
        )

    def test_rejects_target_acceptance_without_stable_evidence_read(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_kubernetes_target_acceptance.py",
                "    observed_sha256, evidence_bytes, evidence_metadata = stable_read_regular_file(evidence_path, MAX_EVIDENCE_BYTES)\n",
                "    observed_sha256, evidence_bytes = sha256_file(evidence_path, MAX_EVIDENCE_BYTES)\n",
            ),
            "target Kubernetes acceptance evidence validator.*stable_read_regular_file",
        )

    def test_rejects_target_acceptance_without_effective_subject_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                "    validate_identity(client.whoami(), expected_credential_id)\n",
                "    # identity check removed\n",
            ),
            "target Kubernetes acceptance runner.*validate_identity",
        )

    def test_rejects_target_acceptance_without_exact_config_digest_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                '        "configuration-digest-mismatch",\n',
                '        "configuration-invalid",\n',
            ),
            "target Kubernetes acceptance runner.*configuration-digest-mismatch",
        )

    def test_rejects_missing_target_acceptance_negative_test(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/tests/test_kubernetes_target_acceptance_contract.py",
                "test_subprocess_is_invoked_without_a_shell",
                "test_subprocess_invocation",
            ),
            "target Kubernetes acceptance negative tests.*test_subprocess_is_invoked_without_a_shell",
        )

    def test_rejects_target_acceptance_owner_marker_written_after_kubeconfig(self) -> None:
        owner_write = """        write_private_regular_at(
            owned_runtime_descriptor,
            runtime.owner_marker.name,
            runtime_owner_bytes(owner),
            0o600,
            "runtime-snapshot-failed",
        )
"""
        kubeconfig_write = """        write_private_regular_at(
            owned_runtime_descriptor,
            runtime.kubeconfig.name,
            snapshot.kubeconfig_bytes,
            0o600,
            "runtime-snapshot-failed",
        )
"""
        self.validate_mutation(
            lambda root: self.swap_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                owner_write,
                kubeconfig_write,
            ),
            "durable owner marker ordering.*must place",
        )

    def test_rejects_target_acceptance_owner_marker_without_parent_fsync_before_kubeconfig(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                """        finally:
            os.close(cache_descriptor)
        os.fsync(owned_runtime_descriptor)
        write_private_regular_at(
            owned_runtime_descriptor,
            runtime.kubectl.name,
""",
                """        finally:
            os.close(cache_descriptor)
        write_private_regular_at(
            owned_runtime_descriptor,
            runtime.kubectl.name,
""",
            ),
            "durable owner marker directory ordering.*must place",
        )

    def test_rejects_target_acceptance_private_file_writer_without_fsync(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                """        os.fchmod(descriptor, mode)
        os.fsync(descriptor)
        metadata = os.fstat(descriptor)
""",
                """        os.fchmod(descriptor, mode)
        metadata = os.fstat(descriptor)
""",
            ),
            "durable private file writer",
        )

    def test_rejects_target_acceptance_reaper_after_runtime_creation(self) -> None:
        reaper_block = """            reap_summary = reap_stale_private_runtimes(
                args.output_dir.parent,
                minimum_age_seconds=args.stale_runtime_minimum_age_seconds,
                maximum_elapsed_seconds=args.stale_runtime_reap_seconds,
            )
            if reap_summary.retained:
                raise AcceptanceError(
                    "runtime-reap-unsafe",
                    "One or more ambiguous stale-runtime candidates were retained for operator isolation.",
                )
"""
        runtime_create = """        runtime = create_private_runtime(args.output_dir.parent, snapshot)
"""
        self.validate_mutation(
            lambda root: self.swap_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                reaper_block,
                runtime_create,
            ),
            "stale-runtime preflight ordering.*must place",
        )

    def test_rejects_target_acceptance_owner_marker_removed_before_secret_files(self) -> None:
        secret_cleanup = """        for name in (runtime.kubeconfig.name, runtime.kubectl.name):
            if name in top_files:
                unlink_private_regular_relative(runtime_descriptor, (name,), top_files[name], directory_metadata)
"""
        owner_cleanup = """        if runtime.owner_marker.name in top_files:
            unlink_private_regular_relative(
                runtime_descriptor,
                (runtime.owner_marker.name,),
                top_files[runtime.owner_marker.name],
                directory_metadata,
            )
"""
        self.validate_mutation(
            lambda root: self.swap_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                secret_cleanup,
                owner_cleanup,
            ),
            "owner-marker-last cleanup ordering.*must place",
        )

    def test_rejects_target_acceptance_reaper_cli_succeeding_with_retained_candidates(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/reap_kubernetes_target_acceptance_runtimes.py",
                """    return 1 if summary.retained else 0
""",
                """    return 0
""",
            ),
            "stale-runtime reaper CLI.*return 1 if summary.retained else 0",
        )

    def test_rejects_target_acceptance_owner_lock_published_before_flock(self) -> None:
        self.validate_mutation(
            lambda root: self.swap_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                """        if not lock_private_runtime_descriptor(runtime_descriptor, nonblocking=True):
            raise AcceptanceError("runtime-lock-failed", "New private runtime lock was already held.")
""",
                """        owned_runtime_descriptor = runtime_descriptor
        runtime.owner_lock_fd = owned_runtime_descriptor
        runtime_descriptor = None
""",
            ),
            "target Kubernetes acceptance runtime ownership lock ordering.*must place",
        )

    def test_rejects_target_acceptance_runtime_lock_without_flock(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                """        fcntl.flock(descriptor, operation)
""",
                """        # advisory ownership lock removed
""",
            ),
            "target Kubernetes acceptance runner.*fcntl.flock",
        )

    def test_rejects_target_acceptance_clock_anomaly_after_too_young_classification(self) -> None:
        clock_guard = """    if youngest_identity_time - now_unix_seconds > MAX_STALE_RUNTIME_FUTURE_SKEW_SECONDS:
        raise AcceptanceError(
            "runtime-owner-clock-invalid",
            "Runtime identity timestamp is too far ahead of the reaper wall clock.",
        )
"""
        too_young = """                if identity_age_seconds < minimum_age_seconds:
                    too_young += 1
                    continue
"""
        self.validate_mutation(
            lambda root: self.swap_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                clock_guard,
                too_young,
            ),
            "stale-runtime clock ordering.*must place",
        )

    def test_rejects_target_acceptance_owner_death_without_pid_start_ticks(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                """    return incarnation.start_ticks != owner.owner_start_ticks
""",
                """    return False
""",
            ),
            "target Kubernetes acceptance runner.*incarnation.start_ticks",
        )

    def test_rejects_target_acceptance_owner_death_without_boot_identity(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/run_kubernetes_target_acceptance.py",
                """    if owner.boot_id != current_boot_id:
""",
                """    if False:
""",
            ),
            "target Kubernetes acceptance runner.*owner.boot_id",
        )

    def test_rejects_carriage_return_in_security_manifest(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "deploy/kubernetes/namespace.yaml"
            path.write_bytes(path.read_bytes().replace(b"\n", b"\r\n", 1))

        self.validate_mutation(mutate, "LF-only")


    def test_rejects_missing_external_root_environment_ingress(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, 'tools/ci/kubernetes_artifact_contract.py', 'default=os.environ.get("CODING_AGENT_KUBERNETES_ARTIFACT_ROOT")', 'default=None'),
            'CODING_AGENT_KUBERNETES_ARTIFACT_ROOT',
        )

    def test_rejects_missing_external_root_disjoint_boundary(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, 'tools/ci/kubernetes_artifact_contract.py', 'external.is_relative_to(root) or root.is_relative_to(external)', 'False'),
            'external.is_relative_to',
        )

    def test_rejects_missing_external_root_requires_explicit_attempt(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, 'tools/ci/kubernetes_artifact_contract.py', 'generate=artifact_root is None', 'generate=True'),
            'generate=artifact_root',
        )

    def test_rejects_missing_external_directory_preservation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, 'tools/ci/kubernetes_artifact_contract.py', 'external Kubernetes artifact attempt directory already exists; use a fresh dedicated root.', 'removed preservation guard'),
            'already exists',
        )

    def test_rejects_missing_windows_classified_output(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, 'tools/ci/validate_kubernetes_manifests.ps1', '$artifactsDirectory = Join-Path $artifactRootPath "kubernetes"', '$artifactsDirectory = Join-Path $repositoryRootPath "artifacts/kubernetes"'),
            'artifactRootPath',
        )

    def test_rejects_missing_bash_classified_output(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, 'tools/ci/validate_kubernetes_manifests.sh', '${CODING_AGENT_KUBERNETES_ARTIFACT_ROOT}/kubernetes', '${repository_root}/artifacts/kubernetes'),
            'CODING_AGENT_KUBERNETES_ARTIFACT_ROOT',
        )

if __name__ == "__main__":
    unittest.main()
