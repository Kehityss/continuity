"""Exercise a two-step handoff through installed Ollama over loopback."""
from contextlib import closing
import os
from pathlib import Path
from tempfile import TemporaryDirectory
from aicont.mcp_server import tool_submit_task, tool_run_once, tool_get_task
from aicont.providers import InstalledOllama
from aicont.state import StateStore

def main():
    model = "qwen2.5-coder:1.5b"
    os.environ.update(AICONT_OLLAMA_MODEL=model, AICONT_OLLAMA_URL="http://127.0.0.1:11434",
                      AICONT_ENABLE_SELF_HOSTED="1", AICONT_SELF_HOSTED_MODEL=model,
                      AICONT_SELF_HOSTED_URL="http://127.0.0.1:11434")
    os.environ.pop("AICONT_SELF_HOSTED_API_KEY", None)
    assert InstalledOllama(model=model).installed(), "Required local weights unavailable"
    with TemporaryDirectory() as folder:
        db = Path(folder) / "verify.db"
        with closing(StateStore(db)) as store:
            task_id = tool_submit_task(store, {
                "goal": "Exercise two local llama inference adapters",
                "route": "local",
                "steps": [
                    {"via": "ollama", "prompt": "Write the phrase BLUE LANTERN in uppercase. Nothing else."},
                    {"via": "self-hosted", "prompt": "Repeat the two-word phrase from the previous checkpoint, with no other text."},
                ],
            })["task_id"]
            run = tool_run_once(store, {"task_id": task_id})
            result = tool_get_task(store, {"task_id": task_id, "with_outputs": True})
            providers = [row["provider"] for row in result["checkpoints"]]
            print(run["status"], providers, repr(result.get("final_reply")))
            assert run["status"] == "done"
            assert providers == ["ollama:" + model, "self-hosted"]
            assert "BLUE LANTERN" in result["final_reply"]


if __name__ == '__main__':
    main()
