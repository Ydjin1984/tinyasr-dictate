//! tinyasr-server: a small local HTTP speech-to-text endpoint on top of the `tinyasr` library.
//!
//! Contract used by the DeepSeek Harness provider and by the TinyDictate client:
//!
//! * `GET /health` — 200 with `{"ok":true,"service":"tinyasr-server","model":..,"languages":[..],..}`
//! * `POST /inference` — `multipart/form-data` with `file` (a WAV), `language` (`ru`/`en`/`uk`) and
//!   `response_format=json`; answers `{"text":..,"language":..,"audio_seconds":..,"inference_seconds":..}`.
//!   Failures answer a non-2xx status with `{"error":"..."}`.
//!
//! The crate has no dependencies beyond `tinyasr`, so the server is written on `std` alone: a blocking
//! listener on loopback, one request at a time (dictation arrives in bursts, never in parallel), and the
//! model loaded once at startup and kept in memory.
//!
//! ```text
//! tinyasr-server.exe [--port 8981] [--threads 8] [--host 127.0.0.1]
//!                    [--models <dir>] [--beam 4]
//! ```

use std::fs;
use std::io::{self, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::time::Instant;

use tinyasr::{Files, Models, Transcription, DEFAULT_BEAM};

/// A two-minute recording is ~3.8 MB; anything past this is not a dictation burst.
const MAX_BODY: usize = 128 * 1024 * 1024; // ~68 minutes of 16 kHz mono PCM16
/// Request headers never legitimately grow past this.
const MAX_HEAD: usize = 64 * 1024;
const SAMPLE_RATE: u32 = tinyasr::SAMPLE_RATE;

struct Args {
    host: String,
    port: u16,
    threads: usize,
    beam: usize,
    models: PathBuf,
}

fn default_models_dir() -> PathBuf {
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            let next_to_exe = dir.join("models");
            if next_to_exe.is_dir() {
                return next_to_exe;
            }
        }
    }
    PathBuf::from("models")
}

impl Args {
    fn parse() -> Args {
        let mut args = Args {
            host: "127.0.0.1".to_string(),
            port: 8981,
            threads: 8,
            beam: DEFAULT_BEAM,
            models: default_models_dir(),
        };
        let argv: Vec<String> = std::env::args().skip(1).collect();
        let mut i = 0;
        while i < argv.len() {
            let value = argv.get(i + 1).cloned();
            match argv[i].as_str() {
                "--host" => {
                    if let Some(v) = value {
                        args.host = v;
                        i += 1;
                    }
                }
                "--port" => {
                    if let Some(v) = value {
                        args.port = v.parse().unwrap_or(args.port);
                        i += 1;
                    }
                }
                "--threads" => {
                    if let Some(v) = value {
                        args.threads = v.parse().unwrap_or(args.threads).max(1);
                        i += 1;
                    }
                }
                "--beam" => {
                    if let Some(v) = value {
                        args.beam = v.parse().unwrap_or(args.beam).max(1);
                        i += 1;
                    }
                }
                "--models" => {
                    if let Some(v) = value {
                        args.models = PathBuf::from(v);
                        i += 1;
                    }
                }
                _ => {}
            }
            i += 1;
        }
        args
    }
}

/// The recognizer is `en-ru-uk.tzf` by default; `TINYASR_MODEL` or the first `*.tzf` in the folder decide.
fn find_recognizer(dir: &Path) -> io::Result<PathBuf> {
    if let Ok(name) = std::env::var("TINYASR_MODEL") {
        let candidate = dir.join(name);
        if candidate.is_file() {
            return Ok(candidate);
        }
    }
    let preferred = dir.join("en-ru-uk.tzf");
    if preferred.is_file() {
        return Ok(preferred);
    }
    let mut found = fs::read_dir(dir)?
        .filter_map(|entry| entry.ok())
        .map(|entry| entry.path())
        .filter(|path| path.extension().map(|e| e.eq_ignore_ascii_case("tzf")).unwrap_or(false))
        .collect::<Vec<_>>();
    found.sort();
    found.into_iter().next().ok_or_else(|| {
        io::Error::new(io::ErrorKind::NotFound, format!("no .tzf recognizer in {}", dir.display()))
    })
}

