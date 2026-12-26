# AI-Continuity recovery handoff

Snapshot on 2026-12-25 at 18:06 IST, Windows, Python 3.11.9. Repository main, audited through 8e8f742. README and package now agree on v0.11.0. This is a local working tree checkpoint. Check git status before applying anything. Other work on extension/ was visible during this pass. Keep that work separate. No changes to Marrow.

## Current Checkpoint

**Next action** — at the reported Antigravity reset on 30 December 2026 at 19:03:58 IST, run `agy usage --json` locally. Verify positive included quota and disabled credit overages before attempting a synthetic public coding step. If still blocked, continue with the tested local route. Keep the original paused task parked until there is a reviewed answer or an explicit decision to release that handoff. Do not start a second writer on the same work.

On restart, check the repository and the historical database without migrating it. The opt-in regression below exercises a fresh synthetic task with no dependency on the real queue or vault.

```powershell
$db = Join-Path $env:LOCALAPPDATA 'AI-Continuity\devin-handoff.db'
python -B -m aicont.cli schema --db $db
git status --short --branch
python -B -m unittest discover -s tests
$prior = $env:AICONT_LIVE_RECOVERY
try {
    $env:AICONT_LIVE_RECOVERY = '1'
    python -B -m unittest tests.test_local_recovery
} finally {
    $env:AICONT_LIVE_RECOVERY = $prior
}
```

The default is %LOCALAPPDATA%\AI-Continuity\aicont.db. Explicit --db wins over AICONT_DB and the default. The two historical databases use different filenames. Do not assume a blank default database means work was lost. Only schema without --apply is a pre-migration inspection. Ordinary StateStore opens migrate. Use SQLite backup to a separate local path first. Avoid OneDrive for live databases.

- devin-handoff.db, unstamped version 0, task 825e96f01a7847da. Public synthetic exercise, epoch 2, step index 1, status handoff. Ollama checkpointed triple(x). The requested scaled_pair(a,b) calls triple twice. Shared_Memory/AI Continuity - Handoff 825e96f01a7847da 2.md matches the exported prefix. Reviewed answer is empty. The original is intentionally unconsumed.
- tasks.db, unstamped version 1, task 36e0fe37738d48b2. Done at index 2. Stored events show Antigravity quota, NVIDIA NIM checkpoint, OpenRouter Free checkpoint. Never rerun the completed task for a demo.
- Both originals returned SQLite quick_check ok. SQLite backup copies migrated to version 7 and reopened twice. integrity_check returned ok. Task IDs, statuses, step positions, lease epochs and checkpoint provider/output tuples matched originals. The paused copy was absent from due_tasks. No production migration performed.
- If the reviewed text becomes available, leave the note header intact and use `python -B -m aicont.cli resume --db $db 825e96f01a7847da` after backup. This consumes the answer once. The separate --cancel option discards the pause without importing an answer. Only the temporary rehearsal used it. Never paste credentials.

## Test Results

| Run | Outcome | Seconds |
| --- | --- | ---: |
| Baseline python -m unittest discover -s tests | 150 run, 149 passed, 1 opt-in skip | 6.611 |
| Baseline python -B -m unittest discover | 0 discovered, misleading OK | 0.000 |
| New handoff regressions before fixes | 4 failures in 9 handoff tests | 0.609 |
| Targeted handoff and invalid-role test after fixes | 10 passed | 0.661 |
| Root discovery after fixes | 155 run, 154 passed, 1 opt-in skip | 7.222 |
| Explicit discovery after fixes | 155 run, 154 passed, 1 opt-in skip | 7.153 |
| AICONT_ENABLE_OLLAMA=1 before adding live fallback regression | 155 passed, zero skipped | 9.776 |
| New AICONT_LIVE_RECOVERY=1 test alone | 1 passed | 7.743 |
| Final python -m unittest discover -s tests | 156 run, 154 passed, 2 opt-in skips | 6.706 |
| Final python -B -m unittest discover with AICONT_ENABLE_OLLAMA=1 and AICONT_LIVE_RECOVERY=1 | 156 passed, zero skipped | 15.420 |

The two opt-in tests use the installed 1.5B coder on loopback. New file tests/test_local_recovery.py starts with real Ollama generation, closes and reopens SQLite, checks that an app cap of one skips the original adapter, observes a missing model, falls through to llama.cpp and verifies both return expressions by parsing Python. Another reopen of the completed task consumes no calls. The suite also covers synthetic failure, cooldowns, lease renewal/expiry, stale writers, process death, duplicate checkpoint protection, validation, migrations, approvals, branching, role filtering and joins. Both notebooks passed Python code-cell syntax checks only. git diff --check passed with Windows line-ending notices.

