import io
from contextlib import closing
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from aicont.engine import TaskRunner
from aicont.mcp_server import tool_get_task, tool_run_once, tool_submit_task, ToolError
from aicont.providers import (DeepSeekOfficial, GeminiFree, ProviderError, ProviderRegistry,
                              SelfHostedChat, SimulatedProvider, SimConfig, guard_text)
from aicont.routing import OpenRouterFree, directed
from aicont.state import StateStore


def response(data):
    return io.BytesIO(json.dumps(data).encode())


def completion(text):
    return response({"choices": [{"finish_reason": "stop", "message": {"content": text}}]})


class ProviderHandoff(unittest.TestCase):
    def setUp(self):
        env = patch.dict(os.environ, {}, clear=True)
        env.start()
        self.addCleanup(env.stop)

    def test_gemini_verifies_key_project_and_billing_before_inference(self):
        os.environ.update(AICONT_GEMINI_FREE="1", AICONT_GEMINI_MODEL="gemini-example",
                          GEMINI_API_KEY="fake-gemini-key", AICONT_GOOGLE_BILLING_TOKEN="fake-oauth")
        project = {"parent": "projects/123/locations/global",
                   "name": "projects/123/locations/global/keys/key-id"}
        provider = GeminiFree()
        with patch("aicont.providers._local_opener") as opener:
            send = opener.return_value.open
            send.side_effect = [response(project), response({"billingEnabled": False}), completion("Verified reply")]
            self.assertEqual(provider.complete("Review the result."), "Verified reply")
            lookup, billing, inference = [call.args[0] for call in send.call_args_list]
            self.assertTrue(lookup.full_url.startswith("https://apikeys.googleapis.com/"))
            self.assertEqual(billing.full_url, "https://cloudbilling.googleapis.com/v1/projects/123/billingInfo")
            self.assertEqual(inference.get_header("Authorization"), "Bearer fake-gemini-key")
            self.assertNotIn("fake-oauth", repr(inference.headers))
            for state in ({"billingEnabled": True}, {}, {"billingEnabled": False, "billingAccountName": "paid"}):
                send.reset_mock(side_effect=True)
                send.side_effect = [response(project), response(state)]
                with self.assertRaises(ProviderError):
                    provider.complete("Review the result.")
                self.assertEqual(send.call_count, 2)

    def test_metered_deepseek_and_paid_openrouter_model_blocked(self):
        os.environ.update(DEEPSEEK_API_KEY="fake-deepseek", OPENROUTER_API_KEY="fake-router",
                          AICONT_OPENROUTER_MODEL="vendor/paid")
        with (
            patch("aicont.providers._local_opener") as opener,
            patch("aicont.routing._local_opener") as router_opener,
        ):
            for adapter in (DeepSeekOfficial(), OpenRouterFree()):
                with self.assertRaises(ProviderError):
                    adapter.complete("Review the result.")
            opener.assert_not_called()
            router_opener.assert_not_called()
        with self.assertRaises(ValueError):
            directed("public", "deepseek")
        with self.assertRaises(ValueError):
            directed("local", "gemini")

    def test_self_hosted_loopback_and_output_guard(self):
        os.environ.update(AICONT_ENABLE_SELF_HOSTED="1", AICONT_SELF_HOSTED_MODEL="local-coder",
                          AICONT_SELF_HOSTED_URL="http://127.0.0.1:9090",
                          AICONT_SELF_HOSTED_API_KEY="example-private-value")
        provider = SelfHostedChat()
        with patch("aicont.providers._local_opener") as opener:
            send = opener.return_value.open
            send.return_value = completion("example-private-value")
            with self.assertRaises(ProviderError):
                provider.complete("Review the result.")
            self.assertEqual(send.call_args.args[0].full_url, "http://127.0.0.1:9090/v1/chat/completions")
            send.reset_mock()
            os.environ["AICONT_SELF_HOSTED_URL"] = "https://example.org"
            with self.assertRaises(ProviderError):
                provider.complete("Review the result.")
            send.assert_not_called()
        for text in ("api_key=sample", "Bearer example", "-----BEGIN RSA PRIVATE KEY-----", "null\0byte"):
            with self.assertRaises(ProviderError):
                guard_text(text)

    def test_mcp_routes_each_pinned_step_and_returns_final_reply(self):
        def adapter(name, text):
            reg = ProviderRegistry()
            reg.register(SimulatedProvider(SimConfig(name=name, template=text)))
            return reg

        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "handoff.db"
            with closing(StateStore(path)) as store:
                with self.assertRaises(ToolError):
                    tool_submit_task(store, {"goal": "Review", "steps": ["Check"], "prior_reply": "api_key=secret"})
                self.assertEqual(store.list_tasks(), [])
                task_id = tool_submit_task(store, {
                    "goal": "Review", "route": "public", "prior_reply": "The original proof is ready.",
                    "steps": [{"prompt": "Draft", "via": "devin"},
                              {"prompt": "Review", "via": "openrouter"}],
                })["task_id"]
                unrelated = tool_submit_task(store, {"goal": "Other", "steps": ["Wait"]})["task_id"]

            def get_route(route, via):
                self.assertEqual(route, "public")
                return {"devin": adapter("devin-local", "Devin first result"),
                        "openrouter": adapter("openrouter/free", "Reviewed: {prompt}")}[via]

            with closing(StateStore(path)) as store, patch("aicont.routing.directed", side_effect=get_route) as select:
                result = tool_run_once(store, {"task_id": task_id})
                self.assertEqual(result["status"], "done")
                self.assertEqual(select.call_count, 2)
                detail = tool_get_task(store, {"task_id": task_id, "with_outputs": True})
                self.assertEqual([p["provider"] for p in detail["checkpoints"]], ["devin-local", "openrouter/free"])
                self.assertIn("Devin first result", detail["final_reply"])
                self.assertIn("The original proof is ready.", store.get_steps(task_id)[0]["prompt"])
                self.assertEqual(store.get_task(unrelated).status, "pending")

    def test_unavailable_pin_cannot_fall_back(self):
        with tempfile.TemporaryDirectory() as folder, closing(StateStore(Path(folder) / "test.db")) as store:
            backup = ProviderRegistry()
            simulated = SimulatedProvider()
            backup.register(simulated)
            task_id = store.create_task("Review", [{"prompt": "Review", "via": "gemini"}], route="public").id
            self.assertEqual(TaskRunner(store, backup).run_task(task_id), "waiting")
            self.assertEqual(simulated.config.calls, 0)
