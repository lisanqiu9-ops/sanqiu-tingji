using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SanqiuTingji.Localization;

namespace SanqiuTingji.Speech;

public sealed record VideoDownloadOptions(
    VideoCookieSource CookieMode = VideoCookieSource.None,
    string? CookieFile = null,
    string? CookieBrowser = null)
{
    public bool HasCookie =>
        (CookieMode == VideoCookieSource.File && !string.IsNullOrWhiteSpace(CookieFile))
        || (CookieMode == VideoCookieSource.Browser && !string.IsNullOrWhiteSpace(CookieBrowser));
}

public static class VideoDownload
{
    public sealed record DownloadedAudio(string Path, string Title);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim InstallGate = new(1);
    private static readonly Regex WebUrlRegex = new(@"https?://[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LogUrlRegex = new(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LogWinPathRegex = new(@"[A-Za-z]:\\[^\s""']+", RegexOptions.Compiled);
    private static readonly Regex LogSecretRegex = new(@"\b(?:cookie|token|session|auth|key|sig|password)\s*[=:]\s*\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] NativeAudioExtensions = [".wav", ".m4a", ".mp3", ".aac", ".mp4", ".flac", ".wma"];
    private static readonly HashSet<string> AllowedCookieBrowsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "firefox", "edge", "chrome", "brave", "chromium", "vivaldi", "opera",
    };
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
        Download(url, directory, token, onStage: null, options: null);

    public static Task<DownloadedAudio> Download(
        string url, string directory, CancellationToken token, Action<string>? onStage) =>
        Download(url, directory, token, onStage, options: null);

    public static async Task<DownloadedAudio> Download(
        string url, string directory, CancellationToken token, Action<string>? onStage, VideoDownloadOptions? options)
    {
        token.ThrowIfCancellationRequested();
        if (!TryExtractWebUrl(url, out var cleanUrl) || !Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException(L.T("请输入有效的视频链接（支持粘贴带标题的 B 站 / YouTube / 抖音分享文案）"));

        var opts = options ?? new VideoDownloadOptions();
        string? sourceCookieFile = null;
        string? cookieBrowser = null;
        if (opts.CookieMode == VideoCookieSource.File)
        {
            var candidate = opts.CookieFile?.Trim();
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                throw new InvalidOperationException(L.T("指定的 Cookie 文件不存在，请在「导入音视频 → 站点 Cookie」中重新选择或关闭 Cookie"));
            sourceCookieFile = candidate;
        }
        else if (opts.CookieMode == VideoCookieSource.Browser)
        {
            cookieBrowser = NormalizeBrowserName(opts.CookieBrowser);
        }

        var ffmpegPath = Find("ffmpeg.exe");
        var hasFfmpeg = ffmpegPath != null;
        var jsRuntime = FindJsRuntime();
        var cookieTag = sourceCookieFile != null ? "file" : cookieBrowser != null ? $"browser:{cookieBrowser}" : "none";
        Log.Debug($"video: start host={uri.Host} hasFfmpeg={hasFfmpeg} js={jsRuntime?.Name ?? "none"} cookie={cookieTag}");

        var executable = Find("yt-dlp.exe");
        if (executable == null)
        {
            onStage?.Invoke("首次使用，正在自动下载 yt-dlp 组件…");
            executable = await Install(token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);

        string? tempCookieFile = null;
        try
        {
            if (sourceCookieFile != null)
            {
                // Copy into tempDir so yt-dlp's cookie-jar write-back never modifies or fails on the user's original file.
                tempCookieFile = Path.Combine(directory, "cookies.tmp.txt");
                File.Copy(sourceCookieFile, tempCookieFile, overwrite: true);
            }

            var cookieHint = sourceCookieFile != null || cookieBrowser != null ? "（带站点 Cookie）" : "";
            onStage?.Invoke(hasFfmpeg
                ? $"正在解析并提取音轨{cookieHint}…"
                : $"正在直连下载原生音轨{cookieHint}（未检测到 FFmpeg）…");
            var result = await Run(
                executable, cleanUrl, directory, ffmpegPath, jsRuntime, tempCookieFile, cookieBrowser, direct: false, token).ConfigureAwait(false);
            if (result.Code != 0 && ShouldRetryDirect(uri, result.Error))
            {
                Log.Debug($"video: host={uri.Host} hit 412, retrying without proxy");
                onStage?.Invoke("遇到 B 站防盗链（412），正在绕过代理直连重试…");
                result = await Run(
                    executable, cleanUrl, directory, ffmpegPath, jsRuntime, tempCookieFile, cookieBrowser, direct: true, token).ConfigureAwait(false);
            }

            var output = FindDownloadedMedia(directory, hasFfmpeg);
            if (result.Code != 0 || output == null)
            {
                var msg = FailureMessage(result.Error, hasFfmpeg, opts, uri.Host);
                var reason = SanitizeErrorForLog(result.Error);
                Log.Debug($"video: failed host={uri.Host} code={result.Code} hasFfmpeg={hasFfmpeg} hasOutput={output != null} cookie={cookieTag} js={jsRuntime?.Name ?? "none"} reason={reason}");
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
            Log.Debug($"video: downloaded host={uri.Host} ext={Path.GetExtension(output)} sizeKb={sizeKb} cookie={cookieTag}");
            return new(output, title);
        }
        finally
        {
            if (tempCookieFile != null && File.Exists(tempCookieFile))
            {
                try { File.Delete(tempCookieFile); } catch { }
            }
        }
    }

    public static string? NormalizeBrowserName(string? browser)
    {
        if (string.IsNullOrWhiteSpace(browser)) return null;
        var clean = browser.Trim().ToLowerInvariant();
        return AllowedCookieBrowsers.Contains(clean) ? clean : null;
    }

    internal static (string Name, string Path)? FindJsRuntime()
    {
        foreach (var (name, exe) in new[] { ("deno", "deno.exe"), ("node", "node.exe"), ("bun", "bun.exe") })
        {
            if (Find(exe) is { } path) return (name, path);
        }
        return null;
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

    internal static string SanitizeErrorForLog(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "none";
        var lines = error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? picked = null;
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (lines[i].Contains("ERROR:", StringComparison.OrdinalIgnoreCase)) { picked = lines[i]; break; }
        }
        if (picked == null)
        {
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                if (lines[i].Contains("WARNING:", StringComparison.OrdinalIgnoreCase)) { picked = lines[i]; break; }
            }
        }
        picked ??= lines.Length > 0 ? lines[^1] : "none";
        picked = LogUrlRegex.Replace(picked, "<url>");
        picked = LogWinPathRegex.Replace(picked, "<path>");
        picked = LogSecretRegex.Replace(picked, "<redacted>");
        picked = Regex.Replace(picked, @"\s+", " ").Trim();
        return picked.Length > 140 ? picked[..140] + "…" : picked;
    }

    internal static string FailureMessage(
        string error, bool hasFfmpeg = true, VideoDownloadOptions? options = null, string? host = null)
    {
        var hasCookie = options?.HasCookie == true;
        var isDouyin = (!string.IsNullOrWhiteSpace(host)
                && (host.Contains("douyin.com", StringComparison.OrdinalIgnoreCase)
                    || host.Contains("iesdouyin.com", StringComparison.OrdinalIgnoreCase)))
            || error.Contains("[Douyin]", StringComparison.OrdinalIgnoreCase);

        if (error.Contains("Failed to decrypt with DPAPI", StringComparison.OrdinalIgnoreCase)
            || error.Contains("App-Bound", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Could not copy Chrome cookie database", StringComparison.OrdinalIgnoreCase)
            || (error.Contains("could not find", StringComparison.OrdinalIgnoreCase) && error.Contains("cookies database", StringComparison.OrdinalIgnoreCase))
            || (error.Contains("PermissionError", StringComparison.OrdinalIgnoreCase) && error.Contains("Cookies", StringComparison.OrdinalIgnoreCase)))
            return L.T("读取浏览器 Cookie 失败（Windows 版 Edge/Chrome 可能加密或锁定了 Cookie 库）。请在「导入音视频 → 站点 Cookie」中改用「cookies.txt 文件」或 Firefox 后重试");

        if (error.Contains("does not look like a Netscape format cookies file", StringComparison.OrdinalIgnoreCase)
            || error.Contains("MozillaCookieJar", StringComparison.OrdinalIgnoreCase)
            || (error.Contains("LoadError", StringComparison.OrdinalIgnoreCase) && error.Contains("cookie", StringComparison.OrdinalIgnoreCase)))
            return L.T("Cookie 文件格式无效，请确认已用浏览器扩展导出标准 Netscape 格式的 cookies.txt");

        if (error.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase)
            || error.Contains("not a bot", StringComparison.OrdinalIgnoreCase)
            || (error.Contains("[youtube]", StringComparison.OrdinalIgnoreCase)
                && (error.Contains("Sign in", StringComparison.OrdinalIgnoreCase) || error.Contains("login", StringComparison.OrdinalIgnoreCase))))
            return hasCookie
                ? L.T("YouTube 登录验证未通过（当前 Cookie 可能已过期或未登录 YouTube）。请重新导出 cookies.txt 后重试，或下载本地文件导入")
                : L.T("YouTube 要求登录验证（常见于代理出口 IP）。请在「导入音视频 → 站点 Cookie」中配置 cookies.txt 后重试，或下载本地文件导入");

        if (error.Contains("Fresh cookies", StringComparison.OrdinalIgnoreCase)
            || (isDouyin && (error.Contains("403", StringComparison.OrdinalIgnoreCase)
                || error.Contains("cookies", StringComparison.OrdinalIgnoreCase)
                || error.Contains("detail", StringComparison.OrdinalIgnoreCase))))
            return hasCookie
                ? L.T("抖音拒绝了当前 Cookie（可能触发风控或会话已过期）。建议先保存本地视频导入，或直接点「开始收听」边播边转写")
                : L.T("抖音限制匿名直接下载，需要浏览器会话 Cookie。可在「导入音视频 → 站点 Cookie」中配置 cookies.txt 尝试，或直接保存本地视频导入 / 点「开始收听」边播边转写");

        var status = Regex.Match(error, @"\bHTTP(?: Error)?\s+(\d{3})\b", RegexOptions.IgnoreCase);
        if (status.Success)
        {
            if (status.Groups[1].Value == "403" && !hasCookie)
                return L.T("网站拒绝直接访问（HTTP 403）。可在「导入音视频 → 站点 Cookie」中配置 cookies.txt 后重试，或下载文件后导入");
            return L.F("网站下载请求失败（HTTP {0}），请稍后重试或下载文件后导入", status.Groups[1].Value);
        }

        if (!hasFfmpeg && (error.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase)
            || error.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase)))
            return L.T("该视频需要 FFmpeg 转码音轨。请运行 winget install Gyan.FFmpeg 安装后重试，或下载本地文件导入");
        if (error.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) || error.Contains("ffprobe", StringComparison.OrdinalIgnoreCase))
            return L.T("音轨转换失败，请检查 FFmpeg 是否安装完整");
        if (error.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase))
            return L.T("暂不支持解析该网页链接，请下载音视频文件后导入");
        if (error.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || error.Contains("urlopen error", StringComparison.OrdinalIgnoreCase)
            || error.Contains("ConnectionResetError", StringComparison.OrdinalIgnoreCase)
            || error.Contains("RemoteDisconnected", StringComparison.OrdinalIgnoreCase))
            return L.T("连接视频网站超时，请检查网络或代理设置后重试");
        if (error.Contains("Unable to extract", StringComparison.OrdinalIgnoreCase)
            || error.Contains("login", StringComparison.OrdinalIgnoreCase)
            || error.Contains("logged in", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Sign in", StringComparison.OrdinalIgnoreCase)
            || error.Contains("cookies", StringComparison.OrdinalIgnoreCase)
            || error.Contains("authentication", StringComparison.OrdinalIgnoreCase))
            return hasCookie
                ? L.T("该视频需要登录或受站点限制（当前 Cookie 可能已过期），请更新 cookies.txt 或下载本地文件导入")
                : L.T("该视频需要登录或受站点限制，请在「导入音视频 → 站点 Cookie」中配置 cookies.txt 后重试，或下载本地文件导入");
        return L.T("视频下载失败，请检查链接或网络");
    }

    internal static List<string> BuildYtDlpArguments(
        string url, string directory, string? ffmpegPath,
        (string Name, string Path)? jsRuntime,
        string? cookieFile, string? cookieBrowser, bool direct)
    {
        var args = new List<string>();
        if (direct)
        {
            // Some Bilibili proxy exits receive 412 while the same public video works directly.
            args.Add("--proxy");
            args.Add("");
        }
        args.Add("--ignore-config");
        args.Add("--no-playlist");
        args.Add("--no-progress");
        args.Add("--quiet");
        args.Add("--no-cache-dir");
        args.Add("--encoding");
        args.Add("utf-8");
        args.Add("--socket-timeout");
        args.Add("30");

        if (jsRuntime is { } js)
        {
            args.Add("--js-runtimes");
            args.Add($"{js.Name}:{js.Path}");
        }

        if (!string.IsNullOrWhiteSpace(cookieFile))
        {
            args.Add("--cookies");
            args.Add(cookieFile);
        }
        else if (NormalizeBrowserName(cookieBrowser) is { } browser)
        {
            args.Add("--cookies-from-browser");
            args.Add(browser);
        }

        if (ffmpegPath != null)
        {
            var ffmpegDir = Path.GetDirectoryName(ffmpegPath);
            if (!string.IsNullOrEmpty(ffmpegDir))
            {
                args.Add("--ffmpeg-location");
                args.Add(ffmpegDir);
            }
            args.Add("--format");
            args.Add("bestaudio/best");
            args.Add("--extract-audio");
            args.Add("--audio-format");
            args.Add("wav");
        }
        else
        {
            // Windows MediaFoundationReader natively decodes m4a/mp3/aac/wav/mp4 (covers Bilibili DASH m4a & Douyin/YouTube single-stream formats).
            args.Add("--format");
            args.Add(NativeFormatSelector);
        }

        args.Add("--output");
        args.Add(Path.Combine(directory, "media.%(ext)s"));
        args.Add("--print");
        args.Add("after_move:%(title)j");
        args.Add("--");
        args.Add(url);
        return args;
    }

    private static async Task<(int Code, string Output, string Error)> Run(
        string executable, string url, string directory, string? ffmpegPath,
        (string Name, string Path)? jsRuntime, string? cookieFile, string? cookieBrowser,
        bool direct, CancellationToken token)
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
        foreach (var arg in BuildYtDlpArguments(url, directory, ffmpegPath, jsRuntime, cookieFile, cookieBrowser, direct))
            start.ArgumentList.Add(arg);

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
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        foreach (var extra in new[]
        {
            Path.Combine(local, "Microsoft", "WinGet", "Links", name),
            Path.Combine(profile, "scoop", "shims", name),
            Path.Combine(@"C:\ProgramData\chocolatey\bin", name),
            Path.Combine(programFiles, "nodejs", name),
            Path.Combine(programFilesX86, "nodejs", name),
            Path.Combine(local, "Programs", "nodejs", name),
            Path.Combine(profile, ".deno", "bin", name),
            Path.Combine(profile, ".bun", "bin", name),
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