**Additional live fallback rehearsal** — on an independent backup of the paused database, cancel the pause, close and reopen, use an explicit registry containing InstalledOllama with deliberately absent continuity-missing:1b followed by the installed LlamaCpp. The real availability probe returned missing_model. The runner automatically chose llama.cpp and persisted step 2. After reopening, status was done and checkpoint 1 was unchanged. The returned expression was triple(a) + triple(b). Restricted AST evaluation passed (0,0), (1,2), (-5,3) and (12,-10). No generated code was executed. Temporary copy removed. This demonstrated cross-runtime recovery using the same GGUF, without a Devin answer or cloud call.

**Quota replay** — used a fresh backup and reserved the single daily attempt for the installed 7B Ollama adapter under a valid fence. After lease release and restart, the engine skipped the capped adapter. Only llama.cpp recorded a new event. The original checkpoint survived, the same four AST checks passed and another run after reopen consumed zero calls or additional checkpoints. This used a synthetic application cap with live local inference.

## Execution History

The working handoff, README, VERIFICATION.md, Git history, project-specific vault notes and SQLite events were compared. Devin attribution below follows commit metadata and verification addenda. The first import consolidated earlier work from several sessions, so line-by-line authorship cannot be inferred.

| Commit or phase | Previously implemented and tested |
| --- | --- |
| Foundation through c566e58 | SQLite WAL, owner and epoch fences, renewals, atomic checkpoint writes, retry and fallback, restart, simulation, Ollama. Historical baseline 31 tests. Agent adapters and handoffs reached 63 tests. The initial import also includes CLI, vault, catalog, benchmark and notebooks. |
| Devin verification through v0.7, c566e58 | Fixed Windows child environment in process-exit test. Approval and rejection with pre-approval blocked (70 tests), declarative validators (82), bounded validation retries and sanitized failure paths (86), contention jitter and metrics (91), ordered dependencies and skip propagation (100). |
| 2f28575 and 18e7e41 | Repository hygiene, local database defaults, overrides and cloud-sync warning (110). |
| ed54dec | Roles, filtered claims and persistent profiles (121). |
| 89154cd | Parent and child tasks, cycle checks, fenced joins, wait and failure policies (134). |
| c139896 | Child checkpoints in ordered, bounded post-join prompts, CLI preview (142). |
| 3f25535 | Seven transactional migrations, old-schema detection, idempotent reopen, rollback and future-version rejection (150). |
| d7d9588 | Separate Chromium relay for Devin and DeepSeek. Independent of Python. No browser execution verified here. Subsequent extension edits belong to another workstream. |
| 8e8f742 | Concurrent Devin commit added Gemini and target selection to the relay. Only extension and documentation files changed. No Python changes. |

**This recovery pass** changed aicont/state.py (shared checkpoint validation, manual eligibility, review status, child filtering), aicont/engine.py (public child visibility, approval completion without inference), aicont/handoff.py (check before export and import), aicont/__init__.py (match README), tests/test_agents.py (five regression tests), tests/test_swarm.py (assert expected CLI error and exit code), tests/__init__.py (root discovery) and HANDOFF.md. Obsidian snapshot files are listed below. No provider settings, installed runtimes, credentials, extension files or existing vault notes were changed by this pass.

## Provider Status

The detailed 22-entry registry is aicont/catalog.json. Its timestamps and limits are historical observations. Recheck entitlement before using any cloud route. No remote inference was made in this recovery pass.

| Provider | Classification and evidence |
| --- | --- |
| Antigravity | Blocked by quota. CLI reports 0% remaining with reset 2026-12-30 13:33:58 UTC (19:03:58 IST). Check agy usage --json locally before reconsidering. Plan name unconfirmed. Keep additional credits off. |
| Devin Local | Blocked for automatic use. Authenticated catalog lists SWE-2 Flash Medium and SWE-1.6 Slow, neither labelled free. Account quota reported exhausted. No billable test. Manual reviewed handoff working. |
| Codex | Subscription manual only, no automatic overage guarantee. Earlier live local --oss with Qwen 3.5 4B handed off to Ollama. |
| NVIDIA NIM and OpenRouter Free | Previously live on public samples. SQLite confirms the two-provider run. Earlier basic, streaming, coding and tool selection checks succeeded. App cap on NIM induced the switch. Provider limits can change. No active opt-in switches observed. |
| Ollama and llama.cpp | Working live. Six tags installed on Ollama. Only known local GGUFs eligible. llama.cpp b13710 reuses Qwen 2.5 Coder 1.5B and launches a transient loopback server. |
| OpenCode | Previously live in local pure mode. Local profile types checked for NVIDIA, OpenRouter and GitHub without printing credentials. No global configuration edits. |
| LM Studio | Partial adapter, blocked live. No lms found on PATH or at the expected user bin location. Temporary 53,218,350-byte archive failed ZIP recognition. Do not execute or extract. |
| OmniRoute | Blocked. Original stored NVIDIA and Moonshot entries report errors, earlier encryption material unavailable. Separate profile mixes local and remote routes. Neither database showed API keys or combos in those tables. Earlier isolated Ollama smoke only. |
| FreeLLMAPI | Blocked. Loopback catalog returned HTTP 401. Earlier local-only smoke recorded, mixed default chain remains uncertified. |
| Gemini API, Groq, Workers AI, Hugging Face | Blocked. Credential slots alone establish no free-only billing guarantee. No direct auto routes. |
| Colab, Kaggle | Partial. Notebooks and manual handoff exist. Live accelerator, model load, session persistence and quota tests outstanding. |
| GitHub Copilot | Manual only. Existing profile, allowance unverified. |
| MUSE, Mistral, Cerebras | Blocked. No current verified zero-charge entitlement in this installation. |

