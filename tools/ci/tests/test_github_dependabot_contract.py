from __future__ import annotations

import os
import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_github_dependabot_contract as contract


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]


class GitHubDependabotContractTests(unittest.TestCase):
    def validate_fixture(self, content: str = contract.EXPECTED_CONFIG) -> contract.DependabotContractResult:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            config = root / ".github" / "dependabot.yml"
            config.parent.mkdir(parents=True)
            config.write_text(content, encoding="utf-8", newline="\n")
            return contract.validate(root)

    def assert_rejected(self, content: str, message: str) -> None:
        with self.assertRaisesRegex(contract.DependabotContractError, message):
            self.validate_fixture(content)

    def mutate(self, old: str, new: str) -> str:
        self.assertIn(old, contract.EXPECTED_CONFIG)
        return contract.EXPECTED_CONFIG.replace(old, new, 1)

    def test_repository_config_passes(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertEqual(("nuget", "github-actions", "docker"), result.ecosystems)
        self.assertEqual(len(contract.EXPECTED_CONFIG.encode("utf-8")), result.config_bytes)

    def test_canonical_fixture_passes(self) -> None:
        self.assertEqual(
            ("nuget", "github-actions", "docker"),
            self.validate_fixture().ecosystems,
        )

    def test_rejects_missing_config(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            (root / ".github").mkdir()
            with self.assertRaisesRegex(contract.DependabotContractError, "authority path is missing"):
                contract.validate(root)

    def test_rejects_version_drift(self) -> None:
        self.assert_rejected(self.mutate("version: 2", "version: 1"), "version must be integer 2")

    def test_rejects_duplicate_top_level_key(self) -> None:
        self.assert_rejected(
            self.mutate("updates:\n", "version: 2\nupdates:\n"),
            "duplicate YAML key 'version'",
        )

    def test_rejects_unknown_top_level_key(self) -> None:
        self.assert_rejected("registries: {}\n" + contract.EXPECTED_CONFIG, "unknown top-level key")

    def test_rejects_duplicate_ecosystem(self) -> None:
        self.assert_rejected(
            self.mutate("  - package-ecosystem: docker", "  - package-ecosystem: nuget"),
            "duplicate package ecosystem",
        )

    def test_rejects_unknown_ecosystem(self) -> None:
        self.assert_rejected(
            self.mutate("package-ecosystem: docker", "package-ecosystem: pip"),
            "unreviewed package ecosystem",
        )

    def test_rejects_missing_ecosystem(self) -> None:
        start = contract.EXPECTED_CONFIG.index("\n  - package-ecosystem: docker")
        self.assert_rejected(contract.EXPECTED_CONFIG[:start] + "\n", "package ecosystems must appear")

    def test_rejects_directory_drift(self) -> None:
        self.assert_rejected(self.mutate('directory: "/"', 'directory: "/src"'), "nuget: directory")

    def test_requires_disabled_rebase_strategy_for_every_ecosystem(self) -> None:
        self.assertEqual(3, contract.EXPECTED_CONFIG.count("    rebase-strategy: disabled\n"))
        result = self.validate_fixture()
        self.assertEqual(("nuget", "github-actions", "docker"), result.ecosystems)

    def test_rejects_missing_rebase_strategy(self) -> None:
        self.assert_rejected(
            self.mutate("    rebase-strategy: disabled\n", ""),
            "nuget: directory, disabled rebase strategy",
        )

    def test_rejects_automatic_rebase_strategy(self) -> None:
        self.assert_rejected(
            self.mutate("rebase-strategy: disabled", "rebase-strategy: auto"),
            "nuget: directory, disabled rebase strategy",
        )

    def test_rejects_duplicate_rebase_strategy(self) -> None:
        self.assert_rejected(
            self.mutate(
                "    rebase-strategy: disabled\n",
                "    rebase-strategy: disabled\n    rebase-strategy: disabled\n",
            ),
            "duplicate YAML key 'rebase-strategy'",
        )

    def test_requires_seven_day_cooldown_for_every_ecosystem(self) -> None:
        self.assertEqual(3, contract.EXPECTED_CONFIG.count("    cooldown:\n      default-days: 7\n"))
        result = self.validate_fixture()
        self.assertEqual(("nuget", "github-actions", "docker"), result.ecosystems)

    def test_rejects_missing_cooldown(self) -> None:
        self.assert_rejected(
            self.mutate("    cooldown:\n      default-days: 7\n", ""),
            "nuget: directory, disabled rebase strategy, seven-day cooldown",
        )

    def test_rejects_zero_day_cooldown(self) -> None:
        self.assert_rejected(
            self.mutate("default-days: 7", "default-days: 0"),
            "nuget: directory, disabled rebase strategy, seven-day cooldown",
        )

    def test_rejects_platform_default_cooldown_drift(self) -> None:
        self.assert_rejected(
            self.mutate("default-days: 7", "default-days: 3"),
            "nuget: directory, disabled rebase strategy, seven-day cooldown",
        )

    def test_rejects_scalar_cooldown(self) -> None:
        self.assert_rejected(
            self.mutate("    cooldown:\n      default-days: 7\n", "    cooldown: 7\n"),
            "cooldown must be a canonical nested mapping",
        )

    def test_rejects_duplicate_cooldown_mapping(self) -> None:
        self.assert_rejected(
            self.mutate(
                "    cooldown:\n      default-days: 7\n",
                "    cooldown:\n      default-days: 7\n    cooldown:\n      default-days: 7\n",
            ),
            "duplicate YAML key 'cooldown'",
        )

    def test_rejects_duplicate_cooldown_default_days(self) -> None:
        self.assert_rejected(
            self.mutate("      default-days: 7\n", "      default-days: 7\n      default-days: 7\n"),
            "duplicate YAML key 'default-days'",
        )

    def test_rejects_unreviewed_cooldown_key(self) -> None:
        self.assert_rejected(
            self.mutate("      default-days: 7\n", "      default-days: 7\n      semver-patch-days: 1\n"),
            "unknown cooldown key 'semver-patch-days'",
        )

    def test_rejects_schedule_interval_drift(self) -> None:
        self.assert_rejected(self.mutate("interval: weekly", "interval: daily"), "nuget: directory")

    def test_rejects_schedule_day_drift(self) -> None:
        self.assert_rejected(self.mutate("day: monday", "day: friday"), "nuget: directory")

    def test_rejects_schedule_time_drift(self) -> None:
        self.assert_rejected(self.mutate('time: "02:00"', 'time: "12:00"'), "nuget: directory")

    def test_rejects_schedule_timezone_drift(self) -> None:
        self.assert_rejected(
            self.mutate("timezone: Asia/Shanghai", "timezone: UTC"),
            "nuget: directory",
        )

    def test_rejects_pull_request_limit_drift(self) -> None:
        self.assert_rejected(
            self.mutate("open-pull-requests-limit: 10", "open-pull-requests-limit: 20"),
            "nuget: directory",
        )

    def test_requires_security_review_label_for_every_ecosystem(self) -> None:
        self.assertEqual(3, contract.EXPECTED_CONFIG.count('"security-review"'))
        self.assertIn('labels: ["dependencies", "security-review"]', contract.EXPECTED_CONFIG)
        self.assertIn('labels: ["dependencies", "ci", "security-review"]', contract.EXPECTED_CONFIG)
        self.assertIn('labels: ["dependencies", "container", "security-review"]', contract.EXPECTED_CONFIG)
        result = self.validate_fixture()
        self.assertEqual(("nuget", "github-actions", "docker"), result.ecosystems)

    def test_rejects_missing_security_review_label_from_nuget(self) -> None:
        self.assert_rejected(
            self.mutate(
                'labels: ["dependencies", "security-review"]',
                'labels: ["dependencies"]',
            ),
            "mandatory security-review label parity",
        )

    def test_rejects_missing_security_review_label_from_github_actions(self) -> None:
        self.assert_rejected(
            self.mutate(
                'labels: ["dependencies", "ci", "security-review"]',
                'labels: ["dependencies", "ci"]',
            ),
            "mandatory security-review label parity",
        )

    def test_rejects_missing_security_review_label_from_docker(self) -> None:
        self.assert_rejected(
            self.mutate(
                'labels: ["dependencies", "container", "security-review"]',
                'labels: ["dependencies", "container"]',
            ),
            "mandatory security-review label parity",
        )

    def test_rejects_duplicate_security_review_label(self) -> None:
        self.assert_rejected(
            self.mutate(
                'labels: ["dependencies", "security-review"]',
                'labels: ["dependencies", "security-review", "security-review"]',
            ),
            "mandatory security-review label parity",
        )

    def test_rejects_security_review_label_order_drift(self) -> None:
        self.assert_rejected(
            self.mutate(
                'labels: ["dependencies", "ci", "security-review"]',
                'labels: ["security-review", "dependencies", "ci"]',
            ),
            "mandatory security-review label parity",
        )

    def test_rejects_security_review_label_case_drift(self) -> None:
        self.assert_rejected(
            self.mutate('"security-review"', '"Security-Review"'),
            "mandatory security-review label parity",
        )

    def test_rejects_duplicate_update_key(self) -> None:
        self.assert_rejected(
            self.mutate('    directory: "/"\n', '    directory: "/"\n    directory: "/"\n'),
            "duplicate YAML key 'directory'",
        )

    def test_rejects_unknown_update_key(self) -> None:
        self.assert_rejected(
            self.mutate('    directory: "/"\n', '    directory: "/"\n    assignees: ["bot"]\n'),
            "unknown update key",
        )

    def test_rejects_duplicate_schedule_key(self) -> None:
        self.assert_rejected(
            self.mutate("      interval: weekly\n", "      interval: weekly\n      interval: weekly\n"),
            "duplicate YAML key 'interval'",
        )

    def test_rejects_unknown_schedule_key(self) -> None:
        self.assert_rejected(
            self.mutate("      interval: weekly\n", "      interval: weekly\n      cronjob: daily\n"),
            "unknown schedule key",
        )

    def test_rejects_forbidden_unreviewed_options(self) -> None:
        for option, value in (
            ("registries", "[private]"),
            ("ignore", "[]"),
            ("allow", "[]"),
            ("groups", "{}"),
            ("target-branch", "develop"),
            ("insecure-external-code-execution", "allow"),
            ("vendor", "true"),
        ):
            with self.subTest(option=option):
                self.assert_rejected(
                    self.mutate('    directory: "/"\n', f'    directory: "/"\n    {option}: {value}\n'),
                    "unreviewed Dependabot option",
                )

    def test_rejects_expression_value(self) -> None:
        self.assert_rejected(
            self.mutate("open-pull-requests-limit: 10", "open-pull-requests-limit: ${{ vars.LIMIT }}"),
            "expressions, aliases, anchors",
        )

    def test_rejects_yaml_anchor_value(self) -> None:
        self.assert_rejected(
            self.mutate("open-pull-requests-limit: 10", "open-pull-requests-limit: &limit 10"),
            "expressions, aliases, anchors",
        )

    def test_rejects_noncanonical_key_order(self) -> None:
        old = (
            '    directory: "/"\n'
            '    rebase-strategy: disabled\n'
            '    cooldown:\n'
            '      default-days: 7\n'
            '    schedule:\n'
            '      interval: weekly\n'
            '      day: monday\n'
            '      time: "02:00"\n'
            '      timezone: Asia/Shanghai\n'
        )
        new = (
            '    schedule:\n'
            '      interval: weekly\n'
            '      day: monday\n'
            '      time: "02:00"\n'
            '      timezone: Asia/Shanghai\n'
            '    directory: "/"\n'
            '    rebase-strategy: disabled\n'
            '    cooldown:\n'
            '      default-days: 7\n'
        )
        self.assert_rejected(self.mutate(old, new), "exactly match the reviewed canonical policy")

    def test_rejects_comments_even_when_values_are_unchanged(self) -> None:
        self.assert_rejected(
            self.mutate("version: 2\n", "version: 2 # reviewed\n"),
            "version must be integer 2",
        )

    def test_rejects_noncanonical_text_bytes(self) -> None:
        payloads = (
            (contract.EXPECTED_CONFIG.replace("\n", "\r\n").encode("utf-8"), "CR bytes"),
            (b"\xef\xbb\xbf" + contract.EXPECTED_CONFIG.encode("utf-8"), "UTF-8 BOM"),
            (contract.EXPECTED_CONFIG.rstrip("\n").encode("utf-8"), "final LF"),
            (contract.EXPECTED_CONFIG.replace("version: 2", "version:\t2").encode("utf-8"), "tabs"),
            (contract.EXPECTED_CONFIG.replace("version: 2", "version: 2 ").encode("utf-8"), "trailing spaces"),
            (contract.EXPECTED_CONFIG.encode("utf-8") + b"\x00", "NUL bytes"),
            (b"version: 2\nupdates:\n  - package-ecosystem: \xff\n", "strict UTF-8"),
        )
        for payload, message in payloads:
            with self.subTest(message=message):
                with tempfile.TemporaryDirectory() as raw_directory:
                    root = Path(raw_directory)
                    config = root / ".github" / "dependabot.yml"
                    config.parent.mkdir(parents=True)
                    config.write_bytes(payload)
                    with self.assertRaisesRegex(contract.DependabotContractError, message):
                        contract.validate(root)

    def test_rejects_oversized_config(self) -> None:
        content = contract.EXPECTED_CONFIG + ("# padding\n" * 8192)
        self.assertGreater(len(content.encode("utf-8")), contract.MAX_CONFIG_BYTES)
        self.assert_rejected(content, "config size")

    def test_rejects_symlinked_config(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            github = root / ".github"
            github.mkdir()
            target = root / "dependabot-target.yml"
            target.write_text(contract.EXPECTED_CONFIG, encoding="utf-8", newline="\n")
            link = github / "dependabot.yml"
            try:
                os.symlink(target, link)
            except (NotImplementedError, OSError) as error:
                self.skipTest(f"Symbolic links are unavailable: {error}")
            with self.assertRaisesRegex(contract.DependabotContractError, "symbolic links"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()