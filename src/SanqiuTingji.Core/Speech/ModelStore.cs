using SanqiuTingji.Localization;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace SanqiuTingji.Speech;

/// The on-device models: SenseVoice (speech recognition for zh/en/ja/ko/yue, k2-fsa, Apache-2.0),
/// Silero VAD (MIT), and 3D-Speaker CAM++ (Apache-2.0). Downloaded on first use with China-direct
/// mirrors first (ModelScope + tingji.liwu.dpdns.org edge proxy) and automatic per-source Range
/// resume, or reused directly from an adjacent offline `models/` directory or manual import.
public sealed class ModelStore
{
    /// `Also`: the same model as published again upstream (re-exported, same weights), any of which
    /// is accepted: the hosts serve only the latest, so pinning one alone fails every new install.
    public sealed record ModelFile(string RelativePath, string[] Urls, long Size, string Sha256, params (long Size, string Sha256)[] Also)
    {
        public IEnumerable<(long Size, string Sha256)> Versions => Also.Prepend((Size, Sha256));
        public bool Fits(long length) => Versions.Any(v => v.Size == length);
        public bool Matches(long length, string sha256) => Versions.Any(v => v.Size == length && v.Sha256 == sha256);
    }

    public sealed record DownloadProgress(
        long Done,
        long Total,
        int FileIndex,
        int FileCount,
        string FileName,
        string? SourceHost = null,
        double BytesPerSecond = 0,
        string? Note = null);

    public sealed record ImportResult(int Imported, int AlreadyReady, int Missing);

    private const string MirrorBase = "https://tingji.liwu.dpdns.org/models/";
    private const string ModelScopeSenseVoice = "https://www.modelscope.cn/models/gomodels/sherpa/resolve/master/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/";
    private const string ModelScopeSenseVoiceAlt = "https://www.modelscope.cn/models/pengzhendong/sherpa-onnx-sense-voice-zh-en-ja-ko-yue/resolve/master/";
    private const string ModelScopeVad = "https://www.modelscope.cn/models/manyeyes/silero-vad-onnx/resolve/master/silero_vad.onnx";
    private const string ModelScopeVadAlt = "https://www.modelscope.cn/models/pengzhendong/silero-vad/resolve/master/v4/silero_vad.onnx";
    private const string SenseVoice = "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/";
    private const string SpeakerFile = "3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx";

    private static readonly TimeSpan DefaultHeaderTimeout = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(800);
    private const int MaxStagnantRetriesPerUrl = 3;
    private const int MaxAttemptsPerUrl = 16;

