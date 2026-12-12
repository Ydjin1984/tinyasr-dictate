using System.Text.Json;
using System.Text.Json.Serialization;

namespace TinyDictate;

/// <summary>What the client reads from <c>TinyDictate.json</c> next to the executable.</summary>
internal sealed class AppConfig
{
    public int Port { get; set; } = 8981;
    public string Language { get; set; } = "ru";
    /// <summary>Global shortcuts that start/stop recording, e.g. "Ctrl+R", "Ctrl+Numpad0".</summary>
    public List<string> Hotkeys { get; set; } = ["Ctrl+R", "Ctrl+Numpad0"];
    /// <summary>
    /// Every button that starts or stops a recording. One entry per button:
    /// "key:Ctrl+R", "mouse:XButton1" or "hid:0B0E:0300:0B:0005:2:0:0".
    /// </summary>
    public List<string> Triggers { get; set; } = [];
    /// <summary>
    /// "Toggle" - press once to start, press again to stop and transcribe.
    /// "PushToTalk" - hold to record, release to transcribe.
    /// "Auto" - record by itself while it hears speech (voice activity detection).
    /// </summary>
    public string RecordMode { get; set; } = "Toggle";
    /// <summary>Auto mode: how much silence ends a take.</summary>
    public int AutoSilenceMs { get; set; } = 1200;
    /// <summary>Auto mode: how long the voice must last before recording starts (anti-click).</summary>
    public int AutoMinSpeechMs { get; set; } = 250;
    /// <summary>Auto mode: fixed RMS threshold; 0 means "measure the noise floor and adapt".</summary>
    public double AutoVoiceThreshold { get; set; } = 0;
    /// <summary>Auto mode: measured noise floor saved by the calibration dialog; 0 means "unknown".</summary>
    public double AutoNoiseFloor { get; set; } = 0;
    /// <summary>Auto mode: audio kept before the detected speech, so the first word is not cut.</summary>
    public int AutoPreRollMs { get; set; } = 500;
    /// <summary>Paste the transcript into the focused window (Ctrl+V through the clipboard).</summary>
    public bool AutoPaste { get; set; } = true;
    /// <summary>Show the small always-on-top overlay while recording and transcribing.</summary>
    public bool ShowOverlay { get; set; } = true;
    /// <summary>Safety stop: a recording longer than this is cut off. 0 means "no limit".</summary>
    public int MaxRecordSeconds { get; set; } = 120;
    /// <summary>Hide the overlay this many milliseconds after a successful paste.</summary>
    public int OverlayHideDelayMs { get; set; } = 1800;
    /// <summary>Start the server and this client with Windows (HKCU Run).</summary>
    public bool Autostart { get; set; } = true;
    /// <summary>Path to tinyasr-server.exe; empty means the default install location.</summary>
    public string ServerExecutable { get; set; } = "";
    /// <summary>Keep the server process alive from the client (start it when it is not answering).</summary>
    public bool SuperviseServer { get; set; } = true;
    /// <summary>Worker threads the supervised server is started with.</summary>
    public int ServerThreads { get; set; } = 8;

    [JsonIgnore]
    public string FilePath { get; private set; } = "";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AppConfig Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TinyDictate.json");
        AppConfig config;
        try
        {
            if (File.Exists(path))
            {
                config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path)) ?? new AppConfig();
            }
            else
            {
                config = new AppConfig();
            }
        }
        catch (Exception error)
        {
            Log.Write($"config read failed, using defaults: {error.Message}");
            config = new AppConfig();
        }

        config.FilePath = path;
        if (!File.Exists(path))
        {
            config.Save();
        }
        if (config.Hotkeys.Count == 0)
        {
            config.Hotkeys = ["Ctrl+R", "Ctrl+Numpad0"];
        }
        // Older config files only know "Hotkeys"; migrate them into the trigger list once.
        if (config.Triggers.Count == 0)
        {
            config.Triggers = config.Hotkeys.Select(h => "key:" + h).ToList();
        }
        if (string.IsNullOrWhiteSpace(config.RecordMode) ||
            (config.RecordMode != "Toggle" && config.RecordMode != "PushToTalk" && config.RecordMode != "Auto"))
        {
            config.RecordMode = "Toggle";
        }
        if (config.AutoSilenceMs < 300)
        {
            config.AutoSilenceMs = 1200;
        }
        if (config.AutoPreRollMs < 0 || config.AutoPreRollMs > 3000)
        {
            config.AutoPreRollMs = 500;
        }
        if (config.AutoMinSpeechMs < 50 || config.AutoMinSpeechMs > 3000)
        {
            config.AutoMinSpeechMs = 250;
        }
        return config;
    }

    public void Save()
    {
        try
        {
            // Keep the legacy list in sync so older builds (and the tray tooltip) still see the keys.
            Hotkeys = Triggers
                .Where(t => t.StartsWith("key:", StringComparison.OrdinalIgnoreCase))
                .Select(t => t[4..])
                .ToList();
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, WriteOptions));
        }
        catch (Exception error)
        {
            Log.Write($"config write failed: {error.Message}");
        }
    }
}
