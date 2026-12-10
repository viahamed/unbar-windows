using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // 1.0.5 Network test (preview renderNettest): 4 steps run in order
    // — plain DNS, DNS to the server over UDP, DNS to the server over
    // TCP, and a real tunnel handshake. It changes nothing; on done it
    // suggests a TCP mode + answer size, "Use these settings" applies
    // them (max 16 saved profiles), and "Copy report" copies a
    // plain-text report with resolver addresses only.
    //
    // Honesty, step by step (the core exposes NO /v1/nettest endpoint,
    // so the core's own StartNetworkTest cannot be driven from here):
    // - Step 1 is a real system-DNS lookup of example.com.
    // - Steps 2–3 send a real hand-built DNS query for the server's
    //   zone to the first resolver of the current list (saved pool,
    //   else custom list, else the system's own DNS servers) over UDP
    //   / TCP, and pass only when a reply with a matching transaction
    //   ID arrives. They are reachability probes, not tunnel traffic.
    // - Step 4 NEVER claims a handshake it did not see: it passes
    //   only when the live tunnel status (from /v1/status polling)
    //   shows the server has authenticated. While disconnected it is
    //   reported as not performed, not as a pass.
    // - The suggestion is derived from the results: UDP blocked but
    //   TCP working suggests TCP mode "on" + answer size 512; anything
    //   else suggests TCP "auto" + answer size "auto".
    public partial class NetworkTestPage : UserControl, IPageRefreshable
    {
        // Step states: 0 pending, 1 active, 2 passed, 3 failed, 4 skipped.
        private const int Pending = 0;
        private const int Active = 1;
        private const int Passed = 2;
        private const int Failed = 3;
        private const int Skipped = 4;

        private AppState _state;
        private ConnectionService _connection;
        private ControlApiClient.StatusInfo _lastStatus;
        private bool _running;
        private bool _done;
        private bool _saved;
        private string _suggestedTcp = "auto";
        private string _suggestedSize = "auto";
        private string _testedResolver = string.Empty;
        private readonly int[] _stepState = new int[4];
        private readonly string[] _stepNote = new string[4];

        public NetworkTestPage()
        {
            InitializeComponent();
            _state = AppState.Current;
            _connection = _state != null ? _state.Connection : null;
            if (_connection != null) _connection.StatusUpdated += OnStatusUpdated;
        }

        private void OnStatusUpdated(object sender, ControlApiClient.StatusInfo status)
        {
            _lastStatus = status;
        }

        public void Refresh()
        {
            PaintSteps();
            UseButton.Visibility = _done && !_saved ? Visibility.Visible : Visibility.Collapsed;
            ForgetButton.Visibility = _done && _saved ? Visibility.Visible : Visibility.Collapsed;
            CopyButton.Visibility = _done ? Visibility.Visible : Visibility.Collapsed;
            RunButton.IsEnabled = !_running;
            SavedText.Text = _saved
                ? "Saved — " + _state.Settings.NetProfiles + " of 16 network profiles."
                : string.Empty;
        }

        private async void RunButton_Click(object sender, RoutedEventArgs e)
        {
            if (_running) return;
            _running = true;
            _done = false;
            _saved = false;
            _suggestedTcp = "auto";
            _suggestedSize = "auto";
            _testedResolver = string.Empty;
            for (int i = 0; i < 4; i++) { _stepState[i] = Pending; _stepNote[i] = string.Empty; }
            SuggestionText.Text = string.Empty;
            SavedText.Text = string.Empty;
            StatusText.Text = string.Empty;
            Refresh();

            string zone = _state.SelectedServer != null ? _state.SelectedServer.Zone : null;
            bool hasServer = !string.IsNullOrWhiteSpace(zone);
            string resolver = FirstTestResolver();
            _testedResolver = resolver ?? string.Empty;

            for (int step = 0; step < 4; step++)
            {
                _stepState[step] = Active;
                PaintSteps();
                bool ok = await RunStepAsync(step, zone, hasServer, resolver).ConfigureAwait(false);
                Dispatcher.Invoke(() =>
                {
                    _stepState[step] = ok ? Passed : (_stepNote[step].StartsWith("Skipped", StringComparison.Ordinal) ||
                        _stepNote[step].StartsWith("Not performed", StringComparison.Ordinal) ? Skipped : Failed);
                    PaintSteps();
                });
                if (step < 3) await Task.Delay(350).ConfigureAwait(false);
            }

            _running = false;
            _done = true;
            bool udpOk = _stepState[1] == Passed;
            bool tcpOk = _stepState[2] == Passed;
            if (!udpOk && tcpOk)
            {
                _suggestedTcp = "on";
                _suggestedSize = "512";
            }
            else
            {
                _suggestedTcp = "auto";
                _suggestedSize = "auto";
            }
            Dispatcher.Invoke(() =>
            {
                SuggestionText.Text = "Suggested for this network: TCP mode " + _suggestedTcp +
                    " · answer size " + _suggestedSize + ".";
                Refresh();
            });
        }

        private async Task<bool> RunStepAsync(int step, string zone, bool hasServer, string resolver)
        {
            if (step == 0)
            {
                // Step 1: plain DNS through the system resolver.
                try
                {
                    Task<IPAddress[]> lookup = Dns.GetHostAddressesAsync("example.com");
                    Task done = await Task.WhenAny(lookup, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                    if (done != lookup) { _stepNote[0] = "Failed — no answer within 5 s."; return false; }
                    IPAddress[] addrs = await lookup.ConfigureAwait(false);
                    if (addrs == null || addrs.Length == 0) { _stepNote[0] = "Failed — no address returned."; return false; }
                    _stepNote[0] = "Passes — example.com resolved.";
                    return true;
                }
                catch (Exception ex)
                {
                    _stepNote[0] = "Failed — " + ex.Message;
                    return false;
                }
            }

            if (step == 1 || step == 2)
            {
                // Steps 2–3: a real DNS query for the server zone, sent
                // to the first resolver of the current list.
                if (!hasServer)
                {
                    _stepNote[step] = "Skipped — no server yet; add one first (this step needs a server zone to query).";
                    return false;
                }
                if (string.IsNullOrEmpty(resolver))
                {
                    _stepNote[step] = "Skipped — no resolver to test against; run a scan first.";
                    return false;
                }
                string host;
                int port;
                if (!TrySplitEndpoint(resolver, out host, out port))
                {
                    _stepNote[step] = "Skipped — the saved resolver address is not valid.";
                    return false;
                }
                bool udp = step == 1;
                bool ok = udp
                    ? await ProbeDnsUdpAsync(host, port, zone).ConfigureAwait(false)
                    : await ProbeDnsTcpAsync(host, port, zone).ConfigureAwait(false);
                if (ok)
                {
                    _stepNote[step] = "Passes — the resolver answered over " + (udp ? "UDP" : "TCP") + ".";
                    return true;
                }
                _stepNote[step] = "Failed — no DNS answer from the resolver over " + (udp ? "UDP" : "TCP") + ".";
                return false;
            }

            // Step 4: a real tunnel handshake — only what the live
            // status actually observed. Never a simulated pass.
            if (_connection == null || !_connection.IsConnected)
            {
                _stepNote[3] = "Not performed — connect first; this step never claims a handshake that did not happen.";
                return false;
            }
            ControlApiClient.StatusInfo status = _lastStatus;
            if (status != null && (status.ServerEverAuth || status.Established))
            {
                _stepNote[3] = "Passes — the live tunnel authenticated with the server.";
                return true;
            }
            _stepNote[3] = "Failed — connected, but the server has not authenticated yet.";
            return false;
        }

        private void UseButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_done) return;
            _state.Settings.TcpMode = _suggestedTcp;
            _state.Settings.DnsSize = _suggestedSize;
            _state.Settings.NetProfiles = Math.Min(16, _state.Settings.NetProfiles + 1);
            _state.SaveSettings();
            _saved = true;
            _state.OnLog("Network test settings applied: TCP " + _suggestedTcp + ", answer size " + _suggestedSize + ".");
            Refresh();
        }

        private void ForgetButton_Click(object sender, RoutedEventArgs e)
        {
            _state.Settings.NetProfiles = Math.Max(0, _state.Settings.NetProfiles - 1);
            _state.SaveSettings();
            _saved = false;
            Refresh();
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_done) return;
            var lines = new List<string>();
            lines.Add("Unbar network test — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            string[] names =
            {
                "1. Plain DNS",
                "2. DNS to your server over UDP",
                "3. DNS to your server over TCP",
                "4. Real tunnel handshake"
            };
            for (int i = 0; i < 4; i++)
            {
                string verdict = _stepState[i] == Passed ? "PASS"
                    : _stepState[i] == Skipped ? "SKIPPED" : "FAIL";
                lines.Add(verdict + " — " + names[i] + " — " + _stepNote[i]);
            }
            lines.Add("Resolvers tested: " + (string.IsNullOrEmpty(_testedResolver) ? "none" : _testedResolver));
            lines.Add("Suggested: TCP mode " + _suggestedTcp + " · answer size " + _suggestedSize);
            lines.Add("Note: step 4 reports only a handshake observed on the live tunnel.");
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, lines.ToArray()));
                StatusText.Text = "Report copied.";
            }
            catch (Exception ex)
            {
                StatusText.Text = "Could not copy: " + ex.Message;
            }
        }

        // ---- Probes ----

        // First resolver to probe: the saved pool for the current list,
        // else the custom list, else the system's own DNS servers.
        private string FirstTestResolver()
        {
            AppSettings s = _state.Settings;
            string mode = s.ResolverMode;
            if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase)) mode = "custom";
            else if (string.Equals(mode, "import", StringComparison.OrdinalIgnoreCase)) mode = "import";
            else mode = "builtin";
            string csv;
            if (s.SavedPools != null && s.SavedPools.TryGetValue(mode, out csv) && !string.IsNullOrWhiteSpace(csv))
            {
                string first = csv.Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(first)) return first;
            }
            if (mode == "custom" && !string.IsNullOrWhiteSpace(s.CustomResolvers))
            {
                List<string> valid;
                int invalid;
                ResolverText.Parse(s.CustomResolvers, out valid, out invalid);
                if (valid.Count > 0) return valid[0];
            }
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (IPAddress dns in nic.GetIPProperties().DnsAddresses)
                    {
                        if (dns.AddressFamily == AddressFamily.InterNetwork)
                            return dns.ToString() + ":53";
                    }
                }
            }
            catch (Exception)
            {
                // No system resolver found; step 2–3 report it as skipped.
            }
            return null;
        }

        private static bool TrySplitEndpoint(string addr, out string host, out int port)
        {
            host = null;
            port = 53;
            if (string.IsNullOrWhiteSpace(addr)) return false;
            string normalized = ResolverText.NormalizeToken(addr.Trim());
            if (normalized == null) return false;
            if (normalized.StartsWith("[", StringComparison.Ordinal))
            {
                int close = normalized.IndexOf(']');
                host = normalized.Substring(1, close - 1);
                string rest = normalized.Substring(close + 1);
                if (rest.Length > 1) int.TryParse(rest.Substring(1), out port);
            }
            else
            {
                int colon = normalized.LastIndexOf(':');
                host = normalized.Substring(0, colon);
                int.TryParse(normalized.Substring(colon + 1), out port);
            }
            return true;
        }

        private async Task<bool> ProbeDnsUdpAsync(string host, int port, string zone)
        {
            ushort id = NextQueryId();
            byte[] query = BuildDnsQuery(id, zone, 16); // TXT for the zone.
            try
            {
                using (var client = new UdpClient())
                {
                    Task<int> send = client.SendAsync(query, query.Length, host, port);
                    Task done = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                    if (done != send)
                    {
                        ObserveFault(send);
                        return false;
                    }
                    await send.ConfigureAwait(false);
                    Task<UdpReceiveResult> receive = client.ReceiveAsync();
                    Task timeout = Task.Delay(TimeSpan.FromSeconds(3));
                    Task first = await Task.WhenAny(receive, timeout).ConfigureAwait(false);
                    if (first != receive)
                    {
                        // Disposing the client below cancels the pending
                        // receive; observe its fault so the exception
                        // does not go unobserved.
                        ObserveFault(receive);
                        return false;
                    }
                    UdpReceiveResult reply = await receive.ConfigureAwait(false);
                    return IsDnsReply(reply.Buffer, id);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private async Task<bool> ProbeDnsTcpAsync(string host, int port, string zone)
        {
            ushort id = NextQueryId();
            byte[] query = BuildDnsQuery(id, zone, 16); // TXT for the zone.
            try
            {
                using (var client = new TcpClient())
                {
                    Task connect = client.ConnectAsync(host, port);
                    Task done = await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                    if (done != connect || !client.Connected) return false;
                    await connect.ConfigureAwait(false);
                    NetworkStream stream = client.GetStream();
                    // DNS over TCP is length-prefixed (2-byte big-endian).
                    byte[] prefixed = new byte[query.Length + 2];
                    prefixed[0] = (byte)(query.Length >> 8);
                    prefixed[1] = (byte)(query.Length & 0xFF);
                    Array.Copy(query, 0, prefixed, 2, query.Length);
                    await stream.WriteAsync(prefixed, 0, prefixed.Length).ConfigureAwait(false);
                    byte[] lenBuf = await ReadExactAsync(stream, 2, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    if (lenBuf == null) return false;
                    int len = (lenBuf[0] << 8) | lenBuf[1];
                    if (len <= 0 || len > 65535) return false;
                    byte[] reply = await ReadExactAsync(stream, len, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    if (reply == null) return false;
                    return IsDnsReply(reply, id);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, TimeSpan timeout)
        {
            var buf = new byte[count];
            int read = 0;
            var deadline = DateTime.UtcNow + timeout;
            while (read < count)
            {
                if (DateTime.UtcNow >= deadline) return null;
                Task<int> r = stream.ReadAsync(buf, read, count - read);
                Task done = await Task.WhenAny(r, Task.Delay(TimeSpan.FromMilliseconds(500))).ConfigureAwait(false);
                if (done != r) continue;
                int n = await r.ConfigureAwait(false);
                if (n <= 0) return null;
                read += n;
            }
            return buf;
        }

        // Marks a task's exception as observed (reading Exception
        // does that) for tasks abandoned on a timeout; the task itself
        // is discarded. Without this, disposing the UdpClient while a
        // receive is pending leaves an unobserved fault behind.
        private static void ObserveFault(Task task)
        {
            if (task == null) return;
            task.ContinueWith(t => { Exception ignored = t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted);
        }

        private static ushort NextQueryId()
        {
            byte[] b = new byte[2];
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider()) rng.GetBytes(b);
            return (ushort)((b[0] << 8) | b[1]);
        }

        // Minimal DNS query: header (RD set, QDCOUNT 1) + QNAME + QTYPE
        // + QCLASS IN. Labels are capped at 63 bytes each, like any DNS
        // name; over-long labels make the query invalid (returns null
        // bytes is impossible here — callers pass a real zone name).
        private static byte[] BuildDnsQuery(ushort id, string name, ushort qtype)
        {
            var bytes = new List<byte>();
            bytes.Add((byte)(id >> 8));
            bytes.Add((byte)(id & 0xFF));
            bytes.Add(0x01); // RD set.
            bytes.Add(0x00);
            bytes.Add(0x00); bytes.Add(0x01); // QDCOUNT = 1.
            bytes.Add(0x00); bytes.Add(0x00); // ANCOUNT = 0.
            bytes.Add(0x00); bytes.Add(0x00); // NSCOUNT = 0.
            bytes.Add(0x00); bytes.Add(0x00); // ARCOUNT = 0.
            foreach (string label in name.Split('.'))
            {
                byte[] raw = Encoding.ASCII.GetBytes(label);
                if (raw.Length == 0 || raw.Length > 63) continue;
                bytes.Add((byte)raw.Length);
                bytes.AddRange(raw);
            }
            bytes.Add(0x00);
            bytes.Add((byte)(qtype >> 8));
            bytes.Add((byte)(qtype & 0xFF));
            bytes.Add(0x00); bytes.Add(0x01); // QCLASS IN.
            return bytes.ToArray();
        }

        // A reply counts when it is at least a header, carries our
        // transaction ID, and has the QR (response) bit set. The RCODE
        // does not matter: NXDOMAIN still proves the resolver (and the
        // path to it) works.
        private static bool IsDnsReply(byte[] buf, ushort id)
        {
            if (buf == null || buf.Length < 12) return false;
            ushort got = (ushort)((buf[0] << 8) | buf[1]);
            if (got != id) return false;
            return (buf[2] & 0x80) != 0;
        }

        // ---- Step painting ----

        private void PaintSteps()
        {
            PaintStep(Step1Mark, Step1Result, _stepState[0], _stepNote[0]);
            PaintStep(Step2Mark, Step2Result, _stepState[1], _stepNote[1]);
            PaintStep(Step3Mark, Step3Result, _stepState[2], _stepNote[2]);
            PaintStep(Step4Mark, Step4Result, _stepState[3], _stepNote[3]);
        }

        private static void PaintStep(TextBlock mark, TextBlock result, int state, string note)
        {
            if (mark == null) return;
            if (state == Passed)
            {
                mark.Text = "✓";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"));
            }
            else if (state == Active)
            {
                mark.Text = "●";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"));
            }
            else if (state == Failed)
            {
                mark.Text = "✕";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8A94A6"));
            }
            else if (state == Skipped)
            {
                mark.Text = "–";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8A94A6"));
            }
            else
            {
                mark.Text = "○";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8A94A6"));
            }
            if (result != null) result.Text = note ?? string.Empty;
        }
    }
}
