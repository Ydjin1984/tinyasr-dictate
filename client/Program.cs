using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace TinyDictate;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--wav")
        {
            return RunWavTest(args[1]);
        }

        using var mutex = new Mutex(initiallyOwned: true, @"Local\TinyDictate.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var config = AppConfig.Load();
        Log.Write($"client starting, config {config.FilePath}");

        using var app = new DictateApp(config);
        Application.Run(app);
        return 0;
    }

    /// <summary>Diagnostics: transcribe one WAV through the running server and paste it, then exit.</summary>
    private static int RunWavTest(string path)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var config = AppConfig.Load();
        try
        {
            using var asr = new AsrClient { Port = config.Port };
            var wav = File.ReadAllBytes(path);
            var result = asr.TranscribeAsync(wav, config.Language, CancellationToken.None).GetAwaiter().GetResult();
            File.WriteAllText(path + ".txt", result.Text);
            Log.Write($"--wav {path}: {result.Text}");
            if (config.AutoPaste && !string.IsNullOrWhiteSpace(result.Text))
            {
                TextInjector.Paste(result.Text);
            }
            return 0;
        }
        catch (Exception error)
        {
            Log.Write($"--wav failed: {error.Message}");
            File.WriteAllText(path + ".error.txt", error.ToString());
            return 1;
        }
    }
}

/// <summary>Owns the tray icon, the global hotkeys, the recorder and the overlay.</summary>
internal sealed class DictateApp : ApplicationContext
{
    private readonly AppConfig _config;
    private readonly OverlayForm _overlay;
    private readonly AudioRecorder _recorder = new();
    private readonly AsrClient _asr;
    private readonly List<Trigger> _triggers = [];
    private readonly KeyboardHook _keyboardHook = new();
    private readonly MouseHook _mouseHook = new();
    private readonly HeadsetListener _headset = new();
    private bool _capturing;
    private Hotkey? _activeKeyboardTrigger;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _tick;
    private readonly System.Windows.Forms.Timer _hideTimer;
    private CancellationTokenSource? _request;
    private bool _transcribing;
    private bool _pendingStart;
    private DateTime _lastHeadsetPress;
    private readonly System.Windows.Forms.Timer _vad;
    private long _autoSpeechStart = -1;
    private DateTime _autoSpeechSince;
    private DateTime _autoLastVoice;
    private DateTime _autoSegmentStart;
    private double _autoNoise = 0.0015;
    private DateTime _autoCalibrationUntil;
    private bool _autoCalibrated;
    private float _autoPeak;
    private DateTime _autoPeakAt;
    private Process? _server;
    private string _lastText = "";

    public DictateApp(AppConfig config)
    {
        _config = config;
        _asr = new AsrClient { Port = config.Port };

        _overlay = new OverlayForm();
        _ = _overlay.HandleForHotkeys; // create the window handle so hotkeys can register on it
        _overlay.HotkeyPressed += Toggle;

        ApplyTriggers();

        _keyboardHook.Key += OnKeyboardEvent;
        _mouseHook.Button += OnMouseEvent;
        _headset.Changed += OnHeadsetEvent;
        _keyboardHook.Install();
        _mouseHook.Install();
        _headset.Start();

        _vad = new System.Windows.Forms.Timer { Interval = 50 };
        _vad.Tick += OnVadTick;

        _tray = new NotifyIcon
        {
            Icon = CreateIcon(),
            Text = "TinyDictate — tinyasr (CPU)",
            Visible = true,
        };
        _tray.MouseDoubleClick += (_, _) => Toggle();
        _tray.ContextMenuStrip = BuildMenu();
        _tray.BalloonTipTitle = "TinyDictate";
        _tray.BalloonTipText = TriggersSummary();
        _tray.ShowBalloonTip(2500);

        _tick = new System.Windows.Forms.Timer { Interval = 50 };
        _tick.Tick += OnTick;

        _hideTimer = new System.Windows.Forms.Timer();
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            _overlay.HidePanel();
        };

