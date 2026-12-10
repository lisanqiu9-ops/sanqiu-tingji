using SanqiuTingji.Speech;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Xunit;

namespace SanqiuTingji.Tests;

/// A model published again upstream (same weights, new bytes) must still install, and a copy of the
/// earlier file already on disk must stay accepted.
public class ModelStoreTests
{
    private static ModelStore.ModelFile Speaker => ModelStore.Files.Single(f => f.RelativePath.Contains("campplus"));
    private static ModelStore.ModelFile Vad => ModelStore.Files.Single(f => f.RelativePath == "silero_vad.onnx");

    [Fact]
    public void TheSpeakerModelAcceptsTheFileHostedNowAndTheEarlierOne()
    {
        Assert.True(Speaker.Matches(28_281_139, "e6af4d4c444f3dab01d991bb9b7d5af98eb979e329f6c8880a19d5553561ed25"));
        Assert.True(Speaker.Matches(28_281_138, "f682b514c05d947ee3fa91cd6ec6c5c7543479a128373fa29b1faedccd21fd11"));
    }

    [Fact]
    public void AnyOtherFileIsRefused()
    {
        // Size and hash have to belong to the same version.
        Assert.False(Speaker.Matches(28_281_139, "f682b514c05d947ee3fa91cd6ec6c5c7543479a128373fa29b1faedccd21fd11"));
        Assert.False(Speaker.Matches(28_281_139, new string('0', 64)));
        Assert.False(Speaker.Fits(28_281_140));
    }

    [Fact]
    public void EveryModelPinsAFullHash()
    {
        foreach (var f in ModelStore.Files)
            Assert.All(f.Versions, v => Assert.Matches("^[0-9a-f]{64}$", v.Sha256));
    }

