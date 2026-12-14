<div align="center">

# 🎛️ SoundDeck

**Лёгкий открытый студийный саундборд для Windows с прямым выводом звука в микрофон (APO)**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/goraidavid58-oss/SoundDeck)
[![Size](https://img.shields.io/badge/Size-~1%20MB%20Portable-10B981?style=flat-square)](https://github.com/goraidavid58-oss/SoundDeck/releases)
[![Languages](https://img.shields.io/badge/UI-RU%20%7C%20EN%20%7C%20UA-38BDF8?style=flat-square)](https://github.com/goraidavid58-oss/SoundDeck)
[![License](https://img.shields.io/badge/License-MIT-5B7CFA?style=flat-square)](LICENSE)

[English](README.md) | **Русский**

<br/>

<img src="docs/screenshot.jpg" alt="Интерфейс SoundDeck Obsidian Audio Deck" width="900" />

</div>

---

## ✨ Чем хорош SoundDeck?

SoundDeck — бесплатный open-source аналог Soundpad весом **~1 МБ**, написанный с нуля на нативных API Windows (**C# / WPF .NET Framework 4.8 + C++17 Audio Processing Object**). Без Electron, без FFmpeg и без установки сторонних рантаймов.

### Основные возможности

- **Прямой вывод в микрофон (APO — без VB-CABLE)**
  Подмешивает звуки с панели прямо в ваш физический микрофон внутри системного процесса `audiodg.exe` (по тому же принципу, что и Soundpad). Работает в Discord (включая RAW-режим), играх, OBS и TeamSpeak.
- **Совместимость с Equalizer APO в одной цепочке**
  Если у вас уже стоит **Equalizer APO** (VST-гейт, эквалайзер, шумодав) — SoundDeck автоматически обнаружит его и обернёт внутри своего APO, чтобы Equalizer APO отрабатывал *первым*, а SoundDeck подмешивал звуки строго *после* него.
- **Автоподгон громкости в дБ с сохранением динамики**
  Задайте один целевой уровень (`40–110 дБ`, по умолчанию `87 дБ ≈ 67%`). Каждый трек автоматически выравнивается по активной громкости (тихие паузы игнорируются, динамика полностью сохраняется) — тихие звуки станут слышны, а громкие мемы не оглушат тиммейтов. Меняется на лету.
- **Все популярные форматы, метаданные и обложки**
  Поддержка **MP3, WAV, OGG, FLAC, M4A, AAC, WMA, OPUS**. Автоматическое чтение тегов (`Исполнитель - Название`, с откатом к имени файла) и встроенных обложек треков прямо на плитках.
- **Глобальные горячие клавиши, кнопки мыши и Hold-to-Play**
  Поддержка комбинаций клавиатуры и кнопок мыши (**СКМ / Mouse 4 / Mouse 5**), глобальные клавиши **Stop All**, **Mute микрофона** и **Вкл/Выкл вывода в микрофон**, игровой режим **Low-Level Hook** (не перехватывает клавиши у игр) и режим **Hold-to-Play**.
- **Студийный микрофон и неразрушающий DSP**
  - Для каждого трека: **обрезка (Начало/Конец)**, **Fade-In / Fade-Out**, **скорость / pitch (0.5x–2.0x)** и **повтор (Loop)**.
  - **Auto-Ducking** (приглушение голоса при игре трека или приглушение треков, когда вы говорите).
  - **Режим каналов для XLR-карт** (`Стерео`, `Моно`, `Только левый → в оба`, `Только правый → в оба` — удобно для Focusrite / Steinberg).
  - **Локальное прослушивание только себе** (`🎧`), которое не уходит в Discord.
- **Интерфейс «Obsidian Audio Deck» и 3 языка**
  Режимы «Плитка» и «Компактный список», Избранное, категории, цветные метки, перетаскивание файлов/папок, перемотка мышью, VU-метры, тёмное меню в трее и мгновенное переключение **Русский / English / Українська** прямо в шапке.

---

## 🚀 Скачать и запустить

1. Скачайте свежий архив `SoundDeck-*-win-x64.zip` из раздела [**Releases**](https://github.com/goraidavid58-oss/SoundDeck/releases).
2. **Распакуйте** архив в постоянную папку (например, `C:\SoundDeck\`).
3. Запустите `SoundDeck.exe`.
   > **Про Windows SmartScreen:** так как у open-source проекта нет платной цифровой подписи, Windows может показать синее предупреждение. Нажмите **«Подробнее» → «Выполнить в любом случае»** (релизные архивы собираются автоматически серверами GitHub прямо из этого открытого кода).
4. Откройте вкладку **«Аудио и APO»**, выберите микрофон и нажмите **«Установить на микрофон»** (подтвердите UAC).
5. Перетащите аудиофайлы или папки на вкладку **«Панель»** — готово!

*При желании во вкладке **«Аудио и APO»** можно переключиться на классический режим **VB-CABLE / Voicemeeter**.*

---

## 🛠️ Сборка из исходников

### Требования
- Windows 10 / 11 (x64)
- `.NET Framework 4.8` MSBuild (уже встроен в Windows: `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe`)
- **LLVM-MinGW** (`winget install MartinStorsjo.LLVM-MinGW.UCRT`) или **MinGW-w64 `g++`** для сборки нативной `SoundDeckApo.dll`

### Команды сборки (PowerShell)

```powershell
# 1. Сборка нативного C++17 APO (SoundDeckApo.dll)
powershell -ExecutionPolicy Bypass -File "src\SoundDeck.Apo\build_apo.ps1"

# 2. Сборка C# / WPF решения (Release x64)
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe" SoundDeck.sln /t:Build /p:Configuration=Release /nologo /v:m

# 3. Запуск автотестов (31 тест)
.\tests\SoundDeck.Tests\bin\Release\SoundDeck.Tests.exe
```

Готовые портативные файлы (5 штук, ~1 МБ) появятся в `src\SoundDeck.UI\bin\Release\`:
`SoundDeck.exe`, `SoundDeck.Core.dll`, `SoundDeck.Audio.dll`, `SoundDeck.Hotkeys.dll`, `SoundDeckApo.dll`.

---

## 👤 Контакты и лицензия

- **Telegram разработчика:** [@drunwww](https://t.me/drunwww)
- **Лицензия:** [MIT License](LICENSE)
