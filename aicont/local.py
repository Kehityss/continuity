"""Offline runners. The OS releases the memory lock even when a worker dies."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import subprocess
import tempfile
import time
import urllib.request

from .agents import _env, _run
from .providers import InstalledOllama, ProviderError, _local_opener


def data_dir():
    if os.getenv("LOCALAPPDATA"):
        return Path(os.environ["LOCALAPPDATA"]) / "AI-Continuity"
    xdg = os.getenv("XDG_DATA_HOME")
    base = Path(xdg) if xdg else Path.home() / ".local" / "share"
    return base / "AI-Continuity"


@contextmanager
def model_slot(timeout):
    data_dir().mkdir(exist_ok=True, parents=True)
    with (data_dir() / "local-inference.lock").open("a+b") as lock:
        if not lock.tell():
            lock.write(b"1")
            lock.flush()
        until = time.monotonic() + timeout
        while True:
            lock.seek(0)
            try:
                if os.name == "nt":
                    import msvcrt
                    msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except OSError:
                if time.monotonic() >= until:
                    raise ProviderError("local runtime busy", "timeout") from None
                time.sleep(0.2)
        yield


def gguf():
    root = Path.home() / ".ollama/models"
    manifest = root / "manifests/registry.ollama.ai/library/qwen2.5-coder/1.5b"
    if not manifest.is_file():
        return None
    for layer in json.loads(manifest.read_text(encoding="utf-8"))["layers"]:
        if (layer["mediaType"] == "application/vnd.ollama.image.model"
                and re.fullmatch(r"sha256:[0-9a-f]{64}", layer["digest"])):
            path = root / "blobs" / layer["digest"].replace(":", "-")
            if path.is_file() and path.stat().st_size == layer["size"]:
                with path.open("rb") as f:
                    if f.read(4) == b"GGUF":
                        return path
    return None


def local_chat(port, model, prompt, timeout, key=None):
    headers = {"Content-Type": "application/json"}
    if key:
        headers["Authorization"] = "Bearer " + key
    req = urllib.request.Request(f"http://127.0.0.1:{port}/v1/chat/completions",
        json.dumps({"model": model, "messages": [{"role":"user","content":prompt}],
                    "max_tokens": 768, "temperature": 0}).encode(), headers)
    with _local_opener().open(req, timeout=timeout) as response:
        choice = json.load(response)["choices"][0]
    if choice.get("finish_reason") != "stop" or choice["message"].get("tool_calls"):
        raise ProviderError("invalid local result", "unsupported")
    return choice["message"]["content"]


class LlamaCpp:
    name = "llama.cpp"
    local_runtime = True

    @staticmethod
    def binary():
        return shutil.which("llama-server") or str(data_dir() / "llama-b13710/llama-server.exe")

    def is_available(self):
        if os.name == "nt" and not os.getenv("USERPROFILE"):
            return False
        return Path(self.binary()).is_file() and gguf() is not None

    def complete(self, prompt, *, timeout=100):
        if not self.is_available():
            raise ProviderError("missing runtime", "offline")
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        key = secrets.token_hex(24)
        env = _env()
        env["LLAMA_API_KEY"] = key
        deadline = time.monotonic() + timeout
        with tempfile.TemporaryDirectory() as folder:
            p = subprocess.Popen([self.binary(), "-m", str(gguf()), "-ngl", "0", "-t", "6",
                                  "-c", "4096", "-np", "1", "--host", "127.0.0.1",
                                  "--port", str(port), "--no-webui", "--alias", "coder"],
                                 cwd=folder, env=env, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            try:
                while time.monotonic() < deadline and p.poll() is None:
                    try:
                        req = urllib.request.Request(f"http://127.0.0.1:{port}/v1/models",
                                      headers={"Authorization":"Bearer " + key})
                        with _local_opener().open(req, timeout=1) as r:
                            if any(m["id"]=="coder" for m in json.load(r)["data"]):
                                return local_chat(port, "coder", prompt, max(1,deadline-time.monotonic()), key)
                    except OSError:
                        pass
                    time.sleep(.3)
                raise ProviderError("server unavailable", "offline")
            finally:
                if p.poll() is None:
                    p.terminate()
                p.wait(timeout=10)


class LMStudio:
    name = "lmstudio"
    local_runtime = True

    def __init__(self):
        self.model = os.getenv("AICONT_LMSTUDIO_MODEL", "")

    def is_available(self):
        return bool(re.fullmatch(r"[a-zA-Z0-9_./:-]{1,96}", self.model))

    def complete(self, prompt, *, timeout=90):
        with _local_opener().open("http://127.0.0.1:1234/api/v0/models", timeout=3) as r:
            catalog = json.load(r)["data"]
        if not self.is_available() or not any(
                m.get("id")==self.model and m.get("state")=="loaded"
                and m.get("type")=="llm" and m.get("compatibility_type")=="gguf" for m in catalog):
            raise ProviderError("local weights not loaded", "missing_model")
        return local_chat(1234, self.model, prompt, timeout)


class OpenCodeLocal:
    name = "opencode-local"
    local_runtime = True
    model = "qwen3.5:4b"

    def binary(self):
        exe = shutil.which("opencode.exe" if os.name=="nt" else "opencode")
        if not exe and os.getenv("APPDATA"):
            path = Path(os.environ["APPDATA"]) / "npm/node_modules/opencode-ai/node_modules/opencode-windows-x64/bin/opencode.exe"
            if path.is_file():
                exe = str(path)
        return exe

    def is_available(self):
        return bool(os.getenv("AICONT_OPENCODE_LOCAL")=="1" and self.binary())

    def complete(self, prompt, *, timeout=180):
        if not self.is_available() or not InstalledOllama(model=self.model).installed():
            raise ProviderError("missing OpenCode runtime", "offline")
        model = "aicont/" + self.model
        config = {"enabled_providers":["aicont"], "model":model, "small_model":model,
                  "permission":{"*":"deny"}, "share":"disabled","autoupdate":False,
                  "provider":{"aicont":{"npm":"@ai-sdk/openai-compatible","name":"Local",
                      "options":{"baseURL":"http://127.0.0.1:11434/v1"},
                      "models":{self.model:{"name":"Local Qwen"}}}}}
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            env = _env()
            env.update(HOME=tmp,USERPROFILE=tmp,APPDATA=tmp,LOCALAPPDATA=tmp,XDG_CONFIG_HOME=tmp,
                       XDG_DATA_HOME=tmp,XDG_CACHE_HOME=tmp,XDG_STATE_HOME=tmp,
                       OPENCODE_CONFIG_CONTENT=json.dumps(config),OPENCODE_DISABLE_AUTOUPDATE="1",
                       OPENCODE_DISABLE_MODELS_FETCH="1",OPENCODE_DISABLE_DEFAULT_PLUGINS="1",
                       NO_PROXY="*")
            result = _run([self.binary(),"run","--pure","--format","json","--model",model,
                           "--title","AI Continuity"], tmp, timeout, env, prompt)
            if result.returncode:
                raise ProviderError("OpenCode unavailable", "offline")
            chunks = []
            for line in result.stdout.splitlines():
                event=json.loads(line)
                if event.get("type") in ("error","tool_use"):
                    raise ProviderError("unexpected event", "unsupported")
                if event.get("type")=="text":
                    chunks.append(event["part"]["text"])
            return "".join(chunks)
