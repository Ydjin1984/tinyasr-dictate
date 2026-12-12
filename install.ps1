# tinyasr-dictate — installer for Windows.
#
#   pwsh -NoProfile -File install.ps1 [-SkipAutostart] [-NoLaunch]
#
# What it does:
#   1. checks cargo and .NET SDK,
#   2. builds the HTTP server, the Rust CLI and the WinForms tray client,
#   3. unpacks the int4 models next to the binaries,
#   4. lays everything out in .\bin and registers autostart.

param(
    [switch]$SkipAutostart,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$Root = if ($MyInvocation.MyCommand.Path) { Split-Path -Parent $MyInvocation.MyCommand.Path } else { '' }

# A release zip already contains built binaries plus an unpacked models\ folder.
$Prebuilt = $false
if ($Root -and (Test-Path (Join-Path $Root 'tinyasr-server.exe')) -and
    (Test-Path (Join-Path $Root 'tinyasr-dictate.exe')) -and
    (Test-Path (Join-Path $Root 'models'))) {
    $Prebuilt = $true
}

if (-not $Prebuilt -and (-not $Root -or -not (Test-Path (Join-Path $Root 'Cargo.toml')))) {
    $Root = Join-Path $env:TEMP 'tinyasr-dictate-src'
    Write-Host '==> клонирование репозитория'
    if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }
    & git clone --depth 1 https://github.com/Ydjin1984/tinyasr-dictate $Root
    if ($LASTEXITCODE -ne 0) { throw 'git clone завершился с ошибкой' }
}
$Bin = Join-Path $Root 'bin'
$Models = Join-Path $Bin 'models'

function Require-Tool([string]$Name, [string]$Hint) {
    $command = Get-Command $Name -ErrorAction SilentlyContinue
    if ($null -eq $command) { throw "Не найдено: $Name. $Hint" }
    return $command.Source
}

function UnGz([string]$Source, [string]$Destination) {
    $input = [IO.File]::OpenRead($Source)
    try {
        $output = [IO.File]::Create($Destination)
        try {
            $gzip = New-Object System.IO.Compression.GZipStream($input, [IO.Compression.CompressionMode]::Decompress)
            try { $gzip.CopyTo($output) } finally { $gzip.Dispose() }
        } finally { $output.Dispose() }
    } finally { $input.Dispose() }
}

if (-not $Prebuilt) {
    Write-Host '==> проверка инструментов'
    $cargo = Require-Tool 'cargo' 'Установите Rust: https://rustup.rs'
    $dotnet = Require-Tool 'dotnet' 'Установите .NET SDK 10: https://dot.net'
    Write-Host "    cargo  $cargo"
    Write-Host "    dotnet $dotnet"

    Write-Host '==> сборка tinyasr-server (первый раз это несколько минут)'
    Push-Location $Root
    try {
        & cargo build --release
        if ($LASTEXITCODE -ne 0) { throw 'cargo build завершился с ошибкой' }

        Write-Host '==> сборка CLI (tinyasr-dictate)'
        Push-Location (Join-Path $Root 'cli')
        try {
            & cargo build --release
            if ($LASTEXITCODE -ne 0) { throw 'cargo build cli завершился с ошибкой' }
        } finally { Pop-Location }

        Write-Host '==> сборка клиента TinyDictate (WinForms)'
        Push-Location (Join-Path $Root 'client')
        try {
            & dotnet build -c Release --nologo
            if ($LASTEXITCODE -ne 0) { throw 'dotnet build завершился с ошибкой' }
        } finally { Pop-Location }
    } finally { Pop-Location }
}

Write-Host '==> раскладка bin'
New-Item -ItemType Directory -Path $Bin -Force | Out-Null
New-Item -ItemType Directory -Path $Models -Force | Out-Null

if ($Prebuilt) {
    Copy-Item (Join-Path $Root 'tinyasr-server.exe') $Bin -Force
    Copy-Item (Join-Path $Root 'tinyasr-dictate.exe') $Bin -Force
    Copy-Item (Join-Path $Root 'TinyDictate.exe') $Bin -Force
    Copy-Item (Join-Path $Root 'models\*') $Models -Force -Recurse
} else {
    Copy-Item (Join-Path $Root 'target\release\tinyasr-server.exe') $Bin -Force
    Copy-Item (Join-Path $Root 'cli\target\release\tinyasr-dictate.exe') $Bin -Force

    $clientOut = Join-Path $Root 'client\bin\Release\net10.0-windows'
    foreach ($name in 'TinyDictate.exe', 'TinyDictate.dll', 'TinyDictate.pdb', 'TinyDictate.deps.json', 'TinyDictate.runtimeconfig.json') {
        Copy-Item (Join-Path $clientOut $name) $Bin -Force
    }

    Write-Host '==> распаковка моделей'
    Get-ChildItem (Join-Path $Root 'tinyasr\models') -Filter '*.gz' | ForEach-Object {
        $target = Join-Path $Models ($_.BaseName)
        if (-not (Test-Path $target) -or (Get-Item $target).LastWriteTime -lt $_.LastWriteTime) {
            UnGz $_.FullName $target
            Write-Host ("    {0} ({1:N1} MB)" -f $_.BaseName, ((Get-Item $target).Length / 1MB))
        }
    }
}

if (-not $SkipAutostart) {
    Write-Host '==> автозапуск (HKCU Run)'
    $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    $clientExe = Join-Path $Bin 'TinyDictate.exe'
    Set-ItemProperty -Path $runKey -Name 'TinyDictate' -Value "`"$clientExe`"" -Type String
    Write-Host '    клиент прописан в автозапуск'
}

if (-not $NoLaunch) {
    Write-Host '==> запуск клиента'
    $clientExe = Join-Path $Bin 'TinyDictate.exe'
    Start-Process -FilePath $clientExe -WindowStyle Hidden -WorkingDirectory $Bin
}

Write-Host ''
Write-Host 'Готово.'
Write-Host "   сервер: $(Join-Path $Bin 'tinyasr-server.exe') --port 8981 --threads 8"
Write-Host "   клиент: $(Join-Path $Bin 'TinyDictate.exe')  (трей, кнопки записи)"
Write-Host "   CLI:    $(Join-Path $Bin 'tinyasr-dictate.exe') listen"
Write-Host '   проверка: curl.exe http://127.0.0.1:8981/health'
