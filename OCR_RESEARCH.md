# OCR Architecture Research for AI-Continuity Overlay

> **Scope:** Primary-source research only — no application code modified, no packages installed, ₹0 additional cost.
> **Date:** 2026-12-26
> **Host verified:** Windows 11 Pro Build `26300`, `14.79 GB` RAM, `AMD Radeon(TM) Graphics` (`1024 MB` VRAM), Python `3.11.9`, `torch 2.9.1+cpu` (`cuda: False`, `mps: False`).

---

## Executive Verdict

| Engine | Best Fit for AI-Continuity? | Works Offline on This PC? | License | Extra Install / Size | Verdict |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`Windows.Media.Ocr` (`OcrEngine`)** *(same API behind `Win + Shift + T`)* | **YES — Primary OCR tier** | **Yes (already built into Windows 11)** | OS built-in (MIT for PowerOCR wrapper patterns) | **0 MB / 0 downloads** (`Windows.winmd` + `System.Runtime.WindowsRuntime.dll` already present) | **Adopt first.** Fastest, smallest, zero dependencies, pure in-process C# in `AI-Continuity.exe`. |
| **Tesseract OCR (`tesseract-ocr/tesseract` v5.5.6)** | **Optional Secondary tier** | Yes (CPU-only, fast for regions) | Apache-2.0 (+ Leptonica BSD-2) | Not installed; `eng.traineddata`: `~4 MB` (`tessdata_fast`) or `~15 MB` (`tessdata_best`) + binary | **Optional fallback** only when you need 100+ languages, code/monospace tuning (`--psm`), or `hOCR`/`TSV` output. |
| **Baidu Unlimited-OCR-2 (`baidu/Unlimited-OCR`)** | **NO for live overlay** *(remote GPU only)* | **No** (hardcoded `.cuda()`, tested on `NVIDIA A800-80GB`) | MIT | ~`3.3B` params, ~`5.0–6.7 GB` safetensors + custom Linux SGLang wheel | **Do not embed locally.** Built for 100+ page book/PDF parsing on datacenter GPUs, not sub-second screen-region copy/paste. |

---

## 1. Windows `Win + Shift + T` — PowerToys Text Extractor & Native `Windows.Media.Ocr`

### Clarification: What `Win + Shift + T` Actually Is
- **`Win + Shift + T`** is the default shortcut for **Microsoft PowerToys Text Extractor** (`PowerOCR`), **not** bare Windows itself. PowerToys is **not currently installed** on this PC.
- **Bare Windows 11** includes **Snipping Tool** (`Microsoft.ScreenSketch 11.2608.41.0` — installed on this PC), activated via **`Win + Shift + S`**, which offers **Text actions** (*Copy all text*, *Copy as table*, *Quick redact*) completely offline on-device.
- Underneath, PowerToys Text Extractor wraps the OS-native WinRT **`Windows.Media.Ocr.OcrEngine`** API (`OcrEngine.TryCreateFromLanguage`, `OcrEngine.RecognizeAsync(SoftwareBitmap)`).

### Verified Source Architecture (`microsoft/PowerToys`, `src/modules/PowerOCR`)
Inspected directly from the sparse checkout of `microsoft/PowerToys`:

```mermaid
flowchart LR
    A["Hotkey / Trigger"] --> B["NativeSelectionWindow<br/>(Pure GDI HWND, Format32bppRgb)"]
    B --> C["Cropped System.Drawing.Bitmap<br/>(Region / SingleLine / Table / Word)"]
    C --> D["BitmapPreprocessor.Prepare<br/>(1.5x bicubic upscale, min 64px, +8px pad)"]
    D --> E["WindowsOcrRecognizer<br/>(BMP MemoryStream -> BitmapDecoder -> SoftwareBitmap)"]
    E --> F["Windows.Media.Ocr.OcrEngine<br/>(RecognizeAsync -> Lines & Word BoundingRects)"]
    F --> G["Formatter<br/>(OcrTextFormatter / TableTextFormatter)"]
    G --> H["ClipboardWriteOperation<br/>(SetContent once, retry Flush 5x @ 50ms)"]
```

Key engineering details learned from the primary source:
1. **`NativeSelectionWindow.cs`** (lines 22–88): Uses a dedicated **pure native GDI HWND** thread (no WinUI/XAML content island) with `PixelFormat.Format32bppRgb` clones so zero-alpha GDI screen captures never turn transparent. Ideal pattern for AI-Continuity's WinForms/Win32 `AI-Continuity.exe`.
2. **`TextExtractorService.cs`** (lines 14–118):
   - Applies **`EnhancedScale = 1.5`×** upscale whenever `(W * 1.5 <= OcrEngine.MaxImageDimension)` and `(H * 1.5 <= OcrEngine.MaxImageDimension)`, falling back to `1.0`× or downscaling to fit.
   - Supports 4 extraction modes: `Region`, `SingleLine`, `Table`, and `Word` (point hit-test via inverse-transformed coordinates).
