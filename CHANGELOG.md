# Changelog

All notable changes to Sout for Windows will be documented in this file.

## [Unreleased]

## [0.1.5-beta] - 2026-12-12

### Fixed
- **Auto-update installs the right build again.** Releases ship an installer per architecture, and GitHub lists `Sout-Setup-<version>-arm64.exe` before the plain x64 one. The updater used to grab the first `.exe` it saw, so x64 PCs downloaded the ARM64 installer and Windows refused it with "This program does not support the version of Windows your computer is running." The updater now matches the installer to the architecture it is actually running on and never falls back to another one.
- Update download progress reaches 100% and the installer starts with a clear "Setup is starting, Sout restarts when it finishes" message instead of a silent several-minute pause.

### Added
- **Update button in the sidebar**: when a newer version exists, a pill appears above the status row showing "Get Sout <version>", with live download percentage while it runs. No more digging into Settings to install. The Settings banner and the sidebar share one install path, so they cannot start two installers at once.
- Sidebar updates still let you fall back to the release page if a release was published without an installer for your architecture.

## [0.1.4-beta] - 2026-12-12

### Improved
- **Sout has a warmer face**: the whole app now wears the Songbird palette — warm paper backgrounds, a yellow accent, rounder buttons and cards, larger type, a friendlier floating pill, and a new app icon. Light and dark themes both got the same treatment, so Mica, Mica Alt, and the accent picker stay in sync.
- **Plainer language where it matters**: the dashboard, onboarding, and speech setup now say what to do next ("Windows default", "Ready to dictate", "Keep ready", "Free up memory") instead of surfacing engine terms, and the dashboard reshapes itself for short windows so the bird and guide never crowd the transcript list.

### Added
- **Meeting highlights**: star any transcript turn to save it, then switch on **Highlights only** to review just those moments or copy them all with timestamps.
- **Subtitle export**: meetings can now export a SubRip `.srt` file with timed cues for each speaker.
- **Estimated talk time**: each meeting shows how long you and the other side spoke, with a share bar for calls.

### Changed
- The default accent is now Songbird yellow. Profiles created before this release that never picked a colour are migrated automatically; an accent you chose yourself is left alone.
- Long meeting turns now split after a 25-second pause, so highlight anchors and timestamps stay useful in hour-long calls.

## [0.1.3-beta] - 2026-12-12

### Improved
- **The pill's waveform now actually follows your voice.** Microphone level is mapped on a decibel curve instead of a flat linear multiply, so normal speaking volume drives most of the bar height instead of leaving it in a barely visible 2px band. Louder syllables hit fast and decay smoothly, each bar carries its own phase and speed for a travelling-wave look, and silence shows a subtle idle breath instead of a frozen row of dots.

## [0.1.2-beta] - 2026-12-12

### Added
- **Privacy mode**: per-app incognito + automatic redaction. Dictation into excluded apps (password managers are pre-seeded, and Chrome Incognito / Edge InPrivate / Firefox Private Browsing windows are detected by title) is inserted as usual but never written to history or stats — the floating pill shows **Incognito** while listening.
- Card numbers, e-mail addresses, and phone numbers are replaced with reversible placeholders before text leaves for a cloud AI Polish provider, then restored verbatim before insertion. Saved history keeps readable masks such as `[card ending 1234]` and `[email hidden]`. Card numbers are Luhn-validated so order ids and timestamps are not masked, and local Gemma is never redacted because nothing leaves the PC.
- New **Privacy** tab in Settings to manage the incognito app list, private-window detection, and which values are redacted (cloud, history, cards, emails, phones).

## [0.1.1-beta] - 2026-12-12

### Fixed
- **Settings that finally do what they say**: local Gemma keep-alive is respected and adjustable, edit-learning can be turned off, the Tip update channel actually offers prereleases, meeting transcript/summary models are honored, and meeting audio retention is enforced on startup and after each meeting.
- **Long meetings are no longer silently clipped**: summaries now distill the transcript in chunks instead of stopping at 48,000 characters.
- **10-minute dictation cap**: recording now warns that the earliest audio was dropped instead of wrapping silently.
- **Floating pill and meeting options** (click-through when idle, hide in fullscreen apps, show meeting time, meeting retention) are now visible in Settings.
- Removed the non-functional echo-cancellation setting and the unused call auto-start setting rather than leaving dead toggles in the data model.
- Fixed the white flash on every launch: windows are built and painted while cloaked by the desktop compositor, so the unpainted white client area is never shown. Mica also only takes over once the first frame exists.
- Faster startup: the speech model is no longer loaded during launch (dictation still loads it on demand), model/retention disk scans run off the UI thread, and audio-device enumeration waits until after the first frame.

## [0.1.0-beta] - 2026-12-11

First public open-source beta release of **Sout for Windows**.

### Highlights
- **Local-first speech recognition**: Curated model catalog (Parakeet TDT 0.6B v3/v2, SenseVoice, Moonshine, Whisper family) via `sherpa-onnx` with CUDA / DirectML GPU acceleration, adaptive CPU threading, and Silero VAD v5 silence trimming.
- **Dictation & Smart Insertion**: Global `WH_KEYBOARD_LL` hotkeys (Hold-to-Talk, Double-Tap Hands-Free, Edit Mode, Paste Last Transcript), terminal-aware paste strategies, elevation detection, voice commands, hallucination filtering, and optional filler removal.
- **AI Polish & Vocabulary**: Optional transcript cleanup with Local Gemma or OpenAI-compatible APIs (DPAPI-encrypted keys), per-app prompts, custom vocabulary, offline pronunciation dictionary, voice snippets, and edit-learning.
- **Meetings**: Dual-track mic + WASAPI Loopback capture, live streaming transcription, speaker diarization & renaming, external WAV/MP3/M4A/MP4 import, summary templates, and Markdown export.
- **Windows 11 UX & Tooling**: Single-instance activation, live OS Dark/Light theme sync, frame-rate independent draggable Floating Pill with edge snapping and fullscreen game awareness, virtualized transcript history, dynamic system tray badges, `sout-cli` auto-launch + `dictate`/`meeting` RPCs, SHA-256 verified updates, and redacted Diagnostics ZIP export.
