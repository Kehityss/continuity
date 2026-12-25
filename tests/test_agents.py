import json
import os
from pathlib import Path
from subprocess import CompletedProcess
import tempfile
import unittest
from unittest.mock import patch

from aicont import handoff
from aicont.agents import CodexLocal, DevinLocal, devin_catalog
from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import ProviderError, ProviderRegistry, SimulatedProvider
from aicont.routing import directed, registry_for
from aicont.state import Fence, LeaseLostError, StateStore


class Base(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        (self.root / ".obsidian").mkdir()
        (self.root / "Shared_Memory").mkdir()
        env = patch.dict(os.environ, {"AICONT_VAULT": tmp.name}, clear=True)
        env.start()
        self.addCleanup(env.stop)
        self.db = self.root / "queue.db"
        self.s = StateStore(self.db)
        self.addCleanup(self.s.close)


class Handoffs(Base):
    def test_export_after_interruption_must_respect_previous_gate(self):
        for gate in ({"approval": True}, {"validate": "json"}):
            with self.subTest(gate=gate):
                tid = self.s.create_task("g", [{"prompt": "p", **gate}, "next"],
                                         route="public").id
                epoch = self.s.claim(tid, "worker", 30)
                self.s.mark_step_done(tid, 0, "test", "unchecked", Fence(tid, "worker", epoch))
                self.s.release_lease(tid, "worker", epoch)
                with self.assertRaises(ValueError):
                    handoff.export(self.s, tid, "codex")
                self.assertIsNone(self.s.get_task(tid).lease_owner)
                self.assertEqual(len(self.s.task_result(tid)), 1)
        self.assertEqual(list((self.root / "Shared_Memory").iterdir()), [])

    def test_manual_invalid_final_output_keeps_generation_open(self):
        tid = self.s.create_task("g", [{"prompt": "p", "validate": "json"}],
                                 route="public").id
        note = handoff.export(self.s, tid, "devin")
        prefix = note.read_text(encoding="utf-8")
        note.write_text(prefix + "incomplete", encoding="utf-8")
        with self.assertRaises(ValueError):
            handoff.resume(self.s, tid)
        self.assertEqual(self.s.get_task(tid).status, "handoff")
        self.assertEqual(self.s.task_result(tid), [])
        note.write_text(prefix + "{}", encoding="utf-8")
        self.assertEqual(handoff.resume(self.s, tid), "done")

    def test_manual_final_approval_survives_restart(self):
        tid = self.s.create_task("g", [{"prompt": "p", "approval": True}],
                                 route="public").id
        note = handoff.export(self.s, tid, "codex")
        with note.open("a", encoding="utf-8") as f:
            f.write("answer")
        self.assertEqual(handoff.resume(self.s, tid), "awaiting_approval")
        other = StateStore(self.db)
        self.addCleanup(other.close)
        self.assertEqual(other.due_tasks(), [])
        self.assertEqual(other.approve(tid), 1)
        self.assertEqual(TaskRunner(other, ProviderRegistry()).run_task(tid), "done")
        self.assertEqual(len(other.task_result(tid)), 1)

    def test_manual_cannot_replace_join(self):
        tid = self.s.create_task("g", [{"join": True}], route="public").id
        with self.assertRaises(ValueError):
            handoff.export(self.s, tid, "devin")
        self.assertEqual(self.s.task_result(tid), [])
        self.assertIsNone(self.s.get_task(tid).lease_owner)

    def test_public_join_only_sends_public_children(self):
        parent = self.s.create_task("g", [{"join": True}, "combine"], route="public")
        for route in ("local", "legacy", "simulate", "public"):
            child = self.s.create_task("g", ["p"], route=route, parent_id=parent.id)
            fence = Fence(child.id, "worker", self.s.claim(child.id, "worker", 30))
            self.s.mark_step_done(child.id, 0, "test", route + "-result", fence)
            self.s.set_done(child.id, fence)
        epoch = self.s.claim(parent.id, "worker", 30)
        self.s.mark_join_done(parent.id, 0, Fence(parent.id, "worker", epoch))
        self.s.release_lease(parent.id, "worker", epoch)
        note = handoff.export(self.s, parent.id, "devin").read_text(encoding="utf-8")
        self.assertIn("public-result", note)
        for route in ("local", "legacy", "simulate"):
            self.assertNotIn(route + "-result", note)
        self.assertEqual(len(self.s.children_results(parent.id)), 4)

    def test_chain_all_manual_targets_across_reopens(self):
        tid = self.s.create_task("public goal", list(handoff.TARGETS), route="public").id
        for i, target in enumerate(handoff.TARGETS):
            note = handoff.export(self.s, tid, target)
            self.assertEqual(self.s.due_tasks(), [])
            self.assertIsNone(self.s.claim(tid, "other", 60))
            self.assertEqual(TaskRunner(self.s, ProviderRegistry()).run_task(tid), "handoff")
            text = note.read_text(encoding="utf-8")
            if i:
                self.assertIn(f"checkpoint-{i-1}", text)
            note.write_text(text + f"checkpoint-{i}\n", encoding="utf-8")
            store = StateStore(self.db)
            try:
                self.assertEqual(handoff.resume(store, tid), "done" if i == len(handoff.TARGETS)-1 else "pending")
                with self.assertRaises(ValueError):
                    handoff.resume(store, tid)
            finally:
                store.close()
        self.assertEqual([row["provider"] for row in self.s.task_result(tid)],
                         ["manual:" + t for t in handoff.TARGETS])

    def test_invalid_note_cannot_advance_or_replace(self):
        tid = self.s.create_task("public", ["step"], route="public").id
        path = handoff.export(self.s, tid, "devin")
        prefix = path.read_text(encoding="utf-8")
        for text in (prefix, prefix + "token=fake", prefix + "x " * 36000,
                     prefix.replace("devin", "codex") + "answer"):
            path.write_text(text, encoding="utf-8")
            with self.assertRaises(ValueError):
                handoff.resume(self.s, tid)
            self.assertEqual(self.s.get_task(tid).status, "handoff")
            self.assertEqual(self.s.task_result(tid), [])
        with self.assertRaises(ValueError):
            handoff.export(self.s, tid, "codex")

    def test_cancel_reissue_and_stale_import(self):
        tid = self.s.create_task("goal", ["a"], route="public").id
        first = handoff.export(self.s, tid, "devin")
        old = self.s.get_task(tid)
        self.assertEqual(handoff.resume(self.s, tid, cancel=True), "waiting")
        second = handoff.export(self.s, tid, "devin")
        self.assertNotEqual(first, second)
        with self.assertRaises(LeaseLostError):
            self.s.finish_handoff(old, "stale")
        second.write_text(first.read_text(encoding="utf-8") + "old", encoding="utf-8")
        with self.assertRaises(ValueError):
            handoff.resume(self.s, tid)
        self.assertEqual(self.s.task_result(tid), [])

    def test_preserve_active_lease_and_private_content(self):
        for route in ("local", "legacy", "simulate"):
            tid = self.s.create_task("goal", ["a"], route=route).id
            with self.assertRaises(ValueError):
                handoff.export(self.s, tid, "devin")
        tid = self.s.create_task("goal", ["api_key=unsafe"], route="public").id
        with self.assertRaises(ValueError):
            handoff.export(self.s, tid, "devin")
        self.assertIsNone(self.s.get_task(tid).lease_owner)
        self.s.claim(tid, "active", 30)
        with self.assertRaises(ValueError):
            handoff.export(self.s, tid, "devin")
        self.assertEqual(self.s.get_task(tid).lease_owner, "active")
        self.assertEqual(list((self.root / "Shared_Memory").iterdir()), [])

    def test_manual_answer_reaches_next_runner(self):
        tid = self.s.create_task("goal", ["one", "two"], route="public").id
        note = handoff.export(self.s, tid, "devin")
        with note.open("a", encoding="utf-8") as f:
            f.write("def triple(x): return 3*x")
        handoff.resume(self.s, tid)
        reg = ProviderRegistry()
        reg.register(SimulatedProvider())
        self.assertEqual(TaskRunner(self.s, reg).run_due(), [tid])
        self.assertIn("def triple", self.s.task_result(tid)[1]["output"])


class AgentAdapters(Base):
    def setUp(self):
        super().setUp()
        tool = patch("aicont.agents.executable", side_effect=lambda name: name)
        tool.start()
        self.addCleanup(tool.stop)
        folder = self.root / "empty"
        folder.mkdir()
        os.environ.update(AICONT_DEVIN_WORKDIR=str(folder),
                          AICONT_DEVIN_FREE_UID="swe-2-flash-medium")
        self.model = dict(name="SWE-2 Flash Medium", uid="swe-2-flash-medium",
                          available=True, is_free=True)

    def catalog(self, **changes):
        return CompletedProcess([], 0, json.dumps({"models": [{**self.model, **changes}]}), "")

    def test_missing_login_and_price_evidence_block_inference(self):
        for result in [CompletedProcess([], 1, "", "Not logged in"),
                       CompletedProcess([], 0, "bad", ""), self.catalog(is_free=None),
                       self.catalog(available=False), self.catalog(is_free=False),
                       self.catalog(price=0.2), self.catalog(uid="auto"),
                       self.catalog(name="SWE-2 Flash High"), self.catalog(uid="swe-2")]:
            with patch("aicont.agents._run", return_value=result) as run:
                with self.assertRaises(ProviderError):
                    DevinLocal().complete("hello")
                self.assertEqual(run.call_count, 1)
                self.assertIn("models", run.call_args.args[0])

    def test_devin_explicit_free_catalog_and_quota(self):
        for label, uid in (("SWE-2 Flash Medium", "swe-2-flash-medium"),
                           ("SWE-1.6 Slow", "swe-1-6-slow")):
            os.environ["AICONT_DEVIN_FREE_UID"] = uid
            with patch("aicont.agents._run", side_effect=[
                self.catalog(name=label, uid=uid), CompletedProcess([], 1, "", "quota private")
            ]) as run:
                with self.assertRaises(ProviderError) as error:
                    DevinLocal().complete("synthetic")
                self.assertEqual(error.exception.kind, "quota")
                args = run.call_args.args[0]
                self.assertIn(uid, args)
                self.assertIn("normal", args)
                self.assertNotIn("--cloud", args)
                self.assertNotIn("private", str(error.exception))

    def test_priority_and_no_remote_for_local(self):
        with patch("aicont.routing.Antigravity.is_available", return_value=True):
            names = [p.name for p in registry_for("public").providers]
            self.assertEqual(names[:2], ["antigravity", "devin-local"])
            for via in ("devin", "antigravity"):
                with self.assertRaises(ValueError):
                    directed("local", via)
            self.assertFalse(any(getattr(p, "remote", False)
                                 for p in registry_for("local").providers))

    def test_codex_uses_only_local_model_and_isolated_environment(self):
        os.environ["OPENAI_API_KEY"] = "fake"
        def run(args, cwd, timeout, env, prompt):
            self.assertEqual(env["CODEX_HOME"], cwd)
            self.assertNotIn("OPENAI_API_KEY", env)
            self.assertIn("--oss", args)
            self.assertEqual(args[args.index("--local-provider")+1], "ollama")
            self.assertIn("--ignore-user-config", args)
            self.assertIn("read-only", args)
            self.assertNotIn("test prompt", args)
            Path(args[args.index("--output-last-message")+1]).write_text("answer")
            return CompletedProcess([], 0, "", "")
        with patch("aicont.agents.InstalledOllama.installed", return_value=True), \
                patch("aicont.agents._run", side_effect=run):
            self.assertEqual(CodexLocal().complete("test prompt"), "answer")

    def test_devin_falls_through_on_missing_login(self):
        reg = ProviderRegistry()
        reg.register(DevinLocal())
        reg.register(SimulatedProvider())
        runner = TaskRunner(self.s, reg, RunnerConfig(provider_attempts=1))
        tid = runner.submit("public", ["code"], route="public")
        with patch("aicont.agents._run", return_value=CompletedProcess([], 1, "", "Not logged in")):
            self.assertEqual(devin_catalog()[0], "login_required")
            self.assertEqual(runner.run_task(tid), "done")
        self.assertEqual(self.s.task_result(tid)[0]["provider"], "sim-alpha")
