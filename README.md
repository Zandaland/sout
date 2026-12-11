# Sout for Windows

**Private, local-first voice dictation and meeting transcription for Windows 10 & 11.**

Sout runs speech recognition locally on your PC using `sherpa-onnx` (CUDA / DirectML / CPU) and `Silero VAD v5`—no audio leaves your machine unless you explicitly configure an external **AI Polish** provider.

> **Status: `v0.1.0-beta`** — Early open-source beta release. Feedback, bug reports, and PRs are welcome!

---

## Highlights

- **100% Local Speech Recognition**: Download, switch, and manage curated local models right from the app—including **Parakeet TDT 0.6B v3** (default), **SenseVoice**, **Moonshine**, and **Whisper** (Tiny through Large v3 Turbo), with automatic GPU acceleration (CUDA / DirectML) and CPU fallback.
- **Global Windows Shortcuts (`WH_KEYBOARD_LL`)**:
  - **Hold-to-Talk** (default: `Right Alt`) — hold, speak, release to insert at the cursor in any app (including Windows Terminal, PowerShell, VS Code, browsers, and Office).
  - **Double-Tap Hands-Free** — double-tap to lock recording, tap once to stop.
  - **Edit Mode** — select text anywhere, hold your Edit Mode shortcut, and speak a rewrite instruction.
  - **Paste Last Transcript** (`Ctrl + Alt + V`) & **Esc** to cancel silently.
- **Voice Commands & Hallucination Filtering**: Spoken punctuation (`comma`, `period`, `new line`, `press enter`), standalone commands (`scratch that`, `select all`, `delete that`), automatic Whisper hallucination filtering, and optional filler-word removal.
- **AI Polish & Vocabulary**: Optional post-processing using **Local Gemma** (via `llama-server.exe`) or any OpenAI-compatible API (keys encrypted with Windows DPAPI), per-app prompts, custom vocabulary, offline pronunciation dictionary, voice snippets, and auto-learning from your edits.
- **Dual-Track Meetings**: Records your microphone (**You**) + **WASAPI Loopback** system/call audio (**Them**) with live streaming transcription, lightweight speaker diarization, speaker renaming, built-in summary templates (General, 1:1, Stand-up, Interview), external audio/video file import, and Markdown export.
- **Windows 11 Native Polish**: Mica backdrop, live OS Dark/Light theme sync, frame-rate independent draggable Floating Pill with edge snapping, idle click-through, fullscreen game/presentation auto-hide, dynamic system tray status badges, virtualized transcript history, and one-click SHA-256 verified updates.
- **Scriptable CLI (`sout-cli`)**: Control Sout over a local Named Pipe (`sout-cli app status`, `sout-cli dictate start|stop`, `sout-cli meeting start|stop`, `sout-cli history list`, etc.) with auto-launch and `--json` output.

---

## Download (`v0.1.0-beta`)

Grab the latest build from **GitHub Releases**:

- **`Sout-Setup-0.1.0-beta.exe`** — Standard Windows x64 installer (no admin rights required).
- **`Sout-0.1.0-beta-win-x64-portable.zip`** — Portable self-contained build (unzip and run `Sout.exe`).
- **`checksums.txt`** — SHA-256 hashes for verifying downloads (also checked automatically by Sout's built-in updater).

> **Windows SmartScreen note:** `v0.1.0-beta` is an unsigned open-source beta build. Windows Defender SmartScreen may show *"Windows protected your PC"* on first run—click **More info → Run anyway**, or verify the file's SHA-256 against `checksums.txt` before running.

---

## Build from Source

Requires **.NET 8 SDK** on Windows 10/11 (x64).

```powershell
# Build Release
dotnet build Sout.sln -c Release

# Run the test suite
dotnet test Sout.sln -c Release

# Launch Sout
.\src\Sout.App\bin\Release\net8.0-windows\Sout.exe

# Package self-contained portable ZIP + Inno Setup installer + checksums.txt
.\packaging\build-installer.ps1 -Version 0.1.0-beta
```

### CLI Examples

Enable CLI access in **Settings → System & Updates**, then run:

```powershell
sout-cli app status
sout-cli dictate start
sout-cli dictate stop
sout-cli meeting start "Weekly Sync"
sout-cli history list --json
```

---

## Architecture

| Project | Purpose |
| --- | --- |
| `src/Sout.Core` | Audio capture (WASAPI + Loopback), anti-aliased resampling, `sherpa-onnx` & GGUF ASR, Silero VAD, AI Polish pipeline, Meetings, Settings, DPAPI vault, Named Pipe JSON-RPC server, Diagnostics exporter |
| `src/Sout.App` | Native WPF UI (Windows 11 Mica, Floating Pill, System Tray, Transcripts, Meetings, Speech Models, AI Polish, Settings) |
| `src/Sout.CLI` | `sout-cli.exe` command-line client for automation and scripting |
| `tests/Sout.Tests` | xUnit test suite covering dictation, resampling, VAD, diarization, CLI RPC contracts, update SHA-256 verification, and diagnostics redaction |

---

## License

MIT — see [LICENSE](LICENSE).
