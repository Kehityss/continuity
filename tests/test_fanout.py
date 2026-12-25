"""Fan-out tests: parent/child linkage, join steps, failure policies,
fencing, restart survival, nesting, role-worker e2e, v0.8 migration.
Synthetic providers only; temp sqlite files.
"""

import contextlib
import io
import json
import os
import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from test_validation import ScriptedProvider

from aicont import cli
from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import ProviderRegistry
from aicont.state import (
    Fence, LeaseLostError, StateStore,
    TASK_AWAITING, TASK_DONE, TASK_FAILED, TASK_WAITING,
)

JOIN = {"join": True, "prompt": ""}


def make_runner(testcase, store, provider=None, **cfg):
    reg = ProviderRegistry()
    reg.register(provider or ScriptedProvider("s", ["ok"]))
    kwargs = dict(backoff=lambda a: 0.0, provider_attempts=1,
                  step_timeout=5, join_poll_secs=0.1)
    kwargs.update(cfg)
    return TaskRunner(store, reg, RunnerConfig(**kwargs))


def force_task_status(store, tid, status):
    store._conn.execute("UPDATE tasks SET status=? WHERE id=?",
                        (status, tid))
    store._conn.commit()


def force_due(store, tid):
    store._conn.execute("UPDATE tasks SET next_retry_at=0 WHERE id=?",
                        (tid,))
    store._conn.commit()


