"""Local CLI integrations. Never reuse a cloud thread or a default model alias."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from .providers import InstalledOllama, ProviderError
from .vault import SECRET

DEVIN_MODELS = ("SWE-2 Flash Medium", "SWE-1.6 Slow")


def executable(tool):
    native = shutil.which(tool + ".exe" if os.name == "nt" else tool)
    if os.name != "nt":
        return native
    if tool == "devin" and os.getenv("LOCALAPPDATA"):
        path = (Path(os.environ["LOCALAPPDATA"]) /
                "Programs/Devin/resources/app/extensions/windsurf/devin/bin/devin.exe")
        if path.is_file():
            return str(path)
    if native:
        return native
    if tool == "codex" and os.getenv("APPDATA"):
        root = Path(os.environ["APPDATA"]) / "npm/node_modules/@openai/codex/node_modules/@openai"
        return next((str(p) for p in root.glob("codex-win32-*/vendor/*/bin/codex.exe")), None)
    return None


def _env():
    return {k: v for k, v in os.environ.items() if k.upper() in {
        "PATH", "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "SYSTEMROOT",
        "TEMP", "TMP", "LANG", "WINDIR", "COMSPEC", "PROGRAMDATA", "PROGRAMFILES"
    }}


def _run(args, cwd, timeout, env, prompt=""):
    try:
        return subprocess.run(args, cwd=cwd, env=env, input=prompt, capture_output=True,
                              encoding="utf-8", errors="replace", timeout=timeout, check=False)
    except (OSError, subprocess.SubprocessError):
        raise ProviderError("CLI unavailable", "offline") from None


class CodexLocal:
    """Codex harness with installed Ollama weights, never a ChatGPT/API model."""
    model = "qwen3.5:4b"
    local_runtime = True
    name = "codex-local:" + model

    def is_available(self):
        return bool(executable("codex"))

    def complete(self, prompt, *, timeout=180):
        exe = executable("codex")
        if not exe or not InstalledOllama(model=self.model).installed():
            raise ProviderError("local Codex dependencies missing", "offline")
        with tempfile.TemporaryDirectory() as folder:
            env = _env()
            env.update(CODEX_HOME=folder, OLLAMA_HOST="http://127.0.0.1:11434", NO_PROXY="*")
            reply = Path(folder) / "reply.txt"
            result = _run([exe, "exec", "--oss", "--local-provider", "ollama",
                           "--model", self.model, "--sandbox", "read-only",
                           "--skip-git-repo-check", "--ephemeral", "--ignore-user-config",
                           "--no-subagents", "--web-search", "disabled",
                           "--output-last-message", str(reply), "-"],
                          folder, timeout, env, "Respond with text only. Do not use tools.\n" + prompt)
            if result.returncode or not reply.is_file() or reply.resolve() != reply:
                raise ProviderError("local Codex failed", "offline")
            return reply.read_text(encoding="utf-8").strip()


def devin_catalog():
    """Read only the supported account catalog. Never return CLI errors or account data."""
    exe = executable("devin")
    if not exe:
        return "missing", []
    with tempfile.TemporaryDirectory() as folder:
        try:
            result = _run([exe, "models", "list", "--format", "json",
                           "--process-model", "in-process"], folder, 12, _env())
        except ProviderError:
            return "unavailable", []
    if result.returncode:
        if "not logged in" in (result.stderr + result.stdout).lower():
            return "login_required", []
        return "unavailable", []
    try:
        data = json.loads(result.stdout)
    except ValueError:
        return "unsupported_catalog", []
    entries = []

    def visit(node):
        if isinstance(node, list):
            for value in node:
                visit(value)
        elif isinstance(node, dict):
            label = node.get("label") or node.get("display_name") or node.get("name")
            if label in DEVIN_MODELS:
                uid = node.get("model_uid") or node.get("uid") or node.get("id")
                # Local fail-closed contract. CLI builds may omit price evidence.
                conflicting = any(re.search(r"cost|pric|credit|multiplier|billable", key, re.I)
                                  and value not in (0, "0", "free", "Free", False)
                                  for key, value in node.items())
                free_flag = (node.get("is_free") is True and node.get("available") is True)
                free_label = (node.get("cost_summary") == "Free"
                              and node.get("cost_tier") == "Free"
                              and node.get("available", True) is True and node.get("is_free", True) is True)
                free = (not conflicting and (free_label or free_flag)
                        and isinstance(uid, str) and re.fullmatch(r"[A-Za-z0-9._-]{4,96}", uid)
                        and re.sub(r"[^a-z0-9]", "", uid.lower()) ==
                        re.sub(r"[^a-z0-9]", "", label.lower()))
                entries.append((label, uid if free else None))
            for value in node.values():
                visit(value)
    visit(data)
    return "listed" if entries else "no_exact_match", entries


class DevinLocal:
    """One explicit free UID per worker. Both variants share a quota bucket."""
    name = "devin-local"
    remote = True
    daily_limit = 25

    def is_available(self):
        return bool(os.getenv("AICONT_DEVIN_FREE_UID") and os.getenv("AICONT_DEVIN_WORKDIR")
                    and executable("devin"))

    def complete(self, prompt, *, timeout=120):
        if not self.is_available() or SECRET.search(prompt):
            raise ProviderError("unavailable", "offline")
        uid = os.environ["AICONT_DEVIN_FREE_UID"]
        folder = Path(os.environ["AICONT_DEVIN_WORKDIR"])
        if not folder.is_absolute() or not folder.is_dir() or any(folder.iterdir()):
            raise ProviderError("requires an empty trusted directory", "offline")
        status, entries = devin_catalog()
        matches = [label for label, model in entries if model == uid]
        if status != "listed" or len(matches) != 1 or matches[0] not in DEVIN_MODELS:
            raise ProviderError("exact free model not verified", "offline")
        result = _run([executable("devin"), "--process-model", "in-process",
                       "--respect-workspace-trust", "true", "--permission-mode", "normal",
                       "--model", uid, "--verbosity", "0", "--print",
                       "Only answer in text. Do not use tools, delegate or access files.\n" + prompt],
                      folder, timeout, _env())
        if result.returncode:
            msg = (result.stderr + result.stdout).lower()
            if any(x in msg for x in ("429", "rate limit", "quota", "usage limit")):
                raise ProviderError("Devin quota", "quota", 3600)
            raise ProviderError("Devin unavailable", "offline")
        return result.stdout.strip()
