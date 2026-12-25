"""Provider registry and adapter interface.

A provider is anything that can turn a prompt string into an output string.
Remote adapters and route selection live in routing.py.

Built-in adapters:
  - SimulatedProvider  : deterministic/test double, no network.
  - OllamaProvider     : OPT-IN only. Talks to http://127.0.0.1:11434 and is
                         constructed only when explicitly enabled. It is never
                         instantiated by the registry defaults.
"""

from __future__ import annotations

import json
import os
import re
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from typing import Optional, Protocol, runtime_checkable

OLLAMA_DEFAULT_URL = "http://127.0.0.1:11434"
OLLAMA_ENABLE_ENV = "AICONT_ENABLE_OLLAMA"


class ProviderError(Exception):
    """Raised by adapters. `kind` drives engine retry/fallback policy."""

    def __init__(self, message: str, kind: str = "transient", retry_after: float = 0):
        super().__init__(message)
        # transient -> retry same provider before falling back
        # fatal    -> skip to next provider immediately
        # offline  -> provider unreachable; treat like fatal for this round
        self.kind = kind if kind in ("transient", "fatal", "offline", "quota", "auth",
                                     "timeout", "unsupported", "missing_model") else "fatal"
        self.retry_after = retry_after


@runtime_checkable
class ProviderAdapter(Protocol):
    name: str

    def is_available(self) -> bool:
        """Cheap, non-blocking liveness check."""
        ...

    def complete(self, prompt: str, *, timeout: float = 30.0) -> str:
        """Return the model output for `prompt`. Raise ProviderError on failure."""
        ...


class ProviderRegistry:
    """Ordered provider list. Order = fallback priority."""

    def __init__(self) -> None:
        self._providers: list[ProviderAdapter] = []

    def register(self, provider: ProviderAdapter) -> None:
        self._providers.append(provider)

    @property
    def providers(self) -> list[ProviderAdapter]:
        return list(self._providers)

    def available(self) -> list[ProviderAdapter]:
        return [p for p in self._providers if _safe_available(p)]


def _safe_available(p: ProviderAdapter) -> bool:
    try:
        return bool(p.is_available())
    except Exception:
        return False


# ---------------------------------------------------------------------------
# Simulated provider (deterministic, synthetic data only)
# ---------------------------------------------------------------------------

@dataclass
class SimConfig:
    name: str = "sim-alpha"
    # Number of leading complete() calls that raise before succeeding.
    fail_first: int = 0
    # If >0, is_available() returns False (simulated offline).
    offline: bool = False
    # If set, complete() raises ProviderError(kind=fatal_kind) instead.
    fatal_kind: Optional[str] = None
    # Deterministic output template; {prompt} is substituted.
    template: str = "[{name}] echo: {prompt}"
    calls: int = 0


class SimulatedProvider:
    """Scriptable provider for tests and offline demos. Never touches network."""

    def __init__(self, config: Optional[SimConfig] = None):
        self.config = config or SimConfig()
        self.name = self.config.name

    def is_available(self) -> bool:
        return not self.config.offline

    def complete(self, prompt: str, *, timeout: float = 30.0) -> str:
        c = self.config
        c.calls += 1
        if c.offline:
            raise ProviderError(f"{self.name} is offline", kind="offline")
        if c.fatal_kind:
            raise ProviderError(f"{self.name} fatal: {c.fatal_kind}", kind=c.fatal_kind)
        if c.calls <= c.fail_first:
            raise ProviderError(
                f"{self.name} transient failure #{c.calls}", kind="transient"
            )
        return c.template.format(name=self.name, prompt=prompt)


# ---------------------------------------------------------------------------
# Ollama adapter — explicit opt-in, localhost only
# ---------------------------------------------------------------------------