        Autostart.ApplyIfSelected(config);
        _ = EnsureServerAsync();

        if (_config.RecordMode == "Auto")
        {
            StartAutoListen();
        }
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var toggle = new ToolStripMenuItem("Начать / остановить запись");
        toggle.Click += (_, _) => Toggle();
        menu.Items.Add(toggle);
        menu.Items.Add(new ToolStripSeparator());

        var mode = new ToolStripMenuItem("Режим записи");
        var modeToggle = new ToolStripMenuItem("Нажал — пишу, нажал — стоп (переключатель)")
        {
            Checked = _config.RecordMode == "Toggle",
            CheckOnClick = false,
        };
        modeToggle.Click += (_, _) => SetRecordMode("Toggle");
        var modeHold = new ToolStripMenuItem("Держу — пишу, отпустил — стоп (удержание)")
        {
            Checked = _config.RecordMode == "PushToTalk",
            CheckOnClick = false,
        };
        modeHold.Click += (_, _) => SetRecordMode("PushToTalk");
        var modeAuto = new ToolStripMenuItem("Автоматически по голосу (VAD)")
        {
            Checked = _config.RecordMode == "Auto",
            CheckOnClick = false,
        };
        modeAuto.Click += (_, _) => SetRecordMode("Auto");
        mode.DropDownItems.Add(modeToggle);
        mode.DropDownItems.Add(modeHold);
        mode.DropDownItems.Add(modeAuto);
        // Keep the ticks in sync even if the config was changed from another window.
        mode.DropDownOpening += (_, _) =>
        {
            modeToggle.Checked = _config.RecordMode == "Toggle";
            modeHold.Checked = _config.RecordMode == "PushToTalk";
            modeAuto.Checked = _config.RecordMode == "Auto";
        };
        menu.Items.Add(mode);

        var limit = new ToolStripMenuItem("Максимальная длина записи");
        var limitOptions = new (int Seconds, string Title)[]
        {
            (60, "1 минута"),
            (300, "5 минут"),
            (600, "10 минут"),
            (1800, "30 минут"),
            (0, "без ограничений"),
        };
        foreach (var (seconds, title) in limitOptions)
        {
            var item = new ToolStripMenuItem(title)
            {
                Checked = _config.MaxRecordSeconds == seconds,
                CheckOnClick = false,
            };
            var value = seconds;
            item.Click += (_, _) => SetRecordLimit(value);
            limit.DropDownItems.Add(item);
        }
        limit.DropDownOpening += (_, _) =>
        {
            for (var index = 0; index < limit.DropDownItems.Count; index++)
            {
                if (limit.DropDownItems[index] is ToolStripMenuItem item)
                {
                    item.Checked = _config.MaxRecordSeconds == limitOptions[index].Seconds;
                }
            }
        };
        menu.Items.Add(limit);

        var assign = new ToolStripMenuItem("Назначить кнопку…");
        assign.Click += (_, _) => AssignTrigger();
        menu.Items.Add(assign);

        var calibrate = new ToolStripMenuItem("Калибровка микрофона…");
        calibrate.Click += (_, _) => RunCalibration();
        menu.Items.Add(calibrate);

        var list = new ToolStripMenuItem("Кнопки записи");
        if (_triggers.Count == 0)
        {
            list.DropDownItems.Add(new ToolStripMenuItem("(ничего не назначено)") { Enabled = false });
        }
        else
        {
            foreach (var trigger in _triggers)
            {
                var item = new ToolStripMenuItem("Убрать · " + trigger.Describe());
                var captured = trigger;
                item.Click += (_, _) => RemoveTrigger(captured);
                list.DropDownItems.Add(item);
            }

            list.DropDownItems.Add(new ToolStripSeparator());
            var clear = new ToolStripMenuItem("Удалить все кнопки");
            clear.Click += (_, _) =>
            {
                _config.Triggers.Clear();
                _config.Save();
                ApplyTriggers();
                RefreshMenu();
            };
            list.DropDownItems.Add(clear);
        }

