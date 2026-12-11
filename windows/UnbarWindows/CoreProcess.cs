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
        private const uint JobObjectBasicLimitInformationClass = 2;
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

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob, uint jobObjectInformationClass,
            ref JobObjectBasicLimitInformation lpJobObjectInformation, uint cbJobObjectInformationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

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

        // Find the core exe for this Windows: unbar-core.exe is amd64,
        // unbar-core-386.exe is x86. A 32-bit Windows cannot run the amd64
        // core at all, so it must get the 386 one; 64-bit Windows (incl.
        // ARM64, where the amd64 core runs under emulation) prefers amd64
        // and falls back to 386. Look next to the UI exe first, then a
        // "core" subfolder.
        public static string FindCoreExe()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string[] names = Environment.Is64BitOperatingSystem
                ? new[] { "unbar-core.exe", "unbar-core-386.exe" }
                : new[] { "unbar-core-386.exe" };
            foreach (string name in names)
            {
                string nextToUi = Path.Combine(dir, name);
                if (File.Exists(nextToUi)) return nextToUi;
                string subfolder = Path.Combine(dir, "core", name);
                if (File.Exists(subfolder)) return subfolder;
            }
            return null;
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
                stderrLines.AppendLine(e.Data);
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
                    var limits = new JobObjectBasicLimitInformation
                    {
                        LimitFlags = JobObjectLimitKillOnJobClose
                    };
                    uint size = (uint)Marshal.SizeOf(typeof(JobObjectBasicLimitInformation));
                    if (SetInformationJobObject(job, JobObjectBasicLimitInformationClass, ref limits, size))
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
                        throw new TimeoutException("unbar-core.exe did not print a READY line within 10 s. Stderr so far:\n" + stderrLines.ToString());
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
