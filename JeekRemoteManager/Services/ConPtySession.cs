using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace JeekRemoteManager.Services;

/// <summary>
/// A local process attached to a Windows pseudo console (ConPTY). The read side
/// delivers VT-sequence bytes exactly like an SSH shell channel, so the same
/// terminal control consumes both. The child runs inside a kill-on-close job
/// object, so closing the session tears down the whole process tree (wsl.exe
/// keeps children alive otherwise).
/// </summary>
public sealed partial class ConPtySession : IDisposable
{
    private const int MaxRecentOutputBytes = 64 * 1024;

    private readonly IntPtr _pseudoConsole;
    private readonly SafeFileHandle _inputWrite;
    private readonly SafeFileHandle _outputRead;
    private readonly SafeFileHandle _process;
    private readonly SafeFileHandle _job;
    private readonly FileStream _writer;
    private readonly object _writeGate = new();
    // Separate from _writeGate on purpose. ResizePseudoConsole and ClosePseudoConsole
    // both return promptly, so serializing them is safe; a Write can block indefinitely
    // on a full input pipe, so Dispose must never wait behind one.
    private readonly object _consoleGate = new();
    private readonly RecentOutputBuffer _recentOutput = new(MaxRecentOutputBytes);
    private volatile bool _disposed;
    private int _exitRaised;

    /// <summary>Raised on a background thread for every chunk the child writes.</summary>
    public event Action<byte[]>? DataReceived;

    /// <summary>Raised once, on a background thread, when the child exits.</summary>
    public event Action<int>? Exited;

    private ConPtySession(
        IntPtr pseudoConsole,
        SafeFileHandle inputWrite,
        SafeFileHandle outputRead,
        SafeFileHandle process,
        SafeFileHandle job)
    {
        _pseudoConsole = pseudoConsole;
        _inputWrite = inputWrite;
        _outputRead = outputRead;
        _process = process;
        _job = job;
        _writer = new FileStream(_inputWrite, FileAccess.Write);
    }

    /// <summary>Starts <paramref name="exePath"/> under a new pseudo console.</summary>
    public static ConPtySession Start(string exePath, IReadOnlyList<string> arguments, int cols, int rows) =>
        Start(exePath, arguments, cols, rows, workingDirectory: null);