3. **`BitmapPreprocessor.cs`** (lines 11–67):
   - Enforces `MinimumDimension = 64` and adds `Padding = 8` pixels using `source.GetPixel(0, 0)` background fill when a selection is small.
   - Uses `InterpolationMode.HighQualityBicubic` + `PixelOffsetMode.HighQuality`.
4. **`WindowsOcrRecognizer.cs`** (lines 15–81):
   - Serializes `Bitmap` → `MemoryStream` (`ImageFormat.Bmp`) → `AsRandomAccessStream()` → `BitmapDecoder.CreateAsync` → `GetSoftwareBitmapAsync()` → `OcrEngine.RecognizeAsync(softwareBitmap)`.
   - Returns structured `OcrLineData` + `OcrWordData` with exact bounding boxes.
5. **`OcrTextFormatter.cs` & `TableTextFormatter.cs`**:
   - Handles RTL word order reversal, CJK-aware spacing (no forced spaces for `zh`/`ja`, keeps `.gitignore` / `%PATH%` intact).
   - Projects OCR cell bounds into row/column segments with `6px` overlap tolerance (`OcrBoundsTolerance = 6`) to output clean tab-separated tables.
6. **`ClipboardWriteOperation.cs`** (lines 16–53):
   - Writes clipboard **once**, then retries `Flush()` up to `5` times (`50ms` delay) on `CannotOpenClipboard` (`0x800401D0`) — prevents overwriting content copied by another app while retrying.

### Live Verification on This PC
Checked directly in Windows PowerShell 5.1:
- `OcrEngine.MaxImageDimension = 10000`
- `OcrEngine.TryCreateFromUserProfileLanguages()` → `True`
- Installed languages: `en-GB` (English UK), `en-US` (English US)
- Both compile references for `.NET Framework 4.x` (`csc.exe`, already used by `scripts/build_overlay.ps1`) exist on disk:
  - `C:\WINDOWS\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.WindowsRuntime.dll` (`146,232` bytes)
  - `C:\Program Files (x86)\Windows Kits\10\UnionMetadata\10.0.26100.0\Windows.winmd` (`7,451,648` bytes)
- *(Caveat to verify during build)*: `OcrEngine` recognizes pixels inside **one flat bitmap** without semantic DOM awareness — it can miss indentation in code blocks, confuse `l`/`1`/`O`/`0` on low-DPI screens, and will OCR UI chrome (buttons/timestamps) if included in the dragged box. Adding `1.5×` upscale + clean region cropping minimizes this.

---

## 2. Tesseract OCR (`tesseract-ocr/tesseract`)

### Primary-Source Facts (HEAD `a924623`, `VERSION`: `5.5.6`)
- **License:** Apache-2.0 (`libtesseract` + CLI `tesseract`). Depends on **Leptonica** (BSD 2-clause) for image I/O (`PNG`, `JPEG`, `TIFF`, `zlib`).
- **Two engines inside one binary (`--oem`):**
  - `--oem 0`: Legacy Tesseract 3 pattern/character classifier (needs legacy-enabled `tessdata`).
  - `--oem 1`: **Neural net LSTM line recognizer** (Tesseract 4/5 default).
  - `--oem 2`: Legacy + LSTM combined.
  - `--oem 3`: Default based on available data.
- **LSTM Architecture (verified from `src/lstm/`):**
  - Modular C++ network layers: `input` → `convolve` → `maxpool` → `reconfig` → `lstm` (with `reversed` for bidirectional) → `fullyconnected` → `plumbing`/`series`/`parallel` composition → **`recodebeam`** CTC beam-search decoder (`TF_INT_MODE` quantized int8 inference support via `weightmatrix.cpp` / `lstmrecognizer.h`).
- **Page Segmentation Modes (`--psm`, verified from `doc/tesseract.1.asc`):**
  - `3` = Automatic page segmentation (default, no OSD)
  - `4` = Single column of variable sizes (very good for chat bubbles)
  - `6` = Single uniform block of text (strong for code blocks/paragraphs)
  - `7` / `13` = Single text line / raw line
  - `11` = Sparse text in no particular order
- **Output formats:** plain text, `hOCR` (HTML with word bboxes), `TSV`, `ALTO`, `PAGE` XML (polygons or bboxes), searchable PDF, invisible-text-only PDF.
- **Languages & Models:** 100+ languages via `.traineddata` files:
  - `tessdata_fast` (`eng.traineddata` ≈ `4 MB`): 8-bit integer-quantized LSTM — fastest on CPU.
  - `tessdata_best` (`eng.traineddata` ≈ `15 MB`): float LSTM — highest accuracy on CPU.
  - `tessdata` (`eng.traineddata` ≈ `23.5–24.5 MB`): includes legacy + LSTM.
