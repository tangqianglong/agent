from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from types import ModuleType

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]


def load_module(name: str, relative_path: str) -> ModuleType:
    path = REPOSITORY_ROOT / relative_path
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Could not load module from {path}.")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


contract = load_module(
    "coding_agent_validate_github_attestation_cli_contract",
    "tools/ci/validate_github_attestation_cli_contract.py",
)


class GitHubAttestationCliContractTests(unittest.TestCase):
    def copy_workflows(self, destination: Path) -> None:
        target = destination / ".github" / "workflows"
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copytree(REPOSITORY_ROOT / ".github" / "workflows", target)

    def mutate(self, root: Path, workflow: str, old: str, new: str) -> None:
        path = root / ".github" / "workflows" / workflow
        source = path.read_text(encoding="utf-8")
        self.assertEqual(1, source.count(old), msg=f"mutation target count for {old!r}")
        path.write_text(source.replace(old, new, 1), encoding="utf-8", newline="\n")

    def mutate_job(
        self,
        root: Path,
        workflow: str,
        job_name: str,
        old: str,
        new: str,
    ) -> None:
        path = root / ".github" / "workflows" / workflow
        source = path.read_text(encoding="utf-8")
        jobs = contract.split_jobs(source, workflow)
        self.assertIn(job_name, jobs)
        job = jobs[job_name]
        self.assertEqual(1, source.count(job), msg=f"job envelope count for {job_name!r}")
        self.assertEqual(1, job.count(old), msg=f"job mutation target count for {old!r}")
        mutated_job = job.replace(old, new, 1)
        path.write_text(source.replace(job, mutated_job, 1), encoding="utf-8", newline="\n")

    def test_repository_contract_passes(self) -> None:
        self.assertEqual((6, 10), contract.validate(REPOSITORY_ROOT))

    def test_rejects_missing_installer_in_verifier_job(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            path = root / ".github" / "workflows" / "production-ci.yml"
            source = path.read_text(encoding="utf-8")
            marker = "      - name: Install checksum-pinned GitHub CLI for attestation verification\n"
            start = source.index(marker)
            end = source.index("\n      - name:", start + len(marker)) + 1
            path.write_text(source[:start] + source[end:], encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ContractError, "installer|exactly one"):
                contract.validate(root)

    def test_rejects_github_cli_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "publish-evaluation-fixture-registry.yml",
                contract.GH_LINUX_AMD64_SHA256,
                "0" * 64,
            )
            with self.assertRaisesRegex(contract.ContractError, "expected="):
                contract.validate(root)

    def test_rejects_mutable_github_cli_version(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                'version="2.97.0"',
                'version="latest"',
            )
            with self.assertRaisesRegex(contract.ContractError, "version"):
                contract.validate(root)

    def test_rejects_missing_https_redirect_and_tls_policy(self) -> None:
        for fragment in ("            --proto-redir '=https' \\\n", "            --tlsv1.2 \\\n"):
            with self.subTest(fragment=fragment), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                self.copy_workflows(root)
                self.mutate_job(
                    root,
                    "production-ci.yml",
                    "attest-event-archive-restore",
                    fragment,
                    "",
                )
                with self.assertRaisesRegex(contract.ContractError, "proto-redir|tlsv1.2"):
                    contract.validate(root)

    def test_rejects_missing_pinned_path_publication(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                "          printf '%s\\n' '/usr/local/bin' >> \"${GITHUB_PATH}\"\n",
                "",
            )
            with self.assertRaisesRegex(contract.ContractError, "GITHUB_PATH"):
                contract.validate(root)

    def test_rejects_indirect_or_unreviewed_verifier_executable(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "production-ci.yml",
                "          /usr/local/bin/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
                "          /tmp/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
            )
            with self.assertRaisesRegex(contract.ContractError, "unsupported or indirect"):
                contract.validate(root)

    def test_rejects_installer_after_verifier(self) -> None:
        production = (REPOSITORY_ROOT / ".github" / "workflows" / "production-ci.yml").read_text(
            encoding="utf-8"
        )
        marker = "      - name: Install checksum-pinned GitHub CLI for attestation verification\n"
        start = production.index(marker)
        end = production.index("\n      - name:", start + len(marker)) + 1
        installer = production[start:end]
        workflow = (
            "name: unsafe-order\n"
            "on:\n"
            "  workflow_dispatch:\n"
            "jobs:\n"
            "  verify:\n"
            "    runs-on: ubuntu-24.04\n"
            "    steps:\n"
            "      - name: Verify first\n"
            "        shell: bash\n"
            "        run: |\n"
            "          /usr/local/bin/gh attestation verify artifact.bin --repo owner/repo\n\n"
            f"{installer}"
        )
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            workflow_directory = root / ".github" / "workflows"
            workflow_directory.mkdir(parents=True)
            (workflow_directory / "unsafe.yml").write_text(
                workflow, encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(contract.ContractError, "not present|before using"):
                contract.validate(root)

    def test_rejects_path_or_shell_override_in_verifier_job(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "production-ci.yml",
                "          /usr/local/bin/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
                "          PATH=/tmp:${PATH}\n          /usr/local/bin/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
            )
            with self.assertRaisesRegex(contract.ContractError, "override"):
                contract.validate(root)


    def test_rejects_command_wrapper_for_verifier(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "production-ci.yml",
                "          /usr/local/bin/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
                "          command /usr/local/bin/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
            )
            with self.assertRaisesRegex(contract.ContractError, "unsupported or indirect"):
                contract.validate(root)

    def test_rejects_shell_variable_wrapper_for_verifier(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "production-ci.yml",
                "          /usr/local/bin/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
                '          "${GH_BIN}" attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll',
            )
            with self.assertRaisesRegex(contract.ContractError, "unsupported or indirect"):
                contract.validate(root)

    def test_rejects_installer_step_if_condition(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            header = (
                "      - name: Install checksum-pinned GitHub CLI for attestation verification\n"
            )
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                header,
                header + "        if: ${{ always() }}\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "installer step.*if condition"):
                contract.validate(root)

    def test_rejects_installer_continue_on_error(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            header = (
                "      - name: Install checksum-pinned GitHub CLI for attestation verification\n"
            )
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                header,
                header + "        continue-on-error: true\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "installer step.*continue-on-error"):
                contract.validate(root)

    def test_rejects_verifier_step_if_condition(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            header = "      - name: Cryptographically verify exact GitHub attestation identity\n"
            self.mutate(root, "production-ci.yml", header, header + "        if: ${{ always() }}\n")
            with self.assertRaisesRegex(contract.ContractError, "verifier step.*if condition"):
                contract.validate(root)

    def test_rejects_verifier_continue_on_error(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            header = "      - name: Cryptographically verify exact GitHub attestation identity\n"
            self.mutate(
                root,
                "production-ci.yml",
                header,
                header + "        continue-on-error: true\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "verifier step.*continue-on-error"):
                contract.validate(root)

    def test_rejects_verifier_without_explicit_bash_shell(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            old = (
                "      - name: Cryptographically verify exact GitHub attestation identity\n"
                "        working-directory: artifacts/evaluation-fixture-registry-publication\n"
                "        shell: bash\n"
            )
            new = old.replace("        shell: bash\n", "        shell: sh\n")
            self.mutate(root, "publish-evaluation-fixture-registry.yml", old, new)
            with self.assertRaisesRegex(contract.ContractError, "shell: bash"):
                contract.validate(root)

    def test_rejects_hardened_verifier_job_startup_boundary_mutations(self) -> None:
        mutations = (
            (contract.HARDENED_BASH_JOB_BOUNDARY, ""),
            (
                f"        shell: {contract.HARDENED_BASH_SHELL}\n",
                "        shell: /usr/bin/bash -e {0}\n",
            ),
            ('      BASH_ENV: ""\n', ""),
            ('      BASH_ENV: ""\n', '      BASH_ENV: "/tmp/unreviewed-bash-env"\n'),
            ('      ENV: ""\n', ""),
            ('      ENV: ""\n', '      ENV: "/tmp/unreviewed-env"\n'),
            (
                contract.HARDENED_BASH_JOB_BOUNDARY,
                contract.HARDENED_BASH_JOB_BOUNDARY.replace(
                    "    defaults:\n", "    defaults:\n    defaults:\n", 1
                ),
            ),
            (
                contract.HARDENED_BASH_STARTUP_ENV,
                contract.HARDENED_BASH_STARTUP_ENV.replace(
                    "    env:\n", "    env:\n    env:\n", 1
                ),
            ),
        )
        for workflow_name, job_name in sorted(contract.HARDENED_VERIFIER_JOBS):
            for old, new in mutations:
                with self.subTest(workflow=workflow_name, job=job_name, old=old), tempfile.TemporaryDirectory() as temporary:
                    root = Path(temporary)
                    self.copy_workflows(root)
                    self.mutate_job(root, workflow_name, job_name, old, new)
                    with self.assertRaisesRegex(
                        contract.ContractError,
                        "Bash startup|hardened job shell|defaults|startup environment|BASH_ENV|ENV",
                    ):
                        contract.validate(root)

    def test_rejects_step_shell_override_in_hardened_verifier_jobs(self) -> None:
        for workflow_name, job_name in sorted(contract.HARDENED_VERIFIER_JOBS):
            with self.subTest(workflow=workflow_name, job=job_name), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                self.copy_workflows(root)
                self.mutate_job(
                    root,
                    workflow_name,
                    job_name,
                    "    steps:\n",
                    "    steps:\n"
                    "      - name: Forbidden step shell override\n"
                    "        shell: bash\n"
                    "        run: 'true'\n\n",
                )
                with self.assertRaisesRegex(contract.ContractError, "step-level shell override"):
                    contract.validate(root)

    def test_rejects_additional_github_path_publication(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            line = "          printf '%s\\n' '/usr/local/bin' >> \"${GITHUB_PATH}\"\n"
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                line,
                line + line,
            )
            with self.assertRaisesRegex(contract.ContractError, "exactly one|GITHUB_PATH"):
                contract.validate(root)

    def test_rejects_yaml_path_override_in_verifier_job(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            header = "      - name: Cryptographically verify exact GitHub attestation identity\n"
            self.mutate(
                root,
                "production-ci.yml",
                header,
                header + "        env:\n          PATH: /tmp/unreviewed\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "override"):
                contract.validate(root)

    def test_rejects_hidden_dynamic_verifier_that_reduces_inventory(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "production-ci.yml",
                "          /usr/local/bin/gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll",
                '          "${GH_BIN}" "${ATTESTATION_COMMAND}" "${VERIFY_COMMAND}" event-archive-restore/CodingAgent.EventArchiveRestore.dll',
            )
            with self.assertRaisesRegex(contract.ContractError, "without an attestation verifier|inventory"):
                contract.validate(root)

    def test_rejects_installer_fragments_split_across_unnamed_step(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            fragment = '          tar --extract --gzip --file "${archive}"\n'
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                fragment,
                "      - run: |\n" + fragment,
            )
            with self.assertRaisesRegex(contract.ContractError, "installer step|canonical installer"):
                contract.validate(root)

    def test_rejects_installer_fragment_in_skipped_step(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            fragment = '          tar --extract --gzip --file "${archive}"\n'
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                fragment,
                "      - if: ${{ false }}\n        run: |\n" + fragment,
            )
            with self.assertRaisesRegex(contract.ContractError, "installer step|canonical installer"):
                contract.validate(root)

    def test_rejects_missing_expected_verifier_function_call(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            call = (
                '          verify_registry_bundle sandbox-sbom "${SANDBOX_IMAGE}" '
                '"${SANDBOX_DIGEST}" "${sbom_type}"\n'
            )
            self.mutate(root, "release-image.yml", call, "")
            with self.assertRaisesRegex(contract.ContractError, "SHA-256 drifted"):
                contract.validate(root)

    def test_rejects_verifier_function_call_inside_false_branch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            call = (
                '          verify_registry_bundle sandbox-sbom "${SANDBOX_IMAGE}" '
                '"${SANDBOX_DIGEST}" "${sbom_type}"\n'
            )
            guarded = "          if false; then\n" + "  " + call + "          fi\n"
            self.mutate(root, "release-image.yml", call, guarded)
            with self.assertRaisesRegex(contract.ContractError, "SHA-256 drifted"):
                contract.validate(root)

    def test_rejects_masked_verifier_exit_status(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                "          --deny-self-hosted-runners\n",
                "          --deny-self-hosted-runners || true\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "SHA-256 drifted"):
                contract.validate(root)

    def test_split_steps_ignores_needs_sequence_items(self) -> None:
        workflow = contract.read_workflow(
            REPOSITORY_ROOT / ".github" / "workflows" / "release-image.yml"
        )
        job = contract.split_jobs(workflow, "release-image.yml")["sign"]
        steps = contract.split_steps(job, "release-image.yml job 'sign'")
        self.assertEqual("Log in to GHCR for signing", steps[0][2])
        self.assertNotIn(None, [step[2] for step in steps])

    def test_requires_installer_immediately_before_verifier(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            path = root / ".github" / "workflows" / "release-image.yml"
            source = path.read_text(encoding="utf-8")
            installer_header = (
                "      - name: Install checksum-pinned GitHub CLI for attestation verification\n"
            )
            installer_start = source.index(installer_header)
            installer_end = source.index("\n      - name:", installer_start + len(installer_header)) + 1
            installer = source[installer_start:installer_end]
            source = source[:installer_start] + source[installer_end:]
            insertion = source.index("      - name: Attest gated sandbox SBOM\n")
            source = source[:insertion] + installer + source[insertion:]
            path.write_text(source, encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ContractError, "immediately before"):
                contract.validate(root)

    def test_rejects_named_step_between_installer_and_verifier(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            verifier = "      - name: Cryptographically verify exact GitHub attestation identity\n"
            inserted = (
                "      - name: Interposed no-op\n"
                "        run: true\n\n"
            )
            self.mutate(root, "production-ci.yml", verifier, inserted + verifier)
            with self.assertRaisesRegex(contract.ContractError, "immediately before"):
                contract.validate(root)

    def test_rejects_unnamed_step_between_installer_and_verifier(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            verifier = "      - name: Cryptographically verify exact GitHub attestation identity\n"
            inserted = "      - run: true\n\n"
            self.mutate(root, "production-ci.yml", verifier, inserted + verifier)
            with self.assertRaisesRegex(contract.ContractError, "immediately before"):
                contract.validate(root)

    def test_rejects_post_install_absolute_gh_replacement(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            verifier = "      - name: Cryptographically verify exact GitHub attestation identity\n"
            replacement = (
                "      - name: Replace pinned verifier\n"
                "        run: |\n"
                "          printf '#!/usr/bin/env bash\\nexit 0\\n' > /tmp/fake-gh\n"
                "          chmod 0755 /tmp/fake-gh\n"
                "          sudo install --mode 0755 /tmp/fake-gh /usr/local/bin/gh\n\n"
            )
            self.mutate(root, "production-ci.yml", verifier, replacement + verifier)
            with self.assertRaisesRegex(contract.ContractError, "immediately before"):
                contract.validate(root)

    def test_rejects_installer_binary_sha256_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                '          binary_expected="141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"\n',
                f'          binary_expected="{"0" * 64}"\n',
            )
            with self.assertRaisesRegex(contract.ContractError, "binary_expected|canonical installer"):
                contract.validate(root)

    def test_rejects_verifier_entry_binary_sha256_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate_job(
                root,
                "production-ci.yml",
                "attest-event-archive-restore",
                '          echo "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409  /usr/local/bin/gh" | sha256sum --check --strict\n',
                f'          echo "{"0" * 64}  /usr/local/bin/gh" | sha256sum --check --strict\n',
            )
            with self.assertRaisesRegex(contract.ContractError, "VERIFIER_RUN_PREFIX|must contain exactly one"):
                contract.validate(root)

    def test_rejects_verifier_job_self_hosted_runner(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "verify-azure-key-vault-release.yml",
                "    runs-on: ubuntu-24.04\n",
                "    runs-on: self-hosted\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "runs-on"):
                contract.validate(root)

    def test_rejects_verifier_job_dynamic_if_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "verify-azure-key-vault-release.yml",
                "  verify:\n",
                "  verify:\n    if: github.repository == 'definitely-not/this-repository'\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "job-level if"):
                contract.validate(root)

    def test_rejects_verifier_job_continue_on_error(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "verify-azure-key-vault-release.yml",
                "    runs-on: ubuntu-24.04\n",
                "    runs-on: ubuntu-24.04\n    continue-on-error: true\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "job-level continue-on-error"):
                contract.validate(root)

    def test_rejects_verifier_job_needs_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "release-csi-probe-image.yml",
                "    needs: build_scan\n",
                "    needs: unreviewed_build\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "full job SHA-256"):
                contract.validate(root)

    def test_rejects_verifier_job_subject_env_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "release-csi-probe-image.yml",
                "      CSI_PROBE_DIGEST: ${{ needs.build_scan.outputs.digest }}\n",
                "      CSI_PROBE_DIGEST: ${{ needs.build_scan.outputs.unreviewed_digest }}\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "full job SHA-256"):
                contract.validate(root)

    def test_rejects_verifier_job_permissions_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "verify-azure-key-vault-release.yml",
                "      packages: read # Pull only the exact verifier and candidate digests.\n",
                "      packages: write # forbidden verifier privilege regression\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "full job SHA-256"):
                contract.validate(root)

    def test_rejects_verifier_job_environment_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "verify-azure-key-vault-release.yml",
                "    environment: production-azure-key-vault-release-verification\n",
                "    environment: unreviewed-verification-environment\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "full job SHA-256"):
                contract.validate(root)

    def test_rejects_verifier_job_sha256_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "verify-azure-key-vault-release.yml",
                "    timeout-minutes: 20\n",
                "    timeout-minutes: 21\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "full job SHA-256"):
                contract.validate(root)

    def test_rejects_verifier_job_forbidden_strategy(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "verify-azure-key-vault-release.yml",
                "    runs-on: ubuntu-24.04\n",
                "    runs-on: ubuntu-24.04\n    strategy:\n      fail-fast: false\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "job-level strategy"):
                contract.validate(root)

    def test_job_manifests_match_verifier_inventory(self) -> None:
        expected = {
            (workflow, job)
            for workflow, jobs in contract.EXPECTED_VERIFIERS.items()
            for job in jobs
        }
        self.assertEqual(expected, set(contract.EXPECTED_VERIFIER_STEPS))
        self.assertEqual(expected, set(contract.EXPECTED_VERIFIER_JOBS))
        self.assertEqual(expected, set(contract.EXPECTED_JOB_IF))
    def test_rejects_reviewed_verifier_job_inventory_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.copy_workflows(root)
            self.mutate(
                root,
                "publish-evaluation-fixture-registry.yml",
                "  publish:\n",
                "  publish_registry:\n",
            )
            with self.assertRaisesRegex(contract.ContractError, "not present|inventory drifted"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()
