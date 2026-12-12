using Microsoft.Win32;

namespace TinyDictate;

/// <summary>HKCU\...\Run entries for the client and the ASR server, so both come up with the user session.</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ClientValue = "TinyDictate";
    public const string ServerValue = "TinyASRServer";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        return key?.GetValue(ClientValue) is string value && value.Length > 0;
    }

    public static void Enable(string serverExecutable, int port, int threads)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            key.SetValue(ClientValue, $"\"{Application.ExecutablePath}\"", RegistryValueKind.String);
            if (!string.IsNullOrWhiteSpace(serverExecutable) && File.Exists(serverExecutable))
            {
                key.SetValue(
                    ServerValue,
                    $"\"{serverExecutable}\" --port {port} --threads {threads}",
                    RegistryValueKind.String);
            }
            Log.Write($"autostart enabled: {Application.ExecutablePath}");
        }
        catch (Exception error)
        {
            Log.Write($"autostart enable failed: {error.Message}");
        }
    }

    public static void Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ClientValue, throwOnMissingValue: false);
            key?.DeleteValue(ServerValue, throwOnMissingValue: false);
            Log.Write("autostart disabled");
        }
        catch (Exception error)
        {
            Log.Write($"autostart disable failed: {error.Message}");
        }
    }

    /// <summary>Re-point the Run entries on every start so moved executables keep working.</summary>
    public static void ApplyIfSelected(AppConfig config)
    {
        if (!config.Autostart)
        {
            return;
        }
        var server = string.IsNullOrWhiteSpace(config.ServerExecutable)
            ? Path.Combine(AppContext.BaseDirectory, "tinyasr-server.exe")
            : config.ServerExecutable;
        Enable(server, config.Port, config.ServerThreads);
    }
}
