using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SanqiuTingji.Localization;

namespace SanqiuTingji.Speech;

public static class VideoDownload
{
    public sealed record DownloadedAudio(string Path, string Title);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim InstallGate = new(1);
    private static readonly Regex WebUrlRegex = new(@"https?://[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] NativeAudioExtensions = [".wav", ".m4a", ".mp3", ".aac", ".mp4", ".flac", ".wma"];
    private const string NativeFormatSelector = "bestaudio[ext=m4a]/bestaudio[ext=mp3]/bestaudio[ext=aac]/bestaudio[ext=wav]/best[ext=mp4]";

    /// Extracts and validates an http(s) URL from either a plain link or a share snippet
    /// (e.g. Bilibili's "【视频标题】 https://www.bilibili.com/video/BV...").
    /// Rejects non-web schemes (file://, javascript:) and CLI-like inputs without a web URL.
    public static bool TryExtractWebUrl(string? raw, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("--", StringComparison.Ordinal)) return false;

        if (trimmed.All(ch => ch is >= (char)0x21 and <= (char)0x7E) && TryNormalizeWebUri(trimmed, out var direct))
        {
            url = direct;
            return true;
        }

        foreach (Match match in WebUrlRegex.Matches(trimmed))
        {
            var candidate = TrimTrailingPunctuation(match.Value);
            if (TryNormalizeWebUri(candidate, out var extracted))
            {
                url = extracted;
                return true;
            }
        }
        return false;
    }

