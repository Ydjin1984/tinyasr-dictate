# Changelog

## v0.1.0 — 2026-12-12

Первый публичный релиз.

- HTTP-сервер распознавания `tinyasr-server` (Rust, int4, CPU, SIMD), OpenAI-совместимый `/v1/audio/transcriptions`.
- Движок `tinyasr` (вендорная копия, GPL-3.0) с моделями `en-ru-uk`, `uz`, Silero VAD и `tinypar`.
- Трей-клиент Windows `TinyDictate`: оверлей, вставка текста, автозапуск, сервер под супервизией.
- Кнопки записи: клавиатура, кнопки мыши (`Middle`, `XButton1/2`), кнопки HID-гарнитуры (проверено на Jabra EVOLVE 20 MS).
- Три режима записи: переключатель, удержание (push-to-talk), автоматический по голосу (VAD).
- Калибровка микрофона: 3 с тишины + 3 с речи → шумовой пол и порог VAD.
- Кроссплатформенный CLI `tinyasr-dictate` на Rust: `listen`, `record`, `file`, `devices`, `health`, буфер обмена.
- Установка одной командой: `install.sh` (Linux/macOS) и `install.ps1` (Windows).
- Установщики: Windows x64 zip, Linux x64 tar.gz (собираются GitHub Actions).
