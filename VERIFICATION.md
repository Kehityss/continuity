# AI-Continuity verification on 2026-12-25

Python 3.11.9 on Windows. Baseline before changes ran 31 tests with 30
passes and one opt-in Ollama skip. The original test file is unchanged.
No Marrow files, provider configuration files or installed models were changed.

## Re-verification addendum (same day, later pass)

- `test_actual_process_exit_after_checkpoint` failed with
  `OSError: [WinError 87]` because `StoreCase.setUp` clears `os.environ`
  for the whole test and Windows `CreateProcess` requires `SystemRoot`.
  The test now passes an explicit minimal child environment
  (`_CHILD_ENV`, captured at import time before patching). No production
  code changed.
- Re-run results after the fix:
  - `python -m unittest discover -s tests` → **63 tests, 62 pass,
    1 opt-in Ollama skip, 0 failures** (~5.1s).
  - `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
    **63 tests, all pass, 0 skips** (~8.7s).
- CLI smoke on the `local` route: submit → `run --once` → `result`
  completed via real `ollama:qwen2.5-coder:1.5b` (checkpoint provider
  field confirms the real adapter, not a simulator). Temp db removed.
- Still open (external, not code): live Antigravity handoff (per-run
  credit control unavailable), Devin model run (`login_required`),
  OmniRoute/FreeLLMAPI routing policy verification.

## Approval-gates addendum (v0.4.0)

Per-step human approval gates added (`needs_approval` step flag,
`awaiting_approval` task status, `approve`/`reject` store methods and CLI
commands, `--approval IDX` on submit). The gate is evaluated at the top of
every drive-loop iteration, so checkpoints injected by handoffs or foreign
writers cannot bypass it. `approve` only clears completed gated steps —
a not-yet-run step cannot be pre-approved (caught by
`test_multiple_gates_each_require_approval` during development).
`reject` deletes the step's checkpoint and resets it to pending.
Awaiting tasks hold no lease and are not claimable.

- `python -m unittest discover -s tests` → **70 tests, 69 pass,
  1 opt-in Ollama skip, 0 failures** (~5.1s).
- CLI smoke: `submit --approval 0` → `run --once` → status
  `awaiting_approval` → `approve` → `run --once` → `done` with 2
  checkpoints. Temp db removed.
- Opt-in Ollama suite re-run after cleanup: `AICONT_ENABLE_OLLAMA=1
  python -m unittest discover -s tests` → **70 tests, all pass, 0 skips**
  (~6.5s) with `qwen2.5-coder:1.5b` present.
- Follow-up cleanup: removed dead unfenced `advance_step()` (no callers);
  `status` output now includes `pending_approval` step index.

## Output-validation addendum (v0.5.0)

Declarative per-step output validation added (`aicont/validate.py`,
`validate_spec`/`validate_retries` step columns via the same idempotent
ALTER migration, `--validate IDX=SPEC` on submit,
`--on-validate-fail retry|park` on run). Clauses: `nonempty`, `maxlen=N`,
`contains=TEXT`, `regex=PATTERN`, `json`, `json_keys=k1|k2`, `py_ast`,
`py_allow=name1|name2` (top-level defs allowlist + fixed stdlib import
allowlist, reusing the demo's AST-check idea). Specs are re-evaluated at
the top of every drive-loop iteration after the approval gate, so
injected and human-approved checkpoints cannot bypass them. Failure
defaults to discard+retry within `max_step_attempts`; `park` keeps the
output, converts the step into an approval gate and awaits review.
Errors persist `clause: reason` only — no raw output echo.

- `python -m unittest discover -s tests` → **82 tests, 81 pass,
  1 opt-in Ollama skip, 0 failures** (~4.9s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **82 tests, all pass, 0 skips** (~6.9s).
- CLI smoke: `submit --validate '0=json_keys=answer,nonempty'` →
  `run --once --on-validate-fail park` → `awaiting_approval` with the
  rejected output retained → `reject` → re-run → re-parked at the gate.
  Temp dbs removed.

## Validation hardening addendum (v0.5.1)

Docs + visibility pass, no new features:

- Retry budgets clarified and separated: `validate_retries` (persisted
  per step) now has its own cap `max_validate_retries` (RunnerConfig
  default 3, `--max-validate-retries` on `run`). Both `retry` and `park`
  modes consume it — park mode previously never counted, so repeated
  approve/re-validate cycles could park forever. On cap exhaustion the
  step fails in either mode. `attempts`/`max_step_attempts` still bound
  provider-call failures; the two budgets are independent. Neither cap
  is persisted (runtime policy, same as other RunnerConfig limits).
- `validate_error` step column (idempotent migration) persists
  `clause: reason` only; `status <id>` now lists per-step
  `validate_spec`/`validate_retries`/`validate_error` for spec'd steps.
- README gained a "Validator spec grammar" subsection pinning the
  comma-folding rule (comma continues the value unless the next segment
  begins a recognised clause head — `contains=foo,maxlen=10` is two
  clauses; no escape syntax), top-level-only `json_keys`, fail-closed
  unknown clauses, and the explicit "approval is not an override /
  no accept-invalid path" policy in both gate and validation sections.
- `py_allow` caveat made unmissable: static AST check, not a sandbox;
  safety comes from outputs never being executed.
- Remaining gaps notes `_first_invalid_step` is O(done steps ×
  iterations), cacheable later by (output hash, spec hash).

- `python -m unittest discover -s tests` → **86 tests, 85 pass,
  1 opt-in Ollama skip, 0 failures** (~4.9s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **86 tests, all pass, 0 skips**.
- New tests: cap fires in retry mode (2 calls, `failed`), cap fires in
  park mode (park → approve → `failed`, checkpoint discarded), status
  fields present with no raw output, ambiguous-comma cases match the
  documented rule.

## Contention backoff/metrics addendum (v0.6.0)

Closed the last documented runner gap — silent CONTENDED:

- `run_task` now sleeps a bounded jittered interval on a lost claim
  (`RunnerConfig.contend_min_secs`/`contend_max_secs`, defaults
  0.05–0.25s, injectable `sleep` and `rng`) before returning
  `CONTENDED`, so a contended runner cannot spin hot.
- New persisted `tasks.contended_count` column (idempotent migration);
  incremented atomically per CONTENDED result — a metric, not fenced
  state. `contention_stats()` gives database-wide totals.
- New `metrics` CLI subcommand reports `contention_count`,
  `tasks_contended`, and the configured backoff bounds.
- README prose fixes: exact cap arithmetic (park on N-1 validation
  failures, fail on Nth), persisted-retries vs runtime-cap restart
  interaction, and the unrepresentable-string cases for `contains=`/
  `regex=` values (comma + clause head, no escape syntax).

- `python -m unittest discover -s tests` → **91 tests, 90 pass,
  1 opt-in Ollama skip, 0 failures** (~5.2s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **91 tests, all pass, 0 skips** (~7.0s).
- New `tests/test_contention.py` (5 tests): exactly-one-winner +
  bounded injected sleep, per-CONTENDED counter, no-spin bound,
  metrics output, uncontended path unchanged.

## Dependency-gating addendum (v0.7.0)

Conditional steps implemented with sequential execution preserved:

- `depends_on` step column (JSON array, additive migration; NULL =
  prior behavior). Deps must be lower indices — forward/self/negative
  rejected at submit. CLI `--depends-on IDX=DEPS`.
- New step status `skipped`: dep all-done → run; any dep
  failed/skipped → fenced `mark_step_skipped`, no provider call, no
  checkpoint. Transitive skips work. `skipped` is terminal per-step,
  not per-task — the task reaches `done` when all non-skipped steps
  are done (policy confirmed and documented).
- `pending_step_index` now requires `status='pending'` so terminal
  step states can't be rescheduled. `approve` only unparks when it
  actually approved a gate — approve/reject on skipped steps refused
  (CLI exits nonzero). `status <id>` exposes per-step status/skipped/
  depends_on.
- Note: a step `failed` status currently only arises from terminal
  task failure or foreign writes — the dep-on-failed skip rule is
  exercised via injected state in tests and is forward-looking.

- `python -m unittest discover -s tests` → **100 tests, 99 pass,
  1 opt-in Ollama skip, 0 failures** (~5.8s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **100 tests, all pass, 0 skips** (~7.5s).
- New `tests/test_branching.py` (9 tests) covering every required case.
- CLI smoke: `submit --depends-on '1=0'` → `run --once` → `done`;
  `status <id>` shows per-step depends_on arrays.

## Repo-hygiene addendum (release prep, no network)

- Secret/PII scan of the working tree: **no real secrets found**. Only
  env-var *names* (`OPENROUTER_API_KEY`, `AICONT_DEVIN_FREE_UID`),
  dummy test values (`"dummy-secret"`, `"fake"`), and public model UIDs
  (`swe-2-flash-medium`, `swe-1-6-slow` — model identifiers, not
  credentials). No literal `C:\Users\...` paths, no `*.db`/`*.sqlite`
  files, no `.obsidian/`, no vault snapshots or handoff notes in the
  tree. Nothing needed rotation; nothing was rewritten.
- Personal identifiers kept deliberately: vault names `Vikas - Main
  Brain` / `Vikas - Brain` appear in `aicont/vault.py` (functional
  vault detection), README and this file. The remote repo is private,
  and `vault.py` needs the names to find the vault — redacting code
  would break the feature. Revisit before any public mirror.
- `.gitignore` added covering `*.db(-wal/-shm)`, `*.sqlite*`,
  `__pycache__/`, `*.pyc`, `.venv/`, `venv/`, `.obsidian/`,
  `AI Continuity - *.md`, `nul`, `%DB%`, `Thumbs.db`, `Desktop.ini`,
  `*.log`. `*.md` docs stay tracked.
- Git: `git init -b main`, one initial commit (`c566e58`), annotated
  tags `v0.4.0`–`v0.7.0`, remote `origin` =
  `https://github.com/Kehityss/continuity.git`. **No fetch/push/
  authentication was performed** — remote-facing steps are left to the
  operator.