Earlier CPU benchmarks on Ryzen 5 5600G (6 cores, 12 threads), 14.79 GiB usable RAM, integrated Radeon, no NVIDIA GPU detected. Q4_K_M simple 1.5B at 4K produced 22.35 tokens/s, 4B at 8K 7.90, 7B at 8K 5.83. Only 4B passed exact tool selection in that run. Retain a single large-model slot and CPU settings. These timings were not rerun here.

## Errors and Solutions

- The explicit baseline suite exited successfully. The visible argparse error was expected for Bad Role. The test now captures stderr and checks exit 2. Root discovery previously found zero tests. Packaging tests fixed discovery. Older WinError 87 and missing-home failures were already addressed in the checked-out tree.
- A manual final answer could skip validation, approval or a join. The importer now rejects invalid outputs within the transaction and keeps the generation available for correction. The exporter checks earlier approvals, dependencies and validation. Approval can finish after restart even when the registry is empty.
- A public parent could include a local child's checkpoint. Public prompt construction now selects only explicitly public, context-free children. Local operator history remains complete. No historical notes were rewritten. Review old exports before sharing them.
- Windows PowerShell uses $env:TEMP. A pre-existing literal %TEMP% directory in this repository was left alone. SQLite data and handoffs are plaintext. Never include secrets or unapproved project content.

## Decisions

- Maintain ₹0 additional API and subscription expenditure. Keep unverified routes disabled. A successful login or a past smoke test cannot establish present billing safety. Do not use browser relays as automatic fallback.
- Use local routes for private work. Only explicitly public samples may leave the machine. Fencing limits checkpoint commits to the current owner. Provider calls remain at-least-once, so external edits still need idempotency and a single writer.
- Treat the existing vault root Vikas - Main Brain as the configured Vikas - Brain vault. Shared_Memory/AI-Continuity holds Handoff.md, Current Checkpoint.md, Provider Registry.md, Provider Status.md, Active Tasks.md, Execution History.md, Decisions.md, Errors and Solutions.md and Test Results.md. These are dated snapshots. The existing runner status and per-task handoff mechanisms remain separate.

## Active Tasks

1. **Working** — durable core, quota counters and cooldowns, local coding continuity, access-controlled handoffs, approval, validation, dependency and migration tests. Preserve the paused original. Follow Current Checkpoint for the next provider check.
2. **Partial** — CLI status, usage, metrics and vault status exist. Automatic refresh of these nine snapshots and a separate monitoring dashboard remain unfinished. The router supports configured ordering for eligible adapters. Manual targets do not execute unattended.
3. **Untested or blocked** — cloud eligibility and remaining quotas, LM Studio, accelerator notebooks, browser relay and shared gateway isolation. Recheck official account usage before live testing. No login interaction currently required for the two authenticated agent catalogs.
4. **Missing** — independent file-edit conflict protection across unrelated agents, a supervised worker pool with resource limits and semantic verification of arbitrary generated programs. Do not transfer this work to Marrow.

## Relay update 2026-12-25T23:08+05:30

Based on main at 7c5e28b. Working changes remain uncommitted. Desktop Send now prioritizes selection, a recent same-app copy, then the completed response. Drafts require Prompt. Devin reads the final message beside feedback and waiting controls. No broad application snapshot fallback. Copy reads again on each click. Browser extraction checks recent turns and active generation, filters tool and code blocks and does not silently truncate. This is structural filtering and cannot classify every unmarked log.

Changed desktop/ChatBridge.cs, Cdp.cs, Overlay.cs, Transfer.cs, README.md, extension/content-common.js, extractors.js, manifest.json, popup.html, README.md, scripts/build_overlay.ps1, scripts/test_extension.cjs, tests/TransferChecks.cs and HANDOFF.md. Installed the desktop binary and extension 0.6.1. Backups in the local AI-Continuity installation are AI-Continuity-before-reply.exe and extension-backup-0.6.0.

Verification included 109 desktop checks, 30 ordered pair checks, 167 Python tests with 2 skipped, and passing test_extension, test_extension_reload and test_extension_inject Node scripts. Synthetic browser sends covered selection, fresh copy, stale preview, long input and truncated paste refusal. The 18 staged files matched source hashes. Live controls showed a verified Devin range, a busy ChatGPT chat and Antigravity feedback/copy. DeepSeek's live answer area was inspected with a generic research question. No private relay or paid inference was used.

