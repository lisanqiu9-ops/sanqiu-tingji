using System.Net;
using System.Text.Json;
using SanqiuTingji;

namespace SanqiuTingji.Tests;

[Collection("Notes batch integration")]
public sealed class CloudNotesCancellationTests : IDisposable
{
    private sealed class Handler : HttpMessageHandler
    {
        public Func<CancellationToken, Task<HttpResponseMessage>> Reply = _ => Task.FromResult(Good());
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Reply(ct);
        }
    }

    private static HttpResponseMessage Good() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] {
            new { message = new { content = "{\"summary\":\"New summary\"}" }, finish_reason = "stop" } } }))
    };

    private readonly string roaming = Paths.Roaming;
    private readonly Handler handler = new();
    private readonly HttpClient http;
    private readonly SessionStore store;
    private readonly Session session;
    private readonly NotesEngine engine;
    private readonly MeetingNotes original = new() { Summary = "Original notes" };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CloudNotesCancellationTests()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sanqiu-cancel-" + Guid.NewGuid().ToString("N"));
        Paths.Roaming = Path.Combine(folder, "roaming");
        var provider = new AiProvider { Preset = "custom", BaseUrl = "https://unused.invalid/v1", Model = "mock" };
        AIKey.Save(provider.Id, "test-key");
        http = new HttpClient(handler);
        var client = new AiClient(http) { Provider = () => provider };
        client.Refresh();
        store = new SessionStore(Path.Combine(folder, "sessions"));
        session = store.Begin();
        session.Lines = [new() { Id = "a", Src = "Test meeting." }];
        session.Notes = original;
        engine = new NotesEngine(client, store) { Language = () => "English" };
        engine.Show(session.Id);
    }

    public void Dispose() { http.Dispose(); Paths.Roaming = roaming; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationLeavesCallingThreadAndCanCancelBeforeAnyRequest(bool cloud)
    {
        using var cancel = new CancellationTokenSource();
        var caller = 0;
        var preparer = 0;
        void Progress(string stage)
        {
            Assert.Equal("正在准备逐字稿和词库…", stage);
            preparer = Environment.CurrentManagedThreadId;
            cancel.Cancel();
        }
        // Dedicated non-pumping caller, like a window inside its click handler.
        var work = Task.Factory.StartNew(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            return cloud ? engine.Update(session.Id, true, cancel.Token, onProgress: Progress)
                : NotesWorkshop.GenerateWithRunnerAsync(store, session.Id, new UnexpectedRunner(), onProgress: Progress, ct: cancel.Token);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(Timeout));
        Assert.NotEqual(0, preparer);
        Assert.NotEqual(caller, preparer);
        Assert.Equal(0, handler.Calls);
        Assert.Same(original, session.Notes);
    }

    private sealed class UnexpectedRunner : INotesRunner
    {
        public Task<string> RunAsync(string prompt, CancellationToken ct) => throw new InvalidOperationException("Unexpected CLI request");
    }

    [Fact]
    public async Task CancellingQueuedManualPassDoesNotSendOrCancelAutomaticPass()
    {
        var started = Signal();
        var release = Signal();
        handler.Reply = async ct => { started.TrySetResult(); await release.Task.WaitAsync(ct); return Good(); };
        var automatic = engine.Update(session.Id, final: false);
        await started.Task.WaitAsync(Timeout);
        using var manual = new CancellationTokenSource();
        var queued = engine.Update(session.Id, final: true, manual.Token);
        Assert.False(queued.IsCompleted);
        manual.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Timeout));
        Assert.Same(original, session.Notes);
        release.SetResult();
        await automatic.WaitAsync(Timeout);
        Assert.Equal(1, handler.Calls);
        Assert.False(session.Notes!.Final);
        Assert.Equal("New summary", session.Notes.Summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingActiveRequestPreservesNotesAndAllowsNextPass(bool batch)
    {
        if (batch) session.Lines[0].Src = new string('x', 80000);
        using var manual = new CancellationTokenSource();
        var started = Signal();
        handler.Reply = async ct => { started.TrySetResult(); await Task.Delay(System.Threading.Timeout.Infinite, ct); return Good(); };
        var pending = engine.Update(session.Id, true, manual.Token);
        await started.Task.WaitAsync(Timeout);
        manual.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
        Assert.Same(original, session.Notes);
        Assert.Same(original, engine.Notes);
        Assert.Null(engine.GeneratingId);
        Assert.Equal(NotesEngine.State.Idle, engine.Status);
        session.Lines[0].Src = "Next short pass.";
        handler.Reply = _ => Task.FromResult(Good());
        var result = await engine.Update(session.Id, true, CancellationToken.None).WaitAsync(Timeout);
        Assert.True(result.Success, result.Message);
        Assert.Same(session.Notes, result.Notes);
        Assert.NotSame(original, result.Notes);
    }

    [Fact]
    public async Task CancellationAfterStoreCommitDoesNotReportCancelled()
    {
        using var manual = new CancellationTokenSource();
        store.Changed += manual.Cancel;
        var result = await engine.Update(session.Id, true, manual.Token).WaitAsync(Timeout);
        Assert.True(manual.IsCancellationRequested);
        Assert.True(result.Success);
        Assert.Same(session.Notes, result.Notes);
        Assert.Same(result.Notes, engine.Notes);
    }

    [Fact]
    public async Task FailureReturnsNoNotesEvenWhenSessionAlreadyHasGoodNotes()
    {
        handler.Reply = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var result = await engine.Update(session.Id, true, CancellationToken.None).WaitAsync(Timeout);
        Assert.False(result.Success);
        Assert.Null(result.Notes);
        Assert.Same(original, session.Notes);
        Assert.Equal(NotesEngine.State.InvalidKey, engine.Status);
    }

    [Theory]
    [InlineData(AiFailure.EmptyReply)]
    [InlineData(AiFailure.Truncated)]
    public async Task FailedChunkReturnsItsActualCauseAndStopsSiblingRetries(AiFailure reason)
    {
        var calls = 0;
        var failure = await Assert.ThrowsAsync<AiException>(() => NotesBatch.Generate(
            [new() { Src = new string('x', 90000) }], "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow, _ =>
            {
                if (++calls == 1) return Task.FromResult("invalid"); // first worker enters its retry delay
                if (reason == AiFailure.EmptyReply) return Task.FromResult(" ");
                throw new AiException(reason);
            }));
        Assert.Equal(reason, failure.Failure);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellationDuringBatchRetryDelayNeverStartsRetry()
    {
        using var manual = new CancellationTokenSource();
        var calls = 0;
        var pending = NotesBatch.Generate(session.Lines, "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow,
            _ => { calls++; return Task.FromResult("invalid"); }, ct: manual.Token);
        Assert.Equal(1, calls);
        manual.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
        Assert.Equal(1, calls);
    }
}
