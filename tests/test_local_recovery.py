"""Optional coding continuity check. No registry auto-discovery or model downloads."""
import ast
from contextlib import closing
import os
from pathlib import Path
import re
import tempfile
import unittest

from aicont.engine import RunnerConfig, TaskRunner
from aicont.local import LlamaCpp
from aicont.providers import InstalledOllama, ProviderRegistry
from aicont.state import StateStore


def return_expression(text, name):
    """Inspect the generated function without executing model output."""
    for code in re.findall(r"```(?:python|py)?\s*\n(.*?)```", text, re.S) or [text]:
        for node in ast.parse(code).body:
            if isinstance(node, ast.FunctionDef) and node.name == name:
                if isinstance(node.body[-1], ast.Return):
                    return ast.unparse(node.body[-1].value)
    raise AssertionError(f"missing return in {name}")


@unittest.skipUnless(os.getenv("AICONT_LIVE_RECOVERY") == "1",
                     "requires loopback Ollama and llama.cpp with local coder weights")
class TestLocalRecovery(unittest.TestCase):
    def test_capped_ollama_to_llama_cpp_across_restarts(self):
        primary = InstalledOllama(model="qwen2.5-coder:1.5b")
        missing = InstalledOllama(model="continuity-missing:1b")
        fallback = LlamaCpp()
        self.assertTrue(primary.installed() and fallback.is_available())
        self.assertFalse(missing.installed())
        primary.daily_limit = 1
        reg = ProviderRegistry()
        for adapter in (primary, missing, fallback):
            reg.register(adapter)
        cfg = RunnerConfig(step_timeout=90, provider_attempts=1, stop_after_step=True)
        with tempfile.TemporaryDirectory() as folder:
            db = Path(folder) / "recovery.db"
            with closing(StateStore(db)) as store:
                tid = store.create_task("Python functions only, no explanation.", [
                    "Write def triple(x) returning x times three.",
                    "Write def scaled_pair(a,b) using the checkpointed function by name, "
                    "adding its results for a and b.",
                ], route="local").id
                self.assertEqual(TaskRunner(store, reg, cfg).run_task(tid), "waiting")
                first = store.task_result(tid)
                self.assertEqual([c["provider"] for c in first], [primary.name])
            with closing(StateStore(db)) as store:
                self.assertEqual(TaskRunner(store, reg, cfg).run_task(tid), "done")
                usage = store.usage()
                self.assertEqual({r["provider"]: r["calls"] for r in usage},
                                 {primary.name: 1, missing.name: 1, fallback.name: 1})
                self.assertEqual([(e["provider"], e["outcome"]) for e in reversed(store.events())],
                                 [(primary.name, "checkpoint"), (missing.name, "missing_model"),
                                  (fallback.name, "checkpoint")])
            with closing(StateStore(db)) as store:
                self.assertEqual(TaskRunner(store, reg, cfg).run_task(tid), "done")
                self.assertEqual(store.usage(), usage)
                rows = store.task_result(tid)
                self.assertEqual(rows[:-1], first)
                self.assertEqual(rows[-1]["provider"], fallback.name)
                self.assertIn(return_expression(rows[0]["output"], "triple"), ("x * 3", "3 * x"))
                self.assertIn(return_expression(rows[1]["output"], "scaled_pair"),
                              ("triple(a) + triple(b)", "triple(b) + triple(a)"))
