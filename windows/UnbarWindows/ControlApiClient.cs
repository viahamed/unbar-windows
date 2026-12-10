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

        public ControlApiClient(string host, int port, string token)
        {
            if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("token must not be empty", nameof(token));
            _http = new HttpClient
            {
                BaseAddress = new Uri("http://" + host + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/"),
                Timeout = TimeSpan.FromSeconds(30)
            };
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public void Dispose()
        {
            _http.Dispose();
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
            [DataMember(Name = "serverEverAuth")] public bool ServerEverAuth { get; set; }
            [DataMember(Name = "rttMs")] public long RttMs { get; set; }
            [DataMember(Name = "healthyResolvers")] public int HealthyResolvers { get; set; }
            [DataMember(Name = "totalResolvers")] public int TotalResolvers { get; set; }
            [DataMember(Name = "activeStreams")] public int ActiveStreams { get; set; }
            [DataMember(Name = "up")] public long Up { get; set; }
            [DataMember(Name = "down")] public long Down { get; set; }
            [DataMember(Name = "wireUp")] public ulong WireUp { get; set; }
            [DataMember(Name = "wireDown")] public ulong WireDown { get; set; }
        }

        [DataContract]
        public sealed class ScanInfo
        {
            [DataMember(Name = "running")] public bool Running { get; set; }
            [DataMember(Name = "paused")] public bool Paused { get; set; }
            [DataMember(Name = "lastResult")] public string LastResult { get; set; }
            [DataMember(Name = "respondingResolvers")] public int RespondingResolvers { get; set; }
            [DataMember(Name = "scanVerifiedCount")] public int ScanVerifiedCount { get; set; }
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
            [DataMember(Name = "socksPort")] public int SocksPort { get; set; }
            [DataMember(Name = "httpPort")] public int HttpPort { get; set; }
            [DataMember(Name = "proxyUser")] public string ProxyUser { get; set; }
            [DataMember(Name = "proxyPass")] public string ProxyPass { get; set; }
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

        public async Task ConnectAsync(ConnectRequest request)
        {
            using (var content = new StringContent(WriteJson(request), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage response = await _http.PostAsync("v1/connect", content).ConfigureAwait(false))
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

        public async Task<ScanInfo> GetScanAsync()
        {
            using (HttpResponseMessage response = await _http.GetAsync("v1/scan").ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadErrorAsync(response).ConfigureAwait(false));
                return ReadJson<ScanInfo>(body);
            }
        }

        public async Task ScanStartAsync()
        {
            using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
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
    }
}
