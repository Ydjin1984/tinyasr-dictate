using System.Drawing;

namespace TinyDictate;

/// <summary>
/// Two-step microphone calibration for the voice-activity mode: first it measures the noise floor in
/// silence, then the level of a spoken phrase, and derives a threshold between the two.
/// </summary>
internal sealed class CalibrationDialog : Form
{
    private const int SilenceMs = 3000;
    private const int SpeechMs = 3000;
    private const double MeterScale = 0.2; // bar is full at RMS 0.2

    private enum Phase
    {
        Silence,
        Speech,
        Done,
    }

    private readonly AudioRecorder _recorder;
    private readonly AppConfig _config;
    private readonly Label _stage;
    private readonly Label _hint;
    private readonly Panel _meterBack;
    private readonly Panel _meterFill;
    private readonly Label _meterText;
    private readonly Button _save;
    private readonly Button _cancel;
    private readonly System.Windows.Forms.Timer _timer;

    private Phase _phase = Phase.Silence;
    private DateTime _phaseStart;
    private double _noiseSum;
    private int _noiseCount;
    private double _noisePeak;
    private double _speechSum;
    private int _speechCount;
    private double _speechPeak;
    private bool _startedRecorder;
    private double _noise;
    private double _voice;
    private double _threshold;

    public bool Applied { get; private set; }

    public CalibrationDialog(AudioRecorder recorder, AppConfig config)
    {
        _recorder = recorder;
        _config = config;

        Text = "TinyDictate — калибровка микрофона";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ClientSize = new Size(470, 300);
        BackColor = Color.FromArgb(22, 27, 34);
        ForeColor = Color.FromArgb(226, 232, 240);
        Font = new Font("Segoe UI", 9f);

        _stage = new Label
        {
            Text = "Шаг 1 из 2 — тишина",
            Font = new Font("Segoe UI Semibold", 13f),
            ForeColor = Color.FromArgb(124, 214, 255),
            AutoSize = false,
            Bounds = new Rectangle(20, 16, 430, 30),
        };

        _hint = new Label
        {
            Text = "Молчите 3 секунды: программа запомнит уровень шума.",
            ForeColor = Color.FromArgb(148, 163, 184),
            AutoSize = false,
            Bounds = new Rectangle(20, 50, 430, 40),
        };

        _meterBack = new Panel
        {
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(20, 100, 430, 18),
        };

        _meterFill = new Panel
        {
            BackColor = Color.FromArgb(76, 194, 255),
            Bounds = new Rectangle(0, 0, 0, 18),
        };
        _meterBack.Controls.Add(_meterFill);

        _meterText = new Label
        {
            Text = "",
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Consolas", 9f),
            AutoSize = false,
            Bounds = new Rectangle(20, 124, 430, 22),
        };

        _save = new Button
        {
            Text = "Сохранить порог",
            Enabled = false,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(226, 232, 240),
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(330, 258, 120, 30),
        };
        _save.FlatAppearance.BorderColor = Color.FromArgb(64, 74, 90);
        _save.Click += (_, _) =>
        {
            _config.AutoVoiceThreshold = _threshold;
            _config.AutoNoiseFloor = _noise;
            _config.Save();
            Applied = true;
            Log.Write($"calibration saved: noise {_noise:0.0000}, voice {_voice:0.0000}, threshold {_threshold:0.0000}");
            Close();
        };

        _cancel = new Button
        {
            Text = "Отмена",
            DialogResult = DialogResult.Cancel,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(226, 232, 240),
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(236, 258, 84, 30),
        };
        _cancel.FlatAppearance.BorderColor = Color.FromArgb(64, 74, 90);

        Controls.Add(_stage);
        Controls.Add(_hint);
        Controls.Add(_meterBack);
        Controls.Add(_meterText);
        Controls.Add(_save);
        Controls.Add(_cancel);
        CancelButton = _cancel;

        _timer = new System.Windows.Forms.Timer { Interval = 50 };
        _timer.Tick += OnTick;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            if (!_recorder.IsRecording)
            {
                _recorder.Start();
                _startedRecorder = true;
            }
        }
        catch (Exception error)
        {
            Log.Write($"calibration: microphone failed: {error.Message}");
            _stage.Text = "Микрофон недоступен";
            _hint.Text = error.Message;
            return;
        }

        _phase = Phase.Silence;
        _phaseStart = DateTime.UtcNow;
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        if (_startedRecorder && _recorder.IsRecording)
        {
            try
            {
                _recorder.Stop();
            }
            catch
            {
                // best effort
            }
        }

        base.OnFormClosed(e);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var level = _recorder.Level;
        var now = DateTime.UtcNow;
        var elapsed = (now - _phaseStart).TotalMilliseconds;

        var filled = (int)(_meterBack.Width * Math.Clamp(level / MeterScale, 0, 1));
        _meterFill.Width = filled;
        _meterText.Text = $"уровень {level:0.0000}   порог {_config.AutoVoiceThreshold:0.0000}";

        switch (_phase)
        {
            case Phase.Silence:
            {
                _noiseSum += level;
                _noiseCount++;
                _noisePeak = Math.Max(_noisePeak, level);
                var left = Math.Max(0, (SilenceMs - elapsed) / 1000.0);
                _hint.Text = $"Молчите {left:0.0} с — запоминаю уровень шума.";
                if (elapsed >= SilenceMs)
                {
                    _phase = Phase.Speech;
                    _phaseStart = now;
                    _stage.Text = "Шаг 2 из 2 — речь";
                }

                break;
            }

            case Phase.Speech:
            {
                _speechSum += level;
                _speechCount++;
                _speechPeak = Math.Max(_speechPeak, level);
                var left = Math.Max(0, (SpeechMs - elapsed) / 1000.0);
                _hint.Text = $"Скажите любую фразу, не спеша — {left:0.0} с.";
                if (elapsed >= SpeechMs)
                {
                    Complete();
                }

                break;
            }
        }
    }

    private void Complete()
    {
        _timer.Stop();
        _phase = Phase.Done;

        _noise = _noiseCount > 0 ? _noiseSum / _noiseCount : 0.0004;
        _voice = _speechPeak;

        if (_voice < Math.Max(_noise * 1.6, 0.002))
        {
            _stage.Text = "Не получилось";
            _hint.Text = $"Речь почти не громче шума (шум {_noise:0.0000}, пик речи {_voice:0.0000}). " +
                         "Подойди ближе к микрофону и повтори калибровку.";
            _save.Enabled = false;
            Log.Write($"calibration failed: noise {_noise:0.0000}, voice {_voice:0.0000}");
            return;
        }

        // A third of the way from the noise floor to the loudest phrase: quiet speech still passes,
        // background noise does not.
        _threshold = Math.Clamp(_noise + (_voice - _noise) * 0.30, Math.Max(_noise * 2.0, 0.0012), _voice * 0.7);
        _threshold = Math.Round(_threshold, 4);
        _stage.Text = "Готово";
        _hint.Text = $"шум {_noise:0.0000} · речь {_voice:0.0000} · порог {_threshold:0.0000}";
        _save.Enabled = true;
    }
}
