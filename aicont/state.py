"""AI-Continuity: durable task/checkpoint state.

Stdlib-only SQLite persistence. A "task" is a goal plus an ordered list of
steps. Each completed step is checkpointed so a restarted process can resume
mid-task without redoing finished work.

Cross-process coordination:
  - `claim()` atomically leases a task to an owner for a bounded TTL.
  - Every lease claim increments `lease_epoch`, a fencing token. All
    task/step mutations require the current (owner, epoch) pair, so a stale
    runner that lost its lease cannot commit checkpoints or status changes.
  - Expired leases are reclaimable by any owner (crash recovery).

Concurrency note: claims give at-most-one *active writer* per task, but
step execution is at-least-once — a runner may crash after a provider call
but before checkpointing, so an external side effect inside a step could
repeat. This layer does NOT claim exactly-once execution of side effects.

Privacy note: step prompts and checkpoint outputs are stored as PLAINTEXT
in this database. Provider error details are deliberately NOT persisted —
only the provider name and error kind. Do not put secrets or sensitive
project data into tasks.

No secrets are stored here by design; provider credentials, if ever added,
must live outside this database.
"""

from __future__ import annotations

import json
import re
import sqlite3
import time
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Optional

from .validate import canonical_spec, validate_output

SCHEMA = """
CREATE TABLE IF NOT EXISTS tasks (
    id               TEXT PRIMARY KEY,
    goal             TEXT NOT NULL,
    status           TEXT NOT NULL DEFAULT 'pending',
    -- pending | running | waiting | done | failed | awaiting_approval | handoff
    current_step     INTEGER NOT NULL DEFAULT 0,
    attempts         INTEGER NOT NULL DEFAULT 0,
    next_retry_at    REAL NOT NULL DEFAULT 0,
    last_error       TEXT,
    created_at       REAL NOT NULL,
    updated_at       REAL NOT NULL,
    lease_owner      TEXT,
    lease_epoch      INTEGER NOT NULL DEFAULT 0,
    lease_expires_at REAL,
    route            TEXT NOT NULL DEFAULT 'legacy',
    context          TEXT NOT NULL DEFAULT '',
    handoff_to       TEXT,
    complexity       TEXT NOT NULL DEFAULT 'simple',
    contended_count  INTEGER NOT NULL DEFAULT 0,
    role             TEXT,
    parent_id        TEXT
);

CREATE TABLE IF NOT EXISTS steps (
    task_id          TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
    idx              INTEGER NOT NULL,
    prompt           TEXT NOT NULL,
    output           TEXT,
    provider         TEXT,
    status           TEXT NOT NULL DEFAULT 'pending',  -- pending | done | failed | skipped
    attempts         INTEGER NOT NULL DEFAULT 0,
    needs_approval   INTEGER NOT NULL DEFAULT 0,
    approved         INTEGER NOT NULL DEFAULT 0,
    validate_spec    TEXT NOT NULL DEFAULT '',
    validate_retries INTEGER NOT NULL DEFAULT 0,
    validate_error   TEXT,
    depends_on       TEXT,
    is_join          INTEGER NOT NULL DEFAULT 0,
    via              TEXT,
    PRIMARY KEY (task_id, idx)
);

CREATE TABLE IF NOT EXISTS checkpoints (
    task_id    TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
    step_idx   INTEGER NOT NULL,
    provider   TEXT NOT NULL,
    output     TEXT NOT NULL,
    created_at REAL NOT NULL,
    PRIMARY KEY (task_id, step_idx)
);

CREATE INDEX IF NOT EXISTS idx_tasks_status ON tasks(status, next_retry_at);
CREATE TABLE IF NOT EXISTS run_events (
    seq INTEGER PRIMARY KEY,
    task_id TEXT NOT NULL,
    step_idx INTEGER NOT NULL,
    provider TEXT NOT NULL,
    outcome TEXT NOT NULL,
    recorded REAL NOT NULL
);
CREATE TABLE IF NOT EXISTS provider_usage (
    provider TEXT PRIMARY KEY,
    day INTEGER NOT NULL,
    calls INTEGER NOT NULL,
    blocked_until REAL NOT NULL DEFAULT 0,
    quota_hits INTEGER NOT NULL DEFAULT 0
);

-- Role -> submit/run defaults for worker profiles. Empty is normal;
-- a profile is a convenience, never a lock (CLI flags always win).
CREATE TABLE IF NOT EXISTS profiles (
    role                  TEXT PRIMARY KEY,
    route                 TEXT,
    validate_spec         TEXT,
    max_validate_retries  INTEGER,
    notes                 TEXT
);

-- Schema bookkeeping: meta.schema_version is the stamped level.
CREATE TABLE IF NOT EXISTS meta (
    key   TEXT PRIMARY KEY,
    value TEXT
);
"""

# Column DDL applied by the numbered migrations below (and inlined in
# SCHEMA for fresh databases). Kept as the single source of column
# definitions so CREATE TABLE and ALTER TABLE never drift apart.
TASK_COLUMNS = {
    "lease_owner": "TEXT",
    "lease_epoch": "INTEGER NOT NULL DEFAULT 0",
    "lease_expires_at": "REAL",
    "route": "TEXT NOT NULL DEFAULT 'legacy'",
    "context": "TEXT NOT NULL DEFAULT ''",
    "handoff_to": "TEXT",
    "complexity": "TEXT NOT NULL DEFAULT 'simple'",
    "contended_count": "INTEGER NOT NULL DEFAULT 0",
    "role": "TEXT",
    "parent_id": "TEXT",
}

# Worker role names: lowercase slug, 1..32 chars. NULL role = anyone.
ROLE_RE = re.compile(r"[a-z0-9_-]{1,32}")


def valid_role(role: Optional[str]) -> bool:
    return bool(role) and ROLE_RE.fullmatch(role) is not None

TASK_PENDING = "pending"
TASK_RUNNING = "running"
TASK_WAITING = "waiting"
TASK_DONE = "done"
TASK_FAILED = "failed"
TASK_HANDOFF = "handoff"
TASK_AWAITING = "awaiting_approval"
CLAIMABLE_STATUSES = (TASK_PENDING, TASK_WAITING, TASK_RUNNING)

STEP_PENDING = "pending"
STEP_DONE = "done"
STEP_FAILED = "failed"
STEP_SKIPPED = "skipped"

