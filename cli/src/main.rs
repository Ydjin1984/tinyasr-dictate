use std::io::{BufRead, Read, Write};
use std::net::TcpStream;
use std::process::Stdio;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use anyhow::{anyhow, Context, Result};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::SampleFormat;
use serde_json::Value;

const PREROLL_MS: u64 = 500;
const MIN_SPEECH_MS: u64 = 250;

struct Options {
    server: String,
    lang: String,
    clipboard: bool,
    quiet: bool,
    threshold: f64,
    silence_ms: u64,
    max_seconds: u64,
    seconds: Option<f32>,
    device: Option<String>,
}

impl Default for Options {
    fn default() -> Self {
        Self {
            server: std::env::var("TINYASR_SERVER").unwrap_or_else(|_| "http://127.0.0.1:8981".into()),
            lang: std::env::var("TINYASR_LANG").unwrap_or_else(|_| "ru".into()),
            clipboard: false,
            quiet: false,
            threshold: 0.0, // 0 => measured automatically
            silence_ms: 1200,
            max_seconds: 120,
            seconds: None,
            device: None,
        }
    }
}

fn main() {
    if let Err(error) = run() {
        eprintln!("ошибка: {error:#}");
        std::process::exit(1);
    }
}

fn run() -> Result<()> {
    let (options, command, arguments) = parse_args()?;
    match command.as_str() {
        "record" => cmd_record(&options),
        "file" => cmd_file(&options, &arguments),
        "listen" => cmd_listen(&options),
        "devices" => cmd_devices(),
        "health" => cmd_health(&options),
        "help" | "--help" | "-h" => {
            help();
            Ok(())
        }
        other => Err(anyhow!("неизвестная команда '{other}'. Попробуйте: tinyasr-dictate help")),
    }
}

fn parse_args() -> Result<(Options, String, Vec<String>)> {
    let mut options = Options::default();
    let mut command = String::new();
    let mut rest = Vec::new();
    let mut args = std::env::args().skip(1);

    while let Some(argument) = args.next() {
        match argument.as_str() {
            "--server" => options.server = args.next().context("--server требует значение")?,
            "--lang" => options.lang = args.next().context("--lang требует значение")?,
            "--threshold" => {
                let value = args.next().context("--threshold требует значение")?;
                options.threshold = value.parse().context("--threshold: нужно число 0..1")?;
            }
            "--silence" => {
                let value = args.next().context("--silence требует значение")?;
                options.silence_ms = value.parse().context("--silence: нужно число мс")?;
            }
            "--seconds" => {
                let value = args.next().context("--seconds требует значение")?;
                options.seconds = Some(value.parse().context("--seconds: нужно число секунд")?);
            }
            "--max-seconds" => {
                let value = args.next().context("--max-seconds требует значение")?;
                options.max_seconds = value.parse().context("--max-seconds: нужно число секунд (0 = без ограничений)")?;
            }
            "--device" => options.device = Some(args.next().context("--device требует значение")?),
            "--clipboard" => options.clipboard = true,
            "--quiet" => options.quiet = true,
            "-h" | "--help" => {
                command = "help".into();
            }
            other if other.starts_with('-') => return Err(anyhow!("неизвестный флаг {other}")),
            other => {
                if command.is_empty() {
                    command = other.to_string();
                } else {
                    rest.push(other.to_string());
                }
            }
        }
    }

    if command.is_empty() {
        command = "help".into();
    }

    Ok((options, command, rest))
}

