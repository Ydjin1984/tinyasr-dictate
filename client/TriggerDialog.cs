using System.Drawing;

namespace TinyDictate;

/// <summary>
/// "Press a button" dialog: recognises a keyboard combination, a mouse side/middle button or a headset
/// button, then reports it as a <see cref="Trigger"/>.
/// </summary>
internal sealed class TriggerDialog : Form
{
    private readonly KeyboardHook _keyboard;
    private readonly MouseHook _mouse;
    private readonly HeadsetListener _headset;
    private readonly Label _title;
    private readonly Label _hint;
    private readonly Label _preview;
    private readonly Button _cancel;
    private readonly Button _remove;
    private bool _done;

    public Trigger? Result { get; private set; }
    public bool RemoveRequested { get; private set; }

    public TriggerDialog(KeyboardHook keyboard, MouseHook mouse, HeadsetListener headset, bool allowRemove)
    {
        _keyboard = keyboard;
        _mouse = mouse;
        _headset = headset;

        Text = "TinyDictate — назначение кнопки";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ClientSize = new Size(470, 200);
        BackColor = Color.FromArgb(22, 27, 34);
        ForeColor = Color.FromArgb(226, 232, 240);
        Font = new Font("Segoe UI", 9f);
        KeyPreview = true;

        _title = new Label
        {
            Text = "Нажми кнопку",
            Font = new Font("Segoe UI Semibold", 13f),
            ForeColor = Color.FromArgb(124, 214, 255),
            AutoSize = false,
            Bounds = new Rectangle(20, 16, 430, 30),
        };

        _hint = new Label
        {
            Text = "Подойдёт клавиша (лучше с Ctrl/Alt/Shift или F-клавиша), средняя/боковая кнопка мыши\nили кнопка гарнитуры. Esc — отмена.",
            ForeColor = Color.FromArgb(148, 163, 184),
            AutoSize = false,
            Bounds = new Rectangle(20, 50, 430, 40),
        };

        _preview = new Label
        {
            Text = "…",
            Font = new Font("Consolas", 10f),
            ForeColor = Color.FromArgb(250, 204, 21),
            AutoSize = false,
            Bounds = new Rectangle(20, 96, 430, 46),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        _cancel = new Button
        {
            Text = "Отмена",
            DialogResult = DialogResult.Cancel,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(226, 232, 240),
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(370, 156, 84, 30),
        };
        _cancel.FlatAppearance.BorderColor = Color.FromArgb(64, 74, 90);

        _remove = new Button
        {
            Text = "Убрать эту привязку",
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(252, 165, 165),
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(20, 156, 170, 30),
            Visible = allowRemove,
        };
        _remove.FlatAppearance.BorderColor = Color.FromArgb(64, 74, 90);
        _remove.Click += (_, _) =>
        {
            RemoveRequested = true;
            _done = true;
            DialogResult = DialogResult.OK;
            Close();
        };

        Controls.Add(_title);
        Controls.Add(_hint);
        Controls.Add(_preview);
        Controls.Add(_cancel);
        Controls.Add(_remove);
        CancelButton = _cancel;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _keyboard.Key += OnKey;
        _mouse.Button += OnMouse;
        _headset.Changed += OnHeadset;
        Activate();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _keyboard.Key -= OnKey;
        _mouse.Button -= OnMouse;
        _headset.Changed -= OnHeadset;
        base.OnFormClosed(e);
    }

    private void OnKey(int virtualKey, uint modifiers, bool down)
    {
        if (!down || _done)
        {
            return;
        }

        if (virtualKey == 0x1B && modifiers == 0)
        {
            Cancel();
            return;
        }

        if (modifiers == 0 && !KeyboardHook.IsSafeWithoutModifiers(virtualKey))
        {
            Show("нужна F-клавиша, Insert/End/PgUp или модификатор (Ctrl/Alt/Shift/Win) — иначе кнопка украдёт обычный ввод");
            return;
        }

        Accept(new Trigger { Kind = TriggerKind.Keyboard, Key = Hotkey.Describe(modifiers, (uint)virtualKey) });
    }

    private void OnMouse(string button, bool down)
    {
        if (!down || _done)
        {
            return;
        }

        Accept(new Trigger { Kind = TriggerKind.Mouse, MouseButton = button });
    }

    private void OnHeadset(HidButtonSpec spec, bool pressed)
    {
        if (!pressed || _done)
        {
            return;
        }

        Accept(new Trigger { Kind = TriggerKind.Hid, Hid = spec });
    }

    private void Accept(Trigger trigger)
    {
        if (_done)
        {
            return;
        }

        _done = true;
        Result = trigger;
        _preview.Text = trigger.Describe();
        Log.Write($"trigger captured: {trigger.Serialize()} ({trigger.Describe()})");
        BeginInvoke((MethodInvoker)(() =>
        {
            DialogResult = DialogResult.OK;
            Close();
        }));
    }

    private void Show(string text)
    {
        try
        {
            BeginInvoke((MethodInvoker)(() => _preview.Text = text));
        }
        catch
        {
            // dialog already gone
        }
    }

    private void Cancel()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        BeginInvoke((MethodInvoker)(() =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }));
    }
}