- **Privacy & GUI:** No GUI included. Offline; README explicitly states it does not transfer data over the network unless requested.
- **Current status on this PC:** Not installed (`Get-Command tesseract` returned empty).

### Strengths & Trade-offs vs `Windows.Media.Ocr`
- **Stronger:** 100+ languages without Windows language packs, tunable `--psm 6` / `4` for uniform prose/code blocks, `--dpi 300`, `TSV`/`hOCR` output, quantized `tessdata_fast` works smoothly on CPU.
- **Weaker:** External binary/DLL dependency (extra install/bundle + process spawn overhead ~150–400ms per CLI call unless keeping `libtesseract` loaded via P/Invoke), expects clean preprocessed high-DPI grayscale/binarized input (dark-mode white-on-black chat UIs often need **color inversion** before Tesseract for peak accuracy).

---

## 3. Baidu Unlimited-OCR / Unlimited-OCR-2 (`baidu/Unlimited-OCR`)

### Primary-Source Facts (HEAD `d6708ae`, MIT License)
- **Papers:** *Unlimited OCR Works* (`arXiv:2606.23050`, June 2026) and *Unlimited OCR Works 2* (`arXiv:2610.39308`, Oct/Nov 2026), Baidu ERNIE Team.
- **Model Scale (Hugging Face):**
  - `baidu/Unlimited-OCR`: ~`3B` params (~`500M` activated), `~6.67 GB` `model.safetensors`.
  - `baidu/Unlimited-OCR-2`: ~`3.3B` params, `~5.0–6.7 GB` sharded safetensors.
- **Core Innovation — SR-SWA (Sparse Reference Sliding Window Attention):**
  - Compresses text-visual attention interactions from ultra-long multi-page sequences down to a fixed-size set of working references (e.g., `512` tokens).
  - Keeps per-step decoding latency and memory nearly constant across hundreds of pages (e.g., `MPDocBench` `131,072` context, `MarathonDocBench` `786,432` context in `infer.py`).
- **Dual Image Encoding Modes:**
  - **Single-page (`infer`)**: dynamic tiling (**gundam mode**, `crop_mode=True`).
  - **Multi-page (`infer_multi`)**: global view per page (**base mode**, `crop_mode=False`) with prompt `"<PAGE><image>" * n + "Multi page parsing."`.
- **Structured Output Format (verified from `utils/process_unlimitedOCR2.py`):**
  - Does **not** emit Markdown directly. Outputs layout-tagged tokens:
    `<PAGE><BLOCK>title<LEVEL1>[x1,y1,x2,y2]<FORK>...`
    including `cross_table` / `append_table` / `<MERGE>` tags.
  - A post-processor (`process_unlimitedOCR2.py`) uses union-find grouping to merge cross-page tables (deduplicating repeated headers up to `MAX_HEADER_ROWS = 5`), collapses headings into a single-rooted Markdown tree, and replaces images with `![](pageN_x1_y1_x2_y2.jpg)`.
- **Serving & Hardware Requirements (verified from `README.md`):**
  - **Transformers path:** Tested on **`NVIDIA A800-80GB`**, `torch==2.13.0`, `transformers==4.52.1`, **`torch_dtype=torch.bfloat16`**, hardcoded **`.cuda()`**.
  - **SGLang path (recommended):** Ships a custom Linux wheel `wheel/sglang-0.5.20.dev13+g75b9b06b02-py3-none-any.whl`, relies on `/dev/shm` shared memory, `PYTORCH_CUDA_ALLOC_CONF=expandable_segments:True`, CUDA graphs (`full`), and exposes OpenAI-compatible `POST /v1/chat/completions` on port `10000` with a custom `DeepseekOCRNoRepeatNGramLogitProcessor`.
  - **On this PC:** Cannot run locally — no NVIDIA GPU, only `1 GB` VRAM integrated AMD Radeon, `torch 2.9.1+cpu`. Could only be used via a remote GPU server / cloud API (violating the ₹0 local-PC goal unless hosted on a free remote GPU like Colab/Kaggle via HTTP).

---

## 4. Recommended Architecture for AI-Continuity Overlay

Do **not** replace DOM/UIA/CDP extraction with OCR — exact text extraction (preserving exact code indentation, symbols, URLs, and Unicode) is always superior when available. Use OCR as an **explicit user-triggered region capture fallback** (e.g., when ChatGPT Desktop `OpenAI.Codex` has shallow UIA, when an AI shows text inside a screenshot/image/PDF viewer, or when selecting a partial reply manually fails).

### Proposed 4-Tier Capture Pipeline

