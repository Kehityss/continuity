"""Approval-gate tests: per-step human review pauses, resume, reject.

Synthetic providers only; deterministic; temp sqlite files.
"""

import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import ProviderRegistry, SimConfig, SimulatedProvider
from aicont.state import StateStore, TASK_AWAITING, TASK_DONE, TASK_PENDING


def make_runner(testcase, db, providers, **cfg):
    store = StateStore(db)
    testcase.addCleanup(store.close)
    reg = ProviderRegistry()
    for p in providers:
        reg.register(p)
    return TaskRunner(store, reg, RunnerConfig(**cfg)), store


class TestApprovalGates(unittest.TestCase):
    def test_gated_step_parks_before_next_step(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = SimulatedProvider(SimConfig(name="sim"))
            runner, store = make_runner(self, db, [p])
            tid = runner.submit("g", [
                {"prompt": "draft", "approval": True},
                "finalize",
            ])
            status = runner.run_task(tid)
            self.assertEqual(status, TASK_AWAITING)
            t = store.get_task(tid)
            self.assertEqual(t.status, TASK_AWAITING)
            self.assertIsNone(t.lease_owner)  # lease released on park
            # Step 0 checkpointed; step 1 NOT attempted.
            self.assertEqual(len(store.task_result(tid)), 1)
            self.assertEqual(p.config.calls, 1)
            # Not runnable while awaiting.
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)
            store.close()

    def test_approve_resumes_and_completes(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = SimulatedProvider(SimConfig(name="sim"))
            runner, store = make_runner(self, db, [p])
            tid = runner.submit("g", [
                {"prompt": "draft", "approval": True},
                "finalize",
            ])
            runner.run_task(tid)
            n = store.approve(tid)
            self.assertEqual(n, 1)
            self.assertEqual(store.get_task(tid).status, TASK_PENDING)
            # Fresh runner on same db (simulated restart) finishes it.
            runner2, store2 = make_runner(self, db, [p])
            self.assertEqual(runner2.run_task(tid), TASK_DONE)
            self.assertEqual(len(store2.task_result(tid)), 2)
            self.assertEqual(p.config.calls, 2)  # draft + finalize only
            store.close(); store2.close()

    def test_reject_deletes_checkpoint_and_reruns(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = SimulatedProvider(SimConfig(name="sim"))
            runner, store = make_runner(self, db, [p])
            tid = runner.submit("g", [
                {"prompt": "draft", "approval": True},
                "finalize",
            ])
            runner.run_task(tid)
            self.assertTrue(store.reject(tid))
            self.assertEqual(store.get_task(tid).status, TASK_PENDING)
            self.assertEqual(store.task_result(tid), [])  # checkpoint gone
            # Re-run: gated step executes again, parks again for review.
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)
            self.assertEqual(p.config.calls, 2)
            self.assertEqual(store.approve(tid), 1)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            cps = store.task_result(tid)
            self.assertEqual(len(cps), 2)
            self.assertEqual(cps[1]["provider"], "sim")
            store.close()

    def test_multiple_gates_each_require_approval(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = SimulatedProvider(SimConfig(name="sim"))
            runner, store = make_runner(self, db, [p])
            tid = runner.submit("g", [
                {"prompt": "s0", "approval": True},
                {"prompt": "s1", "approval": True},
                "s2",
            ])
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)
            self.assertEqual(p.config.calls, 1)
            store.approve(tid)          # approves step 0 only? -> all pending
            # approve() with idx=None approves ALL pending gates; step1
            # hasn't run yet so only step0 is pending-approval.
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)
            self.assertEqual(p.config.calls, 2)  # s1 ran, now gated
            store.approve(tid)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.config.calls, 3)
            store.close()

    def test_approve_specific_index_only(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = SimulatedProvider(SimConfig(name="sim"))
            runner, store = make_runner(self, db, [p])
            tid = runner.submit("g", [
                {"prompt": "s0", "approval": True},
                {"prompt": "s1", "approval": True},
            ])
            runner.run_task(tid)  # parks at step0
            self.assertEqual(store.approve(tid, idx=0), 1)
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)  # parks at s1
            self.assertEqual(store.approve(tid, idx=1), 1)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            store.close()

    def test_plain_string_steps_unaffected(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = SimulatedProvider(SimConfig(name="sim"))
            runner, store = make_runner(self, db, [p])
            tid = runner.submit("g", ["a", "b"])
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            store.close()

    def test_injected_checkpoint_still_gated(self):
        """A checkpoint written directly (bypassing the runner) on a
        needs_approval step must still park the task."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            self.addCleanup(store.close)
            tid = store.create_task("g", [
                {"prompt": "s0", "approval": True}, "s1",
            ]).id
            # Simulate foreign write: mark step done + checkpoint, no approval.
            store._conn.execute(
                "UPDATE steps SET status='done', output='injected',"
                " provider='manual' WHERE task_id=? AND idx=0", (tid,))
            store._conn.execute(
                "INSERT INTO checkpoints(task_id,step_idx,provider,output,"
                "created_at) VALUES(?,?,?,?,?)",
                (tid, 0, "manual", "injected", 0))
            store._conn.commit()
            p = SimulatedProvider(SimConfig(name="sim"))
            runner = TaskRunner(store, ProviderRegistry())
            runner.registry.register(p)
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)
            self.assertEqual(p.config.calls, 0)  # gated step never ran
            store.close()


if __name__ == "__main__":
    unittest.main()
