using System.Drawing.Drawing2D;

namespace TinyDictate;

internal enum OverlayState
{
    Hidden,
    Recording,
    Transcribing,
    Result,
    Error,
}

/// <summary>
/// The small always-on-top window that tells the user dictation is running: a pulsing dot plus a level
/// meter while recording, moving dots while the transcript is decoded, then the text (or the error).
/// It never takes the focus, never appears in the taskbar and never shows in Alt+Tab.
/// </summary>
internal sealed class OverlayForm : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopmost = 0x00000008;
    private const int SwpNoActivate = 0x0010;
    private const int SwpShowWindow = 0x0040;

    private OverlayState _state = OverlayState.Hidden;
    private string _detail = "";
    private string _message = "";
    private float _scale = 1f;
    private float _level;
    private TimeSpan _duration;
    private float _phase;
    private readonly System.Windows.Forms.Timer _animation;

    public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(17, 22, 28);
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);

        _animation = new System.Windows.Forms.Timer { Interval = 33 };
        _animation.Tick += (_, _) =>
        {
            _phase += 0.05f;
            Invalidate();
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopmost;
            return parameters;
        }
    }

    public IntPtr HandleForHotkeys => Handle;

    /// <summary>Raised when one of the registered global hotkeys is pressed.</summary>
    public event Action? HotkeyPressed;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == Hotkey.WmHotkey)
        {
            try
            {
                HotkeyPressed?.Invoke();
            }
            catch (Exception error)
            {
                Log.Write($"hotkey handler failed: {error.Message}");
            }
            return;
        }
        base.WndProc(ref message);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _scale = DeviceDpi / 96f;
        ApplySize();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ApplyRoundRegion();
    }

    private void ApplySize()
    {
        var width = (int)Math.Round(440 * _scale);
        var height = (int)Math.Round(84 * _scale);
        Size = new Size(width, height);
        Reposition();
        ApplyRoundRegion();
    }

    public void Reposition()
    {
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var area = screen.WorkingArea;
        var width = (int)Math.Round(440 * _scale);
        var height = (int)Math.Round(84 * _scale);
        var left = area.Left + (area.Width - width) / 2;
        var top = area.Bottom - height - (int)Math.Round(28 * _scale);
        Location = new Point(left, top);
    }

    private void ApplyRoundRegion()
    {
        if (Width <= 0 || Height <= 0)
        {
            return;
        }
        var radius = (int)Math.Round(16 * _scale);
        using var path = RoundedRect(new Rectangle(0, 0, Width, Height), radius);
        Region = new Region(path);
    }

    public void BeginRecording()
    {
        _state = OverlayState.Recording;
        _message = "";
        _detail = "";
        _level = 0;
        _duration = TimeSpan.Zero;
        ShowPanel();
    }

    public void UpdateRecording(float level, TimeSpan duration)
    {
        _level = Math.Clamp(level * 4.5f, 0f, 1f);
        _duration = duration;
    }

    public void BeginTranscribing()
    {
        _state = OverlayState.Transcribing;
        _message = "";
        _detail = "";
        Invalidate();
    }

    public void ShowResult(string text, string detail)
    {
        _state = OverlayState.Result;
        _message = text;
        _detail = detail;
        Invalidate();
    }

    public void ShowError(string text)
    {
        _state = OverlayState.Error;
        _message = text;
        _detail = "";
        Invalidate();
    }

    private void ShowPanel()
    {
        if (!Visible)
        {
            Show();
        }
        SetWindowPos(Handle, (IntPtr)(-1), Location.X, Location.Y, Width, Height, SwpNoActivate | SwpShowWindow);
        _animation.Start();
        Invalidate();
    }

    public void HidePanel()
    {
        _animation.Stop();
        _state = OverlayState.Hidden;
        Hide();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        using var background = new SolidBrush(Color.FromArgb(17, 22, 28));
        using var border = new Pen(Color.FromArgb(44, 58, 72), Math.Max(1f, _scale));
        using var path = RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), (int)Math.Round(16 * _scale));
        g.FillPath(background, path);
        g.DrawPath(border, path);

        var accent = _state switch
        {
            OverlayState.Recording => Color.FromArgb(248, 81, 73),
            OverlayState.Transcribing => Color.FromArgb(76, 194, 255),
            OverlayState.Result => Color.FromArgb(74, 205, 128),
            OverlayState.Error => Color.FromArgb(242, 168, 74),
            _ => Color.FromArgb(120, 140, 160),
        };

        var padding = 20 * _scale;
        var dotRadius = 6 * _scale;
        var centerY = Height / 2f;
        var pulse = _state == OverlayState.Recording ? (float)(0.65 + 0.35 * Math.Sin(_phase * 3.2)) : 1f;
        var dotCenter = new PointF(padding + dotRadius, centerY);

        using (var halo = new SolidBrush(Color.FromArgb((int)(60 * pulse), accent)))
        {
            g.FillEllipse(halo, dotCenter.X - dotRadius * 2.2f, dotCenter.Y - dotRadius * 2.2f, dotRadius * 4.4f, dotRadius * 4.4f);
        }
        using (var dot = new SolidBrush(accent))
        {
            g.FillEllipse(dot, dotCenter.X - dotRadius, dotCenter.Y - dotRadius, dotRadius * 2, dotRadius * 2);
        }

        var textLeft = dotCenter.X + dotRadius * 3.1f;
        var textWidth = Width - textLeft - padding;

        using var titleFont = new Font("Segoe UI", 12.5f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var detailFont = new Font("Segoe UI", 10.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var titleBrush = new SolidBrush(Color.FromArgb(232, 240, 248));
        using var detailBrush = new SolidBrush(Color.FromArgb(140, 160, 180));

        switch (_state)
        {
            case OverlayState.Recording:
            {
                var lines = 5;
                var barWidth = 3.4f * _scale;
                var gap = 3.2f * _scale;
                var levelArea = new RectangleF(textLeft, centerY - 12 * _scale, lines * barWidth + (lines - 1) * gap, 24 * _scale);
                DrawMeter(g, levelArea, accent, barWidth, gap, lines);
                var textRect = new RectangleF(levelArea.Right + 12 * _scale, 0, Math.Max(10, Width - levelArea.Right - 12 * _scale - padding), Height);
                g.DrawString("Запись  " + FormatDuration(_duration), titleFont, titleBrush, textRect,
                    new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
                break;
            }
            case OverlayState.Transcribing:
            {
                DrawDots(g, new RectangleF(textLeft, centerY - 12 * _scale, 60 * _scale, 24 * _scale), accent);
                var textRect = new RectangleF(textLeft + 62 * _scale, 0, Math.Max(10, Width - textLeft - 62 * _scale - padding), Height);
                g.DrawString("Распознаю речь…", titleFont, titleBrush, textRect,
                    new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
                break;
            }
            case OverlayState.Result:
            {
                var titleRect = new RectangleF(textLeft, 12 * _scale, textWidth, 30 * _scale);
                g.DrawString(_message, titleFont, titleBrush, titleRect,
                    new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
                var detailRect = new RectangleF(textLeft, 44 * _scale, textWidth, 22 * _scale);
                g.DrawString(string.IsNullOrEmpty(_detail) ? "Готово · текст вставлен" : _detail, detailFont, detailBrush, detailRect,
                    new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
                break;
            }
            case OverlayState.Error:
            {
                var titleRect = new RectangleF(textLeft, 10 * _scale, textWidth, 34 * _scale);
                g.DrawString("Не удалось", titleFont, titleBrush, titleRect);
                var detailRect = new RectangleF(textLeft, 42 * _scale, textWidth, 26 * _scale);
                g.DrawString(_message, detailFont, detailBrush, detailRect,
                    new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
                break;
            }
        }
    }

    private void DrawMeter(Graphics g, RectangleF area, Color color, float barWidth, float gap, int bars)
    {
        using var brush = new SolidBrush(color);
        var maxHeight = area.Height;
        for (var i = 0; i < bars; i++)
        {
            var local = (_level * bars * 1.15f - i * 0.75f);
            var height = Math.Clamp(local, 0.12f, 1f) * maxHeight;
            var x = area.X + i * (barWidth + gap);
            var y = area.Y + (maxHeight - height) / 2f;
            g.FillRectangle(brush, x, y, barWidth, height);
        }
    }

    private void DrawDots(Graphics g, RectangleF area, Color color)
    {
        using var brush = new SolidBrush(color);
        var radius = 4.2f * _scale;
        for (var i = 0; i < 3; i++)
        {
            var wave = (float)((Math.Sin(_phase * 3.2 - i * 0.9) + 1) / 2);
            var alpha = (int)(70 + 185 * wave);
            using var local = new SolidBrush(Color.FromArgb(alpha, color));
            var x = area.X + i * radius * 3.4f;
            g.FillEllipse(local, x, area.Y + area.Height / 2f - radius, radius * 2, radius * 2);
        }
    }

    public static string FormatDuration(TimeSpan value) => $"{(int)value.TotalMinutes}:{value.Seconds:00}";

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Max(1, radius * 2);
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, int flags);
}