Next action is to reload AI-Continuity Relay at chrome://extensions and refresh saved chat tabs. Use Auto then Preview reply on the newest finished Devin response. Confirm no sidebar tip, intermediate activity or code output. Test live Gemini and Devin Web with public sample replies and verify the ChatGPT and Antigravity completed reply flows before claiming all six interfaces work end to end. Use only confirmed included usage and preserve Marrow.

## Overlay alignment and relay verification 2026-12-25T23:18+05:30

Desktop and Chrome now use aligned capsule controls with a centered Send button, symmetric side menus and aligned lower buttons. Theme control removed. Automatic colors and reduced transparency support remain. Chrome history and diagnostics moved under the three dots. Added protection against Devin Web's command search and disabled Slate composer, concurrent submits and editor changes. Updated desktop/Overlay.cs and README.md, extension/content-common.js, selectors.json, overlay.css, popup.html, manifest.json and README.md, scripts/test_extension.cjs and scripts/test_relay_sites.cjs.

Installed and verified extension 0.6.3 on disk (18 file hashes) and the aligned Windows executable. Prior versions saved as extension-backup-0.6.2 and AI-Continuity-before-alignment.exe. Previews in dist/glass-dark.png, glass-light.png, web-dark720.png, web-light720.png and web-light360.png. Desktop geometry, 30 ordered pairs and 109 checks passed. All four browser scripts passed on isolated fixtures. Python 167 ran, 2 skipped, no failures.

Live read-only checks found desktop composers for Devin, Antigravity and ChatGPT, a validated Devin answer range and copy controls for the other two. Chrome had an editable Gemini composer and a DeepSeek final answer with seven adjacent actions. Devin Web had a disabled chat editor and a separate command-search textarea, which must never receive relay text. No private test sends. The extension manager could not be controlled from the browser connection. Next reload AI-Continuity Relay on chrome://extensions and open a finished answer in an enabled Devin Web session. Verify the loaded version shown under the three dots, then validate live sharing with public samples and included quotas. Do not claim all six are verified until that passes.

## Overlay controls 2026-12-25T23:24+05:30

Installed the Windows update and Chrome files 0.6.4 with backups AI-Continuity-before-toggle.exe and extension-backup-0.6.3. Windows has an opaque surface, concise feedback, power button and notification-area switch. X hides the current visit. The Chrome popup has an independent master switch and respects per-site settings. Improved tab isolation, duplicate dispatch prevention, reply stability checks and ChatGPT inline editor detection. Changed desktop/ChatBridge.cs, Overlay.cs, Transfer.cs, README.md, tests/TransferChecks.cs, extension/background.js, content-common.js, overlay.css, popup.js, popup.html, popup.css, manifest.json, README.md and scripts/test_extension*.cjs and test_relay_sites.cjs.

Verified 30 desktop ordered pairs, 120 desktop checks, four browser scripts including switch persistence, temporary dismissal, target navigation and lost acknowledgements. Python ran 167 with 2 skips earlier this pass. Desktop process responded and was hidden correctly outside a supported chat. Rendered dark, light and narrow previews. No private data sent. Next reload the unpacked extension on chrome://extensions and check Show overlay automatically and site settings in the popup. Confirm enabled sessions and public test transfers before treating all six paths as live verified.

## Desktop deploy and UI polish 2026-12-25T23:38+05:30

Deployed the latest desktop build to `%LOCALAPPDATA%\AI-Continuity\AI-Continuity.exe` (`SHA256: 8318137ECAEEBE9EE2DCA8DA7CE54797331363A29F9422EAD009D09B2CFE3010`, running PID `3248`) and `extraction_rules.json` via `scripts/install_overlay.ps1` (previous binary backed up as `AI-Continuity-before-deploy.exe`), keeping `v0.6.4` unpacked extension deployed at `%LOCALAPPDATA%\AI-Continuity\extension`. Updated `desktop/Overlay.cs` to eliminate `Color.Transparent` bleed across `GlassButton`/`GlassStatus`/`GlassGrip` using opaque self-painted glass gradient slices and extended the left drag grip to `14` dots (`2×7`) down through the bottom row. Fixed `desktop/ChatBridge.cs` `BrowserBar` to check `#aicont-relay` / `#aicont-grip` so minimized or expanded Chrome bars never overlap desktop placement; widened `360px` bottom buttons (`64px`) and outer horizontal padding (`6px`) in `extension/overlay.css` + desktop `secondary=92` single-space arrows (`Auto ▾`) and semantic status colors in `desktop/Overlay.cs` with no theme button; hardened `desktop/Cdp.cs` Devin composer/reply filtering and `extension/extractors.js` `.sr-only`/thought noise stripping; extended `scripts/test_relay_sites.cjs` to include `chatgpt.com`.