# Column DDL applied by the numbered migrations below (see TASK_COLUMNS).
STEP_COLUMNS = {
    "needs_approval": "INTEGER NOT NULL DEFAULT 0",
    "approved": "INTEGER NOT NULL DEFAULT 0",
    "validate_spec": "TEXT NOT NULL DEFAULT ''",
    "validate_retries": "INTEGER NOT NULL DEFAULT 0",
    "validate_error": "TEXT",
    "depends_on": "TEXT",
    "is_join": "INTEGER NOT NULL DEFAULT 0",
    "via": "TEXT",
}


# -- numbered migrations -------------------------------------------------
#
# Ordered (version, name, signature, apply). Each apply is idempotent and
# runs inside one transaction together with the schema_version bump, so
# a failure rolls back cleanly. The signature describes what a database
# at that version contains; it is used only to *detect* the starting
# version of databases that predate meta stamping — never to skip work
# on a stamped database.
#
# Version map (release that introduced the shape):
#   v1  leases/routing/context columns      (pre-v0.4)
#   v2  approval-gate step columns          (v0.4.0)
#   v3  output-validation step columns      (v0.5.x)
#   v4  contention metric column            (v0.6.0)
#   v5  dependency-gating column            (v0.7.0)
#   v6  role column + profiles table        (v0.8.0)
#   v7  fan-out parent_id + is_join         (v0.9.0)


def _add_column(conn: sqlite3.Connection, table: str, name: str,
                ddl: str) -> None:
    cols = {r[1] for r in conn.execute(f"PRAGMA table_info({table})")}
    if name not in cols:
        conn.execute(f"ALTER TABLE {table} ADD COLUMN {name} {ddl}")


def _apply_columns(table: str, names: tuple):
    def apply(conn: sqlite3.Connection) -> None:
        source = TASK_COLUMNS if table == "tasks" else STEP_COLUMNS
        for name in names:
            _add_column(conn, table, name, source[name])
    return apply


def _apply_v6_profiles(conn: sqlite3.Connection) -> None:
    _add_column(conn, "tasks", "role", TASK_COLUMNS["role"])
    conn.execute(
        "CREATE TABLE IF NOT EXISTS profiles ("
        " role TEXT PRIMARY KEY, route TEXT, validate_spec TEXT,"
        " max_validate_retries INTEGER, notes TEXT)"
    )


def _apply_v7_fanout(conn: sqlite3.Connection) -> None:
    _add_column(conn, "tasks", "parent_id", TASK_COLUMNS["parent_id"])
    _add_column(conn, "steps", "is_join", STEP_COLUMNS["is_join"])


_M1 = ("lease_owner", "lease_epoch", "lease_expires_at", "route",
       "context", "handoff_to", "complexity")
_M2 = ("needs_approval", "approved")
_M3 = ("validate_spec", "validate_retries", "validate_error")

MIGRATIONS = [
    (1, "lease-and-routing-columns",
     tuple(("column", "tasks", c) for c in _M1),
     _apply_columns("tasks", _M1)),
    (2, "approval-gates",
     tuple(("column", "steps", c) for c in _M2),
     _apply_columns("steps", _M2)),
    (3, "output-validation",
     tuple(("column", "steps", c) for c in _M3),
     _apply_columns("steps", _M3)),
    (4, "contention-metrics",
     (("column", "tasks", "contended_count"),),
     _apply_columns("tasks", ("contended_count",))),
    (5, "dependency-gating",
     (("column", "steps", "depends_on"),),
     _apply_columns("steps", ("depends_on",))),
    (6, "roles-and-profiles",
     (("column", "tasks", "role"), ("table", "profiles")),
     _apply_v6_profiles),
    (7, "fan-out-joins",
     (("column", "tasks", "parent_id"), ("column", "steps", "is_join")),
     _apply_v7_fanout),
    (8, "step-provider",
     (("column", "steps", "via"),),
     _apply_columns("steps", ("via",))),
]

CURRENT_SCHEMA_VERSION = MIGRATIONS[-1][0]


def _signature_present(conn: sqlite3.Connection, sig) -> bool:
    for probe in sig:
        if probe[0] == "column":
            _, table, name = probe
            cols = {r[1] for r in conn.execute(
                f"PRAGMA table_info({table})")}
            if name not in cols:
                return False
        else:
            _, tname = probe
            row = conn.execute(
                "SELECT 1 FROM sqlite_master WHERE type = 'table'"
                " AND name = ?", (tname,)).fetchone()
            if row is None:
                return False
    return True


def detect_schema_version(conn: sqlite3.Connection) -> int:
    """Highest migration whose signature is fully present, scanning
    forward and stopping at the first gap. Used only for databases
    that predate meta.schema_version stamping."""
    version = 0
    for v, _name, sig, _apply in MIGRATIONS:
        if _signature_present(conn, sig):
            version = v
        else:
            break
    return version


def schema_status(db_path) -> dict:
    """Read-only view for the `schema` CLI: stamped (or detected)
    version, the build's CURRENT_SCHEMA_VERSION, and pending
    migrations — without opening a StateStore, so nothing migrates."""
    conn = sqlite3.connect(str(db_path))
    try:
        has_meta = conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type = 'table'"
            " AND name = 'meta'"
        ).fetchone()
        stored = None
        if has_meta:
            row = conn.execute(
                "SELECT value FROM meta WHERE key = 'schema_version'"
            ).fetchone()
            stored = int(row[0]) if row else None
        detected = detect_schema_version(conn)
        effective = stored if stored is not None else detected
        return {
            "schema_version": effective,
            "detected_version": detected,
            "stamped": stored is not None,
            "current": CURRENT_SCHEMA_VERSION,
            "pending": [name for v, name, _s, _a in MIGRATIONS
                        if v > effective],
        }
    finally:
        conn.close()


class LeaseLostError(Exception):
    """Raised when a fenced mutation finds the lease was taken over."""


@dataclass(frozen=True)
class Fence:
    """Fencing token: mutations are only accepted from the current owner."""

    task_id: str
    owner: str
    epoch: int


