"""Declarative per-step output validation (stdlib only).

A step may carry a ``validate_spec`` — a comma-separated list of clauses —
declared at submit time and stored on the step row. The runner evaluates
the spec against the checkpoint output immediately after the checkpoint
commits and again at every approval-gate check, so injected or
human-approved checkpoints cannot bypass validation.

Clauses:
    nonempty                  output has non-whitespace content
    maxlen=N                  len(output) <= N
    contains=TEXT             TEXT appears verbatim in output
    regex=PATTERN             re.search(PATTERN, output) matches
    json                      output parses as JSON
    json_keys=k1|k2|...       parsed JSON object contains all keys
    py_ast                    output parses as a Python module (ast.parse)
    py_allow=name1|name2|...  AST contains only allowlisted top-level
                              function defs; imports limited to
                              PY_IMPORT_ALLOWLIST

Spec syntax notes: clauses are comma-separated. ``contains=`` and
``regex=`` values may contain commas — a segment that does not begin a
recognised clause is folded back into the previous clause. An unknown
clause fails closed (the step can never pass).

Failure reporting is deliberately minimal: ``"<clause>: <short reason>"``.
Raw outputs are never echoed — they are already plaintext in the db and
errors must not amplify them into logs.
"""

from __future__ import annotations

import ast
import json
import re
from typing import Optional

# Fixed stdlib surface a py_allow step may import. Excludes anything with
# ambient authority or side effects (os, sys, subprocess, socket, ...).
PY_IMPORT_ALLOWLIST = frozenset({
    "math", "json", "re", "datetime", "collections", "itertools",
    "functools", "operator", "string", "textwrap", "decimal",
    "fractions", "statistics", "heapq", "bisect", "copy", "enum",
    "dataclasses", "typing", "cmath", "pathlib",
})

_CLAUSE_NAMES = frozenset({
    "nonempty", "maxlen", "contains", "regex", "json", "json_keys",
    "py_ast", "py_allow",
})

# A segment starts a new clause only if it begins with a known clause head.
_CLAUSE_START = re.compile(
    r"^(?:nonempty|maxlen=|contains=|regex=|json_keys=|py_allow="
    r"|json$|py_ast$)"
)


def parse_spec(spec: str) -> list[tuple[str, str]]:
    """Split a spec into (name, arg) clauses. Raises ValueError on syntax."""
    raw: list[str] = []
    for part in (p.strip() for p in spec.split(",") if p.strip()):
        if _CLAUSE_START.match(part) or not raw:
            raw.append(part)
        else:
            raw[-1] += "," + part
    clauses: list[tuple[str, str]] = []
    for item in raw:
        name, sep, arg = item.partition("=")
        name, arg = name.strip(), arg.strip()
        if name not in _CLAUSE_NAMES:
            raise ValueError(f"unknown validator clause: {name!r}")
        if name in ("nonempty", "json", "py_ast"):
            if sep:
                raise ValueError(f"clause {name} takes no argument")
            arg = ""
        elif name == "maxlen":
            try:
                n = int(arg)
            except ValueError:
                raise ValueError("maxlen requires an integer") from None
            if n < 1:
                raise ValueError("maxlen must be >= 1")
        elif name in ("contains", "regex"):
            if not arg:
                raise ValueError(f"clause {name} requires a value")
        elif name in ("json_keys", "py_allow"):
            if not arg:
                raise ValueError(f"clause {name} requires a | separated list")
        clauses.append((name, arg))
    if not clauses:
        raise ValueError("empty validator spec")
    return clauses


def canonical_spec(spec: str) -> str:
    """Validated, normalized spec string for storage."""
    return ",".join(
        name if not arg else f"{name}={arg}"
        for name, arg in parse_spec(spec)
    )


def _check_py_allow(names: set[str], output: str) -> Optional[str]:
    allowed_funcs = {n for n in names if n}
    try:
        tree = ast.parse(output)
    except SyntaxError as e:
        return f"py_allow: syntax error line {e.lineno}"
    for node in tree.body:
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
            if node.name not in allowed_funcs:
                return f"py_allow: def {node.name!r} not allowlisted"
        elif isinstance(node, ast.Import):
            for alias in node.names:
                root = alias.name.split(".")[0]
                if root not in PY_IMPORT_ALLOWLIST:
                    return f"py_allow: import {root!r} not allowed"
        elif isinstance(node, ast.ImportFrom):
            root = (node.module or "").split(".")[0]
            if node.level or root not in PY_IMPORT_ALLOWLIST:
                return f"py_allow: import from {root or 'relative'!r} not allowed"
        else:
            kind = type(node).__name__
            return f"py_allow: top-level {kind} not allowed"
    return None


def _check(name: str, arg: str, output: str):
    if name == "nonempty":
        return None if output.strip() else "empty output"
    if name == "maxlen":
        n = int(arg)
        return None if len(output) <= n else f"length {len(output)} > {n}"
    if name == "contains":
        return None if arg in output else "required text absent"
    if name == "regex":
        try:
            return None if re.search(arg, output) else "no regex match"
        except re.error:
            return "invalid regex pattern"
    if name == "json":
        try:
            json.loads(output)
            return None
        except (ValueError, TypeError):
            return "not valid JSON"
    if name == "json_keys":
        try:
            data = json.loads(output)
        except (ValueError, TypeError):
            return "not valid JSON"
        if not isinstance(data, dict):
            return "JSON is not an object"
        want = {k for k in arg.split("|") if k}
        missing = sorted(want - set(data))
        return None if not missing else f"missing keys: {','.join(missing)}"
    if name == "py_ast":
        try:
            ast.parse(output)
            return None
        except SyntaxError as e:
            return f"syntax error line {e.lineno}"
    if name == "py_allow":
        return _check_py_allow(set(arg.split("|")), output)
    return f"unknown clause {name!r}"  # unreachable via parse_spec


def validate_output(spec: str, output: str) -> Optional[str]:
    """Return ``"<clause>: <reason>"`` on failure, None on pass.

    An unparsable spec fails closed rather than silently passing.
    """
    try:
        clauses = parse_spec(spec)
    except ValueError as e:
        return f"spec: {e}"
    for name, arg in clauses:
        reason = _check(name, arg, output)
        if reason is not None:
            return f"{name}: {reason}"
    return None
