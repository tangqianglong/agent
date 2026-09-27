from __future__ import annotations

import importlib.util
import json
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


release_gate = load_module(
    "coding_agent_validate_release_production_gate",
    "tools/ci/validate_release_production_gate.py",
)
pushed_reference = load_module(
    "coding_agent_validate_pushed_image_reference",
    "tools/ci/validate_pushed_image_reference.py",
)
ubuntu_snapshot = load_module(
    "coding_agent_validate_ubuntu_snapshot_contract",
    "tools/ci/validate_ubuntu_snapshot_contract.py",
)
ubuntu_manifest = load_module(
    "coding_agent_validate_ubuntu_package_manifest",
    "tools/ci/validate_ubuntu_package_manifest.py",
)


class ReleaseProductionGateContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.workflow = (REPOSITORY_ROOT / ".github/workflows/release-image.yml").read_text(
            encoding="utf-8"
        )

    def test_repository_workflow_passes(self) -> None:
        release_gate.validate(self.workflow)

    def test_repository_dependency_review_bridge_passes(self) -> None:
        release_gate.validate_dependency_review_contract(REPOSITORY_ROOT)

    def test_dependency_review_bridge_rejects_weakening(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            source = REPOSITORY_ROOT / ".github/workflows/production-ci.yml"
            target = root / ".github/workflows/production-ci.yml"
            target.parent.mkdir(parents=True)
            target.write_text(
                source.read_text(encoding="utf-8").replace(
                    "          fail-on-severity: low\n",
                    "          fail-on-severity: high\n",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "dependency review contract"):
                release_gate.validate_dependency_review_contract(root)

    def test_repository_dependabot_bridge_passes(self) -> None:
        release_gate.validate_dependabot_contract(REPOSITORY_ROOT)

    def test_dependabot_bridge_rejects_policy_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            source = REPOSITORY_ROOT / ".github/dependabot.yml"
            target = root / ".github/dependabot.yml"
            target.parent.mkdir(parents=True)
            target.write_text(
                source.read_text(encoding="utf-8").replace(
                    "    open-pull-requests-limit: 10\n",
                    "    open-pull-requests-limit: 20\n",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "Dependabot contract"):
                release_gate.validate_dependabot_contract(root)

    def test_repository_merge_queue_bridge_passes(self) -> None:
        release_gate.validate_merge_queue_contract(REPOSITORY_ROOT)

    def test_merge_queue_bridge_rejects_cancellation(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            source = REPOSITORY_ROOT / ".github/workflows/production-ci.yml"
            target = root / ".github/workflows/production-ci.yml"
            target.parent.mkdir(parents=True)
            target.write_text(
                source.read_text(encoding="utf-8").replace(
                    "  cancel-in-progress: ${{ github.event_name != 'merge_group' }}\n",
                    "  cancel-in-progress: true\n",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "merge queue contract"):
                release_gate.validate_merge_queue_contract(root)

    def test_permission_inline_rationale_is_parsed_without_weakening_exact_values(self) -> None:
        publish = release_gate.read_jobs(self.workflow)["publish"]
        observed = release_gate.read_permissions(publish, "publish job")
        self.assertEqual({"contents": "read", "packages": "write"}, observed)

    def test_rejects_empty_permission_inline_rationale(self) -> None:
        unsafe = self.workflow.replace(
            "      packages: write # Push only untagged candidates consumed by downstream gates.\n",
            "      packages: write #\n",
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "invalid permission entry"):
            release_gate.validate(unsafe)

    def test_rejects_non_remote_buildx_driver(self) -> None:
        unsafe = self.workflow.replace("          driver: remote\n", "          driver: docker-container\n", 1)
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaises(ValueError):
            release_gate.validate(unsafe)

    def test_rejects_non_container_remote_endpoint(self) -> None:
        unsafe = self.workflow.replace(
            "          endpoint: docker-container://${{ steps.buildkit-primary.outputs.container }}\n",
            "          endpoint: tcp://127.0.0.1:1234\n",
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaises(ValueError):
            release_gate.validate(unsafe)

    def test_rejects_buildkit_daemon_override_inputs(self) -> None:
        anchor = "          cleanup: true\n\n"
        for injected in (
            "          driver-opts: image=moby/buildkit:latest\n",
            "          buildkitd-flags: --allow-insecure-entitlement network.host\n",
            "          buildkitd-config-inline: |\n            insecure-entitlements = [\"security.insecure\"]\n",
            "          append: attacker-node\n",
        ):
            with self.subTest(injected=injected):
                unsafe = self.workflow.replace(
                    anchor,
                    anchor.rstrip("\n") + "\n" + injected + "\n",
                    1,
                )
                self.assertNotEqual(unsafe, self.workflow)
                with self.assertRaises(ValueError):
                    release_gate.validate(unsafe)

    def test_rejects_build_request_entitlement(self) -> None:
        unsafe = self.workflow.replace(
            "          no-cache: true\n",
            "          no-cache: true\n          allow: network.host\n",
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "forbidden BuildKit entitlement"):
            release_gate.validate(unsafe)

    def test_rejects_setup_action_cleanup_defense_removal(self) -> None:
        unsafe = self.workflow.replace("          cleanup: true\n", "          cleanup: false\n", 1)
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "remote Buildx input block"):
            release_gate.validate(unsafe)

    def test_rejects_setup_action_binary_cache_reenablement(self) -> None:
        unsafe = self.workflow.replace("          cache-binary: false\n", "          cache-binary: true\n", 1)
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "remote Buildx input block"):
            release_gate.validate(unsafe)

    def test_rejects_setup_node_package_manager_cache_reenablement(self) -> None:
        unsafe = self.workflow.replace(
            "          package-manager-cache: false\n",
            "          package-manager-cache: true\n",
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "implicit package-manager cache"):
            release_gate.validate(unsafe)

    def test_rejects_setup_node_package_manager_cache_omission(self) -> None:
        unsafe = self.workflow.replace("          package-manager-cache: false\n", "", 1)
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "implicit package-manager cache"):
            release_gate.validate(unsafe)

    def test_rejects_cross_run_actions_cache_injection(self) -> None:
        marker = "      - name: Validate Kubernetes v1.36 production manifest contract\n"
        injected = (
            "      - name: Restore attacker-controlled release cache\n"
            "        uses: actions/cache@27d5ce7f107fe9357f9df03efb73ab90386fccae\n"
            "        with:\n"
            "          path: ${{ runner.temp }}/release-cache\n"
            "          key: release-cache\n\n"
        )
        unsafe = self.workflow.replace(marker, injected + marker, 1)
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "cross-run cache boundary"):
            release_gate.validate(unsafe)

    def test_rejects_missing_explicit_buildkit_start(self) -> None:
        unsafe = self.workflow.replace(
            "python3 tools/ci/remote_buildkit_boundary.py start",
            "python3 tools/ci/remote_buildkit_boundary.py disabled-start",
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaises(ValueError):
            release_gate.validate(unsafe)

    def test_rejects_direct_github_expression_for_buildkit_container(self) -> None:
        unsafe = self.workflow.replace(
            '--container "${BUILDKIT_CONTAINER}"',
            '--container "${{ env.BUILDKIT_CONTAINER }}"',
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "BUILDKIT_CONTAINER"):
            release_gate.validate(unsafe)

    def test_rejects_missing_buildkit_verify_environment_binding(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Verify primary remote BuildKit entitlement boundary",
            "          BUILDKIT_CONTAINER: ${{ steps.buildkit-primary.outputs.container }}\n",
            "",
        )
        with self.assertRaisesRegex(ValueError, "trusted environment binding"):
            release_gate.validate(unsafe)

    def test_rejects_wrong_buildkit_verify_environment_source(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Verify primary remote BuildKit entitlement boundary",
            "          BUILDKIT_CONTAINER: ${{ steps.buildkit-primary.outputs.container }}\n",
            "          BUILDKIT_CONTAINER: ${{ steps.buildkit-repro.outputs.container }}\n",
        )
        with self.assertRaisesRegex(ValueError, "trusted environment binding"):
            release_gate.validate(unsafe)

    def test_rejects_direct_step_output_in_buildkit_verify_shell(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Verify primary remote BuildKit entitlement boundary",
            '--container "${BUILDKIT_CONTAINER}"',
            '--container "${{ steps.buildkit-primary.outputs.container }}"',
        )
        with self.assertRaisesRegex(ValueError, "BUILDKIT_CONTAINER"):
            release_gate.validate(unsafe)

    def test_rejects_unquoted_buildkit_verify_builder_variable(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Verify primary remote BuildKit entitlement boundary",
            '--builder "${BUILDX_BUILDER}"',
            '--builder ${BUILDX_BUILDER}',
        )
        with self.assertRaisesRegex(ValueError, "BUILDX_BUILDER"):
            release_gate.validate(unsafe)

    def test_rejects_wrong_trivy_environment_source(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Scan pushed app and sandbox digests before production gate",
            "          APP_DIGEST: ${{ steps.app-build.outputs.digest }}\n",
            "          APP_DIGEST: ${{ steps.app-rebuild.outputs.digest }}\n",
        )
        with self.assertRaisesRegex(ValueError, "Trivy trusted environment binding"):
            release_gate.validate(unsafe)

    def test_rejects_direct_step_output_in_trivy_shell(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Scan pushed app and sandbox digests before production gate",
            '"${APP_IMAGE}@${APP_DIGEST}"',
            '"${{ steps.image.outputs.app }}@${{ steps.app-build.outputs.digest }}"',
        )
        with self.assertRaisesRegex(ValueError, "Trivy"):
            release_gate.validate(unsafe)

    def test_rejects_direct_github_expression_in_pushed_candidate_finalizer(self) -> None:
        unsafe = self.workflow.replace(
            '--source-commit "${SOURCE_COMMIT}"',
            '--source-commit "${{ github.sha }}"',
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "source-commit"):
            release_gate.validate(unsafe)

    def test_rejects_missing_remote_buildkit_workspace_custody_argument(self) -> None:
        unsafe = self.workflow.replace('          --workspace "${GITHUB_WORKSPACE}"\n', "", 1)
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaises(ValueError):
            release_gate.validate(unsafe)

    def test_remote_buildkit_helper_requires_no_replace_no_follow_and_fsync(self) -> None:
        helper = (REPOSITORY_ROOT / "tools/ci/remote_buildkit_boundary.py").read_text(
            encoding="utf-8"
        )
        mutations = (
            ("os.O_EXCL", "0"),
            ("os.O_NOFOLLOW", "0"),
            ("value.st_nlink != 1", "False"),
            ("os.fsync(file_fd)", "pass  # fsync removed"),
        )
        for old, new in mutations:
            with self.subTest(old=old), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                path = root / "tools/ci/remote_buildkit_boundary.py"
                path.parent.mkdir(parents=True)
                mutated = helper.replace(old, new, 1)
                self.assertNotEqual(mutated, helper)
                path.write_text(mutated, encoding="utf-8", newline="\n")
                with self.assertRaises(ValueError):
                    release_gate.validate_remote_buildkit_helper(root)

    def test_rejects_missing_runtime_probe_production_gate_contract(self) -> None:
        required_fragments = (
            "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: "
            "${{ github.workspace }}/artifacts/docker-acceptance/sandbox-runtime-probe.json",
            "--runtime-probe artifacts/docker-acceptance/sandbox-runtime-probe.json",
            '--expected-image-reference "${CODING_AGENT_DOCKER_TEST_IMAGE}"',
            '--expected-daemon-id "${CODING_AGENT_DOCKER_TEST_DAEMON_ID}"',
            '--expected-container-user "1654:1654"',
            "--expected-memory-bytes 1073741824",
            "--expected-pids-limit 128",
            "--expected-cpu-millicores 1000",
            "--expected-tmpfs-bytes 134217728",
        )
        for fragment in required_fragments:
            with self.subTest(fragment=fragment):
                unsafe = self.workflow.replace(fragment, "", 1)
                self.assertNotEqual(unsafe, self.workflow)
                with self.assertRaises(ValueError):
                    release_gate.validate(unsafe)

    def test_rejects_runtime_probe_production_gate_contract_drift(self) -> None:
        drift_cases = (
            (
                "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: "
                "${{ github.workspace }}/artifacts/docker-acceptance/sandbox-runtime-probe.json",
                "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: "
                "${{ runner.temp }}/sandbox-runtime-probe.json",
            ),
            (
                "--runtime-probe artifacts/docker-acceptance/sandbox-runtime-probe.json",
                "--runtime-probe artifacts/docker-acceptance/runtime.json",
            ),
            (
                '--expected-image-reference "${CODING_AGENT_DOCKER_TEST_IMAGE}"',
                '--expected-image-reference "sandbox:mutable"',
            ),
            (
                '--expected-daemon-id "${CODING_AGENT_DOCKER_TEST_DAEMON_ID}"',
                '--expected-daemon-id "unbound-daemon"',
            ),
            ('--expected-container-user "1654:1654"', '--expected-container-user "0:0"'),
            ("--expected-memory-bytes 1073741824", "--expected-memory-bytes 2147483648"),
            ("--expected-pids-limit 128", "--expected-pids-limit 256"),
            ("--expected-cpu-millicores 1000", "--expected-cpu-millicores 2000"),
            ("--expected-tmpfs-bytes 134217728", "--expected-tmpfs-bytes 268435456"),
        )
        for required, drifted in drift_cases:
            with self.subTest(required=required, drifted=drifted):
                unsafe = self.workflow.replace(required, drifted, 1)
                self.assertNotEqual(unsafe, self.workflow)
                with self.assertRaises(ValueError):
                    release_gate.validate(unsafe)

    def test_rejects_runtime_probe_fragment_moved_outside_required_step(self) -> None:
        cases = (
            (
                "Run mandatory Docker durable lifecycle against pushed digest",
                "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: "
                "${{ github.workspace }}/artifacts/docker-acceptance/sandbox-runtime-probe.json",
                "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: "
                "${{ runner.temp }}/sandbox-runtime-probe.json",
            ),
            (
                "Validate pushed-digest Docker acceptance evidence",
                "--expected-memory-bytes 1073741824",
                "--expected-memory-bytes 2147483648",
            ),
        )
        upload_marker = "      - name: Upload pushed-digest production-gate evidence\n"
        for step_name, required, drifted in cases:
            with self.subTest(step_name=step_name, required=required):
                unsafe = self.replace_in_step(self.workflow, step_name, required, drifted)
                unsafe = unsafe.replace(upload_marker, f"      # {required}\n{upload_marker}", 1)
                with self.assertRaises(ValueError):
                    release_gate.validate(unsafe)

    def test_rejects_commented_runtime_probe_argument_bypass(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Validate pushed-digest Docker acceptance evidence",
            "          --expected-memory-bytes 1073741824\n",
            "          # --expected-memory-bytes 1073741824\n",
        )
        with self.assertRaisesRegex(ValueError, "forbidden"):
            release_gate.validate(unsafe)

    def test_rejects_missing_repository_text_hygiene_gate(self) -> None:
        unsafe = self.workflow.replace(
            "      - name: Validate repository text hygiene\n"
            "        run: python3 tools/ci/validate_repository_text_hygiene.py .\n\n",
            "",
            1,
        )
        with self.assertRaisesRegex(ValueError, "repository text hygiene"):
            release_gate.validate(unsafe)

    def test_rejects_repository_text_hygiene_after_restore(self) -> None:
        step = (
            "      - name: Validate repository text hygiene\n"
            "        run: python3 tools/ci/validate_repository_text_hygiene.py .\n\n"
        )
        unsafe = self.workflow.replace(step, "", 1)
        restore = "      - name: Restore release source\n"
        insertion = unsafe.index(restore)
        next_step = unsafe.index("      - name:", insertion + len(restore))
        unsafe = unsafe[:next_step] + step + unsafe[next_step:]
        with self.assertRaisesRegex(ValueError, "must place"):
            release_gate.validate(unsafe)

    @staticmethod
    def replace_in_step(workflow: str, step_name: str, old: str, new: str) -> str:
        marker = f"      - name: {step_name}\n"
        start = workflow.index(marker)
        end = workflow.find("      - name: ", start + len(marker))
        if end < 0:
            end = len(workflow)
        step = workflow[start:end]
        if old not in step:
            raise AssertionError(f"Could not find {old!r} in step {step_name!r}.")
        return workflow[:start] + step.replace(old, new, 1) + workflow[end:]

    def test_rejects_mutable_buildx_action_version(self) -> None:
        unsafe = self.workflow.replace("          version: v0.36.1\n", "          version: latest\n", 1)
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaises(ValueError):
            release_gate.validate(unsafe)

    def test_rejects_promotion_buildx_checksum_drift(self) -> None:
        unsafe = self.workflow.replace(
            "48af8a397ebd60178778bf63611dbcebe5f5e7a9be90eb9147b24b9587455778",
            "0" * 64,
            1,
        )
        self.assertNotEqual(unsafe, self.workflow)
        with self.assertRaisesRegex(ValueError, "promotion Buildx client install"):
            release_gate.validate(unsafe)

    def test_rejects_build_without_timestamp_rewrite(self) -> None:
        unsafe = self.workflow.replace(",rewrite-timestamp=true", "")
        with self.assertRaisesRegex(ValueError, "rewrite-timestamp"):
            release_gate.validate(unsafe)

    def test_rejects_build_without_source_date_epoch(self) -> None:
        unsafe = self.workflow.replace(
            "SOURCE_DATE_EPOCH=${{ steps.source.outputs.source-date-epoch }}",
            "SOURCE_DATE_EPOCH=0",
            4,
        )
        with self.assertRaisesRegex(ValueError, "SOURCE_DATE_EPOCH"):
            release_gate.validate(unsafe)

    def test_rejects_mutable_event_timestamp_fallback(self) -> None:
        unsafe = self.workflow.replace(
            "BUILD_DATE=${{ steps.source.outputs.created }}",
            "BUILD_DATE=${{ github.event.head_commit.timestamp || github.event.repository.updated_at }}",
            2,
        )
        with self.assertRaisesRegex(ValueError, "BUILD_DATE"):
            release_gate.validate(unsafe)

    def test_rejects_buildkit_compatibility_drift(self) -> None:
        unsafe = self.workflow.replace("compatibility-version=30", "compatibility-version=20")
        with self.assertRaisesRegex(ValueError, "compatibility-version=30"):
            release_gate.validate(unsafe)

    def test_rejects_missing_independent_reproducibility_builder(self) -> None:
        marker = "      - name: Set up independent reproducibility remote Docker Buildx client\n"
        start = self.workflow.index(marker)
        end = self.workflow.index("      - name: Rebuild and push app candidate", start)
        unsafe = self.workflow[:start] + self.workflow[end:]
        with self.assertRaisesRegex(ValueError, "independent reproducibility remote Docker Buildx client"):
            release_gate.validate(unsafe)

    def test_rejects_rebuild_that_reuses_primary_builder(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Rebuild and push app candidate with independent builder and no cache",
            "builder: ${{ steps.buildx-repro.outputs.name }}",
            "builder: ${{ steps.buildx-primary.outputs.name }}",
        )
        with self.assertRaisesRegex(ValueError, "expected builder"):
            release_gate.validate(unsafe)

    def test_rejects_primary_build_without_no_cache(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Build and push untagged unattested app candidate by digest",
            "          no-cache: true\n",
            "",
        )
        with self.assertRaisesRegex(ValueError, "no-cache build"):
            release_gate.validate(unsafe)

    def test_rejects_rebuild_without_no_cache(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Rebuild and push app candidate with independent builder and no cache",
            "          no-cache: true\n",
            "",
        )
        with self.assertRaisesRegex(ValueError, "no-cache build"):
            release_gate.validate(unsafe)

    def test_rejects_rebuild_input_drift(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Rebuild and push app candidate with independent builder and no cache",
            "VERSION=${{ github.ref_name }}",
            "VERSION=${{ github.ref_name }}-drift",
        )
        with self.assertRaisesRegex(ValueError, "byte-for-byte identical"):
            release_gate.validate(unsafe)

    def test_rejects_digest_mismatch_fail_open_bypass(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Verify independent no-cache rebuild digest equality",
            'if not evidence["digestEqualityVerified"]:',
            "if False:",
        )
        with self.assertRaisesRegex(ValueError, "digestEqualityVerified"):
            release_gate.validate(unsafe)

    def test_rejects_digest_equality_gate_after_scanning(self) -> None:
        marker = "      - name: Verify independent no-cache rebuild digest equality\n"
        start = self.workflow.index(marker)
        end = self.workflow.index(
            "      - name: Validate pushed digest identities and registry availability\n",
            start,
        )
        equality_step = self.workflow[start:end]
        unsafe = self.workflow[:start] + self.workflow[end:]
        insertion = unsafe.index("      - name: Upload finalized untagged pushed-candidate evidence\n")
        unsafe = unsafe[:insertion] + equality_step + unsafe[insertion:]
        with self.assertRaisesRegex(ValueError, "must place"):
            release_gate.validate(unsafe)

    def test_rejects_reproducibility_evidence_without_rebuild_digest(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Verify independent no-cache rebuild digest equality",
            '                  "rebuildDigest": os.environ["APP_REBUILD_DIGEST"],\n',
            "",
        )
        with self.assertRaisesRegex(ValueError, "rebuildDigest"):
            release_gate.validate(unsafe)

    def test_rejects_reproducibility_evidence_without_verified_flag(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Verify independent no-cache rebuild digest equality",
            '              "digestEqualityVerified": app_equal and sandbox_equal,\n',
            "",
        )
        with self.assertRaisesRegex(ValueError, "digestEqualityVerified"):
            release_gate.validate(unsafe)

    def test_rejects_pre_gate_tag_push(self) -> None:
        unsafe = self.workflow.replace(
            "outputs: type=image,name=${{ steps.image.outputs.app }},push-by-digest=true,name-canonical=true,push=true",
            "push: true\n          tags: ghcr.io/example/agent:1.2.3",
            2,
        )
        with self.assertRaisesRegex(ValueError, "push-by-digest"):
            release_gate.validate(unsafe)

    def test_rejects_promotion_that_can_create_a_new_index_digest(self) -> None:
        unsafe = self.workflow.replace("              --prefer-index=false \\\n", "", 1)
        with self.assertRaisesRegex(ValueError, "prefer-index"):
            release_gate.validate(unsafe)

    def test_rejects_missing_tag_overwrite_preflight(self) -> None:
        unsafe = self.workflow.replace(
            '          preflight_subject app "${APP_IMAGE}" "${APP_DIGEST}"\n'
            '          preflight_subject sandbox "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}"\n',
            "",
            1,
        )
        with self.assertRaisesRegex(ValueError, "preflight_subject"):
            release_gate.validate(unsafe)

    def test_rejects_registry_errors_treated_as_absent_tags(self) -> None:
        unsafe = self.workflow.replace(
            "              if manifest_status == 404:\n",
            "              if manifest_status != 200:\n",
            1,
        )
        with self.assertRaisesRegex(ValueError, "manifest_status == 404"):
            release_gate.validate(unsafe)

    def test_rejects_existing_tag_digest_conflict_bypass(self) -> None:
        unsafe = self.workflow.replace(
            "              if observed_digest != expected_digest:\n",
            "              if False:\n",
            1,
        )
        with self.assertRaisesRegex(ValueError, "observed_digest != expected_digest"):
            release_gate.validate(unsafe)

    def test_rejects_tag_preflight_after_registry_mutation(self) -> None:
        first = self.workflow.index(
            '          preflight_subject app "${APP_IMAGE}" "${APP_DIGEST}"\n'
        )
        end = self.workflow.index(
            '          promote_subject app "${APP_IMAGE}" "${APP_DIGEST}"\n', first
        )
        preflight = self.workflow[first:end]
        unsafe = self.workflow[:first] + self.workflow[end:]
        insertion = unsafe.index(
            '          promote_subject sandbox "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}"\n'
        ) + len('          promote_subject sandbox "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}"\n')
        unsafe = unsafe[:insertion] + preflight + unsafe[insertion:]

        with self.assertRaisesRegex(ValueError, "must place"):
            release_gate.validate(unsafe)

    def test_rejects_promotion_without_verified_signing_dependency(self) -> None:
        unsafe = self.workflow.replace(
            "  promote:\n    needs:\n      - publish\n      - sign\n",
            "  promote:\n    needs: publish\n",
            1,
        )
        with self.assertRaisesRegex(ValueError, "promote job must need exactly"):
            release_gate.validate(unsafe)

    def test_rejects_unexpected_bypass_job(self) -> None:
        unsafe = self.workflow + "\n  bypass:\n    runs-on: ubuntu-24.04\n"
        with self.assertRaisesRegex(ValueError, "unexpected=\\['bypass'\\]"):
            release_gate.validate(unsafe)

    def test_rejects_unpinned_github_cli_checksum(self) -> None:
        unsafe = self.workflow.replace(
            "a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112",
            "0" * 64,
            1,
        )
        with self.assertRaisesRegex(ValueError, "a2c9b849"):
            release_gate.validate(unsafe)

    def test_rejects_unpinned_github_cli_binary_checksum(self) -> None:
        unsafe = self.workflow.replace(
            'binary_expected="141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"',
            'binary_expected="' + ("0" * 64) + '"',
            1,
        )
        with self.assertRaisesRegex(ValueError, "141507c3"):
            release_gate.validate(unsafe)

    def test_rejects_github_cli_verifier_entry_checksum_drift(self) -> None:
        unsafe = self.workflow.replace(
            'echo "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409  /usr/local/bin/gh" | sha256sum --check --strict',
            'echo "' + ("0" * 64) + '  /usr/local/bin/gh" | sha256sum --check --strict',
            1,
        )
        with self.assertRaisesRegex(ValueError, "141507c3"):
            release_gate.validate(unsafe)

    def test_rejects_named_step_between_github_cli_installer_and_verifier(self) -> None:
        marker = r"""          printf '%s\n' '/usr/local/bin' >> "${GITHUB_PATH}"

      - name: Verify current and registry-published GitHub attestations
"""
        replacement = r"""          printf '%s\n' '/usr/local/bin' >> "${GITHUB_PATH}"

      - name: Replace reviewed GitHub CLI
        run: sudo cp /tmp/gh /usr/local/bin/gh

      - name: Verify current and registry-published GitHub attestations
"""
        self.assertEqual(self.workflow.count(marker), 1)
        unsafe = self.workflow.replace(marker, replacement, 1)
        with self.assertRaisesRegex(ValueError, "immediately before"):
            release_gate.validate(unsafe)

    def test_rejects_unnamed_step_between_github_cli_installer_and_verifier(self) -> None:
        marker = r"""          printf '%s\n' '/usr/local/bin' >> "${GITHUB_PATH}"

      - name: Verify current and registry-published GitHub attestations
"""
        replacement = r"""          printf '%s\n' '/usr/local/bin' >> "${GITHUB_PATH}"

      - run: sudo cp /tmp/gh /usr/local/bin/gh

      - name: Verify current and registry-published GitHub attestations
"""
        self.assertEqual(self.workflow.count(marker), 1)
        unsafe = self.workflow.replace(marker, replacement, 1)
        with self.assertRaisesRegex(ValueError, "immediately before"):
            release_gate.validate(unsafe)

    def test_rejects_mutable_cosign_binary_selection(self) -> None:
        unsafe = self.workflow.replace('          cosign-release: "v3.1.3"\n', "", 1)
        with self.assertRaisesRegex(ValueError, "cosign-release"):
            release_gate.validate(unsafe)

    def test_rejects_missing_registry_attestation_verification(self) -> None:
        unsafe = self.workflow.replace("--bundle-from-oci", "--bundle-from-registry", 1)
        with self.assertRaisesRegex(ValueError, "bundle-from-oci"):
            release_gate.validate(unsafe)

    def test_rejects_attestation_without_source_commit_binding(self) -> None:
        unsafe = self.workflow.replace("--source-digest", "--source-commit", 1)
        with self.assertRaisesRegex(ValueError, "source-digest"):
            release_gate.validate(unsafe)

    def test_rejects_attestation_verification_after_cosign_signing(self) -> None:
        verification_start = self.workflow.index(
            "      - name: Verify current and registry-published GitHub attestations\n"
        )
        verification_end = self.workflow.index(
            "      - name: Install checksum-verified keyless cosign\n", verification_start
        )
        verification = self.workflow[verification_start:verification_end]
        unsafe = self.workflow[:verification_start] + self.workflow[verification_end:]
        insertion = unsafe.index("      - name: Verify the just-created signature identities\n")
        unsafe = unsafe[:insertion] + verification + unsafe[insertion:]

        with self.assertRaisesRegex(ValueError, "must place"):
            release_gate.validate(unsafe)

    def test_rejects_missing_cyclonedx_attestation_predicate(self) -> None:
        unsafe = self.workflow.replace(
            '          sbom_type="https://cyclonedx.org/bom"\n',
            '          sbom_type="https://example.invalid/not-cyclonedx"\n',
            1,
        )
        with self.assertRaisesRegex(ValueError, "cyclonedx"):
            release_gate.validate(unsafe)

    def test_rejects_oidc_permission_outside_signing_job(self) -> None:
        unsafe = self.workflow.replace(
            "  promote:\n    needs:\n      - publish\n      - sign\n",
            "  promote:\n    needs:\n      - publish\n      - sign\n    # forbidden privilege regression\n    id-token: write\n",
            1,
        )
        with self.assertRaises(ValueError):
            release_gate.validate(unsafe)

    def test_pushed_candidate_artifact_custody_contract_is_fail_closed(self) -> None:
        required = (
            "Finalize exact pushed-candidate artifact custody",
            "Upload finalized untagged pushed-candidate evidence",
            "Validate immutable pushed-candidate artifact outputs",
            "Prepare isolated pushed-candidate artifact verification destination",
            "Download immutable pushed-candidate artifact by ID",
            "Verify downloaded pushed-candidate artifact custody",
            "outputs.artifact-id",
            "outputs.artifact-digest",
            "outputs.artifact-url",
        )
        for fragment in required:
            with self.subTest(fragment=fragment):
                unsafe = self.workflow.replace(fragment, f"disabled-{fragment}", 1)
                self.assertNotEqual(unsafe, self.workflow)
                with self.assertRaises(ValueError):
                    release_gate.validate(unsafe)

    def test_pushed_candidate_artifact_upload_rejects_warn(self) -> None:
        unsafe = self.replace_in_step(
            self.workflow,
            "Upload finalized untagged pushed-candidate evidence",
            "          if-no-files-found: error\n",
            "          if-no-files-found: warn\n",
        )
        with self.assertRaisesRegex(ValueError, "if-no-files-found"):
            release_gate.validate(unsafe)

    def test_pushed_candidate_artifact_upload_rejects_option_drift(self) -> None:
        mutations = (
            ("          include-hidden-files: false\n", "          include-hidden-files: true\n"),
            ("          overwrite: false\n", "          overwrite: true\n"),
        )
        for old, new in mutations:
            with self.subTest(old=old):
                unsafe = self.replace_in_step(
                    self.workflow,
                    "Upload finalized untagged pushed-candidate evidence",
                    old,
                    new,
                )
                with self.assertRaises(ValueError):
                    release_gate.validate(unsafe)

    def test_pushed_candidate_artifact_redownload_rejects_identity_or_destination_drift(self) -> None:
        mutations = (
            (
                "Download immutable pushed-candidate artifact by ID",
                "          artifact-ids: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-id }}\n",
                "          name: release-pushed-image-evidence\n",
            ),
            (
                "Download immutable pushed-candidate artifact by ID",
                "          digest-mismatch: error\n",
                "          digest-mismatch: warn\n",
            ),
            (
                "Download immutable pushed-candidate artifact by ID",
                "          digest-mismatch: error\n",
                "          digest-mismatch: error\n          repository: attacker/repository\n          run-id: 7\n",
            ),
            (
                "Prepare isolated pushed-candidate artifact verification destination",
                '          install -d -m 0700 -- "${VERIFY_DIRECTORY}"\n',
                '          install -d -m 0777 -- "${VERIFY_DIRECTORY}"\n',
            ),
            (
                "Verify downloaded pushed-candidate artifact custody",
                "          python3 tools/ci/release_artifact_custody.py verify\n",
                "          python3 tools/ci/release_artifact_custody.py finalize\n",
            ),
        )
        for step, old, new in mutations:
            with self.subTest(step=step, old=old):
                unsafe = self.replace_in_step(self.workflow, step, old, new)
                with self.assertRaises(ValueError):
                    release_gate.validate(unsafe)

    def test_release_artifact_custody_helper_static_contract_rejects_security_drift(self) -> None:
        helper = (REPOSITORY_ROOT / "tools/ci/release_artifact_custody.py").read_text(
            encoding="utf-8"
        )
        mutations = (
            ("os.O_EXCL", "0"),
            ("os.O_NOFOLLOW", "0"),
            ("value.st_nlink != 1", "False"),
            ("os.fchmod(file_fd, 0o400)", "pass  # writable"),
            ("os.fchmod(directory_fd, 0o500)", "pass  # writable"),
            ("os.fsync(file_fd)", "pass  # no durability"),
            ("os.listdir(directory_fd)", "[]"),
            ("for command in (\"finalize\", \"verify\")", "for command in (\"finalize\",)"),
            ("canonical_manifest(args, files) != payload", "False"),
            ("MAX_TOTAL_BYTES = 512 * 1024 * 1024", "MAX_TOTAL_BYTES = 1024 * 1024 * 1024"),
            ('if sum(item["size"] for item in files) > MAX_TOTAL_BYTES:', "if False:"),
            ("if total > MAX_TOTAL_BYTES:", "if False:"),
            ("if before.st_size > remaining_total_bytes:", "if False:"),
            ("read_limit + 1 - total", "MAX_FILE_BYTES"),
            ("if total > remaining_total_bytes:", "if False:"),
            ("remaining_total_bytes=MAX_TOTAL_BYTES - total", "remaining_total_bytes=MAX_TOTAL_BYTES"),
            (
                "files = hash_contract_files(directory_fd, expected)",
                "files = [hash_stable_file(directory_fd, name) for name in expected]",
            ),
            ("read_stable_bytes(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES)", "b'{}'"),
            (
                "terminal_files = hash_contract_files(directory_fd, expected)",
                "terminal_files = files",
            ),
            (
                "terminal_observed_files = hash_contract_files(directory_fd, expected)",
                "terminal_observed_files = manifest_files",
            ),
            ("terminal_payload != manifest_payload", "False"),
            ("terminal_payload != payload", "False"),
            (
                "terminal_manifest_files != files or terminal_files != files",
                "False",
            ),
            (
                "terminal_manifest_files != manifest_files or terminal_observed_files != manifest_files",
                "False",
            ),
            (
                "validate_reopened_directory_identity(args.workspace, args.evidence_dir, directory_fd)",
                "pass  # path identity not reconciled",
            ),
            (
                "        os.fsync(directory_fd)\n\n        terminal_payload = read_stable_bytes",
                "        terminal_payload = read_stable_bytes\n        os.fsync(directory_fd)\n\n        # unsafe order",
            ),
        )
        for old, new in mutations:
            with self.subTest(old=old), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                path = root / "tools/ci/release_artifact_custody.py"
                path.parent.mkdir(parents=True)
                mutated = helper.replace(old, new)
                self.assertNotEqual(mutated, helper)
                path.write_text(mutated, encoding="utf-8", newline="\n")
                with self.assertRaises(ValueError):
                    release_gate.validate_release_artifact_custody_helper(root)

class UbuntuSnapshotContractTests(unittest.TestCase):
    required_paths = (
        ".gitattributes",
        ".dockerignore",
        "Dockerfile",
        "Dockerfile.sandbox",
        "tools/ci/lint_github_actions.sh",
        "tools/ci/extract_verified_tool_archive.py",
        "tools/ci/lint_shell_scripts.sh",
        "tools/container/install-ubuntu-snapshot-packages.sh",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
    )

    def copy_contract(self, destination: Path) -> None:
        for relative in self.required_paths:
            source = REPOSITORY_ROOT / relative
            target = destination / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, target)

    def mutate(self, relative_path: str, old: str, new: str) -> None:
        raise AssertionError("mutate requires a temporary contract root")

    def test_repository_snapshot_contract_passes(self) -> None:
        ubuntu_snapshot.validate(REPOSITORY_ROOT)

    def test_rejects_missing_snapshot_installer_context_exception(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ".dockerignore"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "!tools/container/install-ubuntu-snapshot-packages.sh\n", ""
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "snapshot installer context"):
                ubuntu_snapshot.validate(root)

    def test_rejects_snapshot_context_tail_mutations(self) -> None:
        canonical = (
            "!tools/container/\n"
            "tools/container/*\n"
            "!tools/container/install-ubuntu-snapshot-packages.sh\n"
            ".tmp-*\n.coding-agent-nuget-*\n"
            "**/App_Data\n**/App_Data/**\n"
        )
        mutations = (
            canonical.replace("!tools/container/\n", ""),
            canonical.replace("tools/container/*\n", ""),
            canonical.replace("!tools/container/install-ubuntu-snapshot-packages.sh", "!tools/container/**"),
            canonical.replace("tools/container/*", "tools/container/**"),
            canonical.replace("!tools/container/\ntools/container/*", "tools/container/*\n!tools/container/"),
            canonical + "tools/container/install-ubuntu-snapshot-packages.sh\n",
            canonical + "**/*.sh\n",
            canonical + "!**\n",
            canonical + "!tools/container/other-script.sh\n",
            canonical.replace(".tmp-*\n", ""),
            canonical.replace(".coding-agent-nuget-*\n", ""),
            canonical.replace("**/App_Data/**\n", ""),
        )
        for index, mutated in enumerate(mutations):
            with self.subTest(index=index), tempfile.TemporaryDirectory() as raw_directory:
                root = Path(raw_directory)
                self.copy_contract(root)
                (root / ".dockerignore").write_text(
                    "tools/*\n" + mutated, encoding="utf-8", newline="\n"
                )
                with self.assertRaisesRegex(ValueError, "snapshot installer context"):
                    ubuntu_snapshot.validate(root)

    def test_rejects_duplicate_snapshot_context_exception(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ".dockerignore"
            path.write_text(
                "!tools/container/install-ubuntu-snapshot-packages.sh\n"
                + path.read_text(encoding="utf-8"),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "snapshot installer context"):
                ubuntu_snapshot.validate(root)

    def test_rejects_snapshot_dockerfile_specific_context_override(self) -> None:
        for name in ("Dockerfile.dockerignore", "Dockerfile.sandbox.dockerignore"):
            with self.subTest(name=name), tempfile.TemporaryDirectory() as raw_directory:
                root = Path(raw_directory)
                self.copy_contract(root)
                (root / name).write_text("**\n", encoding="utf-8", newline="\n")
                with self.assertRaisesRegex(ValueError, "snapshot installer context"):
                    ubuntu_snapshot.validate(root)

    def test_rejects_missing_snapshot_context_file(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            (root / ".dockerignore").unlink()
            with self.assertRaisesRegex(ValueError, "snapshot installer context"):
                ubuntu_snapshot.validate(root)

    def test_accepts_snapshot_context_comments_and_blank_lines(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ".dockerignore"
            path.write_text(
                path.read_text(encoding="utf-8") + "\n# inert trailing comment\n\n",
                encoding="utf-8",
                newline="\n",
            )
            ubuntu_snapshot.validate(root)

    def test_rejects_snapshot_timestamp_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "Dockerfile"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "ARG UBUNTU_SNAPSHOT=20260819T000000Z",
                    "ARG UBUNTU_SNAPSHOT=20260818T000000Z",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "snapshot"):
                ubuntu_snapshot.validate(root)

    def test_rejects_base_source_hash_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "Dockerfile.sandbox"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.BASE_SOURCES_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "ubuntu.sources"):
                ubuntu_snapshot.validate(root)

    def test_rejects_mutable_archive_endpoint(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/container/install-ubuntu-snapshot-packages.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    'snapshot_uri="https://snapshot.ubuntu.com/ubuntu/${snapshot}/"',
                    'snapshot_uri="http://archive.ubuntu.com/ubuntu/"',
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "snapshot_uri"):
                ubuntu_snapshot.validate(root)

    def test_rejects_disabled_signature_verification(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/container/install-ubuntu-snapshot-packages.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    'APT::Get::AllowUnauthenticated "false";',
                    'APT::Get::AllowUnauthenticated "true";',
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "AllowUnauthenticated"):
                ubuntu_snapshot.validate(root)

    def test_rejects_unpinned_package_version(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "Dockerfile"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "ARG GIT_VERSION=1:2.43.0-1ubuntu7.3",
                    "ARG GIT_VERSION=latest",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "git version"):
                ubuntu_snapshot.validate(root)

    def test_rejects_release_build_without_snapshot_argument(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ".github/workflows/release-image.yml"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "            UBUNTU_SNAPSHOT=${{ env.UBUNTU_SNAPSHOT }}\n",
                    "",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "UBUNTU_SNAPSHOT"):
                ubuntu_snapshot.validate(root)

    def test_rejects_missing_https_only_redirect_policy(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "    --proto-redir '=https' \\\n",
                    "",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "proto-redir"):
                ubuntu_snapshot.validate(root)

    def test_rejects_relaxed_redirect_protocol_policy(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "--proto-redir '=https'",
                    "--proto-redir '=all'",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "proto-redir"):
                ubuntu_snapshot.validate(root)

    def test_rejects_raw_tar_extraction_regression(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            invocation = (
                '  "${python_binary}" "${verified_tool_archive_extractor}" \\\n'
                '    --format "${archive_format}" \\\n'
                '    --archive "${archive_path}" \\\n'
                '    --destination "${destination}" \\\n'
                '    --expected-member "${expected_member}" \\\n'
                '    || fail "verified workflow-linter archive extraction failed: ${archive_path##*/}"'
            )
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    invocation,
                    '  tar --extract --gzip --file "${archive_path}" --directory "${destination}"',
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "verified_tool_archive_extractor|tar --extract"):
                ubuntu_snapshot.validate(root)

    def test_rejects_missing_expected_tool_member_binding(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    '    --expected-member "${expected_member}" \\\n',
                    "",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "expected-member"):
                ubuntu_snapshot.validate(root)

    def test_rejects_verified_tool_archive_extractor_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ubuntu_snapshot.WORKFLOW_TOOL_ARCHIVE_EXTRACTOR
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "MAX_ENTRIES = 64",
                    "MAX_ENTRIES = 65",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "extractor SHA-256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_symlinked_verified_tool_archive_extractor(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ubuntu_snapshot.WORKFLOW_TOOL_ARCHIVE_EXTRACTOR
            replacement = path.with_suffix(".real.py")
            path.replace(replacement)
            try:
                path.symlink_to(replacement.name)
            except OSError as error:
                self.skipTest(f"symlinks unavailable: {error}")
            with self.assertRaisesRegex(ValueError, "regular non-symlink"):
                ubuntu_snapshot.validate(root)

    def test_rejects_actionlint_linux_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.ACTIONLINT_LINUX_X86_64_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "ACTIONLINT_LINUX_X86_64_SHA256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_actionlint_windows_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.ACTIONLINT_WINDOWS_X86_64_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "ACTIONLINT_WINDOWS_X86_64_SHA256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_missing_attestation_cli_validator_gate(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            invocation = '"${python_binary}" "${attestation_cli_validator}" "${repository_root}"'
            path.write_text(
                path.read_text(encoding="utf-8").replace(invocation, '"${python_binary}" --version', 1),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "attestation_cli_validator"):
                ubuntu_snapshot.validate(root)

    def test_rejects_unusable_python_candidate_probe_removal(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            probe = "sys.version_info.major == 3"
            path.write_text(
                path.read_text(encoding="utf-8").replace(probe, "True", 1),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "sys.version_info.major"):
                ubuntu_snapshot.validate(root)

    def test_rejects_zizmor_linux_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.ZIZMOR_LINUX_X86_64_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "ZIZMOR_LINUX_X86_64_SHA256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_zizmor_windows_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.ZIZMOR_WINDOWS_X86_64_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "ZIZMOR_WINDOWS_X86_64_SHA256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_zizmor_without_offline_no_config_policy(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "  --offline \\\n"
                    "  --no-config \\\n",
                    "",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "--offline"):
                ubuntu_snapshot.validate(root)

    def test_rejects_zizmor_severity_threshold_regression(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_github_actions.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "--min-severity low",
                    "--min-severity medium",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "--min-severity low"):
                ubuntu_snapshot.validate(root)

    def test_rejects_missing_release_actionlint_gate(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ".github/workflows/release-image.yml"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "        run: bash tools/ci/lint_github_actions.sh .\n",
                    "",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "lint_github_actions"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.SHELLCHECK_LINUX_X86_64_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "SHELLCHECK_LINUX_X86_64_SHA256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_windows_checksum_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.SHELLCHECK_WINDOWS_X86_64_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "SHELLCHECK_WINDOWS_X86_64_SHA256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_extractor_hash_pin_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    ubuntu_snapshot.WORKFLOW_TOOL_ARCHIVE_EXTRACTOR_SHA256,
                    "0" * 64,
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_missing_extractor_wiring(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    '"${python_binary}" "${verified_tool_archive_extractor}"',
                    '"${python_binary}" --version',
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "verified_tool_archive_extractor"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_missing_expected_member_binding(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    '--expected-member "${expected_member}"',
                    '--expected-member "shellcheck"',
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "expected-member"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_relaxed_redirect_protocol_policy(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "--proto-redir '=https'",
                    "--proto-redir '=all'",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "proto-redir"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_raw_archive_extraction_regression(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            original = path.read_text(encoding="utf-8")
            invocation = "extract_verified_archive " + "\\" + "\n  \"${shellcheck_archive_format}\""
            mutated = original.replace(
                invocation,
                'tar --extract --xz --file "${archive_path}" --directory "${shellcheck_directory}"',
                1,
            )
            self.assertNotEqual(original, mutated)
            path.write_text(mutated, encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, "extract_verified_archive|tar --extract"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shellcheck_python3_probe_removal(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/ci/lint_shell_scripts.sh"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "sys.version_info.major == 3",
                    "True",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "sys.version_info.major"):
                ubuntu_snapshot.validate(root)

    def test_rejects_missing_release_shell_lint_gate(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ".github/workflows/release-image.yml"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "        run: bash tools/ci/lint_shell_scripts.sh .\n",
                    "",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "lint_shell_scripts"):
                ubuntu_snapshot.validate(root)

    def test_rejects_carriage_return_in_installer(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / "tools/container/install-ubuntu-snapshot-packages.sh"
            path.write_bytes(path.read_bytes() + b"\r")
            with self.assertRaisesRegex(ValueError, "LF-only"):
                ubuntu_snapshot.validate(root)

    def test_rejects_shell_eol_policy_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.copy_contract(root)
            path = root / ".gitattributes"
            path.write_text(
                path.read_text(encoding="utf-8").replace(
                    "*.sh text eol=lf",
                    "*.sh text eol=crlf",
                    1,
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(ValueError, "gitattributes"):
                ubuntu_snapshot.validate(root)


class UbuntuPackageManifestTests(unittest.TestCase):
    snapshot = "20260819T000000Z"
    source_sha256 = "a" * 64

    def write_manifest(self, directory: Path, *, overrides: dict[str, str] | None = None) -> Path:
        values = {
            "schema": "coding-agent-ubuntu-package-manifest/v1",
            "snapshot": self.snapshot,
            "source": f"https://snapshot.ubuntu.com/ubuntu/{self.snapshot}/",
            "source-sha256": self.source_sha256,
            "signed-by": "/usr/share/keyrings/ubuntu-archive-keyring.gpg",
            "check-valid-until": "true",
            "allow-insecure": "false",
            "allow-unauthenticated": "false",
        }
        values.update(overrides or {})
        lines = [f"{name}\t{value}" for name, value in values.items()]
        lines.extend(
            [
                "requested\tgit\t1:2.43.0-1ubuntu7.3\tamd64",
                "package\tbase-files\t13ubuntu10.3\tamd64",
                "package\tgit\t1:2.43.0-1ubuntu7.3\tamd64",
            ]
        )
        path = directory / "ubuntu-packages.tsv"
        path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return path

    def test_accepts_exact_snapshot_manifest(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_manifest(Path(raw_directory))
            summary = ubuntu_manifest.validate_manifest(
                path,
                self.snapshot,
                {"git": ("1:2.43.0-1ubuntu7.3", "amd64")},
            )
        self.assertEqual(self.snapshot, summary["snapshot"])
        self.assertEqual(2, summary["installedPackages"])

    def test_rejects_manifest_snapshot_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_manifest(Path(raw_directory), overrides={"snapshot": "20260818T000000Z"})
            with self.assertRaisesRegex(ValueError, "snapshot"):
                ubuntu_manifest.validate_manifest(
                    path,
                    self.snapshot,
                    {"git": ("1:2.43.0-1ubuntu7.3", "amd64")},
                )

    def test_rejects_manifest_package_version_drift(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_manifest(Path(raw_directory))
            with self.assertRaisesRegex(ValueError, "Requested package set drifted"):
                ubuntu_manifest.validate_manifest(
                    path,
                    self.snapshot,
                    {"git": ("1:2.43.0-1ubuntu7.2", "amd64")},
                )

    def test_rejects_manifest_insecure_policy(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_manifest(Path(raw_directory), overrides={"allow-insecure": "true"})
            with self.assertRaisesRegex(ValueError, "allow-insecure"):
                ubuntu_manifest.validate_manifest(
                    path,
                    self.snapshot,
                    {"git": ("1:2.43.0-1ubuntu7.3", "amd64")},
                )

    def test_rejects_unsorted_installed_packages(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_manifest(Path(raw_directory))
            text = path.read_text(encoding="utf-8")
            text = text.replace(
                "package\tbase-files\t13ubuntu10.3\tamd64\npackage\tgit\t1:2.43.0-1ubuntu7.3\tamd64\n",
                "package\tgit\t1:2.43.0-1ubuntu7.3\tamd64\npackage\tbase-files\t13ubuntu10.3\tamd64\n",
            )
            path.write_text(text, encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "sorted"):
                ubuntu_manifest.validate_manifest(
                    path,
                    self.snapshot,
                    {"git": ("1:2.43.0-1ubuntu7.3", "amd64")},
                )


class PushedImageReferenceTests(unittest.TestCase):
    repository = "ghcr.io/acme/coding-agent-sandbox"
    registry_digest = "sha256:" + ("a" * 64)
    expected_reference = f"{repository}@{registry_digest}"
    local_image_id = "sha256:" + ("b" * 64)

    def write_inspect(self, directory: Path, **overrides: object) -> Path:
        image: dict[str, object] = {
            "Id": self.local_image_id,
            "RepoDigests": [self.expected_reference],
            "Os": "linux",
            "Architecture": "amd64",
            "RootFS": {"Type": "layers", "Layers": ["sha256:" + ("c" * 64)]},
        }
        image.update(overrides)
        path = directory / "inspect.json"
        path.write_text(json.dumps([image]), encoding="utf-8")
        return path

    def test_accepts_exact_pushed_digest_identity(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_inspect(Path(raw_directory))
            summary = pushed_reference.validate_inspect(path, self.expected_reference)

        self.assertEqual(self.expected_reference, summary["exactReference"])
        self.assertEqual(self.local_image_id, summary["localImageId"])
        self.assertTrue(summary["repoDigestVerified"])
        self.assertEqual(1, summary["rootFsLayerCount"])

    def test_rejects_different_registry_digest(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_inspect(Path(raw_directory))
            different = f'{self.repository}@sha256:{"d" * 64}'
            with self.assertRaisesRegex(ValueError, "exact pushed registry digest"):
                pushed_reference.validate_inspect(path, different)

    def test_rejects_duplicate_repo_digest_evidence(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_inspect(
                Path(raw_directory),
                RepoDigests=[self.expected_reference, self.expected_reference],
            )
            with self.assertRaisesRegex(ValueError, "duplicate registry digest"):
                pushed_reference.validate_inspect(path, self.expected_reference)

    def test_rejects_non_linux_amd64_subject(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            path = self.write_inspect(Path(raw_directory), Architecture="arm64")
            with self.assertRaisesRegex(ValueError, "architecture"):
                pushed_reference.validate_inspect(path, self.expected_reference)


if __name__ == "__main__":
    unittest.main()
