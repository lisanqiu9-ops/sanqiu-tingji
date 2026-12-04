using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SanqiuTingji;

/// Launches local CLI tools on a hidden Win32 desktop (`CreateDesktopW`) with redirected UTF-8
/// pipes and a kill-on-close Job Object, so neither the CLI nor any console grandchild it spawns
/// (such as background updaters, node/cmd wrappers, or conhost) can ever flash a black window on
/// the user's active desktop.
internal static class SilentProcess
{
    private const string HiddenDesktopName = "SanqiuNotesSilentCli";
    private const uint DesktopAccess = 0x000F01FF; // STANDARD_RIGHTS_REQUIRED | READ/WRITE/CREATEWINDOW/CREATEPROCESS
    private const uint HandleFlagInherit = 0x00000001;
    private const uint StartfUseShowWindow = 0x00000001;
    private const uint StartfUseStdHandles = 0x00000100;
    private const short SwHide = 0;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private static readonly object DesktopGate = new();
    private static IntPtr hiddenDesktop;
    private static bool desktopAttempted;

    internal sealed record RunResult(int ExitCode, string Stdout, string Stderr);

    private static string? EnsureHiddenDesktop()
    {
        lock (DesktopGate)
        {
            if (hiddenDesktop != IntPtr.Zero) return HiddenDesktopName;
            if (desktopAttempted) return null;
            desktopAttempted = true;
            hiddenDesktop = CreateDesktopW(HiddenDesktopName, null, IntPtr.Zero, 0, DesktopAccess, IntPtr.Zero);
            if (hiddenDesktop == IntPtr.Zero)
                Log.Debug($"silent-proc: CreateDesktopW failed ({Marshal.GetLastWin32Error()}), falling back");
            return hiddenDesktop != IntPtr.Zero ? HiddenDesktopName : null;
        }
    }

