# Third-Party Notices

AI-Continuity Relay incorporates or adapts components from the following open-source projects. All third-party copyrights remain with their respective authors.

---

## Hover (`promptadvisers/hover`)

- **Repository:** https://github.com/promptadvisers/hover
- **Inspected revision:** `de6046f774b049f9bd3f4b0a071c3c3bdb0378a9`
- **License:** MIT License

### Reused / Adapted Components

| Hover Source File | AI-Continuity File | What Was Reused / Adapted |
| :--- | :--- | :--- |
| `public/widget.js` (`widgetGesture()`) | `desktop/HoverWidget.cs` (`WidgetGesture`) | 4-pixel pointer drag threshold, drag-vs-click suppression logic, non-activating gesture state transitions. |
| `public/theme.css` | `desktop/HoverWidget.cs` (`HoverPalette`) | Light and dark color tokens (`#FFFFFF`/`#09101D`/`#2468B5`/`#27836C`/`#B53226`/`#E6C17C` light; `#0F1622`/`#EEF3FA`/`#6AA5EE`/`#4CC3A0`/`#F0796D`/`#E9C47E` dark). |
| `public/console.js` (`consoleUI()`) | `desktop/ConsoleForm.cs` | Anchored tabbed control-panel layout pattern, card status styling, open/close returning focus to the widget, preserving active context. |

AI-Continuity uses its own original green logo (`extension/icon128.png`, `#007563`) and does **not** import Hover's branding, voice stack, telemetry, or external services.

### MIT License Text (Hover)

```text
MIT License

Copyright (c) 2026 Prompt Advisers

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## Tesseract OCR (`tesseract-ocr/tesseract`)

- **Repository:** https://github.com/tesseract-ocr/tesseract
- **Installed version:** `5.5.6.20261219` (`%LOCALAPPDATA%\AI-Continuity\tesseract\`)
- **Model:** `tessdata_fast` `eng.traineddata` (`4,113,088` bytes)
- **License:** Apache License 2.0 (see `tesseract\LICENSE` inside installation directory).
- **Sub-dependency:** Leptonica `1.87.0` — BSD 2-clause license.
- **Usage:** Invoked locally via `stdin` PNG → `stdout` TSV (`desktop/TesseractAdapter.cs`) with no network calls or temp files.

---

## Microsoft PowerToys Text Extractor (`PowerOCR`) — Design Reference

- **Repository:** https://github.com/microsoft/PowerToys (`src/modules/PowerOCR`)
- **License:** MIT License
- **Usage:** Preprocessing constants (`1.5×` bicubic upscale, `64px` minimum dimension, `8px` pad, `Format32bppRgb` capture format, single-write clipboard retry pattern) adapted in `desktop/OcrPreprocessor.cs` and `desktop/ScreenCapture.cs`.
