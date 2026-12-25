"""Offline regression tests for quota, transport, lease and vault boundaries."""
import io
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
import unittest
import urllib.error
from unittest.mock import Mock, patch

from aicont import vault
from aicont.demo import verify
from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import (InstalledOllama, ProviderError, ProviderRegistry,
                              SimulatedProvider, SimConfig)
from aicont.routing import Antigravity, OpenRouterFree, _retry_after, registry_for
from aicont.state import Fence, LeaseLostError, StateStore

# StoreCase clears os.environ for the whole test; Windows CreateProcess
# needs SystemRoot (and PATH) or it fails with WinError 87. Captured at
# import time, before any patching, for the one real child-process test.
_CHILD_ENV = {
    k: v for k, v in os.environ.items()
    if k.upper() in ("SYSTEMROOT", "WINDIR", "PATH", "PATHEXT", "TEMP", "TMP")
} or {"SystemRoot": r"C:\Windows"}


def registry(*providers):
    reg = ProviderRegistry()
    for p in providers:
        reg.register(p)
    return reg


class StoreCase(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.path = self.root / "test.db"
        self.s = self.open()
        env = patch.dict(os.environ, {}, clear=True)
        env.start()
        self.addCleanup(env.stop)

    def open(self):
        s = StateStore(self.path)
        self.addCleanup(s.close)
        return s


class RecoveryTests(StoreCase):
    def test_concurrent_reservations_share_one_slot(self):
        stores = [self.s, self.open()]
        fences = []
        for i, store in enumerate(stores):
            tid = store.create_task("goal", ["step"]).id
            owner = f"worker-{i}"
            fences.append(Fence(tid, owner, store.claim(tid, owner, 10)))
        with ThreadPoolExecutor(max_workers=2) as pool:
            reservations = list(pool.map(
                lambda i: stores[i].reserve_call("same", 1, fences[i]), range(2)))
        self.assertEqual(reservations.count(0), 1)
        self.assertGreater(max(reservations), time.time())
        self.assertEqual(self.s.usage()[0]["calls"], 1)

    def test_empty_result_cannot_be_checkpointed(self):
        p = SimulatedProvider(SimConfig(template=" "))
        q = SimulatedProvider(SimConfig(name="fallback"))
        r = TaskRunner(self.s, registry(p, q))
        tid = r.submit("goal", ["one"])
        self.assertEqual(r.run_task(tid), "done")
        self.assertEqual(self.s.task_result(tid)[0]["provider"], "fallback")

    def test_stale_due_snapshot_cannot_bypass_wait(self):
        p = SimulatedProvider(SimConfig(offline=True))
        r = TaskRunner(self.s, registry(p), RunnerConfig(backoff=lambda _: 60))
        tid = r.submit("goal", ["one"])
        self.assertEqual(r.run_task(tid), "waiting")
        self.assertEqual(r.run_task(tid, due_only=True), "contended")
        self.assertEqual(p.config.calls, 1)

    def test_quota_wait_survives_restart_and_auto_recovers(self):
        p = SimulatedProvider()
        p.complete = Mock(side_effect=ProviderError("private", "quota", 60))
        r = TaskRunner(self.s, registry(p))
        tid = r.submit("goal", ["one"])
        self.assertEqual(r.run_task(tid), "waiting")
        t = self.s.get_task(tid)
        self.assertIsNone(t.lease_owner)
        self.assertEqual(t.attempts, 0)
        self.assertGreater(t.next_retry_at, time.time() + 55)
        self.s.close()
        s = self.open()
        r = TaskRunner(s, registry(p))
        self.assertEqual(r.run_due(), [])
        self.assertEqual(r.run_task(tid), "waiting")
        self.assertEqual(p.complete.call_count, 1)
        self.assertEqual(s.usage()[0]["quota_hits"], 1)
        p.complete.side_effect = None
        p.complete.return_value = "ready"
        with patch("time.time", return_value=t.next_retry_at + 1):
            self.assertEqual(r.run_due(), [tid])
        self.assertEqual(s.get_task(tid).status, "done")
        self.assertIsNone(s.get_task(tid).last_error)

    def test_shared_daily_cap_and_reset(self):
        p = SimulatedProvider()
        p.daily_limit = 1
        q = SimulatedProvider(SimConfig(name="other"))
        runner = TaskRunner(self.s, registry(p, q), RunnerConfig(stop_after_step=True))
        tid = runner.submit("goal", ["start", "continue"])
        self.assertEqual(runner.run_task(tid), "waiting")
        s = self.open()
        q.complete = Mock(return_value="second")
        self.assertEqual(TaskRunner(s, registry(p, q)).run_due(), [tid])
        self.assertEqual(p.config.calls, 1)
        self.assertIn("[sim-alpha] echo: start", q.complete.call_args.args[0])
        self.assertEqual([row["provider"] for row in s.task_result(tid)], [p.name, q.name])
        with patch("time.time", return_value=time.time() + 86400):
            TaskRunner(s, registry(p)).run_task(runner.submit("new", ["fresh day"]))
        self.assertEqual(p.config.calls, 2)

    def test_429_falls_through_and_preserves_cooldown(self):
        p = SimulatedProvider()
        p.complete = Mock(side_effect=ProviderError("secret", "quota", 30))
        q = SimulatedProvider(SimConfig(name="other"))
        r = TaskRunner(self.s, registry(p, q))
        tid = r.submit("goal", ["a", "b"])
        self.assertEqual(r.run_task(tid), "done")
        self.assertEqual(p.complete.call_count, 1)
        self.assertEqual(q.config.calls, 2)
        self.assertNotIn("secret", str(self.s.usage()))

    def test_attempt_budget_resets_at_checkpoint(self):
        p = SimulatedProvider()
        p.complete = Mock(side_effect=[ProviderError("bad", "offline"), "one",
                                      ProviderError("bad", "offline"), "two"])
        r = TaskRunner(self.s, registry(p), RunnerConfig(max_step_attempts=2))
        tid = r.submit("g", ["a", "b"])
        self.assertEqual([r.run_task(tid) for _ in range(3)], ["waiting", "waiting", "done"])

    def test_heartbeat_excludes_other_writer_during_slow_call(self):
        other = self.open()
        taken = []
        def slow(*args, **kwargs):
            time.sleep(2.4)
            taken.append(other.claim(tid, "steal", 10))
            return "ok"
        p = SimulatedProvider()
        p.complete = slow
        r = TaskRunner(self.s, registry(p), RunnerConfig(lease_secs=2))
        tid = r.submit("g", ["slow"])
        self.assertEqual(r.run_task(tid), "done")
        self.assertEqual(taken, [None])

    def test_fence_bound_to_task_and_expiry(self):
        a, b = [self.s.create_task("goal", ["step"]).id for _ in range(2)]
        epoch = self.s.claim(a, "owner", 10)
        self.s.claim(b, "owner", 10)
        with self.assertRaises(LeaseLostError):
            self.s.mark_step_done(b, 0, "p", "wrong", Fence(a, "owner", epoch))
        self.assertEqual(self.s.task_result(b), [])
        self.assertEqual(self.s.due_tasks(), [])

    def test_actual_process_exit_after_checkpoint(self):
        tid = self.s.create_task("g", ["one", "two"]).id
        script = """
import sys, os
from aicont.state import StateStore, Fence
s = StateStore(sys.argv[1])
tid = sys.argv[2]
f = Fence(tid, 'crashed', s.claim(tid, 'crashed', 0.35))
s.mark_running(tid, f)
s.mark_step_done(tid, 0, 'first', 'survived', f)
os._exit(23)
"""
        child = subprocess.run([sys.executable, "-B", "-c", script, str(self.path), tid],
                               cwd=Path(__file__).resolve().parents[1],
                               env=_CHILD_ENV)
        self.assertEqual(child.returncode, 23)
        time.sleep(.45)
        p = SimulatedProvider()
        r = TaskRunner(self.open(), registry(p))
        self.assertEqual(r.run_due(), [tid])
        self.assertEqual(p.config.calls, 1)
        self.assertIn("survived", self.s.task_result(tid)[1]["output"])

    def test_legacy_migration(self):
        path = self.root / "old.db"
        conn = sqlite3.connect(path)
        conn.execute("CREATE TABLE tasks AS SELECT 'old' id, 'old' goal, 'pending' status,"
                     " 0 current_step, 0 attempts, 0 next_retry_at, NULL last_error,"
                     " 0 created_at, 0 updated_at")
        conn.commit()
        conn.close()
        for _ in range(2):
            store = StateStore(path)
            self.assertEqual(store.get_task("old").route, "legacy")
            store.close()


class TransportTests(StoreCase):
    def test_credential_like_handoff_never_sent(self):
        with patch.dict(os.environ, {"OPENROUTER_API_KEY": "dummy-secret"}), \
                patch("aicont.routing._local_opener") as opener:
            with self.assertRaises(ProviderError):
                OpenRouterFree().complete("previous output: API_KEY=example")
            opener.assert_not_called()

    def test_no_overage_switch_no_inference(self):
        with patch.dict(os.environ, {"AICONT_AGY_INCLUDED": "1"}), \
                patch("shutil.which", return_value="agy"), patch("subprocess.run") as run:
            run.return_value = subprocess.CompletedProcess([], 0, "--print", "")
            with self.assertRaises(ProviderError):
                Antigravity().complete("public test")
            self.assertEqual(run.call_count, 1)
            self.assertEqual(run.call_args.args[0], ["agy", "--help"])

    def test_public_order_and_simulator_isolation(self):
        with patch.dict(os.environ, {"AICONT_AGY_INCLUDED": "1", "OPENROUTER_API_KEY": "fake"}), \
                patch("shutil.which", return_value="agy"):
            self.assertEqual([p.name for p in registry_for("public").providers][:2],
                             ["antigravity", "openrouter/free"])
            self.assertTrue(all(getattr(p, "local_runtime", False)
                                for p in registry_for("local").providers))
            self.assertTrue(any(isinstance(p, InstalledOllama) for p in registry_for("local").providers))
            self.assertTrue(all(isinstance(p, SimulatedProvider)
                                for p in registry_for("simulate").providers))

    def test_cli_flags_and_sanitized_failure(self):
        with patch.dict(os.environ, {"AICONT_AGY_INCLUDED": "1", "OPENROUTER_API_KEY": "private"}), \
                patch("shutil.which", return_value="agy"), patch("subprocess.run") as run:
            run.side_effect = [subprocess.CompletedProcess([], 0, "--settings", ""),
                               subprocess.CompletedProcess([], 1, "", "quota private")]
            with patch("aicont.routing.antigravity_status", return_value={"status":"included_quota"}), self.assertRaises(ProviderError) as err:
                Antigravity().complete("public test")
            self.assertEqual(err.exception.kind, "quota")
            self.assertNotIn("private", str(err.exception))
            self.assertIn('{"useG1Credits":false}', run.call_args.args[0])
            self.assertNotIn("OPENROUTER_API_KEY", run.call_args.kwargs["env"])

    def test_pinned_free_only_transport(self):
        data = {"choices": [{"message": {"content": "done"}, "finish_reason": "stop"}]}
        with patch.dict(os.environ, {"OPENROUTER_API_KEY": "dummy-secret"}), \
                patch("aicont.routing._local_opener") as opener:
            send = opener.return_value.open
            send.return_value = io.BytesIO(json.dumps(data).encode())
            self.assertEqual(OpenRouterFree().complete("hello"), "done")
            req = send.call_args.args[0]
            self.assertEqual(req.full_url, "https://openrouter.ai/api/v1/chat/completions")
            body = json.loads(req.data)
            self.assertEqual(body["model"], "openrouter/free")
            self.assertEqual(body["provider"]["max_price"], dict(prompt=0, completion=0, request=0))
            self.assertNotIn(b"dummy-secret", req.data)

    def test_429_retry_after_and_error_redaction(self):
        with patch.dict(os.environ, {"OPENROUTER_API_KEY": "dummy-secret"}), \
                patch("aicont.routing._local_opener") as opener:
            opener.return_value.open.side_effect = urllib.error.HTTPError(
                "url", 429, "dummy-secret", {"Retry-After": "77"}, io.BytesIO(b"private"))
            r = TaskRunner(self.s, registry(OpenRouterFree()))
            tid = r.submit("g", ["one"], route="public")
            self.assertEqual(r.run_task(tid), "waiting")
            self.assertGreater(self.s.usage()[0]["blocked_until"], time.time() + 75)
            self.assertNotIn("dummy-secret", str(self.s.get_task(tid)))
            self.assertEqual(_retry_after("bad"), 300)

    def test_ollama_missing_or_cloud_never_generates(self):
        with self.assertRaises(ValueError):
            InstalledOllama(model="test:cloud")
        p = InstalledOllama(model="local")
        p._opener = Mock()
        p._opener.open.return_value = io.BytesIO(
            b'{"models":[{"name":"local:latest","remote_model":"remote","details":{"format":"gguf"}}]}')
        with self.assertRaises(ProviderError):
            p.complete("never send")
        self.assertEqual(p._opener.open.call_count, 1)

    def test_demo_rejects_additional_code(self):
        with self.assertRaises(ValueError):
            verify([{"provider": "p", "output": "import sys\ndef scale_17(x): return x * 17"},
                    {"provider": "other", "output": ""}])


class VaultTests(StoreCase):
    def test_cli_persists_route_across_environment_changes(self):
        from aicont.cli import main
        with patch("sys.stdout", new_callable=io.StringIO):
            self.assertEqual(main(["submit", "--db", str(self.path), "--route", "simulate",
                                   "--goal", "demo", "--step", "a", "--step", "b"]), 0)
            os.environ["AICONT_ENABLE_OLLAMA"] = "1"
            with patch("aicont.providers.InstalledOllama.complete") as real:
                for option in ("--one-step", "--once"):
                    self.assertEqual(main(["run", "--db", str(self.path), option]), 0)
                real.assert_not_called()
        task = self.s.list_tasks()[0]
        self.assertEqual(task.status, "done")
        self.assertEqual([c["output"] for c in self.s.task_result(task.id)],
                         ["primary[a]", "primary[b]"])

    def setUp(self):
        super().setUp()
        os.environ["AICONT_VAULT"] = str(self.root)
        (self.root / ".obsidian").mkdir()
        (self.root / "Shared_Memory").mkdir()
        self.assertTrue(vault.initialize())

    def test_vault_snapshot_pinned_local_and_status_metadata_only(self):
        context = vault.read_context()
        self.assertFalse(vault.initialize())
        with self.assertRaises(ValueError):
            self.s.create_task("g", ["one"], route="public", context=context)
        remote = OpenRouterFree()
        remote.complete = Mock()
        p = SimulatedProvider()
        p.complete = Mock(return_value="output_private")
        r = TaskRunner(self.s, registry(remote, p))
        tid = r.submit("goal_private", ["one_private"], route="local", context=context)
        self.assertEqual(r.run_task(tid), "done")
        remote.complete.assert_not_called()
        self.assertIn("SQLite", p.complete.call_args.args[0])
        vault.publish(self.s)
        status = (vault.shared() / vault.STATUS).read_text()
        self.assertIn(tid, status)
        self.assertNotIn("private", status)
        self.assertNotIn("SQLite", status)

    def test_reject_secret_and_preserve_manual_note(self):
        (vault.shared() / vault.CONTEXT).write_text("API_KEY=example")
        with self.assertRaises(ValueError):
            vault.read_context()
        note = vault.shared() / vault.STATUS
        note.write_text("user notes")
        with self.assertRaises(ValueError):
            vault.publish(self.s)
        self.assertEqual(note.read_text(), "user notes")
