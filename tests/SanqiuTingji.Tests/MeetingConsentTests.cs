using System.Net;
using System.Text.Json;

namespace SanqiuTingji.Tests;

public sealed class MeetingConsentTests
{
    [Fact]
    public void ExistingProviderDoesNotGrantConsentAndCapturePreferenceIsPreserved()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"hideFromCaptures":false,"aiMode":"CloudApi","providers":[{"preset":"bailian"}]}""", Json.Options)!;
        Assert.True(new AppSettings().HideFromCaptures);
        Assert.False(settings.HideFromCaptures);
        Assert.True(settings.SpeakerVoices);
        Assert.NotNull(settings.CloudProvider());
        Assert.False(settings.CanGuessSpeakerNames);
        settings.SpeakerNameGuessOn = true;
        Assert.True(settings.CanGuessSpeakerNames);
        settings.AiMode = AiEngineMode.LocalCli;
        // Includes a preset with a non-serializable request builder.
        var saved = JsonSerializer.Serialize(settings, Json.Options);
        Assert.DoesNotContain("canGuessSpeakerNames", saved);
        var loaded = JsonSerializer.Deserialize<AppSettings>(saved, Json.Options)!;
        Assert.False(loaded.HideFromCaptures);
        Assert.True(loaded.SpeakerNameGuessOn);
        Assert.False(loaded.CanGuessSpeakerNames);
        Assert.NotNull(loaded.ActiveProvider());
        Assert.Null(loaded.CloudProvider());
    }

    private sealed class Interceptor(Action? onRateLimit = null) : HttpMessageHandler
    {
        public int Calls;
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) == 1 && onRateLimit != null)
            {
                onRateLimit();
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            }
            await Release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}""")
            };
        }
    }

    private static AppSettings Configured() => new()
    {
        Providers = [new AiProvider { Preset = "ollama", BaseUrl = "https://mock.invalid/v1", Model = "mock" }],
        TranslationOn = true, SpeakerNameGuessOn = true, GlossaryAiCheck = true
    };

    [Fact]
    public async Task CliNeverUsesDormantProviderEvenForStartupOrTranslation()
    {
        var settings = Configured();
        var handler = new Interceptor();
        handler.Release.SetResult();
        using var http = new HttpClient(handler);
        var ai = new AiClient(http) { Provider = settings.CloudProvider };
        ai.Refresh();
        await ai.Check();
        Assert.False(ai.Usable);
        Assert.Null(await new TranslationService(ai).Translate("example", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task RateLimitRetryCannotFollowAnInPlaceEndpointChange()
    {
        var settings = Configured();
        settings.AiMode = AiEngineMode.CloudApi;
        var handler = new Interceptor(() => settings.Providers[0].BaseUrl = "https://changed.invalid/v1");
        handler.Release.SetResult();
        using var http = new HttpClient(handler);
        var ai = new AiClient(http) { Provider = settings.CloudProvider };
        await Assert.ThrowsAsync<AiException>(() => ai.Chat("synthetic", "ok", AiClient.Priority.Notes));
        Assert.Equal(1, handler.Calls);
        Assert.Equal("ok", await ai.Chat("new task", "ok", AiClient.Priority.Notes));
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("optOut")]
    [InlineData("changeProvider")]
    public async Task RevokedPermissionBlocksAlreadyQueuedTextAtHandoff(string change)
    {
        var settings = Configured();
        settings.AiMode = AiEngineMode.CloudApi;
        var handler = new Interceptor();
        using var http = new HttpClient(handler);
        var ai = new AiClient(http) { Provider = settings.CloudProvider };
        var first = Enumerable.Range(0, AiClient.MaxInFlight)
            .Select(_ => ai.Chat("synthetic", "ok", AiClient.Priority.Notes)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref handler.Calls) != first.Length) await Task.Delay(20, timeout.Token);
        var waiting = ai.Chat("private", "guess", AiClient.Priority.Notes, canSend: () => settings.CanGuessSpeakerNames);
        Assert.Equal(1, ai.Queued);
        if (change == "cli") settings.AiMode = AiEngineMode.LocalCli;
        else if (change == "optOut") settings.SpeakerNameGuessOn = false;
        else settings.Providers[0].BaseUrl = "https://changed.invalid/v1";
        handler.Release.SetResult();
        await Task.WhenAll(first);
        await Assert.ThrowsAsync<AiException>(() => waiting.WaitAsync(timeout.Token));
        Assert.Equal(first.Length, handler.Calls);
        Assert.Equal(0, ai.Queued);
        settings.AiMode = AiEngineMode.CloudApi;
        Assert.Equal("ok", await ai.Chat("another", "ok", AiClient.Priority.Notes).WaitAsync(timeout.Token));
    }
}
