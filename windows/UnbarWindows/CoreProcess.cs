using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Spawns and owns the unbar-core.exe sidecar. Review doc decisions 6
    // and 1 (lifecycle): the core is a separate exe, the token is random
    // per run and NEVER on the command line (it goes via stdin), the core
    // runs inside a Job Object (parent death = child death), and the UI
    // talks only to the child it spawned (known PID + the port from its
    // READY line + the token it generated). The core-side parent-PID
    // watchdog is the second layer; the Job Object is this layer.
    //
    // The core reads ONE JSON line from stdin:
    //   {"token":"...","parentPid":1234,"controlPort":0,"socksPort":1080,"httpPort":8080}
    // then starts the control API on 127.0.0.1:<ephemeral> and prints exactly:
    //   READY control=127.0.0.1:PORT
    // on stdout. Nothing else is ever printed on stdout; logs go to stderr.
    public sealed class CoreProcess : IDisposable
    {
        private const int ReadyTimeoutMs = 10000;

        // Job Object: kill the child when the job (our process) closes.
        // KILL_ON_JOB_CLOSE requires the EXTENDED limit information
        // class; passing it with the basic class fails with
        // ERROR_INVALID_PARAMETER (87) and the job silently never
        // applies (seen in the beta3 field log on every start).
        private const uint JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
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
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob, uint jobObjectInformationClass,
            ref JobObjectExtendedLimitInformation lpJobObjectInformation, uint cbJobObjectInformationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        // Native processor architecture, even when this UI process runs
        // under emulation (on ARM64 Windows the .NET Framework UI is an
        // emulated x86 process, so the process architecture and the
        // PROCESSOR_ARCHITECTURE variable both say x86; only the native
        // architecture reveals ARM64). GetNativeSystemInfo exists since
        // Windows XP, so Windows 7 is covered.
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_INFO
        {
            public ushort wProcessorArchitecture;
            public ushort wReserved;
            public uint dwPageSize;
            public IntPtr lpMinimumApplicationAddress;
            public IntPtr lpMaximumApplicationAddress;
            public UIntPtr dwActiveProcessorMask;
            public uint dwNumberOfProcessors;
            public uint dwProcessorType;
            public uint dwAllocationGranularity;
            public ushort wProcessorLevel;
            public ushort wProcessorRevision;
        }

        [DllImport("kernel32.dll")]
        private static extern void GetNativeSystemInfo(out SYSTEM_INFO lpSystemInfo);

        private const ushort ProcessorArchitectureIntel = 0;
        private const ushort ProcessorArchitectureAmd64 = 9;
        private const ushort ProcessorArchitectureArm64 = 12;

        public event EventHandler<string> LogLine;
        public event EventHandler Exited;

        public Process Process { get; private set; }
        public string Token { get; private set; }
        public int ControlPort { get; private set; }
        public bool IsRunning { get { return Process != null && !Process.HasExited; } }

        // Generate a 256-bit token from crypto/rand (S3: at least 128-bit).
        // Base64url, no padding — safe to carry in a header and in JSON.
        public static string GenerateToken()
        {
            byte[] bytes = new byte[32];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            return Convert.ToBase64String(bytes)
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        // Find the core exe for this Windows. One package carries all
        // three cores: unbar-core.exe (amd64), unbar-core-386.exe (x86)
        // and unbar-core-arm64.exe (ARM64). Selection is by the NATIVE
        // architecture: ARM64 Windows gets the native ARM64 core (the
        // amd64/386 cores remain as emulation fallbacks), x64 Windows
        // prefers amd64 then 386, and 32-bit Windows can only run the
        // 386 core. Look next to the UI exe first, then a "core"
        // subfolder.
        public static string FindCoreExe()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string[] names;
            switch (NativeProcessorArchitecture())
            {
                case ProcessorArchitectureArm64:
                    names = new[] { "unbar-core-arm64.exe", "unbar-core.exe", "unbar-core-386.exe" };
                    break;
                case ProcessorArchitectureAmd64:
                    names = new[] { "unbar-core.exe", "unbar-core-386.exe" };
                    break;
                case ProcessorArchitectureIntel:
                    names = new[] { "unbar-core-386.exe" };
                    break;
                default:
                    names = Environment.Is64BitOperatingSystem
                        ? new[] { "unbar-core.exe", "unbar-core-386.exe" }
                        : new[] { "unbar-core-386.exe" };
                    break;
            }
            foreach (string name in names)
            {
                string nextToUi = Path.Combine(dir, name);
                if (File.Exists(nextToUi)) return nextToUi;
                string subfolder = Path.Combine(dir, "core", name);
                if (File.Exists(subfolder)) return subfolder;
            }
            return null;
        }

        // The service contract's coreArch value for the core exe
        // FindCoreExe actually selected (which may be an emulation
        // fallback, e.g. the amd64 core on ARM64 Windows): the VPN
        // service must match the core that is really running, not
        // the machine's native architecture.
        public static string ArchForExe(string coreExePath)
        {
            string name = string.IsNullOrEmpty(coreExePath)
                ? string.Empty
                : Path.GetFileName(coreExePath).ToLowerInvariant();
            if (name.IndexOf("arm64", StringComparison.Ordinal) >= 0) return "arm64";
            if (name.IndexOf("386", StringComparison.Ordinal) >= 0) return "386";
            return "amd64";
        }

        private static ushort NativeProcessorArchitecture()
        {
            try
            {
                SYSTEM_INFO info;
                GetNativeSystemInfo(out info);
                return info.wProcessorArchitecture;
            }
            catch (Exception)
            {
                // Fall back to the environment: under emulation
                // PROCESSOR_ARCHITEW6432 carries the native architecture.
                string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432")
                    ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE")
                    ?? string.Empty;
                if (string.Equals(arch, "ARM64", StringComparison.OrdinalIgnoreCase))
                    return ProcessorArchitectureArm64;
                if (string.Equals(arch, "AMD64", StringComparison.OrdinalIgnoreCase))
                    return ProcessorArchitectureAmd64;
                if (string.Equals(arch, "x86", StringComparison.OrdinalIgnoreCase))
                    return ProcessorArchitectureIntel;
                return ushort.MaxValue;
            }
        }

        // Start the core and wait for its READY line (up to 10 s).
        // Returns the control port. Throws on any failure; the child is
        // killed on failure so a half-started core never lingers.
        public async Task<int> StartAsync(string coreExePath, int socksPort, int httpPort)
        {
            if (coreExePath == null) throw new ArgumentException("unbar-core.exe not found next to the UI", nameof(coreExePath));
            Token = GenerateToken();
            int parentPid = Process.GetCurrentProcess().Id;

            var startInfo = new ProcessStartInfo
            {
                FileName = coreExePath,
                // No arguments: no secrets, no port, no token on the
                // command line (readable by every local process).
                Arguments = string.Empty,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            var ready = new TaskCompletionSource<int>();
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.Exited += (sender, e) =>
            {
                // If the core exits before printing READY, fail fast
                // instead of waiting out the whole 10 s timeout.
                ready.TrySetException(new InvalidOperationException("unbar-core.exe exited before printing a READY line"));
                if (Exited != null) Exited(this, EventArgs.Empty);
            };
            var stderrLines = new StringBuilder();
            process.OutputDataReceived += (sender, e) =>
            {
                if (e.Data == null) return;
                if (e.Data.StartsWith("READY control=", StringComparison.Ordinal))
                {
                    string addr = e.Data.Substring("READY control=".Length).Trim();
                    int colon = addr.LastIndexOf(':');
                    int port;
                    if (colon > 0 && int.TryParse(addr.Substring(colon + 1), out port))
                    {
                        ready.TrySetResult(port);
                    }
                    else
                    {
                        ready.TrySetException(new InvalidOperationException("core printed a malformed READY line: " + e.Data));
                    }
                }
                else if (LogLine != null)
                {
                    LogLine(this, "[core] " + e.Data);
                }
            };
            process.ErrorDataReceived += (sender, e) =>
            {
                if (e.Data == null) return;
                // (1.0.8-beta3) Only the start-up stderr is kept (for
                // the READY-timeout message), capped at 64 KB: it used
                // to grow for the core's whole life, one line per
                // diagnostic event. Forwarding never blocks this
                // reader: AppState.OnLog only queues the line.
                lock (stderrLines)
                {
                    if (!ready.Task.IsCompleted && stderrLines.Length < StartupStderrCapChars)
                        stderrLines.AppendLine(e.Data);
                }
                if (LogLine != null) LogLine(this, "[core:err] " + e.Data);
            };

            try
            {
                if (!process.Start()) throw new InvalidOperationException("could not start unbar-core.exe");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("could not start unbar-core.exe: " + ex.Message, ex);
            }
            Process = process;

            // Job Object: the core dies when the UI dies. If assigning
            // fails (e.g. the process is already in a job), log it and
            // continue — the core-side parent-PID watchdog is the backup.
            IntPtr job = IntPtr.Zero;
            try
            {
                job = CreateJobObject(IntPtr.Zero, null);
                if (job != IntPtr.Zero)
                {
                    var limits = new JobObjectExtendedLimitInformation
                    {
                        BasicLimitInformation = new JobObjectBasicLimitInformation
                        {
                            LimitFlags = JobObjectLimitKillOnJobClose
                        }
                    };
                    uint size = (uint)Marshal.SizeOf(typeof(JobObjectExtendedLimitInformation));
                    if (SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref limits, size))
                    {
                        if (!AssignProcessToJobObject(job, process.Handle))
                        {
                            Log("Job Object assign failed (Win32 " + Marshal.GetLastWin32Error() + "); parent-PID watchdog is the backup.");
                        }
                    }
                    else
                    {
                        Log("Job Object setup failed (Win32 " + Marshal.GetLastWin32Error() + "); parent-PID watchdog is the backup.");
                    }
                    // The job handle must stay open for the child's life;
                    // it is closed in Dispose. (KILL_ON_JOB_CLOSE fires
                    // when the last handle to the job closes, i.e. when
                    // this process exits.)
                    _jobHandle = job;
                    job = IntPtr.Zero; // Owned by _jobHandle now.
                }
            }
            finally
            {
                if (job != IntPtr.Zero) CloseHandle(job);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Stdin config: one JSON line, then close stdin. The token
            // travels over this inherited pipe, never the command line.
            string config = "{\"token\":\"" + Token + "\",\"parentPid\":" + parentPid +
                ",\"controlPort\":0,\"socksPort\":" + socksPort +
                ",\"httpPort\":" + httpPort + "}";
            try
            {
                await process.StandardInput.WriteLineAsync(config).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (Exception ex)
            {
                Kill();
                throw new InvalidOperationException("could not write the core config to stdin: " + ex.Message, ex);
            }

            using (var timeout = new CancellationTokenSource(ReadyTimeoutMs))
            {
                try
                {
                    // Wait for the READY line or the timeout, whichever
                    // comes first. If the core exits early, the wait ends
                    // with an error instead of hanging.
                    var completed = await Task.WhenAny(ready.Task, Task.Delay(ReadyTimeoutMs, timeout.Token)).ConfigureAwait(false);
                    if (completed != ready.Task || !ready.Task.IsCompleted)
                    {
                        Kill();
                        string stderrSnapshot;
                        lock (stderrLines) { stderrSnapshot = stderrLines.ToString(); }
                        throw new TimeoutException("unbar-core.exe did not print a READY line within 10 s. Stderr so far:\n" + stderrSnapshot);
                    }
                    ControlPort = await ready.Task.ConfigureAwait(false);
                    return ControlPort;
                }
                catch (TimeoutException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Kill();
                    throw new InvalidOperationException("unbar-core.exe failed to start: " + ex.Message, ex);
                }
            }
        }

        private const int StartupStderrCapChars = 64 * 1024;

        private IntPtr _jobHandle = IntPtr.Zero;

        private void Log(string message)
        {
            if (LogLine != null) LogLine(this, message);
        }

        // Ask the core to shut down cleanly (via the control API), then
        // wait briefly; force-kill if it does not exit. The caller should
        // call ShutdownAsync on the ControlApiClient first; this is the
        // process-level fallback.
        public void Kill()
        {
            try
            {
                if (Process != null && !Process.HasExited)
                {
                    Process.Kill();
                    Process.WaitForExit(3000);
                }
            }
            catch (Exception)
            {
                // Best effort: the Job Object and the watchdog clean up
                // anything left behind.
            }
        }

        public void Dispose()
        {
            Kill();
            if (Process != null) { Process.Dispose(); Process = null; }
            if (_jobHandle != IntPtr.Zero) { CloseHandle(_jobHandle); _jobHandle = IntPtr.Zero; }
        }
    }
}