fn load_models(args: &Args) -> Result<(Models, String, Vec<String>), String> {
    let asr_path = find_recognizer(&args.models).map_err(|e| e.to_string())?;
    let asr = fs::read(&asr_path).map_err(|e| format!("{}: {e}", asr_path.display()))?;
    let vad_path = args.models.join("silero_vad.onnx");
    let vad = fs::read(&vad_path).map_err(|e| format!("{}: {e}", vad_path.display()))?;

    let mut models = Models::load(Files { asr: &asr, vad: &vad })
        .map_err(|e| format!("tinyasr rejected the model files: {e}"))?;

    let para_path = args.models.join("tinypar.tpar");
    if para_path.is_file() {
        match fs::read(&para_path) {
            Ok(para) => match models.set_para(Some(&para)) {
                Ok(()) => log(&format!("tinypar bound from {}", para_path.display())),
                Err(e) => log(&format!("tinypar ignored ({e})")),
            },
            Err(e) => log(&format!("tinypar unreadable ({e})")),
        }
    }

    models.set_threads(args.threads);

    let model = asr_path
        .file_stem()
        .map(|s| s.to_string_lossy().into_owned())
        .unwrap_or_else(|| "unknown".to_string());
    let languages = models.langs().iter().map(|l| l.to_string()).collect();
    Ok((models, model, languages))
}

fn log(line: &str) {
    let _ = writeln!(io::stdout(), "{line}");
    let _ = io::stdout().flush();
}

fn main() -> ExitCode {
    let args = Args::parse();
    let started = Instant::now();

    let (models, model, languages) = match load_models(&args) {
        Ok(loaded) => loaded,
        Err(error) => {
            let _ = writeln!(io::stderr(), "tinyasr-server: {error}");
            let _ = io::stdout().flush();
            return ExitCode::FAILURE;
        }
    };
    log(&format!(
        "model {model} loaded in {} ms; {} thread(s); languages {}; chunk {} ms",
        started.elapsed().as_millis(),
        args.threads,
        if languages.is_empty() { "-".to_string() } else { languages.join(",") },
        models.chunk_ms()
    ));

    let address = format!("{}:{}", args.host, args.port);
    let listener = match TcpListener::bind(&address) {
        Ok(listener) => listener,
        Err(error) => {
            let _ = writeln!(io::stderr(), "tinyasr-server: cannot bind {address}: {error}");
            return ExitCode::FAILURE;
        }
    };
    log(&format!("listening on http://{address}"));

    let health = health_body(&model, &languages, args.threads, models.chunk_ms());
    let server = Server { models: &models, model: &model, languages: &languages, beam: args.beam, health: &health, threads: args.threads };

    for stream in listener.incoming() {
        match stream {
            Ok(stream) => server.serve(stream),
            Err(error) => log(&format!("accept failed: {error}")),
        }
    }
    ExitCode::SUCCESS
}

struct Server<'a> {
    models: &'a Models,
    model: &'a str,
    languages: &'a [String],
    health: &'a str,
    beam: usize,
    threads: usize,
}