Verified after final edits: `scripts/build_overlay.ps1 -Check` (`30` ordered chat pairs across all 6 apps, `123` checks passed, no live sends), `test_extension.cjs` (`selection`/`fresh copy` priority, `20,000`-line long message, truncated paste abort, shortcut/minimize), `test_extension_reload.cjs`, `test_extension_inject.cjs`, `test_relay_sites.cjs` (`dark 720`, `light 720`, `light 360`, plus `app.devin.ai`, `chat.deepseek.com`, `gemini.google.com`, `chatgpt.com`), Python `unittest` (`167` run, `2` opt-in skips, `0` failures), desktop `--preview-dark`/`--preview-light` visual checks, live `--check` (`DeepSeek`, `Gemini`, `Devin Web` tabs + `DeepSeek` verified range `307` chars + `Devin` PC `724` chars + `Antigravity` composer detected), and desktop restart/single-instance mutex recovery (`PID 1772` -> `PID 25820`, `count = 1`). No live sends were executed against external user chats (`ChatGPT` PC had shallow UIA / `Hwnd=0` without CDP/accessibility flag). No Marrow files modified.


## Hybrid OCR upgrade (Windows.Media.Ocr + Tesseract 5.5.6) 2026-12-26T10:15+05:30

Implemented and deployed local offline Hybrid OCR in the Windows desktop overlay (`AI-Continuity.exe`, `SHA256: 7651358260B1AC10BE944A9EF8CFD952E1B68512455EABFF5B12AA2A50C76989`, `PID 12884`) with ₹0 extra cost and full backup at `%LOCALAPPDATA%\AI-Continuity\backup-pre-ocr\` (prior exe `SHA256: 613AE6DBCD6715236DFEFDC262F73AF909F89E2A0E91B139D1F77FF3DF183F1F`). No Marrow files modified; no uncommitted changes from other workstreams discarded.

- **New files:** `desktop/OcrValidation.cs`, `desktop/OcrPreprocessor.cs`, `desktop/ScreenCapture.cs`, `desktop/OcrEngine.cs`, `desktop/TesseractAdapter.cs`, `desktop/ReplyRegion.cs`, `desktop/OcrBench.cs`, `OCR_BENCHMARKS.md`.
- **Modified files:** `desktop/ChatBridge.cs` (`ReplyUnavailableException`, `CaptureOutcome`, `CaptureOcrAsync`, `CaptureSmartAsync`, `DetectReplyBounds`, trimmed unavailable wait `700 ms -> 250 ms`), `desktop/Overlay.cs` (`Screen OCR` mode, `Ctrl+Alt+O` region hotkey, `OcrReviewDialog` with `Send`/`Retry`/`Select Region`/`Cancel`, `--ocr-bench`), `desktop/Extraction.cs` + `desktop/extraction_rules.json` (`ocr` config section), `scripts/build_overlay.ps1` (WinRT refs `Windows.winmd` + `System.Runtime.WindowsRuntime.dll`), `tests/TransferChecks.cs` (`+26` checks -> `157` total).
- **Local Tesseract install:** `%LOCALAPPDATA%\AI-Continuity\tesseract\tesseract.exe` (`v5.5.6.20261219`, `AVX2`, `leptonica-1.87.0`, installer SHA256 verified against GitHub release digest, `eng.traineddata` `tessdata_fast` `4,113,088` bytes). Fails gracefully if removed; overlay runs Windows OCR only.
- **Measured benchmarks (`--ocr-bench`, synthetic in-memory):** Windows OCR warm median **`19.0 ms`** (p95 **`39.2 ms`**), Tesseract `--oem 1 --psm 6` median **`162.0 ms`** (p95 **`198.1 ms`**), `small-font-11px` recall **`100%`** Tesseract vs `70%` WinOCR, idle working set **`~43.4 MB`**. Full table and rollback steps in `OCR_BENCHMARKS.md`.
- **Verification:** `build_overlay.ps1` (`157 checks passed. No live sends.`), Python unittest (`Ran 172 tests in 10.029s`, `OK (skipped=2)`), all 4 Playwright extension scripts run, live hotkeys probed (`Ctrl+Alt+Space`, `Ctrl+Alt+S`, `Ctrl+Alt+O` all `win32_err=1409` confirming ownership by `PID 12884`). Live Send against external user chats not executed.
- **Next action:** Test `Ctrl+Alt+O` (manual drag region) and `Screen OCR` preview dialog on a public sample reply in `ChatGPT Windows` (where UIA is shallow) and `Devin Local`; confirm Escape cancels cleanly and OCR text matches before pressing `Send →`.


## Universal one-click relay repair 2026-12-26T10:47+05:30

Diagnosed real failures from `%LOCALAPPDATA%\AI-Continuity\diagnostics.log` and live UIA inspection of `ChatGPT` (`PID 3240`), `Devin` (`PID 20372`), and `Antigravity` (`PID 14224`). Rebuilt and deployed `AI-Continuity.exe` (`SHA256: 1FB11125349048924AD260EE3F8D6C7023F4DE928C8945BC7355173DA44FFA1D`, single instance `PID 2656`, `~46.7 MB` working set). Backup of prior `971A3A29...` exe saved at `%LOCALAPPDATA%\AI-Continuity\backup-pre-universal\`. No Marrow changes; no unrelated workstream edits discarded; ₹0 cost.

- **Root causes fixed:**
  1. `ChatGPT` Copy-button self-rejection: clicking `Copy` temporarily renames the button to `Copied`, causing `CaptureReply` re-query `!copy.Equals(ReplyButton(...))` to throw `Could not verify reply. Select it manually.`
  2. `ChatGPT` dual ProseMirror composer & sibling buttons: excluded `"Start writing"` artifact editor (`content-xaiQhS`), matched `"Work with ChatGPT"` and `"Start voice chat"`, expanded `Actions()` to `Take(16)` with `Copied`/`Feedback`/`More actions`/`Bad response`.
  3. `Devin` `LatestBlock` over-restriction: required `"Devin is awaiting instructions"` as the literal final sibling; now walks trailing reply buttons while still rejecting any following `User message` group.
  4. `Devin` `ValuePattern.SetValue` Slate sync + premature `3.5 s` timeout: moved stopwatch inside `TryDevinBackground`, waits up to `700 ms` for BOTH full text match AND enabled `Send` button, clears only our own unsubmitted text if Slate fails to sync, then cleanly falls back to verified foreground paste + `Invoke(Send)` / single `Enter` + restores original foreground window (toggleable via tray `Background delivery`, default ON).
  5. `Ctrl+Alt+S` held-modifier abort & click race: added `WaitModifiersReleasedAsync(650)` before `SendKeys.SendWait("^v")`, `400 ms` hotkey debounce, and `SyncSourceFromForeground()` inside `Share()` (eliminates `"Select the source chat first."` & `"Focus changed. Submission stopped."`).
  6. Multi-process clipboard ownership: `BelongsToApp(ownerPid, rootPid)` walks up to 4 parent PIDs via Toolhelp32 snapshot.
  7. Tesseract stdin UTF-8 BOM corruption: `.NET Framework 4.x` prepends `EF BB BF` to `StandardInput` pipes under UTF-8 BOM console encoding; `TesseractAdapter` now temporarily sets `Console.InputEncoding = new UTF8Encoding(false)` around `Process.Start`.
  8. Chrome noise: added `Review captured text`, `Go to file`, `Show all commands`, `Find in files`, `Ask Devin`, `Worked for [0-9.]+s` filtering in `Explanation()` and `OcrValidator.FilterChrome`.
- **Modified files:** `desktop/ChatBridge.cs`, `desktop/Overlay.cs`, `desktop/TesseractAdapter.cs`, `desktop/OcrValidation.cs`, `tests/TransferChecks.cs`, `HANDOFF.md`.
- **Verification:** `build_overlay.ps1 -Check` (`215 checks passed. No live sends.`), Python unittest (`Ran 172 tests in 8.758s`, `OK (skipped=2)`), all 4 Playwright extension scripts passed, live `--check` (`Devin Web tab=True`, `ChatGPT composer=True copyControl=True`, `Devin composer=True`, `Antigravity composer=True`), live hotkeys probed (`Ctrl+Alt+Space`, `Ctrl+Alt+S`, `Ctrl+Alt+O` all `win32_err=1409`), installed and dist SHA256 identical.
- **Not verified live:** End-to-end live message submission into external user chats (avoided submitting test prompts into unrelated active conversations). Next action: click `Send →` or press `Ctrl+Alt+S` on an isolated public sample chat between `ChatGPT` ↔ `Devin` and confirm `Sent ✓` and check `%LOCALAPPDATA%\AI-Continuity\diagnostics.log` for transport + elapsed ms.


## AI-Continuity Relay v0.7.0 — Hover Widget, Console & Protocol 2026-12-26T11:25+05:30

Upgraded the Windows desktop overlay to a Hover-inspired collapsible floating widget (`extension/icon128.png`, `#007563` green AI-Continuity logo, `48×48` collapsed → `486×96` expanded toolbar) with an integrated **Console** (`ConsoleForm.cs`, `640×660`, 8 sections: `Overview`, `AI Applications`, `Create AI Prompt`, `Capture & OCR`, `Transfer History`, `Automation`, `Diagnostics`, `Settings`), **Create AI Prompt** protocol (`AICONTINUITY RESULT START` / `AICONTINUITY RESULT END` + strict marker parser in `PromptProtocol.cs`), conversation-aware Antigravity trailing `Copy Copy` fix, independent geometry OCR fallback, **Send when ready**, metadata-only `HistoryStore.cs` (`history.json`, max 100 entries), and `Ctrl+Alt+C` Console hotkey. Hover MIT attribution documented in `THIRD_PARTY_NOTICES.md` (source rev `de6046f774b049f9bd3f4b0a071c3c3bdb0378a9`).

