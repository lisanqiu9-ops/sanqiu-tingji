namespace SanqiuTingji.Audio;

/// One capture channel's FIFO. A null item ends a stretch of continuous input without adding
/// any silence to the recording. A boundary must get through even when the live queue is full.
internal sealed class RecordingInput(int capacity = 2000)
{
    private readonly record struct Packet(float[]? Audio, long Alignment = 0);
    private readonly Queue<Packet> pending = new();
    private readonly object gate = new();
    private bool paused, closed, continuous;
    private long samples, pendingSamples, epoch, resumeAt;
    private long droppedSamples;
    public long DroppedSamples => Interlocked.Read(ref droppedSamples);
    public long Samples => Interlocked.Read(ref samples);
    public long PendingSamples { get { lock (gate) return pendingSamples; } }
    public bool IsCompleted { get { lock (gate) return closed && pending.Count == 0; } }

    public void Feed(float[] chunk, bool canWait)
    {
        if (chunk.Length == 0) return;
        lock (gate)
        {
            var startedIn = epoch;
            while (!closed && !paused && epoch == startedIn && pending.Count >= capacity && canWait) Monitor.Wait(gate);
            if (closed || paused || epoch != startedIn) return;
            if (pending.Count >= capacity)
            {
                Interlocked.Add(ref droppedSamples, chunk.Length);
                return;
            }
            // One device may have delivered its last packet earlier. Start both new stretches at
            // the same playback sample, not at increasingly different offsets after many breaks.
            var align = Math.Max(0, resumeAt - samples);
            pending.Enqueue(new Packet(chunk, align));
            pendingSamples += align + chunk.Length;
            Interlocked.Add(ref samples, align + chunk.Length);
            continuous = true;
            Monitor.PulseAll(gate);
        }
    }

    public void SetPaused(bool value, long commonSample = 0)
    {
        lock (gate)
        {
            if (closed || paused == value) return;
            paused = value;
            epoch++;
            if (!paused) resumeAt = commonSample;
            if (paused && continuous)
            {
                pending.Enqueue(default);
                continuous = false;
            }
            Monitor.PulseAll(gate);
        }
    }

    public void CompleteAdding()
    {
        lock (gate) { closed = true; Monitor.PulseAll(gate); }
    }

    public IEnumerable<float[]?> Read(CancellationToken token)
    {
        while (true)
        {
            Packet item;
            lock (gate)
            {
                while (!closed && pending.Count == 0) Monitor.Wait(gate);
                token.ThrowIfCancellationRequested();
                if (pending.Count == 0) yield break;
                item = pending.Dequeue();
                pendingSamples = Math.Max(0, pendingSamples - item.Alignment - (item.Audio?.Length ?? 0));
                Monitor.PulseAll(gate);
            }
            for (long gap = item.Alignment; gap > 0; gap -= 16000)
            {
                token.ThrowIfCancellationRequested();
                yield return new float[(int)Math.Min(gap, 16000)];
            }
            yield return item.Audio;
        }
    }
}
