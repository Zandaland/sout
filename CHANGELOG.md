# Changelog

All notable changes to Sout for Windows will be documented in this file.

## [Unreleased]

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
