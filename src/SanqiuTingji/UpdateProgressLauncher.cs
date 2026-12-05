using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace SanqiuTingji.App;

/// Launches a tiny standalone updating-progress window from %TEMP% so Velopack can replace files in
/// `current/` silently (no legacy Windows blue-"i" TaskDialog) without holding any file locks, while
/// keeping SanqiuTingji's own icon in both the popup and the taskbar.
public static class UpdateProgressLauncher
{
    public const string ResourceName = "SanqiuTingji.Updating.exe";
    public const string ReadyEventName = @"Local\SanqiuTingji.update-ready";

    private static string TempRoot => Path.Combine(Path.GetTempPath(), "SanqiuTingji-update-ui");

    /// Extracts the embedded updating-host executable into `targetDirectory` and returns its path,
    /// or null if the resource is unavailable.
    public static string? ExtractHost(string targetDirectory)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        if (stream == null) return null;
        Directory.CreateDirectory(targetDirectory);
        var exePath = Path.Combine(targetDirectory, ResourceName);
        using var fs = new FileStream(exePath, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.CopyTo(fs);
        return exePath;
    }

    /// Starts the branded updating window outside the install directory and waits briefly for it to appear.
    /// Returns false on any error so callers fall back cleanly to silent installation.
    public static bool TryLaunch(string? targetVersion, string language, string? installDir, int waitShownMs = 1200)
    {
        try
        {
            var runDir = Path.Combine(TempRoot, Guid.NewGuid().ToString("N")[..12]);
            var exePath = ExtractHost(runDir);
            if (exePath == null)
            {
                Log.Debug("updates: embedded updating UI host missing");
                return false;
            }

            var shownName = @"Local\SanqiuTingji.update-shown." + Guid.NewGuid().ToString("N");
            using var shownEvent = new EventWaitHandle(false, EventResetMode.ManualReset, shownName);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("--old-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            if (!string.IsNullOrWhiteSpace(targetVersion))
            {
                psi.ArgumentList.Add("--version");
                psi.ArgumentList.Add(targetVersion.Trim());
            }
            psi.ArgumentList.Add("--lang");
            psi.ArgumentList.Add(string.IsNullOrWhiteSpace(language) ? "zh-CN" : language.Trim());
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                psi.ArgumentList.Add("--install-dir");
                psi.ArgumentList.Add(installDir.Trim());
            }
            psi.ArgumentList.Add("--shown-event");
            psi.ArgumentList.Add(shownName);
            psi.ArgumentList.Add("--ready-event");
            psi.ArgumentList.Add(ReadyEventName);

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            if (waitShownMs > 0) shownEvent.WaitOne(waitShownMs);
            Log.Debug($"updates: branded progress window started (pid={proc.Id})");
            return true;
        }
        catch (Exception e)
        {
            Log.Debug($"updates: progress window failed ({e.GetType().Name}: {e.Message})");
            return false;
        }
    }

    /// Tells any running branded updating window that the new version has finished starting up.
    public static void SignalAppReady()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ReadyEventName, out var ev))
            {
                using (ev) ev.Set();
            }
        }
        catch
        {
            // Ignore signaling races on startup.
        }
    }

    /// Best-effort background cleanup of previous %TEMP% updater-ui folders once they are no longer running.
    public static void CleanupStaleTempFiles()
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(TempRoot)) return;
                foreach (var dir in Directory.EnumerateDirectories(TempRoot))
                {
                    try { Directory.Delete(dir, recursive: true); }
                    catch { /* Still in use or already deleted. */ }
                }
            }
            catch { }
        });
    }
}
