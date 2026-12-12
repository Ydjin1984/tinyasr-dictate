using System.Drawing;

namespace TinyDictate;

/// <summary>
/// "Press a button" dialog: recognises a keyboard combination, a mouse side/middle button or a headset
/// button, shows what was captured, and only closes when the user confirms with ОК or Enter.
/// </summary>
internal sealed class TriggerDialog : Form
{
    private readonly KeyboardHook _keyboard;
    private readonly MouseHook _mouse;
    private readonly HeadsetListener _headset;
    private readonly Label _title;
    private readonly Label _hint;
    private readonly Label _preview;
    private readonly Button _ok;
    private readonly Button _cancel;
    private readonly Button _remove;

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
        ClientSize = new Size(500, 230);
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
            Bounds = new Rectangle(20, 16, 460, 30),
        };

        _hint = new Label
        {
            Text = "Подойдёт клавиша (лучше с Ctrl/Alt/Shift или F-клавиша), средняя/боковая кнопка мыши\n" +
                   "или кнопка гарнитуры. Окно закроется только по кнопке «ОК» или Enter, Esc — отмена.",
            ForeColor = Color.FromArgb(148, 163, 184),
            AutoSize = false,
            Bounds = new Rectangle(20, 50, 460, 40),
        };

        _preview = new Label
        {
            Text = "…",
            Font = new Font("Consolas", 10f),
            ForeColor = Color.FromArgb(250, 204, 21),
            AutoSize = false,
            Bounds = new Rectangle(20, 98, 460, 60),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        _ok = new Button
        {
            Text = "ОК",
            Enabled = false,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(226, 232, 240),
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(270, 180, 90, 30),
        };
        _ok.FlatAppearance.BorderColor = Color.FromArgb(64, 74, 90);
        _ok.Click += (_, _) => Confirm();

        _cancel = new Button
        {
            Text = "Отмена",
            DialogResult = DialogResult.Cancel,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(226, 232, 240),
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(380, 180, 100, 30),
        };
        _cancel.FlatAppearance.BorderColor = Color.FromArgb(64, 74, 90);

        _remove = new Button
        {
            Text = "Убрать эту привязку",
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(252, 165, 165),
            BackColor = Color.FromArgb(40, 48, 60),
            Bounds = new Rectangle(20, 180, 170, 30),
            Visible = allowRemove,
        };
        _remove.FlatAppearance.BorderColor = Color.FromArgb(64, 74, 90);
        _remove.Click += (_, _) =>
        {
            RemoveRequested = true;
            DialogResult = DialogResult.OK;
            Close();
        };

        Controls.Add(_title);
        Controls.Add(_hint);
        Controls.Add(_preview);
        Controls.Add(_ok);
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
        if (!down)
        {
            return;
        }

        // Escape always cancels; Enter confirms once something was captured.
        if (virtualKey == 0x1B && modifiers == 0)
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }

        if (virtualKey == 0x0D && modifiers == 0 && Result is not null)
        {
            Confirm();
            return;
        }

        // Bare modifiers are not a combination by themselves.
        if (IsModifierKey(virtualKey))
        {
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
        if (down)
        {
            Accept(new Trigger { Kind = TriggerKind.Mouse, MouseButton = button });
        }
    }

    private void OnHeadset(HidButtonSpec spec, bool pressed)
    {
        if (pressed)
        {
            Accept(new Trigger { Kind = TriggerKind.Hid, Hid = spec });
        }
    }

    /// <summary>Shows the captured button and waits for ОК; a later press simply replaces it.</summary>
    private void Accept(Trigger trigger)
    {
        if (InvokeRequired)
        {
            BeginInvoke((Action)(() => Accept(trigger)));
            return;
        }

        Result = trigger;
        _preview.Text = "выбрано: " + trigger.Describe();
        _hint.Text = "Нажми «ОК» или Enter, чтобы сохранить. Другая кнопка заменит выбор, Esc — отмена.";
        _ok.Enabled = true;
        _ok.Focus();
        Log.Write($"trigger captured: {trigger.Serialize()} ({trigger.Describe()})");
    }

    private void Confirm()
    {
        if (Result is null)
        {
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private void Show(string text)
    {
        _preview.Text = text;
    }

    private static bool IsModifierKey(int virtualKey) =>
        virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C || virtualKey is >= 0xA0 and <= 0xA5;
}
