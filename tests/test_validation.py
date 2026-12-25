"""Output-validation tests: declarative per-step validators, retry/park
failure routes, restart survival, injected-checkpoint re-validation,
and v0.4 schema migration. Synthetic providers only; temp sqlite files.
"""

import os
import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import ProviderError, ProviderRegistry
from aicont.state import StateStore, TASK_AWAITING, TASK_DONE, TASK_FAILED, TASK_WAITING
from aicont.validate import canonical_spec, parse_spec, validate_output


class ScriptedProvider:
    """Deterministic provider returning queued outputs (or raising)."""

    remote = False
    local_runtime = False

    def __init__(self, name, outputs):
        self.name = name
        self.outputs = list(outputs)
        self.calls = 0

    def is_available(self):
        return True

    def complete(self, prompt, *, timeout=30.0):
        self.calls += 1
        if not self.outputs:
            raise ProviderError("script exhausted", kind="fatal")
        item = self.outputs.pop(0)
        if isinstance(item, BaseException):
            raise item
        return item


def make_runner(testcase, db, provider, **cfg):
    store = StateStore(db)
    testcase.addCleanup(store.close)
    reg = ProviderRegistry()
    reg.register(provider)
    kwargs = dict(backoff=lambda a: 0.0, provider_attempts=1,
                  max_step_attempts=3, step_timeout=5)
    kwargs.update(cfg)
    return TaskRunner(store, reg, RunnerConfig(**kwargs)), store


class TestClauses(unittest.TestCase):
    """Each validator clause: pass and fail."""

    # (spec, output, expect_failure)
    CASES = [
        ("nonempty", "   ", True),
        ("nonempty", "x", False),
        ("maxlen=5", "123456", True),
        ("maxlen=5", "12345", False),
        ("contains=TODO", "clean", True),
        ("contains=TODO", "has TODO here", False),
        ("regex=^#", "no header", True),
        ("regex=^#", "# Title", False),
        ("regex=a{2,3}", "cat", True),           # {2,3} comma stays in pattern
        ("regex=a{2,3}", "caaat", False),
        ("json", "not json", True),
        ("json", '{"a": 1}', False),
        ("json_keys=a|b", '{"a":1}', True),
        ("json_keys=a|b", '{"a":1,"b":2}', False),
        ("py_ast", "def f(:", True),
        ("py_ast", "def f(): pass", False),
        ("py_allow=scale", "def scale(x): return x*17", False),
        ("py_allow=scale", "def other(x): return x", True),
        ("py_allow=scale", "import os\ndef scale(x): return x", True),
        ("py_allow=scale", "import math\ndef scale(x): return x", False),
        ("py_allow=scale", "x = 1\ndef scale(x): return x", True),
        ("py_allow=scale,py_ast", "def scale(x): return x*17", False),
        ("bogus", "anything", True),  # unknown clause fails closed
        ("nonempty,maxlen=5", "hi", False),
        ("nonempty,maxlen=5", "way too long", True),
    ]

    def test_clauses(self):
        for spec, out, should_fail in self.CASES:
            with self.subTest(spec=spec, out=out[:20]):
                reason = validate_output(spec, out)
                self.assertEqual(reason is not None, should_fail,
                                 f"{spec} on {out[:30]!r} -> {reason}")

    def test_comma_inside_contains_value(self):
        # "contains=a,b" must parse as ONE clause, not two.
        self.assertEqual(parse_spec("contains=a,b"), [("contains", "a,b")])
        self.assertIsNotNone(validate_output("contains=a,b", "has a"))
        self.assertIsNone(validate_output("contains=a,b", "has a,b"))

    def test_canonical_and_bad_spec(self):
        self.assertEqual(canonical_spec(" nonempty , maxlen=10 "),
                         "nonempty,maxlen=10")
        with self.assertRaises(ValueError):
            parse_spec("maxlen=abc")
        with self.assertRaises(ValueError):
            parse_spec("nonempty=1")
        # Unparsable stored spec fails closed at eval time.
        self.assertIsNotNone(validate_output("", "x"))