    public static readonly ModelFile[] Files =
    [
        new("sense-voice/model.int8.onnx",
            [
                $"{ModelScopeSenseVoice}model.int8.onnx",
                $"{ModelScopeSenseVoiceAlt}model.int8.onnx",
                $"{MirrorBase}sense-voice/model.int8.onnx",
                $"https://hf-mirror.com/{SenseVoice}model.int8.onnx",
                $"https://huggingface.co/{SenseVoice}model.int8.onnx",
            ],
            239_233_841, "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51"),
        new("sense-voice/tokens.txt",
            [
                $"{ModelScopeSenseVoice}tokens.txt",
                $"{ModelScopeSenseVoiceAlt}tokens.txt",
                $"{MirrorBase}sense-voice/tokens.txt",
                $"https://hf-mirror.com/{SenseVoice}tokens.txt",
                $"https://huggingface.co/{SenseVoice}tokens.txt",
            ],
            315_894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc"),
        // Silero VAD: prefer dual ModelScope China CDN mirrors (SHA-256 verified), then edge proxy / HF.
        new("silero_vad.onnx",
            [
                ModelScopeVad,
                ModelScopeVadAlt,
                $"{MirrorBase}silero_vad.onnx",
                "https://hf-mirror.com/csukuangfj/vad/resolve/main/silero_vad.onnx",
                "https://huggingface.co/csukuangfj/vad/resolve/main/silero_vad.onnx",
            ],
            1_807_522, "a35ebf52fd3ce5f1469b2a36158dba761bc47b973ea3382b3186ca15b1f5af28"),
        // Voiceprints for telling speakers apart: 3D-Speaker CAM++, trained on ~200k Chinese speakers
        // (Apache-2.0). China-direct edge proxy first, then mirror / GitHub Releases / HuggingFace fallback.
        new(SpeakerFile,
            [
                $"{MirrorBase}{SpeakerFile}",
                $"https://hf-mirror.com/csukuangfj/speaker-embedding-models/resolve/main/{SpeakerFile}",
                $"https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/{SpeakerFile}",
                $"https://huggingface.co/csukuangfj/speaker-embedding-models/resolve/main/{SpeakerFile}",
            ],
            28_281_139, "e6af4d4c444f3dab01d991bb9b7d5af98eb979e329f6c8880a19d5553561ed25",
            // The November 2026 re-export changed only AveragePool's count_include_pad flag; its
            // voiceprints equal the earlier file's (1.0000 on 120 clips), so voices kept from it still match.
            (28_281_138, "f682b514c05d947ee3fa91cd6ec6c5c7543479a128373fa29b1faedccd21fd11")),
    ];

    private readonly ModelFile[] files;
    private readonly HttpMessageHandler? injectedHandler;
    private readonly TimeSpan headerTimeout;
    private readonly TimeSpan stallTimeout;
    private readonly TimeSpan retryDelay;

    public string Root { get; }
    /// Optional offline seed directory (e.g. `<AppDir>/models`) checked before hitting the network.
    public string? BundledRoot { get; }

    public ModelStore(string? root = null, string? bundledRoot = null)
        : this(root ?? Paths.Models, bundledRoot ?? Path.Combine(AppContext.BaseDirectory, "models"), Files)
    {
    }

    internal ModelStore(
        string root,
        string? bundledRoot,
        ModelFile[] files,
        HttpMessageHandler? handler = null,
        TimeSpan? headerTimeout = null,
        TimeSpan? stallTimeout = null,
        TimeSpan? retryDelay = null)
    {
        Root = root;
        BundledRoot = bundledRoot;
        this.files = files;
        injectedHandler = handler;
        this.headerTimeout = headerTimeout ?? DefaultHeaderTimeout;
        this.stallTimeout = stallTimeout ?? DefaultStallTimeout;
        this.retryDelay = retryDelay ?? DefaultRetryDelay;
    }

    public string PathOf(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
    public string SenseVoiceModel => PathOf("sense-voice/model.int8.onnx");
    public string SenseVoiceTokens => PathOf("sense-voice/tokens.txt");
    public string Vad => PathOf("silero_vad.onnx");
    public string Speaker => PathOf(SpeakerFile);

    public long TotalBytes => files.Sum(f => f.Size);

    /// Present with the right size; the hash is checked once after download and remembered.
    public bool Ready => files.All(IsReady);

    public static string DisplayName(string relativePath) => relativePath switch
    {
        "sense-voice/model.int8.onnx" => L.T("语音识别主模型"),
        "sense-voice/tokens.txt" => L.T("语音词表"),
        "silero_vad.onnx" => L.T("语音活动检测模型"),
        SpeakerFile => L.T("发言人声纹模型"),
        _ => Path.GetFileName(relativePath),
    };

    private bool IsReady(ModelFile f)
    {
        var target = PathOf(f.RelativePath);
        return new FileInfo(target) is { Exists: true } info
            && f.Fits(info.Length)
            && File.Exists(target + ".ok");
    }

    /// Copies verified model files from an adjacent offline `models/` folder when present.
    public async Task<int> TryImportBundledAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(BundledRoot) || !Directory.Exists(BundledRoot)) return 0;
        var fullRoot = Path.GetFullPath(Root);
        var fullBundled = Path.GetFullPath(BundledRoot);
        if (string.Equals(fullRoot, fullBundled, StringComparison.OrdinalIgnoreCase)) return 0;

        var res = await TryImportFromAsync(fullBundled, ct);
        return res.Imported;
    }

