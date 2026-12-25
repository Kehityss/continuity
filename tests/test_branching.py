"""Dependency-gating tests: skipped steps, transitive skips, fencing,
approve/reject refusal, restart survival, v0.6 migration.
Synthetic providers only; temp sqlite files.
"""

import os
import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from test_validation import ScriptedProvider

from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import ProviderError, ProviderRegistry
from aicont.state import (
    Fence, LeaseLostError, StateStore,
    TASK_AWAITING, TASK_DONE,
)


def make_runner(testcase, db, provider, store=None, **cfg):
    own = store is None
    store = store or StateStore(db)
    if own:
        testcase.addCleanup(store.close)
    reg = ProviderRegistry()
    reg.register(provider)
    kwargs = dict(backoff=lambda a: 0.0, provider_attempts=1,
                  step_timeout=5)
    kwargs.update(cfg)
    return TaskRunner(store, reg, RunnerConfig(**kwargs)), store


def fail_step(store, tid, idx):
    """Simulate a terminal step failure (foreign write / prior crash)."""
    store._conn.execute(
        "UPDATE steps SET status='failed' WHERE task_id=? AND idx=?",
        (tid, idx))
    store._conn.commit()


class TestDependencyGating(unittest.TestCase):
    def test_dep_on_done_step_runs(self):
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["a", "b"])
            runner, store = make_runner(self, os.path.join(d, "a.db"), p)
            tid = runner.submit("g", [
                "s0", {"prompt": "s1", "depends_on": [0]},
            ])
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.calls, 2)
            self.assertEqual(len(store.task_result(tid)), 2)
            store.close()

    def test_dep_on_failed_step_skips_dependent_independent_runs(self):
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["s2 out"])
            runner, store = make_runner(self, os.path.join(d, "a.db"), p)
            tid = store.create_task("g", [
                "s0",
                {"prompt": "s1", "depends_on": [0]},
                "s2",
            ]).id
            fail_step(store, tid, 0)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            steps = {s["idx"]: s for s in store.get_steps(tid)}
            self.assertEqual(steps[0]["status"], "failed")
            self.assertEqual(steps[1]["status"], "skipped")
            self.assertEqual(steps[2]["status"], "done")
            # Skipped step: no provider call, no checkpoint.
            self.assertEqual(p.calls, 1)
            cps = store.task_result(tid)
            self.assertEqual([c["step_idx"] for c in cps], [2])
            store.close()

    def test_transitive_skip(self):
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", [])
            runner, store = make_runner(self, os.path.join(d, "a.db"), p)
            tid = store.create_task("g", [
                "s0",
                {"prompt": "s1", "depends_on": [0]},
                {"prompt": "s2", "depends_on": [1]},
            ]).id
            fail_step(store, tid, 0)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            steps = {s["idx"]: s for s in store.get_steps(tid)}
            self.assertEqual(steps[1]["status"], "skipped")
            self.assertEqual(steps[2]["status"], "skipped")  # dep was skipped
            self.assertEqual(p.calls, 0)  # nothing ran at all
            store.close()

    def test_task_done_when_last_step_skipped(self):
        " Documented policy: skipped is terminal per-step, not per-task."
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", [])
            runner, store = make_runner(self, os.path.join(d, "a.db"), p)
            tid = store.create_task("g", [
                "s0", {"prompt": "s1", "depends_on": [0]},
            ]).id
            fail_step(store, tid, 0)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            store.close()

    def test_forward_dep_rejected_at_submit(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            with self.assertRaises(ValueError):
                store.create_task("g", [
                    {"prompt": "s0", "depends_on": [1]}, "s1",
                ])
            with self.assertRaises(ValueError):
                store.create_task("g", [
                    {"prompt": "s0", "depends_on": [0]}, "s1",
                ])
            with self.assertRaises(ValueError):
                store.create_task("g", [
                    {"prompt": "s0", "depends_on": [-1]}, "s1",
                ])
            store.close()

    def test_mark_step_skipped_is_fenced(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            tid = store.create_task("g", ["s0", "s1"]).id
            epoch = store.claim(tid, "owner-a", 60.0)
            fence = Fence(task_id=tid, owner="owner-a", epoch=epoch)
            # Stale owner cannot skip.
            with self.assertRaises(LeaseLostError):
                store.mark_step_skipped(
                    tid, 0, Fence(task_id=tid, owner="owner-b", epoch=epoch))
            # Wrong epoch cannot skip.
            with self.assertRaises(LeaseLostError):
                store.mark_step_skipped(
                    tid, 0, Fence(task_id=tid, owner="owner-a", epoch=epoch + 9))
            # Valid fence works.
            store.mark_step_skipped(tid, 0, fence)
            self.assertEqual(store.get_steps(tid)[0]["status"], "skipped")
            store.close()

    def test_approve_reject_refused_on_skipped(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            tid = store.create_task("g", ["s0"]).id
            store._conn.execute(
                "UPDATE steps SET status='skipped' WHERE task_id=? AND idx=0",
                (tid,))
            # Park the task artificially to prove approve can't unpark it.
            store._conn.execute(
                "UPDATE tasks SET status=? WHERE id=?", (TASK_AWAITING, tid))
            store._conn.commit()
            self.assertEqual(store.approve(tid, 0), 0)
            self.assertFalse(store.reject(tid, 0))
            self.assertEqual(store.get_task(tid).status, TASK_AWAITING)
            store.close()

    def test_skipped_step_survives_restart(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = ScriptedProvider("s", ["s2 out"])
            runner, store = make_runner(self, db, p)
            tid = store.create_task("g", [
                "s0",
                {"prompt": "s1", "depends_on": [0]},
                "s2",
            ]).id
            fail_step(store, tid, 0)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            store.close()
            # Fresh store on same file: skipped status persisted.
            store2 = StateStore(db)
            self.addCleanup(store2.close)
            steps = {s["idx"]: s for s in store2.get_steps(tid)}
            self.assertEqual(steps[1]["status"], "skipped")
            self.assertEqual(steps[1]["depends_on"], "[0]")
            # Terminal task stays terminal for a new runner.
            runner2, _ = make_runner(self, db, p, store=store2)
            self.assertEqual(runner2.run_task(tid), TASK_DONE)
            store2.close()


class TestDependsOnMigration(unittest.TestCase):
    # v0.6 steps schema: has validate columns, lacks depends_on.
    V06_SCHEMA = """
    CREATE TABLE tasks (
        id TEXT PRIMARY KEY, goal TEXT NOT NULL,
        status TEXT NOT NULL DEFAULT 'pending',
        current_step INTEGER NOT NULL DEFAULT 0,
        attempts INTEGER NOT NULL DEFAULT 0,
        next_retry_at REAL NOT NULL DEFAULT 0,
        last_error TEXT, created_at REAL NOT NULL, updated_at REAL NOT NULL
    );
    CREATE TABLE steps (
        task_id TEXT NOT NULL, idx INTEGER NOT NULL, prompt TEXT NOT NULL,
        output TEXT, provider TEXT,
        status TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0,
        needs_approval INTEGER NOT NULL DEFAULT 0,
        approved INTEGER NOT NULL DEFAULT 0,
        validate_spec TEXT NOT NULL DEFAULT '',
        validate_retries INTEGER NOT NULL DEFAULT 0,
        validate_error TEXT,
        PRIMARY KEY (task_id, idx)
    );
    CREATE TABLE checkpoints (
        task_id TEXT NOT NULL, step_idx INTEGER NOT NULL,
        provider TEXT NOT NULL, output TEXT NOT NULL,
        created_at REAL NOT NULL, PRIMARY KEY (task_id, step_idx)
    );
    CREATE TABLE run_events (
        seq INTEGER PRIMARY KEY, task_id TEXT NOT NULL, step_idx INTEGER NOT NULL,
        provider TEXT NOT NULL, outcome TEXT NOT NULL, recorded REAL NOT NULL
    );
    CREATE TABLE provider_usage (
        provider TEXT PRIMARY KEY, day INTEGER NOT NULL,
        calls INTEGER NOT NULL, blocked_until REAL NOT NULL DEFAULT 0,
        quota_hits INTEGER NOT NULL DEFAULT 0
    );
    """

    def test_v06_database_migrates_idempotently(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "old.db")
            conn = sqlite3.connect(db)
            conn.executescript(self.V06_SCHEMA)
            conn.commit()
            conn.close()
            store = StateStore(db)
            store.close()
            store = StateStore(db)  # second open: idempotent
            cols = {r[1] for r in store._conn.execute("PRAGMA table_info(steps)")}
            self.assertIn("depends_on", cols)
            tid = store.create_task("g", [
                "s0", {"prompt": "s1", "depends_on": [0]},
            ]).id
            steps = store.get_steps(tid)
            self.assertIsNone(steps[0]["depends_on"])
            self.assertEqual(steps[1]["depends_on"], "[0]")
            store.close()


if __name__ == "__main__":
    unittest.main()