fn help() {
    println!(
        r#"tinyasr-dictate — локальная диктовка через tinyasr

Usage:
  tinyasr-dictate [опции] <команда> [аргументы]

Команды:
  listen                 слушать микрофон и печатать распознанное по фразам (VAD)
  record [--seconds N]   записать до Enter (или N секунд) и распознать
  file <путь.wav>        распознать готовый WAV
  devices                список устройств ввода
  health                 проверить сервер
  help                   эта справка

Опции:
  --server <url>         адрес сервера (по умолчанию http://127.0.0.1:8981, env TINYASR_SERVER)
  --lang <код>           язык: ru, en, uk, uz (по умолчанию ru, env TINYASR_LANG)
  --device <подстрока>   выбрать микрофон по части имени
  --threshold <0..1>     жёсткий порог VAD; 0 — измерять шум и подстраиваться
  --silence <мс>         сколько тишины закрывает фразу (по умолчанию 1200)
  --max-seconds <сек>    максимальная длина одной фразы; 0 — без ограничений (по умолчанию 120)
  --clipboard            скопировать результат в буфер обмена
  --quiet                не печатать текст в stdout (полезно с --clipboard)

Примеры:
  tinyasr-dictate listen
  tinyasr-dictate record --seconds 5 --clipboard
  tinyasr-dictate file sample.wav --lang en
"#
    );
}

// -------------------------------------------------------------------------------- commands

fn cmd_health(options: &Options) -> Result<()> {
    let body = http_get(&options.server, "/health")?;
    println!("{body}");
    Ok(())
}

fn cmd_devices() -> Result<()> {
    let host = cpal::default_host();
    for (index, device) in host.input_devices()?.enumerate() {
        let name = device.name().unwrap_or_else(|_| "<без имени>".into());
        let default_mark = host
            .default_input_device()
            .and_then(|d| d.name().ok())
            .map(|n| n == name)
            .unwrap_or(false);
        println!("{index}: {name}{}", if default_mark { "  (по умолчанию)" } else { "" });
    }
    Ok(())
}

fn cmd_file(options: &Options, arguments: &[String]) -> Result<()> {
    let path = arguments.first().context("укажите путь к WAV: tinyasr-dictate file audio.wav")?;
    let bytes = std::fs::read(path).with_context(|| format!("не удалось прочитать {path}"))?;
    let text = http_post_wav(&options.server, &options.lang, &bytes)?;
    emit(&text, options);
    Ok(())
}

fn cmd_record(options: &Options) -> Result<()> {
    let capture = start_capture(&options.device)?;
    let rate = capture.rate;
    let channels = capture.channels;

    match options.seconds {
        Some(seconds) => {
            eprintln!("запись {seconds} с…");
            std::thread::sleep(Duration::from_secs_f32(seconds));
        }
        None => {
            eprintln!("говорите. Enter — остановить.");
            let mut line = String::new();
            std::io::stdin().lock().read_line(&mut line)?;
        }
    }

    let pcm = capture.data.lock().unwrap().clone();
    drop(capture);

    if pcm.is_empty() {
        return Err(anyhow!("ничего не записано"));
    }

    let wav = wav_bytes(&pcm, rate, channels);
    let text = http_post_wav(&options.server, &options.lang, &wav)?;
    emit(&text, options);
    Ok(())
}

fn cmd_listen(options: &Options) -> Result<()> {
    let capture = start_capture(&options.device)?;
    let rate = capture.rate;
    let channels = capture.channels as usize;
    eprintln!("слушаю микрофон… Ctrl+C — выход");

    let mut noise = 0.0015f64;
    let calibrated_until = Instant::now() + Duration::from_millis(1500);
    let mut speech_since: Option<Instant> = None;
    let mut last_voice = Instant::now();
    let mut take_start: Option<usize> = None;
    let mut take_started = Instant::now();

    loop {
        std::thread::sleep(Duration::from_millis(50));
        let level = current_level(&capture.data, rate, channels);
        let now = Instant::now();

        if now < calibrated_until {
            noise = noise * 0.85 + level * 0.15;
            continue;
        }

        let threshold = if options.threshold > 0.0 {
            options.threshold
        } else {
            (noise * 3.0).max(0.0035)
        };
        let voice = level > threshold;

        if take_start.is_none() {
            if voice {
                if speech_since.is_none() {
                    speech_since = Some(now);
                }
                if speech_since
                    .map(|t| (now - t).as_millis() as u64 >= MIN_SPEECH_MS)
                    .unwrap_or(false)
                {
                    let total = capture.data.lock().unwrap().len();
                    let preroll = (rate as usize * channels * PREROLL_MS as usize / 1000).min(total);
                    take_start = Some(total - preroll);
                    take_started = now;
                    last_voice = now;
                    eprintln!("[запись]");
                }
            } else {
                speech_since = None;
                noise = (noise * 0.98 + level * 0.02).min(0.05);
            }
            continue;
        }

        if voice {
            last_voice = now;
        }

        let silence = (now - last_voice).as_millis() as u64;
        let length = (now - take_started).as_millis() as u64;
        // 0 means "no user limit"; keep a hard ceiling so one endless take cannot eat all memory
        let take_limit_ms = if options.max_seconds > 0 {
            options.max_seconds * 1000
        } else {
            30 * 60 * 1000
        };
        let finished = silence >= options.silence_ms || length >= take_limit_ms;
        if !finished {
            continue;
        }

        let start = take_start.unwrap_or(0);
        let (pcm, take_rate, take_channels) = extract_take(&capture, start, silence >= options.silence_ms);
        take_start = None;
        speech_since = None;

        if pcm.len() < (take_rate as usize * take_channels as usize) / 4 {
            eprintln!("[слишком коротко, пропущено]");
            continue;
        }

        let wav = wav_bytes(&pcm, take_rate, take_channels);
        match http_post_wav(&options.server, &options.lang, &wav) {
            Ok(text) if !text.trim().is_empty() => emit(&text, options),
            Ok(_) => eprintln!("[пусто]"),
            Err(error) => eprintln!("[ошибка] {error:#}"),
        }
    }
}

// -------------------------------------------------------------------------------- audio

struct Capture {
    data: Arc<Mutex<Vec<i16>>>,
    rate: u32,
    channels: u16,
    stream: cpal::Stream,
}

impl Capture {
    #[allow(dead_code)]
    fn keep_stream_alive(&self) -> &cpal::Stream {
        &self.stream
    }
}

fn start_capture(device_name: &Option<String>) -> Result<Capture> {
    let host = cpal::default_host();
    let device = match device_name {
        Some(wanted) => {
            let wanted = wanted.to_lowercase();
            host.input_devices()?
                .find(|d| {
                    d.name()
                        .map(|n| n.to_lowercase().contains(&wanted))
                        .unwrap_or(false)
                })
                .ok_or_else(|| anyhow!("микрофон '{wanted}' не найден (см. tinyasr-dictate devices)"))?
        }
        None => host
            .default_input_device()
            .ok_or_else(|| anyhow!("микрофон не найден"))?,
    };

    let supported = device
        .default_input_config()
        .context("не удалось получить конфигурацию микрофона")?;
    let config = supported.config();
    let rate = config.sample_rate.0;
    let channels = config.channels;

    let data = Arc::new(Mutex::new(Vec::<i16>::new()));
    let sink = data.clone();

    let stream = match supported.sample_format() {
        SampleFormat::F32 => device.build_input_stream(
            &config,
            move |buffer: &[f32], _| {
                let mut sink = sink.lock().unwrap();
                sink.extend(buffer.iter().map(|v| (v.clamp(-1.0, 1.0) * 32767.0) as i16));
            },
            |error| eprintln!("audio: {error}"),
            None,
        )?,
        SampleFormat::I16 => device.build_input_stream(
            &config,
            move |buffer: &[i16], _| {
                sink.lock().unwrap().extend_from_slice(buffer);
            },
            |error| eprintln!("audio: {error}"),
            None,
        )?,
        SampleFormat::U16 => device.build_input_stream(
            &config,
            move |buffer: &[u16], _| {
                let mut sink = sink.lock().unwrap();
                sink.extend(buffer.iter().map(|v| (*v as i32 - 32768) as i16));
            },
            |error| eprintln!("audio: {error}"),
            None,
        )?,
        other => return Err(anyhow!("формат сэмплов {other} не поддержан")),
    };

    stream.play()?;
    Ok(Capture {
        data,
        rate,
        channels,
        stream,
    })
}

fn current_level(data: &Arc<Mutex<Vec<i16>>>, rate: u32, channels: usize) -> f64 {
    let data = data.lock().unwrap();
    let frame = (rate as usize / 50).max(1) * channels;
    let from = data.len().saturating_sub(frame);
    let slice = &data[from..];
    if slice.is_empty() {
        return 0.0;
    }

    let mut sum = 0.0f64;
    let mut count = 0usize;
    for chunk in slice.chunks(channels) {
        let sample = chunk[0] as f64 / 32768.0;
        sum += sample * sample;
        count += 1;
    }

    if count == 0 {
        0.0
    } else {
        (sum / count as f64).sqrt()
    }
}

fn extract_take(capture: &Capture, start: usize, trim_silence: bool) -> (Vec<i16>, u32, u16) {
    let mut data = capture.data.lock().unwrap();
    let channels = capture.channels as usize;
    let bytes_per_quarter = (capture.rate as usize * channels) / 4;

    let end = if trim_silence {
        data.len().saturating_sub(bytes_per_quarter)
    } else {
        data.len()
    };
    let start = start.min(data.len());
    let end = end.max(start);

    let pcm = data[start..end].to_vec();

    // Keep the last second around: it is the pre-roll of the next take.
    let keep = capture.rate as usize * channels;
    let keep = keep.min(data.len());
    let cut = data.len() - keep;
    let tail = data.split_off(cut);
    *data = tail;

    (pcm, capture.rate, capture.channels)
}

fn wav_bytes(pcm: &[i16], rate: u32, channels: u16) -> Vec<u8> {
    let data_len = pcm.len() * 2;
    let mut out = Vec::with_capacity(44 + data_len);
    out.extend_from_slice(b"RIFF");
    out.extend_from_slice(&((36 + data_len) as u32).to_le_bytes());
    out.extend_from_slice(b"WAVEfmt ");
    out.extend_from_slice(&16u32.to_le_bytes());
    out.extend_from_slice(&1u16.to_le_bytes());
    out.extend_from_slice(&channels.to_le_bytes());
    out.extend_from_slice(&rate.to_le_bytes());
    out.extend_from_slice(&(rate * channels as u32 * 2).to_le_bytes());
    out.extend_from_slice(&(channels * 2).to_le_bytes());
    out.extend_from_slice(&16u16.to_le_bytes());
    out.extend_from_slice(b"data");
    out.extend_from_slice(&(data_len as u32).to_le_bytes());
    for sample in pcm {
        out.extend_from_slice(&sample.to_le_bytes());
    }
    out
}

// -------------------------------------------------------------------------------- http

fn split_server(server: &str) -> Result<(String, u16)> {
    let rest = server
        .strip_prefix("http://")
        .ok_or_else(|| anyhow!("поддерживается только http:// (получено '{server}')"))?;
    let rest = rest.trim_end_matches('/');
    match rest.rsplit_once(':') {
        Some((host, port)) => {
            let port: u16 = port.parse().with_context(|| format!("плохой порт в '{server}'"))?;
            Ok((host.to_string(), port))
        }
        None => Ok((rest.to_string(), 80)),
    }
}

fn http_post_wav(server: &str, lang: &str, wav: &[u8]) -> Result<String> {
    let (host, port) = split_server(server)?;
    let boundary = "----tinyasrdictate";

    let mut body = Vec::new();
    body.extend_from_slice(
        format!(
            "--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"audio.wav\"\r\nContent-Type: audio/wav\r\n\r\n"
        )
        .as_bytes(),
    );
    body.extend_from_slice(wav);
    body.extend_from_slice(format!("\r\n--{boundary}--\r\n").as_bytes());

    let mut stream = TcpStream::connect((host.as_str(), port))
        .with_context(|| format!("не удалось подключиться к {host}:{port} — сервер запущен?"))?;
    stream.set_read_timeout(Some(Duration::from_secs(240)))?;

    let head = format!(
        "POST /inference?language={lang} HTTP/1.1\r\nHost: {host}:{port}\r\nContent-Type: multipart/form-data; boundary={boundary}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    stream.write_all(head.as_bytes())?;
    stream.write_all(&body)?;
    stream.flush()?;

    let mut response = Vec::new();
    stream.read_to_end(&mut response)?;
    parse_response(&response)
}

fn http_get(server: &str, path: &str) -> Result<String> {
    let (host, port) = split_server(server)?;
    let mut stream = TcpStream::connect((host.as_str(), port))
        .with_context(|| format!("не удалось подключиться к {host}:{port}"))?;
    stream.set_read_timeout(Some(Duration::from_secs(30)))?;

    let head = format!(
        "GET {path} HTTP/1.1\r\nHost: {host}:{port}\r\nConnection: close\r\n\r\n"
    );
    stream.write_all(head.as_bytes())?;
    stream.flush()?;

    let mut response = Vec::new();
    stream.read_to_end(&mut response)?;
    parse_response(&response)
}

fn parse_response(response: &[u8]) -> Result<String> {
    let split = response
        .windows(4)
        .position(|window| window == b"\r\n\r\n")
        .ok_or_else(|| anyhow!("ответ без заголовков"))?;

    let head = String::from_utf8_lossy(&response[..split]);
    let status_line = head.lines().next().unwrap_or("");
    let status: u16 = status_line
        .split_whitespace()
        .nth(1)
        .and_then(|s| s.parse().ok())
        .ok_or_else(|| anyhow!("плохой статус: {status_line}"))?;

    let body = String::from_utf8_lossy(&response[split + 4..]).to_string();
    if !(200..300).contains(&status) {
        return Err(anyhow!("сервер ответил {status}: {}", body.trim()));
    }

    let value: Value = serde_json::from_str(&body).with_context(|| format!("плохой JSON: {body}"))?;
    let text = value
        .get("text")
        .and_then(|v| v.as_str())
        .ok_or_else(|| anyhow!("в ответе нет поля text"))?;
    Ok(text.to_string())
}

// -------------------------------------------------------------------------------- output

fn emit(text: &str, options: &Options) {
    let text = text.trim();
    if text.is_empty() {
        return;
    }

    if options.clipboard {
        if let Err(error) = set_clipboard(text) {
            eprintln!("[буфер обмена] {error:#}");
        }
    }

    if !options.quiet || !options.clipboard {
        println!("{text}");
    }
}

fn set_clipboard(text: &str) -> Result<()> {
    #[cfg(target_os = "windows")]
    {
        let mut child = std::process::Command::new("cmd")
            .args(["/c", "clip"])
            .stdin(Stdio::piped())
            .spawn()
            .context("не удалось запустить clip")?;
        child
            .stdin
            .as_mut()
            .context("нет stdin у clip")?
            .write_all(text.as_bytes())?;
        child.wait()?;
        return Ok(());
    }

    #[cfg(target_os = "linux")]
    {
        let candidates: [(&str, Vec<&str>); 3] = [
            ("wl-copy", vec![]),
            ("xclip", vec!["-selection", "clipboard"]),
            ("xsel", vec!["--clipboard", "--input"]),
        ];
        for (program, args) in candidates {
            if let Ok(mut child) = std::process::Command::new(program)
                .args(&args)
                .stdin(Stdio::piped())
                .spawn()
            {
                child
                    .stdin
                    .as_mut()
                    .context("нет stdin")?
                    .write_all(text.as_bytes())?;
                let _ = child.wait();
                return Ok(());
            }
        }
        return Err(anyhow!("нужен wl-copy (Wayland) или xclip/xsel (X11)"));
    }

    #[cfg(not(any(target_os = "windows", target_os = "linux")))]
    {
        let _ = text;
        Err(anyhow!("буфер обмена не поддержан на этой платформе"))
    }
}
