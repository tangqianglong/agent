from __future__ import annotations

import importlib.util
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
MODULE_PATH = REPOSITORY_ROOT / "tools" / "ci" / "validate_dotnet_sdk_identity.py"
SPEC = importlib.util.spec_from_file_location("validate_dotnet_sdk_identity", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
validator = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(validator)


class DotnetSdkIdentityTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name)
        for relative in (
            Path("global.json"),
            Path("Dockerfile"),
            Path("Dockerfile.sandbox"),
            Path("Dockerfile.csi-probe"),
            Path("Dockerfile.azure-key-vault-release-verifier"),
        ):
            target = self.root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(REPOSITORY_ROOT / relative, target)
        workflow_root = self.root / ".github" / "workflows"
        workflow_root.mkdir(parents=True)
        for relative in validator.EXPECTED_SETUP_COUNTS:
            shutil.copy2(REPOSITORY_ROOT / relative, self.root / relative)

    def tearDown(self) -> None:
        self.temporary.cleanup()

    def replace(self, relative: Path | str, old: str, new: str, count: int = 1) -> None:
        path = self.root / relative
        text = path.read_text(encoding="utf-8")
        self.assertIn(old, text)
        path.write_text(text.replace(old, new, count), encoding="utf-8", newline="\n")

    def assert_rejected(self) -> None:
        with self.assertRaises(ValueError):
            validator.validate(self.root)

    def test_repository_contract_passes(self) -> None:
        result = validator.validate(self.root)
        self.assertEqual("10.0.400", result["sdkVersion"])
        self.assertEqual(4, result["dockerfiles"])
        self.assertEqual(4, result["dockerfileFrontends"])
        self.assertEqual(8, result["baseImages"])
        self.assertEqual(8, result["offlineBuildRuns"])
        self.assertEqual(6, result["setupDotnetSteps"])

    def sandbox_removal_block(self) -> str:
        text = (self.root / "Dockerfile.sandbox").read_text(encoding="utf-8")
        blocks = text.split("\n\n")
        matches = [block for block in blocks if "-xdev -depth -delete" in block]
        self.assertEqual(1, len(matches), "one real final-stage tool removal block is required")
        return matches[0]

    def test_rejects_missing_sandbox_powershell_removal(self) -> None:
        self.replace("Dockerfile.sandbox", self.sandbox_removal_block(), "")
        self.assert_rejected()

    def test_rejects_online_sandbox_powershell_removal(self) -> None:
        block = self.sandbox_removal_block()
        self.replace("Dockerfile.sandbox", block, block.replace("RUN --network=none ", "RUN "))
        self.assert_rejected()

    def test_rejects_sandbox_powershell_removal_bypass(self) -> None:
        block = self.sandbox_removal_block()
        for suffix in (" || true", " ; true", " # skipped"):
            with self.subTest(suffix=suffix):
                self.replace("Dockerfile.sandbox", block, block + suffix)
                self.assert_rejected()
                self.replace("Dockerfile.sandbox", block + suffix, block)

    def test_rejects_sandbox_powershell_removal_guard_drift(self) -> None:
        block = self.sandbox_removal_block()
        mutations = (
            ('test ! -L /usr/share/powershell', 'true'),
            ('7.6.4', '7.6.3'),
            ('readlink /usr/bin/pwsh', 'echo /usr/share/powershell/pwsh'),
            ('find /usr/share/powershell -xdev -depth -delete', 'find /usr/share -xdev -depth -delete'),
            ('-xdev -depth -delete', '-depth -delete'),
            ('-xdev -depth -delete', '-xdev -delete'),
            ('find /usr/share/powershell', 'find -L /usr/share/powershell'),
            ('test ! -d /usr/share/powershell', 'true'),
            ('unlink /usr/bin/pwsh', 'true'),
            ('test ! -L /usr/bin/pwsh', 'true'),
            ('10.0.400', '10.0.401'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertIn(before, block)
                changed = block.replace(before, after)
                self.replace("Dockerfile.sandbox", block, changed)
                self.assert_rejected()
                self.replace("Dockerfile.sandbox", changed, block)

    def test_rejects_sandbox_powershell_removal_in_build_stage(self) -> None:
        block = self.sandbox_removal_block()
        self.replace("Dockerfile.sandbox", block, "")
        stage = f"FROM {validator.EXPECTED_SDK_IMAGE} AS sandbox"
        self.replace("Dockerfile.sandbox", stage, block + "\n\n" + stage)
        self.assert_rejected()

    def test_rejects_duplicate_sandbox_powershell_removal(self) -> None:
        block = self.sandbox_removal_block()
        self.replace("Dockerfile.sandbox", block, block + "\n\n" + block)
        self.assert_rejected()

    def test_rejects_mutation_after_sandbox_powershell_removal(self) -> None:
        block = self.sandbox_removal_block()
        for instruction in ("RUN true", "COPY tools/ /usr/share/powershell/", "ADD tools/ /opt/tools/"):
            with self.subTest(instruction=instruction):
                changed = block + "\n\n" + instruction
                self.replace("Dockerfile.sandbox", block, changed)
                self.assert_rejected()
                self.replace("Dockerfile.sandbox", changed, block)

    def test_rejects_sandbox_powershell_removal_shell_override(self) -> None:
        block = self.sandbox_removal_block()
        self.replace("Dockerfile.sandbox", block, 'SHELL ["/bin/sh", "-c", "true"]\n\n' + block)
        self.assert_rejected()

    def test_rejects_sandbox_powershell_removal_user_drift(self) -> None:
        self.replace("Dockerfile.sandbox", "USER 0", "USER 1654:1654")
        self.assert_rejected()

    def test_windows_child_environment_preserves_valid_process_architecture(self) -> None:
        environment, source, architecture = validator._prepare_windows_dotnet_environment(
            {"Path": r"C:\Program Files\dotnet", "processor_architecture": "amd64"},
            "ARM64",
        )

        self.assertEqual("process", source)
        self.assertEqual("AMD64", architecture)
        self.assertEqual("AMD64", environment["PROCESSOR_ARCHITECTURE"])
        self.assertNotIn("processor_architecture", environment)
        self.assertEqual(r"C:\Program Files\dotnet", environment["Path"])

    @unittest.skipUnless(os.name == "nt", "Windows-only dotnet host probe")
    def test_windows_probe_does_not_read_machine_value_when_process_value_is_valid(self) -> None:
        completed = [
            subprocess.CompletedProcess([str(MODULE_PATH), "--version"], 0, "10.0.400\n", ""),
            subprocess.CompletedProcess([str(MODULE_PATH), "--info"], 0, ".NET SDK information\n", ""),
        ]
        with (
            mock.patch.object(
                validator,
                "_read_windows_machine_processor_architecture",
                side_effect=AssertionError("machine scope must not be read"),
            ),
            mock.patch.object(validator, "_run_dotnet_probe", side_effect=completed),
        ):
            result = validator.probe_windows_host_dotnet(
                REPOSITORY_ROOT,
                environment={"PATH": os.environ.get("PATH", ""), "PROCESSOR_ARCHITECTURE": "AMD64"},
                dotnet_executable=MODULE_PATH,
            )

        self.assertEqual("10.0.400", result["sdkVersion"])
        self.assertEqual("AMD64", result["processorArchitecture"])
        self.assertEqual("process", result["processorArchitectureSource"])

    def test_windows_child_environment_recovers_missing_process_architecture(self) -> None:
        environment, source, architecture = validator._prepare_windows_dotnet_environment(
            {"PATH": r"C:\Program Files\dotnet"},
            "AMD64",
        )

        self.assertEqual("machine", source)
        self.assertEqual("AMD64", architecture)
        self.assertEqual("AMD64", environment["PROCESSOR_ARCHITECTURE"])

    def test_windows_child_environment_rejects_missing_machine_architecture(self) -> None:
        with self.assertRaisesRegex(ValueError, "machine PROCESSOR_ARCHITECTURE is unavailable"):
            validator._prepare_windows_dotnet_environment({"PATH": "safe"}, None)

    def test_windows_child_environment_rejects_unsupported_architecture(self) -> None:
        with self.assertRaisesRegex(ValueError, "unsupported"):
            validator._prepare_windows_dotnet_environment(
                {"PROCESSOR_ARCHITECTURE": "private-value"},
                "AMD64",
            )

    def test_windows_child_environment_rejects_conflicting_aliases(self) -> None:
        with self.assertRaisesRegex(ValueError, "aliases conflict"):
            validator._prepare_windows_dotnet_environment(
                {"PROCESSOR_ARCHITECTURE": "AMD64", "processor_architecture": "ARM64"},
                "AMD64",
            )

    @unittest.skipUnless(os.name == "nt", "Windows-only dotnet host probe")
    def test_current_windows_host_dotnet_probe_passes(self) -> None:
        result = validator.probe_windows_host_dotnet(REPOSITORY_ROOT)

        self.assertEqual("10.0.400", result["sdkVersion"])
        self.assertIn(result["processorArchitecture"], validator.WINDOWS_PROCESSOR_ARCHITECTURES)
        self.assertIn(result["processorArchitectureSource"], {"process", "machine"})

    def test_rejects_previous_sdk_servicing_version(self) -> None:
        self.assertNotEqual("10.0.302", validator.EXPECTED_SDK_VERSION)
        self.replace("global.json", validator.EXPECTED_SDK_VERSION, "10.0.302")
        self.assert_rejected()

    def test_rejects_previous_sdk_image_across_build_paths(self) -> None:
        previous = (
            "mcr.microsoft.com/dotnet/sdk:10.0.302-noble@"
            "sha256:72dd743782f2ae7e5476fd64f6a460045e3998dc862218b80e6944cba79a01b0"
        )
        self.assertNotEqual(previous, validator.EXPECTED_SDK_IMAGE)
        for relative in ("Dockerfile", "Dockerfile.sandbox", "Dockerfile.csi-probe"):
            with self.subTest(dockerfile=relative):
                self.replace(relative, validator.EXPECTED_SDK_IMAGE, previous)
                self.assert_rejected()
                self.replace(relative, previous, validator.EXPECTED_SDK_IMAGE)

    def test_rejects_previous_sdk_digest_under_current_tag(self) -> None:
        previous_digest = "72dd743782f2ae7e5476fd64f6a460045e3998dc862218b80e6944cba79a01b0"
        current_digest = validator.EXPECTED_SDK_IMAGE.split("sha256:")[1]
        self.assertNotEqual(previous_digest, current_digest)
        for relative in ("Dockerfile", "Dockerfile.sandbox", "Dockerfile.csi-probe"):
            with self.subTest(dockerfile=relative):
                self.replace(relative, current_digest, previous_digest)
                self.assert_rejected()
                self.replace(relative, previous_digest, current_digest)

    def test_rejects_previous_runtime_image_across_runtime_paths(self) -> None:
        previous = (
            "mcr.microsoft.com/dotnet/aspnet:10.0.10-noble@"
            "sha256:f1126d438ccc359f51cc6d4701a8deae513856cf10f5fe645d29ea6403dcac6b"
        )
        self.assertNotEqual(previous, validator.EXPECTED_ASPNET_IMAGE)
        for relative in ("Dockerfile", "Dockerfile.csi-probe"):
            with self.subTest(dockerfile=relative):
                self.replace(relative, validator.EXPECTED_ASPNET_IMAGE, previous)
                self.assert_rejected()
                self.replace(relative, previous, validator.EXPECTED_ASPNET_IMAGE)

    def test_rejects_previous_runtime_digest_under_current_tag(self) -> None:
        previous_digest = "f1126d438ccc359f51cc6d4701a8deae513856cf10f5fe645d29ea6403dcac6b"
        current_digest = validator.EXPECTED_ASPNET_IMAGE.split("sha256:")[1]
        self.assertNotEqual(previous_digest, current_digest)
        for relative in ("Dockerfile", "Dockerfile.csi-probe"):
            with self.subTest(dockerfile=relative):
                self.replace(relative, current_digest, previous_digest)
                self.assert_rejected()
                self.replace(relative, previous_digest, current_digest)

    def test_rejects_dockerfile_frontend_patch_tag_drift(self) -> None:
        self.replace(
            "Dockerfile",
            validator.EXPECTED_DOCKERFILE_FRONTEND,
            "docker/dockerfile:1.7.2@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e",
        )
        self.assert_rejected()

    def test_rejects_dockerfile_frontend_moving_minor_tag(self) -> None:
        self.replace(
            "Dockerfile.sandbox",
            "docker/dockerfile:1.7.1@",
            "docker/dockerfile:1.7@",
        )
        self.assert_rejected()

    def test_rejects_dockerfile_frontend_digest_drift(self) -> None:
        self.replace("Dockerfile.csi-probe", "a57df69d0ea8", "b57df69d0ea8")
        self.assert_rejected()

    def test_rejects_dockerfile_frontend_without_digest(self) -> None:
        self.replace(
            "Dockerfile.azure-key-vault-release-verifier",
            validator.EXPECTED_DOCKERFILE_FRONTEND,
            "docker/dockerfile:1.7.1",
        )
        self.assert_rejected()

    def test_rejects_dockerfile_frontend_directive_not_first(self) -> None:
        self.replace(
            "Dockerfile",
            validator.EXPECTED_DOCKERFILE_SYNTAX,
            f"# unreviewed leading comment\n{validator.EXPECTED_DOCKERFILE_SYNTAX}",
        )
        self.assert_rejected()

    def test_rejects_duplicate_dockerfile_frontend_directive(self) -> None:
        self.replace(
            "Dockerfile.sandbox",
            validator.EXPECTED_DOCKERFILE_SYNTAX,
            f"{validator.EXPECTED_DOCKERFILE_SYNTAX}\n{validator.EXPECTED_DOCKERFILE_SYNTAX}",
        )
        self.assert_rejected()

    def test_rejects_dockerfile_buildkit_syntax_argument(self) -> None:
        self.replace(
            "Dockerfile.csi-probe",
            validator.EXPECTED_DOCKERFILE_SYNTAX,
            f"{validator.EXPECTED_DOCKERFILE_SYNTAX}\nARG BUILDKIT_SYNTAX=attacker.invalid/frontend:latest",
        )
        self.assert_rejected()

    def test_rejects_workflow_buildkit_syntax_override(self) -> None:
        relative = Path(".github/workflows/release-image.yml")
        self.replace(
            relative,
            "          build-args: |",
            "          build-args: |\n            BUILDKIT_SYNTAX=attacker.invalid/frontend:latest",
        )
        self.assert_rejected()

    def test_rejects_missing_application_publish_network_isolation(self) -> None:
        self.replace(
            "Dockerfile",
            "RUN --network=none dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj",
            "RUN dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj",
        )
        self.assert_rejected()

    def test_rejects_default_network_for_sandbox_publish(self) -> None:
        self.replace(
            "Dockerfile.sandbox",
            "RUN --network=none dotnet publish",
            "RUN --network=default dotnet publish",
        )
        self.assert_rejected()

    def test_rejects_host_network_for_csi_publish(self) -> None:
        self.replace(
            "Dockerfile.csi-probe",
            "RUN --network=none dotnet publish",
            "RUN --network=host dotnet publish",
        )
        self.assert_rejected()

    def test_rejects_duplicate_network_mode_on_local_verifier_run(self) -> None:
        self.replace(
            "Dockerfile.azure-key-vault-release-verifier",
            "RUN --network=none python3 -I -B",
            "RUN --network=none --network=host python3 -I -B",
        )
        self.assert_rejected()

    def test_rejects_moving_network_none_from_publish_to_restore(self) -> None:
        self.replace(
            "Dockerfile",
            "RUN --network=none dotnet publish",
            "RUN dotnet publish",
        )
        self.replace("Dockerfile", "RUN test ! -e /tmp/coding-agent-nuget", "RUN --network=none test ! -e /tmp/coding-agent-nuget")
        self.assert_rejected()

    def test_rejects_restore_and_publish_in_same_run_boundary(self) -> None:
        restore = (
            "&& dotnet restore tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj "
            "--nologo --configfile NuGet.Config --locked-mode --no-http-cache"
        )
        self.replace(
            "Dockerfile.csi-probe",
            restore,
            restore
            + " "
            + "\\"
            + "\n    && dotnet publish tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj --no-restore",
        )
        self.assert_rejected()

    def test_rejects_offline_publish_without_no_restore(self) -> None:
        self.replace("Dockerfile.sandbox", "    --no-restore " + "\\" + "\n", "", count=1)
        self.assert_rejected()

    def test_rejects_application_finalization_without_network_isolation(self) -> None:
        self.replace(
            "Dockerfile",
            "RUN --network=none chmod 0555 /usr/local/libexec/materialize-operator-tls",
            "RUN chmod 0555 /usr/local/libexec/materialize-operator-tls",
        )
        self.assert_rejected()

    def test_rejects_sandbox_finalization_with_default_network(self) -> None:
        self.replace(
            "Dockerfile.sandbox",
            "RUN --network=none install -d -m 0755 -o 1654 -g 1654 /workspace /home/app",
            "RUN --network=default install -d -m 0755 -o 1654 -g 1654 /workspace /home/app",
        )
        self.assert_rejected()

    def test_rejects_csi_finalization_with_duplicate_network_mode(self) -> None:
        self.replace(
            "Dockerfile.csi-probe",
            "RUN --network=none find /app -type d -exec chmod 0555 {} +",
            "RUN --network=none --network=none find /app -type d -exec chmod 0555 {} +",
        )
        self.assert_rejected()

    def test_rejects_latest_feature_roll_forward(self) -> None:
        self.replace("global.json", '"rollForward": "disable"', '"rollForward": "latestFeature"')
        self.assert_rejected()

    def test_rejects_latest_patch_roll_forward(self) -> None:
        self.replace("global.json", '"rollForward": "disable"', '"rollForward": "latestPatch"')
        self.assert_rejected()

    def test_rejects_prerelease_sdk_selection(self) -> None:
        self.replace("global.json", '"allowPrerelease": false', '"allowPrerelease": true')
        self.assert_rejected()

    def test_rejects_missing_allow_prerelease(self) -> None:
        self.replace("global.json", ',\n    "allowPrerelease": false', '')
        self.assert_rejected()

    def test_rejects_duplicate_global_json_member(self) -> None:
        self.replace("global.json", '"version": "10.0.400",', '"version": "10.0.400",\n    "version": "10.0.400",')
        self.assert_rejected()

    def test_rejects_extra_global_json_member(self) -> None:
        self.replace("global.json", '"sdk": {', '"unexpected": false,\n  "sdk": {')
        self.assert_rejected()

    def test_rejects_reviewed_sdk_version_drift(self) -> None:
        self.replace("global.json", "10.0.400", "10.0.500")
        self.assert_rejected()

    def test_rejects_docker_sdk_tag_drift(self) -> None:
        self.replace("Dockerfile.sandbox", "dotnet/sdk:10.0.400-noble", "dotnet/sdk:10.0.500-noble")
        self.assert_rejected()

    def test_rejects_docker_sdk_digest_drift(self) -> None:
        self.replace("Dockerfile.csi-probe", "e1ffd2a92ae8", "f1ffd2a92ae8")
        self.assert_rejected()

    def test_rejects_reintroduced_docker_sdk_argument(self) -> None:
        first_from = f"FROM {validator.EXPECTED_SDK_IMAGE} AS build"
        self.replace(
            "Dockerfile",
            first_from,
            f"ARG DOTNET_SDK_IMAGE={validator.EXPECTED_SDK_IMAGE}\n{first_from}",
        )
        self.assert_rejected()

    def test_rejects_variable_from_source(self) -> None:
        self.replace(
            "Dockerfile.sandbox",
            f"FROM {validator.EXPECTED_SDK_IMAGE} AS build",
            "ARG DOTNET_SDK_IMAGE\nFROM ${DOTNET_SDK_IMAGE} AS build",
        )
        self.assert_rejected()

    def test_rejects_runtime_tag_drift(self) -> None:
        self.replace(
            "Dockerfile",
            "dotnet/aspnet:10.0.11-noble",
            "dotnet/aspnet:10.0.12-noble",
        )
        self.assert_rejected()

    def test_rejects_docker_cli_digest_drift(self) -> None:
        self.replace("Dockerfile", "0135662b5100", "1135662b5100")
        self.assert_rejected()

    def test_rejects_python_base_tag_only(self) -> None:
        self.replace(
            "Dockerfile.azure-key-vault-release-verifier",
            validator.EXPECTED_PYTHON_IMAGE,
            "python:3.12.11-slim-bookworm",
        )
        self.assert_rejected()

    def test_rejects_base_image_stage_drift(self) -> None:
        self.replace("Dockerfile.csi-probe", " AS runtime", " AS final")
        self.assert_rejected()

    def test_rejects_extra_base_image_stage(self) -> None:
        self.replace(
            "Dockerfile.azure-key-vault-release-verifier",
            f"FROM {validator.EXPECTED_PYTHON_IMAGE} AS verifier",
            f"FROM {validator.EXPECTED_PYTHON_IMAGE} AS extra\nFROM {validator.EXPECTED_PYTHON_IMAGE} AS verifier",
        )
        self.assert_rejected()

    def test_rejects_workflow_base_image_build_arg_override(self) -> None:
        relative = Path(".github/workflows/release-image.yml")
        self.replace(
            relative,
            "          build-args: |",
            "          build-args: |\n            DOTNET_ASPNET_IMAGE=attacker.invalid/runtime:latest",
        )
        self.assert_rejected()

    def test_rejects_setup_dotnet_version_override(self) -> None:
        self.replace(
            Path(".github/workflows/production-ci.yml"),
            "          global-json-file: global.json",
            "          global-json-file: global.json\n          dotnet-version: 10.0.x",
        )
        self.assert_rejected()

    def test_rejects_setup_dotnet_global_json_path_drift(self) -> None:
        self.replace(
            Path(".github/workflows/release-image.yml"),
            "global-json-file: global.json",
            "global-json-file: deploy/global.json",
        )
        self.assert_rejected()

    def test_rejects_mutable_setup_dotnet_reference(self) -> None:
        self.replace(
            Path(".github/workflows/publish-evaluation-fixture-registry.yml"),
            validator.EXPECTED_SETUP_DOTNET,
            "actions/setup-dotnet@v6",
        )
        self.assert_rejected()

    def test_rejects_missing_pre_install_validator(self) -> None:
        relative = Path(".github/workflows/release-image.yml")
        step = (
            "      - name: Validate deterministic .NET SDK identity\n"
            "        run: python3 tools/ci/validate_dotnet_sdk_identity.py .\n\n"
        )
        self.replace(relative, step, "")
        self.assert_rejected()

    def test_rejects_sdk_roll_forward_environment_override(self) -> None:
        self.replace(
            Path(".github/workflows/production-ci.yml"),
            '  DOTNET_NOLOGO: "1"',
            '  DOTNET_ROLL_FORWARD: LatestMajor\n  DOTNET_NOLOGO: "1"',
        )
        self.assert_rejected()

    def test_rejects_removed_setup_dotnet_step(self) -> None:
        relative = Path(".github/workflows/production-ci.yml")
        text = (self.root / relative).read_text(encoding="utf-8")
        blocks = validator._step_blocks(text)
        setup = next(block for block in blocks if "actions/setup-dotnet@" in block)
        (self.root / relative).write_text(text.replace(setup, "", 1), encoding="utf-8", newline="\n")
        self.assert_rejected()

    def test_rejects_duplicate_pre_install_validator(self) -> None:
        relative = Path(".github/workflows/production-ci.yml")
        step = (
            "      - name: Validate deterministic .NET SDK identity\n"
            "        run: python3 tools/ci/validate_dotnet_sdk_identity.py .\n\n"
        )
        self.replace(relative, step, step + step)
        self.assert_rejected()
    def test_rejects_unreviewed_workflow_setup_dotnet(self) -> None:
        extra = self.root / ".github" / "workflows" / "unreviewed.yml"
        extra.write_text(
            "name: unreviewed\n"
            "jobs:\n"
            "  build:\n"
            "    runs-on: ubuntu-24.04\n"
            "    steps:\n"
            "      - name: Validate deterministic .NET SDK identity\n"
            "        run: python3 tools/ci/validate_dotnet_sdk_identity.py .\n"
            "      - name: Install .NET SDK\n"
            f"        uses: {validator.EXPECTED_SETUP_DOTNET}\n"
            "        with:\n"
            "          global-json-file: global.json\n",
            encoding="utf-8",
            newline="\n",
        )
        self.assert_rejected()


if __name__ == "__main__":
    unittest.main()
