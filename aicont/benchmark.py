"""Sequential synthetic Ollama tests. Report measurements only, never model text."""
import ast
from datetime import datetime, timezone
import json
import re
import time
import urllib.request

from .providers import InstalledOllama


def measure(model):
    adapter = InstalledOllama(model=model)
    if not adapter.installed():
        raise ValueError("missing local model")
    ctx = 4096 if model.endswith("1.5b") else 8192
    opts = {"num_ctx": ctx, "num_predict": 128, "temperature": 0, "num_gpu": 0, "num_thread": 6}
    def request(endpoint, **kwargs):
        payload = json.dumps(dict(model=model, options=opts, **kwargs)).encode()
        req = urllib.request.Request(adapter.base_url + "/api/" + endpoint, payload,
                                     {"Content-Type": "application/json"})
        return adapter._opener.open(req, timeout=180)

    report = {"model": model, "context": ctx, "verified_utc": datetime.now(timezone.utc).isoformat()}
    try:
        with request("show") as resp:
            info = json.load(resp)
            report["quant"] = info["details"]["quantization_level"]
            report["model_context"] = next((v for k,v in info["model_info"].items()
                                            if k.endswith(".context_length")), None)
            report["capabilities"] = info.get("capabilities", [])
        start = time.monotonic()
        chunks = []
        with request("generate", stream=True, think=False, keep_alive="2m",
                     prompt="Return only Python code. Define def triple(x) returning x * 3. No explanation.") as resp:
            for line in resp:
                item = json.loads(line)
                if item.get("response"):
                    chunks.append(item["response"])
        report.update(seconds=round(time.monotonic()-start, 2), chunks=len(chunks),
                      streaming=len(chunks)>1 and item.get("done") is True,
                      tokens_per_s=round(item["eval_count"]*1e9 / item["eval_duration"], 2))
        src = re.sub(r"^" + chr(96)*3 + r"(?:python)?\s*|\s*" + chr(96)*3 + "$", "", "".join(chunks).strip())
        try:
            report["code"] = ast.dump(ast.parse(src)) == ast.dump(ast.parse("def triple(x): return x*3"))
        except SyntaxError:
            report["code"] = False
        if "tools" in report["capabilities"]:
            tool = {"type":"function","function":{"name":"lookup","description":"Look up a number",
                    "parameters":{"type":"object","properties":{"n":{"type":"integer"}},"required":["n"]}}}
            with request("chat", stream=False, think=False, tools=[tool],
                         messages=[{"role":"user","content":"Call lookup exactly once with n=17."}]) as resp:
                calls = json.load(resp)["message"].get("tool_calls", [])
                report["tool_call"] = (len(calls)==1 and calls[0]["function"]["name"]=="lookup"
                                       and calls[0]["function"]["arguments"]=={"n":17})
        else:
            report["tool_call"] = "unsupported"
    finally:
        with request("generate", keep_alive=0, stream=False):
            pass
    return report


if __name__ == "__main__":
    for name in ("qwen2.5-coder:1.5b", "qwen3.5:4b", "qwen2.5-coder:7b"):
        try:
            print(json.dumps(measure(name)), flush=True)
        except Exception as exc:
            print(json.dumps({"model": name, "error": type(exc).__name__}), flush=True)
