using System.Text.Json;
using SanqiuTingji.Localization;

namespace SanqiuTingji;

/// Manages redirecting SanqiuTingji's sessions, settings, glossary, keys, recordings, and local
/// ONNX models away from C: (`%APPDATA%` / `%LOCALAPPDATA%`) into a user-selected directory via
/// a small bootstrap pointer file at `%LOCALAPPDATA%\SanqiuTingji\data-root.json`.
public static class DataRoot
{
    public const string DefaultFolderName = "SanqiuTingjiData";
    private const long FreeSpaceSafetyMarginBytes = 50L * 1024 * 1024;

    internal static readonly string[] RoamingDirectories = ["Sessions", "keys"];
    internal static readonly string[] RoamingFiles =
    [
        "settings.json",
        "glossary.json",
        "glossary-groups.json",
        "glossary-candidates.json",
        "glossary-proposals.json",
        "templates.json",
    ];
    internal static readonly string[] LocalDirectories = ["models", "recordings", "tools"];
    internal static readonly string[] LocalFiles = ["debug.log"];

    private sealed record Pointer(int Version, string Root, DateTime UpdatedAtUtc);

    public sealed record MigrationProgress(long CopiedBytes, long TotalBytes, int CopiedFiles, int TotalFiles, string CurrentItem)
    {
        public double Fraction => TotalBytes > 0 ? Math.Clamp((double)CopiedBytes / TotalBytes, 0, 1)
            : TotalFiles > 0 ? Math.Clamp((double)CopiedFiles / TotalFiles, 0, 1) : 1;
    }

    public sealed record MigrationResult(
        bool Success,
        string TargetRoot,
        int CopiedFiles,
        long CopiedBytes,
        int LeftoverCount,
        string? Error = null);

    private sealed record CopyItem(string Source, string Destination, long Length, bool Optional);

    /// Reads the configured custom root from `data-root.json`, returning null if unset or invalid.
    public static string? ReadConfiguredRoot(string? pointerFile = null)
    {
        var path = pointerFile ?? Paths.DataRootPointerFile;
        try
        {
            if (!File.Exists(path)) return null;
            var pointer = JsonSerializer.Deserialize<Pointer>(File.ReadAllText(path), Json.Options);
            if (pointer == null || string.IsNullOrWhiteSpace(pointer.Root)) return null;
            var candidate = pointer.Root.Trim();
            if (!Path.IsPathRooted(candidate)) return null;
            var full = Path.GetFullPath(candidate);
            if (!Directory.Exists(full))
            {
                Log.Debug($"data-root: configured root unavailable ({full}), falling back to default");
                return null;
            }
            return full;
        }
        catch (Exception e)
        {
            Log.Debug($"data-root: failed to read pointer {e.GetType().Name}");
            return null;
        }
    }

    /// Applies any configured custom data root to `Paths.Roaming` and `Paths.Local`.
    /// Must run once at process startup before `--snapshot` / `--data` overrides.
    public static string? ApplyConfiguredPaths(string? pointerFile = null)
    {
        var root = ReadConfiguredRoot(pointerFile);
        Paths.ApplyDataRoot(root);
        return root;
    }

    /// Resolves a user-picked folder into a clean destination folder. If the user selects a drive
    /// root (e.g. `D:\`) or a non-empty folder containing unrelated files, appends `SanqiuTingjiData`
    /// so app data stays isolated and never mixes with unrelated user files.
    public static string ResolveTargetDirectory(string selectedFolder)
    {
        var full = NormalizeDir(selectedFolder);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && Paths.PathsEqual(full, root))
            return Path.Combine(full, DefaultFolderName);

        if (Directory.Exists(full) && !LooksLikeSanqiuFolder(full) && Directory.EnumerateFileSystemEntries(full).Any())
            return Path.Combine(full, DefaultFolderName);

