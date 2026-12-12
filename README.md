# tinyasr-dictate

![version](https://img.shields.io/badge/version-0.1.1-4cc2ff)

Локальная диктовка на CPU: микрофон → распознавание на своём железе → текст в активное окно.
Никаких облаков, API-ключей и подписок. Русский, английский, украинский и узбекский.

Движок — [tinyasr](https://github.com/dkaraush/tinyasr) (int4-модели, SIMD, ~46 МБ в памяти),
лицензия GPL-3.0. Сверху — HTTP-сервер, трей-клиент для Windows и кроссплатформенный CLI.

```mermaid
flowchart LR
    A["Микрофон"] --> B["TinyDictate (Windows)<br/>или tinyasr-dictate (CLI)"]
    B -->|"WAV → POST /inference"| C["tinyasr-server"]
    C --> D["tinyasr engine<br/>int4 · CPU · SIMD"]
    D --> C
    C -->|"JSON {text}"| B
    B --> E["буфер обмена<br/>или вставка в окно"]
```

## Что внутри

| Компонент | Где | Что делает |
|---|---|---|
| `tinyasr-server` | `src/` | HTTP-сервер распознавания (`/inference`, `/health`, OpenAI-совместимый `/v1/audio/transcriptions`) |
| `tinyasr` | `tinyasr/` | Движок распознавания (вендорная копия, GPL-3.0, автор [dkaraush](https://github.com/dkaraush)) |
| `TinyDictate` | `client/` | Трей-клиент Windows: оверлей, кнопки записи (клавиатура, мышь, гарнитура), VAD, автозапуск |
| `tinyasr-dictate` | `cli/` | Кроссплатформенный CLI на Rust: запись, файл, VAD-режим, буфер обмена |
| модели | `tinyasr/models/*.gz` | int4-модели `en-ru-uk`, `uz`, Silero VAD, `tinypar` — распаковываются при установке |

## Готовые сборки

Каждый тег `vX.Y.Z` собирается GitHub Actions и публикуется в
[Releases](https://github.com/Ydjin1984/tinyasr-dictate/releases) с артефактами:

| Файл | Что внутри |
|---|---|
| `tinyasr-dictate-X.Y.Z-win-x64.zip` | `TinyDictate.exe` (self-contained, .NET не нужен), `tinyasr-server.exe`, `tinyasr-dictate.exe`, распакованные модели, `install.ps1` |
| `tinyasr-dictate-X.Y.Z-linux-x64.tar.gz` | `tinyasr-server`, `tinyasr-dictate`, модели, `install.sh` |

Установка из архива:

```bash
# Linux
tar -xzf tinyasr-dictate-0.1.0-linux-x64.tar.gz
cd tinyasr-dictate-0.1.0-linux-x64
./install.sh --prefix "$HOME/.local"
```

```powershell
# Windows
Expand-Archive tinyasr-dictate-0.1.0-win-x64.zip -DestinationPath .
cd tinyasr-dictate-0.1.0-win-x64
pwsh -NoProfile -File install.ps1
```

Номер версии живёт в файле [`VERSION`](VERSION) и дублируется в `Cargo.toml`, `cli/Cargo.toml`
и `client/TinyDictate.csproj`. Каждый релиз — новый номер, см. [`CHANGELOG.md`](CHANGELOG.md).

## Установка

### Windows

```powershell
git clone https://github.com/Ydjin1984/tinyasr-dictate
cd tinyasr-dictate
pwsh -NoProfile -File install.ps1
```

Скрипт проверит `cargo` и `dotnet`, соберёт сервер, CLI и трей-клиент, распакует модели в `bin\models`,
пропишет автозапуск и запустит клиент.

Нужны: [Rust](https://rustup.rs) и [.NET SDK 10](https://dot.net).

### Linux

```bash
curl -fsSL https://raw.githubusercontent.com/Ydjin1984/tinyasr-dictate/main/install.sh | bash
```

или из клона:

```bash
git clone https://github.com/Ydjin1984/tinyasr-dictate
cd tinyasr-dictate
./install.sh --prefix "$HOME/.local" --service
```

Скрипт соберёт сервер и CLI, распакует модели в `<prefix>/bin/models`, по флагу `--service`
поставит systemd-юнит `tinyasr-server.service` для пользователя.

Нужны: Rust, C-компилятор, `pkg-config`, ALSA-заголовки (`libasound2-dev` / `alsa-lib-devel`).

## Использование

### Windows-клиент

Иконка в трее. Правый клик:

| Пункт | Что делает |
|---|---|
| Режим записи | `Нажал/нажал`, `Держу/отпустил`, `Автоматически по голосу (VAD)` |
| Максимальная длина записи | 1 / 5 / 10 / 30 минут или без ограничений (по умолчанию 2 минуты) |
| Назначить кнопку… | распознать клавишу, кнопку мыши или кнопку гарнитуры |
| Калибровка микрофона… | 3 с тишины + 3 с речи → порог VAD под твою гарнитуру |
| Кнопки записи | список привязок и удаление |

Подробности: [`dictate/README.md`](dictate/README.md).

### CLI

```bash
tinyasr-dictate listen              # VAD: печатает текст по фразам, пока не нажмёшь Ctrl+C
tinyasr-dictate record              # писать до Enter
tinyasr-dictate record --seconds 5 --clipboard
tinyasr-dictate file sample.wav --lang en
tinyasr-dictate devices             # список микрофонов
tinyasr-dictate health              # проверка сервера
```

| Опция | По умолчанию | Смысл |
|---|---|---|
| `--server` | `http://127.0.0.1:8981` | адрес сервера (env `TINYASR_SERVER`) |
| `--lang` | `ru` | `ru`, `en`, `uk`, `uz` (env `TINYASR_LANG`) |
| `--silence` | `1200` | тишина в мс, закрывающая фразу |
| `--threshold` | `0` | порог VAD; `0` — измерять шум |
| `--clipboard` | выкл. | копировать результат в буфер (Windows `clip`, Linux `wl-copy`/`xclip`) |
| `--quiet` | выкл. | не печатать в stdout |

### Сервер

```bash
tinyasr-server --port 8981 --threads 8 --models <каталог с .tzf>
curl http://127.0.0.1:8981/health
```

| Метод | Путь | Тело |
|---|---|---|
| GET | `/health` | — |
| POST | `/inference` | multipart `file=<WAV>` или сырой WAV |
| POST | `/v1/audio/transcriptions` | то же, OpenAI-совместимо |

## Скорость

int4-модель на CPU: ~0.3–0.5 c распознавания на 10 c речи на 8 потоках (Ryzen-класс).
Сервер разогревается первым запросом; клиент поднимает его сам при старте.

## Лицензия

GPL-3.0-or-later, см. [`LICENSE`](LICENSE). Вендорная копия `tinyasr/` сохраняет собственную
лицензию и копирайт автора — см. [`tinyasr/LICENSE`](tinyasr/LICENSE) и
[`tinyasr/README.md`](tinyasr/README.md).
