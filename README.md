<div align="center">

<img src="src/Sout.App/Assets/icon.png" alt="Sout logo" width="112" />

# Sout

**Private, local-first voice dictation and meeting transcription for Windows.**

Hold a key. Speak. It types — right into whatever app you're in.

[**Download**](https://github.com/Zandaland/sout/releases/latest) · [**Report a bug**](https://github.com/Zandaland/sout/issues/new) · [**Changelog**](CHANGELOG.md) · [**License**](LICENSE)

[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Status](https://img.shields.io/badge/status-beta-orange.svg)](https://github.com/Zandaland/sout/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6.svg)](#requirements)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Local](https://img.shields.io/badge/speech-100%25%20local-2ea44f.svg)](#privacy)

</div>

---

Sout is a native Windows dictation app. Speech recognition runs **on your machine** with [`sherpa-onnx`](https://github.com/k2-fsa/sherpa-onnx) and **Silero VAD v5** — audio never leaves your PC unless you deliberately plug in a cloud **AI Polish** provider.

No accounts. No subscriptions. No per-word billing. Just a fast, quiet tool that lives in your tray.

## Features

| | |
| --- | --- |
| 🎙️ **Hold-to-talk anywhere** | Hold `Right Alt`, speak, release — the text lands at your cursor in any app: browsers, VS Code, Slack, Office, even Windows Terminal and PowerShell. |
| 🧠 **Local models, your choice** | Parakeet TDT 0.6B v3 (default), SenseVoice, Moonshine, and the Whisper family. Download and switch inside the app. |
| ⚡ **GPU when you have one** | Automatic CUDA / DirectML detection with graceful CPU fallback and tuned thread counts. |
| ✋ **Hands-free mode** | Double-tap the hotkey to lock recording, tap once to stop. |
| ✏️ **Edit Mode** | Select any text, hold your Edit Mode shortcut, and speak the rewrite. No copying and pasting. |
| ✨ **AI Polish** *(optional)* | Clean up filler words and fix punctuation with local Gemma or any OpenAI-compatible API. Keys are encrypted with Windows DPAPI. |
| 📚 **Vocabulary that learns** | Custom terms, an offline pronunciation dictionary, voice snippets, and automatic learning from the edits you make. |
| 🗣️ **Voice commands** | Say `comma`, `period`, `new line`, `press enter`, `scratch that`, `select all`. |
| 👥 **Meetings** | Dual-track recording — your mic (**You**) plus system/call audio via WASAPI loopback (**Them**) — with live transcription, speaker labels, summaries, and Markdown export. |
| 🕵️ **Privacy mode** | Per-app incognito keeps password managers and browser private windows out of history, and card numbers, e-mails, and phone numbers are redacted before cloud AI Polish and before anything is saved. |
| 🪟 **Windows 11 native** | Mica backdrop, live dark/light sync, a draggable floating pill, tray status badges, and fullscreen auto-hide. |
| ⌨️ **Scriptable** | `sout-cli` drives the app over a local Named Pipe with JSON output for automation. |

## Privacy

- Audio is captured, resampled, and transcribed **entirely offline**.
- Recordings and transcripts are stored only in your local app data folder.
- The optional AI Polish feature is **off by default**. When enabled with a cloud provider, only the text of that single transcript is sent — never audio.
- API keys are encrypted at rest using Windows DPAPI.
- **Privacy mode**: dictation into excluded apps (password managers are pre-seeded, plus Chrome Incognito, Edge InPrivate, and Firefox Private Browsing windows) is inserted normally but never written to history or stats.
- Card numbers (checksum-validated), e-mail addresses, and phone numbers are replaced with reversible placeholders before any cloud AI Polish request and restored before insertion. Saved history keeps readable masks such as `[card ending 1234]` and `[email hidden]`.
- **Settings → Export Diagnostics ZIP** produces a shareable bundle with logs automatically redacted and your transcripts and secrets excluded.

## Requirements

- **Windows 10 or Windows 11** — both **x64** and **ARM64** builds are provided
- ~2 GB free disk for the app plus a speech model
- A microphone (any WASAPI input device)

The installer and portable build are **self-contained** — you do not need to install .NET.

> **ARM64 note:** Windows on ARM runs Sout natively (no emulation). The ONNX speech models — Parakeet, SenseVoice, Moonshine, Whisper — are fully supported. The GGUF/llama.cpp engine (`transcribe.dll`) is currently **x64-only**, so those extra models are hidden on ARM64.

## Install

### Installer (recommended)

1. Download the installer for your PC from [**Releases**](https://github.com/Zandaland/sout/releases/latest):
   - `Sout-Setup-<version>.exe` — Intel/AMD **x64**
   - `Sout-Setup-<version>-arm64.exe` — Windows on **ARM64** (Snapdragon X, Surface Pro X, etc.)
2. Run it. It installs per-user to `%LOCALAPPDATA%\Programs\Sout` — **no admin rights needed**.
3. Launch Sout and pick a speech model when prompted.

> Not sure which you have? Open **Settings → System → About** and check **System type**.

### Portable

Download `Sout-<version>-win-x64-portable.zip` or `Sout-<version>-win-arm64-portable.zip`, extract it anywhere, and run `Sout.exe`.

### Verify your download

Each release ships a `checksums.txt`. To verify:

```powershell
Get-FileHash .\Sout-Setup-<version>.exe -Algorithm SHA256
```

Compare the output against the matching line in `checksums.txt`.

> **SmartScreen:** beta builds are not code-signed yet, so Windows may warn on first run. Click **More info → Run anyway**, or verify the hash above first.

## First run

1. **Download a model** — Parakeet TDT 0.6B v3 is a good default for English.
2. **Test the hotkey** — click into any text field and hold `Right Alt`.
3. **Tune it** — set your microphone, hotkeys, and appearance in **Settings**.

Nothing else is required. Sout starts in the system tray and stays out of the way.

## Shortcuts

| Action | Default |
| --- | --- |
| Hold to dictate | `Right Alt` |
| Hands-free (double-tap, then tap to stop) | `Right Alt` ×2 |
| Cancel recording silently | `Esc` |
| Paste last transcript | `Ctrl + Alt + V` |
| Edit selected text | Configurable in Settings |
| Open app sections | `Ctrl + 1..6` |

All shortcuts are rebindable.

## Speech models

| Model | Best for | Languages |
| --- | --- | --- |
| **Parakeet TDT 0.6B v3** | Default. Fast, accurate English dictation | English |
| **SenseVoice** | Multilingual, very low latency | zh, en, ja, ko, yue |
| **Moonshine Base** | Lightweight English on slower machines | English |
| **Whisper** (Tiny → Large v3 Turbo) | Broad language coverage and meeting audio | 90+ |

Sout picks a GPU backend automatically when it detects CUDA or DirectML support, and falls back to CPU otherwise.

## Command line

Enable **Settings → System & Updates → Allow `sout-cli` command-line access**, then:

```powershell
sout-cli app status
sout-cli dictate start
sout-cli dictate stop
sout-cli meeting start "Weekly Sync"
sout-cli meeting stop
sout-cli history list --json
```

`sout-cli` starts Sout in the background if it isn't running. Pass `--json` for machine-readable output.

## Build from source

```powershell
git clone https://github.com/Zandaland/sout.git
cd sout

dotnet build Sout.sln -c Release
dotnet test  Sout.sln -c Release

# Run
.\src\Sout.App\bin\Release\net8.0-windows\Sout.exe
```

Requires the **.NET 8 SDK** on Windows.

### Package a release

```powershell
.\packaging\build-installer.ps1 -Version <version>
```

Produces self-contained portable ZIPs and installers for **both x64 and ARM64**, plus a SHA-256 `checksums.txt` under `artifacts\release\`. Build one architecture only with `-Runtime x64` or `-Runtime arm64`. Inno Setup 6 is only needed for the installers.

## Project layout

| Path | Purpose |
| --- | --- |
| `src/Sout.App` | WPF UI — floating pill, tray, transcript history, meetings, settings |
| `src/Sout.Core` | Audio capture and resampling, ASR, VAD, AI Polish, meetings, storage, Named Pipe RPC |
| `src/Sout.CLI` | `sout-cli` client for scripting and automation |
| `tests/Sout.Tests` | xUnit suite covering dictation, audio, RPC contracts, updates, and diagnostics |
| `packaging/` | Inno Setup script and release packaging |
| `runtimes/win-x64/native` | Bundled native inference libraries |

## Contributing

Issues and pull requests are very welcome — this is an early beta and there's plenty to improve.

- Found a bug? [Open an issue](https://github.com/Zandaland/sout/issues/new).
- Building something? Please run `dotnet test Sout.sln -c Release` before opening a PR.
- Keep changes focused and match the existing style.

## Credits

Built in C# / .NET 8 with [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx), [Silero VAD](https://github.com/snakers4/silero-vad), [NAudio](https://github.com/naudio/NAudio), and [llama.cpp](https://github.com/ggml-org/llama.cpp).

## License

[MIT](LICENSE) © 2026 Sout contributors
