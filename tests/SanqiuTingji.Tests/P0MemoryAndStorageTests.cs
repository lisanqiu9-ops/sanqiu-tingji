using SanqiuTingji.Speech;
using Xunit;

namespace SanqiuTingji.Tests;

public sealed class P0MemoryAndStorageTests
{
    [Fact]
    public async Task IdleMemoryReclaimerUnloadsAfterQuietPeriodAndSkipsWhenBusy()
    {
        var busy = true;
        var unloaded = 0;
        var reclaimed = 0;
        using var reclaimer = new IdleMemoryReclaimer(
            isBusy: () => busy,
            releaseModels: () => { Interlocked.Increment(ref unloaded); return true; },
            idleDelay: TimeSpan.FromMilliseconds(200),
            reclaimHeap: () => Interlocked.Increment(ref reclaimed));

        // While busy, ScheduleIfIdle must not unload.
        reclaimer.ScheduleIfIdle();
        await Task.Delay(320);
        Assert.Equal(0, Volatile.Read(ref unloaded));
        Assert.Equal(0, Volatile.Read(ref reclaimed));

        // Once idle, MarkActive cancels a scheduled reclaim before it fires.
        busy = false;
        reclaimer.ScheduleIfIdle();
        reclaimer.MarkActive();
        await Task.Delay(320);
        Assert.Equal(0, Volatile.Read(ref unloaded));
        Assert.Equal(0, Volatile.Read(ref reclaimed));

        // Letting the idle delay elapse triggers both model release and heap reclaim once.
        reclaimer.ScheduleIfIdle();
        await WaitUntilAsync(() => Volatile.Read(ref reclaimed) > 0, TimeSpan.FromSeconds(3));
        Assert.Equal(1, Volatile.Read(ref unloaded));
        Assert.Equal(1, Volatile.Read(ref reclaimed));
    }

