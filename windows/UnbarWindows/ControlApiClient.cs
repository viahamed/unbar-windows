using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Client for the unbar-core control API (see windows/control-api.md).
    // Local HTTP/JSON on 127.0.0.1, ephemeral port, Bearer token on every
    // request. The client only ever talks to the child process this UI
    // spawned (known PID + the port from its READY line + the token the UI
    // generated) — never to a core discovered by name or by port scan.
    public sealed class ControlApiClient : IDisposable
    {
        private readonly HttpClient _http;
        // Server test runs a real probe tunnel in the core (dial +
        // generate_204 over a ~700ms-RTT DNS tunnel): it needs a far
        // longer budget than the 30s control calls.
        private readonly HttpClient _httpLong;

        public ControlApiClient(string host, int port, string token)
        {
            if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("token must not be empty", nameof(token));
            var baseAddress = new Uri("http://" + host + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/");
            _http = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(30) };
            _httpLong = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(120) };
            foreach (HttpClient client in new[] { _http, _httpLong })
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            }
        }

        public void Dispose()
        {
            _http.Dispose();
            _httpLong.Dispose();
        }

        // ---- Response shapes (DataContractJsonSerializer; .NET Framework 4.8
        // has no System.Text.Json, and no NuGet dependency is wanted here). ----

        [DataContract]
        public sealed class ApiError
        {
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            [DataMember(Name = "error")] public string Error { get; set; }
        }

        [DataContract]
        public sealed class VersionInfo
        {
            [DataMember(Name = "api")] public int Api { get; set; }
            [DataMember(Name = "core")] public string Core { get; set; }
            [DataMember(Name = "soar")] public string Soar { get; set; }
            [DataMember(Name = "go")] public string Go { get; set; }
            [DataMember(Name = "toolchain")] public string Toolchain { get; set; }
            [DataMember(Name = "os")] public string Os { get; set; }
            [DataMember(Name = "arch")] public string Arch { get; set; }
        }

        [DataContract]
        public sealed class StatusInfo
        {
            [DataMember(Name = "connected")] public bool Connected { get; set; }
            [DataMember(Name = "state")] public string State { get; set; }
            [DataMember(Name = "serverName")] public string ServerName { get; set; }
            [DataMember(Name = "zone")] public string Zone { get; set; }
            [DataMember(Name = "country")] public string Country { get; set; }
            [DataMember(Name = "serverIP")] public string ServerIP { get; set; }
            [DataMember(Name = "serverCountry")] public string ServerCountry { get; set; }
            [DataMember(Name = "socksOn")] public bool SocksOn { get; set; }
            [DataMember(Name = "httpOn")] public bool HttpOn { get; set; }
            [DataMember(Name = "socksPort")] public int SocksPort { get; set; }
            [DataMember(Name = "httpPort")] public int HttpPort { get; set; }
            [DataMember(Name = "uptimeMs")] public long UptimeMs { get; set; }
            [DataMember(Name = "established")] public bool Established { get; set; }
            [DataMember(Name = "serverSilentMs")] public long ServerSilentMs { get; set; }
            // How long ago a resolver last returned an error answer
            // (-1: none): Auto-switch's server-side evidence.
            [DataMember(Name = "resolverErrAgoMs")] public long ResolverErrAgoMs { get; set; }
            [DataMember(Name = "serverEverAuth")] public bool ServerEverAuth { get; set; }
            [DataMember(Name = "rttMs")] public long RttMs { get; set; }
            [DataMember(Name = "healthyResolvers")] public int HealthyResolvers { get; set; }
            [DataMember(Name = "totalResolvers")] public int TotalResolvers { get; set; }
            [DataMember(Name = "activeStreams")] public int ActiveStreams { get; set; }
            [DataMember(Name = "up")] public long Up { get; set; }
            [DataMember(Name = "down")] public long Down { get; set; }
            [DataMember(Name = "wireUp")] public ulong WireUp { get; set; }
            [DataMember(Name = "wireDown")] public ulong WireDown { get; set; }
            // Every DNS byte on the network (queries, answers,
            // polls, resends, headers): what usage counts, like
            // Android 1.0.8. 0 on an older core (then usage falls
            // back to the wire payload counters).
            [DataMember(Name = "rawUp")] public ulong RawUp { get; set; }
            [DataMember(Name = "rawDown")] public ulong RawDown { get; set; }
            // Effective Auto values measured/set by the core:
            // largest accepted DNS answer size (0 before any
            // measurement) and the tunnel MTU in effect (the
            // measured Auto value while disconnected).
            [DataMember(Name = "effectiveMaxAnswer")] public int EffectiveMaxAnswer { get; set; }
            [DataMember(Name = "effectiveMtu")] public int EffectiveMtu { get; set; }
            // 1.0.6 routing echo: what the core actually applied
            // at connect, in both modes. Mode is "proxy" | "vpn"
            // (empty before the first connect); VpnSocksPort is
            // the internal bridge port in VPN mode, else 0.
            [DataMember(Name = "mode")] public string Mode { get; set; }
            [DataMember(Name = "geoBypass")] public bool GeoBypass { get; set; }
            [DataMember(Name = "bypassCount")] public int BypassCount { get; set; }
            [DataMember(Name = "bwDownKBps")] public int BwDownKBps { get; set; }
            [DataMember(Name = "bwUpKBps")] public int BwUpKBps { get; set; }
            [DataMember(Name = "vpnSocksPort")] public int VpnSocksPort { get; set; }
            [DataMember(Name = "lan")] public bool Lan { get; set; }
            [DataMember(Name = "bindHost")] public string BindHost { get; set; }
            [DataMember(Name = "auth")] public bool Auth { get; set; }
            // The live session's resolver lists (core Stats(), null on
            // an older core): its Soar-verified paths, the 30 s probe
            // loop's current list (a resolver handed at connect and
            // missing here was evicted) and the session's network DNS,
            // which never enter a pool. Read by SessionPoolSaver.
            [DataMember(Name = "verifiedResolvers")] public List<VerifiedResolver> VerifiedResolvers { get; set; }
            [DataMember(Name = "probeResolvers")] public List<string> ProbeResolvers { get; set; }
            [DataMember(Name = "networkResolvers")] public List<string> NetworkResolvers { get; set; }
        }

        // One /v1/status verifiedResolvers row. Loss is null when the
        // core had too few outcomes to measure it (omitted on the
        // wire), 0 when measured clean, like Android's VerifiedResolver.
        [DataContract]
        public sealed class VerifiedResolver
        {
            [DataMember(Name = "addr")] public string Addr { get; set; }
            [DataMember(Name = "rttMs")] public long RttMs { get; set; }
            [DataMember(Name = "loss")] public double? Loss { get; set; }
            [DataMember(Name = "transport")] public string Transport { get; set; }
        }

        // POST /v1/connect response: {ok, mode, vpnSocksPort}.
        // VpnSocksPort is the ephemeral loopback port of the
        // internal SOCKS bridge in VPN mode (0 in Proxy mode);
        // the VPN service is started with it only after this
        // response arrives.
        [DataContract]
        public sealed class ConnectResult
        {
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            [DataMember(Name = "mode")] public string Mode { get; set; }
            [DataMember(Name = "vpnSocksPort")] public int VpnSocksPort { get; set; }
        }

        // POST /v1/failover: drives the core's shared Auto-switch
        // policy (the same FailoverPolicy Android/iOS use). The UI
        // records events and acts on verdicts; candidates carry
        // only the id and last test result, never zone or key.
        [DataContract]
        public sealed class FailoverCandidate
        {
            [DataMember(Name = "id")] public long Id { get; set; }
            [DataMember(Name = "healthy")] public bool? Healthy { get; set; }
            [DataMember(Name = "latencyMs")] public long? LatencyMs { get; set; }
            [DataMember(Name = "testedAtMs")] public long TestedAtMs { get; set; }
        }

        [DataContract]
        public sealed class FailoverRequest
        {
            [DataMember(Name = "action")] public string Action { get; set; }
            [DataMember(Name = "serverId")] public long ServerId { get; set; }
            [DataMember(Name = "serverSilentMs")] public long ServerSilentMs { get; set; }
            [DataMember(Name = "resolverErrAgoMs")] public long ResolverErrAgoMs { get; set; }
            [DataMember(Name = "networkUp")] public bool NetworkUp { get; set; }
            [DataMember(Name = "candidates")] public List<FailoverCandidate> Candidates { get; set; }
        }

        [DataContract]
        public sealed class FailoverResult
        {
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            // "ok" | "reconnect" | "switch" (core Failover* verdicts).
            [DataMember(Name = "verdict")] public string Verdict { get; set; }
            // Server to switch to when Verdict is "switch"; -1 when
            // no candidate is left (reconnect the current server).
            [DataMember(Name = "nextId")] public long NextId { get; set; }
            // The silence evaluate judged (for the log line).
            [DataMember(Name = "serverSilentMs")] public long ServerSilentMs { get; set; }
        }

        [DataContract]
        public sealed class ScanInfo
        {
            [DataMember(Name = "running")] public bool Running { get; set; }
            [DataMember(Name = "paused")] public bool Paused { get; set; }
            [DataMember(Name = "lastResult")] public string LastResult { get; set; }
            [DataMember(Name = "respondingResolvers")] public int RespondingResolvers { get; set; }
            [DataMember(Name = "scanVerifiedCount")] public int ScanVerifiedCount { get; set; }
            // Android 3-stage stepper: 0=none, 1=screening,
            // 2=vetting, 3=ranking/saving; Tested/Total = stage-1
            // progress; Done = completed (not stopped).
            [DataMember(Name = "stage")] public int Stage { get; set; }
            [DataMember(Name = "total")] public int Total { get; set; }
            [DataMember(Name = "tested")] public int Tested { get; set; }
            [DataMember(Name = "done")] public bool Done { get; set; }
            // (Android 1.0.8) The scan's own Soar-verified list, live;
            // the only resolvers saved as the scanned list's pool.
            [DataMember(Name = "verified")] public List<ScanResolver> Verified { get; set; }
        }

        // POST /v1/scan/start body: the selected server's config, so
        // the scan can run while disconnected (like Android). While
        // connected the core ignores the credentials and scans on
        // the live tunnel; ScanOver applies either way.
        [DataContract]
        public sealed class ScanStartRequest
        {
            [DataMember(Name = "zone")] public string Zone { get; set; }
            [DataMember(Name = "pubkey")] public string Pubkey { get; set; }
            [DataMember(Name = "country")] public string Country { get; set; }
            [DataMember(Name = "tcpMode")] public string TcpMode { get; set; }
            [DataMember(Name = "resolverMode")] public string ResolverMode { get; set; }
            [DataMember(Name = "resolvers")] public string Resolvers { get; set; }
            [DataMember(Name = "scanOver")] public string ScanOver { get; set; }
        }

        [DataContract]
        public sealed class ConnectRequest
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "zone")] public string Zone { get; set; }
            [DataMember(Name = "pubkey")] public string Pubkey { get; set; }
            [DataMember(Name = "resolverMode")] public string ResolverMode { get; set; }
            [DataMember(Name = "resolvers")] public string Resolvers { get; set; }
            [DataMember(Name = "country")] public string Country { get; set; }
            [DataMember(Name = "tcpMode")] public string TcpMode { get; set; }
            // MaxAnswer: DNS answer-size cap in bytes; 0 = Auto
            // (the core probes up to 1232), otherwise the manual
            // chip value (512 / 752 / 992). Applied at connect.
            [DataMember(Name = "maxAnswer")] public int MaxAnswer { get; set; }
            // Mtu: tunnel MTU; 0 = Auto/default, otherwise the
            // manual chip value (1280 / 1400 / 1500). Applied at
            // connect.
            [DataMember(Name = "mtu")] public int Mtu { get; set; }
            [DataMember(Name = "socksPort")] public int SocksPort { get; set; }
            [DataMember(Name = "httpPort")] public int HttpPort { get; set; }
            [DataMember(Name = "proxyUser")] public string ProxyUser { get; set; }
            [DataMember(Name = "proxyPass")] public string ProxyPass { get; set; }
            // Lan: when true the core binds SOCKS + HTTP to all
            // interfaces (0.0.0.0) so other devices on the LAN can
            // use the proxy; false (default) binds 127.0.0.1 only.
            [DataMember(Name = "lan")] public bool Lan { get; set; }
            // Auth: when true the core requires the shared proxy
            // username/password; false runs both proxies without
            // authentication (the stored credentials are kept, only
            // the requirement is lifted). Always sent explicitly.
            [DataMember(Name = "auth")] public bool Auth { get; set; }
            // Mode: "proxy" | "vpn" (1.0.6). In VPN mode the
            // user SOCKS/HTTP proxies and LAN stay off; instead
            // the core starts an internal SOCKS bridge on an
            // ephemeral loopback port, authenticated with the
            // fresh per-session VpnSocksUser/VpnSocksPass, and
            // pins its physical sockets to
            // PhysicalInterfaceIndex (from the VPN service
            // prepare step) so resolver/direct traffic cannot
            // loop into Wintun. GeoBypass / BypassList /
            // bandwidth caps apply identically in both modes.
            [DataMember(Name = "mode")] public string Mode { get; set; }
            [DataMember(Name = "vpnSocksUser")] public string VpnSocksUser { get; set; }
            [DataMember(Name = "vpnSocksPass")] public string VpnSocksPass { get; set; }
            [DataMember(Name = "physicalInterfaceIndex")] public int PhysicalInterfaceIndex { get; set; }
            [DataMember(Name = "geoBypass")] public bool GeoBypass { get; set; }
            [DataMember(Name = "bypassList")] public string BypassList { get; set; }
            [DataMember(Name = "bwDownKBps")] public int BwDownKBps { get; set; }
            [DataMember(Name = "bwUpKBps")] public int BwUpKBps { get; set; }
            // Session options (Android 1.0.8 parity, see
            // control-api.md): diagnostic logging, the resolver pool
            // lists for the core and the background probe's scan
            // transport.
            [DataMember(Name = "diagnosticLogs")] public bool DiagnosticLogs { get; set; }
            [DataMember(Name = "discoveryCandidates")] public string DiscoveryCandidates { get; set; }
            [DataMember(Name = "userCandidates")] public string UserCandidates { get; set; }
            [DataMember(Name = "probeResolvers")] public string ProbeResolvers { get; set; }
            [DataMember(Name = "scanOver")] public string ScanOver { get; set; }
        }

        // POST /v1/live-settings: changes the live connection without
        // a reconnect. Null fields are not sent (unchanged).
        [DataContract]
        public sealed class LiveSettingsRequest
        {
            [DataMember(Name = "geoBypass", EmitDefaultValue = false)] public bool? GeoBypass { get; set; }
            [DataMember(Name = "bypassDomains", EmitDefaultValue = false)] public string BypassDomains { get; set; }
            [DataMember(Name = "uploadLimitBps", EmitDefaultValue = false)] public long? UploadLimitBps { get; set; }
            [DataMember(Name = "downloadLimitBps", EmitDefaultValue = false)] public long? DownloadLimitBps { get; set; }
            [DataMember(Name = "diagnosticLogs", EmitDefaultValue = false)] public bool? DiagnosticLogs { get; set; }
        }

        // Thrown by the /v1/nettest and /v1/geo methods (only): it
        // carries the HTTP status, so the caller can tell "no such
        // endpoint" (404 — an old core, fall back to the built-in
        // behaviour) from "already running" (409 — just poll) from a
        // real failure (400 and the rest).
        public sealed class ApiException : InvalidOperationException
        {
            public int StatusCode { get; private set; }
            public ApiException(int statusCode, string message) : base(message) { StatusCode = statusCode; }
        }

        // ---- Network test (POST /v1/nettest/start, GET /v1/nettest,
        // POST /v1/nettest/stop). Shapes are the core's NetTestResult /
        // NetTestRow / NetTestSummary (core/nettest.go): stage 0 idle,
        // 1 plain, 2 zone, 3 tunnel, 4 done; a row cell is "ok",
        // "timeout", "servfail", "refused", "error" or "noconn";
        // verdict is "ok", "tcp_only", "zone_blocked", "dns_blocked"
        // or "no_server". ----

        [DataContract]
        public sealed class NetTestStartRequest
        {
            [DataMember(Name = "systemResolvers")] public string SystemResolvers { get; set; }
            [DataMember(Name = "resolvers")] public string Resolvers { get; set; }
            // Optional: the selected server's zone / pubkey. When
            // omitted the core uses the tunnel's own (set at connect);
            // with neither, stages 2-3 are skipped (noServer).
            [DataMember(Name = "zone")] public string Zone { get; set; }
            [DataMember(Name = "pubkey")] public string Pubkey { get; set; }
        }

        [DataContract]
        public sealed class NetTestRow
        {
            [DataMember(Name = "resolver")] public string Resolver { get; set; }
            [DataMember(Name = "system")] public bool System { get; set; }
            [DataMember(Name = "plainUdp")] public string PlainUdp { get; set; }
            [DataMember(Name = "plainTcp")] public string PlainTcp { get; set; }
            [DataMember(Name = "zoneUdp")] public string ZoneUdp { get; set; }
            [DataMember(Name = "zoneTcp")] public string ZoneTcp { get; set; }
            [DataMember(Name = "zoneAaaa")] public string ZoneAaaa { get; set; }
            [DataMember(Name = "rttMs")] public long RttMs { get; set; }
            [DataMember(Name = "verified")] public bool Verified { get; set; }
            [DataMember(Name = "transport")] public string Transport { get; set; }
            [DataMember(Name = "recordType")] public string RecordType { get; set; }
            [DataMember(Name = "answerLimit")] public int AnswerLimit { get; set; }
            [DataMember(Name = "sizeFailed")] public bool SizeFailed { get; set; }
            [DataMember(Name = "tunnelRttMs")] public long TunnelRttMs { get; set; }
        }

        [DataContract]
        public sealed class NetTestSummary
        {
            [DataMember(Name = "tested")] public int Tested { get; set; }
            [DataMember(Name = "plainWorks")] public int PlainWorks { get; set; }
            [DataMember(Name = "zoneReach")] public int ZoneReach { get; set; }
            [DataMember(Name = "zoneReachUdp")] public int ZoneReachUdp { get; set; }
            [DataMember(Name = "zoneReachTcp")] public int ZoneReachTcp { get; set; }
            [DataMember(Name = "verified")] public int Verified { get; set; }
            [DataMember(Name = "verifiedUdp")] public int VerifiedUdp { get; set; }
            [DataMember(Name = "verifiedTcp")] public int VerifiedTcp { get; set; }
            [DataMember(Name = "onlyAaaa")] public bool OnlyAaaa { get; set; }
            [DataMember(Name = "verdict")] public string Verdict { get; set; }
            [DataMember(Name = "recTcpMode")] public string RecTcpMode { get; set; }
            [DataMember(Name = "recMaxAnswer")] public int RecMaxAnswer { get; set; }
            [DataMember(Name = "hasRec")] public bool HasRec { get; set; }
            [DataMember(Name = "bestResolvers")] public string BestResolvers { get; set; }
        }

        [DataContract]
        public sealed class NetTestResult
        {
            [DataMember(Name = "running")] public bool Running { get; set; }
            [DataMember(Name = "stage")] public int Stage { get; set; }
            [DataMember(Name = "startedAt")] public long StartedAt { get; set; }
            [DataMember(Name = "finishedAt")] public long FinishedAt { get; set; }
            [DataMember(Name = "canceled")] public bool Canceled { get; set; }
            [DataMember(Name = "noServer")] public bool NoServer { get; set; }
            [DataMember(Name = "rows")] public List<NetTestRow> Rows { get; set; }
            [DataMember(Name = "summary")] public NetTestSummary Summary { get; set; }
            [DataMember(Name = "report")] public string Report { get; set; }
        }

        // ---- Geo files (POST /v1/geo/refresh, GET /v1/geo). Shape is
        // the core's GeoFilesInfo (core/geofiles.go): updatedAt is
        // unix ms; error/errorCode are "" after a success. ----

        [DataContract]
        public sealed class GeoFilesInfo
        {
            [DataMember(Name = "loaded")] public bool Loaded { get; set; }
            [DataMember(Name = "version")] public string Version { get; set; }
            [DataMember(Name = "updatedAt")] public long UpdatedAt { get; set; }
            [DataMember(Name = "ranges")] public int Ranges { get; set; }
            [DataMember(Name = "domains")] public int Domains { get; set; }
            [DataMember(Name = "updating")] public bool Updating { get; set; }
            [DataMember(Name = "error")] public string Error { get; set; }
            [DataMember(Name = "errorCode")] public string ErrorCode { get; set; }
            [DataMember(Name = "errorAt")] public long ErrorAt { get; set; }
            [DataMember(Name = "viaTunnel")] public bool ViaTunnel { get; set; }
        }

        private static T ReadJson<T>(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return (T)serializer.ReadObject(stream);
            }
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

        private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
        {
            try
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                ApiError err = ReadJson<ApiError>(body);
                if (!string.IsNullOrWhiteSpace(err.Error)) return err.Error;
            }
            catch (Exception)
            {
                // Fall through to the status-based message.
            }
            return "HTTP " + ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // Same as ReadErrorAsync, but keeps the HTTP status (see
        // ApiException): the nettest / geo callers need it.
        private static async Task<ApiException> MakeApiExceptionAsync(HttpResponseMessage response)
        {
            int code = (int)response.StatusCode;
            return new ApiException(code, await ReadErrorAsync(response).ConfigureAwait(false));
        }

        public async Task<VersionInfo> GetVersionAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/version").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
                return ReadJson<VersionInfo>(body);
            }
        }

        public async Task<StatusInfo> GetStatusAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/status").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
                return ReadJson<StatusInfo>(body);
            }
        }

        // Full Stats() JSON, verbatim. Returned as a string: the test build
        // only needs a few fields (already in StatusInfo) and the raw JSON
        // is shown in the log on demand.
        public async Task<string> GetStatsAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/stats").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
                return body;
            }
        }

        public async Task<ConnectResult> ConnectAsync(ConnectRequest request)
        {
            using (var content = new StringContent(WriteJson(request), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/connect", content).ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    string error = null;
                    try
                    {
                        ApiError err = ReadJson<ApiError>(body);
                        if (!string.IsNullOrWhiteSpace(err.Error)) error = err.Error;
                    }
                    catch (Exception) { }
                    throw new InvalidOperationException(error ??
                        "HTTP " + ((int)response.StatusCode).ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                }
                ConnectResult result = null;
                try { result = ReadJson<ConnectResult>(body); }
                catch (Exception) { }
                // An older core answered a bare {ok:true}; treat a
                // missing/unparseable body as Proxy mode with no
                // internal port. VPN callers validate the port
                // and fail closed when it is absent.
                return result ?? new ConnectResult { Ok = true, Mode = "proxy" };
            }
        }

        public async Task LiveSettingsAsync(LiveSettingsRequest request)
        {
            using (var content = new StringContent(WriteJson(request), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/live-settings", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
            }
        }

        public async Task DisconnectAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/disconnect", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
            }
        }

        public async Task<FailoverResult> FailoverAsync(FailoverRequest request)
        {
            using (var content = new StringContent(WriteJson(request), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/failover", content).ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
                return ReadJson<FailoverResult>(body);
            }
        }

        public async Task<ScanInfo> GetScanAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/scan").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
                return ReadJson<ScanInfo>(body);
            }
        }

        [DataContract]
        public sealed class TestServerResult
        {
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            [DataMember(Name = "latencyMs")] public long LatencyMs { get; set; }
            [DataMember(Name = "probe")] public string Probe { get; set; }
            [DataMember(Name = "error")] public string Error { get; set; }
        }

        // Android-parity server test: the core starts a fresh probe
        // tunnel with this server's config, dials through it, and
        // measures generate_204 latency. Never probe the zone
        // directly — it has no A records and no TCP listener, so a
        // zone:443 connect reports working servers unreachable.
        public async Task<TestServerResult> TestServerAsync(ScanStartRequest request)
        {
            using (var content = new StringContent(WriteJson(request), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _httpLong.PostAsync("v1/test-server", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return ReadJson<TestServerResult>(body);
            }
        }

        public async Task ScanStartAsync(ScanStartRequest request)
        {
            using (var content = new StringContent(WriteJson(request), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/scan/start", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
            }
        }

        public async Task ScanStopAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/scan/stop", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
            }
        }

        public async Task ScanPauseAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/scan/pause", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
            }
        }

        public async Task ScanResumeAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/scan/resume", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
            }
        }

        public async Task ShutdownAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/shutdown", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
            }
        }

        // ---- Network test (core /v1/nettest/*) ----

        // POST /v1/nettest/start. 409 = a test is already running,
        // 400 = bad input; both surface as ApiException (see above).
        public async Task NetTestStartAsync(NetTestStartRequest request)
        {
            using (var content = new StringContent(WriteJson(request), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/nettest/start", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw await MakeApiExceptionAsync(response).ConfigureAwait(false);
            }
        }

        // GET /v1/nettest: the core's NetTestResult JSON, verbatim.
        public async Task<NetTestResult> GetNetTestAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/nettest").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw await MakeApiExceptionAsync(response).ConfigureAwait(false);
                return ReadJson<NetTestResult>(body);
            }
        }

        // POST /v1/nettest/stop: idempotent, always {ok:true}.
        public async Task NetTestStopAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/nettest/stop", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw await MakeApiExceptionAsync(response).ConfigureAwait(false);
            }
        }

        // ---- Geo files (core /v1/geo*) ----

        // POST /v1/geo/refresh. 400 = no geo folder set, 409 = an
        // update is already running; both surface as ApiException.
        public async Task GeoRefreshAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/geo/refresh", content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw await MakeApiExceptionAsync(response).ConfigureAwait(false);
            }
        }

        // GET /v1/geo: the core's GeoFilesInfo JSON, verbatim.
        public async Task<GeoFilesInfo> GetGeoAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/geo").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw await MakeApiExceptionAsync(response).ConfigureAwait(false);
                return ReadJson<GeoFilesInfo>(body);
            }
        }

        // ---- Stats paths (for the Home quality score) ----

        // One Soar resolver path from /v1/stats ("pathStats"):
        // verified / suspended / RTT (nanoseconds, time.Duration) /
        // loss (0..1 over the recent outcome window). Only these four
        // fields are read; the rest of the stats JSON is ignored.
        [DataContract]
        public sealed class StatsPath
        {
            [DataMember(Name = "verified")] public bool Verified { get; set; }
            [DataMember(Name = "suspended")] public bool Suspended { get; set; }
            [DataMember(Name = "rtt")] public long RttNs { get; set; }
            [DataMember(Name = "loss")] public double Loss { get; set; }
            // Added by discovery and not vetted yet: does not count
            // against redundancy until it is verified (Android 1.0.8).
            [DataMember(Name = "candidate")] public bool Candidate { get; set; }
        }

        [DataContract]
        private sealed class StatsDto
        {
            [DataMember(Name = "pathStats")] public List<StatsPath> PathStats { get; set; }
        }

        // GET /v1/stats, returning only the path list (null when the
        // core is unreachable or the JSON has no paths). The caller
        // treats null / empty as "no score".
        public async Task<List<StatsPath>> GetStatsPathsAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/stats").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                try
                {
                    StatsDto dto = ReadJson<StatsDto>(body);
                    return dto != null ? dto.PathStats : null;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }
    }
}