    /// Imports any verified model files found under `sourceFolder`. Accepts:
    /// 1) the standard `models/` layout (`sense-voice/model.int8.onnx`, `silero_vad.onnx`, …),
    /// 2) a parent directory containing a `models/` subfolder, or
    /// 3) a flat folder containing the raw model files directly.
    public async Task<ImportResult> TryImportFromAsync(string sourceFolder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
            return new ImportResult(0, files.Count(IsReady), files.Count(f => !IsReady(f)));

        var fullSource = Path.GetFullPath(sourceFolder);
        var imported = 0;
        var alreadyReady = 0;
        var missing = 0;

        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            var target = PathOf(f.RelativePath);
            if (IsReady(f))
            {
                alreadyReady++;
                continue;
            }

            var seed = FindCandidateSeed(fullSource, f);
            if (seed == null)
            {
                missing++;
                continue;
            }

            var seedInfo = new FileInfo(seed);
            var hash = await Sha256Of(seed, ct);
            if (!f.Matches(seedInfo.Length, hash))
            {
                missing++;
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var fullSeed = Path.GetFullPath(seed);
            var fullTarget = Path.GetFullPath(target);
            if (!string.Equals(fullSeed, fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                var tmp = target + ".import.tmp";
                File.Copy(fullSeed, tmp, overwrite: true);
                File.Move(tmp, fullTarget, overwrite: true);
            }
            await File.WriteAllTextAsync(fullTarget + ".ok", hash, ct);
            TryDeleteQuietly(fullTarget + ".part");
            imported++;
            Log.Debug($"models: {f.RelativePath} imported from local directory");
        }

        return new ImportResult(imported, alreadyReady, missing);
    }

    private static string? FindCandidateSeed(string fullSource, ModelFile f)
    {
        var relNative = f.RelativePath.Replace('/', Path.DirectorySeparatorChar);
        var fileName = Path.GetFileName(relNative);
        string[] candidates =
        [
            Path.Combine(fullSource, relNative),
            Path.Combine(fullSource, "models", relNative),
            Path.Combine(fullSource, fileName),
            Path.Combine(fullSource, "models", fileName),
        ];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates)
        {
            if (!seen.Add(path)) continue;
            if (new FileInfo(path) is { Exists: true } info && f.Fits(info.Length))
                return path;
        }
        return null;
    }

    /// Downloads what is missing. `progress` gets (bytes done, bytes total).
    public Task Download(IProgress<(long Done, long Total)>? progress, CancellationToken ct) =>
        Download(
            progress == null
                ? null
                : new Progress<DownloadProgress>(p => progress.Report((p.Done, p.Total))),
            ct);

