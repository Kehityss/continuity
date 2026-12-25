"""Claim-contention tests: exactly-one-winner, bounded jittered backoff,
persisted contention metrics, uncontended path unchanged.
Synthetic providers only; temp sqlite files.
"""

import contextlib
import io
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from aicont import cli
from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import ProviderRegistry, SimulatedProvider
from aicont.state import StateStore, TASK_DONE


def make_runner(testcase, store, sleeps=None, **cfg):
    reg = ProviderRegistry()
    reg.register(SimulatedProvider())
    kwargs = dict(backoff=lambda a: 0.0, provider_attempts=1,
                  step_timeout=5)
    if sleeps is not None:
        kwargs["sleep"] = sleeps.append
    kwargs.update(cfg)
    return TaskRunner(store, reg, RunnerConfig(**kwargs))


class TestContention(unittest.TestCase):
    def _claimed_task(self, d):
        """Return (store, task_id) where owner 'holder' already claimed."""
        store = StateStore(os.path.join(d, "a.db"))
        self.addCleanup(store.close)
        tid = store.create_task("g", ["s0"]).id
        epoch = store.claim(tid, "holder", 60.0)
        self.assertIsNotNone(epoch)
        return store, tid

    def test_exactly_one_claims_other_contended_and_backs_off(self):
        with tempfile.TemporaryDirectory() as d:
            store, tid = self._claimed_task(d)
            sleeps = []
            runner = make_runner(self, store, sleeps=sleeps,
                                 contend_min_secs=0.01, contend_max_secs=0.02)
            self.assertEqual(runner.run_task(tid), "contended")
            # Holder still owns it; only one claim ever succeeded.
            t = store.get_task(tid)
            self.assertEqual(t.lease_owner, "holder")
            # Backoff fired exactly once, within the configured bounds.
            self.assertEqual(len(sleeps), 1)
            self.assertTrue(0.01 <= sleeps[0] <= 0.02, sleeps)
            store.close()

    def test_contention_count_increments_per_contended_result(self):
        with tempfile.TemporaryDirectory() as d:
            store, tid = self._claimed_task(d)
            runner = make_runner(self, store, sleeps=[],
                                 contend_min_secs=0.0, contend_max_secs=0.0)
            for _ in range(3):
                self.assertEqual(runner.run_task(tid), "contended")
            stats = store.contention_stats()
            self.assertEqual(stats["contention_count"], 3)
            self.assertEqual(stats["tasks_contended"], 1)
            self.assertEqual(store.get_task(tid).contended_count, 3)
            store.close()

    def test_contended_runner_does_not_spin(self):
        """Every CONTENDED result costs one bounded sleep; N attempts in a
        fixed window can never exceed N * max_backoff of sleeping."""
        with tempfile.TemporaryDirectory() as d:
            store, tid = self._claimed_task(d)
            sleeps = []
            runner = make_runner(self, store, sleeps=sleeps,
                                 contend_min_secs=0.05, contend_max_secs=0.25)
            for _ in range(5):
                runner.run_task(tid)
            self.assertEqual(len(sleeps), 5)
            self.assertTrue(all(0.05 <= s <= 0.25 for s in sleeps), sleeps)
            self.assertLessEqual(sum(sleeps), 5 * 0.25)
            store.close()

    def test_metrics_command_reports_contention(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            self.addCleanup(store.close)
            tid = store.create_task("g", ["s0"]).id
            store.claim(tid, "holder", 60.0)
            runner = make_runner(self, store, sleeps=[],
                                 contend_min_secs=0.0, contend_max_secs=0.0)
            runner.run_task(tid)
            runner.run_task(tid)
            store.close()
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.cmd_metrics(cli.argparse.Namespace(db=db))
            self.assertEqual(rc, 0)
            data = json.loads(buf.getvalue())
            self.assertEqual(data["contention_count"], 2)
            self.assertEqual(data["tasks_contended"], 1)
            self.assertIn("contend_backoff_secs", data)

    def test_uncontended_path_unchanged(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            sleeps = []
            runner = make_runner(self, store, sleeps=sleeps,
                                 contend_min_secs=0.01, contend_max_secs=0.02)
            tid = runner.submit("g", ["s0"])
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(sleeps, [])               # no backoff slept
            self.assertEqual(store.contention_stats()["contention_count"], 0)
            store.close()


if __name__ == "__main__":
    unittest.main()
