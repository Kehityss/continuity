"""Explicit public tasks may use free endpoints. Local tasks never use gateways."""
import json
import os
import re
import shutil
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
from pathlib import Path

from .agents import CodexLocal, DevinLocal, _env
from .local import LlamaCpp, LMStudio, OpenCodeLocal
from .providers import (InstalledOllama, OLLAMA_DEFAULT_URL, ProviderError,
                        ProviderRegistry, _local_opener, default_registry, simulated_registry)


def _public_prompt(prompt):
    from .vault import SECRET
    if SECRET.search(prompt):
        raise ProviderError("possible credential in prompt", "fatal")


def _key(provider):
    key = os.getenv(provider.upper() + "_API_KEY")
    if not key and os.getenv("AICONT_USE_OPENCODE_KEY") == "1":
        try:
            path = Path.home() / ".local/share/opencode/auth.json"
            entry = json.loads(path.read_text(encoding="utf-8-sig"))[provider]
            if entry["type"] == "api":
                key = entry["key"]
        except (OSError, ValueError, KeyError, TypeError):
            return None
    if isinstance(key, str) and key.isascii() and key.isprintable() and key.strip():
        return key
    return None


def _retry_after(value):
    try:
        if value and value.isdecimal():
            return max(1, min(int(value), 253402300799))
        return max(1, parsedate_to_datetime(value).timestamp() - time.time())
    except (TypeError, ValueError, OverflowError, AttributeError):
        return 300


class OpenRouterFree:
    name = "openrouter/free"
    remote = True
    daily_limit = 25  # conservative per-DB ceiling, independent of provider limits
    account = "openrouter"
    url = "https://openrouter.ai/api/v1/chat/completions"
    model = "openrouter/free"

    def is_available(self):
        return bool(_key(self.account))

    def complete(self, prompt, *, timeout=30):
        _public_prompt(prompt)
        return self.chat(prompt, timeout=timeout)

    def chat(self, prompt, *, timeout, stream=False, tools=None):
        _public_prompt(prompt)
        key = _key(self.account)
        if not key:
            raise ProviderError("missing credential", "offline")
        payload = {"model": self.model, "stream": stream,
                   "messages": [{"role": "user", "content": prompt}],
                   "max_tokens": 1024}
        if self.account == "openrouter":
            payload["provider"] = {"max_price": {"prompt": 0, "completion": 0, "request": 0}}
        elif not self.is_available():
            raise ProviderError("not eligible", "offline")
        if tools:
            payload["tools"] = tools
        request = urllib.request.Request(
            self.url, json.dumps(payload).encode(),
            {"Content-Type": "application/json", "Authorization": "Bearer " + key})
        try:
            with _local_opener().open(request, timeout=timeout) as response:
                data = read_stream(response) if stream else json.load(response)
            if data.get("error"):
                code = data["error"].get("code")
                raise ProviderError("generation failed", "quota" if code == 429 else "fatal")
            choice = data["choices"][0]
            if choice["message"].get("tool_calls"):
                if tools:
                    return choice["message"]["tool_calls"]
                raise ProviderError("unexpected tools", "unsupported")
            content = choice["message"]["content"]
            if (choice.get("finish_reason") != "stop" or not isinstance(content, str)
                    or key in content or data.get("usage", {}).get("cost", 0) not in (0, None)):
                raise ProviderError("rejected response", "fatal")
            return content
        except urllib.error.HTTPError as exc:
            code = exc.code
            delay = _retry_after((exc.headers or {}).get("Retry-After"))
            exc.close()
            if code == 429:
                raise ProviderError("rate limited", "quota", delay) from None
            if code in (401, 402, 403):
                raise ProviderError("access denied", "auth") from None
            if code == 404:
                raise ProviderError("missing model", "missing_model") from None
            raise ProviderError("request refused", "fatal" if code < 500 else "offline") from None
        except (OSError, ValueError, KeyError, TypeError, IndexError, AttributeError):
            raise ProviderError("unavailable", "offline") from None