    /// Downloads what is missing with detailed file, mirror host, throughput, and retry status.
    public async Task Download(IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        await TryImportBundledAsync(ct);

        var http = CreateHttpClient();
        try
        {
            long doneBefore = 0;
            var totalBytes = TotalBytes;
            for (var idx = 0; idx < files.Length; idx++)
            {
                var f = files[idx];
                var fileNo = idx + 1;
                var label = DisplayName(f.RelativePath);
                var target = PathOf(f.RelativePath);

                if (IsReady(f))
                {
                    doneBefore += f.Size;
                    progress?.Report(new DownloadProgress(doneBefore, totalBytes, fileNo, files.Length, label));
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                // A file already there (put by hand, or from before) only needs its hash checked.
                if (File.Exists(target) && new FileInfo(target).Length is var have && f.Fits(have)
                    && await Sha256Of(target, ct) is var haveHash && f.Matches(have, haveHash))
                {
                    await File.WriteAllTextAsync(target + ".ok", haveHash, ct);
                    TryDeleteQuietly(target + ".part");
                    doneBefore += f.Size;
                    progress?.Report(new DownloadProgress(doneBefore, totalBytes, fileNo, files.Length, label));
                    continue;
                }

                Exception? last = null;
                var ok = false;
                var part = target + ".part";

                for (var urlIdx = 0; urlIdx < f.Urls.Length && !ok; urlIdx++)
                {
                    var url = f.Urls[urlIdx];
                    var host = new Uri(url).Host;
                    var stagnantFailures = 0;
                    var rangeResets = 0;
                    var checksumResets = 0;

                    for (var attempt = 1; attempt <= MaxAttemptsPerUrl; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var beforeBytes = SanitizePartLength(part, f);
                        try
                        {
                            if (!(beforeBytes > 0 && f.Fits(beforeBytes)))
                            {
                                await DownloadOneUrlAsync(
                                    http, url, host, f, part, doneBefore, totalBytes, fileNo, label, progress, ct);
                            }
                            else
                            {
                                progress?.Report(new DownloadProgress(
                                    doneBefore + Math.Min(beforeBytes, f.Size), totalBytes, fileNo, files.Length, label, host, 0, L.T("正在校验文件…")));
                            }

                            var afterLen = PartLength(part);
                            if (!f.Fits(afterLen))
                                throw new IncompleteStreamException(afterLen, f.Versions.Min(v => v.Size));

                            var hash = await Sha256Of(part, ct);
                            if (!f.Matches(afterLen, hash))
                            {
                                TryDeleteQuietly(part);
                                // If we resumed onto a stale or cross-version `.part` (e.g. a 1-byte
                                // difference between upstream mirrors), retry once cleanly on this host.
                                if (beforeBytes > 0 && checksumResets == 0)
                                {
                                    checksumResets++;
                                    Log.Debug($"models: {f.RelativePath} checksum mismatch after resume on {host}, retrying clean");
                                    progress?.Report(new DownloadProgress(
                                        doneBefore, totalBytes, fileNo, files.Length, label, host, 0, L.T("校验不一致，正在重新获取该文件…")));
                                    continue;
                                }
                                throw new FatalUrlException($"checksum mismatch for {f.RelativePath}: {afterLen} bytes, {hash}");
                            }

                            File.Move(part, target, true);
                            await File.WriteAllTextAsync(target + ".ok", hash, ct);
                            ok = true;
                            Log.Debug($"models: {f.RelativePath} downloaded from {host}");
                            break;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (RangeResetException e)
                        {
                            last = e;
                            TryDeleteQuietly(part);
                            if (rangeResets++ == 0)
                            {
                                Log.Debug($"models: {f.RelativePath} range reset on {host}, retrying clean");
                                continue;
                            }
                            break;
                        }
                        catch (FatalUrlException e)
                        {
                            last = e;
                            Log.Debug($"models: {f.RelativePath} from {host} skipped: {e.Message}");
                            break;
                        }
                        catch (Exception e)
                        {
                            last = e;
                            var afterBytes = PartLength(part);
                            var madeProgress = afterBytes > beforeBytes;
                            Log.Debug($"models: {f.RelativePath} from {host} attempt {attempt} failed ({afterBytes}/{f.Size} B): {e.Message}");

                            // Drop any stuck HTTP/2 or half-open pooled socket before resuming.
                            if (injectedHandler == null)
                            {
                                http.Dispose();
                                http = CreateHttpClient();
                            }

                            if (madeProgress)
                            {
                                // As long as bytes keep arriving, keep resuming on this working mirror
                                // instead of abandoning it for unreachable fallback hosts.
                                stagnantFailures = 0;
                                progress?.Report(new DownloadProgress(
                                    doneBefore + Math.Min(afterBytes, f.Size), totalBytes, fileNo, files.Length, label, host, 0,
                                    L.T("连接波动，正在断点续传…")));
                                if (retryDelay > TimeSpan.Zero)
                                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(400, retryDelay.TotalMilliseconds)), ct);
                                continue;
                            }

                            stagnantFailures++;
                            if (stagnantFailures >= MaxStagnantRetriesPerUrl)
                            {
                                if (urlIdx + 1 < f.Urls.Length)
                                {
                                    progress?.Report(new DownloadProgress(
                                        doneBefore + Math.Min(afterBytes, f.Size), totalBytes, fileNo, files.Length, label, host, 0,
                                        L.T("线路超时，正在切换备用源…")));
                                }
                                break;
                            }

                            progress?.Report(new DownloadProgress(
                                doneBefore + Math.Min(afterBytes, f.Size), totalBytes, fileNo, files.Length, label, host, 0,
                                L.T("连接重试中，将自动断点续传…")));
                            if (retryDelay > TimeSpan.Zero)
                                await Task.Delay(TimeSpan.FromMilliseconds(retryDelay.TotalMilliseconds * stagnantFailures), ct);
                        }
                    }
                }

                if (!ok) throw new IOException(L.F("下载 {0} 失败", f.RelativePath), last);
                doneBefore += f.Size;
                progress?.Report(new DownloadProgress(doneBefore, totalBytes, fileNo, files.Length, label));
            }
        }
        finally
        {
            http.Dispose();
        }
    }