- **Installed binary:** `%LOCALAPPDATA%\AI-Continuity\AI-Continuity.exe` (`SHA256: 0E23D0208474A1C720CEAD33050AC6F4C6A44B9EE3D524429905167F5B5C9570`, `219,648` bytes; matches `dist\AI-Continuity.exe`).
- **Running process:** single instance `PID 11256`, `41.9 MB` working set RAM.
- **Rules:** `%LOCALAPPDATA%\AI-Continuity\extraction_rules.json` (`SHA256: 0960F5E5156327599E69093FD9F0E0BFC72D568EDBED049789CF6BD9896965BE`).
- **Backup / rollback:** `%LOCALAPPDATA%\AI-Continuity\backup-pre-v070\` (prior `AI-Continuity.exe` `80356B08FB856E4F539A323D0164344887A5A48955CB0B8B0F817431E39CD5D4`). Rollback: stop `AI-Continuity.exe`, copy `backup-pre-v070\AI-Continuity.exe` back to `%LOCALAPPDATA%\AI-Continuity\AI-Continuity.exe`, relaunch.
- **New/modified files:** `THIRD_PARTY_NOTICES.md`, `desktop/PromptProtocol.cs`, `desktop/HoverWidget.cs`, `desktop/HistoryStore.cs`, `desktop/ConsoleForm.cs`, `desktop/ChatBridge.cs`, `desktop/Overlay.cs`, `scripts/build_overlay.ps1`, `tests/TransferChecks.cs`, `HANDOFF.md`, `desktop/README.md`.
- **Verification:**
  - `scripts/build_overlay.ps1 -Check` → `240 checks passed. No live sends.` (plus all ordered chat pair checks).
  - `python -B -m unittest discover -s tests` → `Ran 172 tests in 8.806s`, `OK (skipped=2)`.
  - 4 Playwright extension scripts (`test_extension.cjs`, `test_extension_reload.cjs`, `test_extension_inject.cjs`, `test_relay_sites.cjs`) → all PASSED.
  - Global hotkeys probed live (`RegisterHotKey` conflict check): `Ctrl+Alt+Space`, `Ctrl+Alt+S`, `Ctrl+Alt+O`, `Ctrl+Alt+C` all `win32_err=1409` (`REGISTERED_BY_OVERLAY`).
  - Live `--check` (read-only): `DeepSeek tab=True`, `Gemini tab=True`, `ChatGPT composer=True copyControl=True`, `Devin composer=True verifiedRange=True chars=686`, `Antigravity composer=True copyControl=True`, `ChatGPT Web tab=False`, `Devin Web tab=False`.
  - Visual previews verified (`collapsed-dark.png`, `collapsed-light.png`, `dark.png`, `light.png`, `console-overview.png`, `console-apps.png`, `console-prompt.png`, `console-diag.png`) — `"Capture & OCR"` mnemonic, horizontal scrollbar, and closed-card duplication fixed.
- **Not verified live:** End-to-end live message submission into unrelated user chats (not executed to preserve privacy and avoid unsolicited submissions). No Marrow changes; ₹0 additional expenditure; Chrome extension remains optional.
- **Next action:** Click the floating green AI-Continuity icon (or press `Ctrl+Alt+Space`), open Console (`Ctrl+Alt+C`), test `Create AI Prompt` in an isolated public chat, and verify one-click `Send →` / `Ctrl+Alt+S` and `Send when ready` end-to-end.


## AI-Continuity Relay v0.7.1 — Claude Desktop & Claude Web + 44×44 Logo 2026-12-26T11:45+05:30

Expanded AI-Continuity Relay from 7 to **9 applications** (**72 ordered source-destination pairs**) using a shared `AppSpec` registry in `desktop/ChatBridge.cs`, adding **Claude** (installed MSIX desktop app, discovered dynamically via `\WindowsApps\Claude_` + `__pzs8sxrjxfjjc`, never hardcoding version `20.3155.1.0` and excluding `~/.local/bin/claude.exe` CLI) and **Claude Web** (`https://claude.ai/`). Reduced the collapsed green AI-Continuity floating logo from `48×48` to **`44×44` px** with tightened circular padding and a proportionally scaled status indicator dot while keeping the expanded toolbar (`486×96`) and Console (`640×660`) unchanged.