class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """Refuse all redirects: a local daemon must never bounce us elsewhere."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def _local_opener() -> urllib.request.OpenerDirector:
    """Opener with proxies disabled and redirects refused."""
    return urllib.request.build_opener(
        urllib.request.ProxyHandler({}),  # ignore http_proxy/https_proxy env
        _NoRedirect(),
    )


def _validate_local_url(raw: str) -> str:
    """Fail-closed validation: only literal http://127.0.0.1:<port>.

    Rejects other hosts (localhost, 0.0.0.0, ::1, DNS names, IPv6), any
    credentials, paths, query strings, fragments, non-http schemes, and
    missing/invalid ports — before any request is attempted.
    """
    try:
        parts = urllib.parse.urlsplit(raw.strip())
        port = parts.port  # raises ValueError on malformed port
    except ValueError:
        raise ValueError("invalid Ollama URL") from None
    if parts.scheme != "http":
        raise ValueError(
            f"Ollama URL must use http:// (got {parts.scheme or 'none'})"
        )
    if parts.username is not None or parts.password is not None:
        raise ValueError("Ollama URL must not contain credentials")
    if parts.path not in ("", "/"):
        raise ValueError("Ollama URL must not contain a path")
    if parts.query:
        raise ValueError("Ollama URL must not contain a query string")
    if parts.fragment:
        raise ValueError("Ollama URL must not contain a fragment")
    if parts.hostname != "127.0.0.1":
        raise ValueError(
            f"Ollama URL must be literal 127.0.0.1 "
            f"(got {parts.hostname or 'none'})"
        )
    if port is None or not (1 <= port <= 65535):
        raise ValueError("Ollama URL must include a valid port")
    return f"http://127.0.0.1:{port}"


class OllamaProvider:
    """Adapter for a local Ollama daemon. OPT-IN: construct only via
    `OllamaProvider.from_env()`, which returns None unless the operator sets
    AICONT_ENABLE_OLLAMA=1.

    Fail-closed networking: the base URL must be exactly
    ``http://127.0.0.1:<port>`` — no other host, credentials, path, query,
    or fragment. All requests go through an opener with proxies disabled
    and redirects refused, so a compromised/misconfigured daemon or env
    var cannot bounce traffic to a remote host. Sends only the prompt text
    the task already contains — no project files, env, or secrets."""

    def __init__(self, base_url: str = OLLAMA_DEFAULT_URL, model: str = "llama3.2"):
        self.base_url = _validate_local_url(base_url)
        if not re.fullmatch(r"[a-zA-Z0-9._/-]{1,70}(:[a-zA-Z0-9._-]{1,32})?", model) or "cloud" in model.lower():
            raise ValueError("expected a local model name")
        self.model = model
        self.name = f"ollama:{model}"
        # Single opener for both endpoints: no proxies, no redirects.
        self._opener = _local_opener()

    @classmethod
    def from_env(cls) -> Optional["OllamaProvider"]:
        if os.environ.get(OLLAMA_ENABLE_ENV) != "1":
            return None
        url = os.environ.get("AICONT_OLLAMA_URL", OLLAMA_DEFAULT_URL)
        model = os.environ.get("AICONT_OLLAMA_MODEL", "llama3.2")
        # Invalid AICONT_OLLAMA_URL raises ValueError — fail closed, never
        # silently fall back to a remote-capable default.
        return cls(base_url=url, model=model)

    def is_available(self) -> bool:
        try:
            req = urllib.request.Request(
                f"{self.base_url}/api/tags", method="GET"
            )
            with self._opener.open(req, timeout=2.0) as resp:
                return resp.getcode() == 200
        except Exception:
            return False

    def installed(self) -> bool:
        """Require a matching local weight file before routing real tasks."""
        with self._opener.open(f"{self.base_url}/api/tags", timeout=3) as resp:
            models = json.load(resp)["models"]
        name = self.model if ":" in self.model else self.model + ":latest"
        return any(m.get("name") == name and not m.get("remote_model")
                   and not m.get("remote_host") and m.get("details", {}).get("format") == "gguf"
                   for m in models)

    def complete(self, prompt: str, *, timeout: float = 60.0) -> str:
        payload = json.dumps(
            {"model": self.model, "prompt": prompt, "stream": False,
             "think": False, "keep_alive": 0,
             "options": {"temperature": 0, "num_predict": 1024, "num_gpu": 0,
                         "num_thread": 6, "num_ctx": 4096 if self.model.endswith("1.5b") else 8192}}
        ).encode("utf-8")
        req = urllib.request.Request(
            f"{self.base_url}/api/generate",
            data=payload,
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        try:
            with self._opener.open(req, timeout=timeout) as resp:
                data = json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as e:
            # Includes refused redirects (3xx) — surface as offline-ish
            # failure without leaking the redirect target.
            raise ProviderError(
                f"ollama refused response (HTTP {e.code})", kind="offline"
            )
        except urllib.error.URLError as e:
            raise ProviderError("ollama unreachable", kind="offline") from None
        except Exception:
            raise ProviderError("ollama request failed", kind="transient")
        if data.get("done") is False or data.get("done_reason") == "length" or data.get("error"):
            raise ProviderError("incomplete generation", kind="fatal")
        return data.get("response", "")


class InstalledOllama(OllamaProvider):
    local_runtime = True
    def complete(self, prompt: str, *, timeout: float = 60.0) -> str:
        try:
            installed = self.installed()
        except Exception:
            installed = False
        if not installed:
            raise ProviderError("local weights unavailable", kind="missing_model")
        return super().complete(prompt, timeout=timeout)


def default_registry() -> ProviderRegistry:
    """Registry used by the CLI/runner.

    Contains ONLY simulated providers unless the operator opts into Ollama
    via AICONT_ENABLE_OLLAMA=1. No remote provider is ever registered by
    default — project content never leaves the machine.
    """
    if os.environ.get(OLLAMA_ENABLE_ENV) == "1":
        from .routing import registry_for
        return registry_for("local")
    return simulated_registry()


def simulated_registry() -> ProviderRegistry:
    reg = ProviderRegistry()
    reg.register(SimulatedProvider(SimConfig(name="sim-primary", template="primary[{prompt}]")))
    reg.register(SimulatedProvider(SimConfig(name="sim-fallback", template="fallback[{prompt}]")))
    return reg