- DB-location note (superseded by v0.7.1 addendum below): at hygiene
  time `cli.DEFAULT_DB` was the CWD-relative `aicont.db`.
- Explicit statement: **no database, vault artifact, or secret is
  tracked** in the initial commit (verified via `git ls-files`).

## Default-DB-path addendum (v0.7.1)

The CWD-relative `aicont.db` footgun is closed:

- Default DB is now the per-user data dir —
  `%LOCALAPPDATA%\AI-Continuity\aicont.db` on Windows,
  `$XDG_DATA_HOME/AI-Continuity/aicont.db` (or
  `~/.local/share/AI-Continuity/aicont.db`) elsewhere
  (`local.data_dir()` gained XDG_DATA_HOME support). Parent dir is
  created on first use by the existing `StateStore` mkdir.
- Precedence: `--db` > `AICONT_DB` env > per-user default.
- Backward compat: a legacy `./aicont.db` in the CWD produces a
  one-line stderr notice (pass `--db` or move it) when the new default
  does not yet exist — never a silent switch.
- Cloud-sync guard: any resolved path under a OneDrive env root or
  containing `OneDrive`/`Dropbox`/`Google Drive`/`iCloud` path markers
  prints a one-line stderr warning; `--quiet` suppresses both notices.
- `tests/test_defaults.py` (10 tests): per-user resolution under
  isolated LOCALAPPDATA/XDG_DATA_HOME, env/flag precedence, legacy
  notice on/off, cloud warning via env root and via path substring,
  quiet suppression, and an end-to-end submit/run/status with no
  `--db` against a temp LOCALAPPDATA.