impl Server<'_> {
    fn serve(&self, mut stream: TcpStream) {
        let _ = stream.set_read_timeout(Some(std::time::Duration::from_secs(150)));
        let _ = stream.set_write_timeout(Some(std::time::Duration::from_secs(150)));

        let request = match read_request(&mut stream) {
            Ok(Some(request)) => request,
            Ok(None) => return,
            Err(error) => {
                respond_json(&mut stream, 400, &error_body(&error.to_string()));
                return;
            }
        };

        let path = request.path.split('?').next().unwrap_or("/");
        match (request.method.as_str(), path) {
            ("GET", "/health") => respond_json(&mut stream, 200, self.health),
            ("POST", "/inference") => self.inference(&mut stream, &request),
            ("GET", "/") => respond_json(&mut stream, 200, self.health),
            (method, _) => respond_json(
                &mut stream,
                404,
                &error_body(&format!("no route for {method} {path}")),
            ),
        }
    }

    fn inference(&self, stream: &mut TcpStream, request: &Request) {
        let boundary = match request.header("content-type").and_then(multipart_boundary) {
            Some(boundary) => boundary,
            None => {
                respond_json(stream, 400, &error_body("expected multipart/form-data"));
                return;
            }
        };

        let parts = parse_multipart(&request.body, &boundary);
        let mut audio: Option<Vec<u8>> = None;
        let mut language: Option<String> = None;
        for part in &parts {
            match part.name.as_str() {
                "file" | "audio" => audio = Some(part.data.clone()),
                "language" => {
                    let text = String::from_utf8_lossy(&part.data).trim().to_string();
                    if !text.is_empty() {
                        language = Some(text);
                    }
                }
                _ => {}
            }
        }

        let Some(wav) = audio else {
            respond_json(stream, 400, &error_body("missing 'file' part with a WAV"));
            return;
        };

        let (samples, source_rate) = match decode_wav(&wav) {
            Ok(decoded) => decoded,
            Err(error) => {
                respond_json(stream, 400, &error_body(&error));
                return;
            }
        };
        if samples.is_empty() {
            respond_json(stream, 400, &error_body("the WAV carries no samples"));
            return;
        }
        if source_rate != SAMPLE_RATE {
            log(&format!("resampling {source_rate} Hz -> {SAMPLE_RATE} Hz"));
        }

        let langs: Vec<&str> = match language.as_deref() {
            Some(code) => vec![code],
            None => self.languages.iter().map(|l| l.as_str()).collect(),
        };

        let started = Instant::now();
        let mut transcription = Transcription::new(self.models, &samples, &langs, self.beam);
        let mut text = String::new();
        for piece in &mut transcription {
            for word in piece {
                if word.text.trim().is_empty() {
                    continue;
                }
                if !text.is_empty() && !word.join {
                    text.push(' ');
                }
                text.push_str(&word.text);
            }
        }
        let spoken = transcription.lang().to_string();
        let audio_seconds = samples.len() as f64 / SAMPLE_RATE as f64;
        let inference_seconds = started.elapsed().as_secs_f64();

        let body = format!(
            "{{\"text\":{},\"language\":{},\"audio_seconds\":{:.3},\"inference_seconds\":{:.3},\"model\":{},\"threads\":{}}}",
            json_string(&tidy(&text)),
            json_string(&spoken),
            audio_seconds,
            inference_seconds,
            json_string(self.model),
            self.threads
        );
        log(&format!(
            "{}: {:.2} s audio in {:.2} s ({:.1}x)",
            spoken,
            audio_seconds,
            inference_seconds,
            if inference_seconds > 0.0 { audio_seconds / inference_seconds } else { 0.0 }
        ));
        respond_json(stream, 200, &body);
    }
}

fn health_body(model: &str, languages: &[String], threads: usize, chunk_ms: u32) -> String {
    let languages = languages
        .iter()
        .map(|l| json_string(l))
        .collect::<Vec<_>>()
        .join(",");
    format!(
        "{{\"ok\":true,\"service\":\"tinyasr-server\",\"model\":{},\"languages\":[{}],\"threads\":{},\"chunk_ms\":{},\"version\":{}}}",
        json_string(model),
        languages,
        threads,
        chunk_ms,
        tinyasr::version()
    )
}

/// Collapse runs of spaces, keep single paragraph breaks.
fn tidy(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let mut after_break = true;
    let mut pending_space = false;
    for ch in input.chars() {
        match ch {
            '\n' => {
                while out.ends_with(' ') {
                    out.pop();
                }
                if !out.is_empty() && !out.ends_with('\n') {
                    out.push('\n');
                }
                after_break = true;
                pending_space = false;
            }
            ' ' | '\t' | '\r' => {
                if !after_break && !out.is_empty() {
                    pending_space = true;
                }
            }
            other => {
                if pending_space {
                    out.push(' ');
                    pending_space = false;
                }
                out.push(other);
                after_break = false;
            }
        }
    }
    out.trim().to_string()
}

struct Request {
    method: String,
    path: String,
    headers: Vec<(String, String)>,
    body: Vec<u8>,
}

impl Request {
    fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(name))
            .map(|(_, value)| value.as_str())
    }
}

