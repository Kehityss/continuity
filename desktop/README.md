# AI Continuity for Windows

Open **AI Continuity** from Windows Start, then open a supported chat. The floating bar follows the active chat. It hides outside supported apps.

1. Choose the other chat on the right. The left side follows the current app.
2. Check the destination and your account allowance before pressing **Send**. Send now pastes the text and **presses Enter once** if the destination and complete text can be verified. There is no separate review step.
3. In **Auto**, the first available source wins. Highlighted text takes priority, followed by a fresh copy from the active chat app, the current draft and finally the latest finished answer. Choose **Selection**, **Clipboard**, **Prompt** or **Reply** for a specific source. Clipboard mode can also use text copied outside the chat or before the overlay started.

Auto tracks clipboard changes by sequence number and owner process. It only reads the text on Send. A fresh copy expires after two minutes, a source change or a transfer attempt. Chrome tabs share a process, so check the active chat and use a specific mode if unsure. Never send credentials or unapproved project content.

The overlay has no fixed character cutoff. It preserves whitespace and checks the entire receiving field twice, allowing Windows line-ending differences. It stops if focus or clipboard changes, a draft already exists, or the paste is incomplete. If the chat shortens the message or converts it to an attachment, **Save .txt** appears for 30 seconds while the full message is still on the clipboard. Save under a new name and attach it manually where supported. Provider and application limits still apply.

If the overlay reports that Enter was pressed but does not see the input clear, check the other chat before resending. The helper never automatically retries submission. Clearing an input does not guarantee that the provider accepted the prompt or completed the work.

Switching into the right-hand chat reverses the two labels. The left menu also switches apps. Drag the dotted grip to move the bar. The × button hides it. Use the notification area icon to show it again or exit. The separate browser extension is optional. Close its old floating shortcut with × if both bars are visible.

Supported targets are ChatGPT for Windows, Devin Local, Antigravity, and the DeepSeek and Gemini sites in Chrome. Keep one chat open per service. The helper matches Chromium tabs by name and checks the site before pasting. Multiple tabs, a streaming answer or changes to app controls can prevent detection. The helper uses the model already selected in the destination and cannot independently verify its billing or quota.

**Privacy.** Send uses the Windows clipboard, which can be retained by clipboard history or sync. Do not use it for secrets or private project data. The helper stores only the pair and screen position in the local AI-Continuity folder. It does not install a service, open a network port, or start at login.

## Developer checks

From the project root in PowerShell, run `.\scripts\build_overlay.ps1` to compile with the installed .NET Framework compiler and test all 20 ordered pairs. Run `.\dist\AI-Continuity.exe --check | Out-String` to report supported controls without extracting replies or sending text. Run the executable without flags to show the bar. The executable uses Windows UI Automation. Detection depends on the English labels and installed program locations in this setup.
