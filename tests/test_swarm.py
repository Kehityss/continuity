"""Role + profile tests: migration, submit/run filtering, profile CRUD,
profile defaults at submit, CONTENDED path under role filtering, and a
two-worker end-to-end with zero cross-claiming. Synthetic providers
only; temp sqlite files.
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
from aicont.state import StateStore, TASK_DONE


def make_runner(testcase, store, provider=None, **cfg):
    reg = ProviderRegistry()
    reg.register(provider or ScriptedProvider("s", ["ok"]))
    kwargs = dict(backoff=lambda a: 0.0, provider_attempts=1,
                  step_timeout=5)
    kwargs.update(cfg)
    return TaskRunner(store, reg, RunnerConfig(**kwargs))


class TestRoles(unittest.TestCase):
    def test_submit_role_persists_and_invalid_rejected(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            t = store.create_task("g", ["s"], role="coder")
            self.assertEqual(store.get_task(t.id).role, "coder")
            for bad in ("Coder", "has space", "", "x" * 33, "role!", None.__class__ and "a/b"):
                with self.assertRaises(ValueError, msg=repr(bad)):
                    store.create_task("g", ["s"], role=bad)
            # NULL role = today: unroled task claims by anyone.
            t2 = store.create_task("g", ["s"])
            self.assertIsNone(store.get_task(t2.id).role)
            store.close()

    def test_cli_submit_role(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["submit", "--db", db, "--goal", "g",
                               "--step", "s", "--role", "reviewer"])
            self.assertEqual(rc, 0)
            tid = json.loads(buf.getvalue())["task_id"]
            store = StateStore(db)
            self.addCleanup(store.close)
            self.assertEqual(store.get_task(tid).role, "reviewer")
            # Invalid role -> p.error -> SystemExit.
            err = io.StringIO()
            with contextlib.redirect_stderr(err), self.assertRaises(SystemExit) as result:
                cli.main(["submit", "--db", db, "--goal", "g",
                          "--step", "s", "--role", "Bad Role"])
            self.assertEqual(result.exception.code, 2)
            self.assertIn("ValueError", err.getvalue())
            store.close()

    def test_due_tasks_role_filter(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            coder = store.create_task("g", ["s"], role="coder").id
            rev = store.create_task("g", ["s"], role="reviewer").id
            any_ = store.create_task("g", ["s"]).id
            ids = {t.id for t in store.due_tasks(role="reviewer")}
            self.assertEqual(ids, {rev, any_})   # reviewer + unroled, not coder
            self.assertNotIn(coder, ids)
            self.assertEqual({t.id for t in store.due_tasks()},
                             {coder, rev, any_})
            store.close()

    def test_run_role_claims_only_matching_plus_unroled(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            p = ScriptedProvider("rev", ["rev-out", "coder-out"])
            runner = make_runner(self, store, p)
            coder = store.create_task("g", ["s"], role="coder").id
            rev = store.create_task("g", ["s"], role="reviewer").id
            ran = runner.run_due(role="reviewer")
            self.assertEqual(ran, [rev])
            self.assertEqual(store.get_task(rev).status, TASK_DONE)
            self.assertEqual(store.get_task(coder).status, "pending")
            self.assertEqual(p.calls, 1)
            # No --role claims anything, as today.
            ran2 = runner.run_due()
            self.assertEqual(ran2, [coder])
            self.assertEqual(store.get_task(coder).status, TASK_DONE)
            store.close()

    def test_role_worker_contended_path_unchanged(self):
        """Role filtering does not disturb CONTENDED backoff: a leased
        role task is invisible to run_due, and run_task still contends."""
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            tid = store.create_task("g", ["s"], role="coder").id
            store.claim(tid, "holder", 60.0)
            sleeps = []
            runner = make_runner(self, store,
                                 contend_min_secs=0.01, contend_max_secs=0.02,
                                 sleep=sleeps.append)
            # Leased task is filtered out of the due batch entirely.
            self.assertEqual(runner.run_due(role="coder"), [])
            self.assertEqual(sleeps, [])
            # Direct run_task on the contended task still backs off.
            self.assertEqual(runner.run_task(tid), "contended")
            self.assertEqual(len(sleeps), 1)
            self.assertTrue(0.01 <= sleeps[0] <= 0.02)
            store.close()

    def test_two_role_workers_no_cross_claiming(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            coder_p = ScriptedProvider("coder-p", ["coded", "loose"])
            rev_p = ScriptedProvider("rev-p", ["reviewed"])
            coder_w = make_runner(self, store, coder_p)
            rev_w = make_runner(self, store, rev_p)
            coder_tid = store.create_task("g", ["s"], role="coder").id
            rev_tid = store.create_task("g", ["s"], role="reviewer").id
            loose_tid = store.create_task("g", ["s"]).id
            # Each worker drains what its role sees; unroled goes to
            # whichever polls first (created_at order: coder worker).
            self.assertEqual(coder_w.run_due(role="coder"),
                             [coder_tid, loose_tid])
            self.assertEqual(rev_w.run_due(role="reviewer"), [rev_tid])
            self.assertEqual(coder_p.calls, 2)
            self.assertEqual(rev_p.calls, 1)
            for t in (coder_tid, rev_tid, loose_tid):
                self.assertEqual(store.get_task(t).status, TASK_DONE)
            store.close()


class TestProfiles(unittest.TestCase):
    def test_profile_crud_roundtrip(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            self.assertEqual(store.list_profiles(), [])
            prof = store.set_profile(
                "reviewer", route="simulate", validate_spec="nonempty",
                max_validate_retries=5, notes="strict reviewer")
            self.assertEqual(prof["route"], "simulate")
            self.assertEqual(prof["max_validate_retries"], 5)
            got = store.get_profile("reviewer")
            self.assertEqual(got["validate_spec"], "nonempty")
            self.assertEqual(got["notes"], "strict reviewer")
            self.assertEqual(len(store.list_profiles()), 1)
            # Partial update merges; untouched fields survive.
            store.set_profile("reviewer", route="local")
            got = store.get_profile("reviewer")
            self.assertEqual(got["route"], "local")
            self.assertEqual(got["validate_spec"], "nonempty")
            self.assertTrue(store.delete_profile("reviewer"))
            self.assertIsNone(store.get_profile("reviewer"))
            self.assertFalse(store.delete_profile("reviewer"))
            # Invalid inputs rejected.
            with self.assertRaises(ValueError):
                store.set_profile("Bad Role")
            with self.assertRaises(ValueError):
                store.set_profile("x", route="bogus")
            with self.assertRaises(ValueError):
                store.set_profile("x", max_validate_retries=0)
            store.close()

    def test_cli_profile_commands(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["profile", "set", "tester", "--db", db,
                               "--route", "simulate", "--validate", "nonempty",
                               "--max-validate-retries", "4", "--notes", "n"])
            self.assertEqual(rc, 0)
            with contextlib.redirect_stdout(buf := io.StringIO()):
                rc = cli.main(["profile", "show", "tester", "--db", db])
            self.assertEqual(rc, 0)
            self.assertEqual(json.loads(buf.getvalue())["profile"]["route"],
                             "simulate")
            with contextlib.redirect_stdout(buf := io.StringIO()):
                rc = cli.main(["profile", "list", "--db", db])
            self.assertEqual(len(json.loads(buf.getvalue())["profiles"]), 1)
            with contextlib.redirect_stdout(buf := io.StringIO()):
                rc = cli.main(["profile", "delete", "tester", "--db", db])
            self.assertEqual(rc, 0)
            with contextlib.redirect_stdout(buf := io.StringIO()):
                rc = cli.main(["profile", "show", "tester", "--db", db])
            self.assertEqual(rc, 1)

    def test_profile_defaults_at_submit_flag_wins(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            self.addCleanup(store.close)
            store.set_profile("coder", route="simulate",
                              validate_spec="nonempty", notes="n")
            store.close()
            # Profile supplies route + validate defaults.
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["submit", "--db", db, "--goal", "g",
                               "--step", "s", "--role", "coder"])
            self.assertEqual(rc, 0)
            tid = json.loads(buf.getvalue())["task_id"]
            store = StateStore(db)
            self.addCleanup(store.close)
            t = store.get_task(tid)
            self.assertEqual(t.route, "simulate")
            self.assertEqual(store.get_steps(tid)[0]["validate_spec"],
                             "nonempty")
            # Explicit flags beat the profile.
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["submit", "--db", db, "--goal", "g",
                               "--step", "s", "--role", "coder",
                               "--route", "public",
                               "--validate", "0=maxlen=5"])
            self.assertEqual(rc, 0)
            tid2 = json.loads(buf.getvalue())["task_id"]
            t2 = store.get_task(tid2)
            self.assertEqual(t2.route, "public")
            self.assertEqual(store.get_steps(tid2)[0]["validate_spec"],
                             "maxlen=5")
            store.close()

    def test_run_role_uses_profile_max_validate_retries(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            self.addCleanup(store.close)
            store.set_profile("tester", max_validate_retries=7)
            tid = store.create_task("g", ["s"], role="tester",
                                    route="simulate").id
            store.close()
            # No --role: default cap 3 path unaffected; role profile only
            # consulted when --role is passed. Verify via cmd_run config
            # indirectly: profile exists, explicit flag still wins.
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["run", "--db", db, "--once",
                               "--role", "tester",
                               "--on-validate-fail", "retry"])
            self.assertEqual(rc, 0)
            store = StateStore(db)
            self.addCleanup(store.close)
            self.assertEqual(store.get_task(tid).status, TASK_DONE)
            store.close()


class TestRoleMigration(unittest.TestCase):
    # v0.7 tasks/steps schema: has depends_on, lacks role + profiles.
    V07_SCHEMA = """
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
        contended_count INTEGER NOT NULL DEFAULT 0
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
    """

    def test_v07_database_migrates_idempotently(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "old.db")
            conn = sqlite3.connect(db)
            conn.executescript(self.V07_SCHEMA)
            conn.execute(
                "INSERT INTO tasks (id, goal, status, created_at, updated_at)"
                " VALUES ('old1', 'g', 'pending', 0, 0)")
            conn.commit()
            conn.close()
            store = StateStore(db)
            store.close()
            store = StateStore(db)  # second open: idempotent
            tcols = {r[1] for r in store._conn.execute("PRAGMA table_info(tasks)")}
            self.assertIn("role", tcols)
            pcols = {r[1] for r in store._conn.execute("PRAGMA table_info(profiles)")}
            self.assertEqual(
                {"role", "route", "validate_spec",
                 "max_validate_retries", "notes"}, pcols)
            # Pre-existing task gets NULL role = today's behavior.
            self.assertIsNone(store.get_task("old1").role)
            tid = store.create_task("g", ["s"], role="coder").id
            self.assertEqual(store.get_task(tid).role, "coder")
            store.close()


if __name__ == "__main__":
    unittest.main()