fn read_request(stream: &mut TcpStream) -> io::Result<Option<Request>> {
    let mut buffer: Vec<u8> = Vec::with_capacity(8 * 1024);
    let mut chunk = [0u8; 8 * 1024];
    let head_end = loop {
        if let Some(pos) = find(&buffer, b"\r\n\r\n") {
            break pos;
        }
        let read = stream.read(&mut chunk)?;
        if read == 0 {
            return Ok(None);
        }
        buffer.extend_from_slice(&chunk[..read]);
        if buffer.len() > MAX_HEAD {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "request headers too large"));
        }
    };

    let head = String::from_utf8_lossy(&buffer[..head_end]).into_owned();
    let mut lines = head.split("\r\n");
    let mut request_line = lines.next().unwrap_or_default().split_whitespace();
    let method = request_line.next().unwrap_or_default().to_string();
    let path = request_line.next().unwrap_or("/").to_string();

    let mut headers = Vec::new();
    for line in lines {
        if let Some((name, value)) = line.split_once(':') {
            headers.push((name.trim().to_ascii_lowercase(), value.trim().to_string()));
        }
    }
    if method.is_empty() {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "malformed request line"));
    }

    let mut request = Request { method, path, headers, body: Vec::new() };

    if request
        .header("expect")
        .map(|value| value.eq_ignore_ascii_case("100-continue"))
        .unwrap_or(false)
    {
        stream.write_all(b"HTTP/1.1 100 Continue\r\n\r\n")?;
        stream.flush()?;
    }

    let length = request
        .header("content-length")
        .and_then(|value| value.parse::<usize>().ok())
        .unwrap_or(0);
    if length > MAX_BODY {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "request body too large"));
    }

    let mut body = buffer[head_end + 4..].to_vec();
    while body.len() < length {
        let read = stream.read(&mut chunk)?;
        if read == 0 {
            break;
        }
        body.extend_from_slice(&chunk[..read]);
    }
    body.truncate(length);
    request.body = body;
    Ok(Some(request))
}

fn respond_json(stream: &mut TcpStream, status: u16, body: &str) {
    let reason = match status {
        200 => "OK",
        400 => "Bad Request",
        404 => "Not Found",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "OK",
    };
    let head = format!(
        "HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.as_bytes().len()
    );
    let _ = stream.write_all(head.as_bytes());
    let _ = stream.write_all(body.as_bytes());
    let _ = stream.flush();
}

fn error_body(message: &str) -> String {
    format!("{{\"error\":{}}}", json_string(message))
}