        return full;
    }

    /// Estimates the total byte size and file count of managed SanqiuTingji data to migrate.
    public static (int Files, long Bytes) EstimateManagedSize(string? sourceRoaming = null, string? sourceLocal = null)
    {
        var items = BuildCopyPlan(
            sourceRoaming ?? Paths.Roaming,
            sourceLocal ?? Paths.Local,
            targetRoaming: Path.Combine(Path.GetTempPath(), "sanqiu-estimate-r"),
            targetLocal: Path.Combine(Path.GetTempPath(), "sanqiu-estimate-l"));
        long total = 0;
        foreach (var item in items) total += item.Length;
        return (items.Count, total);
    }

    /// Validates whether `targetRoot` is safe to receive migrated data from the current roots.
    public static string? ValidateCustomTarget(
        string targetRoot,
        string? sourceRoaming = null,
        string? sourceLocal = null,
        string? defaultRoaming = null,
        string? defaultLocal = null,
        long? availableFreeSpaceOverride = null)
    {
        if (string.IsNullOrWhiteSpace(targetRoot) || !Path.IsPathRooted(targetRoot))
            return L.T("请选择有效的绝对路径文件夹。");

        string full;
        try { full = NormalizeDir(targetRoot); }
        catch { return L.T("所选目录路径无效。"); }

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && Paths.PathsEqual(full, root))
            return L.T("不能直接迁移到磁盘根目录，请选择子文件夹。");

        var srcR = NormalizeDir(sourceRoaming ?? Paths.Roaming);
        var srcL = NormalizeDir(sourceLocal ?? Paths.Local);
        var defR = NormalizeDir(defaultRoaming ?? Paths.DefaultRoaming);
        var defL = NormalizeDir(defaultLocal ?? Paths.DefaultLocal);

        if (Paths.PathsEqual(full, srcR) || Paths.PathsEqual(full, srcL))
            return L.T("目标文件夹与当前存储位置相同。");

        if (Paths.PathsEqual(full, defR) || Paths.PathsEqual(full, defL))
            return L.T("如需迁回系统默认位置，请使用「恢复默认位置」。");

        if (IsSubPath(full, srcR) || IsSubPath(srcR, full) || IsSubPath(full, srcL) || IsSubPath(srcL, full))
            return L.T("目标文件夹不能位于当前数据目录内部，也不能包含当前数据目录。");

        if (Directory.Exists(full) && LooksLikeSanqiuFolder(full))
            return L.T("目标文件夹内已存在听记数据，请改选空文件夹以避免覆盖。");

        var (_, neededBytes) = EstimateManagedSize(srcR, srcL);
        var freeError = CheckFreeSpace(full, neededBytes, availableFreeSpaceOverride);
        if (freeError != null) return freeError;

        return null;
    }

    /// Safely migrates managed data and models into a single custom folder, verifying every file
    /// before atomically switching `data-root.json`. Rolls back cleanly on any failure.
    public static MigrationResult MigrateToCustomRoot(
        string targetRoot,
        string? sourceRoaming = null,
        string? sourceLocal = null,
        string? pointerFile = null,
        string? defaultRoaming = null,
        string? defaultLocal = null,
        Action<MigrationProgress>? progress = null,
        CancellationToken ct = default,
        long? availableFreeSpaceOverride = null)
    {
        var srcR = NormalizeDir(sourceRoaming ?? Paths.Roaming);
        var srcL = NormalizeDir(sourceLocal ?? Paths.Local);
        var defR = NormalizeDir(defaultRoaming ?? Paths.DefaultRoaming);
        var defL = NormalizeDir(defaultLocal ?? Paths.DefaultLocal);
        var ptr = pointerFile ?? Paths.DataRootPointerFile;

        var fullTarget = NormalizeDir(targetRoot);
        var validationError = ValidateCustomTarget(fullTarget, srcR, srcL, defR, defL, availableFreeSpaceOverride);
        if (validationError != null)
            return new MigrationResult(false, fullTarget, 0, 0, 0, validationError);

        return ExecuteMigration(
            srcR, srcL,
            destRoaming: fullTarget,
            destLocal: fullTarget,
            commitPointer: () => WritePointerAtomically(ptr, fullTarget),
            progress: progress,
            ct: ct);
    }

    /// Migrates data and models back from a custom folder to the default Roaming + Local split,
    /// verifying copied files before removing `data-root.json`.
    public static MigrationResult MigrateToDefault(
        string? sourceRoaming = null,
        string? sourceLocal = null,
        string? defaultRoaming = null,
        string? defaultLocal = null,
        string? pointerFile = null,
        Action<MigrationProgress>? progress = null,
        CancellationToken ct = default,
        long? availableFreeSpaceOverride = null)
    {
        var srcR = NormalizeDir(sourceRoaming ?? Paths.Roaming);
        var srcL = NormalizeDir(sourceLocal ?? Paths.Local);
        var defR = NormalizeDir(defaultRoaming ?? Paths.DefaultRoaming);
        var defL = NormalizeDir(defaultLocal ?? Paths.DefaultLocal);
        var ptr = pointerFile ?? Paths.DataRootPointerFile;

        if (Paths.PathsEqual(srcR, defR) && Paths.PathsEqual(srcL, defL))
            return new MigrationResult(false, defR, 0, 0, 0, L.T("当前已经在使用默认存储位置。"));

        if (IsSubPath(defR, srcR) || IsSubPath(srcR, defR) || IsSubPath(defL, srcL) || IsSubPath(srcL, defL))
            return new MigrationResult(false, defR, 0, 0, 0, L.T("当前目录与默认位置存在嵌套，无法自动迁移。"));

        var (_, neededBytes) = EstimateManagedSize(srcR, srcL);
        var freeError = CheckFreeSpace(defL, neededBytes, availableFreeSpaceOverride);
        if (freeError != null)
            return new MigrationResult(false, defR, 0, 0, 0, freeError);

        return ExecuteMigration(
            srcR, srcL,
            destRoaming: defR,
            destLocal: defL,
            commitPointer: () => { if (File.Exists(ptr)) File.Delete(ptr); },
            progress: progress,
            ct: ct);
    }

    private static MigrationResult ExecuteMigration(
        string srcRoaming,
        string srcLocal,
        string destRoaming,
        string destLocal,
        Action commitPointer,
        Action<MigrationProgress>? progress,
        CancellationToken ct)
    {
        var createdDirs = new List<string>();
        var createdFiles = new List<string>();
        var plan = BuildCopyPlan(srcRoaming, srcLocal, destRoaming, destLocal);
        long totalBytes = 0;
        foreach (var item in plan) totalBytes += item.Length;

        try
        {
            EnsureWritable(destRoaming, createdDirs);
            if (!Paths.PathsEqual(destLocal, destRoaming))
                EnsureWritable(destLocal, createdDirs);

            long copiedBytes = 0;
            var copiedFiles = 0;
            var buffer = new byte[128 * 1024];

            foreach (var item in plan)
            {
                ct.ThrowIfCancellationRequested();
                var dir = Path.GetDirectoryName(item.Destination);
                if (!string.IsNullOrEmpty(dir)) EnsureDirectoryTracked(dir, createdDirs);

                var displayName = Path.GetFileName(item.Source);
                progress?.Invoke(new MigrationProgress(copiedBytes, totalBytes, copiedFiles, plan.Count, displayName));

                try
                {
                    CopySingleFile(item.Source, item.Destination, buffer, ct, delta =>
                    {
                        copiedBytes += delta;
                        progress?.Invoke(new MigrationProgress(copiedBytes, totalBytes, copiedFiles, plan.Count, displayName));
                    });
                    createdFiles.Add(item.Destination);

                    var destInfo = new FileInfo(item.Destination);
                    if (!item.Optional && (!destInfo.Exists || destInfo.Length != item.Length))
                        throw new IOException(L.F("文件校验失败：{0}", displayName));

                    copiedFiles++;
                }
                catch when (item.Optional && !ct.IsCancellationRequested)
                {
                    // Optional transient files (e.g. active debug.log) never abort a migration.
                }
            }

            ct.ThrowIfCancellationRequested();
            commitPointer();

            // Best-effort cleanup of migrated source entries only; pointer file and unrelated files stay intact.
            var leftovers = CleanupMigratedSources(srcRoaming, srcLocal, destRoaming, destLocal, plan);

            progress?.Invoke(new MigrationProgress(totalBytes, totalBytes, copiedFiles, plan.Count, ""));
            Log.Debug($"data-root: migrated {copiedFiles} files ({copiedBytes} B) -> {destRoaming} (leftovers={leftovers})");
            return new MigrationResult(true, destRoaming, copiedFiles, copiedBytes, leftovers);
        }
        catch (OperationCanceledException)
        {
            Rollback(createdFiles, createdDirs);
            return new MigrationResult(false, destRoaming, 0, 0, 0, L.T("已取消目录迁移。"));
        }
        catch (Exception e)
        {
            Rollback(createdFiles, createdDirs);
            Log.Debug($"data-root: migration failed {e.GetType().Name}: {e.Message}");
            return new MigrationResult(false, destRoaming, 0, 0, 0, e.Message);
        }
    }

    private static List<CopyItem> BuildCopyPlan(string srcRoaming, string srcLocal, string targetRoaming, string targetLocal)
    {
        var items = new List<CopyItem>();
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFile(string src, string dst, bool optional)
        {
            if (!File.Exists(src)) return;
            var fullSrc = Path.GetFullPath(src);
            if (!seenSources.Add(fullSrc)) return;
            var info = new FileInfo(fullSrc);
            items.Add(new CopyItem(fullSrc, Path.GetFullPath(dst), info.Length, optional));
        }

        void AddDirectory(string srcDir, string dstDir)
        {
            if (!Directory.Exists(srcDir)) return;
            foreach (var file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(srcDir, file);
                AddFile(file, Path.Combine(dstDir, rel), optional: false);
            }
        }

        foreach (var d in RoamingDirectories) AddDirectory(Path.Combine(srcRoaming, d), Path.Combine(targetRoaming, d));
        foreach (var f in RoamingFiles) AddFile(Path.Combine(srcRoaming, f), Path.Combine(targetRoaming, f), optional: false);
        foreach (var d in LocalDirectories) AddDirectory(Path.Combine(srcLocal, d), Path.Combine(targetLocal, d));
        foreach (var f in LocalFiles) AddFile(Path.Combine(srcLocal, f), Path.Combine(targetLocal, f), optional: true);

        return items;
    }

    private static void CopySingleFile(string source, string dest, byte[] buffer, CancellationToken ct, Action<int> onChunk)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            onChunk(read);
        }
        output.Flush();
    }

    private static void WritePointerAtomically(string pointerFile, string root)
    {
        var dir = Path.GetDirectoryName(pointerFile)!;
        Directory.CreateDirectory(dir);
        var tmp = pointerFile + ".tmp";
        var json = JsonSerializer.Serialize(new Pointer(1, root, DateTime.UtcNow), Json.Options);
        File.WriteAllText(tmp, json);
        File.Move(tmp, pointerFile, overwrite: true);
    }

    private static int CleanupMigratedSources(
        string srcRoaming,
        string srcLocal,
        string destRoaming,
        string destLocal,
        List<CopyItem> plan)
    {
        var leftovers = 0;
        foreach (var item in plan)
        {
            if (Paths.PathsEqual(item.Source, item.Destination)) continue;
            try
            {
                if (File.Exists(item.Source)) File.Delete(item.Source);
            }
            catch
            {
                leftovers++;
            }
        }

        void PruneManagedDirs(string root, string[] names)
        {
            foreach (var name in names)
            {
                var dir = Path.Combine(root, name);
                if (!Directory.Exists(dir)) continue;
                DeleteEmptySubtrees(dir);
            }
        }

        if (!Paths.PathsEqual(srcRoaming, destRoaming)) PruneManagedDirs(srcRoaming, RoamingDirectories);
        if (!Paths.PathsEqual(srcLocal, destLocal)) PruneManagedDirs(srcLocal, LocalDirectories);
        return leftovers;
    }

    private static void DeleteEmptySubtrees(string root)
    {
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(root))
                DeleteEmptySubtrees(sub);
            if (!Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root, recursive: false);
        }
        catch { }
    }

    private static void EnsureWritable(string directory, List<string> createdDirs)
    {
        EnsureDirectoryTracked(directory, createdDirs);
        var probe = Path.Combine(directory, $".sanqiu-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception e)
        {
            throw new IOException(L.F("目标目录无写入权限：{0}", e.Message), e);
        }
    }

    private static void EnsureDirectoryTracked(string dir, List<string> createdDirs)
    {
        var full = NormalizeDir(dir);
        if (Directory.Exists(full)) return;
        var stack = new Stack<string>();
        var cur = full;
        while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
        {
            stack.Push(cur);
            cur = Path.GetDirectoryName(cur);
        }
        while (stack.Count > 0)
        {
            var next = stack.Pop();
            Directory.CreateDirectory(next);
            createdDirs.Add(next);
        }
    }

    private static void Rollback(List<string> createdFiles, List<string> createdDirs)
    {
        for (var i = createdFiles.Count - 1; i >= 0; i--)
        {
            try { if (File.Exists(createdFiles[i])) File.Delete(createdFiles[i]); } catch { }
        }
        for (var i = createdDirs.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(createdDirs[i]) && !Directory.EnumerateFileSystemEntries(createdDirs[i]).Any())
                    Directory.Delete(createdDirs[i], false);
            }
            catch { }
        }
    }

    private static string? CheckFreeSpace(string targetDir, long neededBytes, long? availableFreeSpaceOverride)
    {
        try
        {
            long free;
            if (availableFreeSpaceOverride is { } forced)
            {
                free = forced;
            }
            else
            {
                var root = Path.GetPathRoot(targetDir);
                if (string.IsNullOrEmpty(root)) return null;
                var drive = new DriveInfo(root);
                if (!drive.IsReady) return L.T("目标磁盘未就绪，无法迁移。");
                free = drive.AvailableFreeSpace;
            }
            var required = neededBytes + FreeSpaceSafetyMarginBytes;
            if (free < required)
                return L.F("目标磁盘剩余空间不足（需至少 {0}，当前可用 {1}）。", FormatSize(required), FormatSize(free));
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksLikeSanqiuFolder(string dir) =>
        Directory.Exists(Path.Combine(dir, "Sessions"))
        || Directory.Exists(Path.Combine(dir, "models"))
        || File.Exists(Path.Combine(dir, "settings.json"))
        || File.Exists(Path.Combine(dir, "glossary.json"));

    private static string NormalizeDir(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return root;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsSubPath(string candidate, string parent)
    {
        var c = NormalizeDir(candidate);
        var p = NormalizeDir(parent);
        if (string.Equals(c, p, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = p.EndsWith(Path.DirectorySeparatorChar) ? p : p + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}