    private static bool TryNormalizeWebUri(string candidate, out string normalized)
    {
        normalized = "";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("https" or "http")) return false;
        if (string.IsNullOrWhiteSpace(uri.Host)) return false;
        normalized = candidate;
        return true;
    }

    private static string TrimTrailingPunctuation(string value)
    {
        var end = value.Length;
        while (end > 0)
        {
            var ch = value[end - 1];
            if (ch is '，' or '。' or '；' or '：' or '！' or '？' or '、' or '】' or '》' or '」' or '』' or '）'
                or ',' or '.' or ';' or '!' or '?' or ']' or '}')
            {
                end--;
                continue;
            }
            if (ch == ')')
            {
                var opens = 0;
                var closes = 0;
                for (var i = 0; i < end; i++)
                {
                    if (value[i] == '(') opens++;
                    else if (value[i] == ')') closes++;
                }
                if (closes > opens) { end--; continue; }
            }
            break;
        }
        return value[..end];
    }

    public static Task<DownloadedAudio> Download(string url, string directory, CancellationToken token) =>
        Download(url, directory, token, onStage: null);

    public static async Task<DownloadedAudio> Download(
        string url, string directory, CancellationToken token, Action<string>? onStage)
    {
        token.ThrowIfCancellationRequested();
        if (!TryExtractWebUrl(url, out var cleanUrl) || !Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException(L.T("请输入有效的视频链接（支持粘贴带标题的 B 站/YouTube 分享文案）"));

        var ffmpegPath = Find("ffmpeg.exe");
        var hasFfmpeg = ffmpegPath != null;
        Log.Debug($"video: start host={uri.Host} hasFfmpeg={hasFfmpeg}");

        var executable = Find("yt-dlp.exe");
        if (executable == null)
        {
            onStage?.Invoke("首次使用，正在自动下载 yt-dlp 组件…");
            executable = await Install(token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);

        onStage?.Invoke(hasFfmpeg ? "正在解析并提取音轨…" : "正在直连下载原生音轨（未检测到 FFmpeg）…");
        var result = await Run(executable, cleanUrl, directory, ffmpegPath, direct: false, token).ConfigureAwait(false);
        if (result.Code != 0 && ShouldRetryDirect(uri, result.Error))
        {
            Log.Debug($"video: host={uri.Host} hit 412, retrying without proxy");
            onStage?.Invoke("遇到 B 站防盗链（412），正在绕过代理直连重试…");
            result = await Run(executable, cleanUrl, directory, ffmpegPath, direct: true, token).ConfigureAwait(false);
        }

        var output = FindDownloadedMedia(directory, hasFfmpeg);
        if (result.Code != 0 || output == null)
        {
            var msg = FailureMessage(result.Error, hasFfmpeg);
            Log.Debug($"video: failed host={uri.Host} code={result.Code} hasFfmpeg={hasFfmpeg} hasOutput={output != null}");
            throw new InvalidOperationException(msg);
        }

        var title = uri.Host;
        var titleLines = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = titleLines.Length - 1; i >= 0; i--)
        {
            var line = titleLines[i];
            try
            {
                var parsed = System.Text.Json.JsonSerializer.Deserialize<string>(line.Trim());
                if (!string.IsNullOrWhiteSpace(parsed)) { title = parsed.Trim(); break; }
            }
            catch (System.Text.Json.JsonException) { }
        }
        var sizeKb = 0L;
        try { sizeKb = new FileInfo(output).Length / 1024; } catch { }
        Log.Debug($"video: downloaded host={uri.Host} ext={Path.GetExtension(output)} sizeKb={sizeKb}");
        return new(output, title);
    }

    internal static string? FindDownloadedMedia(string directory, bool preferWav)
    {
        if (!Directory.Exists(directory)) return null;
        if (preferWav)
        {
            var wav = Path.Combine(directory, "media.wav");
            if (File.Exists(wav)) return wav;
        }
        foreach (var ext in NativeAudioExtensions)
        {
            var candidate = Path.Combine(directory, "media" + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return Directory.EnumerateFiles(directory, "media.*")
            .FirstOrDefault(f => NativeAudioExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
    }

    internal static bool ShouldRetryDirect(Uri uri, string error) =>
        (uri.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
         || uri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)
         || uri.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase))
        && Regex.IsMatch(error, @"\b(?:HTTP Error|HTTP|server)\D{0,8}412\b", RegexOptions.IgnoreCase);

    internal static string FailureMessage(string error, bool hasFfmpeg = true)
    {
        var status = Regex.Match(error, @"\bHTTP(?: Error)?\s+(\d{3})\b", RegexOptions.IgnoreCase);
        if (status.Success) return L.F("网站下载请求失败（HTTP {0}），请稍后重试或下载文件后导入", status.Groups[1].Value);
        if (!hasFfmpeg && (error.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase)
            || error.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase)))
            return L.T("该视频需要 FFmpeg 转码音轨。请运行 winget install Gyan.FFmpeg 安装后重试，或下载本地文件导入");
        if (error.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) || error.Contains("ffprobe", StringComparison.OrdinalIgnoreCase))
            return L.T("音轨转换失败，请检查 FFmpeg 是否安装完整");
        if (error.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase))
            return L.T("暂不支持解析该网页链接，请下载音视频文件后导入");
        if (error.Contains("timed out", StringComparison.OrdinalIgnoreCase) || error.Contains("urlopen error", StringComparison.OrdinalIgnoreCase))
            return L.T("连接视频网站超时，请检查网络或代理设置后重试");
        if (error.Contains("Unable to extract", StringComparison.OrdinalIgnoreCase)
            || error.Contains("login", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Sign in", StringComparison.OrdinalIgnoreCase))
            return L.T("该视频需要登录或受站点限制，无法直接拉取，请下载文件后导入");
        return L.T("视频下载失败，请检查链接或网络");
    }

    private static async Task<(int Code, string Output, string Error)> Run(
        string executable, string url, string directory, string? ffmpegPath, bool direct, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        if (direct)
        {
            // Some Bilibili proxy exits receive 412 while the same public video works directly.
            start.ArgumentList.Add("--proxy");
            start.ArgumentList.Add("");
        }
        start.ArgumentList.Add("--ignore-config");
        start.ArgumentList.Add("--no-playlist");
        start.ArgumentList.Add("--no-progress");
        start.ArgumentList.Add("--no-warnings");
        start.ArgumentList.Add("--quiet");
        start.ArgumentList.Add("--no-cache-dir");
        start.ArgumentList.Add("--encoding");
        start.ArgumentList.Add("utf-8");
        start.ArgumentList.Add("--socket-timeout");
        start.ArgumentList.Add("30");

        if (ffmpegPath != null)
        {
            var ffmpegDir = Path.GetDirectoryName(ffmpegPath);
            if (!string.IsNullOrEmpty(ffmpegDir))
            {
                start.ArgumentList.Add("--ffmpeg-location");
                start.ArgumentList.Add(ffmpegDir);
            }
            start.ArgumentList.Add("--format");
            start.ArgumentList.Add("bestaudio/best");
            start.ArgumentList.Add("--extract-audio");
            start.ArgumentList.Add("--audio-format");
            start.ArgumentList.Add("wav");
        }
        else
        {
            // Windows MediaFoundationReader natively decodes m4a/mp3/aac/wav/mp4 (covers Bilibili DASH m4a audio).
            start.ArgumentList.Add("--format");
            start.ArgumentList.Add(NativeFormatSelector);
        }

        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(Path.Combine(directory, "media.%(ext)s"));
        start.ArgumentList.Add("--print");
        start.ArgumentList.Add("after_move:%(title)j");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(url);

        using var process = Process.Start(start) ?? throw new InvalidOperationException(L.T("视频下载失败，请检查链接或网络"));
        using var registration = token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (process.ExitCode, await stdout, await stderr);
    }

    internal static string? Find(string name)
    {
        var bundled = Path.Combine(Paths.Local, "tools", name);
        if (File.Exists(bundled)) return bundled;

        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = raw.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
            catch (ArgumentException) { }
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var extra in new[]
        {
            Path.Combine(local, "Microsoft", "WinGet", "Links", name),
            Path.Combine(profile, "scoop", "shims", name),
            Path.Combine(@"C:\ProgramData\chocolatey\bin", name),
        })
        {
            if (File.Exists(extra)) return extra;
        }
        return null;
    }

    private static async Task<string> Install(CancellationToken token)
    {
        await InstallGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var directory = Path.Combine(Paths.Local, "tools");
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "yt-dlp.exe");
            if (File.Exists(target)) return target;

            const string release = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
            Log.Debug("video: installing yt-dlp.exe from GitHub release");
            string sums;
            try
            {
                using var metaCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                metaCts.CancelAfter(TimeSpan.FromSeconds(30));
                sums = await Http.GetStringAsync(release + "SHA2-256SUMS", metaCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                Log.Debug("video: yt-dlp checksum fetch timed out");
                throw new InvalidOperationException(L.T("自动下载 yt-dlp 组件超时（无法连接 GitHub），请检查网络/代理后重试，或下载本地音视频文件导入"));
            }
            catch (HttpRequestException e)
            {
                Log.Debug($"video: yt-dlp checksum fetch failed ({e.StatusCode})");
                throw new InvalidOperationException(L.T("自动下载 yt-dlp 组件失败（无法连接 GitHub），请检查网络/代理后重试，或下载本地音视频文件导入"));
            }

            var expected = sums.Split('\n')
                .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(parts => parts.Length == 2 && parts[1].TrimStart('*') == "yt-dlp.exe")?[0]
                ?? throw new InvalidDataException("yt-dlp checksum entry not found");

            var temporary = target + ".tmp";
            try
            {
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                headCts.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await Http.GetAsync(release + "yt-dlp.exe", HttpCompletionOption.ResponseHeadersRead, headCts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using (var file = File.Create(temporary))
                    await response.Content.CopyToAsync(file, token).ConfigureAwait(false);
                await using (var file = File.OpenRead(temporary))
                {
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
                    if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(L.T("yt-dlp 下载校验失败，请稍后重试"));
                }
                File.Move(temporary, target, true);
                Log.Debug("video: yt-dlp.exe installed");
                return target;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                Log.Debug("video: yt-dlp binary download timed out");
                throw new InvalidOperationException(L.T("自动下载 yt-dlp 组件超时（无法连接 GitHub），请检查网络/代理后重试，或下载本地音视频文件导入"));
            }
            catch (HttpRequestException e)
            {
                Log.Debug($"video: yt-dlp binary download failed ({e.StatusCode})");
                throw new InvalidOperationException(L.T("自动下载 yt-dlp 组件失败（无法连接 GitHub），请检查网络/代理后重试，或下载本地音视频文件导入"));
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    try { File.Delete(temporary); } catch { }
                }
            }
        }
        finally
        {
            InstallGate.Release();
        }
    }
}