    internal static async Task<RunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? stdinText,
        IReadOnlyDictionary<string, string>? extraEnv,
        TimeSpan timeout,
        CancellationToken ct,
        bool useHiddenDesktop = true)
    {
        ct.ThrowIfCancellationRequested();
        // A null desktop is the no-window fallback. It needs the same job ownership:
        // Process.Kill(entireProcessTree: true) cannot find children after their parent exits.
        var desktop = useHiddenDesktop ? EnsureHiddenDesktop() : null;

        SafeFileHandle? stdinRead = null, stdinWrite = null;
        SafeFileHandle? stdoutRead = null, stdoutWrite = null;
        SafeFileHandle? stderrRead = null, stderrWrite = null;
        IntPtr job = IntPtr.Zero;
        IntPtr procHandle = IntPtr.Zero;
        IntPtr threadHandle = IntPtr.Zero;

        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
            if (!CreatePipe(out stdinRead, out stdinWrite, ref sa, 0) ||
                !CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0) ||
                !CreatePipe(out stderrRead, out stderrWrite, ref sa, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "创建管道失败");

            // Parent ends must NOT be inherited, otherwise EOF is never observed.
            if (!SetHandleInformation(stdinWrite, HandleFlagInherit, 0) ||
                !SetHandleInformation(stdoutRead, HandleFlagInherit, 0) ||
                !SetHandleInformation(stderrRead, HandleFlagInherit, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var commandLine = BuildCommandLine(fileName, arguments);
            var envChars = BuildEnvironmentBlock(extraEnv);
            var envPin = GCHandle.Alloc(envChars, GCHandleType.Pinned);

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOEXW>(),
                lpDesktop = desktop,
                dwFlags = StartfUseStdHandles | StartfUseShowWindow,
                wShowWindow = SwHide,
                hStdInput = stdinRead.DangerousGetHandle(),
                hStdOutput = stdoutWrite.DangerousGetHandle(),
                hStdError = stderrWrite.DangerousGetHandle(),
            };

            const uint createSuspended = 0x00000004;
            var flags = CreateNoWindow | CreateUnicodeEnvironment | createSuspended;
            PROCESS_INFORMATION pi;
            try
            {
                pi = StartWithPipeHandles(commandLine, flags, envPin.AddrOfPinnedObject(), si);
            }
            finally
            {
                envPin.Free();
            }

            procHandle = pi.hProcess;
            threadHandle = pi.hThread;

            // A fast wrapper must not spawn a child before it belongs to our job.
            try
            {
                job = CreateKillOnCloseJob();
                if (!AssignProcessToJobObject(job, procHandle) || ResumeThread(threadHandle) == uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            catch
            {
                TerminateProcess(procHandle, 1);
                throw;
            }

            // Close child ends in parent immediately.
            stdinRead.Dispose(); stdinRead = null;
            stdoutWrite.Dispose(); stdoutWrite = null;
            stderrWrite.Dispose(); stderrWrite = null;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);

            // Kill at the cancellation signal, not only inside WaitForExit: either end of a
            // synchronous anonymous pipe may be blocked, even after the root has exited.
            using var cancelJob = linked.Token.Register(() => TerminateJobObject(job, 1));
            var utf8 = new UTF8Encoding(false);
            using var outStream = new FileStream(stdoutRead, FileAccess.Read, 4096, isAsync: false);
            using var errStream = new FileStream(stderrRead, FileAccess.Read, 4096, isAsync: false);
            using var outReader = new StreamReader(outStream, utf8);
            using var errReader = new StreamReader(errStream, utf8);

            var stdoutTask = Task.Run(() => outReader.ReadToEnd());
            var stderrTask = Task.Run(() => errReader.ReadToEnd());

            using (var inStream = new FileStream(stdinWrite, FileAccess.Write, 1, isAsync: false))
            {
                if (!string.IsNullOrEmpty(stdinText))
                {
                    try
                    {
                        var bytes = utf8.GetBytes(stdinText);
                        await inStream.WriteAsync(bytes).ConfigureAwait(false);
                        await inStream.FlushAsync().ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // Child exited early without reading stdin (e.g. fast script or immediate error);
                        // keep collecting stdout/stderr and exit code instead of masking the real result.
                    }
                }
            }
            stdinWrite = null;

            await Task.WhenAll(stdoutTask, stderrTask, WaitForHandleAsync(procHandle)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (linked.IsCancellationRequested)
                throw new TimeoutException($"本地 CLI 响应超时（>{(int)timeout.TotalSeconds}s）。");

            GetExitCodeProcess(procHandle, out var exitCode);
            return new RunResult((int)exitCode, stdoutTask.Result.Trim(), stderrTask.Result.Trim());
        }
        finally
        {
            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            stdoutRead?.Dispose();
            stdoutWrite?.Dispose();
            stderrRead?.Dispose();
            stderrWrite?.Dispose();
            if (job != IntPtr.Zero) CloseHandle(job);
            if (threadHandle != IntPtr.Zero) CloseHandle(threadHandle);
            if (procHandle != IntPtr.Zero) CloseHandle(procHandle);
        }
    }

    // Without an explicit handle list, a concurrent launch can inherit another call's pipe:
    // killing the intended job then cannot unblock that pipe until the unrelated CLI finishes.
    private static PROCESS_INFORMATION StartWithPipeHandles(string commandLine, uint flags, IntPtr env, STARTUPINFOW si)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var list = Marshal.AllocHGlobal((nint)size);
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var handles = GCHandle.Alloc(new[] { si.hStdInput, si.hStdOutput, si.hStdError }, GCHandleType.Pinned);
                try
                {
                    const int handleList = 0x00020002, extendedStartupInfo = 0x00080000;
                    if (!UpdateProcThreadAttribute(list, 0, handleList, handles.AddrOfPinnedObject(), (nuint)(3 * IntPtr.Size), 0, 0))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    var ex = new STARTUPINFOEXW { StartupInfo = si, AttributeList = list };
                    if (!CreateProcessW(null, new StringBuilder(commandLine), 0, 0, true, flags | extendedStartupInfo,
                        env, null, ref ex, out var pi)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    return pi;
                }
                finally { handles.Free(); }
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally { Marshal.FreeHGlobal(list); }
    }

    private sealed class HandleWaiter : WaitHandle
    {
        public HandleWaiter(IntPtr rawHandle) => SafeWaitHandle = new SafeWaitHandle(rawHandle, ownsHandle: false);
    }

    private static async Task WaitForHandleAsync(IntPtr handle)
    {
        using var waiter = new HandleWaiter(handle);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisteredWaitHandle? reg = null;
        try
        {
            reg = ThreadPool.RegisterWaitForSingleObject(
                waiter,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                tcs,
                Timeout.Infinite,
                executeOnlyOnce: true);
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            reg?.Unregister(null);
        }
    }

    internal static string BuildCommandLine(string fileName, IReadOnlyList<string> arguments)
    {
        // cmd.exe /c strips a single outer quote pair when the inner command contains quoted paths/args.
        // Using `/d /s /c "..."` makes cmd.exe reliably preserve spaces in both the batch path and arguments.
        if (IsCmdExe(fileName) && TryBuildCmdCommandLine(fileName, arguments, out var cmdLine))
            return cmdLine;

        var sb = new StringBuilder();
        sb.Append(QuoteArg(fileName));
        foreach (var arg in arguments)
        {
            sb.Append(' ');
            sb.Append(QuoteArg(arg));
        }
        return sb.ToString();
    }

    private static bool IsCmdExe(string fileName)
    {
        var name = Path.GetFileName(fileName);
        return string.Equals(name, "cmd.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "cmd", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryBuildCmdCommandLine(string fileName, IReadOnlyList<string> arguments, out string commandLine)
    {
        var cIdx = -1;
        for (var i = 0; i < arguments.Count; i++)
        {
            if (string.Equals(arguments[i], "/c", StringComparison.OrdinalIgnoreCase)) { cIdx = i; break; }
        }
        if (cIdx < 0 || cIdx + 1 >= arguments.Count)
        {
            commandLine = "";
            return false;
        }
        var prefix = new StringBuilder();
        prefix.Append(QuoteArg(fileName));
        var hasS = false;
        for (var i = 0; i < cIdx; i++)
        {
            if (string.Equals(arguments[i], "/s", StringComparison.OrdinalIgnoreCase)) hasS = true;
            prefix.Append(' ').Append(arguments[i]);
        }
        if (!hasS) prefix.Append(" /s");
        prefix.Append(" /c \"");
        for (var i = cIdx + 1; i < arguments.Count; i++)
        {
            if (i > cIdx + 1) prefix.Append(' ');
            prefix.Append(QuoteArg(arguments[i]));
        }
        prefix.Append('"');
        commandLine = prefix.ToString();
        return true;
    }

    /// Standard Windows CommandLineToArgvW-compatible argument quoting.
    internal static string QuoteArg(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        var needsQuotes = arg.Any(c => char.IsWhiteSpace(c) || c == '"');
        if (!needsQuotes) return arg;
        var sb = new StringBuilder(arg.Length + 8);
        sb.Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static char[] BuildEnvironmentBlock(IReadOnlyDictionary<string, string>? extraEnv)
    {
        var dict = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v) dict[k] = v;
        }
        if (extraEnv != null)
            foreach (var (k, v) in extraEnv) dict[k] = v;

        var sb = new StringBuilder();
        foreach (var (k, v) in dict)
            sb.Append(k).Append('=').Append(v).Append('\0');
        sb.Append('\0');
        return sb.ToString().ToCharArray();
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            CloseHandle(job);
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string lpszDesktop, string? lpszDevice, IntPtr pDevmode, uint dwFlags, uint dwDesiredAccess, IntPtr lpsa);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEXW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, uint infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