@dataclass
class Task:
    id: str
    goal: str
    status: str = TASK_PENDING
    current_step: int = 0
    attempts: int = 0
    next_retry_at: float = 0.0
    last_error: Optional[str] = None
    created_at: float = field(default_factory=time.time)
    updated_at: float = field(default_factory=time.time)
    lease_owner: Optional[str] = None
    lease_epoch: int = 0
    lease_expires_at: Optional[float] = None
    route: str = "legacy"
    context: str = ""
    handoff_to: Optional[str] = None
    complexity: str = "simple"
    contended_count: int = 0
    role: Optional[str] = None
    parent_id: Optional[str] = None


class StateStore:
    """Durable task + checkpoint store backed by SQLite."""

    def __init__(self, db_path: str | Path):
        self.db_path = str(db_path)
        if self.db_path != ":memory:":
            Path(self.db_path).parent.mkdir(parents=True, exist_ok=True)
        self._conn = sqlite3.connect(self.db_path, check_same_thread=False)
        self._conn.row_factory = sqlite3.Row
        self._conn.create_function("wall_now", 0, time.time)
        self._conn.execute("PRAGMA journal_mode=WAL")
        self._conn.execute("PRAGMA foreign_keys=ON")
        self._conn.executescript(SCHEMA)
        try:
            self._migrate()
        except Exception:
            self._conn.close()
            raise

    def _set_schema_version(self, version: int) -> None:
        self._conn.execute(
            "INSERT OR REPLACE INTO meta (key, value)"
            " VALUES ('schema_version', ?)",
            (str(version),),
        )

    def _migrate(self) -> None:
        """Bring the database to CURRENT_SCHEMA_VERSION.

        Stamped databases trust meta.schema_version; unstamped
        (pre-versioning) databases are detected by column/table
        signatures. Each pending migration — DDL plus version bump —
        commits in its own transaction, so a failure leaves the DB at
        the last good version with no partial columns."""
        row = self._conn.execute(
            "SELECT value FROM meta WHERE key = 'schema_version'"
        ).fetchone()
        if row is not None:
            stored = int(row["value"])
            if stored > CURRENT_SCHEMA_VERSION:
                raise ValueError(
                    f"database schema version {stored} is newer than this "
                    f"build supports ({CURRENT_SCHEMA_VERSION}); "
                    "upgrade aicont"
                )
            start = stored
        else:
            start = detect_schema_version(self._conn)
            with self._conn:
                self._set_schema_version(start)
        for version, _name, _sig, apply in MIGRATIONS:
            if version <= start:
                continue
            # Explicit BEGIN: sqlite3's implicit transaction handling
            # would otherwise auto-commit before each ALTER TABLE, so a
            # `with conn:` block alone cannot roll DDL back. BEGIN
            # IMMEDIATE makes DDL + the version bump one transaction.
            self._conn.execute("BEGIN IMMEDIATE")
            try:
                apply(self._conn)
                self._set_schema_version(version)
            except Exception:
                self._conn.execute("ROLLBACK")
                raise
            self._conn.execute("COMMIT")

    def close(self) -> None:
        self._conn.close()

    def reserve_call(self, provider: str, limit: Optional[int], fence: Fence) -> float:
        """Pre-charge an attempt under the write lock. Return 0 or next eligible time."""
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            now = time.time()
            if not self.lease_valid(fence.task_id, fence.owner, fence.epoch, now):
                raise LeaseLostError("cannot reserve call after lease expiry")
            day = int(now // 86400)
            row = self._conn.execute(
                "SELECT * FROM provider_usage WHERE provider=?", (provider,)
            ).fetchone()
            calls = row["calls"] if row and row["day"] == day else 0
            reset = (day + 1) * 86400 if limit is not None and calls >= limit else 0
            until = max(row["blocked_until"] if row else 0, reset)
            if until > now:
                return until
            self._conn.execute(
                "INSERT INTO provider_usage(provider,day,calls) VALUES (?,?,?)"
                " ON CONFLICT(provider) DO UPDATE SET day=excluded.day,calls=excluded.calls",
                (provider, day, calls + 1),
            )
            return 0

    def event(self, tid, idx, provider, outcome):
        with self._conn:
            self._conn.execute("INSERT INTO run_events(task_id,step_idx,provider,outcome,recorded)"
                               " VALUES (?,?,?,?,?)", (tid, idx, provider, outcome, time.time()))

    def events(self, limit=100):
        return [dict(r) for r in self._conn.execute(
            "SELECT * FROM run_events ORDER BY seq DESC LIMIT ?", (limit,))]

    def block_provider(self, provider: str, until: float, *, quota=True) -> None:
        # Independent of the task lease. A late 429 still applies to other tasks.
        with self._conn:
            self._conn.execute(
                "INSERT INTO provider_usage(provider, day, calls, blocked_until, quota_hits)"
                " VALUES (?, ?, 0, ?, ?)"
                " ON CONFLICT(provider) DO UPDATE SET"
                " blocked_until = max(blocked_until, excluded.blocked_until),"
                " quota_hits = quota_hits + excluded.quota_hits",
                (provider, int(time.time() // 86400), until, int(quota)),
            )

    def note_contention(self, task_id: str) -> None:
        """Record a lost claim race. Atomic increment — safe under
        concurrent runners; a metric, not fenced state."""
        with self._conn:
            self._conn.execute(
                "UPDATE tasks SET contended_count = contended_count + 1,"
                " updated_at = ? WHERE id = ?",
                (time.time(), task_id),
            )

    def contention_stats(self) -> dict[str, int]:
        """Total CONTENDED results and number of tasks that saw any."""
        row = self._conn.execute(
            "SELECT COALESCE(SUM(contended_count), 0),"
            " COALESCE(SUM(CASE WHEN contended_count > 0 THEN 1 ELSE 0 END), 0)"
            " FROM tasks"
        ).fetchone()
        return {"contention_count": int(row[0]), "tasks_contended": int(row[1])}

    def usage(self) -> list[dict[str, Any]]:
        return [dict(r) for r in self._conn.execute(
            "SELECT * FROM provider_usage ORDER BY provider"
        )]

    # -- worker profiles -------------------------------------------------

    def set_profile(
        self,
        role: str,
        *,
        route: Optional[str] = None,
        validate_spec: Optional[str] = None,
        max_validate_retries: Optional[int] = None,
        notes: Optional[str] = None,
    ) -> dict[str, Any]:
        """Upsert a role profile. None leaves an existing field unchanged
        (and stores NULL on insert); there is no unset — delete + set to
        clear a field."""
        if not valid_role(role):
            raise ValueError("invalid role (lowercase [a-z0-9_-], 1-32 chars)")
        if route is not None and route not in ("legacy", "simulate", "local", "public"):
            raise ValueError("invalid route")
        if max_validate_retries is not None and max_validate_retries < 1:
            raise ValueError("max_validate_retries must be >= 1")
        existing = self.get_profile(role) or {}
        merged = {
            "role": role,
            "route": route if route is not None else existing.get("route"),
            "validate_spec": (
                validate_spec if validate_spec is not None
                else existing.get("validate_spec")
            ),
            "max_validate_retries": (
                max_validate_retries if max_validate_retries is not None
                else existing.get("max_validate_retries")
            ),
            "notes": notes if notes is not None else existing.get("notes"),
        }
        with self._conn:
            self._conn.execute(
                "INSERT OR REPLACE INTO profiles"
                " (role, route, validate_spec, max_validate_retries, notes)"
                " VALUES (?, ?, ?, ?, ?)",
                (merged["role"], merged["route"], merged["validate_spec"],
                 merged["max_validate_retries"], merged["notes"]),
            )
        return merged

    def get_profile(self, role: str) -> Optional[dict[str, Any]]:
        row = self._conn.execute(
            "SELECT * FROM profiles WHERE role = ?", (role,)
        ).fetchone()
        return dict(row) if row else None

    def list_profiles(self) -> list[dict[str, Any]]:
        return [dict(r) for r in self._conn.execute(
            "SELECT * FROM profiles ORDER BY role"
        )]

    def delete_profile(self, role: str) -> bool:
        with self._conn:
            cur = self._conn.execute(
                "DELETE FROM profiles WHERE role = ?", (role,)
            )
        return cur.rowcount == 1

    # -- leasing ---------------------------------------------------------

    def claim(
        self,
        task_id: str,
        owner: str,
        lease_secs: float,
        now: Optional[float] = None,
        *, due_only: bool = False,
    ) -> Optional[int]:
        """Atomically lease a task. Returns the new fencing epoch, or None
        if the task is done/failed or currently leased by someone else."""
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            now = now if now is not None else time.time()
            expires = now + lease_secs
            cur = self._conn.execute(
                "UPDATE tasks SET lease_owner = ?,"
                " lease_epoch = lease_epoch + 1, lease_expires_at = ?,"
                " updated_at = ?"
                " WHERE id = ? AND status IN (?, ?, ?)"
                " AND (? = 0 OR status = 'running' OR next_retry_at <= ?)"
                " AND (lease_expires_at IS NULL OR lease_expires_at <= ?)",
                (
                    owner,
                    expires,
                    now,
                    task_id,
                    *CLAIMABLE_STATUSES,
                    due_only,
                    now,
                    now,
                ),
            )
            if cur.rowcount != 1:
                return None
            row = self._conn.execute(
                "SELECT lease_epoch FROM tasks WHERE id = ?", (task_id,)
            ).fetchone()
            return int(row["lease_epoch"]) if row else None

    def renew_lease(
        self, task_id: str, owner: str, epoch: int, lease_secs: float
    ) -> bool:
        """Extend the lease. False if the fence no longer matches."""
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            now = time.time()
            cur = self._conn.execute(
                "UPDATE tasks SET lease_expires_at = ?, updated_at = ?"
                " WHERE id = ? AND lease_owner = ? AND lease_epoch = ?"
                " AND lease_expires_at > ?",
                (now + lease_secs, now, task_id, owner, epoch, now),
            )
            return cur.rowcount == 1

    def release_lease(self, task_id: str, owner: str, epoch: int) -> None:
        """Drop the lease on terminal states (best-effort, fenced)."""
        self._conn.execute(
            "UPDATE tasks SET lease_owner = NULL, lease_expires_at = NULL"
            " WHERE id = ? AND lease_owner = ? AND lease_epoch = ?",
            (task_id, owner, epoch),
        )
        self._conn.commit()

    def lease_valid(
        self,
        task_id: str,
        owner: str,
        epoch: int,
        now: Optional[float] = None,
    ) -> bool:
        """True only while the lease is held AND unexpired."""
        now = now if now is not None else time.time()
        row = self._conn.execute(
            "SELECT 1 FROM tasks WHERE id = ? AND lease_owner = ?"
            " AND lease_epoch = ? AND lease_expires_at > ? LIMIT 1",
            (task_id, owner, epoch, now),
        ).fetchone()
        return row is not None

    # -- fenced mutation helpers -----------------------------------------

    def _fence_sql(self, fence: Optional[Fence]) -> tuple[str, tuple]:
        """Fence = matching owner+epoch AND an unexpired lease.

        Every runner mutation goes through this, so a stale owner — or a
        live owner whose lease has lapsed — cannot commit anything, even
        before a replacement has claimed the task."""
        if fence is None:
            return "", ()
        return (
            " AND lease_owner = ? AND lease_epoch = ?"
            " AND lease_expires_at > wall_now() AND id = ?",
            (fence.owner, fence.epoch, fence.task_id),
        )

    def _check_fence(self, cur: sqlite3.Cursor) -> None:
        if cur.rowcount != 1:
            raise LeaseLostError("lease lost or fenced out")

    # -- tasks ---------------------------------------------------------

    def create_task(self, goal: str, steps: list, *, route: str = "legacy",
                    context: str = "", complexity: str = "simple",
                    role: Optional[str] = None,
                    parent_id: Optional[str] = None) -> Task:
        if complexity not in ("simple", "complex"):
            raise ValueError("invalid complexity")
        if route not in ("legacy", "simulate", "local", "public") or (context and route != "local"):
            raise ValueError("invalid route or context policy")
        if role is not None and not valid_role(role):
            raise ValueError("invalid role (lowercase [a-z0-9_-], 1-32 chars)")
        if parent_id is not None:
            if self.get_task(parent_id) is None:
                raise ValueError("parent task not found")
            # Defensive: the existing ancestor chain must be acyclic.
            # (A brand-new task id cannot appear in it, so no reparent
            # cycle is reachable through this API.)
            seen = set()
            cur: Optional[str] = parent_id
            while cur is not None:
                if cur in seen:
                    raise ValueError("parent chain contains a cycle")
                seen.add(cur)
                row = self._conn.execute(
                    "SELECT parent_id FROM tasks WHERE id = ?", (cur,)
                ).fetchone()
                cur = row["parent_id"] if row else None
        task_id = uuid.uuid4().hex[:16]
        now = time.time()
        with self._conn:
            self._conn.execute(
                "INSERT INTO tasks (id, goal, status, created_at, updated_at, route, context, complexity, role, parent_id)"
                " VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                (task_id, goal, TASK_PENDING, now, now, route, context, complexity, role, parent_id),
            )
            for idx, item in enumerate(steps):
                # Steps may be plain prompt strings or dicts:
                #   {"prompt": "...", "approval": True,
                #    "validate": "nonempty,maxlen=100"}
                vspec = ""
                deps_json = None
                is_join = 0
                via = None
                if isinstance(item, dict):
                    prompt = str(item.get("prompt", ""))
                    needs = 1 if item.get("approval") else 0
                    is_join = 1 if item.get("join") else 0
                    via = item.get("via")
                    if via is not None and (not isinstance(via, str) or not via or
                                            is_join or route not in ("local", "public")):
                        raise ValueError("invalid step provider")
                    if item.get("validate"):
                        vspec = canonical_spec(str(item["validate"]))
                    raw_deps = item.get("depends_on") or []
                    deps = sorted({int(d) for d in raw_deps})
                    if any(d < 0 or d >= idx for d in deps):
                        raise ValueError(
                            "depends_on must reference earlier step indices"
                        )
                    if deps:
                        deps_json = json.dumps(deps)
                else:
                    prompt, needs = str(item), 0
                self._conn.execute(
                    "INSERT INTO steps (task_id, idx, prompt, needs_approval,"
                    " validate_spec, depends_on, is_join, via) VALUES (?, ?, ?, ?, ?, ?, ?, ?)",
                    (task_id, idx, prompt, needs, vspec, deps_json, is_join, via),
                )
        return self.get_task(task_id)  # type: ignore[return-value]

    def get_task(self, task_id: str) -> Optional[Task]:
        row = self._conn.execute(
            "SELECT * FROM tasks WHERE id = ?", (task_id,)
        ).fetchone()
        return self._row_to_task(row) if row else None

    def list_tasks(self, status: Optional[str] = None,
                   role: Optional[str] = None) -> list[Task]:
        sql = "SELECT * FROM tasks"
        clauses, params = [], []
        if status:
            clauses.append("status = ?")
            params.append(status)
        if role is not None:
            clauses.append("(role = ? OR role IS NULL)")
            params.append(role)
        if clauses:
            sql += " WHERE " + " AND ".join(clauses)
        sql += " ORDER BY created_at"
        rows = self._conn.execute(sql, params).fetchall()
        return [self._row_to_task(r) for r in rows]  # type: ignore[misc]

    def children(self, parent_id: str) -> list[Task]:
        rows = self._conn.execute(
            "SELECT * FROM tasks WHERE parent_id = ? ORDER BY created_at",
            (parent_id,),
        ).fetchall()
        return [self._row_to_task(r) for r in rows]  # type: ignore[misc]

    def child_status_counts(self, parent_id: str) -> dict[str, int]:
        rows = self._conn.execute(
            "SELECT status, COUNT(*) AS n FROM tasks WHERE parent_id = ?"
            " GROUP BY status",
            (parent_id,),
        ).fetchall()
        return {r["status"]: int(r["n"]) for r in rows}

    def children_results(self, parent_id: str, *, public_only: bool = False) -> list[dict[str, Any]]:
        """Ordered per-child summary for a parent's post-join context.

        One entry per child — including children that produced nothing
        (last_checkpoint=None) — ordered by creation time with id as a
        stable tiebreak. last_checkpoint is the child's highest-index
        checkpointed step; join steps never checkpoint by design, so
        this is always a provider step's output. Derived entirely from
        existing tables; no new columns. Public prompts exclude all child
        metadata and outputs unless the child was explicitly public."""
        rows = self._conn.execute(
            "SELECT * FROM tasks WHERE parent_id = ?"
            " AND (? = 0 OR (route = 'public' AND context = ''))"
            " ORDER BY created_at, id",
            (parent_id, int(public_only)),
        ).fetchall()
        out: list[dict[str, Any]] = []
        for r in rows:
            child = self._row_to_task(r)
            cp = self._conn.execute(
                "SELECT step_idx, output, provider, created_at"
                " FROM checkpoints WHERE task_id = ?"
                " ORDER BY step_idx DESC LIMIT 1",
                (child.id,),
            ).fetchone()
            out.append({
                "child_id": child.id,
                "role": child.role,
                "status": child.status,
                "last_checkpoint": (
                    {"step_index": cp["step_idx"], "output": cp["output"],
                     "provider": cp["provider"],
                     "created_at": cp["created_at"]}
                    if cp else None
                ),
            })
        return out

    def due_tasks(self, now: Optional[float] = None,
                  role: Optional[str] = None) -> list[Task]:
        """Skip all active leases so they cannot starve the next due batch.

        role=None returns everything (default). role=NAME returns tasks
        tagged with that role plus unroled tasks — a role-less task is
        work for anyone; a role-tagged task is for that role only."""
        now = now if now is not None else time.time()
        role_filter = " AND (role = ? OR role IS NULL)" if role is not None else ""
        params = [TASK_PENDING, TASK_WAITING, now, TASK_RUNNING, now]
        if role is not None:
            params.append(role)
        rows = self._conn.execute(
            "SELECT * FROM tasks WHERE"
            " ((status IN (?, ?) AND next_retry_at <= ?) OR status = ?)"
            " AND (lease_expires_at IS NULL OR lease_expires_at <= ?)"
            + role_filter +
            " ORDER BY created_at",
            params,
        ).fetchall()
        return [self._row_to_task(r) for r in rows]  # type: ignore[misc]

    def mark_running(self, task_id: str, fence: Optional[Fence] = None) -> None:
        frag, params = self._fence_sql(fence)
        with self._conn:
            cur = self._conn.execute(
                "UPDATE tasks SET status = ?, updated_at = ? WHERE id = ?"
                + frag,
                (TASK_RUNNING, time.time(), task_id, *params),
            )
            self._check_fence(cur)

    def set_waiting(
        self,
        task_id: str,
        next_retry_at: float,
        error: str,
        fence: Optional[Fence] = None,
    ) -> None:
        frag, params = self._fence_sql(fence)
        with self._conn:
            cur = self._conn.execute(
                "UPDATE tasks SET status = ?, next_retry_at = ?, last_error = ?,"
                " lease_owner = NULL, lease_expires_at = NULL, updated_at = ? WHERE id = ?" + frag,
                (
                    TASK_WAITING,
                    next_retry_at,
                    error[:200],
                    time.time(),
                    task_id,
                    *params,
                ),
            )
            self._check_fence(cur)

    def set_failed(
        self, task_id: str, error: str, fence: Optional[Fence] = None
    ) -> None:
        frag, params = self._fence_sql(fence)
        with self._conn:
            cur = self._conn.execute(
                "UPDATE tasks SET status = ?, last_error = ?, updated_at = ?,"
                " lease_owner = NULL, lease_expires_at = NULL"
                " WHERE id = ?" + frag,
                (TASK_FAILED, error[:200], time.time(), task_id, *params),
            )
            self._check_fence(cur)

    def set_done(self, task_id: str, fence: Optional[Fence] = None) -> None:
        frag, params = self._fence_sql(fence)
        with self._conn:
            cur = self._conn.execute(
                "UPDATE tasks SET status = ?, last_error = NULL, next_retry_at = 0,"
                " updated_at = ?, lease_owner = NULL, lease_expires_at = NULL"
                " WHERE id = ?" + frag,
                (TASK_DONE, time.time(), task_id, *params),
            )
            self._check_fence(cur)

    def bump_attempt(self, task_id: str, fence: Optional[Fence] = None) -> int:
        frag, params = self._fence_sql(fence)
        with self._conn:
            cur = self._conn.execute(
                "UPDATE tasks SET attempts = attempts + 1, updated_at = ?"
                " WHERE id = ?" + frag,
                (time.time(), task_id, *params),
            )
            self._check_fence(cur)
            row = self._conn.execute(
                "SELECT attempts FROM tasks WHERE id = ?", (task_id,)
            ).fetchone()
            return int(row["attempts"]) if row else 0

    def first_invalid_step(self, task_id: str):
        """(idx, reason, validate_retries) of the first done step whose
        checkpoint output fails its validate_spec, else None."""
        outputs = {
            c["step_idx"]: c["output"]
            for c in self.get_checkpoints(task_id)
        }
        for s in self.get_steps(task_id):
            spec = s.get("validate_spec") or ""
            if not spec or s["status"] != STEP_DONE:
                continue
            out = outputs.get(s["idx"])
            if out is None:
                continue
            reason = validate_output(spec, out)
            if reason is not None:
                return s["idx"], reason, int(s["validate_retries"])
        return None

    def handoff_step(self, task_id: str, idx: int) -> dict[str, Any]:
        """Only ordinary, dependency-ready steps can accept manual answers."""
        steps = self.get_steps(task_id)
        if self.pending_step_index(task_id) != idx or self.pending_approval(task_id) is not None:
            raise ValueError("no eligible handoff step")
        step = steps[idx]
        deps = json.loads(step["depends_on"] or "[]")
        if step["is_join"] or any(steps[d]["status"] != STEP_DONE for d in deps):
            raise ValueError("runner must process join or dependencies first")
        # A previous worker may have crashed immediately after checkpointing.
        if self.first_invalid_step(task_id) is not None:
            raise ValueError("runner must process prior validation first")
        return step

    def park_handoff(self, fence: Fence, target: str, idx: int) -> None:
        """Release the short export lease into a durable, non-runnable pause."""
        frag, params = self._fence_sql(fence)
        with self._conn:
            self._check_fence(self._conn.execute(
                "UPDATE tasks SET status=?, handoff_to=?, lease_owner=NULL,"
                " lease_expires_at=NULL, last_error=NULL, next_retry_at=0,"
                " updated_at=? WHERE id=? AND current_step=?"
                " AND route='public' AND context=''" + frag,
                (TASK_HANDOFF, target, time.time(), fence.task_id, idx, *params)))

    def finish_handoff(self, task: Task, output: Optional[str]) -> None:
        """Consume exactly one paused generation. None cancels without advancing."""
        now = time.time()
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            self._check_fence(self._conn.execute(
                "UPDATE tasks SET status=?, handoff_to=NULL, lease_epoch=lease_epoch+1,"
                " updated_at=? WHERE id=? AND status=? AND lease_epoch=? AND handoff_to=?"
                " AND current_step=? AND route='public' AND context=''",
                (TASK_WAITING, now, task.id, TASK_HANDOFF, task.lease_epoch,
                 task.handoff_to, task.current_step)))
            if output is None:
                return
            idx = task.current_step
            step = self.handoff_step(task.id, idx)
            spec = step["validate_spec"]
            if not output.strip() or (spec and validate_output(spec, output) is not None):
                raise ValueError("invalid checkpoint")
            provider = "manual:" + task.handoff_to
            self._check_fence(self._conn.execute(
                "UPDATE steps SET status=?, output=?, provider=?, attempts=attempts+1"
                " WHERE task_id=? AND idx=? AND status=?",
                (STEP_DONE, output, provider, task.id, idx, STEP_PENDING)))
            self._conn.execute(
                "INSERT INTO checkpoints(task_id,step_idx,provider,output,created_at)"
                " VALUES(?,?,?,?,?)", (task.id, idx, provider, output, now))
            status = TASK_DONE if self.pending_step_index(task.id) is None else TASK_PENDING
            if step["needs_approval"] and not step["approved"]:
                status = TASK_AWAITING
            self._conn.execute(
                "UPDATE tasks SET status=?, current_step=?, attempts=0, next_retry_at=0,"
                " last_error=NULL WHERE id=?", (status, idx + 1, task.id))

    # -- approval gates -------------------------------------------------

    def pending_approval(self, task_id: str) -> Optional[int]:
        """Lowest-index completed step still awaiting human approval."""
        rows = self._conn.execute(
            "SELECT idx FROM steps WHERE task_id = ? AND needs_approval = 1"
            " AND approved = 0 AND status = ? ORDER BY idx LIMIT 1",
            (task_id, STEP_DONE),
        ).fetchall()
        return int(rows[0]["idx"]) if rows else None

    def set_awaiting_approval(self, task_id: str, fence: Fence) -> None:
        """Park a claimed task for human review; releases the lease so the
        task is not reclaimable (status is not in CLAIMABLE_STATUSES)."""
        frag, params = self._fence_sql(fence)
        with self._conn:
            cur = self._conn.execute(
                "UPDATE tasks SET status = ?, lease_owner = NULL,"
                " lease_expires_at = NULL, last_error = NULL,"
                " next_retry_at = 0, updated_at = ? WHERE id = ?" + frag,
                (TASK_AWAITING, time.time(), task_id, *params),
            )
            self._check_fence(cur)

    def approve(self, task_id: str, idx: Optional[int] = None) -> int:
        """Mark gated step(s) approved and make the task runnable again.
        Returns number of steps approved. Operator action — not fenced;
        like finish_handoff it is a deliberate human transition."""
        # Only completed gated steps can be approved — a not-yet-run step
        # must not be pre-approved, or its gate would never fire.
        sql = ("UPDATE steps SET approved = 1 WHERE task_id = ?"
               " AND needs_approval = 1 AND approved = 0 AND status = ?")
        params: list = [task_id, STEP_DONE]
        if idx is not None:
            sql += " AND idx = ?"
            params.append(idx)
        with self._conn:
            cur = self._conn.execute(sql, params)
            count = cur.rowcount
            if count:
                # Only unpark when something was actually approved —
                # approve() on a skipped/unknown step is refused.
                self._conn.execute(
                    "UPDATE tasks SET status = ?, next_retry_at = 0,"
                    " last_error = NULL, updated_at = ?"
                    " WHERE id = ? AND status = ?",
                    (TASK_PENDING, time.time(), task_id, TASK_AWAITING),
                )
        return count

    def reject(self, task_id: str, idx: Optional[int] = None) -> bool:
        """Reject a gated step's checkpoint so it re-runs on next claim.
        Returns True if a step was rejected."""
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            row = self._conn.execute(
                "SELECT idx FROM steps WHERE task_id = ? AND needs_approval = 1"
                " AND approved = 0 AND status = ?"
                + (" AND idx = ?" if idx is not None else "")
                + " ORDER BY idx LIMIT 1",
                (task_id, STEP_DONE, *([idx] if idx is not None else [])),
            ).fetchone()
            if row is None:
                return False
            ridx = int(row["idx"])
            self._conn.execute(
                "DELETE FROM checkpoints WHERE task_id = ? AND step_idx = ?",
                (task_id, ridx),
            )
            self._conn.execute(
                "UPDATE steps SET status = ?, approved = 0, output = NULL,"
                " provider = NULL WHERE task_id = ? AND idx = ?",
                (STEP_PENDING, task_id, ridx),
            )
            self._conn.execute(
                "UPDATE tasks SET status = ?, current_step = ?,"
                " next_retry_at = 0, last_error = NULL, updated_at = ?"
                " WHERE id = ? AND status = ?",
                (TASK_PENDING, ridx, time.time(), task_id, TASK_AWAITING),
            )
        return True

    # -- output validation -----------------------------------------------

    def invalidate_step(
        self, task_id: str, idx: int, fence: Fence, reason: str
    ) -> int:
        """Discard a checkpoint that failed validation; the step returns
        to pending so the bounded retry path re-runs it. Fenced — a stale
        owner cannot erase another owner's checkpoint. Persists only
        ``clause: reason`` on the step — never the raw output. Returns the
        step's validate_retries count after increment."""
        frag, params = self._fence_sql(fence)
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            vcur = self._conn.execute(
                "SELECT 1 FROM tasks WHERE id = ?" + frag + " LIMIT 1",
                (task_id, *params),
            )
            if vcur.fetchone() is None:
                raise LeaseLostError("lease lost or fenced out")
            self._conn.execute(
                "DELETE FROM checkpoints WHERE task_id = ? AND step_idx = ?",
                (task_id, idx),
            )
            self._conn.execute(
                "UPDATE steps SET status = ?, output = NULL, provider = NULL,"
                " validate_retries = validate_retries + 1,"
                " validate_error = ?"
                " WHERE task_id = ? AND idx = ?",
                (STEP_PENDING, reason[:200], task_id, idx),
            )
            row = self._conn.execute(
                "SELECT validate_retries FROM steps WHERE task_id = ? AND idx = ?",
                (task_id, idx),
            ).fetchone()
            return int(row["validate_retries"]) if row else 0

    def park_validation(
        self, task_id: str, idx: int, fence: Fence, reason: str
    ) -> int:
        """Park a validation-failed step for human inspection: the rejected
        checkpoint is KEPT (so `result` shows what failed), the step is
        converted into an approval gate (needs_approval, not approved), and
        the task awaits review with the lease released. The failure counts
        against validate_retries so repeated park/approve cycles stay
        bounded. approve() re-runs validation — there is no accept-invalid
        path; reject() re-runs the step. Returns validate_retries."""
        frag, params = self._fence_sql(fence)
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            vcur = self._conn.execute(
                "SELECT 1 FROM tasks WHERE id = ?" + frag + " LIMIT 1",
                (task_id, *params),
            )
            if vcur.fetchone() is None:
                raise LeaseLostError("lease lost or fenced out")
            self._conn.execute(
                "UPDATE steps SET needs_approval = 1, approved = 0,"
                " validate_retries = validate_retries + 1,"
                " validate_error = ?"
                " WHERE task_id = ? AND idx = ? AND status = ?",
                (reason[:200], task_id, idx, STEP_DONE),
            )
            cur = self._conn.execute(
                "UPDATE tasks SET status = ?, lease_owner = NULL,"
                " lease_expires_at = NULL, last_error = ?, next_retry_at = 0,"
                " updated_at = ? WHERE id = ?" + frag,
                (TASK_AWAITING, f"validate: {reason}"[:200], time.time(),
                 task_id, *params),
            )
            self._check_fence(cur)
            row = self._conn.execute(
                "SELECT validate_retries FROM steps WHERE task_id = ? AND idx = ?",
                (task_id, idx),
            ).fetchone()
            return int(row["validate_retries"]) if row else 0

    # -- steps ---------------------------------------------------------

    def get_steps(self, task_id: str) -> list[dict[str, Any]]:
        rows = self._conn.execute(
            "SELECT * FROM steps WHERE task_id = ? ORDER BY idx", (task_id,)
        ).fetchall()
        return [dict(r) for r in rows]

    def pending_step_index(self, task_id: str) -> Optional[int]:
        """First step not yet done; checkpointed outputs count as done.
        Only status='pending' steps qualify — done/failed/skipped steps
        are terminal for scheduling purposes."""
        rows = self._conn.execute(
            "SELECT s.idx FROM steps s"
            " LEFT JOIN checkpoints c ON c.task_id = s.task_id AND c.step_idx = s.idx"
            " WHERE s.task_id = ? AND s.status = ? AND c.step_idx IS NULL"
            " ORDER BY s.idx LIMIT 1",
            (task_id, STEP_PENDING),
        ).fetchall()
        return int(rows[0]["idx"]) if rows else None

    def mark_step_done(
        self,
        task_id: str,
        idx: int,
        provider: str,
        output: str,
        fence: Optional[Fence] = None,
    ) -> None:
        now = time.time()
        frag, params = self._fence_sql(fence)
        with self._conn:
            cur = self._conn.execute(
                "UPDATE steps SET status = ?, output = ?, provider = ?,"
                " attempts = attempts + 1, validate_error = NULL"
                " WHERE task_id = ? AND idx = ?",
                (STEP_DONE, output, provider, task_id, idx),
            )
            self._check_fence(cur)
            # Fencing applies to the checkpoint write too — a stale owner
            # must not be able to commit results.
            fcur = self._conn.execute(
                "INSERT OR REPLACE INTO checkpoints"
                " (task_id, step_idx, provider, output, created_at)"
                " SELECT ?, ?, ?, ?, ? FROM tasks"
                " WHERE id = ?" + frag.replace(
                    "lease_owner", "tasks.lease_owner"
                ).replace("lease_epoch", "tasks.lease_epoch"),
                (task_id, idx, provider, output, now, task_id, *params),
            )
            self._check_fence(fcur)
            tcur = self._conn.execute(
                "UPDATE tasks SET current_step = ?, attempts = 0, last_error = NULL, updated_at = ?"
                " WHERE id = ?" + frag,
                (idx + 1, now, task_id, *params),
            )
            self._check_fence(tcur)

    def mark_step_skipped(
        self, task_id: str, idx: int, fence: Fence
    ) -> None:
        """Mark a step skipped because a dependency ended failed/skipped.
        Fenced like mark_step_done; writes no checkpoint and makes no
        provider call. Skipped is terminal for the step, not the task."""
        frag, params = self._fence_sql(fence)
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            vcur = self._conn.execute(
                "SELECT 1 FROM tasks WHERE id = ?" + frag + " LIMIT 1",
                (task_id, *params),
            )
            if vcur.fetchone() is None:
                raise LeaseLostError("lease lost or fenced out")
            self._conn.execute(
                "UPDATE steps SET status = ?"
                " WHERE task_id = ? AND idx = ? AND status = ?",
                (STEP_SKIPPED, task_id, idx, STEP_PENDING),
            )

    def mark_join_done(
        self, task_id: str, idx: int, fence: Fence
    ) -> None:
        """Complete a join step: fenced like every step mutation, but —
        unlike mark_step_done — writes no checkpoint and no provider
        output, since a join makes no provider call."""
        frag, params = self._fence_sql(fence)
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            vcur = self._conn.execute(
                "SELECT 1 FROM tasks WHERE id = ?" + frag + " LIMIT 1",
                (task_id, *params),
            )
            if vcur.fetchone() is None:
                raise LeaseLostError("lease lost or fenced out")
            self._conn.execute(
                "UPDATE steps SET status = ?, attempts = attempts + 1,"
                " validate_error = NULL"
                " WHERE task_id = ? AND idx = ? AND status = ?",
                (STEP_DONE, task_id, idx, STEP_PENDING),
            )
            tcur = self._conn.execute(
                "UPDATE tasks SET current_step = ?, attempts = 0,"
                " last_error = NULL, updated_at = ? WHERE id = ?" + frag,
                (idx + 1, time.time(), task_id, *params),
            )
            self._check_fence(tcur)

    def mark_step_failed(
        self, task_id: str, idx: int, fence: Optional[Fence] = None
    ) -> None:
        frag, params = self._fence_sql(fence)
        with self._conn:
            self._conn.execute("BEGIN IMMEDIATE")
            # Verify the fence against the tasks row first (steps has no
            # lease columns); a stale owner aborts before touching steps.
            vcur = self._conn.execute(
                "SELECT 1 FROM tasks WHERE id = ?" + frag + " LIMIT 1",
                (task_id, *params),
            )
            if vcur.fetchone() is None:
                raise LeaseLostError("lease lost or fenced out")
            self._conn.execute(
                "UPDATE steps SET status = ?, attempts = attempts + 1"
                " WHERE task_id = ? AND idx = ?",
                (STEP_FAILED, task_id, idx),
            )

    def get_checkpoints(self, task_id: str) -> list[dict[str, Any]]:
        rows = self._conn.execute(
            "SELECT * FROM checkpoints WHERE task_id = ? ORDER BY step_idx",
            (task_id,),
        ).fetchall()
        return [dict(r) for r in rows]

    def task_result(self, task_id: str) -> list[dict[str, Any]]:
        """Ordered (idx, provider, output) for all completed steps."""
        rows = self._conn.execute(
            "SELECT step_idx, provider, output FROM checkpoints"
            " WHERE task_id = ? ORDER BY step_idx",
            (task_id,),
        ).fetchall()
        return [dict(r) for r in rows]

    @staticmethod
    def _row_to_task(row: sqlite3.Row) -> Task:
        return Task(
            id=row["id"],
            goal=row["goal"],
            status=row["status"],
            current_step=row["current_step"],
            attempts=row["attempts"],
            next_retry_at=row["next_retry_at"],
            last_error=row["last_error"],
            created_at=row["created_at"],
            updated_at=row["updated_at"],
            route=row["route"],
            context=row["context"],
            handoff_to=row["handoff_to"],
            complexity=row["complexity"],
            lease_owner=row["lease_owner"] if "lease_owner" in row.keys() else None,
            lease_epoch=row["lease_epoch"] if "lease_epoch" in row.keys() else 0,
            lease_expires_at=(
                row["lease_expires_at"]
                if "lease_expires_at" in row.keys()
                else None
            ),
            contended_count=(
                row["contended_count"]
                if "contended_count" in row.keys()
                else 0
            ),
            role=row["role"] if "role" in row.keys() else None,
            parent_id=(
                row["parent_id"] if "parent_id" in row.keys() else None
            ),
        )
