"""Regression checks for the Gemini review, using disposable databases."""
from contextlib import closing, redirect_stdout
import io
import json
from pathlib import Path
import tempfile
import time
import unittest

from aicont import cli
from aicont.state import Fence, StateStore


class TestAuditFixes(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.db = Path(directory.name) / "audit.db"

    def test_terminal_update_releases_lease_in_same_statement(self):
        with closing(StateStore(self.db)) as store:
            # A second UPDATE in the same transaction would escape a reopen-only test.
            store._conn.execute("""
                CREATE TEMP TRIGGER check_terminal_lease AFTER UPDATE OF status ON tasks
                WHEN NEW.status IN ('done', 'failed')
                     AND (NEW.lease_owner IS NOT NULL OR NEW.lease_expires_at IS NOT NULL)
                BEGIN SELECT RAISE(ABORT, 'terminal task still leased'); END
            """)
            for status in ("done", "failed"):
                tid = store.create_task("example", ["step"]).id
                fence = Fence(tid, "worker", store.claim(tid, "worker", 60))
                if status == "done":
                    store.set_done(tid, fence)
                else:
                    store.set_failed(tid, "example failure", fence)
                with closing(StateStore(self.db)) as reader:
                    task = reader.get_task(tid)
                    self.assertEqual(task.status, status)
                    self.assertIsNone(task.lease_owner)
                    self.assertIsNone(task.lease_expires_at)

    def test_first_cooldown_survives_restart_without_charging_a_call(self):
        until = time.time() + 120
        with closing(StateStore(self.db)) as store:
            store.block_provider("new", until)
            store.block_provider("new", until - 60, quota=False)
        with closing(StateStore(self.db)) as store:
            tid = store.create_task("example", ["step"]).id
            fence = Fence(tid, "worker", store.claim(tid, "worker", 60))
            self.assertEqual(store.reserve_call("new", 1, fence), until)
            row, = store.usage()
            self.assertEqual((row["calls"], row["quota_hits"]), (0, 1))

    def test_status_unknown_task_returns_json(self):
        output = io.StringIO()
        with redirect_stdout(output):
            result = cli.main(["status", "--db", str(self.db), "unknown", "--children"])
        self.assertEqual(result, 1)
        self.assertEqual(json.loads(output.getvalue()), {"error": "not found"})