- **Installed binary:** `%LOCALAPPDATA%\AI-Continuity\AI-Continuity.exe` (`SHA256: 64A886904319D32990B23A4CCB97BC69D733BFC920DDDCBD44B5539FA5DB10D7`, `226,816` bytes; matches `dist\AI-Continuity.exe`).
- **Running process:** single instance `PID 8596`, `44.4 MB` working set RAM.
- **Rules:** `%LOCALAPPDATA%\AI-Continuity\extraction_rules.json` (`SHA256: 732E864D4ED93AFDCCDBA41B64D761C031EB5884E2058D34617A0CB8BC780728`).
- **Backup / rollback:** `%LOCALAPPDATA%\AI-Continuity\backup-pre-v071\` (prior v0.7.0 `AI-Continuity.exe` `0E23D0208474A1C720CEAD33050AC6F4C6A44B9EE3D524429905167F5B5C9570`).
- **Claude Desktop live finding:** Running `Claude_20.3155.1.0_x64__pzs8sxrjxfjjc` (`PID 18904`, `AI - Continuity — Claude`) exposes a **shallow UIA tree** (3 WinCaptionButtons + empty `WebView` document) without `--force-renderer-accessibility` or CDP (`cdp_ports.claude = 9226`). Console honestly reports `Open · OCR ready (accessibility off) · OCR`, and full UIA/CDP rules + independent OCR profile activate automatically when available.
- **Files modified:** `desktop/ChatBridge.cs`, `desktop/Cdp.cs`, `desktop/Extraction.cs`, `desktop/extraction_rules.json`, `desktop/ReplyRegion.cs`, `desktop/PromptProtocol.cs`, `desktop/HoverWidget.cs`, `desktop/Overlay.cs`, `desktop/ConsoleForm.cs`, `tests/TransferChecks.cs`, `extension/content-claude.js`, `extension/manifest.json` (`0.6.6`), `extension/selectors.json`, `extension/background.js`, `extension/extractors.js`, `extension/content-common.js`, `extension/popup.js`, `scripts/test_extension.cjs`.
- **Verification:** `build_overlay.ps1 -Check` (`361 checks passed. No live sends.` including all 72 ordered pairs, Claude origins, `CleanEditor`, `CopyIndex`, OCR profiles, prompt variants, `44×44` logo), Python `unittest` (`172` ran, `2` skipped, `0` failures, `8.324s`), 4 Playwright scripts (`test_extension.cjs`, `reload`, `inject`, `relay_sites`), live `--check` (Claude detected, DeepSeek/Gemini tabs open, ChatGPT/Devin/Antigravity composers ready). Zero Marrow changes; ₹0 extra cost; Chrome extension remains optional.
- **Not verified live:** End-to-end live submission into Claude Desktop/Web or other active private chats. Launch Claude Desktop with accessibility or open `https://claude.ai/` in Chrome when testing native reply extraction.