class TestFanOut(unittest.TestCase):
    def test_parent_with_three_children_joins_and_done(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            p = ScriptedProvider("s", ["c1", "c2", "c3", "after"])
            runner = make_runner(self, store, p)
            parent = store.create_task("fan", [JOIN, {"prompt": "after"}]).id
            for i in range(3):
                store.create_task(f"child{i}", ["s"], parent_id=parent)
            # Children complete first (workers), then the parent joins.
            for c in store.children(parent):
                self.assertEqual(runner.run_task(c.id), TASK_DONE)
            self.assertEqual(runner.run_task(parent), TASK_DONE)
            steps = {s["idx"]: s for s in store.get_steps(parent)}
            self.assertEqual(steps[0]["status"], "done")
            self.assertTrue(steps[0]["is_join"])
            # Join wrote no checkpoint; only the real step did.
            cps = store.task_result(parent)
            self.assertEqual([c["step_idx"] for c in cps], [1])
            self.assertEqual(p.calls, 4)  # 3 children + 1 parent step
            store.close()

    def test_child_failure_fails_join_by_default(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            runner = make_runner(self, store)
            parent = store.create_task("fan", [JOIN]).id
            ok = store.create_task("ok", ["s"], parent_id=parent).id
            bad = store.create_task("bad", ["s"], parent_id=parent).id
            self.assertEqual(runner.run_task(ok), TASK_DONE)
            force_task_status(store, bad, TASK_FAILED)
            self.assertEqual(runner.run_task(parent), TASK_FAILED)
            steps = store.get_steps(parent)
            self.assertEqual(steps[0]["status"], "failed")
            self.assertIn("child task failed", store.get_task(parent).last_error)
            store.close()

    def test_child_failure_continue_skips_join(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            runner = make_runner(self, store, on_step_failure="continue")
            parent = store.create_task("fan", [
                JOIN,
                {"prompt": "dep", "depends_on": [0]},
                "independent",
            ]).id
            bad = store.create_task("bad", ["s"], parent_id=parent).id
            force_task_status(store, bad, TASK_FAILED)
            self.assertEqual(runner.run_task(parent), TASK_DONE)
            steps = {s["idx"]: s for s in store.get_steps(parent)}
            self.assertEqual(steps[0]["status"], "skipped")   # join skipped
            self.assertEqual(steps[1]["status"], "skipped")   # dep skipped
            self.assertEqual(steps[2]["status"], "done")      # independent ran
            store.close()

    def test_join_parks_while_child_pending_then_completes(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            runner = make_runner(self, store)
            parent = store.create_task("fan", [JOIN]).id
            child = store.create_task("child", ["s"], parent_id=parent,
                                      role="coder").id
            # Child still pending -> parent parks waiting, no spin.
            self.assertEqual(runner.run_task(parent), TASK_WAITING)
            t = store.get_task(parent)
            self.assertEqual(t.status, TASK_WAITING)
            self.assertIsNone(t.lease_owner)  # parked parent holds no lease
            # Finish the child, make parent due again, re-run.
            self.assertEqual(runner.run_task(child), TASK_DONE)
            force_due(store, parent)
            self.assertEqual(runner.run_task(parent), TASK_DONE)
            store.close()

    def test_child_awaiting_approval_blocks_join_until_approved(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            p = ScriptedProvider("s", ["child-out"])
            runner = make_runner(self, store, p)
            parent = store.create_task("fan", [JOIN]).id
            child = store.create_task("child", [
                {"prompt": "gated", "approval": True},
            ], parent_id=parent).id
            # Child runs to its gate and parks awaiting_approval.
            self.assertEqual(runner.run_task(child), TASK_AWAITING)
            # Parent sees a non-terminal child -> waiting.
            self.assertEqual(runner.run_task(parent), TASK_WAITING)
            # Approve the child gate, finish it, then the parent joins.
            self.assertEqual(store.approve(child, 0), 1)
            force_due(store, child)
            self.assertEqual(runner.run_task(child), TASK_DONE)
            force_due(store, parent)
            self.assertEqual(runner.run_task(parent), TASK_DONE)
            store.close()

    def test_join_with_zero_children_completes(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            runner = make_runner(self, store)
            parent = store.create_task("fan", [JOIN, "tail"]).id
            self.assertEqual(runner.run_task(parent), TASK_DONE)
            steps = {s["idx"]: s for s in store.get_steps(parent)}
            self.assertEqual(steps[0]["status"], "done")
            self.assertEqual(steps[1]["status"], "done")
            store.close()

    def test_nested_fanout_grandchild_to_root(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            p = ScriptedProvider("s", ["gc", "mid", "top"])
            runner = make_runner(self, store, p)
            top = store.create_task("top", [JOIN]).id
            mid = store.create_task("mid", [JOIN], parent_id=top).id
            gc = store.create_task("gc", ["work"], parent_id=mid).id
            self.assertEqual(runner.run_task(gc), TASK_DONE)
            force_due(store, mid)
            self.assertEqual(runner.run_task(mid), TASK_DONE)
            force_due(store, top)
            self.assertEqual(runner.run_task(top), TASK_DONE)
            self.assertEqual(store.get_task(top).parent_id, None)
            self.assertEqual(store.get_task(mid).parent_id, top)
            self.assertEqual(store.get_task(gc).parent_id, mid)
            store.close()

    def test_mark_join_done_is_fenced(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            tid = store.create_task("fan", [JOIN]).id
            epoch = store.claim(tid, "owner-a", 60.0)
            good = Fence(task_id=tid, owner="owner-a", epoch=epoch)
            # Stale owner and wrong epoch are both fenced out.
            with self.assertRaises(LeaseLostError):
                store.mark_join_done(
                    tid, 0, Fence(task_id=tid, owner="owner-b", epoch=epoch))
            with self.assertRaises(LeaseLostError):
                store.mark_join_done(
                    tid, 0, Fence(task_id=tid, owner="owner-a",
                                  epoch=epoch + 9))
            store.mark_join_done(tid, 0, good)
            self.assertEqual(store.get_steps(tid)[0]["status"], "done")
            # No checkpoint was written for the join step.
            self.assertEqual(store.task_result(tid), [])
            store.close()

    def test_parent_parked_at_join_survives_restart(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            self.addCleanup(store.close)
            runner = make_runner(self, store)
            parent = store.create_task("fan", [JOIN]).id
            child = store.create_task("child", ["s"], parent_id=parent).id
            self.assertEqual(runner.run_task(parent), TASK_WAITING)
            store.close()
            # Fresh store + runner on the same file; child finishes,
            # parent resumes and joins.
            store2 = StateStore(db)
            self.addCleanup(store2.close)
            runner2 = make_runner(self, store2)
            self.assertEqual(runner2.run_task(child), TASK_DONE)
            force_due(store2, parent)
            self.assertEqual(runner2.run_task(parent), TASK_DONE)
            store2.close()

    def test_self_parent_and_cycle_rejected(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            # Parent must exist.
            with self.assertRaises(ValueError):
                store.create_task("g", ["s"], parent_id="nonexistent")
            a = store.create_task("a", ["s"]).id
            b = store.create_task("b", ["s"], parent_id=a).id
            # Inject a cycle directly, then confirm the ancestor walk
            # rejects any new child under it.
            store._conn.execute(
                "UPDATE tasks SET parent_id=? WHERE id=?", (b, a))
            store._conn.execute(
                "UPDATE tasks SET parent_id=? WHERE id=?", (a, b))
            store._conn.commit()
            with self.assertRaises(ValueError):
                store.create_task("g", ["s"], parent_id=a)
            store.close()

    def test_cli_submit_parent_and_join(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["submit", "--db", db, "--goal", "parent",
                               "--step", "x", "--join", "0"])
            self.assertEqual(rc, 0)
            pid = json.loads(buf.getvalue())["task_id"]
            with contextlib.redirect_stdout(buf := io.StringIO()):
                rc = cli.main(["submit", "--db", db, "--goal", "child",
                               "--step", "y", "--parent", pid,
                               "--role", "coder"])
            self.assertEqual(rc, 0)
            out = json.loads(buf.getvalue())
            store = StateStore(db)
            self.addCleanup(store.close)
            child = store.get_task(out["task_id"])
            self.assertEqual(child.parent_id, pid)
            self.assertEqual(child.role, "coder")
            steps = store.get_steps(pid)
            self.assertTrue(steps[0]["is_join"])
            # status --parent lists the child.
            with contextlib.redirect_stdout(buf := io.StringIO()):
                rc = cli.main(["status", "--db", db, "--parent", pid])
            self.assertEqual(rc, 0)
            listed = json.loads(buf.getvalue())["tasks"]
            self.assertEqual([t["id"] for t in listed], [child.id])
            store.close()

    def test_two_role_workers_fanout_no_cross_claiming(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            coder_p = ScriptedProvider("coder-p", ["coded"])
            rev_p = ScriptedProvider("rev-p", ["reviewed"])
            coder_w = make_runner(self, store, coder_p)
            rev_w = make_runner(self, store, rev_p)
            parent = store.create_task("fan", [JOIN]).id
            coder_c = store.create_task("c", ["s"], parent_id=parent,
                                        role="coder").id
            rev_c = store.create_task("r", ["s"], parent_id=parent,
                                      role="reviewer").id
            # Each role worker claims exactly its own child; the unroled
            # parent is visible to both but parks at the join.
            self.assertEqual(coder_w.run_due(role="coder"),
                             [parent, coder_c])
            self.assertEqual(rev_w.run_due(role="reviewer"), [rev_c])
            self.assertEqual(coder_p.calls, 1)
            self.assertEqual(rev_p.calls, 1)
            self.assertEqual(store.get_task(coder_c).status, TASK_DONE)
            self.assertEqual(store.get_task(rev_c).status, TASK_DONE)
            # Parent still waiting on... nothing: both children done.
            force_due(store, parent)
            self.assertEqual(coder_w.run_task(parent), TASK_DONE)
            self.assertEqual(coder_p.calls, 1)  # join: no provider call
            store.close()


class TestFanOutMigration(unittest.TestCase):
    # v0.8 schema: v0.7 columns + role + profiles; lacks parent_id/is_join.
    V08_SCHEMA = """
    CREATE TABLE tasks (
        id TEXT PRIMARY KEY, goal TEXT NOT NULL,
        status TEXT NOT NULL DEFAULT 'pending',
        current_step INTEGER NOT NULL DEFAULT 0,
        attempts INTEGER NOT NULL DEFAULT 0,
        next_retry_at REAL NOT NULL DEFAULT 0,
        last_error TEXT, created_at REAL NOT NULL, updated_at REAL NOT NULL,
        lease_owner TEXT, lease_epoch INTEGER NOT NULL DEFAULT 0,
        lease_expires_at REAL, route TEXT NOT NULL DEFAULT 'legacy',
        context TEXT NOT NULL DEFAULT '', handoff_to TEXT,
        complexity TEXT NOT NULL DEFAULT 'simple',
        contended_count INTEGER NOT NULL DEFAULT 0,
        role TEXT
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
        depends_on TEXT,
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
    CREATE TABLE profiles (
        role TEXT PRIMARY KEY, route TEXT, validate_spec TEXT,
        max_validate_retries INTEGER, notes TEXT
    );
    """

    def test_v08_database_migrates_idempotently(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "old.db")
            conn = sqlite3.connect(db)
            conn.executescript(self.V08_SCHEMA)
            conn.execute(
                "INSERT INTO tasks (id, goal, status, created_at, updated_at)"
                " VALUES ('old1', 'g', 'pending', 0, 0)")
            conn.commit()
            conn.close()
            store = StateStore(db)
            store.close()
            store = StateStore(db)  # second open: idempotent
            tcols = {r[1] for r in store._conn.execute("PRAGMA table_info(tasks)")}
            self.assertIn("parent_id", tcols)
            scols = {r[1] for r in store._conn.execute("PRAGMA table_info(steps)")}
            self.assertIn("is_join", scols)
            # Pre-existing rows get NULL/0 defaults.
            self.assertIsNone(store.get_task("old1").parent_id)
            tid = store.create_task("fan", [JOIN], parent_id=None).id
            self.assertEqual(store.get_steps(tid)[0]["is_join"], 1)
            child = store.create_task("c", ["s"], parent_id=tid).id
            self.assertEqual(store.get_task(child).parent_id, tid)
            self.assertEqual(store.child_status_counts(tid),
                             {"pending": 1})
            store.close()


if __name__ == "__main__":
    unittest.main()
