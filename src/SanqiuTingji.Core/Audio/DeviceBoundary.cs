namespace SanqiuTingji.Audio;

/// Keep hardware packets from the old WASAPI stream out of the new stretch, including callbacks
/// already in flight and buffers the driver did not release until after the break. Merely dropping
/// the first packet assumes an OS/device backlog limit that WASAPI does not promise.
internal sealed class DeviceBoundary(IAudioSource first, Func<IAudioSource> fresh) : IAudioSource
{
    private readonly object gate = new();
    private IAudioSource? active = first;
    private bool closed;
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;

    internal static IAudioSource Wrap(IAudioSource source) => source switch
    {
        MicSource mic => new DeviceBoundary(mic, mic.Fresh),
        LoopbackSource pc => new DeviceBoundary(pc, () => new LoopbackSource()),
        _ => source
    };

    private void Open(IAudioSource source)
    {
        source.Samples += chunk => { lock (gate) { if (active == source) Samples?.Invoke(chunk); } };
        source.Failed += msg => { lock (gate) { if (active == source) Failed?.Invoke(msg); } };
        source.Start();
    }

    public void Start() { if (active is { } s) Open(s); }
    public void BeforePause()
    {
        IAudioSource? old;
        lock (gate) { old = active; active = null; }
        try { old?.Dispose(); } catch (Exception e) { Log.Debug($"device: retire failed {e.GetType().Name}"); }
    }
    public void AfterPause()
    {
        IAudioSource next;
        lock (gate)
        {
            if (closed || active != null) return;
            active = next = fresh();
        }
        Open(next);
    }
    public void Stop() => Dispose();
    public void Dispose()
    {
        IAudioSource? old;
        lock (gate) { closed = true; old = active; active = null; }
        old?.Dispose();
    }
}
