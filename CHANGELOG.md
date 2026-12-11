# Changelog

All notable changes to Sout for Windows will be documented in this file.

## [0.1.0-beta] - 2026-12-11

First public open-source beta release of **Sout for Windows**.

### Highlights
- **Local-first speech recognition**: Curated model catalog (Parakeet TDT 0.6B v3/v2, SenseVoice, Moonshine, Whisper family) via `sherpa-onnx` with CUDA / DirectML GPU acceleration, adaptive CPU threading, and Silero VAD v5 silence trimming.
- **Dictation & Smart Insertion**: Global `WH_KEYBOARD_LL` hotkeys (Hold-to-Talk, Double-Tap Hands-Free, Edit Mode, Paste Last Transcript), terminal-aware paste strategies, elevation detection, voice commands, hallucination filtering, and optional filler removal.
- **AI Polish & Vocabulary** *(formerly Magic Format)*: Optional transcript cleanup with Local Gemma or OpenAI-compatible APIs (DPAPI-encrypted keys), per-app prompts, custom vocabulary, offline pronunciation dictionary, voice snippets, and edit-learning.
- **Meetings**: Dual-track mic + WASAPI Loopback capture, live streaming transcription, speaker diarization & renaming, external WAV/MP3/M4A/MP4 import, summary templates, and Markdown export.
- **Windows 11 UX & Tooling**: Single-instance activation, live OS Dark/Light theme sync, frame-rate independent draggable Floating Pill with edge snapping and fullscreen game awareness, virtualized transcript history, dynamic system tray badges, `sout-cli` auto-launch + `dictate`/`meeting` RPCs, SHA-256 verified updates, and redacted Diagnostics ZIP export.