def read_stream(response):
    parts, stop = [], None
    for raw in response:
        if not raw.startswith(b"data:"):
            continue
        event = raw[5:].strip()
        if event == b"[DONE]":
            break
        data = json.loads(event)
        if data.get("error") or (data.get("usage") or {}).get("cost", 0) not in (0, None):
            raise ProviderError("bad stream", "fatal")
        for choice in data.get("choices", []):
            delta = choice.get("delta", {})
            if delta.get("tool_calls"):
                raise ProviderError("unexpected tools", "unsupported")
            parts.append(delta.get("content") or "")
            stop = choice.get("finish_reason") or stop
    return {"choices": [{"message": {"content": "".join(parts)}, "finish_reason": stop}]}


class NvidiaPrototype(OpenRouterFree):
    name = "nvidia-nim"
    account = "nvidia"
    url = "https://integrate.api.nvidia.com/v1/chat/completions"
    model = "nvidia/nemotron-3.5-lightning-30b-a3b"

    def is_available(self):
        return (os.getenv("AICONT_NIM_PROTOTYPE") == "1"
                and (_key("nvidia") or "").startswith("nvapi-"))


def antigravity_status(timeout=25):
    """Return only supported Gemini usage metadata, never raw account data."""
    exe = shutil.which("agy")
    if not exe:
        return {"status": "missing"}
    def run(*args):
        return subprocess.run([exe, *args], env=_env(), stdin=subprocess.DEVNULL,
                              capture_output=True, encoding="utf-8", errors="replace",
                              timeout=timeout, check=False)
    try:
        usage = run("usage", "--json")
        if usage.returncode:
            return {"status": "login_or_quota_check_failed"}
        data = json.loads(usage.stdout)
        groups = data["command"]["data"]["groups"]
        buckets = [b for g in groups if g["name"] == "Gemini Models" for b in g["buckets"]]
        if data.get("status") != "SUCCESS" or not buckets:
            return {"status": "unknown_plan"}
        limits, blocked = [], []
        for b in buckets:
            fraction = b["remaining_fraction"]
            reset = datetime.fromisoformat(b["reset_time"])
            if (type(fraction) not in (int, float) or not 0 <= fraction <= 1
                    or not reset.tzinfo or reset.timestamp() <= time.time()):
                return {"status": "unverified"}
            if not fraction:
                blocked.append(reset.timestamp())
            limits.append({"remaining_pct": round(100*fraction, 3),
                           "reset_utc": reset.astimezone(timezone.utc).isoformat()})
        if blocked:
            return {"status": "quota", "until": max(blocked), "limits": limits}
        models = run("models")
        if models.returncode or not re.search(r"(?m)^gemini-helium-low\s", models.stdout):
            return {"status": "model_unavailable"}
        return {"status": "included_quota", "limits": limits}
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError):
        return {"status": "unverified"}


class Antigravity:
    """Personal included-plan CLI only. Unsupported CLI versions fail closed."""
    name = "antigravity"
    remote = True
    daily_limit = 25

    def is_available(self):
        return bool(os.getenv("AICONT_AGY_INCLUDED") == "1" and shutil.which("agy"))

    def complete(self, prompt, *, timeout=60):
        _public_prompt(prompt)
        if not self.is_available():
            raise ProviderError("included plan unavailable", "offline")
        env = {k: v for k, v in os.environ.items() if k.upper() in {
            "PATH", "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "SYSTEMROOT",
            "TEMP", "TMP", "LANG", "WINDIR", "COMSPEC"}}
        with tempfile.TemporaryDirectory() as cwd:
            help_result = subprocess.run(
                [shutil.which("agy"), "--help"], cwd=cwd, env=env,
                stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8",
                errors="replace", timeout=min(timeout, 5), check=False)
            if not re.search(r"(?m)^\s*--settings\b", help_result.stdout + help_result.stderr):
                raise ProviderError("cannot disable credit overages", "offline")
            state = antigravity_status(min(timeout, 30))
            if state["status"] == "quota":
                raise ProviderError("quota unavailable", "quota", max(1, state["until"] - time.time()))
            if state["status"] != "included_quota":
                raise ProviderError("no confirmed allowance", "offline")
            result = subprocess.run(
                [shutil.which("agy"), "--settings", '{"useG1Credits":false}',
                 "--model", "gemini-helium-low", "--sandbox", "--mode", "plan", "--disable-slash-commands",
                 "--print-timeout", f"{max(1, int(timeout))}s",
                 "--print", "Answer only with text. Do not use tools or files.\n" + prompt],
                cwd=cwd, env=env, stdin=subprocess.DEVNULL, capture_output=True,
                encoding="utf-8", errors="replace", timeout=timeout, check=False)
        if result.returncode:
            error = (result.stdout + result.stderr).lower()
            if any(word in error for word in ("quota", "rate limit", "insufficient credits", "429")):
                raise ProviderError("quota unavailable", "quota", 900)
            raise ProviderError("CLI unavailable", "offline")
        return result.stdout.strip()


