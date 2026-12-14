<div align="center">

# 🎛️ SoundDeck

**Lightweight, open-source Studio Soundboard for Windows with Direct Microphone APO Injection**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/goraidavid58-oss/SoundDeck)
[![Size](https://img.shields.io/badge/Size-~1%20MB%20Portable-10B981?style=flat-square)](https://github.com/goraidavid58-oss/SoundDeck/releases)
[![Languages](https://img.shields.io/badge/UI-EN%20%7C%20RU%20%7C%20UA-38BDF8?style=flat-square)](https://github.com/goraidavid58-oss/SoundDeck)
[![License](https://img.shields.io/badge/License-MIT-5B7CFA?style=flat-square)](LICENSE)

**English** | [Русский](README.ru.md)

<br/>

<img src="docs/screenshot.jpg" alt="SoundDeck Obsidian Audio Deck UI" width="900" />

</div>

---

## ✨ Why SoundDeck?

SoundDeck is a free, zero-bloat (~1 MB!) Soundpad alternative built from scratch on native Windows APIs (**C# / WPF .NET Framework 4.8 + C++17 Audio Processing Object**). No Electron, no FFmpeg, no external runtimes required.

### Key Features

- **Direct Microphone Injection (APO — no VB-CABLE needed)**
  Injects soundboard audio directly into your real microphone inside `audiodg.exe` (just like Soundpad). Works seamlessly in Discord (including RAW mode), games, OBS, and TeamSpeak.
- **Native Equalizer APO Stacking (In-Process Child APO Wrapper)**
  Already using **Equalizer APO** (VST gates, EQ, compressors)? SoundDeck automatically detects it and wraps it in-process so Equalizer APO processes your voice *first* and SoundDeck mixes strictly *after* it — without breaking your EQ chain.
- **Dynamic Target dB Loudness Matching**
  Set a single target loudness in dB (`40–110 dB`, default `87 dB ≈ 67%`). Every sound is automatically matched using EBU-style gated integrated RMS while preserving full track dynamics — quiet clips get boosted, loud memes won't blow out anyone's ears, and adjustments apply live.
- **Rich Format, Metadata & Cover Art Support**
  Plays **MP3, WAV, OGG, FLAC, M4A, AAC, WMA, OPUS** via Windows Media Foundation & native decoders. Reads track titles from tags (`Artist - Title`, falling back to filename) and displays embedded album artwork on Sound Pads.
- **Pro Global Hotkeys & Hold-to-Play**
  Assign keyboard combinations or mouse buttons (**Middle / M4 / M5**), global **Stop All**, **Mute Mic**, and **Toggle Mic Output** hotkeys, plus optional **Low-Level Gaming Hook** mode (never swallows keys in games) and per-track **Hold-to-Play**.
- **Studio Microphone Tools & Non-Destructive DSP**
  - Per-track **Trim (Start/End)**, **Fade-In / Fade-Out**, **Speed / Pitch (0.5x–2.0x)**, and **Loop**.
  - **Auto-Ducking** (duck your voice while sounds play, or duck soundboard tracks while you speak).
  - **XLR Channel Routing** (`Stereo`, `Mono Sum`, `Left → Both`, `Right → Both` for Focusrite / Steinberg interfaces).
  - **Local Headphones-Only Preview** (`🎧`) that never leaks into Discord.
- **Obsidian Audio Deck UI & Instant Localization**
  Tile Pads & Compact List views, Favorites & Categories, color tags, drag-and-drop import & reordering, click-and-drag seek bar, VU meters, dark system tray menu, and instant live **English / Русский / Українська** language switching.

---

## 🚀 Download & Quick Start

1. Download the latest `SoundDeck-*-win-x64.zip` from [**Releases**](https://github.com/goraidavid58-oss/SoundDeck/releases).
2. **Extract** the archive to a permanent folder (e.g. `C:\SoundDeck\`).
3. Launch `SoundDeck.exe`.
   > **Note on Windows SmartScreen:** Since this open-source project is not signed with a paid EV certificate, Windows may show *"Windows protected your PC"*. Click **More info → Run anyway** (all release ZIPs are compiled transparently by GitHub Actions from this repository).
4. Open the **Audio & APO** tab, select your microphone, and click **Install on microphone** (approve UAC).
5. Drag and drop audio files or folders into the **Soundboard** tab and enjoy!

*Prefer virtual cables instead? Switch to **Virtual Audio Cable (VB-CABLE)** mode in the **Audio & APO** tab anytime.*

---

## 🛠️ Building from Source

### Prerequisites
- Windows 10 / 11 (x64)
- `.NET Framework 4.8` MSBuild (included with Windows at `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe` or Visual Studio Build Tools)
- **LLVM-MinGW** (`winget install MartinStorsjo.LLVM-MinGW.UCRT`) or **MinGW-w64 `g++`** (for compiling the native `SoundDeckApo.dll`)

### Build Commands (PowerShell)

```powershell
# 1. Build native C++17 Audio Processing Object (SoundDeckApo.dll)
powershell -ExecutionPolicy Bypass -File "src\SoundDeck.Apo\build_apo.ps1"

# 2. Build C# / WPF solution (Release x64)
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe" SoundDeck.sln /t:Build /p:Configuration=Release /nologo /v:m

# 3. Run automated test suite (31 tests)
.\tests\SoundDeck.Tests\bin\Release\SoundDeck.Tests.exe
```

Output portable binaries are placed in `src\SoundDeck.UI\bin\Release\`:
`SoundDeck.exe`, `SoundDeck.Core.dll`, `SoundDeck.Audio.dll`, `SoundDeck.Hotkeys.dll`, `SoundDeckApo.dll`.

---

## 📁 Architecture

```text
SoundDeck/
├── src/
│   ├── SoundDeck.Apo/       # Native C++17 COM Audio Processing Object + Child APO wrapper
│   ├── SoundDeck.Core/      # Models, JSON settings/library, metadata & cover art reader
│   ├── SoundDeck.Audio/     # WASAPI render/capture buses, shared-memory APO IPC, decoders, dB loudness engine
│   ├── SoundDeck.Hotkeys/   # Win32 RegisterHotKey + WH_KEYBOARD_LL / WH_MOUSE_LL hooks
│   └── SoundDeck.UI/        # WPF Obsidian Audio Deck UI, ViewModels, RU/EN/UK localization
└── tests/
    └── SoundDeck.Tests/     # Automated test suite (decoders, APO COM, DSP, loudness, hotkeys, library)
```

---

## 👤 Contact & License

- **Developer Telegram:** [@drunwww](https://t.me/drunwww)
- **License:** [MIT License](LICENSE)