## API & Provider Launcher Setup 2026-12-26T12:48+05:30

Diagnosed why `aicont.cli providers --route public` listed zero remote providers and `installed: false` for Ollama: Ollama was stopped (`127.0.0.1:11434` closed) and `NVIDIA_API_KEY` / `AICONT_NIM_PROTOTYPE` / `OPENROUTER_API_KEY` / `AICONT_ENABLE_OLLAMA` were unset in the shell (existing keys lived inside `~/.local/share/opencode/auth.json`).

- **Started Ollama:** `PID 7460` (`http://127.0.0.1:11434`), **6 models** online (`codegeex4:latest`, `sharp-coder:latest`, `fast-coder:latest`, `qwen3.5:4b`, `qwen2.5-coder:1.5b`, `qwen2.5-coder:7b`).
- **Added safe launcher:** `scripts/run_aicont.ps1` — starts Ollama if stopped, reads existing `nvidia` and `openrouter` API keys from `~/.local/share/opencode/auth.json` **in memory only**, sets `AICONT_ENABLE_OLLAMA=1` + `AICONT_NIM_PROTOTYPE=1` (opt-in `-IncludeAntigravity` / `-IncludeCodexLocal` flags), prints boolean status only, and restores env vars in `finally`. Zero secrets printed, copied, or committed.
- **Verified routing (`run_aicont.ps1 -Check`):**
  - `local`: `ollama:qwen2.5-coder:1.5b` (`installed: true`), `ollama:qwen2.5-coder:7b` (`installed: true`), `ollama:qwen3.5:4b` (`installed: true`), `llama.cpp`.
  - `public`: `nvidia-nim` (`daily_cap: 25`), `openrouter/free` (`daily_cap: 25`), plus the 3 Ollama models + `llama.cpp`.
  - Post-run env cleanup: `NVIDIA_API_KEY`, `OPENROUTER_API_KEY`, and `AICONT_NIM_PROTOTYPE` all `CLEARED`.
- **Live Antigravity quota check (read-only `agy usage --json`):** Gemini Models now show **12% weekly remaining** (reset `2026-12-29T17:40:22Z`) and **42% 5h remaining** (reset `2026-12-26T08:41:08Z`) — no longer at 0%.
- **Pending / not modified:** `tasks.db` (schema v1) and `devin-handoff.db` (schema v0) remain unmigrated; `aicont/catalog.json` left unchanged pending explicit live API call confirmation. No remote inference executed in this pass.