        menu.Items.Add(list);
        menu.Items.Add(new ToolStripSeparator());

        var autostart = new ToolStripMenuItem("Автозапуск с Windows") { CheckOnClick = false, Checked = _config.Autostart };
        autostart.Click += (_, _) =>
        {
            _config.Autostart = !_config.Autostart;
            autostart.Checked = _config.Autostart;
            _config.Save();
            if (_config.Autostart)
            {
                Autostart.ApplyIfSelected(_config);
            }
            else
            {
                Autostart.Disable();
            }
        };
        menu.Items.Add(autostart);

        var server = new ToolStripMenuItem("Проверить ASR-сервер");
        server.Click += async (_, _) =>
        {
            var alive = await _asr.HealthAsync(CancellationToken.None);
            ShowBalloon(alive ? "ASR-сервер отвечает на 127.0.0.1:" + _config.Port : "ASR-сервер не отвечает: " + _asr.Endpoint);
        };
        menu.Items.Add(server);

        var logs = new ToolStripMenuItem("Открыть папку логов");
        logs.Click += (_, _) => OpenPath(Log.Directory);
        menu.Items.Add(logs);

        var settings = new ToolStripMenuItem("Открыть настройки (TinyDictate.json)");
        settings.Click += (_, _) => OpenPath(_config.FilePath);
        menu.Items.Add(settings);

        var serverMenu = new ToolStripMenuItem("Запустить сервер вручную");
        serverMenu.Click += async (_, _) => await StartServerAsync();
        menu.Items.Add(serverMenu);

