using System.Diagnostics;
using System.Text;
using SanqiuTingji;

namespace SanqiuTingji.Tests;

public class SilentProcessTests
{
    private static readonly string Shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CancelUnblocksFullStdinOrOrphanedOutput(bool hidden, bool orphan)
    {
        var marker = Path.GetTempFileName();
        try
        {
            // No real CLI, network or meeting: both helpers sleep for at most 30 seconds even if the test fails.
            var script = orphan
                ? "$p = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 30' -NoNewWindow -PassThru; [IO.File]::WriteAllText($env:PID_MARKER, \"$PID,$($p.Id)\")"
                : "[IO.File]::WriteAllText($env:PID_MARKER, \"$PID,$PID\"); Start-Sleep -Seconds 30";
            using var cts = new CancellationTokenSource();
            var run = SilentProcess.RunAsync(Shell, Args(script), orphan ? null : new string('x', 2_000_000),
                new Dictionary<string, string> { ["PID_MARKER"] = marker }, TimeSpan.FromSeconds(40), cts.Token, hidden);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (new FileInfo(marker).Length == 0 && !run.IsCompleted) await Task.Delay(20, deadline.Token);
                if (run.IsCompleted) await run;
                var ids = File.ReadAllText(marker).Split(',').Select(int.Parse).ToArray();
                using var sleeper = Process.GetProcessById(ids[1]);
                if (orphan)
                {
                    try
                    {
                        using var wrapper = Process.GetProcessById(ids[0]);
                        await wrapper.WaitForExitAsync(deadline.Token);
                    }
                    catch (ArgumentException) { } // Wrapper already exited; descendant still holds stdout/stderr.
                }
                Assert.False(sleeper.HasExited);
                Assert.False(run.IsCompleted);
                cts.Cancel();
                var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(cts.Token, ex.CancellationToken);
                Assert.True(sleeper.WaitForExit(1000));
            }
            finally { cts.Cancel(); }
        }
        finally { File.Delete(marker); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutWhileWritingIsNotReportedAsCallerCancellation(bool hidden)
    {
        var run = SilentProcess.RunAsync(Shell, Args("Start-Sleep -Seconds 30"), new string('x', 2_000_000),
            null, TimeSpan.FromSeconds(1), default, hidden);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(6))));
        await Assert.ThrowsAsync<TimeoutException>(() => run);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NormalExitPreservesUtf8OutputAndExitCode(bool hidden)
    {
        var run = await SilentProcess.RunAsync(Shell, Args("[Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); [Console]::Write([Console]::In.ReadToEnd()); [Console]::Error.Write('错误'); exit 7"),
            "你好", null, TimeSpan.FromSeconds(15), default, hidden);
        Assert.Equal(7, run.ExitCode);
        Assert.Equal("你好", run.Stdout);
        Assert.Equal("错误", run.Stderr);
    }

    private static string[] Args(string script) => ["-NoProfile", "-NonInteractive", "-EncodedCommand",
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script))];
}
