"""Tests for aicont.mcp_server — line-delimited JSON-RPC over stdio."""
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


class McpServer(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.db = str(Path(self.tmp.name) / "test.db")
        env = dict(os.environ, PYTHONPATH=str(ROOT))
        self.proc = subprocess.Popen(
            [sys.executable, "-B", "-m", "aicont.mcp_server", "--db", self.db],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, text=True, env=env, cwd=str(ROOT),
        )
        self._next_id = 0

    def tearDown(self):
        try:
            self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=10)
        except Exception:
            self.proc.kill()
        self.tmp.cleanup()

    def rpc(self, method, params=None, *, notify=False):
        self._next_id += 1
        rid = self._next_id
        msg = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            msg["params"] = params
        if not notify:
            msg["id"] = rid
        self.proc.stdin.write(json.dumps(msg) + "\n")
        self.proc.stdin.flush()
        if notify:
            return None
        line = self.proc.stdout.readline()
        self.assertTrue(line, "server closed stdout")
        return json.loads(line)

    def call(self, name, arguments=None):
        return self.rpc("tools/call",
                        {"name": name, "arguments": arguments or {}})

    @staticmethod
    def payload(resp):
        assert "result" in resp, resp
        return json.loads(resp["result"]["content"][0]["text"])

    # -- protocol ------------------------------------------------------

    def test_initialize_and_tools_list(self):
        init = self.rpc("initialize", {"protocolVersion": "2025-03-26"})
        self.assertIn("serverInfo", init["result"])
        self.assertEqual(init["result"]["serverInfo"]["name"], "ai-continuity")
        tools = self.rpc("tools/list")["result"]["tools"]
        names = {t["name"] for t in tools}
        self.assertEqual(names, {"submit_task", "get_task", "list_tasks",
                                 "run_once", "approve_task", "reject_task",
                                 "usage"})

    def test_unknown_tool_and_missing_arg(self):
        resp = self.rpc("tools/call", {"name": "nope", "arguments": {}})
        self.assertEqual(resp["error"]["code"], -32601)
        resp = self.call("get_task", {})
        self.assertTrue(resp["result"]["isError"])
        self.assertIn("task_id", resp["result"]["content"][0]["text"])

    def test_stdout_is_json_only(self):
        # Every line the server emits must parse as a JSON-RPC message.
        self.rpc("initialize")
        self.call("usage")
        self.rpc("ping")
        # Drain anything pending non-blocking-ish: send one more and read.
        resp = self.rpc("tools/list")
        self.assertIn("result", resp)

    # -- task lifecycle --------------------------------------------------

    def test_submit_get_list(self):
        resp = self.call("submit_task", {
            "goal": "mcp smoke", "steps": ["do a", "do b"],
        })
        data = self.payload(resp)
        self.assertIn("task_id", data)
        tid = data["task_id"]

        got = self.payload(self.call("get_task", {"task_id": tid}))
        self.assertEqual(got["id"], tid)
        self.assertEqual(got["goal"], "mcp smoke")
        self.assertEqual(len(got["steps"]), 2)
        self.assertNotIn("checkpoints", got)  # outputs omitted by default

        got_full = self.payload(self.call(
            "get_task", {"task_id": tid, "with_outputs": True}))
        self.assertIn("checkpoints", got_full)

        listed = self.payload(self.call("list_tasks", {}))
        self.assertTrue(any(t["id"] == tid for t in listed["tasks"]))

    def test_submit_validation(self):
        resp = self.call("submit_task", {"goal": "x"})  # no steps
        self.assertTrue(resp["result"]["isError"])
        self.assertIn("steps", resp["result"]["content"][0]["text"])
        resp = self.call("submit_task", {
            "goal": "x", "steps": ["a"], "route": "bogus"})
        self.assertTrue(resp["result"]["isError"])
        self.assertIn("route", resp["result"]["content"][0]["text"])
        resp = self.call("submit_task", {
            "goal": "x", "steps": ["a"], "approval": [5]})
        self.assertTrue(resp["result"]["isError"])
        self.assertIn("out of range", resp["result"]["content"][0]["text"])

    def test_run_once_and_approve(self):
        # Approval-gated task parks at awaiting_approval after run_once.
        resp = self.call("submit_task", {
            "goal": "gated", "steps": ["draft", "ship"],
            "approval": [0],
        })
        tid = self.payload(resp)["task_id"]

        ran = self.payload(self.call("run_once", {}))
        self.assertIn(tid, ran.get("ran", []))

        got = self.payload(self.call("get_task", {"task_id": tid}))
        self.assertEqual(got["status"], "awaiting_approval")

        appr = self.payload(self.call("approve_task", {"task_id": tid}))
        self.assertTrue(appr["ok"])
        self.assertEqual(appr["status"], "pending")

        # Second run completes the approved step (simulate route).
        self.payload(self.call("run_once", {}))
        got = self.payload(self.call("get_task", {"task_id": tid}))
        self.assertEqual(got["status"], "done")

    def test_run_once_empty(self):
        resp = self.payload(self.call("run_once", {}))
        self.assertEqual(resp.get("ran"), [])
        self.assertNotIn("contended", resp)

    def test_readonly_tools_do_not_mutate(self):
        self.call("submit_task", {"goal": "g", "steps": ["s"]})
        before = self._snapshot()
        self.call("get_task", {"task_id": self._first_task()})
        self.call("list_tasks", {})
        self.payload(self.call("usage", {}))
        self.assertEqual(before, self._snapshot())

    def _first_task(self):
        listed = self.payload(self.call("list_tasks", {}))
        return listed["tasks"][-1]["id"]

    def _snapshot(self):
        import sqlite3
        conn = sqlite3.connect(self.db)
        try:
            rows = conn.execute(
                "SELECT name FROM sqlite_master WHERE type='table'"
            ).fetchall()
            out = {}
            for (name,) in rows:
                out[name] = conn.execute(
                    f"SELECT * FROM {name} ORDER BY rowid").fetchall()
            return out
        finally:
            conn.close()


if __name__ == "__main__":
    unittest.main()
