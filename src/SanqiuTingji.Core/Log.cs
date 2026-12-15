namespace SanqiuTingji;

/// Where the app keeps its files: %APPDATA%\SanqiuTingji (settings, key, meetings) and
/// %LOCALAPPDATA%\SanqiuTingji (models, debug log) by default, or a single user-chosen folder
/// configured via `%LOCALAPPDATA%\SanqiuTingji\data-root.json`.
public static class Paths
{
    public static readonly string DefaultRoaming = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SanqiuTingji");
    public static readonly string DefaultLocal = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SanqiuTingji");

    public static string Roaming { get; set; } = DefaultRoaming;
    public static string Local { get; set; } = DefaultLocal;

    public static string DataRootPointerFile => Path.Combine(DefaultLocal, "data-root.json");

    public static bool IsCustomDataRoot =>
        !PathsEqual(Roaming, DefaultRoaming) || !PathsEqual(Local, DefaultLocal);

    public static void ApplyDataRoot(string? customRoot)
    {
        if (string.IsNullOrWhiteSpace(customRoot))
        {
            Roaming = DefaultRoaming;
            Local = DefaultLocal;
            return;
        }
        var full = Path.GetFullPath(customRoot.Trim());
        Roaming = full;
        Local = full;
    }

    internal static bool PathsEqual(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    public static string Sessions => Path.Combine(Roaming, "Sessions");
    public static string Models => Path.Combine(Local, "models");
    public static string DebugLog => Path.Combine(Local, "debug.log");
    /// A meeting's audio, kept only until the after-meeting check of who said what has run.
    public static string Recordings => Path.Combine(Local, "recordings");
}

/// Debug log: timings, states and failures. Never transcript text, translations or the key.
public static class Log
{
    private static readonly object Gate = new();
    public static Action<string>? Echo;

    public static void Debug(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
        Echo?.Invoke(line);
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Paths.Local);
                var info = new FileInfo(Paths.DebugLog);
                // Keep it small: start over past 5 MB.
                if (info.Exists && info.Length > 5_000_000) info.Delete();
                File.AppendAllText(Paths.DebugLog, line + Environment.NewLine);
            }
            catch { /* logging must never break the app */ }
        }
    }
}