```mermaid
flowchart TD
    S["User triggers Send / Capture"] --> T1{"Tier 1: Selection<br/>(UIA / CDP)"}
    T1 -- "Found" --> G["Bridge.Guard()<br/>(secret / null-byte / size check)"]
    T1 -- "Empty" --> T2{"Tier 2: Fresh Copy<br/>(Clipboard sequence)"}
    T2 -- "Found" --> G
    T2 -- "Empty" --> T3{"Tier 3: Verified Reply<br/>(UIA / CDP block)"}
    T3 -- "Found" --> G
    T3 -- "Failed / Shallow UIA<br/>or user presses OCR hotkey" --> T4["Tier 4: Region OCR Capture<br/>(Native GDI drag-box)"]
    T4 --> E1["Primary: Windows.Media.Ocr<br/>(1.5x bicubic, min 64px, +8px pad)"]
    E1 --> E2["Optional: Tesseract --psm 6<br/>(if installed & non-EN or code mode)"]
    E1 --> G
    E2 --> G
    G --> P["Transfer.Submit()<br/>(paste, verify full text twice, Enter once)"]
```

### Concrete Integration Blueprint (When Ready to Build)
1. **Trigger:** Add a dedicated mode (`OCR Region`) in the `Auto ▾` menu **or** a global hotkey (e.g., `Ctrl + Alt + O` or `Ctrl + Alt + T`, avoiding `Ctrl + Alt + Space` toggle, `Ctrl + Alt + S` quick-send, and `Win + Shift + T` PowerToys).
2. **Capture Surface:** Implement a lightweight WinForms/GDI drag-rectangle overlay modeled on PowerToys' `NativeSelectionWindow.cs` (`PixelFormat.Format32bppRgb`, Escape cancels, multi-monitor `VirtualScreen` bounds).
3. **Preprocessing:** Borrow PowerOCR's exact preprocessing constants (`1.5×` upscale capped at `OcrEngine.MaxImageDimension`, `min 64px`, `+8px` border padding). For Tesseract (if added later), detect dark background (`avg luma < 128`) and invert to black-on-white before running `--psm 6`.
4. **In-process OCR Engine (`desktop/OcrCapture.cs`):** Compile directly with existing `csc.exe` by referencing:
   - `System.Runtime.WindowsRuntime.dll`
   - `C:\Program Files (x86)\Windows Kits\10\UnionMetadata\10.0.26100.0\Windows.winmd`
   - Zero new NuGet packages, zero Python runtime, zero RAM overhead while idle.
5. **Safety & Compatibility:**
   - Pass OCR output through **`Bridge.Guard(text)`** (never bypass credential detection).
   - Normalize line endings with **`Theme.NormalizeNewlines(text)`**.
   - Show a brief preview/confirm or copy-only option if OCR returns `< 20` chars or low-confidence garbage, since OCR can misread characters.
   - Keep `ClipboardWriteOperation` single-set + bounded retry pattern (`0x800401D0`) to prevent clipboard races.
   - Keep `Unlimited-OCR-2` strictly out of the local desktop binary; only consider its HTTP `/v1/chat/completions` contract later if you add an optional "Parse multi-page PDF on remote GPU" tool.

---

## Primary Sources Cited
1. **Baidu Unlimited-OCR:** `https://github.com/baidu/Unlimited-OCR` (HEAD `d6708ae`) — `README.md`, `infer.py`, `utils/process_unlimitedOCR2.py`, `LICENSE`; papers `arXiv:2606.23050`, `arXiv:2610.39308`; HF model cards `baidu/Unlimited-OCR` & `baidu/Unlimited-OCR-2`.
2. **Microsoft PowerToys Text Extractor (`PowerOCR`):** `https://github.com/microsoft/PowerToys` — `src/modules/PowerOCR/PowerOCR.Core/Services/TextExtractorService.cs`, `Ocr/WindowsOcrRecognizer.cs`, `Imaging/BitmapPreprocessor.cs`, `Formatting/OcrTextFormatter.cs`, `Formatting/TableTextFormatter.cs`, `PowerOCR/Helpers/NativeSelectionWindow.cs`, `PowerOCR/Helpers/ClipboardWriteOperation.cs`.
3. **Microsoft Learn:** `Windows.Media.Ocr.OcrEngine` & `PowerToys Text Extractor` docs; Windows 11 Snipping Tool *Text actions* docs (`Microsoft.ScreenSketch 11.2608.41.0` installed locally).
4. **Tesseract OCR:** `https://github.com/tesseract-ocr/tesseract` (HEAD `a924623`, `VERSION: 5.5.6`) — `README.md`, `LICENSE`, `doc/tesseract.1.asc`, `src/lstm/lstmrecognizer.h`; `tessdata_fast` / `tessdata_best` / `tessdata` official model sizes.
5. **Local Host Verification:** PowerShell 5.1 queries executed directly against Windows 11 Build `26300` on 2026-12-26.
