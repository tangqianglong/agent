from __future__ import annotations

import contextlib
import importlib
import io
import json
import stat
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch


def metadata(mode=stat.S_IFDIR, size=0, attributes=0):
    return SimpleNamespace(st_mode=mode, st_size=size, st_file_attributes=attributes)


class MemoryTree:
    """All filesystem observations are simulated; no fixtures or temp roots."""

    def __init__(self, root):
        self.root = root
        self.nodes = {p: metadata() for p in (root, *root.parents)}
        self.scanned = []
        self.error = None
        self.before_open = {}

    def add(self, relative, size=None, attributes=0, mode=None):
        path = self.root / relative
        for parent in path.parents:
            if parent == self.root:
                break
            self.nodes.setdefault(parent, metadata())
        self.nodes[path] = metadata(
            mode if mode is not None else stat.S_IFDIR if size is None else stat.S_IFREG,
            0 if size is None else size, attributes)
        return path

    def lstat(self, path):
        if path in self.before_open:
            return self.before_open[path]
        if path not in self.nodes:
            raise FileNotFoundError('private missing path')
        return self.nodes[path]

    @contextlib.contextmanager
    def scandir(self, path):
        self.scanned.append(path)
        if self.error:
            raise self.error
        entries = []
        for child, info in list(self.nodes.items()):
            if child != path and child.parent == path:
                def entry_stat(*, follow_symlinks, sample=info):
                    if follow_symlinks:
                        raise AssertionError('Must not follow links')
                    if isinstance(sample, Exception):
                        raise sample
                    return sample
                entries.append(SimpleNamespace(name=child.name, stat=entry_stat))
        yield iter(entries)


