"""Numbered-migration tests: version detection, forward migration,
idempotent re-open, failure rollback, newer-version guard, schema CLI.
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

import aicont.state as st
from aicont import cli
from aicont.state import (
    CURRENT_SCHEMA_VERSION, MIGRATIONS, StateStore, TASK_COLUMNS,
    STEP_COLUMNS, detect_schema_version, schema_status,
)

BASE_TASK_COLS = [
    "id TEXT PRIMARY KEY", "goal TEXT NOT NULL",
    "status TEXT NOT NULL DEFAULT 'pending'",
    "current_step INTEGER NOT NULL DEFAULT 0",
    "attempts INTEGER NOT NULL DEFAULT 0",
    "next_retry_at REAL NOT NULL DEFAULT 0",
    "last_error TEXT", "created_at REAL NOT NULL",
    "updated_at REAL NOT NULL",
]
BASE_STEP_COLS = [
    "task_id TEXT NOT NULL", "idx INTEGER NOT NULL",
    "prompt TEXT NOT NULL", "output TEXT", "provider TEXT",
    "status TEXT NOT NULL DEFAULT 'pending'",
    "attempts INTEGER NOT NULL DEFAULT 0",
]


def _cols(source, names):
    return [f"{n} {source[n]}" for n in names]


def make_db(path, task_extra=(), step_extra=(), with_profiles=False):
    """Build a pre-versioning database at an arbitrary column level."""
    conn = sqlite3.connect(path)
    conn.execute(
        "CREATE TABLE tasks (" + ", ".join(
            BASE_TASK_COLS + _cols(TASK_COLUMNS, task_extra)) + ")")
    conn.execute(
        "CREATE TABLE steps (" + ", ".join(
            BASE_STEP_COLS + _cols(STEP_COLUMNS, step_extra)
            + ["PRIMARY KEY (task_id, idx)"]) + ")")
    conn.execute(
        "CREATE TABLE checkpoints (task_id TEXT NOT NULL,"
        " step_idx INTEGER NOT NULL, provider TEXT NOT NULL,"
        " output TEXT NOT NULL, created_at REAL NOT NULL,"
        " PRIMARY KEY (task_id, step_idx))")
    conn.execute(
        "CREATE TABLE run_events (seq INTEGER PRIMARY KEY,"
        " task_id TEXT NOT NULL, step_idx INTEGER NOT NULL,"
        " provider TEXT NOT NULL, outcome TEXT NOT NULL,"
        " recorded REAL NOT NULL)")
    conn.execute(
        "CREATE TABLE provider_usage (provider TEXT PRIMARY KEY,"
        " day INTEGER NOT NULL, calls INTEGER NOT NULL,"
        " blocked_until REAL NOT NULL DEFAULT 0,"
        " quota_hits INTEGER NOT NULL DEFAULT 0)")
    if with_profiles:
        conn.execute(
            "CREATE TABLE profiles (role TEXT PRIMARY KEY, route TEXT,"
            " validate_spec TEXT, max_validate_retries INTEGER,"
            " notes TEXT)")
    conn.execute(
        "INSERT INTO tasks (id, goal, status, created_at, updated_at)"
        " VALUES ('t1', 'keepme', 'pending', 1, 1)")
    conn.execute(
        "INSERT INTO steps (task_id, idx, prompt) VALUES ('t1', 0, 's')")
    conn.commit()
    conn.close()


V1_TASK = ("lease_owner", "lease_epoch", "lease_expires_at", "route",
           "context", "handoff_to", "complexity")
V2_STEP = ("needs_approval", "approved")
V3_STEP = ("validate_spec", "validate_retries", "validate_error")
V4_TASK = ("contended_count",)
V5_STEP = ("depends_on",)
V6_TASK = ("role",)
V7_TASK = ("parent_id",)
V7_STEP = ("is_join",)

ALL_TASK = tuple(TASK_COLUMNS)
ALL_STEP = tuple(STEP_COLUMNS)


class TestMigrationRunner(unittest.TestCase):
    def test_fresh_db_at_latest_version(self):
        with tempfile.TemporaryDirectory() as d:
            store = StateStore(os.path.join(d, "a.db"))
            self.addCleanup(store.close)
            row = store._conn.execute(
                "SELECT value FROM meta WHERE key='schema_version'"
            ).fetchone()
            self.assertEqual(int(row[0]), CURRENT_SCHEMA_VERSION)
            tcols = {r[1] for r in store._conn.execute(
                "PRAGMA table_info(tasks)")}
            scols = {r[1] for r in store._conn.execute(
                "PRAGMA table_info(steps)")}
            self.assertTrue(set(TASK_COLUMNS) <= tcols)
            self.assertTrue(set(STEP_COLUMNS) <= scols)
            store.close()

    def test_unstamped_current_shape_detected_and_stamped(self):
        """A v0.10-shaped DB (all columns, no meta) opens unchanged."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            make_db(db, task_extra=ALL_TASK, step_extra=ALL_STEP,
                    with_profiles=True)
            conn = sqlite3.connect(db)
            self.assertEqual(detect_schema_version(conn),
                             CURRENT_SCHEMA_VERSION)
            conn.close()
            store = StateStore(db)
            self.addCleanup(store.close)
            row = store._conn.execute(
                "SELECT value FROM meta WHERE key='schema_version'"
            ).fetchone()
            self.assertEqual(int(row[0]), CURRENT_SCHEMA_VERSION)
            # No data loss.
            self.assertEqual(store.get_task("t1").goal, "keepme")
            store.close()

    def test_historical_shapes_detect_and_migrate(self):
        cases = [
            # (label, expected detected, task cols, step cols, profiles)
            ("v0.1", 0, (), (), False),
            ("v0.4", 2, V1_TASK, V2_STEP, False),
            ("v0.5/0.6", 3, V1_TASK, V2_STEP + V3_STEP, False),
            ("v0.7", 5, V1_TASK + V4_TASK, V2_STEP + V3_STEP + V5_STEP,
             False),
        ]
        for label, expected, tcols, scols, prof in cases:
            with self.subTest(shape=label), tempfile.TemporaryDirectory() as d:
                db = os.path.join(d, "a.db")
                make_db(db, task_extra=tcols, step_extra=scols,
                        with_profiles=prof)
                conn = sqlite3.connect(db)
                self.assertEqual(detect_schema_version(conn), expected)
                conn.close()
                store = StateStore(db)
                self.addCleanup(store.close)
                row = store._conn.execute(
                    "SELECT value FROM meta WHERE key='schema_version'"
                ).fetchone()
                self.assertEqual(int(row[0]), CURRENT_SCHEMA_VERSION)
                tcols_now = {r[1] for r in store._conn.execute(
                    "PRAGMA table_info(tasks)")}
                scols_now = {r[1] for r in store._conn.execute(
                    "PRAGMA table_info(steps)")}
                self.assertTrue(set(TASK_COLUMNS) <= tcols_now)
                self.assertTrue(set(STEP_COLUMNS) <= scols_now)
                self.assertEqual(store.get_task("t1").goal, "keepme")
                store.close()

    def test_second_open_runs_zero_migrations(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            make_db(db)  # v0.1 shape
            calls = []
            orig = st.MIGRATIONS
            st.MIGRATIONS = [
                (v, n, s, (lambda a, f=f, v=v:
                           (calls.append(v), f(a))[1]))
                for v, n, s, f in orig
            ]
            try:
                store = StateStore(db)
                store.close()
                self.assertEqual(calls, list(range(1, CURRENT_SCHEMA_VERSION + 1)))
                calls.clear()
                store = StateStore(db)   # second open: stamped at 7
                store.close()
                self.assertEqual(calls, [])
            finally:
                st.MIGRATIONS = orig

    def test_failed_migration_rolls_back(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)  # fresh, stamped at latest
            store.close()

            def broken(conn):
                conn.execute(
                    "ALTER TABLE tasks ADD COLUMN half_migrated TEXT")
                raise RuntimeError("boom")

            orig = st.MIGRATIONS
            st.MIGRATIONS = orig + [
                (CURRENT_SCHEMA_VERSION + 1, "broken", (), broken)]
            try:
                with self.assertRaises(RuntimeError):
                    StateStore(db)
            finally:
                st.MIGRATIONS = orig
            # Version unchanged; no partial column committed.
            conn = sqlite3.connect(db)
            row = conn.execute(
                "SELECT value FROM meta WHERE key='schema_version'"
            ).fetchone()
            self.assertEqual(int(row[0]), CURRENT_SCHEMA_VERSION)
            cols = {r[1] for r in conn.execute("PRAGMA table_info(tasks)")}
            self.assertNotIn("half_migrated", cols)
            conn.close()
            # And the DB still opens fine afterwards.
            store = StateStore(db)
            self.addCleanup(store.close)
            store.close()

    def test_newer_version_refused(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "a.db")
            store = StateStore(db)
            store.close()
            conn = sqlite3.connect(db)
            conn.execute(
                "UPDATE meta SET value=? WHERE key='schema_version'",
                (str(CURRENT_SCHEMA_VERSION + 1),))
            conn.commit()
            conn.close()
            with self.assertRaises(ValueError) as ctx:
                StateStore(db)
            self.assertIn("newer than this build supports",
                          str(ctx.exception))
            self.assertIn(str(CURRENT_SCHEMA_VERSION + 1),
                          str(ctx.exception))

    def test_schema_subcommand_reports_pending(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "old.db")
            make_db(db)  # v0.1 shape
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["schema", "--db", db])
            self.assertEqual(rc, 0)
            info = json.loads(buf.getvalue())
            self.assertEqual(info["detected_version"], 0)
            self.assertEqual(info["current"], CURRENT_SCHEMA_VERSION)
            self.assertEqual(len(info["pending"]), len(MIGRATIONS))
            # --apply migrates deliberately; afterwards nothing pending.
            with contextlib.redirect_stdout(buf := io.StringIO()):
                rc = cli.main(["schema", "--db", db, "--apply"])
            self.assertEqual(rc, 0)
            info = json.loads(buf.getvalue())
            self.assertEqual(info["pending"], [])
            self.assertEqual(info["schema_version"],
                             CURRENT_SCHEMA_VERSION)

    def test_schema_subcommand_fresh_path(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "new.db")
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = cli.main(["schema", "--db", db])
            self.assertEqual(rc, 0)
            info = json.loads(buf.getvalue())
            self.assertIn("no database file yet", info["note"])


if __name__ == "__main__":
    unittest.main()
