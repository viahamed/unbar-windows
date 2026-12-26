using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Client for the limited Unbar VPN service (installed only by
    // the all-users installation; a per-user or portable copy has
    // no service and stays Proxy-only). Contract: named pipe
    // \\.\pipe\UnbarVpnService-v1, one newline-delimited JSON
    // request and one JSON response per connection, each at most
    // 16 KiB.
    //
    // Request: {op: prepare|start|stop|release|status,
    // killSwitch, lanDirect,
    // coreArch: amd64|386|arm64,
    // socksPort, socksUser, socksPass, mtu, hold}
    // Response: {ok, error, lastError,
    // state: idle|prepared|running|held,
    // physicalInterfaceIndex, adapterInterfaceIndex,
    // killSwitchActive, lanDirect, version}
    //
    // prepare installs the WFP kill/DNS hold and returns the
    // physical interface index; start is called only after the
    // core connect returned the internal SOCKS port; stop with
    // hold=true keeps the WFP hold installed (state held);
    // release removes the hold when not running.
    //
    // The internal SOCKS credentials travel only inside the start
    // request on this pipe: they are never logged, and any error
    // text coming back is scrubbed of them before it can reach a
    // log line or the UI.
    public sealed class VpnServiceClient
    {
        public const string PipeName = "UnbarVpnService-v1";
        private const int MaxMessageBytes = 16 * 1024;
        private const int ConnectTimeoutMs = 2000;
        private const int StatusTimeoutMs = 3000;
        private const int OperationTimeoutMs = 20000;

        [DataContract]
        public sealed class Request
        {
            [DataMember(Name = "op")] public string Op { get; set; }
            [DataMember(Name = "killSwitch")] public bool KillSwitch { get; set; }
            [DataMember(Name = "lanDirect")] public bool LanDirect { get; set; }
            [DataMember(Name = "coreArch")] public string CoreArch { get; set; }
            [DataMember(Name = "socksPort")] public int SocksPort { get; set; }
            [DataMember(Name = "socksUser")] public string SocksUser { get; set; }
            [DataMember(Name = "socksPass")] public string SocksPass { get; set; }
            [DataMember(Name = "mtu")] public int Mtu { get; set; }
            [DataMember(Name = "hold")] public bool Hold { get; set; }
        }

        [DataContract]
        public sealed class Response
        {
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            [DataMember(Name = "error")] public string Error { get; set; }
            // Most recent asynchronous service failure (hev
            // exiting after start), credential-scrubbed.
            [DataMember(Name = "lastError")] public string LastError { get; set; }
            [DataMember(Name = "state")] public string State { get; set; }
            [DataMember(Name = "physicalInterfaceIndex")] public int PhysicalInterfaceIndex { get; set; }
            [DataMember(Name = "adapterInterfaceIndex")] public int AdapterInterfaceIndex { get; set; }
            [DataMember(Name = "killSwitchActive")] public bool KillSwitchActive { get; set; }
            [DataMember(Name = "lanDirect")] public bool LanDirect { get; set; }
            [DataMember(Name = "version")] public string Version { get; set; }

            public bool IsState(string state)
            {
                return string.Equals(State, state, StringComparison.OrdinalIgnoreCase);
            }
        }

        // The service is not there (per-user/portable install, or
        // the service is stopped): VPN mode is unavailable, Proxy
        // mode still works. Distinct from a service that answered
        // with an error.
        public sealed class UnavailableException : InvalidOperationException
        {
            public UnavailableException(string message) : base(message) { }
        }

        // The service answered ok=false, or the exchange broke in
        // a way that leaves its state uncertain. The caller must
        // verify with a status call before assuming anything
        // about the kill-switch hold.
        public sealed class ServiceException : InvalidOperationException
        {
            public ServiceException(string message) : base(message) { }
        }

        public Task<Response> StatusAsync(string coreArch)
        {
            return SendAsync(new Request
            {
                Op = "status",
                CoreArch = coreArch ?? "amd64",
                SocksUser = string.Empty,
                SocksPass = string.Empty
            }, StatusTimeoutMs);
        }

        public Task<Response> PrepareAsync(
            bool killSwitch, bool lanDirect, string coreArch, int mtu)
        {
            return SendAsync(new Request
            {
                Op = "prepare",
                KillSwitch = killSwitch,
                LanDirect = lanDirect,
                CoreArch = coreArch ?? "amd64",
                SocksUser = string.Empty,
                SocksPass = string.Empty,
                Mtu = mtu
            }, OperationTimeoutMs);
        }

        public Task<Response> StartAsync(
            bool killSwitch, bool lanDirect, string coreArch,
            int socksPort, string socksUser, string socksPass, int mtu)
        {
            return SendAsync(new Request
            {
                Op = "start",
                KillSwitch = killSwitch,
                LanDirect = lanDirect,
                CoreArch = coreArch ?? "amd64",
                SocksPort = socksPort,
                SocksUser = socksUser ?? string.Empty,
                SocksPass = socksPass ?? string.Empty,
                Mtu = mtu
            }, OperationTimeoutMs);
        }

        public Task<Response> StopAsync(bool hold, string coreArch)
        {
            return SendAsync(new Request
            {
                Op = "stop",
                CoreArch = coreArch ?? "amd64",
                SocksUser = string.Empty,
                SocksPass = string.Empty,
                Hold = hold
            }, OperationTimeoutMs);
        }

        public Task<Response> ReleaseAsync(string coreArch)
        {
            return SendAsync(new Request
            {
                Op = "release",
                CoreArch = coreArch ?? "amd64",
                SocksUser = string.Empty,
                SocksPass = string.Empty
            }, OperationTimeoutMs);
        }

        private async Task<Response> SendAsync(Request request, int timeoutMs)
        {
            string json = WriteJson(request);
            byte[] payload = Encoding.UTF8.GetBytes(json + "\n");
            if (payload.Length > MaxMessageBytes)
                throw new ServiceException("VPN service request is too large.");

            using (var pipe = new NamedPipeClientStream(
                ".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            using (var timeout = new CancellationTokenSource(timeoutMs))
            {
                try
                {
                    // ConnectAsync with a token is.NET Core only;
                    // the timeout overload is the Framework form.
                    await Task.Run(() => pipe.Connect(ConnectTimeoutMs))
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // No pipe, connect timeout, or access denied:
                    // the service is not usable from this install.
                    throw new UnavailableException(
                        "VPN service unavailable (" + ex.GetType().Name + ").");
                }

                try
                {
                    await pipe.WriteAsync(payload, 0, payload.Length, timeout.Token)
                        .ConfigureAwait(false);
                    await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
                    string line = await ReadLineBoundedAsync(pipe, timeout.Token)
                        .ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line))
                        throw new ServiceException(
                            "VPN service closed the pipe without answering.");
                    Response response;
                    try
                    {
                        response = ReadJson<Response>(line);
                    }
                    catch (Exception)
                    {
                        throw new ServiceException(
                            "VPN service sent an unreadable response.");
                    }
                    if (response == null)
                        throw new ServiceException(
                            "VPN service sent an empty response.");
                    if (!response.Ok)
                    {
                        throw new ServiceException(Scrub(
                            string.IsNullOrWhiteSpace(response.Error)
                                ? "VPN service reported an error."
                                : response.Error,
                            request.SocksUser, request.SocksPass));
                    }
                    return response;
                }
                catch (ServiceException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw new ServiceException(
                        "VPN service did not answer in time; its state is uncertain.");
                }
                catch (Exception ex)
                {
                    throw new ServiceException(
                        "VPN service exchange failed (" + ex.GetType().Name +
                        "); its state is uncertain.");
                }
            }
        }

        // Reads one newline-terminated line, refusing anything
        // over the 16 KiB contract bound instead of buffering
        // without limit.
        private static async Task<string> ReadLineBoundedAsync(
            Stream stream, CancellationToken token)
        {
            var buffer = new byte[4096];
            using (var collected = new MemoryStream())
            {
                while (true)
                {
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length, token)
                        .ConfigureAwait(false);
                    if (read <= 0) break;
                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] == (byte)'\n')
                        {
                            collected.Write(buffer, 0, i);
                            return Encoding.UTF8.GetString(collected.ToArray())
                                .TrimEnd('\r');
                        }
                    }
                    collected.Write(buffer, 0, read);
                    if (collected.Length > MaxMessageBytes)
                        throw new ServiceException(
                            "VPN service response exceeds the size limit.");
                }
                return Encoding.UTF8.GetString(collected.ToArray()).Trim();
            }
        }

        // Error text from the service must never carry the
        // internal credentials back into a log or the UI, and is
        // capped and stripped of control characters.
        private static string Scrub(string text, string user, string pass)
        {
            string result = text ?? string.Empty;
            if (!string.IsNullOrEmpty(pass))
                result = result.Replace(pass, "***");
            if (!string.IsNullOrEmpty(user))
                result = result.Replace(user, "***");
            var sb = new StringBuilder(result.Length);
            foreach (char c in result)
            {
                sb.Append(char.IsControl(c) ? ' ' : c);
                if (sb.Length >= 300) break;
            }
            return sb.ToString().Trim();
        }

        private static string WriteJson<T>(T value)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        private static T ReadJson<T>(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return (T)serializer.ReadObject(stream);
            }
        }
    }
}