        menu.Items.Add(new ToolStripSeparator());
        var exit = new ToolStripMenuItem("Выход");
        exit.Click += (_, _) => ExitThread();
        menu.Items.Add(exit);
        return menu;
    }

    // ---------------------------------------------------------------------------------- triggers

    private void ApplyTriggers()
    {
        _triggers.Clear();
        foreach (var text in _config.Triggers)
        {
            var trigger = Trigger.TryParse(text);
            if (trigger is null)
            {
                Log.Write($"trigger '{text}' is not understood; skipped");
                continue;
            }

            _triggers.Add(trigger);
            Log.Write($"trigger armed: {trigger.Serialize()} ({trigger.Describe()})");
        }

        Log.Write($"record mode: {_config.RecordMode}");
    }

    private string TriggersSummary()
    {
        var text = _triggers.Count == 0
            ? "нет назначенных кнопок: трей → «Назначить кнопку…»"
            : string.Join(" / ", _triggers.Select(t => t.Describe()));
        return text.Length <= 120 ? text : text[..117] + "…";
    }

    private void RefreshMenu()
    {
        var summary = TriggersSummary();
        _tray.Text = summary.Length <= 63 ? summary : summary[..60] + "…";
        _tray.ContextMenuStrip = BuildMenu();
    }

    private void SetRecordMode(string mode)
    {
        var previous = _config.RecordMode;
        _config.RecordMode = mode;
        _config.Save();

        if (previous == "Auto" && mode != "Auto")
        {
            StopAutoListen();
        }
        else if (mode == "Auto")
        {
            StartAutoListen();
        }

        ShowBalloon(mode switch
        {
            "PushToTalk" => "Режим: держать. Для кнопки гарнитуры это переключатель — она отдаёт только короткий импульс",
            "Auto" => "Режим: автоматически по голосу. Скажите фразу — запись начнётся и закончится сама",
            _ => "Режим: переключатель (нажал — пишу, нажал — стоп)",
        });
        RefreshMenu();
    }

    // ------------------------------------------------------------------------------ voice activity

    private void StartAutoListen()
    {
        if (_recorder.IsRecording)
        {
            _vad.Start();
            return;
        }

        try
        {
            _recorder.Start();
        }
        catch (Exception error)
        {
            Log.Write($"auto mode: cannot open the microphone: {error.Message}");
            _overlay.ShowError("Авто-режим: микрофон недоступен: " + error.Message);
            ScheduleHide(7000);
            return;
        }

        _autoSpeechStart = -1;
        _autoNoise = _config.AutoNoiseFloor > 0 ? _config.AutoNoiseFloor : 0.0015;
        _autoCalibrated = false;
        _autoPeak = 0;
        _autoPeakAt = DateTime.UtcNow;
        _autoCalibrationUntil = DateTime.UtcNow.AddSeconds(_config.AutoNoiseFloor > 0 ? 0.4 : 1.5);
        _vad.Start();
        Log.Write("auto mode: listening for voice");
    }

    private void StopAutoListen()
    {
        _vad.Stop();
        var wasRecording = _autoSpeechStart >= 0;
        _autoSpeechStart = -1;
        if (_recorder.IsRecording)
        {
            if (wasRecording)
            {
                _ = StopAndTranscribeAsync();
            }
            else
            {
                _recorder.Stop();
                _overlay.HidePanel();
            }
        }

        Log.Write("auto mode: stopped listening");
    }

    /// <summary>
    /// Voice activity detection: a short RMS level from the recorder drives a noise floor estimate,
    /// a take starts after <see cref="AppConfig.AutoMinSpeechMs"/> of speech and ends after
    /// <see cref="AppConfig.AutoSilenceMs"/> of silence.
    /// </summary>
    private void OnVadTick(object? sender, EventArgs e)
    {
        if (_config.RecordMode != "Auto" || _transcribing || _capturing || !_recorder.IsRecording)
        {
            return;
        }

        var level = _recorder.Level;
        var now = DateTime.UtcNow;

        if (now < _autoCalibrationUntil)
        {
            _autoNoise = _autoNoise * 0.85 + level * 0.15;
            return;
        }

        var threshold = _config.AutoVoiceThreshold > 0
            ? _config.AutoVoiceThreshold
            : Math.Max(_autoNoise * 4.0, 0.0035);
        if (!_autoCalibrated)
        {
            _autoCalibrated = true;
            _autoPeakAt = now;
            Log.Write($"auto: noise floor {_autoNoise:0.0000}, threshold {threshold:0.0000} (level now {level:0.0000})");
        }

        // Keep a short peak trace in the log: it tells whether the voice is below the threshold.
        if (level > _autoPeak)
        {
            _autoPeak = level;
        }

        if ((now - _autoPeakAt).TotalSeconds >= 2.0)
        {
            if (_autoPeak > 0.0015)
            {
                Log.Write($"auto: level peak {_autoPeak:0.0000} (threshold {threshold:0.0000})");
            }

            _autoPeak = 0;
            _autoPeakAt = now;
        }

        var voice = level > threshold;

        if (_autoSpeechStart < 0)
        {
            if (voice)
            {
                if (_autoSpeechSince == default)
                {
                    _autoSpeechSince = now;
                }

                if ((now - _autoSpeechSince).TotalMilliseconds >= _config.AutoMinSpeechMs)
                {
                    BeginAutoSegment(now);
                }
            }
            else
            {
                _autoSpeechSince = default;
                _autoNoise = Math.Min(0.03, _autoNoise * 0.98 + level * 0.02);
                if (_recorder.TotalBytes > 8_000_000)
                {
                    _recorder.TrimTo(2_000_000);
                }
            }

            return;
        }

        if (voice)
        {
            _autoLastVoice = now;
        }

        var silence = (now - _autoLastVoice).TotalMilliseconds;
        var segment = (now - _autoSegmentStart).TotalMilliseconds;
        // "no limit" still needs a hard ceiling so one endless take cannot eat all memory
        var takeLimitMs = _config.MaxRecordSeconds > 0 ? _config.MaxRecordSeconds * 1000.0 : 30 * 60 * 1000.0;
        if (segment >= takeLimitMs)
        {
            Log.Write("auto: take reached the length limit");
            FinishAutoSegment(definiteSilence: false);
        }
        else if (silence >= _config.AutoSilenceMs)
        {
            FinishAutoSegment(definiteSilence: true);
        }
    }

    private void BeginAutoSegment(DateTime now)
    {
        const int bytesPerSecond = 16000 * 2; // 16 kHz mono PCM16
        var preroll = (long)(bytesPerSecond * _config.AutoPreRollMs / 1000.0);
        _autoSpeechStart = Math.Max(0, _recorder.TotalBytes - preroll);
        _autoSegmentStart = now;
        _autoLastVoice = now;
        _tick.Start();
        _overlay.BeginRecording();
        Log.Write($"auto: speech detected, take starts at byte {_autoSpeechStart}");
    }

    private void FinishAutoSegment(bool definiteSilence)
    {
        var start = _autoSpeechStart;
        _autoSpeechStart = -1;
        _tick.Stop();
        if (start < 0)
        {
            return;
        }

        var end = _recorder.TotalBytes;
        if (definiteSilence)
        {
            end -= 16000 * 2 / 4; // drop the last 250 ms of silence from the take
        }

        var pcm = _recorder.CopyRange(start, end);
        _recorder.TrimTo(16000 * 2); // keep one second as the next pre-roll
        if (pcm is null || pcm.Length < 320)
        {
            _overlay.HidePanel();
            Log.Write("auto: take too short, ignored");
            return;
        }

        var seconds = pcm.Length / (16000.0 * 2);
        Log.Write($"auto: take finished ({seconds:0.00}s, {pcm.Length} bytes)");
        _ = TranscribeAsync(AudioRecorder.BuildWavFile(pcm));
    }

    private void AssignTrigger()
    {
        _capturing = true;
        try
        {
            using var dialog = new TriggerDialog(_keyboardHook, _mouseHook, _headset, allowRemove: false);
            if (dialog.ShowDialog() != DialogResult.OK || dialog.Result is null)
            {
                return;
            }

            var serialized = dialog.Result.Serialize();
            if (!_config.Triggers.Any(t => t.Equals(serialized, StringComparison.OrdinalIgnoreCase)))
            {
                _config.Triggers.Add(serialized);
                _config.Save();
            }

            ApplyTriggers();
            ShowBalloon("Кнопка назначена: " + dialog.Result.Describe());
        }
        finally
        {
            _capturing = false;
            RefreshMenu();
        }
    }

    private void RemoveTrigger(Trigger trigger)
    {
        _config.Triggers.RemoveAll(t => t.Equals(trigger.Serialize(), StringComparison.OrdinalIgnoreCase));
        _config.Save();
        ApplyTriggers();
        RefreshMenu();
        ShowBalloon("Убрано: " + trigger.Describe());
    }

    private void SetRecordLimit(int seconds)
    {
        _config.MaxRecordSeconds = seconds;
        _config.Save();
        ShowBalloon(seconds == 0
            ? "Лимит записи: без ограничений"
            : $"Лимит записи: {seconds / 60} мин");
        RefreshMenu();
    }

    private void RunCalibration()
    {
        var wasAuto = _config.RecordMode == "Auto";
        if (wasAuto)
        {
            _vad.Stop();
        }

        _capturing = true;
        try
        {
            using var dialog = new CalibrationDialog(_recorder, _config);
            dialog.ShowDialog();
            if (dialog.Applied)
            {
                _autoNoise = _config.AutoNoiseFloor > 0 ? _config.AutoNoiseFloor : _autoNoise;
                ShowBalloon($"Порог голоса: {_config.AutoVoiceThreshold:0.0000} (шум {_config.AutoNoiseFloor:0.0000})");
            }
        }
        catch (Exception error)
        {
            Log.Write($"calibration failed: {error.Message}");
            ShowBalloon("Калибровка не удалась: " + error.Message);
        }
        finally
        {
            _capturing = false;
            if (wasAuto)
            {
                if (!_recorder.IsRecording)
                {
                    try
                    {
                        _recorder.Start();
                    }
                    catch (Exception error)
                    {
                        Log.Write($"auto: cannot reopen the microphone: {error.Message}");
                    }
                }

                _autoSpeechStart = -1;
                _vad.Start();
            }

            RefreshMenu();
        }
    }

    private void OnKeyboardEvent(int virtualKey, uint modifiers, bool down)
    {
        if (_capturing)
        {
            return;
        }

        if (down)
        {
            // Auto-repeat fires key-down again while the key is held; it must not toggle twice.
            if (_activeKeyboardTrigger is not null)
            {
                return;
            }

            foreach (var trigger in _triggers)
            {
                if (trigger.Kind != TriggerKind.Keyboard || !Hotkey.TryParse(trigger.Key, 0, out var hotkey))
                {
                    continue;
                }

                if (!hotkey.Matches(modifiers, (uint)virtualKey))
                {
                    continue;
                }

                _activeKeyboardTrigger = hotkey;
                Raise(trigger, true);
                return;
            }

            return;
        }

        var active = _activeKeyboardTrigger;
        if (active is null)
        {
            return;
        }

        if (virtualKey != (int)active.VirtualKey && !IsModifierKey(virtualKey))
        {
            return;
        }

        _activeKeyboardTrigger = null;
        foreach (var trigger in _triggers)
        {
            if (trigger.Kind == TriggerKind.Keyboard && Hotkey.TryParse(trigger.Key, 0, out var hotkey) && hotkey.SameCombination(active))
            {
                Raise(trigger, false);
                return;
            }
        }
    }

    private void OnMouseEvent(string button, bool down)
    {
        if (_capturing)
        {
            return;
        }

        foreach (var trigger in _triggers)
        {
            if (trigger.Kind == TriggerKind.Mouse && trigger.MouseButton == button)
            {
                Raise(trigger, down);
                return;
            }
        }
    }

    private void OnHeadsetEvent(HidButtonSpec spec, bool pressed)
    {
        if (_capturing)
        {
            return;
        }

        if (pressed)
        {
            // The headset repeats the press bit for ~2 s; a second physical click inside that window
            // cannot be seen in HID at all. Debounce what we do see so a dirty report cannot flip twice.
            var now = DateTime.UtcNow;
            if ((now - _lastHeadsetPress).TotalMilliseconds < 150)
            {
                Log.Write("headset press debounced");
                return;
            }

            _lastHeadsetPress = now;
        }

        foreach (var trigger in _triggers)
        {
            if (trigger.Kind == TriggerKind.Hid && trigger.Hid is not null && trigger.Hid.Equals(spec))
            {
                Raise(trigger, pressed);
                return;
            }
        }
    }

    private void Raise(Trigger trigger, bool pressed)
    {
        Log.Write($"trigger {trigger.Describe()} {(pressed ? "down" : "up")}");
        if (_config.RecordMode == "Auto")
        {
            Log.Write("trigger ignored: auto mode records by voice");
            return;
        }

        // The headset only ever sends a fixed ~2 s impulse: there is no real "release", so in
        // push-to-talk it has to behave as a toggle or every take would be exactly two seconds.
        var pushToTalk = _config.RecordMode == "PushToTalk" && trigger.Kind != TriggerKind.Hid;
        if (_config.RecordMode == "PushToTalk" && trigger.Kind == TriggerKind.Hid && pressed)
        {
            Log.Write("headset button in push-to-talk mode: falling back to toggle");
        }

        OnUi(() =>
        {
            if (pushToTalk)
            {
                if (pressed)
                {
                    if (!_recorder.IsRecording && !_transcribing)
                    {
                        StartRecording();
                    }
                }
                else if (_recorder.IsRecording)
                {
                    _ = StopAndTranscribeAsync();
                }

                return;
            }

            if (pressed)
            {
                Toggle();
            }
        });
    }

    private void OnUi(Action action)
    {
        try
        {
            if (_overlay.InvokeRequired)
            {
                _overlay.BeginInvoke(action);
            }
            else
            {
                action();
            }
        }
        catch (Exception error)
        {
            Log.Write($"ui dispatch failed: {error.Message}");
        }
    }

    private static bool IsModifierKey(int virtualKey) =>
        virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C || virtualKey is >= 0xA0 and <= 0xA5;

    private static void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            Log.Write($"open '{path}' failed: {error.Message}");
        }
    }

    private void ShowBalloon(string text)
    {
        _tray.BalloonTipText = text;
        _tray.ShowBalloonTip(2500);
    }

    // ---------------------------------------------------------------------------------- dictation

    private void Toggle()
    {
        if (_recorder.IsRecording)
        {
            _ = StopAndTranscribeAsync();
            return;
        }
        if (_transcribing)
        {
            // The user pressed again while the previous take was still being decoded. Remember it and
            // start as soon as the transcription finishes instead of dropping the press.
            _pendingStart = true;
            Log.Write("press during transcription: recording will start when it finishes");
            ShowBalloon("Начну запись, как только закончится распознавание…");
            return;
        }
        StartRecording();
    }

    private void StartRecording()
    {
        try
        {
            _hideTimer.Stop();
            _overlay.BeginRecording();
            _recorder.Start();
            _tick.Start();
            if (!_serverRunning)
            {
                _ = EnsureServerAsync();
            }
        }
        catch (Exception error)
        {
            Log.Write($"start recording failed: {error.Message}");
            _overlay.ShowError(error.Message);
            ScheduleHide(6000);
        }
    }

    private bool _serverRunning;

    private async Task StopAndTranscribeAsync()
    {
        _tick.Stop();
        byte[]? wav;
        try
        {
            wav = _recorder.Stop();
        }
        catch (Exception error)
        {
            Log.Write($"stop recording failed: {error.Message}");
            _overlay.ShowError("Не удалось остановить запись: " + error.Message);
            ScheduleHide(6000);
            return;
        }

        if (wav is null)
        {
            _overlay.HidePanel();
            return;
        }

        await TranscribeAsync(wav);
    }

    /// <summary>Send one already captured WAV through the server, paste the text and update the overlay.</summary>
    private async Task TranscribeAsync(byte[] wav)
    {
        _transcribing = true;
        _overlay.BeginTranscribing();
        _overlay.UpdateRecording(0, TimeSpan.Zero);
        _request?.Cancel();
        _request = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        try
        {
            var result = await _asr.TranscribeAsync(wav, _config.Language, _request.Token);
            _lastText = result.Text;
            if (string.IsNullOrWhiteSpace(result.Text))
            {
                _overlay.ShowError("Речь не распознана — попробуйте ближе к микрофону");
                ScheduleHide(3500);
                Log.Write("empty transcript");
                return;
            }

            var pasted = false;
            if (_config.AutoPaste)
            {
                pasted = TextInjector.Paste(result.Text);
            }
            var detail = $"tinyasr · {result.AudioSeconds:0.0} c → {result.InferenceSeconds * 1000:0} мс" + (pasted ? " · вставлено" : "");
            _overlay.ShowResult(result.Text, detail);
            ScheduleHide(_config.OverlayHideDelayMs);
            Log.Write($"transcript: {result.Text}");
        }
        catch (OperationCanceledException)
        {
            _overlay.ShowError("Распознавание отменено");
            ScheduleHide(2500);
        }
        catch (Exception error)
        {
            Log.Write($"transcribe failed: {error.Message}");
            _overlay.ShowError(error.Message);
            ScheduleHide(7000);
        }
        finally
        {
            _transcribing = false;
            if (_pendingStart)
            {
                _pendingStart = false;
                Log.Write("starting the queued recording");
                StartRecording();
            }
        }
    }

    private void ScheduleHide(int milliseconds)
    {
        _hideTimer.Stop();
        _hideTimer.Interval = Math.Max(200, milliseconds);
        _hideTimer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_recorder.IsRecording)
        {
            _tick.Stop();
            return;
        }

        if (_config.RecordMode == "Auto")
        {
            if (_autoSpeechStart < 0)
            {
                _tick.Stop();
                return;
            }

            var takeSeconds = (_recorder.TotalBytes - _autoSpeechStart) / (16000.0 * 2);
            _overlay.UpdateRecording(_recorder.Level, TimeSpan.FromSeconds(takeSeconds));
            return;
        }

        _overlay.UpdateRecording(_recorder.Level, _recorder.Duration);
        if (_config.MaxRecordSeconds > 0 && _recorder.Duration.TotalSeconds >= _config.MaxRecordSeconds)
        {
            Log.Write($"recording reached the {_config.MaxRecordSeconds}s limit; stopping");
            _ = StopAndTranscribeAsync();
        }
    }

    // -------------------------------------------------------------------------------------- server

    private string ServerPath => string.IsNullOrWhiteSpace(_config.ServerExecutable)
        ? Path.Combine(AppContext.BaseDirectory, "tinyasr-server.exe")
        : _config.ServerExecutable;

    private async Task EnsureServerAsync()
    {
        if (await _asr.HealthAsync(CancellationToken.None))
        {
            _serverRunning = true;
            _tray.Visible = true;
            return;
        }
        _serverRunning = false;
        if (!_config.SuperviseServer)
        {
            return;
        }
        await StartServerAsync();
    }

    private async Task StartServerAsync()
    {
        if (await _asr.HealthAsync(CancellationToken.None))
        {
            _serverRunning = true;
            return;
        }
        var exe = ServerPath;
        if (!File.Exists(exe))
        {
            Log.Write($"server executable not found: {exe}");
            ShowBalloon("tinyasr-server.exe не найден: " + exe);
            return;
        }
        try
        {
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            start.ArgumentList.Add("--port");
            start.ArgumentList.Add(_config.Port.ToString());
            start.ArgumentList.Add("--threads");
            start.ArgumentList.Add(_config.ServerThreads.ToString());
            _server = Process.Start(start);
            Log.Write($"server started: {exe} (pid {_server?.Id})");
        }
        catch (Exception error)
        {
            Log.Write($"server start failed: {error.Message}");
            ShowBalloon("Не удалось запустить сервер: " + error.Message);
            return;
        }

        for (var attempt = 0; attempt < 60; attempt++)
        {
            await Task.Delay(200);
            if (await _asr.HealthAsync(CancellationToken.None))
            {
                _serverRunning = true;
                Log.Write("server is healthy");
                return;
            }
        }
        Log.Write("server did not answer /health within 12 s");
        ShowBalloon("Сервер не поднялся за 12 секунд — смотрите лог сервера");
    }

    // ---------------------------------------------------------------------------------------- exit

    protected override void ExitThreadCore()
    {
        Log.Write("client exiting");
        _hideTimer.Stop();
        _tick.Stop();
        _vad.Stop();
        try
        {
            _recorder.Dispose();
        }
        catch
        {
            // best effort
        }
        _headset.Dispose();
        _mouseHook.Dispose();
        _keyboardHook.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _overlay.Dispose();
        _asr.Dispose();
        base.ExitThreadCore();
    }

    private static Icon CreateIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var background = new SolidBrush(Color.FromArgb(16, 20, 24));
            using var rounded = RoundedRect(new Rectangle(0, 0, 32, 32), 8);
            graphics.FillPath(background, rounded);
            using var pen = new Pen(Color.FromArgb(76, 194, 255), 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            graphics.FillEllipse(new SolidBrush(Color.FromArgb(76, 194, 255)), 12.5f, 6.5f, 7, 11);
            graphics.DrawArc(pen, 8.5f, 10f, 15, 13, 0, 180);
            graphics.DrawLine(pen, 16, 23, 16, 27);
            graphics.DrawLine(pen, 12, 27, 20, 27);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var diameter = radius * 2;
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
