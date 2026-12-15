using System.Runtime.InteropServices;

namespace SanqiuTingji;

/// Releases idle native ASR/voiceprint engines after a quiet period and asks the Windows heap
/// manager to return unused cached blocks (`HeapOptimizeResources`) without aggressively trimming
/// the active working set. No background polling timer runs while already reclaimed.
public sealed class IdleMemoryReclaimer : IDisposable
{
    public static readonly TimeSpan DefaultIdleDelay = TimeSpan.FromMinutes(5);

    private readonly TimeSpan idleDelay;
    private readonly Func<bool> isBusy;
    private readonly Func<bool> releaseModels;
    private readonly Action reclaimHeap;
    private readonly object gate = new();
    private Timer? timer;
    private long generation;
    private bool running;
    private bool disposed;

    public IdleMemoryReclaimer(
        Func<bool> isBusy,
        Func<bool> releaseModels,
        TimeSpan? idleDelay = null,
        Action? reclaimHeap = null)
    {
        this.isBusy = isBusy;
        this.releaseModels = releaseModels;
        this.idleDelay = idleDelay is { } d && d > TimeSpan.Zero ? d : DefaultIdleDelay;
        this.reclaimHeap = reclaimHeap ?? (() => ReclaimProcessHeap());
    }

    /// Cancels any pending idle reclaim because a meeting, import, or post-processing job started.
    public void MarkActive()
    {
        lock (gate)
        {
            if (disposed) return;
            generation++;
            timer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// Schedules (or resets) a one-shot idle reclaim after `idleDelay` once work settles.
    public void ScheduleIfIdle()
    {
        lock (gate)
        {
            if (disposed) return;
            generation++;
            if (isBusy())
            {
                timer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }
            var ticket = generation;
            timer ??= new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
            // Pass the current generation via field check so stale callbacks never reclaim early.
            pendingTicket = ticket;
            timer.Change(idleDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private long pendingTicket;

    private void OnTimer(object? _)
    {
        long ticket;
        lock (gate)
        {
            if (disposed || running || pendingTicket != generation) return;
            ticket = generation;
            running = true;
        }

        try
        {
            if (isBusy()) return;
            var released = false;
            try { released = releaseModels(); }
            catch (Exception e) { Log.Debug($"memory: idle model release failed {e.GetType().Name}: {e.Message}"); }

            // Re-verify nothing became active while releasing models before touching the process heap.
            lock (gate)
            {
                if (disposed || ticket != generation) return;
            }
            if (isBusy()) return;

            if (released)
            {
                try
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                    reclaimHeap();
                    Log.Debug("memory: idle models released and process heap optimized");
                }
                catch (Exception e)
                {
                    Log.Debug($"memory: heap optimize failed {e.GetType().Name}: {e.Message}");
                }
            }
        }
        finally
        {
            lock (gate) running = false;
        }
    }

    /// Asks the Windows heap manager to return unused cached heap pages to the OS while leaving
    /// active working-set pages intact (avoids page-fault stalls caused by EmptyWorkingSet).
    public static bool ReclaimProcessHeap()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var info = new HeapOptimizeResourcesInformation { Version = 1, Flags = 0 };
        return HeapSetInformation(
            IntPtr.Zero,
            HeapOptimizeResources,
            ref info,
            (nuint)Marshal.SizeOf<HeapOptimizeResourcesInformation>());
    }

    private const int HeapOptimizeResources = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct HeapOptimizeResourcesInformation
    {
        public uint Version;
        public uint Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HeapSetInformation(
        IntPtr heapHandle,
        int heapInformationClass,
        ref HeapOptimizeResourcesInformation heapInformation,
        nuint heapInformationLength);

    public void Dispose()
    {
        Timer? toDispose;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            generation++;
            toDispose = timer;
            timer = null;
        }
        toDispose?.Dispose();
    }
}
