## 🎛️ SoundDeck v1.0.0 — Obsidian Audio Deck

First public open-source release of **SoundDeck** — a lightweight (~1 MB portable) studio soundboard for Windows 10/11 (x64) with direct microphone APO injection and native Equalizer APO chaining.

---

### ✨ Highlights (EN)

- **Direct Microphone Injection (APO)** — injects sounds directly into your real microphone inside `audiodg.exe` without VB-CABLE (works in Discord RAW, games, OBS, TeamSpeak). Classic **VB-CABLE** mode is also built in.
- **Equalizer APO Stacking** — automatically detects Equalizer APO and wraps it in-process so your EQ/VST chain runs first and SoundDeck mixes strictly after it.
- **Dynamic Target dB Loudness Matching** — keep every track at a consistent loudness (`40–110 dB`, default `87 dB ≈ 67%`) while preserving full track dynamics, updated live.
- **Obsidian Audio Deck UI & 3 Languages** — custom `WindowChrome`, vector icons, custom toggle switches & checkboxes, Tile Pads with embedded cover art + Compact List view, VU meters, dark tray menu, and instant live **EN / RU / UA** switching.
- **Pro Global Hotkeys & Studio DSP** — keyboard + mouse buttons (`MMB / M4 / M5`), Low-Level Gaming Hook mode, **Hold-to-Play**, **Auto-Ducking**, XLR channel routing, per-track **Trim / Fade / Speed / Loop**, and **Headphones-Only Preview**.

### 🚀 Quick Start
1. Download **`SoundDeck-v1.0.0-win-x64.zip`** below and **extract** the `SoundDeck` folder anywhere (e.g. `C:\SoundDeck\`).
2. Run **`SoundDeck.exe`** *(if Windows SmartScreen appears for an unsigned open-source build, click **More info → Run anyway** — this archive is compiled directly by GitHub Actions from public source)*.
3. Open **Audio & APO** → select your microphone → click **Install on microphone** (approve UAC).
4. Drag & drop audio files or folders (**MP3, WAV, OGG, FLAC, M4A, AAC, WMA, OPUS**) into **Soundboard**.

---

### ✨ Что нового (RU)

- **Прямой вывод в микрофон (APO без VB-CABLE)** — подмешивает звуки прямо в ваш микрофон (работает в Discord RAW, играх и OBS), автоматически встаёт в цепочку после **Equalizer APO**.
- **Единый уровень громкости в дБ** (`40–110 дБ`, по умолчанию `87 дБ`) с полным сохранением динамики треков и регулировкой на лету.
- **Интерфейс Obsidian Audio Deck и 3 языка** — кастомная тёмная тема, обложки на плитках, компактный список, VU-метры, тёмное меню трея и мгновенное переключение **RU / EN / UA**.
- **Горячие клавиши и DSP** — кнопки мыши (`СКМ / M4 / M5`), игровой режим Low-Level Hook, **Hold-to-Play**, **Auto-Ducking**, режимы XLR-каналов, обрезка/Fade/скорость и локальное прослушивание в наушниках.

### 🚀 Быстрый старт
1. Скачайте **`SoundDeck-v1.0.0-win-x64.zip`** ниже и **распакуйте** папку `SoundDeck` (например, в `C:\SoundDeck\`).
2. Запустите **`SoundDeck.exe`** *(при окне Windows SmartScreen нажмите **«Подробнее» → «Выполнить в любом случае»** — архив собран серверами GitHub прямо из открытого кода)*.
3. Вкладка **«Аудио и APO»** → выберите микрофон → **«Установить на микрофон»**.

---

> 🔐 Verify integrity with `SoundDeck-v1.0.0-win-x64.zip.sha256`  
> 💬 Developer Telegram: [@drunwww](https://t.me/drunwww)
