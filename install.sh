#!/usr/bin/env bash
# tinyasr-dictate — one-command installer for Linux and macOS.
#
#   curl -fsSL https://raw.githubusercontent.com/Ydjin1984/tinyasr-dictate/main/install.sh | bash
#   ./install.sh --prefix "$HOME/.local" --service
#
# What it does:
#   1. checks the toolchain (cargo, a C compiler, ALSA headers on Linux),
#   2. builds the HTTP server (tinyasr-server) and the Rust dictation CLI,
#   3. unpacks the int4 models next to the binaries,
#   4. installs both into <prefix>/bin and (optionally) a systemd user service.

set -euo pipefail

REPO_URL="${TINYASR_REPO:-https://github.com/Ydjin1984/tinyasr-dictate}"
PREFIX="${PREFIX:-$HOME/.local}"
SERVICE=0
PORT="${TINYASR_PORT:-8981}"
THREADS="${TINYASR_THREADS:-$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 4)}"

while [ $# -gt 0 ]; do
    case "$1" in
        --prefix) PREFIX="$2"; shift 2 ;;
        --port) PORT="$2"; shift 2 ;;
        --threads) THREADS="$2"; shift 2 ;;
        --service) SERVICE=1; shift ;;
        -h|--help)
            sed -n '2,12p' "$0"
            exit 0
            ;;
        *) echo "unknown argument: $1" >&2; exit 1 ;;
    esac
done

say() { printf '\033[1;36m==>\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33mwarning:\033[0m %s\n' "$*" >&2; }
die() { printf '\033[1;31merror:\033[0m %s\n' "$*" >&2; exit 1; }

# ---------------------------------------------------------------- mode
PREBUILT=0
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if [ -x "$SCRIPT_DIR/tinyasr-server" ] && [ -x "$SCRIPT_DIR/tinyasr-dictate" ] && [ -d "$SCRIPT_DIR/models" ]; then
    PREBUILT=1
fi

# ---------------------------------------------------------------- prerequisites
if [ "$PREBUILT" = "0" ]; then
    command -v cargo >/dev/null 2>&1 || die "cargo not found. Install Rust: https://rustup.rs"
    command -v cc >/dev/null 2>&1 || command -v gcc >/dev/null 2>&1 || die "no C compiler (install build-essential / gcc)"
fi

case "$(uname -s)" in
    Linux)
        if ! /usr/bin/env pkg-config --exists alsa 2>/dev/null; then
            warn "ALSA development headers not found: the CLI needs libasound2-dev (Debian/Ubuntu) or alsa-lib-devel (Fedora)"
        fi
        ;;
    Darwin) ;;
    *) warn "untested platform $(uname -s)" ;;
esac

# ---------------------------------------------------------------- sources
if [ "$PREBUILT" = "1" ]; then
    ROOT="$SCRIPT_DIR"
    say "installing the prebuilt distribution from $ROOT"
elif [ -f "$SCRIPT_DIR/Cargo.toml" ] && [ -d "$SCRIPT_DIR/tinyasr" ]; then
    ROOT="$SCRIPT_DIR"
    say "building from $ROOT"
else
    command -v git >/dev/null 2>&1 || die "git not found (needed to fetch the sources)"
    ROOT="${TMPDIR:-/tmp}/tinyasr-dictate-src"
    say "cloning $REPO_URL into $ROOT"
    rm -rf "$ROOT"
    git clone --depth 1 "$REPO_URL" "$ROOT"
fi

# ---------------------------------------------------------------- build
if [ "$PREBUILT" = "0" ]; then
    say "building tinyasr-server (this takes a few minutes on the first run)"
    ( cd "$ROOT" && cargo build --release )

    say "building tinyasr-dictate CLI"
    ( cd "$ROOT/cli" && cargo build --release )
fi

# ---------------------------------------------------------------- install
say "installing into $PREFIX"
mkdir -p "$PREFIX/bin" "$PREFIX/bin/models"
if [ "$PREBUILT" = "1" ]; then
    install -m 755 "$ROOT/tinyasr-server" "$PREFIX/bin/tinyasr-server"
    install -m 755 "$ROOT/tinyasr-dictate" "$PREFIX/bin/tinyasr-dictate"
    cp -f "$ROOT"/models/* "$PREFIX/bin/models/"
else
    install -m 755 "$ROOT/target/release/tinyasr-server" "$PREFIX/bin/tinyasr-server"
    install -m 755 "$ROOT/cli/target/release/tinyasr-dictate" "$PREFIX/bin/tinyasr-dictate"

    say "unpacking models"
    for archive in "$ROOT"/tinyasr/models/*.gz; do
        [ -e "$archive" ] || continue
        target="$PREFIX/bin/models/$(basename "$archive" .gz)"
        if [ -f "$target" ] && [ "$target" -nt "$archive" ]; then
            continue
        fi
        gzip -dc "$archive" > "$target"
        printf '    %s (%s)\n' "$(basename "$target")" "$(du -h "$target" | cut -f1)"
    done
fi

# ---------------------------------------------------------------- service
if [ "$SERVICE" = "1" ] && [ "$(uname -s)" = "Linux" ] && command -v systemctl >/dev/null 2>&1; then
    say "installing systemd user service"
    mkdir -p "$HOME/.config/systemd/user"
    cat > "$HOME/.config/systemd/user/tinyasr-server.service" <<EOF
[Unit]
Description=tinyasr local speech-to-text server
After=network.target

[Service]
ExecStart=$PREFIX/bin/tinyasr-server --port $PORT --threads $THREADS
Restart=on-failure
RestartSec=2

[Install]
WantedBy=default.target
EOF
    systemctl --user daemon-reload
    systemctl --user enable --now tinyasr-server.service
fi

# ---------------------------------------------------------------- check
if command -v curl >/dev/null 2>&1; then
    say "checking the server"
    for _ in $(seq 1 30); do
        if curl -fsS "http://127.0.0.1:$PORT/health" >/dev/null 2>&1; then
            echo "    server is answering on 127.0.0.1:$PORT"
            break
        fi
        sleep 1
    done
fi

say "done"
cat <<EOF

Binaries:
  $PREFIX/bin/tinyasr-server
  $PREFIX/bin/tinyasr-dictate

Start the server if it is not running as a service:
  $PREFIX/bin/tinyasr-server --port $PORT --threads $THREADS &

Dictate:
  $PREFIX/bin/tinyasr-dictate listen            # VAD: печатает распознанное по фразам
  $PREFIX/bin/tinyasr-dictate record --clipboard
  $PREFIX/bin/tinyasr-dictate file sample.wav --lang en

Make sure $PREFIX/bin is in your PATH.
EOF