fn json_string(value: &str) -> String {
    let mut out = String::with_capacity(value.len() + 2);
    out.push('"');
    for ch in value.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => out.push_str(&format!("\\u{:04x}", c as u32)),
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

fn find(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    if needle.is_empty() || haystack.len() < needle.len() {
        return None;
    }
    haystack.windows(needle.len()).position(|window| window == needle)
}

fn find_all(haystack: &[u8], needle: &[u8]) -> Vec<usize> {
    let mut hits = Vec::new();
    if needle.is_empty() {
        return hits;
    }
    let mut offset = 0;
    while let Some(pos) = find(&haystack[offset..], needle) {
        let at = offset + pos;
        hits.push(at);
        offset = at + needle.len();
        if offset >= haystack.len() {
            break;
        }
    }
    hits
}

fn multipart_boundary(content_type: &str) -> Option<String> {
    for piece in content_type.split(';') {
        let piece = piece.trim();
        if let Some(rest) = piece.strip_prefix("boundary=") {
            let rest = rest.trim().trim_matches('"');
            if !rest.is_empty() {
                return Some(rest.to_string());
            }
        }
    }
    None
}

struct Part {
    name: String,
    data: Vec<u8>,
}

fn parse_multipart(body: &[u8], boundary: &str) -> Vec<Part> {
    let delimiter = format!("--{boundary}").into_bytes();
    let marks = find_all(body, &delimiter);
    let mut parts = Vec::new();
    for pair in marks.windows(2) {
        let start = pair[0] + delimiter.len();
        let end = pair[1];
        if start >= end {
            continue;
        }
        let mut segment = &body[start..end];
        if segment.starts_with(b"\r\n") {
            segment = &segment[2..];
        }
        let Some(split) = find(segment, b"\r\n\r\n") else { continue };
        let head = String::from_utf8_lossy(&segment[..split]).into_owned();
        let mut data = &segment[split + 4..];
        if data.ends_with(b"\r\n") {
            data = &data[..data.len() - 2];
        }
        let mut name = String::new();
        for line in head.split("\r\n") {
            if line.to_ascii_lowercase().starts_with("content-disposition:") {
                if let Some(found) = disposition_attr(line, "name") {
                    name = found;
                }
            }
        }
        if name.is_empty() {
            continue;
        }
        parts.push(Part { name, data: data.to_vec() });
    }
    parts
}

fn disposition_attr(line: &str, attr: &str) -> Option<String> {
    let needle = format!("{attr}=");
    let lower = line.to_ascii_lowercase();
    let at = lower.find(&needle)? + needle.len();
    let rest = &line[at..];
    if let Some(stripped) = rest.strip_prefix('"') {
        let close = stripped.find('"')?;
        Some(stripped[..close].to_string())
    } else {
        let end = rest.find(';').unwrap_or(rest.len());
        Some(rest[..end].trim().to_string())
    }
}

/// WAV in, 16 kHz mono f32 out: the rate it was recorded at comes back with the samples.
fn decode_wav(wav: &[u8]) -> Result<(Vec<f32>, u32), String> {
    if wav.len() < 12 || &wav[0..4] != b"RIFF" || &wav[8..12] != b"WAVE" {
        return Err("not a RIFF/WAVE file".to_string());
    }

    let mut format = 0u16;
    let mut channels = 1u16;
    let mut rate = SAMPLE_RATE;
    let mut bits = 16u16;
    let mut data: Option<&[u8]> = None;

    let mut offset = 12;
    while offset + 8 <= wav.len() {
        let id = &wav[offset..offset + 4];
        let size = u32::from_le_bytes([wav[offset + 4], wav[offset + 5], wav[offset + 6], wav[offset + 7]]) as usize;
        let body_start = offset + 8;
        let body_end = body_start.saturating_add(size).min(wav.len());
        let chunk = &wav[body_start..body_end];

        if id == b"fmt " && chunk.len() >= 16 {
            format = u16::from_le_bytes([chunk[0], chunk[1]]);
            channels = u16::from_le_bytes([chunk[2], chunk[3]]).max(1);
            let rate_value = u32::from_le_bytes([chunk[4], chunk[5], chunk[6], chunk[7]]);
            if rate_value >= 4000 {
                rate = rate_value;
            }
            bits = u16::from_le_bytes([chunk[14], chunk[15]]);
            // WAVE_FORMAT_EXTENSIBLE: the real tag sits in the first two bytes of the SubFormat GUID.
            if format == 0xFFFE && chunk.len() >= 26 {
                format = u16::from_le_bytes([chunk[24], chunk[25]]);
            }
        } else if id == b"data" {
            data = Some(chunk);
            if format != 0 {
                break;
            }
        }

        offset = body_start + size + (size & 1);
    }

    let data = data.ok_or_else(|| "the WAV has no data chunk".to_string())?;
    if format != 1 && format != 3 {
        return Err(format!("unsupported WAV encoding {format} (expected PCM or float)"));
    }

    let frames: Vec<f32> = match (format, bits) {
        (1, 8) => data.iter().map(|b| (*b as f32 - 128.0) / 128.0).collect(),
        (1, 16) => data
            .chunks_exact(2)
            .map(|c| i16::from_le_bytes([c[0], c[1]]) as f32 / 32768.0)
            .collect(),
        (1, 24) => data
            .chunks_exact(3)
            .map(|c| {
                let value = ((c[2] as i32) << 16 | (c[1] as i32) << 8 | c[0] as i32) << 8 >> 8;
                value as f32 / 8_388_608.0
            })
            .collect(),
        (1, 32) => data
            .chunks_exact(4)
            .map(|c| i32::from_le_bytes([c[0], c[1], c[2], c[3]]) as f32 / 2_147_483_648.0)
            .collect(),
        (3, 32) => data
            .chunks_exact(4)
            .map(|c| f32::from_le_bytes([c[0], c[1], c[2], c[3]]))
            .collect(),
        _ => return Err(format!("unsupported WAV layout: format {format}, {bits} bits")),
    };

    let channels = channels as usize;
    let mono: Vec<f32> = if channels > 1 {
        frames
            .chunks_exact(channels)
            .map(|frame| frame.iter().copied().sum::<f32>() / channels as f32)
            .collect()
    } else {
        frames
    };

    Ok((resample(&mono, rate, SAMPLE_RATE), rate))
}

fn resample(input: &[f32], from: u32, to: u32) -> Vec<f32> {
    if from == to || input.is_empty() {
        return input.to_vec();
    }
    let ratio = from as f64 / to as f64;
    let out_len = ((input.len() as f64) / ratio).round().max(1.0) as usize;
    let mut out = Vec::with_capacity(out_len);
    for index in 0..out_len {
        let position = index as f64 * ratio;
        let base = position.floor() as usize;
        let fraction = (position - base as f64) as f32;
        let left = *input.get(base).unwrap_or(&0.0);
        let right = *input.get(base + 1).unwrap_or(&left);
        out.push(left + (right - left) * fraction);
    }
    out
}