    /// <summary>
    /// Starts <paramref name="exePath"/> under a new pseudo console, optionally in
    /// <paramref name="workingDirectory"/> (created when missing).
    /// </summary>
    public static ConPtySession Start(
        string exePath,
        IReadOnlyList<string> arguments,
        int cols,
        int rows,
        string? workingDirectory)
    {
        CreatePipePair(out var inputRead, out var inputWrite);
        SafeFileHandle? outputRead = null, outputWrite = null;
        var pseudoConsole = IntPtr.Zero;
        SafeFileHandle? process = null, job = null;
        try
        {
            CreatePipePair(out outputRead, out outputWrite);

            var size = new Coord { X = (short)Math.Max(20, cols), Y = (short)Math.Max(5, rows) };
            Check(CreatePseudoConsole(size, inputRead, outputWrite, 0, out pseudoConsole), "CreatePseudoConsole");

            // The pseudo console holds its own references to these two ends.
            inputRead.Dispose();
            outputWrite.Dispose();
            inputRead = null!;
            outputWrite = null;

            if (!string.IsNullOrWhiteSpace(workingDirectory))
                Directory.CreateDirectory(workingDirectory);

            job = CreateKillOnCloseJob();
            process = SpawnAttachedProcess(
                pseudoConsole,
                BuildCommandLine(exePath, arguments),
                string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                job);

            var session = new ConPtySession(pseudoConsole, inputWrite, outputRead, process, job);
            session.StartReadLoop();
            session.StartExitWatch();
            return session;
        }
        catch
        {
            if (process is not null && !process.IsInvalid)
                TerminateProcess(process, 1);
            // Close pipes before ClosePseudoConsole so conhost cannot stall waiting for
            // buffered output to drain when StartReadLoop has not started yet.
            inputRead?.Dispose();
            inputWrite.Dispose();
            outputRead?.Dispose();
            outputWrite?.Dispose();
            if (pseudoConsole != IntPtr.Zero)
                ClosePseudoConsole(pseudoConsole);
            process?.Dispose();
            job?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends input to the child. Writes are serialized but not synchronized against
    /// teardown: a write can wedge on a full input pipe when the child stops reading, so
    /// making Dispose wait for one would hang closing the tab. Dispose closes the stream
    /// underneath instead, and the resulting failure is swallowed — the caller is a
    /// keystroke handler on the UI thread, and the session is already gone.
    /// </summary>
    public void Write(byte[] data)
    {
        if (_disposed || data.Length == 0)
            return;
        lock (_writeGate)
        {
            if (_disposed)
                return;
            try
            {
                _writer.Write(data, 0, data.Length);
                _writer.Flush();
            }
            catch (Exception ex) when (_disposed && ex is ObjectDisposedException or IOException)
            {
                // Torn down mid-write. A live session's pipe errors still propagate.
            }
        }
    }

    /// <summary>
    /// Applies a new window size. Unlike <see cref="Write"/> this holds the console gate:
    /// the HPCON is a raw handle, so resizing one that Dispose has already closed is a
    /// native use-after-free that no catch block can contain.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        var size = new Coord { X = (short)Math.Max(20, cols), Y = (short)Math.Max(5, rows) };
        lock (_consoleGate)
        {
            if (_disposed)
                return;
            ResizePseudoConsole(_pseudoConsole, size);
        }
    }

    /// <summary>
    /// Plain-text snapshot of recent child output (ANSI stripped), for status bars
    /// when a CLI dies before the UI terminal can show the stream.
    /// </summary>
    public string GetRecentOutputPlainText(int maxChars = 1200)
    {
        var copy = _recentOutput.Snapshot();
        if (copy.Length == 0 || maxChars <= 0)
            return "";

        var text = Encoding.UTF8.GetString(copy);
        text = StripAnsi(text);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (text.Length == 0)
            return "";

        // Prefer the tail — startup failures print the useful line last.
        if (text.Length > maxChars)
            text = "…" + text[^(maxChars - 1)..];
        return text;
    }

    // Source-generated so each pattern is compiled once at build time instead of being
    // parsed on every call; this runs over up to 64 KiB of recent output.
    [GeneratedRegex("\u001b\\][^\\u0007\\u001b]*(?:\\u0007|\\u001b\\\\)")]
    private static partial Regex OscSequence();

    [GeneratedRegex("\u001b\\[[0-9:;<=>?]*[ -/]*[@-~]")]
    private static partial Regex CsiSequence();

    [GeneratedRegex("\u001b[()*+\\-./#%].|\u001b.")]
    private static partial Regex SimpleEscapeSequence();

    private static string StripAnsi(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        // CSI / OSC / simple ESC sequences emitted by CLIs and ConPTY.
        text = OscSequence().Replace(text, "");
        text = CsiSequence().Replace(text, "");
        text = SimpleEscapeSequence().Replace(text, "");
        return text;
    }

    private void StartReadLoop()
    {
        var thread = new Thread(() =>
        {
            // The whole body is guarded: an exception on a background thread would
            // take down the process, and every failure here just means "stream over".
            try
            {
                using var reader = new FileStream(_outputRead, FileAccess.Read);
                var buffer = new byte[8192];
                while (true)
                {
                    var read = reader.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;
                    var chunk = buffer.AsSpan(0, read).ToArray();
                    // Always keep a ring buffer so early-exit errors are available even when
                    // the UI has not subscribed to DataReceived yet.
                    _recentOutput.Append(chunk);
                    DataReceived?.Invoke(chunk);
                }
            }
            catch
            {
                // Pipe broken on teardown — exit is reported by the wait thread.
            }
        })
        {
            IsBackground = true,
            Name = "ConPtyRead",
        };
        thread.Start();
    }

    private void StartExitWatch()
    {
        var thread = new Thread(() =>
        {
            // Guarded like the read loop: Dispose() closes _process while this
            // thread may sit between WaitForSingleObject and GetExitCodeProcess,
            // and touching the closed SafeHandle throws ObjectDisposedException.
            try
            {
                WaitForSingleObject(_process, Infinite);
                if (!GetExitCodeProcess(_process, out var code))
                    code = unchecked((uint)-1);
                if (!_disposed && Interlocked.Exchange(ref _exitRaised, 1) == 0)
                    Exited?.Invoke(unchecked((int)code));
            }
            catch
            {
                // Torn down mid-wait; nobody is listening for the exit anymore.
            }
        })
        {
            IsBackground = true,
            Name = "ConPtyWait",
        };
        thread.Start();
    }

    public void Dispose()
    {
        // Publishing _disposed and closing the HPCON under one lock is what makes a
        // concurrent Resize safe: it either runs entirely before this, or sees the flag
        // and does nothing. A blocked Write is never waited on — see Write.
        lock (_consoleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Interlocked.Exchange(ref _exitRaised, 1);

            // Kill the tree first so the child stops writing, then close the pseudo
            // console. ClosePseudoConsole blocks until the output pipe is drained —
            // the read thread keeps draining until it sees EOF, so this cannot hang.
            try { TerminateJobObject(_job, 0); } catch { /* already dead */ }
            try { ClosePseudoConsole(_pseudoConsole); } catch { /* ignore */ }
        }

        // Unblocks a write wedged on the input pipe; that thread swallows the failure.
        try { _writer.Dispose(); } catch { /* ignore */ }
        _process.Dispose();
        _job.Dispose();
        // _outputRead is owned (and disposed) by the read thread's FileStream.
    }

    // ---- Process creation plumbing ----

    private static string BuildCommandLine(string exePath, IReadOnlyList<string> arguments) =>
        string.Join(" ", new[] { exePath }.Concat(arguments).Select(QuoteArgument));

    /// <summary>Standard Windows command-line quoting (backslashes double before quotes).</summary>
    private static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.All(c => c is not (' ' or '\t' or '"' or '\\')))
            return argument;

        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                backslashes = 0;
                sb.Append('"');
                continue;
            }
            sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static SafeFileHandle SpawnAttachedProcess(
        IntPtr pseudoConsole,
        string commandLine,
        string? workingDirectory,
        SafeFileHandle job)
    {
        var attributeListSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
        var attributeList = Marshal.AllocHGlobal(attributeListSize);
        var environment = IntPtr.Zero;
        var commandLineBuffer = IntPtr.Zero;
        try
        {
            // We own this interactive terminal. A launcher (including an agent's
            // redirected shell) can advertise TERM=dumb, which makes Codex prompt
            // instead of starting its TUI. Override only the child's environment.
            var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                variables[(string)entry.Key] = (string)entry.Value!;
            variables["TERM"] = "xterm-256color";
            environment = Marshal.StringToHGlobalUni(
                string.Join('\0', variables.Select(entry => $"{entry.Key}={entry.Value}")) + "\0\0");
            // CreateProcessW may modify lpCommandLine in place, so hand it a mutable buffer.
            commandLineBuffer = Marshal.StringToHGlobalUni(commandLine);

            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");

            try
            {
                if (!UpdateProcThreadAttribute(
                        attributeList, 0, ProcThreadAttributePseudoConsole,
                        pseudoConsole, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed.");
                }

                var startupInfo = new StartupInfoEx();
                startupInfo.StartupInfo.cb = Marshal.SizeOf<StartupInfoEx>();
                startupInfo.lpAttributeList = attributeList;

                // Start suspended so the child joins the kill-on-close job before it can spawn anything.
                if (!CreateProcessW(
                        null, commandLineBuffer, IntPtr.Zero, IntPtr.Zero, bInheritHandles: false,
                        ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateSuspended,
                        environment, workingDirectory,
                        ref startupInfo, out var processInfo))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess failed.");
                }

                var process = new SafeFileHandle(processInfo.hProcess, ownsHandle: true);
                try
                {
                    if (!AssignProcessToJobObject(job, process))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed.");
                    if (ResumeThread(processInfo.hThread) == unchecked((uint)-1))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "ResumeThread failed.");
                    return process;
                }
                catch
                {
                    TerminateProcess(process, 1);
                    process.Dispose();
                    throw;
                }
                finally
                {
                    CloseHandle(processInfo.hThread);
                }
            }
            finally
            {
                DeleteProcThreadAttributeList(attributeList);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(commandLineBuffer);
            Marshal.FreeHGlobal(environment);
            Marshal.FreeHGlobal(attributeList);
        }
    }

    private static SafeFileHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed.");

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        var length = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ptr, (uint)length))
            {
                job.Dispose();
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject failed.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return job;
    }

    private static void CreatePipePair(out SafeFileHandle read, out SafeFileHandle write)
    {
        if (!CreatePipe(out read, out write, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe failed.");
    }

    private static void Check(int hresult, string what)
    {
        if (hresult != 0)
            throw new Win32Exception(hresult, $"{what} failed (0x{hresult:X8}).");
    }

    // ---- P/Invoke ----

    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateSuspended = 0x00000004;

    private static readonly IntPtr ProcThreadAttributePseudoConsole = (IntPtr)0x20016;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint Infinite = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(
        out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(
        Coord size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList, uint dwFlags, IntPtr attribute,
        IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName, IntPtr lpCommandLine, IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref StartupInfoEx lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle hJob, int jobObjectInformationClass, IntPtr lpJobObjectInformation, uint cbLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob, SafeFileHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeFileHandle hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle hProcess, out uint lpExitCode);
}