class LocalBuildBudgetTests(unittest.TestCase):
    def setUp(self):
        self.policy = importlib.import_module('tools.ci.check_local_build_budget')
        self.root = Path(__file__).absolute().parents[3] / 'artifacts' / 'current'
        self.tree = MemoryTree(self.root)
        for patcher in (
            patch.object(self.policy.Path, 'lstat', autospec=True, side_effect=self.tree.lstat),
            patch.object(self.policy.os, 'scandir', side_effect=self.tree.scandir),
            patch.object(self.policy.time, 'monotonic', return_value=100.0),
        ):
            patcher.start()
            self.addCleanup(patcher.stop)

    def inspect(self):
        return self.policy.inspect_budget(self.root)

    def test_fixed_budget_and_role_caps_preserve_approved_total(self):
        self.assertEqual(10_000_000_000, self.policy.TOTAL_BUDGET_BYTES)
        self.assertEqual(9_463_129_088, self.policy.STOP_AT_BYTES)
        self.assertEqual({'build': 9_328_911_360, 'tmp': 256 * 1_048_576,
                          'home': 64 * 1_048_576, 'nuget-http': 128 * 1_048_576,
                          'evidence': 192 * 1_048_576}, self.policy.ROLE_LIMITS)
        self.assertEqual({
            'build': 'build', 'tmp': 'tmp', 'runtime': 'tmp', 'home': 'home',
            'nuget-http': 'nuget-http', 'evidence': 'evidence',
            'test-results': 'evidence'}, self.policy.ROOT_DIRECTORY_ROLES)
        self.assertEqual(self.policy.TOTAL_BUDGET_BYTES, sum(self.policy.ROLE_LIMITS.values()))

    def test_expansion_retains_fixed_shutdown_reserve_and_scan_bounds(self):
        self.assertEqual(512 * self.policy.MIB,
                         self.policy.TOTAL_BUDGET_BYTES - self.policy.STOP_AT_BYTES)
        self.assertEqual(50_000, self.policy.MAX_ENTRIES)
        self.assertEqual(64, self.policy.MAX_DEPTH)
        self.assertEqual(5.0, self.policy.MAX_SCAN_SECONDS)

    def test_expansion_admits_previous_total_stop_line_but_counts_every_byte(self):
        for old_stop_mib in (1536, 2560):
            with self.subTest(old_stop_mib=old_stop_mib):
                size = old_stop_mib * self.policy.MIB
                self.tree.add('build/current.dll', size)
                report = self.inspect()
                self.assertEqual('continue', report['status'])
                self.assertTrue(report['measurementComplete'])
                self.assertEqual(size, report['observedBytes'])
                self.assertEqual(report['observedBytes'],
                                 report['roles']['build']['observedBytes'])
                self.assertEqual(0, report['requiredReclaimBytes'])

    def test_expanded_build_cap_stops_independently_of_total_threshold(self):
        cap = 9_328_911_360
        for size, status in ((cap - 1, 'continue'), (cap, 'stop'), (cap + 1, 'stop')):
            with self.subTest(size=size):
                self.tree.add('build/current.dll', size)
                report = self.inspect()
                self.assertEqual(status, report['status'])
                self.assertTrue(report['measurementComplete'])
                self.assertEqual(size, report['observedBytes'])
                if status == 'stop':
                    self.assertEqual('role-limit', report['reason'])
                    self.assertEqual(size - cap + 1, report['requiredReclaimBytes'])

    def test_expansion_does_not_raise_non_build_role_caps(self):
        for role, mib in (('tmp', 256), ('home', 64),
                          ('nuget-http', 128), ('evidence', 192)):
            with self.subTest(role=role):
                self.tree.nodes = {p: metadata() for p in (self.root, *self.root.parents)}
                self.tree.add(role + '/current', mib * self.policy.MIB)
                report = self.inspect()
                self.assertEqual('stop', report['status'])
                self.assertEqual('role-limit', report['reason'])
                self.assertEqual(1, report['requiredReclaimBytes'])

    def test_expanded_total_threshold_still_stops_with_each_role_below_cap(self):
        self.tree.add('build/current.dll', 9_295_356_928)
        self.tree.add('tmp/current', 160 * self.policy.MIB)
        report = self.inspect()
        self.assertEqual('stop', report['status'])
        self.assertEqual('total-stop-threshold', report['reason'])
        self.assertEqual(9_463_129_088, report['observedBytes'])
        self.assertEqual(1, report['requiredReclaimBytes'])
        self.assertTrue(all(role['requiredReclaimBytes'] == 0
                            for role in report['roles'].values()))

    def test_empty_existing_root_is_complete_zero_not_created(self):
        with patch.object(self.policy.os, 'mkdir', side_effect=AssertionError('No writes')):
            report = self.inspect()
        self.assertEqual('continue', report['status'])
        self.assertEqual(0, report['observedBytes'])
        self.assertTrue(report['measurementComplete'])

    def test_exact_total_stop_threshold_is_denied(self):
        self.tree.add('build/a.dll', self.policy.STOP_AT_BYTES)
        report = self.inspect()
        self.assertEqual('stop', report['status'])
        self.assertEqual('total-stop-threshold', report['reason'])
        self.assertTrue(report['measurementComplete'])
        self.assertEqual(self.policy.STOP_AT_BYTES, report['observedBytes'])
        build_reclaim = (self.policy.STOP_AT_BYTES
                         - self.policy.ROLE_LIMITS['build'] + 1)
        self.assertEqual(build_reclaim, report['requiredReclaimBytes'])
        self.assertEqual(build_reclaim,
                         report['roles']['build']['requiredReclaimBytes'])

    def test_stop_report_completes_bounded_measurement_instead_of_returning_partial(self):
        self.tree.add('build/a.dll', self.policy.STOP_AT_BYTES)
        self.tree.add('tmp/late.bin', 17)
        report = self.inspect()
        self.assertEqual('stop', report['status'])
        self.assertEqual('total-stop-threshold', report['reason'])
        self.assertTrue(report['measurementComplete'])
        self.assertEqual(self.policy.STOP_AT_BYTES + 17, report['observedBytes'])
        self.assertEqual(17, report['roles']['tmp']['observedBytes'])
        self.assertEqual(2, report['filesObserved'])

    def test_role_stop_report_also_completes_the_bounded_measurement(self):
        self.tree.add('evidence/log.bin', self.policy.ROLE_LIMITS['evidence'])
        self.tree.add('tmp/late.bin', 17)
        report = self.inspect()
        self.assertEqual('stop', report['status'])
        self.assertEqual('role-limit', report['reason'])
        self.assertTrue(report['measurementComplete'])
        self.assertEqual(self.policy.ROLE_LIMITS['evidence'] + 17, report['observedBytes'])
        self.assertEqual(17, report['roles']['tmp']['observedBytes'])
        self.assertEqual(2, report['filesObserved'])
        self.assertEqual(1, report['requiredReclaimBytes'])
        self.assertEqual(1, report['roles']['evidence']['requiredReclaimBytes'])
        self.assertEqual(0, report['roles']['tmp']['requiredReclaimBytes'])

    def test_multiple_role_breaches_report_the_disjoint_minimum_reclaim(self):
        self.tree.add('home/cache.bin', self.policy.ROLE_LIMITS['home'] + 3)
        self.tree.add('nuget-http/cache.bin', self.policy.ROLE_LIMITS['nuget-http'] + 5)
        report = self.inspect()
        self.assertEqual('role-limit', report['reason'])
        self.assertEqual(10, report['requiredReclaimBytes'])
        self.assertEqual(4, report['roles']['home']['requiredReclaimBytes'])
        self.assertEqual(6, report['roles']['nuget-http']['requiredReclaimBytes'])

    def test_one_byte_below_total_stop_threshold_can_continue(self):
        build_bytes = self.policy.ROLE_LIMITS['build'] - 1
        self.tree.add('build/a.dll', build_bytes)
        self.tree.add('tmp/scratch', self.policy.STOP_AT_BYTES - 1 - build_bytes)
        report = self.inspect()
        self.assertEqual('continue', report['status'])
        self.assertTrue(report['measurementComplete'])
        self.assertEqual(0, report['requiredReclaimBytes'])
        self.assertTrue(all(role['requiredReclaimBytes'] == 0
                            for role in report['roles'].values()))

    def test_total_combines_roles_not_only_build(self):
        build_bytes = self.policy.ROLE_LIMITS['build'] - 1
        self.tree.add('build/a.dll', build_bytes)
        self.tree.add('tmp/scratch', self.policy.STOP_AT_BYTES - build_bytes)
        report = self.inspect()
        self.assertEqual('total-stop-threshold', report['reason'])
        self.assertEqual(1, report['requiredReclaimBytes'])
        self.assertTrue(all(role['requiredReclaimBytes'] == 0
                            for role in report['roles'].values()))

    def test_every_role_limit_stops_at_exact_cap(self):
        for role, cap in self.policy.ROLE_LIMITS.items():
            with self.subTest(role=role):
                self.tree.nodes = {p: metadata() for p in (self.root, *self.root.parents)}
                self.tree.add(role + '/file', cap)
                report = self.inspect()
                self.assertEqual('stop', report['status'])
                self.assertEqual(cap, report['roles'][role]['observedBytes'])

    def test_runtime_and_test_results_are_charged_to_existing_roles(self):
        self.tree.add('tmp/scratch', 2)
        self.tree.add('runtime/jobs/state.json', 3)
        self.tree.add('evidence/build.log', 5)
        self.tree.add('test-results/current.trx', 7)
        report = self.inspect()
        self.assertEqual('continue', report['status'])
        self.assertEqual(5, report['roles']['tmp']['observedBytes'])
        self.assertEqual(12, report['roles']['evidence']['observedBytes'])
        self.assertEqual(17, report['observedBytes'])

    def test_test_results_share_the_evidence_cap(self):
        cap = self.policy.ROLE_LIMITS['evidence']
        self.tree.add('evidence/build.log', cap - 1)
        self.tree.add('test-results/current.trx', 1)
        report = self.inspect()
        self.assertEqual('stop', report['status'])
        self.assertEqual('role-limit', report['reason'])
        self.assertEqual(cap, report['roles']['evidence']['observedBytes'])
    def test_nested_files_count_once_and_directory_sizes_do_not_count(self):
        self.tree.add('build/bin/a.dll', 10)
        self.tree.add('build/obj/cache', 20)
        self.tree.nodes[self.root / 'build'].st_size = 9999
        report = self.inspect()
        self.assertEqual('continue', report['status'])
        self.assertEqual(30, report['observedBytes'])
        self.assertEqual(30, report['roles']['build']['observedBytes'])
        self.assertEqual(2, report['filesObserved'])

    def test_missing_root_is_unavailable_not_zero_usage(self):
        del self.tree.nodes[self.root]
        report = self.inspect()
        self.assertEqual('unavailable', report['status'])
        self.assertFalse(report['measurementComplete'])
        self.assertNotIn('requiredReclaimBytes', report)
        self.assertTrue(all('requiredReclaimBytes' not in role
                            for role in report['roles'].values()))
        self.assertEqual([], self.tree.scanned)

    def test_relative_root_is_rejected_without_observation(self):
        report = self.policy.inspect_budget(Path('artifacts/current'))
        self.assertEqual('unavailable', report['status'])
        self.assertEqual([], self.tree.scanned)

    def test_unknown_root_entry_is_not_silently_excluded(self):
        self.tree.add('unexpected/a.log', 1)
        report = self.inspect()
        self.assertEqual('unexpected-root-entry', report['reason'])
        self.assertEqual([self.root], self.tree.scanned)

    def test_safe_root_file_is_charged_to_evidence_role(self):
        self.tree.add('local-vm-verification.json', 17)
        report = self.inspect()
        self.assertEqual('continue', report['status'])
        self.assertTrue(report['measurementComplete'])
        self.assertEqual(17, report['observedBytes'])
        self.assertEqual(17, report['roles']['evidence']['observedBytes'])
        self.assertEqual(1, report['filesObserved'])

    def test_root_file_shares_the_evidence_cap(self):
        self.tree.add('evidence/build.log', self.policy.ROLE_LIMITS['evidence'] - 1)
        self.tree.add('local-vm-verification.json', 1)
        report = self.inspect()
        self.assertEqual('stop', report['status'])
        self.assertEqual('role-limit', report['reason'])
        self.assertEqual(self.policy.ROLE_LIMITS['evidence'],
                         report['roles']['evidence']['observedBytes'])

    def test_reparse_root_file_is_rejected(self):
        self.tree.add('local-vm-verification.json', 3,
                      stat.FILE_ATTRIBUTE_REPARSE_POINT)
        self.assertEqual('unavailable', self.inspect()['status'])

    def test_symlink_directory_is_rejected_before_traversal(self):
        self.tree.add('build', mode=stat.S_IFLNK)
        self.assertEqual('unavailable', self.inspect()['status'])
        self.assertEqual([self.root], self.tree.scanned)

    def test_windows_junction_is_rejected_before_traversal(self):
        self.tree.add('build', attributes=stat.FILE_ATTRIBUTE_REPARSE_POINT)
        self.assertEqual('unavailable', self.inspect()['status'])
        self.assertEqual([self.root], self.tree.scanned)

    def test_reparse_file_is_not_counted_as_safe_regular_file(self):
        self.tree.add('build/file', 3, stat.FILE_ATTRIBUTE_REPARSE_POINT)
        self.assertEqual('unavailable', self.inspect()['status'])

    def test_reparse_ancestor_rejects_before_enumeration(self):
        self.tree.nodes[self.root.parent].st_file_attributes = stat.FILE_ATTRIBUTE_REPARSE_POINT
        self.assertEqual('unavailable', self.inspect()['status'])
        self.assertEqual([], self.tree.scanned)

    def test_directory_rechecked_before_open_after_entry_stat(self):
        child = self.tree.add('build')
        self.tree.before_open[child] = metadata(attributes=stat.FILE_ATTRIBUTE_REPARSE_POINT)
        self.assertEqual('unavailable', self.inspect()['status'])
        self.assertEqual([self.root], self.tree.scanned)

    def test_missing_windows_file_attributes_fail_closed(self):
        if self.policy.os.name != 'nt':
            self.skipTest('Windows metadata field contract')
        del self.tree.nodes[self.root].st_file_attributes
        self.assertEqual('unavailable', self.inspect()['status'])

    def test_special_file_fails_closed(self):
        self.tree.add('build/device', 0, mode=stat.S_IFCHR)
        self.assertEqual('unavailable', self.inspect()['status'])

    def test_invalid_file_size_is_not_accepted(self):
        for size in (-1, True, 1.5, None):
            with self.subTest(size=size):
                p = self.tree.add('build/file', 1)
                self.tree.nodes[p].st_size = size
                self.assertEqual('unavailable', self.inspect()['status'])

    def test_permission_error_is_incomplete_and_sanitized(self):
        self.tree.error = PermissionError('private user path must not leak')
        report = self.inspect()
        self.assertEqual('unavailable', report['status'])
        self.assertFalse(report['measurementComplete'])
        self.assertNotIn('private', json.dumps(report))

    def test_disappearing_file_is_not_skipped_as_zero(self):
        path = self.tree.add('build/file', 1)
        self.tree.nodes[path] = FileNotFoundError('private disappeared file')
        self.assertEqual('unavailable', self.inspect()['status'])

    def test_observation_diagnostic_distinguishes_missing_enumeration(self):
        self.tree.error = FileNotFoundError('private enumeration path')
        report = self.inspect()
        self.assertEqual('missing-entry', report.get('observationError'))
        self.assertEqual('unavailable', report['status'])
        self.assertEqual('observation-unavailable', report['reason'])
        self.assertFalse(report['measurementComplete'])
        self.assertEqual([self.root], self.tree.scanned)  # No retry.
        self.assertNotIn('private', json.dumps(report))

    def test_observation_diagnostic_missing_root_still_fails_closed(self):
        del self.tree.nodes[self.root]
        report = self.inspect()
        self.assertEqual('missing-entry', report.get('observationError'))
        self.assertEqual('unavailable', report['status'])
        self.assertFalse(report['measurementComplete'])
        self.assertEqual([], self.tree.scanned)

    def test_observation_diagnostic_disappearing_file_preserves_lower_bound(self):
        self.tree.add('build/first', 7)
        second = self.tree.add('build/second', 11)
        self.tree.nodes[second] = FileNotFoundError('private deleted entry')
        report = self.inspect()
        self.assertEqual('missing-entry', report.get('observationError'))
        self.assertEqual('unavailable', report['status'])
        self.assertEqual(7, report['observedBytes'])
        self.assertEqual(1, report['filesObserved'])
        self.assertEqual(7, report['roles']['build']['observedBytes'])
        self.assertFalse(report['measurementComplete'])
        self.assertEqual([self.root, self.root / 'build'], self.tree.scanned)

    def test_observation_diagnostic_distinguishes_access_denied_without_retry(self):
        self.tree.error = PermissionError('private denial must not leak')
        report = self.inspect()
        self.assertEqual('access-denied', report.get('observationError'))
        self.assertEqual('unavailable', report['status'])
        self.assertFalse(report['measurementComplete'])
        self.assertEqual([self.root], self.tree.scanned)
        self.assertNotIn('private', json.dumps(report))

    def test_observation_diagnostic_io_error_does_not_expose_exception(self):
        class PrivateIoError(OSError):
            def __str__(self):
                raise AssertionError('Do not render exception text')
        self.tree.error = PrivateIoError('private I/O path')
        report = self.inspect()
        self.assertEqual('io-error', report.get('observationError'))
        self.assertEqual('unavailable', report['status'])
        self.assertFalse(report['measurementComplete'])
        self.assertNotIn('private', json.dumps(report))
        self.assertNotIn('PrivateIoError', json.dumps(report))

    def test_observation_diagnostic_metadata_errors_are_fixed_labels(self):
        for kind in (ValueError, TypeError, AttributeError, OverflowError):
            with self.subTest(kind=kind.__name__):
                self.tree.error = kind('private invalid metadata')
                report = self.inspect()
                self.assertEqual('invalid-metadata', report.get('observationError'))
                self.assertEqual('unavailable', report['status'])
                self.assertFalse(report['measurementComplete'])
                self.assertNotIn('private', json.dumps(report))

    def test_observation_diagnostic_cli_retains_nonzero_and_json(self):
        self.tree.error = FileNotFoundError('private missing')
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            code = self.policy.main([])
        self.assertEqual(1, code)
        report = json.loads(output.getvalue())
        self.assertEqual('missing-entry', report.get('observationError'))
        self.assertFalse(report['measurementComplete'])

    def test_observation_diagnostic_not_present_on_success_or_policy_stop(self):
        self.tree.add('build/file', 1)
        report = self.inspect()
        self.assertEqual('continue', report['status'])
        self.assertNotIn('observationError', report)
        self.tree.nodes[self.root / 'build' / 'file'].st_size = self.policy.STOP_AT_BYTES
        report = self.inspect()
        self.assertEqual('stop', report['status'])
        self.assertNotIn('observationError', report)

    def test_enumeration_limit_is_not_a_complete_measurement(self):
        self.tree.add('build/a', 0)
        self.tree.add('build/b', 0)
        with patch.object(self.policy, 'MAX_ENTRIES', 2):
            report = self.inspect()
        self.assertEqual('scan-limit', report['reason'])
        self.assertFalse(report['measurementComplete'])

    def test_depth_limit_rejects_without_opening_deeper_directory(self):
        self.tree.add('build/nested/file', 0)
        with patch.object(self.policy, 'MAX_DEPTH', 1):
            report = self.inspect()
        self.assertEqual('scan-limit', report['reason'])
        self.assertNotIn(self.root / 'build' / 'nested', self.tree.scanned)

    def test_elapsed_scan_limit_fails_closed(self):
        self.tree.add('build/file', 0)
        with patch.object(self.policy.time, 'monotonic', side_effect=[0.0, 0.0, 5.0]):
            report = self.inspect()
        self.assertEqual('scan-limit', report['reason'])
        self.assertFalse(report['measurementComplete'])

    def test_no_filesystem_mutation_or_file_content_read(self):
        self.tree.add('build/file', 3)
        with contextlib.ExitStack() as stack:
            for name in ('mkdir', 'remove', 'unlink', 'rmdir', 'rename', 'replace', 'open'):
                stack.enter_context(patch.object(self.policy.os, name,
                                                side_effect=AssertionError('No mutations/open')))
            stack.enter_context(patch('builtins.open', side_effect=AssertionError('No contents')))
            report = self.inspect()
        self.assertEqual('continue', report['status'])

    def test_cli_has_fixed_checkout_root_and_reports_only_json(self):
        output = io.StringIO()
        with patch.object(self.policy, 'inspect_budget', return_value={'status': 'continue'}) as scan:
            with contextlib.redirect_stdout(output):
                result = self.policy.main([])
        scan.assert_called_once_with(self.root)
        self.assertEqual(0, result)
        self.assertEqual({'status': 'continue'}, json.loads(output.getvalue()))

    def test_cli_nonzero_for_stop_and_unavailable(self):
        for status in ('stop', 'unavailable'):
            with self.subTest(status=status), contextlib.redirect_stdout(io.StringIO()):
                with patch.object(self.policy, 'inspect_budget', return_value={'status': status}):
                    self.assertEqual(1, self.policy.main([]))

    def test_cli_cannot_expand_scan_scope_or_budget(self):
        with patch.object(self.policy, 'inspect_budget') as scan:
            with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as failure:
                self.policy.main(['--root', 'private-other-root', '--budget', '999999999'])
        self.assertEqual(2, failure.exception.code)
        scan.assert_not_called()


if __name__ == '__main__':
    unittest.main()