class TestValidationFlow(unittest.TestCase):
    def test_persistent_failure_retries_then_fails(self):
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["bad output"] * 10)
            runner, store = make_runner(self, os.path.join(d, "a.db"), p,
                                        max_validate_retries=2)
            tid = runner.submit("g", [{"prompt": "s0", "validate": "contains=GOOD"}])
            self.assertEqual(runner.run_task(tid), TASK_WAITING)  # retry 1
            self.assertEqual(runner.run_task(tid), TASK_FAILED)   # retry 2 exhausted
            self.assertEqual(p.calls, 2)
            t = store.get_task(tid)
            self.assertIn("contains:", t.last_error)  # clause id + reason
            self.assertNotIn("bad output", t.last_error)  # no raw echo
            self.assertEqual(store.task_result(tid), [])
            store.close()

    def test_transient_bad_output_then_pass(self):
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["nope", "has GOOD", "done2"])
            runner, store = make_runner(self, os.path.join(d, "a.db"), p)
            tid = runner.submit("g", [
                {"prompt": "s0", "validate": "contains=GOOD"},
                "s1",
            ])
            self.assertEqual(runner.run_task(tid), TASK_WAITING)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.calls, 3)
            cps = store.task_result(tid)
            self.assertEqual(len(cps), 2)
            self.assertEqual(cps[0]["output"], "has GOOD")
            store.close()

    def test_park_on_fail_keeps_output_and_gates(self):
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["bad output", "has GOOD"])
            runner, store = make_runner(
                self, os.path.join(d, "a.db"), p, on_validate_fail="park")
            tid = runner.submit("g", [{"prompt": "s0", "validate": "contains=GOOD"}])
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)
            # Rejected output retained for human inspection.
            cps = store.task_result(tid)
            self.assertEqual(len(cps), 1)
            self.assertEqual(cps[0]["output"], "bad output")
            self.assertIn("validate:", store.get_task(tid).last_error)
            # Human rejects -> step re-runs -> passes -> gate fires again
            # (step is still needs_approval from the park).
            self.assertTrue(store.reject(tid))
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)
            self.assertEqual(store.approve(tid), 1)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.calls, 2)
            self.assertEqual(store.task_result(tid)[0]["output"], "has GOOD")
            store.close()

    def test_validate_retries_cap_fires_in_retry_mode(self):
        """max_validate_retries bounds validation failures independently of
        max_step_attempts — the task cannot loop forever."""
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["bad"] * 10)
            runner, store = make_runner(self, os.path.join(d, "a.db"), p,
                                        max_validate_retries=2,
                                        max_step_attempts=99)
            tid = runner.submit("g", [{"prompt": "s0", "validate": "contains=G"}])
            self.assertEqual(runner.run_task(tid), TASK_WAITING)
            self.assertEqual(runner.run_task(tid), TASK_FAILED)
            self.assertEqual(p.calls, 2)  # capped by validate retries, not 99
            step = store.get_steps(tid)[0]
            self.assertEqual(step["validate_retries"], 2)
            self.assertIn("contains:", step["validate_error"])
            store.close()

    def test_validate_retries_cap_fires_in_park_mode(self):
        """Park mode consumes validate_retries too: after the cap the task
        fails instead of looping approve -> re-validate -> park."""
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["bad"] * 10)
            runner, store = make_runner(
                self, os.path.join(d, "a.db"), p,
                on_validate_fail="park", max_validate_retries=2)
            tid = runner.submit("g", [{"prompt": "s0", "validate": "contains=G"}])
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)  # park 1
            store.approve(tid)   # re-validates -> still bad -> cap hit
            self.assertEqual(runner.run_task(tid), TASK_FAILED)
            step = store.get_steps(tid)[0]
            self.assertEqual(step["validate_retries"], 2)
            self.assertEqual(store.task_result(tid), [])  # checkpoint gone
            store.close()

    def test_status_reports_validation_fields_without_output(self):
        import contextlib
        import io
        import json
        from aicont import cli
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = ScriptedProvider("s", ["bad output SECRETISH"])
            runner, store = make_runner(self, db, p,
                                        max_validate_retries=5)
            tid = runner.submit("g", [{"prompt": "s0", "validate": "contains=G"}])
            runner.run_task(tid)  # -> waiting after invalidate
            store.close()
            buf = io.StringIO()
            args = cli.argparse.Namespace(db=db, task_id=tid)
            with contextlib.redirect_stdout(buf):
                cli.cmd_status(args)
            data = json.loads(buf.getvalue())
            steps = data["steps"]
            self.assertEqual(len(steps), 1)
            self.assertEqual(steps[0]["validate_spec"], "contains=G")
            self.assertEqual(steps[0]["validate_retries"], 1)
            self.assertIn("contains:", steps[0]["validate_error"])
            blob = buf.getvalue()
            self.assertNotIn("bad output SECRETISH", blob)  # no raw echo
            self.assertNotIn('"output"', blob)

    def test_ambiguous_comma_follows_documented_rule(self):
        # Documented rule: a comma continues the value UNLESS the next
        # segment begins with a recognised clause head.
        # "contains=maxlen=10" is ONE clause (no comma at all).
        self.assertIsNone(validate_output("contains=maxlen=10", "see maxlen=10"))
        # "contains=foo,maxlen=10": 'maxlen=10' is a clause head -> the
        # comma TERMINATES the contains value; maxlen then applies.
        reason = validate_output("contains=foo,maxlen=3", "foo bar baz")
        self.assertTrue(reason.startswith("maxlen:"), reason)
        # And a value comma-fold still works when the tail is not a head.
        self.assertIsNone(validate_output("contains=a,b", "has a,b"))

    def test_validator_survives_restart(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            p = ScriptedProvider("s", ["bad", "good output"])
            runner, store = make_runner(self, db, p)
            tid = runner.submit("g", [{"prompt": "s0", "validate": "contains=good"}])
            runner.run_task(tid)  # bad -> waiting
            store.close()
            # Fresh process-equivalent: new store + runner on same file.
            runner2, store2 = make_runner(self, db, p)
            self.assertEqual(runner2.run_task(tid), TASK_DONE)
            self.assertEqual(p.calls, 2)
            store2.close()

    def test_injected_checkpoint_is_revalidated(self):
        """A foreign writer's done-step + checkpoint cannot bypass validation."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            tid = store.create_task("g", [
                {"prompt": "s0", "validate": "contains=GOOD"}, "s1",
            ]).id
            store._conn.execute(
                "UPDATE steps SET status='done', output='injected bad',"
                " provider='manual' WHERE task_id=? AND idx=0", (tid,))
            store._conn.execute(
                "INSERT INTO checkpoints(task_id,step_idx,provider,output,"
                "created_at) VALUES(?,?,?,?,?)",
                (tid, 0, "manual", "injected bad", 0))
            store._conn.commit()
            p = ScriptedProvider("s", ["real GOOD", "s1 out"])
            runner = TaskRunner(store, ProviderRegistry(), RunnerConfig(
                backoff=lambda a: 0.0, provider_attempts=1))
            runner.registry.register(p)
            # First pass invalidates the injected checkpoint -> waiting.
            self.assertEqual(runner.run_task(tid), TASK_WAITING)
            self.assertIsNone(
                store._conn.execute(
                    "SELECT output FROM checkpoints WHERE task_id=? AND step_idx=0",
                    (tid,)).fetchone())
            # Second pass runs the real provider and completes.
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.calls, 2)
            self.assertEqual(store.task_result(tid)[0]["output"], "real GOOD")
            store.close()

    def test_injected_valid_checkpoint_skips_provider(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            tid = store.create_task("g", [
                {"prompt": "s0", "validate": "nonempty"}, "s1",
            ]).id
            store._conn.execute(
                "UPDATE steps SET status='done', output='fine',"
                " provider='manual' WHERE task_id=? AND idx=0", (tid,))
            store._conn.execute(
                "INSERT INTO checkpoints(task_id,step_idx,provider,output,"
                "created_at) VALUES(?,?,?,?,?)", (tid, 0, "manual", "fine", 0))
            store._conn.commit()
            p = ScriptedProvider("s", ["s1 out"])
            runner = TaskRunner(store, ProviderRegistry(), RunnerConfig(
                backoff=lambda a: 0.0, provider_attempts=1))
            runner.registry.register(p)
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.calls, 1)  # only s1 ran
            store.close()

    def test_plain_steps_unaffected(self):
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["o1", "o2", "o3"])
            runner, store = make_runner(self, os.path.join(d, "a.db"), p)
            tid = runner.submit("g", ["s0", "s1"])
            # String steps can't carry validators; dict without validate too.
            tid2 = runner.submit("g2", [{"prompt": "x", "approval": False}])
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(runner.run_task(tid2), TASK_DONE)
            store.close()

    def test_approved_checkpoint_still_validated(self):
        """Human approval does not bypass validation."""
        with tempfile.TemporaryDirectory() as d:
            p = ScriptedProvider("s", ["bad", "approved GOOD"])
            runner, store = make_runner(self, os.path.join(d, "a.db"), p)
            tid = runner.submit("g", [
                {"prompt": "s0", "approval": True, "validate": "contains=GOOD"},
            ])
            self.assertEqual(runner.run_task(tid), TASK_AWAITING)  # approval gate
            store.approve(tid)
            self.assertEqual(runner.run_task(tid), TASK_WAITING)  # validation fails
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.calls, 2)
            store.close()


class TestMigration(unittest.TestCase):
    LEGACY_SCHEMA = """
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

    def test_v04_database_migrates_and_reopens(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "old.db")
            conn = sqlite3.connect(db)
            conn.executescript(self.LEGACY_SCHEMA)
            conn.commit()
            conn.close()
            # Open twice: migration is idempotent.
            store = StateStore(db)
            store.close()
            store = StateStore(db)
            cols = {r[1] for r in store._conn.execute("PRAGMA table_info(steps)")}
            self.assertIn("validate_spec", cols)
            self.assertIn("validate_retries", cols)
            tid = store.create_task("g", [
                {"prompt": "s0", "validate": "nonempty"}, "plain",
            ]).id
            steps = store.get_steps(tid)
            self.assertEqual(steps[0]["validate_spec"], "nonempty")
            self.assertEqual(steps[0]["validate_retries"], 0)
            self.assertEqual(steps[1]["validate_spec"], "")
            store.close()


if __name__ == "__main__":
    unittest.main()
