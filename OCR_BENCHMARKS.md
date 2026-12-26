# AI-Continuity Hybrid OCR Benchmarks & Deployment Record

> **Measured:** 2026-12-26 (IST) on Windows 11 Pro Build `26300`, `14.79 GB` RAM, integrated `AMD Radeon(TM) Graphics` (`1 GB` VRAM, no CUDA).
> **Cost:** ₹0 additional expenditure — 100% local offline execution.
> **Note:** All measurements below are **synthetic in-memory bitmaps** rendered with `Segoe UI` (no private chat data, no screenshots saved to disk, no live sends to external AI chats).

---

## Dependency & Binary Versions

| Component | Version / Path | Verification |
| :--- | :--- | :--- |
| **`AI-Continuity.exe`** | `161,280` bytes at `%LOCALAPPDATA%\AI-Continuity\AI-Continuity.exe` | `SHA256: 7651358260B1AC10BE944A9EF8CFD952E1B68512455EABFF5B12AA2A50C76989` |
| **Previous backup** | `%LOCALAPPDATA%\AI-Continuity\backup-pre-ocr\AI-Continuity.exe` | `SHA256: 613AE6DBCD6715236DFEFDC262F73AF909F89E2A0E91B139D1F77FF3DF183F1F` |
| **`extraction_rules.json`** | `%LOCALAPPDATA%\AI-Continuity\extraction_rules.json` | `SHA256: 5089C2E40196B787C1AD94FD2435B2219D66FAE2B055B05F62974DF0C6867642` |
| **Windows OCR (`Windows.Media.Ocr`)** | Built-in OS WinRT (`en-US`, `en-GB`), `MaxImageDimension = 10000` | Compiled with installed `Windows.winmd` (`10.0.26100.0`) + `System.Runtime.WindowsRuntime.dll` |
| **Tesseract OCR** | `v5.5.6.20261219` (`leptonica-1.87.0`, `AVX2`) at `%LOCALAPPDATA%\AI-Continuity\tesseract\tesseract.exe` | Official release installer `SHA256: 094084A2C183BE3B2D834AE5E15A942EBB85695EA164B1364E50D650C931D7E8` matched GitHub release digest (`SPDX-2.3`) |
| **Tesseract model** | `eng.traineddata` (`tessdata_fast`, `4,113,088` bytes) | Contained in `%LOCALAPPDATA%\AI-Continuity\tesseract\tessdata\` |

---

## Measured Latency & Accuracy (`AI-Continuity.exe --ocr-bench`)

### 1. Stage Latency Breakdown

| Stage | Target | Measured Median | Measured p95 | Status |
| :--- | :--- | ---: | ---: | :--- |
| Windows OCR preprocessing (`1.5×` bicubic) | — | **`6.0 ms`** | **`9.0 ms`** | Pass |
| Windows OCR warm recognition | `< 500 ms` | **`19.0 ms`** | **`39.2 ms`** | **~26× faster than target** |
| Windows OCR cold first call (`dark-prose`) | — | **`47.0 ms`** | — | Pass |
| Validation & chrome filtering | — | **`0.0 ms`** | **`3.9 ms`** | Pass |
| Tesseract preprocessing (grayscale + dark invert + stretch) | — | **`7.5 ms`** | **`9.7 ms`** | Pass |
| Tesseract `--oem 1 --psm 6` (stdin PNG → stdout TSV) | `< 1000 ms` | **`162.0 ms`** | **`198.1 ms`** | **~6× faster than target** |
| Tesseract `--oem 1 --psm 7` (single line) | `< 1000 ms` | **`130.0 ms`** | **`130.0 ms`** | Pass |
| Tesseract `--oem 1 --psm 11` (sparse layout) | `< 1000 ms` | **`149.0 ms`** | **`158.0 ms`** | Pass |
| Combined Hybrid OCR (WinOCR + Tesseract fallback) | `< 1500 ms` | **`~195 ms`** | **`~255 ms`** | **~7.5× faster than target** |

*Decision:* Because cold-spawning Tesseract (`stdin` PNG → `stdout` TSV, zero temp files) already finishes in `130–202 ms`, a persistent background worker/daemon is unnecessary and saves idle RAM.

### 2. Per-Sample Accuracy (Synthetic In-Memory Bitmaps)

| Sample | WinOCR Cold (ms) | WinOCR Recall | WinOCR Flags | Tess `psm=6` (ms) | Tess `psm=6` Recall | Tess Avg Conf |
| :--- | ---: | ---: | :--- | ---: | ---: | ---: |
| `dark-prose` | `47` | **100%** | — | `189` | **100%** | `96.5` |
| `light-prose` | `17` | **100%** | — | `202` | **100%** | `96.8` |
| `small-font-11px` | `13` | `70%` | — | `164` | **100%** | `93.7` |
| `high-dpi-144` | `25` | **100%** | — | `162` | **100%** | `96.4` |
| `single-line` | `9` | **100%** | — | `130` (`psm=7`) | **100%** | `96.4` |
| `code-snippet` | `18` | `89%` | `code-like-review` | `138` | `67%` | `88.1` |
| `sparse-layout` | `40` | **100%** | — | `142` | **100%** | `96.4` |
| `chrome-filtered` | `27` | **100%** | `chrome-stripped:2` | `151` | **100%** | `95.9` |

Key findings:
- **`chrome-filtered`:** `"Tip: Hide or show the sidebar (Ctrl B)"` and `"Devin is awaiting instructions"` were stripped automatically with `100%` recall of the real reply.
- **`small-font-11px`:** Tesseract `psm=6` outperformed Windows OCR (`100%` vs `70%` recall), validating the hybrid fallback architecture.
- **`code-snippet`:** Both engines dropped recall on code punctuation/indentation (`89%` WinOCR, `67%` Tesseract), validating native text extraction priority (Tiers 1–4) and mandatory preview/review (`code-like-review`) for OCR-derived code.

### 3. Memory Footprint
- Idle live process (`PID 12884`): **`~43.4 MB`** working set (`45,551,616` bytes), zero continuous screen scanning.
- During `--ocr-bench` (`8` bitmaps × repeated WinOCR + Tesseract passes): **`29.8 MB`** start → **`66.3 MB`** final working set.

---

## Live Verification vs Synthetic Boundaries

- **Verified (synthetic + unit + build):** `157` desktop checks passed (`TransferChecks.exe`), `172` Python tests run (`OK`, `2` opt-in skips), all `4` Playwright extension scripts passed, `--ocr-bench` passed with real `Windows.Media.Ocr` and real `Tesseract 5.5.6`.
- **Verified (deployment + live OS):** Single running `AI-Continuity.exe` (`PID 12884`); all 3 global hotkeys registered (`Ctrl+Alt+Space`, `Ctrl+Alt+S`, `Ctrl+Alt+O` all returned `win32_err=1409` on duplicate probe).
- **Not verified live (safety constraint):** Live OCR/Send against real external user chats (`ChatGPT Windows`, `ChatGPT Web`, `Devin Local`, `Devin Web`, `Antigravity`, `DeepSeek`, `Gemini`) was not triggered to avoid sending test messages or reading private chats.

---

## Rollback Procedure

```powershell
Stop-Process -Name 'AI-Continuity' -Force -ErrorAction SilentlyContinue
$local = Join-Path $env:LOCALAPPDATA 'AI-Continuity'
Copy-Item "$local\backup-pre-ocr\AI-Continuity.exe" "$local\AI-Continuity.exe" -Force
Copy-Item "$local\backup-pre-ocr\extraction_rules.json" "$local\extraction_rules.json" -Force
Start-Process "$local\AI-Continuity.exe"
```

To remove the contained Tesseract install (optional; overlay continues working with Windows OCR only):
```powershell
Remove-Item "$env:LOCALAPPDATA\AI-Continuity\tesseract" -Recurse -Force
```

---

## How to Re-run the Benchmark

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build_overlay.ps1
& .\dist\AI-Continuity.exe --ocr-bench | Out-String
```