ORDER = ("antigravity", "devin-local", "codex-subscription", "nvidia-nim",
         "openrouter/free", "groq", "gemini", "cloudflare", "huggingface",
         "colab", "kaggle", "codex-local", "opencode-local", "ollama", "llama.cpp", "lmstudio")


def priority():
    names = [s.strip() for s in os.getenv("AICONT_PRIORITY", "").split(",") if s.strip()]
    if len(set(names)) != len(names) or set(names) - set(ORDER):
        raise ValueError("invalid provider priority")
    return names + [n for n in ORDER if n not in names]


def registry_for(route: str) -> ProviderRegistry:
    if route == "legacy":
        return default_registry()
    if route == "simulate":
        return simulated_registry()
    if route not in ("public", "local"):
        raise ValueError("unknown route")
    registry = ProviderRegistry()
    if route == "public":
        for adapter in (Antigravity(), DevinLocal(), NvidiaPrototype(), OpenRouterFree()):
            if adapter.is_available():
                registry.register(adapter)
    if os.getenv("AICONT_CODEX_LOCAL") == "1" and CodexLocal().is_available():
        registry.register(CodexLocal())
    url = os.getenv("AICONT_OLLAMA_URL", OLLAMA_DEFAULT_URL)
    models = os.getenv("AICONT_OLLAMA_MODEL", "qwen2.5-coder:1.5b,qwen2.5-coder:7b,qwen3.5:4b")
    for model in dict.fromkeys(item.strip() for item in models.split(",")):
        adapter = InstalledOllama(url, model)
        adapter.auto_size = "AICONT_OLLAMA_MODEL" not in os.environ
        registry.register(adapter)
    for adapter in (OpenCodeLocal(), LlamaCpp(), LMStudio()):
        try:
            if adapter.is_available():
                registry.register(adapter)
        except (ValueError, KeyError, OSError):
            continue
    order = priority()
    result = ProviderRegistry()
    for adapter in sorted(registry.providers, key=lambda p: order.index(p.name.split(":")[0])):
        result.register(adapter)
    return result


def directed(route, via):
    """Pin a single step. Never silently swap the requested runtime."""
    if route not in ("public", "local"):
        raise ValueError("step selection requires a real task")
    reg = ProviderRegistry()
    if via == "ollama":
        for adapter in registry_for("local").providers:
            if isinstance(adapter, InstalledOllama):
                reg.register(adapter)
        return reg
    adapter = {"codex": CodexLocal, "devin": DevinLocal, "antigravity": Antigravity,
               "nvidia": NvidiaPrototype, "openrouter": OpenRouterFree,
               "opencode": OpenCodeLocal, "llama.cpp": LlamaCpp, "lmstudio": LMStudio}[via]()
    if (getattr(adapter, "remote", False) and route != "public") or not adapter.is_available():
        raise ValueError("provider unavailable for route")
    reg.register(adapter)
    return reg