- `python -m unittest discover -s tests` → **110 tests, 109 pass,
  1 opt-in Ollama skip, 0 failures** (~5.5s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **110 tests, all pass, 0 skips**.

## Roles/profiles addendum (v0.8.0)

Foundation for a role-based worker swarm — roles + profiles only; no
orchestrator, no parallel steps, sequential execution preserved:

- `tasks.role TEXT` (nullable) via the idempotent migration; NULL =
  any worker can claim. `submit --role NAME` validates
  `[a-z0-9_-]{1,32}`; invalid rejected at submit/run.
- `due_tasks(role=NAME)` returns role=NAME **or** role IS NULL —
  unroled work is for anyone, role-tagged work is for that role only.
  `run --role NAME` filters `run_due`; no `--role` claims anything
  (backward compatible — the full pre-existing suite passes untouched).
- New `profiles` table (`role` PK, `route`, `validate_spec`,
  `max_validate_retries`, `notes`) + `profile set/show/list/delete`
  CLI. Precedence at submit: explicit flag > profile > default;
  profile `validate_spec` fills steps lacking `--validate`; profile
  `max_validate_retries` is the `run --role` default cap. Profiles are
  convenience, never a lock.
- `status` shows `role` per task and supports `status --role NAME`
  (same unroled-inclusive filter).
- Sizing is documented, not enforced: README "Worker swarm" gives the
  30-process PowerShell pattern and the honest ceiling (2–6 local
  Ollama contexts, 25 attempts/day/remote adapter → 4–8 active
  inference workers). No worker-count cap in code.
- `tests/test_swarm.py` (11 tests): v0.7→v0.8 migration idempotency,
  role persist/validation, due_tasks filter semantics, role-claim
  isolation, no-role backward compat, CONTENDED backoff under role
  filtering, profile CRUD round-trip (store + CLI), profile defaults
  with flag override, and a two-worker end-to-end with zero
  cross-claiming.

- `python -m unittest discover -s tests` → **121 tests, 120 pass,
  1 opt-in Ollama skip, 0 failures** (~5.7s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **121 tests, all pass, 0 skips** (~8.1s).

## Fan-out addendum (v0.9.0)

Parent/child fan-out with join steps — the orchestrator primitive:

- `tasks.parent_id TEXT` (nullable) + `steps.is_join` via the
  idempotent migration; v0.1–v0.8 dbs open unchanged.
- `submit --parent TASK_ID` (parent must exist; ancestor chain checked
  defensively against cycles) and `submit --join IDX` (repeatable).
  Children are ordinary tasks — role/validate/approval/deps unchanged;
  nesting allowed, depth uncapped but untested.
- Join steps make no provider call and write no checkpoint. Drive
  loop: all children terminal+done (or zero children) →
  `mark_join_done` (fenced, no checkpoint); any child failed →
  `--on-step-failure` policy (`fail` default → join+task fail;
  `continue` → join `skipped`, dependents skip via dep gating);
  any child non-terminal → parent parks `waiting` at
  `now + --join-poll` (default 5s, clamped 0.1–300s), lease released.
- `--on-step-failure continue` is new and also applies to
  provider-exhausted steps (marked skipped rather than failing task).
- `status <id>` adds `parent_id`, `children.{total,by_status}`, and
  per-step `join`; `status --parent ID` lists children.
- `tests/test_fanout.py` (13 tests): v0.8 migration idempotency,
  3-child join, child-fail default/continue policies, approval-gated
  child blocking the join, zero-children join, nesting, join fencing,
  restart survival, missing-parent/cycle rejection, CLI submit+status,
  and a two-role-worker fan-out with zero cross-claiming.

- `python -m unittest discover -s tests` → **134 tests, 133 pass,
  1 opt-in Ollama skip, 0 failures** (~6.0s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **134 tests, all pass, 0 skips** (~8.3s).

## Children-results addendum (v0.10.0)

Cross-child data passing — the join now feeds child outputs back into
the parent's prompt context:

- `StateStore.children_results(parent_id)`: ordered per-child entries
  `{child_id, role, status, last_checkpoint}` where last_checkpoint is
  the child's highest-index checkpoint (`step_index`, `output`,
  `provider`, `created_at`) or `None`. Children that produced nothing
  are listed, not omitted. Derived from existing tables — no schema
  changes.
- `checkpoint_prompt` injects a `"children"` block into the reference
  JSON for steps positioned after a passed join (done or skipped).
  Pre-join steps and join-less tasks are unchanged; simulate/legacy
  bare-instruction paths still apply when no block exists.
- Budget: shares the existing 12,000-char reference budget; newest
  children get priority, oldest outputs truncate first inside the
  `output` string with `"truncated": true` — JSON always valid, every
  child entry present. Prompt context only: not checkpointed, not
  validated, not executed.
- `status <id> --children` shows per-child id/role/status plus an
  ~80-char last-checkpoint preview — the only view exposing raw child
  output; plain `status` stays counts-only.
- Caveat documented: a child failed after partial output still
  surfaces its last checkpoint; no automatic filtering — map/reduce
  shape, parent decides.
- `tests/test_fanout.py` +8 tests (21 total in file): ordering +
  last-checkpoint selection, failed-child `None` entry, post-join
  injection present/absent, oldest-first truncation with valid JSON,
  no-join unchanged, not-persisted/not-validated, CLI preview vs plain
  status, restart survival.

- `python -m unittest discover -s tests` → **142 tests, 141 pass,
  1 opt-in Ollama skip, 0 failures** (~6.2s, run twice — stable).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **142 tests, all pass, 0 skips** (~8.0s).

## Schema-versioning addendum (v0.11.0)

Technical-debt paydown: the ad-hoc additive-column pattern is now a
numbered migration runner. No behavior change on the happy path.

- `meta (key, value)` table; `meta.schema_version` is the stamped
  level. `MIGRATIONS` is an ordered registry of 7 migrations covering
  every additive change since v0.1 (leases/routing → approval →
  validation → contention → depends_on → role/profiles →
  parent_id/is_join); `CURRENT_SCHEMA_VERSION` exported.
- Fresh DBs: SCHEMA now inlines the latest column set, so open creates
  at v7 and stamps — zero replay. Pre-versioning DBs are detected by
  column/table signatures (`detect_schema_version`) and forward-
  migrated; every migration is idempotent.
- Transaction safety: each migration's DDL + version bump runs inside
  an explicit `BEGIN IMMEDIATE` — necessary because Python's sqlite3
  implicitly commits before DDL, which would have silently defeated
  `with conn:` rollback (found via the rollback test).
- Forward-compat guard: stamped version > CURRENT → `ValueError`
  ("database schema version N is newer than this build supports (M);
  upgrade aicont"). Failed opens close the connection cleanly.
- New `schema` subcommand: reports stamped/detected version, current
  version, pending migration names (read-only, no StateStore open);
  `--apply` migrates deliberately.
- `tests/test_migrations.py` (8 tests): fresh-at-latest, unstamped
  current shape, v0.1/v0.4/v0.5-0.6/v0.7 detection + migration,
  second-open zero migrations, failure rollback (no partial columns,
  version unchanged), newer-version refusal, schema CLI pending/apply.
- The full pre-existing suite (incl. the old-shape fixture tests in
  test_branching/test_swarm/test_fanout) passes untouched — the real
  proof the refactor is behavior-preserving.

- `python -m unittest discover -s tests` → **150 tests, 149 pass,
  1 opt-in Ollama skip, 0 failures** (~6.7s).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **150 tests, all pass, 0 skips** (~8.3s).

## Browser-extension addendum (extension-v0.1.0)

`extension/` adds a standalone MV3 Chrome extension ("AI-Continuity
Relay") that relays the last assistant message between a Devin tab
(app.devin.ai) and a DeepSeek tab (chat.deepseek.com) with one button
press per direction. It is browser tooling only — **zero changes to
`aicont/` Python code, zero changes to the test suite**.

- Files: `manifest.json` (MV3; `tabs`/`scripting`/`storage`; host
  permissions for the two chat origins; per-site content scripts;
  background service worker; settings-only popup),
  `selectors.json` (runtime-loaded defaults, overridable via
  `chrome.storage.local` — editable without rebuild),
  `overlay.css`, `content-devin.js`/`content-deepseek.js` (site
  shims), `content-common.js` (shared extract/paste/overlay logic),
  `background.js` (orchestrator: find most-recently-active target tab,
  relay, switch focus, report status), `popup.html`/`popup.js`.
- Strict extraction: last match of `last_assistant_message`
  `textContent` only; `noise_selectors` stripped from a clone;
  zero-width strip, newline collapse, 50k cap with truncation marker;
  empty → error, nothing sent.
- Strict paste: exact value/textContent set + bubbling `input`/`change`
  events; 100ms settle; send button polled up to 2s; disabled →
  `send_button_disabled`, aborts without switching tabs.
- Error states surface on the overlay status line; overlay is
  `pointer-events:none` except buttons/grip so it never blocks chat.
- **Not automated-testable here**: Chrome DOM behavior cannot be
  unit-tested in this environment. Verification is operator manual
  test only (Load unpacked → open both chats → press the button).
  JS syntax checked with `node --check`.
- Python suite unchanged and still green (counts below).

- `python -m unittest discover -s tests` → **150 tests, 149 pass,
  1 opt-in Ollama skip, 0 failures**.
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **150 tests, all pass, 0 skips**.

## Browser-extension addendum (extension-v0.2.0)

Second extension pass: Gemini (`gemini.google.com`) added as a third
relay site and the fixed "Send to <other>" button generalized into a
target picker. **Auto-bounce and selector self-test have NOT landed**
(verified absent in preflight — no `auto_bounce` storage keys, no
self-test UI) and were deliberately not added this pass. Still zero
changes to `aicont/` Python code or the test suite.

- `manifest.json`: `gemini.google.com` host permission + content
  script entry; `content-gemini.js` site shim.
- `selectors.json`: `gemini` entry with **best-effort, unverified
  defaults** — `model-response` for last assistant message,
  `rich-textarea div[contenteditable='true']` / `.ql-editor` /
  `div[contenteditable='true']` cascade for the Quill-based composer,
  `button[aria-label*='Send']` for send, Gemini-specific
  `noise_selectors` (copy/regenerate/share/thumbs/citation/source/
  draft chrome). Operator fixing via popup is expected on first use.
- Target picker: overlay gains a `<select>` listing every *other*
  supported site with an open tab (count shown when >1); default =
  `last_target_site` in `chrome.storage.local`, persisted on send.
  Button disabled + `no target tab open` when nothing to send to.
  Background answers `aicont-targets` queries per site.
- Gemini paste fallback: contenteditable inputs that leave the send
  button disabled ~500ms into the poll get one
  `execCommand('insertText')` retry (clear + insert through the
  editor's own pipeline); polling continues to the 2s cap. Clipboard
  API intentionally unused.
- Multiple same-site tabs: most recently active (`lastAccessed`),
  noted in status — unchanged policy, now per selected target.
- Manual test for the operator: Load unpacked → open Devin, DeepSeek,
  and Gemini tabs → fix Gemini selectors via popup → press Send on
  each site to test all pairs (Devin→DeepSeek, Devin→Gemini,
  DeepSeek→Gemini) with a short prompt; verify paste lands and send
  clicks. No automated extension tests (Chrome DOM) — `node --check`
  clean on all JS.
- Python suite unchanged and still green (counts below).

- `python -m unittest discover -s tests` → **155 tests, 154 pass,
  1 opt-in Ollama skip, 0 failures** (count includes 5 tests from
  unrelated uncommitted `test_agents.py` work present in the tree).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **155 tests, all pass, 0 skips**.

## Browser-extension addendum (extension-v0.3.0)

Third extension pass: selector self-test + auto-bounce. Still zero
changes to `aicont/` code; this pass's commit touches only
`extension/`, `README.md`, `VERIFICATION.md`. (The working tree
contains unrelated uncommitted `aicont/`/`tests/` work — agent
integration — left untouched and uncommitted.)

- **Selector self-test**: popup "Test selectors" button queries the
  active tab's content script (`aicont-selftest`), which tests
  `input_box`, `send_button`, `last_assistant_message` (reports the
  last-match preview), `stop_generating`, and every
  `noise_selectors` entry. Rows render ✓ (1 match) / ⚠ (>1) / ✗
  (0 or invalid). Strictly read-only. Works on all three sites —
  whichever site the active tab is.
- **Streaming-completion detection** (bounce-only): after paste+send,
  done when the `stop_generating` indicator was seen then disappears
  (with one settling poll), OR `last_assistant_message` text is
  unchanged across 2 consecutive 500 ms polls, non-empty, and
  different from the pre-send baseline; 60 s default timeout →
  `streaming_timeout`. Completion reuses the strict extraction.
- **Auto-bounce**: overlay gains `Auto-bounce ▶` beside the send
  button; active state shows `Stop ■` on both tabs' overlays, disables
  send + picker; Esc in either chat tab also aborts. Each round is a
  there-and-back pair (2 sends/round — documented, since spec text
  said "N rounds = N sends" but the flow/status spec describes
  round-trips); N from `auto_bounce_rounds` (default 3, clamp 10),
  `auto_bounce_delay_ms` (default 1000) between legs,
  `streaming_timeout_ms` (default 60000) per response. Any round
  error stops the loop and surfaces on both overlays; focus returns
  to the origin tab at the end. MV3 service-worker keepalive via
  `chrome.alarms` (new `alarms` permission) so long loops survive
  idle timeout.
- Popup gains Auto-bounce settings (rounds/delay/timeout) merged
  into Save and Reset-all.
- Gemini caveats documented: phased streaming may false-trigger the
  stability rule (raise delay/timeout), drafts are best-effort,
  free-tier rate limits mean N rounds = 2N sends with manual backoff.
- Manual test path: open one tab each of Devin/DeepSeek/Gemini →
  self-test each → fix selectors until green → single-press each
  pair → auto-bounce 1 round per pair → 2 rounds. Gemini selectors
  remain best-effort until self-test is green.
- No automated extension tests (Chrome DOM); `node --check` clean on
  all JS; manifest JSON valid.

- `python -m unittest discover -s tests` → **156 tests, 154 pass,
  2 skips, 0 failures** (tree NOT clean — unrelated uncommitted
  `aicont/`/`tests/` work present; count includes it).
- `AICONT_ENABLE_OLLAMA=1 python -m unittest discover -s tests` →
  **156 tests, 155 pass, 1 skip, 0 failures**.

## Extension-packaging addendum (extension-v0.3.1)

Build tooling only — no runtime code changed. `extension/manifest.json`
version bumped 0.1.0 → 0.3.1 to match the shipped feature level (tags
had reached extension-v0.3.0 while the manifest was still 0.1.0).

- `scripts/build_extension.ps1`: reads `version` from
  `extension/manifest.json` (fails clearly if missing/non-string),
  zips the CONTENTS of `extension/` (zip root = `manifest.json`, not
  an `extension/` folder) to `dist/ai-continuity-extension-v<VERSION>.zip`.
  Excludes dotfiles, `*.map`, `*.swp`, `Thumbs.db`, `.DS_Store`,
  `node_modules/`, `.git/`, `__pycache__/`; never excludes
  `.js`/`.html`/`.css`/`.md`/`manifest.json`/`selectors.json`/icons.
  Deterministic: name-sorted entries + fixed 1980-01-01 timestamp via
  `System.IO.Compression` — two consecutive builds produced identical
  SHA256 (`749b97d8…ed47c8`).
- `scripts/install_extension.ps1`: picks newest
  `dist/ai-continuity-extension-*.zip`, wipes
  `%LOCALAPPDATA%\AI-Continuity\extension\`, extracts, verifies
  `manifest.json` landed at the root, prints the path + the manual
  chrome://extensions → Developer mode → Load unpacked steps. Does
  NOT attempt CLI install (Chrome blocks it). Idempotent — ran twice.
- `.gitignore` gains `dist/`; `scripts/` added. Both .ps1 files are
  ASCII-only (PS 5.1 reads BOM-less files as ANSI — non-ASCII
  punctuation broke parsing once, fixed).
- Zip verified by Expand-Archive to %TEMP%\ext-check: root contains
  `manifest.json`, `selectors.json`, `content-common.js`,
  `content-devin.js`, `content-deepseek.js`, `content-gemini.js`,
  `background.js`, `popup.html`, `popup.js`, `overlay.css`,
  `README.md` — 11 files, correct layout.
- Python suite cannot drive PowerShell — verification is the commands
  above (run and reported verbatim in the session). Suite unchanged:
  tree contained only this pass's own changes at run time.

- `python -B -m unittest discover -s tests` → **159 tests, 157 pass,
  2 skips, 0 failures**.
- `AICONT_ENABLE_OLLAMA=1 python -B -m unittest discover -s tests` →
  **159 tests, 158 pass, 1 skip, 0 failures**.

## Agent integration update

The updated suite passed 63 of 63 tests in 6.778 seconds with live Ollama
enabled. The default suite passed 62 with one opt-in skip. The 53-test
results below describe the previous implementation.

- Devin Desktop includes Devin CLI 3000.18.13. The installed binary exposes
  model discovery, noninteractive print, exact model selection, ACP and
  session resume. The [official CLI reference](https://docs.devin.ai/cli/reference/commands)
  documents model listing and print mode. The account catalog returned
  `login_required`. No Devin model was run. Catalog price checks and the
  quota path were tested with fixtures. The actual account JSON fields and
  prices remain unverified.
- [Devin model pricing](https://docs.devin.ai/desktop/models) lists SWE-2
  Flash as free in Desktop and CLI on Pro, Max and Teams. Free and trial
  plans meter Flash at $0.10 input and $0.50 output per million tokens,
  with $0.01 cache reads and $0.125 cache writes per million. Free users
  can select Medium. The general SWE-1.6 listing provides no verified
  free entitlement or request count specifically for Slow.
  [Quota documentation](https://docs.devin.ai/desktop/accounts/quota)
  describes daily and weekly allowances and the usage meter. A model
  marked free for the current plan does not consume this allowance.
  Avoid [Smart mode](https://docs.devin.ai/desktop/devin-local/modes)
  because its automatic reviews consume usage separately.
- Codex CLI 0.180.0 is installed. The live run used its
  [local OSS mode](https://developers.openai.com/codex/cli/reference/)
  with Ollama and qwen3.5:4b. A fresh process loaded the checkpoint and
  direct qwen2.5-coder:1.5b used the exact saved helper name in
  `sum_scaled(a, b)`. Both syntax trees matched the expected functions.
  Four arithmetic checks passed. Both runs were local. Codex cloud models
  and automatic credit use were excluded.
- The installed Antigravity build still lacks the required per-run
  credit control. No live Antigravity handoff was claimed.
- The persistent example queue is
  `%LOCALAPPDATA%\AI-Continuity\devin-handoff.db`. Its synthetic task
  `825e96f01a7847da` paused after a real Ollama checkpoint. The Obsidian
  note is `Shared_Memory/AI Continuity - Handoff 825e96f01a7847da 2.md`.
  A separate polling pass skipped the task. The answer is intentionally
  blank pending review. The round-trip tests used temporary vaults.

## Earlier regression results

| Final check | Passed | Skipped | Seconds |
|---|---:|---:|---:|
| Default suite | 52 | 1 live Ollama | 6.045 |
| Suite with local Ollama enabled | 53 | 0 | 6.358 |
| Separate repeat of routing and recovery tests | 22 | 0 | 4.385 |

Coverage includes a real child process exiting without lease cleanup,
concurrent reservations for the last available slot, simulated HTTP 429
and cooldown recovery, snapshot isolation and a slow call during a competing
claim. A half-second heartbeat test failed once under load. Renewal now
accounts for SQLite write time. The final test runs a 2.4-second call
under a two-second lease. Subsecond scheduling remains unreliable.

## Provider audit

| Integration | Observed locally | Routing decision |
|---|---|---|
| Antigravity | Desktop running. The separate `agy models` command required sign-in. Installed CLI help did not advertise `--settings`. | First priority for confirmed included-plan public sessions on supported versions. Live inference unavailable. No automatic sign-in or account rotation. |
| OpenRouter | OpenCode had an API credential. The free-only route returned working code in two synthetic runs. | Explicit public tasks only. Use `AICONT_USE_OPENCODE_KEY=1` to select the existing credential when the environment lacks a dedicated key. |
| Ollama | Loopback port 11434. Five local GGUF models. Both Qwen 2.5 Coder sizes passed live coding checks. | Direct access to installed 1.5B and 7B models. Other installed tags were `sharp-coder:latest`, `fast-coder:latest` and `qwen3.5:4b`. |
| OmniRoute | No listener on 20128. Original profile showed stored errors for Moonshot and NVIDIA. Separate skydive-free profile had local Ollama, remote Bansos and Gemini connections. Both profiles had zero gateway keys and zero combos. | Read-only audit. A local gateway address alone cannot establish local-only inference. No startup, key changes or automatic routing. |
| FreeLLMAPI | Listening on loopback port 31415. Catalog returned HTTP 401 without authentication. | Skipped. Existing vault notes describe a mixed default chain. The live routing policy was unavailable for verification. |
| Other configurations | OpenCode also had NVIDIA and GitHub Copilot entries. UFO had key slots for Gemini, NVIDIA, OpenRouter, Groq, Mistral, SambaNova, Hyperbolic, Cloudflare, Hugging Face and OpenAI. | Configuration presence alone gives no proof of free entitlement. No calls through those profiles. |

The audit checked names and status without printing secrets. Remote activity
for the demo used only public, synthetic arithmetic. The cost controls use
[OpenRouter's free router](https://openrouter.ai/docs/guides/routing/routers/free-router)
with [zero price ceilings](https://openrouter.ai/docs/guides/routing/provider-selection).
No billing statement was inspected. Antigravity's
[credit setting](https://antigravity.google/docs/settings/?tab=cli)
must be enforceable before use.

## Coding handoff

The packaged public demo recorded the following transitions in a temporary
SQLite database. The first process stopped after committing step one. The
second reopened the same file and found that the first provider had reached
the demo's one-attempt limit. This was an application cap. No vendor quota
was intentionally exhausted.

| Process | Result | Provider | Calls |
|---|---|---|---:|
| 19164 | waiting | openrouter/free | 1 |
| 7424 | done | ollama:qwen2.5-coder:1.5b | 1 |

The second instruction omitted the helper name. The provider recovered it
from the checkpoint. The verifier accepted only exact expected syntax trees,
discarding an identical duplicate definition when present.

```python
def scale_17(x):
    return x * 17

def pair_total(a, b):
    return scale_17(a) + scale_17(b)
```

The four results were 0, 85, 34 and −170 for input pairs (0, 0), (2, 3),
(−5, 7) and (100, −110). A separate local-only run used processes 20484 and
24532 with the 1.5B and 7B models and passed the same checks. A first
six-second demo lease run had failed to finish. The final demo uses 45
seconds and the normal runner uses 60. Short leases can lapse under CPU
or disk pressure. The runner discards late results and permits a new claim.

## Shared context

The registered Obsidian vault was `Vikas - Main Brain`. The dedicated
project-context note was initialized in `Shared_Memory`. An actual local
Ollama task identified SQLite from the snapshot, and the generated status
note contained only the task ID, state and checkpoint count. The test used
a temporary database. Publishing against a different database refreshes
the status for that database. Existing planning and handoff notes were
left intact.

## Operational boundaries

Keep one queue database per shared quota domain. Counters do not measure
usage by other tools or reflect live account balances. Foreground workers
need restarting after machine reboot. Checkpoints provide at-least-once
execution and cannot make external actions exactly once. The demo's fixed
code verifier is specific to this example. General repository edits still
require independent tests and review. No unattended service was installed.

## Smart reply extraction — desktop overlay (addendum)

Date: this pass. Scope: `desktop/` only; `extension/` and the Python
suite untouched.

Built: `desktop/Extraction.cs` — completion tracking
(`CompletionTracker`: stop-button signal + content stability, 500 ms
polls, 30 s timeout), per-app ignore/final-answer/marker rules loaded
at runtime from `desktop/extraction_rules.json` (missing file or app
entry falls back to built-in defaults), and `SmartExtract.Pick`
confidence gating (empty, <20 chars, still streaming, multiple
unmatched candidates, intermediate markers → refuse with "Could not
confidently identify the final AI response — try selecting it
manually."). `ChatBridge.CaptureReply` now waits for completion,
gathers candidates (all assistant `ds-message` blocks on DeepSeek; the
app's own Copy button elsewhere), and sends only a confident pick.
Tier order is unchanged: Selection > Clipboard > Prompt > Reply. A
read-only "Preview reply" mode-menu item shows what would be sent and
what was filtered.

Confidence failure modes verified by unit checks only: empty, short,
streaming/timeout, ambiguous candidates, and intermediate markers all
abort before any paste. **Live submits were NOT tested** (operator
approval pending; quota preservation). C# checks: 59 pass via
`scripts\build_overlay.ps1` (includes the 20-pair switch test and the
TransferChecks harness). Python suite unchanged.

## AX-tree extraction + MCP server + desktop snapshot (addendum)

Date: this pass. Three tracks, one commit.

Extension (opt-in): `debugger` permission added; `ax-extract.js`
runs in the background worker via chrome.debugger
(Accessibility.getFullAXTree -> normalize -> role/name filters ->
last-candidate pick -> confidence gate). `use_ax_tree` defaults false
for all three sites — the AX path is OFF unless enabled per site, and
Chrome's "debugging this tab" banner appears only during the brief
attach. `extractors.js` adds the Clipper-style registry
(DOMP parser snapshot, never live DOM; strict->relaxed retry under
50 words). Extraction order: registry -> AX -> CSS selector; any AX
failure falls back with a non-fatal warning. Lazy content-script
bootstrap DEFERRED — the overlay must be visible on load, so a
relay-action-only injection would hide it.

MCP server: `aicont/mcp_server.py`, stdlib-only line-delimited
JSON-RPC over stdio. Tools: submit_task, get_task, list_tasks,
run_once, approve_task, reject_task, usage. Read-only tools never
mutate; run_once is the only executing tool. -32601/-32602 with
actionable messages. tests/test_mcp.py: 8 tests.

Desktop: `desktop/Snapshot.cs` — UIA-free snapshot/ref/generation
core (Build, TryResolve with stale_ref rejection, Scope drill-down,
PARTIAL/truncated markers, Diff). ChatBridge walks UIA into RawNode
(ValuePattern only, depth/budget capped) as the candidate source;
clipboard-copy still wins via final_answer_patterns. ignore_roles /
ignore_names added to extraction rules (name ignores only fire on
names <=60 chars). Preview reply reports snapshot stats + filtered
counts by reason.

Untested live: AX path against real DOMs, MCP server against a real
MCP client, desktop snapshot against live UIA trees. Unit coverage
only. Python suite and C# checks below; no live submits to any AI
account.

## Desktop overlay v0.6 parity (overlay-v0.6.0)

Date: this pass. `--probe` mode dumps RawViewWalker trees (depth 6,
400-node cap) for chrome/ChatGPT/Devin/Antigravity to
`dist\uia_probe_<app>.txt` with a SHALLOW marker under 20 nodes —
probe run on this machine: chrome ~40 nodes, ChatGPT/Devin/Antigravity
SHALLOW (<=14 nodes), confirming the CDP fallback is needed for the
Electron apps. CDP transport (`desktop/Cdp.cs`): env
`AICONT_<SITE>_CDP` or `cdp_ports` in extraction_rules.json ->
`/json/version` probe -> `/json/list` page-target URL match ->
WebSocket Runtime.evaluate + Input.insertText/dispatchKeyEvent; any
failure falls back to UIA then clipboard+SendKeys, and the status line
reports `CDP`/`UIA`/`clipboard`. Theme: HKCU AppsUseLightTheme +
WM_SETTINGCHANGE listener + A/D/L toggle persisted to overlay.json.
Copy button (STA Clipboard.SetText, "Copied N chars", never sends).
Multi-line fidelity: `\r\n`->`\n` before clipboard, readback verify,
`paste_incomplete` and `unsent_draft` abort codes.

Verification: `scripts\build_overlay.ps1 -Check` -> Release build OK,
20-pair test OK, **97 TransferChecks pass** (incl. new theme,
newline round-trip, paste_incomplete/unsent_draft, CDP target-match
and missing-rules-defaults cases). `dist\AI-Continuity.exe --probe`
wrote all four probe files. `python -B -m unittest discover -s tests`
-> **167 tests, OK (skipped=2)**. No live sends; CDP path exercised
only through in-memory fakes (no debug port was live on this machine).