    [Fact]
    public void EveryModelTriesChinaDirectMirrorBeforeForeignHosts()
    {
        foreach (var f in ModelStore.Files)
        {
            Assert.NotEmpty(f.Urls);
            var firstHost = new Uri(f.Urls[0]).Host;
            Assert.True(
                firstHost.EndsWith("modelscope.cn", StringComparison.OrdinalIgnoreCase)
                || firstHost.Equals("tingji.liwu.dpdns.org", StringComparison.OrdinalIgnoreCase),
                $"{f.RelativePath} first host was {firstHost}");
            Assert.Contains(f.Urls, u => new Uri(u).Host.Equals("tingji.liwu.dpdns.org", StringComparison.OrdinalIgnoreCase));
        }
        // Silero VAD now has verified dual ModelScope China CDN mirrors ahead of edge proxy.
        Assert.EndsWith("modelscope.cn", new Uri(Vad.Urls[0]).Host, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("modelscope.cn", new Uri(Vad.Urls[1]).Host, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BundledModelsDirectoryCopiesVerifiedFilesOffline()
    {
        var temp = CreateTempDir();
        try
        {
            var targetRoot = Path.Combine(temp, "target");
            var seedRoot = Path.Combine(temp, "seed");
            Directory.CreateDirectory(seedRoot);
            // Put a bad file (wrong size/hash) in seed: must be ignored, never copied.
            File.WriteAllBytes(Path.Combine(seedRoot, "silero_vad.onnx"), [1, 2, 3, 4]);

            var store = new ModelStore(targetRoot, seedRoot);
            Assert.Equal(0, await store.TryImportBundledAsync());
            Assert.False(File.Exists(store.Vad));
        }
        finally { Cleanup(temp); }
    }

    [Fact]
    public async Task ResumesSameUrlAcrossRepeatedMidStreamTruncations()
    {
        var temp = CreateTempDir();
        try
        {
            var payload = MakePayload(12_000, seed: 42);
            var hash = Sha256Hex(payload);
            var file = new ModelStore.ModelFile(
                "demo/model.onnx",
                ["https://primary.test/model.onnx", "https://fallback.test/model.onnx"],
                payload.Length,
                hash);

            var primaryHits = 0;
            var fallbackHits = 0;
            using var handler = new StubHandler(req =>
            {
                if (req.RequestUri!.Host == "fallback.test")
                {
                    fallbackHits++;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                primaryHits++;
                var from = req.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
                // Truncate each transfer to at most 4,500 bytes (simulating mid-stream EOF in China).
                var chunk = (int)Math.Min(4_500, payload.Length - from);
                var slice = payload.AsSpan((int)from, chunk).ToArray();
                var resp = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(slice),
                };
                if (from > 0)
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
                else
                    resp.Content.Headers.ContentLength = payload.Length;
                return resp;
            });

            var store = new ModelStore(temp, null, [file], handler, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.Zero);
            await store.Download((IProgress<ModelStore.DownloadProgress>?)null, CancellationToken.None);

            Assert.True(store.Ready);
            Assert.Equal(3, primaryHits);
            Assert.Equal(0, fallbackHits);
            Assert.Equal(payload, File.ReadAllBytes(store.PathOf("demo/model.onnx")));
            Assert.False(File.Exists(store.PathOf("demo/model.onnx") + ".part"));
        }
        finally { Cleanup(temp); }
    }

    [Fact]
    public async Task ResumesAfterMidStreamStallTimeoutWithoutRestarting()
    {
        var temp = CreateTempDir();
        try
        {
            var payload = MakePayload(10_000, seed: 7);
            var hash = Sha256Hex(payload);
            var file = new ModelStore.ModelFile(
                "speaker.onnx",
                ["https://mirror.test/speaker.onnx"],
                payload.Length,
                hash);

            var observedRanges = new List<long?>();
            var call = 0;
            using var handler = new StubHandler(req =>
            {
                call++;
                var from = req.Headers.Range?.Ranges.FirstOrDefault()?.From;
                observedRanges.Add(from);
                if (call == 1)
                {
                    // Deliver first 6,000 bytes, then stall forever until stallTimeout fires.
                    var stream = new StallAfterChunkStream(payload[..6_000]);
                    var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
                    resp.Content.Headers.ContentLength = payload.Length;
                    return resp;
                }

                var start = (int)(from ?? 0);
                var tail = payload[start..];
                var resumeResp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(tail),
                };
                resumeResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, payload.Length - 1, payload.Length);
                return resumeResp;
            });

            var store = new ModelStore(temp, null, [file], handler, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(120), TimeSpan.Zero);
            await store.Download((IProgress<ModelStore.DownloadProgress>?)null, CancellationToken.None);

            Assert.True(store.Ready);
            Assert.Equal([null, 6_000L], observedRanges);
            Assert.Equal(payload, File.ReadAllBytes(store.PathOf("speaker.onnx")));
        }
        finally { Cleanup(temp); }
    }

    [Fact]
    public async Task RecoversFromCrossVersionPartMismatchOnWorkingMirror()
    {
        var temp = CreateTempDir();
        try
        {
            var v1 = MakePayload(8_000, seed: 11);
            var v2 = MakePayload(8_000, seed: 22);
            var file = new ModelStore.ModelFile(
                "speaker.onnx",
                ["https://working.test/speaker.onnx"],
                v1.Length, Sha256Hex(v1),
                (v2.Length, Sha256Hex(v2)));

            // Seed a stale `.part` containing the first half of v1 while the server hosts v2.
            Directory.CreateDirectory(temp);
            File.WriteAllBytes(Path.Combine(temp, "speaker.onnx.part"), v1[..4_000]);

            var hits = 0;
            using var handler = new StubHandler(req =>
            {
                hits++;
                var from = (int)(req.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0);
                var resp = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(v2[from..]),
                };
                if (from > 0)
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, v2.Length - 1, v2.Length);
                else
                    resp.Content.Headers.ContentLength = v2.Length;
                return resp;
            });

            var store = new ModelStore(temp, null, [file], handler, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.Zero);
            await store.Download((IProgress<ModelStore.DownloadProgress>?)null, CancellationToken.None);

            Assert.True(store.Ready);
            Assert.Equal(2, hits); // 1st resumed & detected mismatch, 2nd re-downloaded clean on same host.
            Assert.Equal(v2, File.ReadAllBytes(store.PathOf("speaker.onnx")));
        }
        finally { Cleanup(temp); }
    }

    [Fact]
    public async Task CaptivePortalHtmlDoesNotDestroyExistingPart()
    {
        var temp = CreateTempDir();
        try
        {
            var payload = MakePayload(6_000, seed: 99);
            var file = new ModelStore.ModelFile(
                "vad.onnx",
                ["https://portal.test/vad.onnx", "https://good.test/vad.onnx"],
                payload.Length,
                Sha256Hex(payload));

            Directory.CreateDirectory(temp);
            File.WriteAllBytes(Path.Combine(temp, "vad.onnx.part"), payload[..4_000]);

            long? goodRangeStart = null;
            using var handler = new StubHandler(req =>
            {
                if (req.RequestUri!.Host == "portal.test")
                {
                    var html = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("<html><body>Please log in to Wi-Fi</body></html>"),
                    };
                    return html;
                }

                goodRangeStart = req.Headers.Range?.Ranges.FirstOrDefault()?.From;
                var start = (int)(goodRangeStart ?? 0);
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[start..]),
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, payload.Length - 1, payload.Length);
                return resp;
            });

            var store = new ModelStore(temp, null, [file], handler, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.Zero);
            await store.Download((IProgress<ModelStore.DownloadProgress>?)null, CancellationToken.None);

            Assert.True(store.Ready);
            Assert.Equal(4_000L, goodRangeStart);
            Assert.Equal(payload, File.ReadAllBytes(store.PathOf("vad.onnx")));
        }
        finally { Cleanup(temp); }
    }

    [Fact]
    public async Task TryImportFromSupportsFlatFolderAndSelfDirectory()
    {
        var temp = CreateTempDir();
        try
        {
            var targetRoot = Path.Combine(temp, "target");
            var flatSeed = Path.Combine(temp, "flat");
            Directory.CreateDirectory(flatSeed);

            var dataA = MakePayload(2_048, seed: 1);
            var dataB = MakePayload(1_024, seed: 2);
            var files = new ModelStore.ModelFile[]
            {
                new("sense-voice/model.int8.onnx", ["https://unused.test/a"], dataA.Length, Sha256Hex(dataA)),
                new("silero_vad.onnx", ["https://unused.test/b"], dataB.Length, Sha256Hex(dataB)),
            };

            // Only put the nested file flat in `flatSeed`; leave the second file missing first.
            File.WriteAllBytes(Path.Combine(flatSeed, "model.int8.onnx"), dataA);
            Directory.CreateDirectory(Path.Combine(targetRoot, "sense-voice"));
            File.WriteAllBytes(Path.Combine(targetRoot, "sense-voice", "model.int8.onnx.part"), [9, 9, 9]);

            var store = new ModelStore(targetRoot, null, files);
            var first = await store.TryImportFromAsync(flatSeed);
            Assert.Equal(1, first.Imported);
            Assert.Equal(0, first.AlreadyReady);
            Assert.Equal(1, first.Missing);
            Assert.False(store.Ready);
            Assert.False(File.Exists(Path.Combine(targetRoot, "sense-voice", "model.int8.onnx.part")));

            // User manually places the second file right into targetRoot without `.ok`, then imports targetRoot itself.
            File.WriteAllBytes(Path.Combine(targetRoot, "silero_vad.onnx"), dataB);
            var second = await store.TryImportFromAsync(targetRoot);
            Assert.Equal(1, second.Imported);
            Assert.Equal(1, second.AlreadyReady);
            Assert.Equal(0, second.Missing);
            Assert.True(store.Ready);
        }
        finally { Cleanup(temp); }
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "sanqiutingji-models-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Cleanup(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private static byte[] MakePayload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StallAfterChunkStream(byte[] firstChunk) : Stream
    {
        private bool sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sent)
            {
                sent = true;
                var n = Math.Min(buffer.Length, firstChunk.Length);
                firstChunk.AsMemory(0, n).CopyTo(buffer);
                return n;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