    private HttpClient CreateHttpClient()
    {
        HttpMessageHandler handler = injectedHandler ?? new SocketsHttpHandler
        {
            ConnectTimeout = headerTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.None,
        };
        var client = new HttpClient(handler, disposeHandler: injectedHandler == null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SanqiuTingji/1.0");
        return client;
    }

    private async Task DownloadOneUrlAsync(
        HttpClient http,
        string url,
        string host,
        ModelFile f,
        string part,
        long doneBefore,
        long totalBytes,
        int fileNo,
        string label,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        var minExpected = f.Versions.Min(v => v.Size);
        var maxExpected = f.Versions.Max(v => v.Size);
        long existing = SanitizePartLength(part, f);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(headerTimeout);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);

        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            throw new RangeResetException("range not satisfiable, retrying clean");

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden
            or HttpStatusCode.Unauthorized or HttpStatusCode.Gone)
        {
            throw new FatalUrlException($"HTTP {(int)resp.StatusCode} {resp.StatusCode}");
        }

        resp.EnsureSuccessStatusCode();

        var resumed = existing > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
        long? expectedTotal = null;

        if (resumed)
        {
            var cr = resp.Content.Headers.ContentRange;
            if (cr?.From is { } from && from != existing)
                throw new FatalUrlException($"unexpected content-range start {from} (wanted {existing})");
            if (cr?.Length is { } totalLen)
            {
                if (!f.Fits(totalLen))
                    throw new FatalUrlException($"unexpected content-range total {totalLen} for {f.RelativePath}");
                expectedTotal = totalLen;
            }
        }
        else if (resp.Content.Headers.ContentLength is { } cl)
        {
            // Captive portals or error pages often return HTTP 200 with tiny HTML; reject before
            // truncating any partially downloaded `.part` file.
            if (!f.Fits(cl))
                throw new FatalUrlException($"unexpected content-length {cl} for {f.RelativePath}");
            expectedTotal = cl;
        }

        long got = resumed ? existing : 0;
        progress?.Report(new DownloadProgress(doneBefore + Math.Min(got, f.Size), totalBytes, fileNo, files.Length, label, host));

        await using var src = await resp.Content.ReadAsStreamAsync(headerCts.Token);
        await using (var dst = new FileStream(
            part,
            resumed ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            1 << 16,
            useAsync: true))
        {
            var buffer = new byte[1 << 16];
            var speedWatch = Stopwatch.StartNew();
            var reportWatch = Stopwatch.StartNew();
            long bytesThisStream = 0;

            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(stallTimeout);
                int n;
                try
                {
                    n = await src.ReadAsync(buffer, readCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await dst.FlushAsync(CancellationToken.None);
                    throw new TimeoutException($"download stalled (> {(int)stallTimeout.TotalSeconds}s without data)");
                }

                if (n <= 0) break;

                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                got += n;
                bytesThisStream += n;

                if (got > maxExpected + 4096)
                {
                    await dst.DisposeAsync();
                    TryDeleteQuietly(part);
                    throw new FatalUrlException($"unexpected response size for {f.RelativePath} (> {maxExpected} bytes)");
                }

                if (reportWatch.ElapsedMilliseconds >= 150 || got >= minExpected)
                {
                    var elapsedSec = Math.Max(speedWatch.Elapsed.TotalSeconds, 0.05);
                    var speed = bytesThisStream / elapsedSec;
                    progress?.Report(new DownloadProgress(
                        doneBefore + Math.Min(got, f.Size), totalBytes, fileNo, files.Length, label, host, speed));
                    reportWatch.Restart();
                }
            }

            await dst.FlushAsync(ct);
        }

        // Guard against silent mid-stream EOF (common on proxied links in China): keep `.part`
        // intact and let the caller immediately resume with an HTTP Range request.
        var complete = expectedTotal is { } exp ? got == exp : f.Fits(got);
        if (!complete)
            throw new IncompleteStreamException(got, expectedTotal ?? minExpected);
    }

    private static long PartLength(string part) => File.Exists(part) ? new FileInfo(part).Length : 0;

    private static long SanitizePartLength(string part, ModelFile f)
    {
        var maxExpected = f.Versions.Max(v => v.Size);
        var existing = PartLength(part);
        if (existing < 0 || existing > maxExpected)
        {
            TryDeleteQuietly(part);
            return 0;
        }
        return existing;
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task<string> Sha256Of(string file, CancellationToken ct)
    {
        await using var s = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
    }

    private sealed class IncompleteStreamException(long got, long expected)
        : IOException($"stream ended early ({got} / {expected} bytes)");

    private sealed class RangeResetException(string message) : IOException(message);

    private sealed class FatalUrlException(string message) : IOException(message);
}
