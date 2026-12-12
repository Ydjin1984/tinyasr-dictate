namespace TinyDictate;

/// <summary>Plain append-only log next to the rest of the tinyasr-dictate state.</summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static string Directory
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "tinyasr-dictate", "logs");
        }
    }

    public static string FilePath => Path.Combine(Directory, "client.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 512 * 1024)
                {
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // logging must never break dictation
        }
    }
}