    [Fact]
    public void IdleMemoryReclaimerWin32HeapOptimizeSucceedsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(IdleMemoryReclaimer.ReclaimProcessHeap());
    }

    [Fact]
    public void LazyRecognizerAndVoiceprintsStayUnloadedUntilUsed()
    {
        var temp = Path.Combine(Path.GetTempPath(), "sanqiu-lazy-model-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ModelStore(temp, bundledRoot: null);
            using var rec = new Recognizer(store, language: "zh", eagerLoad: false);
            using var vp = new Voiceprints(store, eagerLoad: false);

            Assert.False(rec.IsLoaded);
            Assert.False(vp.IsLoaded);
            Assert.False(rec.TryUnload());
            Assert.False(vp.TryUnload());

            // Changing language hint while unloaded must not load the ONNX model.
            rec.SetLanguage("en-US");
            Assert.Equal("en", rec.Language);
            Assert.False(rec.IsLoaded);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void DataRootResolveAndValidateProtectAgainstUnsafeTargets()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "sanqiu-dataroot-val-" + Guid.NewGuid().ToString("N"));
        try
        {
            var srcR = Path.Combine(sandbox, "roaming");
            var srcL = Path.Combine(sandbox, "local");
            var defR = Path.Combine(sandbox, "def-roaming");
            var defL = Path.Combine(sandbox, "def-local");
            var unrelated = Path.Combine(sandbox, "unrelated");
            var existingData = Path.Combine(sandbox, "existing-data");
            Directory.CreateDirectory(srcR);
            Directory.CreateDirectory(srcL);
            Directory.CreateDirectory(unrelated);
            Directory.CreateDirectory(Path.Combine(existingData, "Sessions"));
            File.WriteAllText(Path.Combine(unrelated, "other.txt"), "keep me");

            // Drive root & non-empty unrelated folder auto-append SanqiuTingjiData.
            Assert.Equal(@"D:\SanqiuTingjiData", DataRoot.ResolveTargetDirectory(@"D:\"));
            Assert.Equal(Path.Combine(unrelated, DataRoot.DefaultFolderName), DataRoot.ResolveTargetDirectory(unrelated));

            // Empty / new folder is used directly.
            var cleanTarget = Path.Combine(sandbox, "clean-dest");
            Assert.Equal(cleanTarget, DataRoot.ResolveTargetDirectory(cleanTarget));

            // Validation rejects drive root, same dir, nested dir, parent dir, existing app data, and low space.
            Assert.NotNull(DataRoot.ValidateCustomTarget(@"D:\", srcR, srcL, defR, defL));
            Assert.NotNull(DataRoot.ValidateCustomTarget(srcR, srcR, srcL, defR, defL));
            Assert.NotNull(DataRoot.ValidateCustomTarget(Path.Combine(srcR, "sub"), srcR, srcL, defR, defL));
            Assert.NotNull(DataRoot.ValidateCustomTarget(sandbox, srcR, srcL, defR, defL));
            Assert.NotNull(DataRoot.ValidateCustomTarget(defR, srcR, srcL, defR, defL));
            Assert.NotNull(DataRoot.ValidateCustomTarget(existingData, srcR, srcL, defR, defL));
            Assert.NotNull(DataRoot.ValidateCustomTarget(cleanTarget, srcR, srcL, defR, defL, availableFreeSpaceOverride: 1024));

            Assert.Null(DataRoot.ValidateCustomTarget(cleanTarget, srcR, srcL, defR, defL, availableFreeSpaceOverride: 512L * 1024 * 1024));
        }
        finally
        {
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
        }
    }

    [Fact]
    public void DataRootMigratesToCustomRootAndBackToDefaultPreservingAllFiles()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "sanqiu-dataroot-e2e-" + Guid.NewGuid().ToString("N"));
        try
        {
            var defR = Path.Combine(sandbox, "AppDataRoaming");
            var defL = Path.Combine(sandbox, "AppDataLocal");
            var custom = Path.Combine(sandbox, "DriveD", "SanqiuTingjiData");
            var pointer = Path.Combine(defL, "data-root.json");

            // Seed managed Roaming + Local files plus an unrelated file that must never be touched.
            Directory.CreateDirectory(Path.Combine(defR, "Sessions", "m1"));
            Directory.CreateDirectory(Path.Combine(defR, "keys"));
            Directory.CreateDirectory(Path.Combine(defL, "models", "sense-voice"));
            Directory.CreateDirectory(Path.Combine(defL, "recordings"));
            File.WriteAllText(Path.Combine(defR, "settings.json"), "{\"speechLanguage\":\"zh\"}");
            File.WriteAllText(Path.Combine(defR, "glossary.json"), "[]");
            File.WriteAllText(Path.Combine(defR, "Sessions", "m1", "session.json"), "{\"id\":\"m1\"}");
            File.WriteAllBytes(Path.Combine(defR, "Sessions", "m1", "audio.m4a"), [1, 2, 3, 4, 5]);
            File.WriteAllBytes(Path.Combine(defR, "keys", "deepseek.bin"), [9, 8, 7]);
            File.WriteAllBytes(Path.Combine(defL, "models", "sense-voice", "model.int8.onnx"), new byte[4096]);
            File.WriteAllText(Path.Combine(defL, "models", "sense-voice", "model.int8.onnx.ok"), "ok");
            File.WriteAllText(Path.Combine(defL, "unrelated-note.txt"), "do-not-delete");

            // 1. Migrate to custom folder.
            var res = DataRoot.MigrateToCustomRoot(
                custom,
                sourceRoaming: defR,
                sourceLocal: defL,
                pointerFile: pointer,
                defaultRoaming: defR,
                defaultLocal: defL,
                availableFreeSpaceOverride: 512L * 1024 * 1024);

            Assert.True(res.Success, res.Error);
            Assert.Equal(custom, DataRoot.ReadConfiguredRoot(pointer));
            Assert.True(File.Exists(Path.Combine(custom, "settings.json")));
            Assert.True(File.Exists(Path.Combine(custom, "Sessions", "m1", "audio.m4a")));
            Assert.True(File.Exists(Path.Combine(custom, "keys", "deepseek.bin")));
            Assert.True(File.Exists(Path.Combine(custom, "models", "sense-voice", "model.int8.onnx")));
            Assert.Equal(4096, new FileInfo(Path.Combine(custom, "models", "sense-voice", "model.int8.onnx")).Length);

            // Old managed files cleaned up, while pointer and unrelated files remain intact.
            Assert.True(File.Exists(pointer));
            Assert.True(File.Exists(Path.Combine(defL, "unrelated-note.txt")));
            Assert.False(File.Exists(Path.Combine(defR, "settings.json")));
            Assert.False(File.Exists(Path.Combine(defL, "models", "sense-voice", "model.int8.onnx")));

            // 2. Migrate back to default Roaming + Local split.
            var back = DataRoot.MigrateToDefault(
                sourceRoaming: custom,
                sourceLocal: custom,
                defaultRoaming: defR,
                defaultLocal: defL,
                pointerFile: pointer,
                availableFreeSpaceOverride: 512L * 1024 * 1024);

            Assert.True(back.Success, back.Error);
            Assert.False(File.Exists(pointer));
            Assert.Null(DataRoot.ReadConfiguredRoot(pointer));
            Assert.True(File.Exists(Path.Combine(defR, "settings.json")));
            Assert.True(File.Exists(Path.Combine(defR, "Sessions", "m1", "session.json")));
            Assert.True(File.Exists(Path.Combine(defR, "keys", "deepseek.bin")));
            Assert.True(File.Exists(Path.Combine(defL, "models", "sense-voice", "model.int8.onnx")));
            Assert.False(File.Exists(Path.Combine(custom, "settings.json")));
        }
        finally
        {
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
        }
    }

    [Fact]
    public void DataRootRollbackLeavesSourceAndPointerUntouchedWhenCancelled()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "sanqiu-dataroot-cancel-" + Guid.NewGuid().ToString("N"));
        try
        {
            var srcR = Path.Combine(sandbox, "roaming");
            var srcL = Path.Combine(sandbox, "local");
            var target = Path.Combine(sandbox, "target");
            var pointer = Path.Combine(srcL, "data-root.json");
            Directory.CreateDirectory(srcR);
            Directory.CreateDirectory(srcL);
            File.WriteAllText(Path.Combine(srcR, "settings.json"), "{}");

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var res = DataRoot.MigrateToCustomRoot(
                target, srcR, srcL, pointer,
                defaultRoaming: Path.Combine(sandbox, "d1"),
                defaultLocal: Path.Combine(sandbox, "d2"),
                ct: cts.Token,
                availableFreeSpaceOverride: 512L * 1024 * 1024);

            Assert.False(res.Success);
            Assert.False(File.Exists(pointer));
            Assert.True(File.Exists(Path.Combine(srcR, "settings.json")));
            Assert.False(Directory.Exists(target));
        }
        finally
        {
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
    }
}
