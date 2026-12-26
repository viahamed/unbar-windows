using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace UnbarWindows.Pages
{
    // 1.0.5 Network test (preview renderNettest): 4 steps run in order
    // — plain DNS, DNS to the server over UDP, DNS to the server over
    // TCP, and a real tunnel handshake. It changes nothing; on done it
    // suggests a TCP mode + answer size, "Use these settings" applies
    // them (max 16 saved profiles), and "Copy report" copies a
    // plain-text report with resolver addresses only.
    //
    // PRIMARY PATH — the core endpoint (POST /v1/nettest/start, polled
    // with GET /v1/nettest, stopped with POST /v1/nettest/stop). The
    // core runs the same 4 steps over up to 12 resolvers (the system's
    // own DNS servers first, then the current list's saved pool) and
    // reports its stage (0 idle, 1 plain, 2 zone, 3 tunnel, 4 done),
    // one row per resolver, and a summary with the verdict and the
    // suggestion (TCP mode + exact answer size). The 4 UI steps are
    // derived from the live rows while it runs (a step passes as soon
    // as any resolver passes it) and from the summary when it finishes.
    // The suggestion comes from the summary: RecTcpMode ("only" /
    // "on" / "auto") and RecMaxAnswer (0 = Auto, else the exact size
    // the core proved, e.g. 1088 — not rounded down to a chip).
    //
    // FALLBACK — the built-in probes below (RunStepAsync and friends).
    // They run ONLY when the endpoint is unavailable: the core is too
    // old for /v1/nettest (404), cannot be started, or the start call
    // fails. The fallback is the old behaviour, unchanged:
    // - Step 1 is a real system-DNS lookup of example.com.
    // - Steps 2–3 send a real hand-built DNS query for the server's
    // zone to the first resolver of the current list (saved pool,
    // else custom list, else the system's own DNS servers) over UDP
    // / TCP, and pass only when a reply with a matching transaction
    // ID arrives. They are reachability probes, not tunnel traffic.
    // - Step 4 NEVER claims a handshake it did not see: it passes
    // only when the live tunnel status (from /v1/status polling)
    // shows the server has authenticated. While disconnected it is
    // reported as not performed, not as a pass.
    // - The suggestion is derived from the results: UDP blocked but
    // TCP working suggests TCP mode "on" + answer size 512; anything
    // else suggests TCP "auto" + answer size "auto".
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
        private bool _hasSuggestion;
        private string _suggestedTcp = "auto";
        private string _suggestedSize = "auto";
        private string _testedResolver = string.Empty;
        private readonly int[] _stepState = new int[4];
        private readonly string[] _stepNote = new string[4];

        // Endpoint path: true while the core test runs / ran; the
        // local probes are the fallback only (see the class comment).
        private bool _endpointMode;
        private string _coreReport;
        private DispatcherTimer _pollTimer;
        private volatile bool _cancelLocal;

        public NetworkTestPage()
        {
            InitializeComponent();
            _state = AppState.Current;
            _connection = _state != null ? _state.Connection : null;
            if (_connection != null) _connection.StatusUpdated += OnStatusUpdated;
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _pollTimer.Tick += async (sender, e) => { await PollNetTestOnceAsync().ConfigureAwait(false); };
            Unloaded += OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _pollTimer.Stop();
        }

        private void OnStatusUpdated(object sender, ControlApiClient.StatusInfo status)
        {
            _lastStatus = status;
        }

        public void Refresh()
        {
            IntroText.Text = Strings.Get("nt_intro");
            Step1Name.Text = "1. " + Strings.Get("nt_s1");
            Step2Name.Text = "2. " + Strings.Get("nt_s2");
            Step3Name.Text = "3. " + Strings.Get("nt_s3");
            Step4Name.Text = "4. " + Strings.Get("nt_s4");
            ReportNoteText.Text = Strings.Get("nt_report_note");
            RunButton.Content = Strings.Get("nt_run");
            CancelButton.Content = Strings.Get("scan_stop");
            UseButton.Content = Strings.Get("nt_use");
            ForgetButton.Content = Strings.Get("nt_forget");
            CopyButton.Content = Strings.Get("nt_report");
            PaintSteps();
            UseButton.Visibility = _done && !_saved && _hasSuggestion ? Visibility.Visible : Visibility.Collapsed;
            UpdateSavedCard();
            CopyButton.Visibility = _done ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.Visibility = _running ? Visibility.Visible : Visibility.Collapsed;
            RunButton.IsEnabled = !_running;
        }

        // Saved card whenever this network has an entry (before
        // any test too), with Forget inside it.
        private void UpdateSavedCard()
        {
            NetworkSettings entry = _state != null
                ? NetworkSettingsStore.ForCurrentNetwork(_state.Settings) : null;
            _saved = entry != null;
            SavedCard.Visibility = entry != null ? Visibility.Visible : Visibility.Collapsed;
            if (entry != null)
            {
                string tcp = string.IsNullOrWhiteSpace(entry.TcpMode) ||
                    string.Equals(entry.TcpMode, "auto", StringComparison.OrdinalIgnoreCase)
                    ? Strings.Get("nt_tcp_auto") : entry.TcpMode;
                string size = entry.MaxAnswer > 0
                    ? Strings.FaNum(entry.MaxAnswer.ToString(CultureInfo.InvariantCulture))
                    : Strings.Get("nt_size_auto");
                SavedText.Text = Strings.F("nt_saved_entry", "tcp", tcp, "size", size);
            }
        }

        private async void RunButton_Click(object sender, RoutedEventArgs e)
        {
            if (_running) return;
            _cancelLocal = false;
            _running = true;
            _done = false;
            _saved = false;
            _hasSuggestion = false;
            _endpointMode = false;
            _coreReport = null;
            _suggestedTcp = "auto";
            _suggestedSize = "auto";
            _testedResolver = string.Empty;
            for (int i = 0; i < 4; i++) { _stepState[i] = Pending; _stepNote[i] = string.Empty; }
            SuggestionText.Text = string.Empty;
            VerdictText.Visibility = Visibility.Collapsed;
            CountsText.Visibility = Visibility.Collapsed;
            OnlyAaaaText.Visibility = Visibility.Collapsed;
            RowsPanel.Children.Clear();
            StatusText.Text = string.Empty;
            Refresh();

            try
            {
                bool endpointTried = await TryRunEndpointAsync().ConfigureAwait(true);
                if (endpointTried) return;
                await RunLocalProbesAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _running = false;
                StatusText.Text = ex.Message;
                Refresh();
            }
        }

        // ---- Endpoint path ----

        // Starts the core test and begins polling. Returns true when
        // the endpoint path took over (started, or already running and
        // now polled); false when the caller should run the local
        // probes instead.
        private async Task<bool> TryRunEndpointAsync()
        {
            if (_connection == null) return false;
            if (!_connection.IsCoreRunning)
            {
                bool coreOk = await _connection.EnsureCoreAsync().ConfigureAwait(false);
                if (!coreOk) return false;
            }
            string systemCsv = SystemResolversCsv();
            string resolversCsv = TestResolversCsv();
            StoredServer server = _state.SelectedServer;
            ConnectionService.EndpointStartResult start = await _connection.NetTestStartAsync(
                systemCsv, resolversCsv,
                server != null ? server.Zone : null,
                server != null ? server.Pubkey : null).ConfigureAwait(false);
            if (start.Started || start.AlreadyRunning)
            {
                _endpointMode = true;
                _testedResolver = resolversCsv;
                Dispatcher.Invoke(() =>
                {
                    StatusText.Text = Strings.Get("nt_running");
                    Refresh();
                    _pollTimer.Start();
                });
                await PollNetTestOnceAsync().ConfigureAwait(false);
                return true;
            }
            if (start.NoEndpoint)
            {
                // Old core: say so once, then run the local probes.
                Dispatcher.Invoke(() => { StatusText.Text = Strings.Get("nt_core_old"); });
                return false;
            }
            // Any other start failure: the local probes are still the
            // honest fallback (they need no core at all).
            return false;
        }

        private async Task PollNetTestOnceAsync()
        {
            if (!_running || !_endpointMode || _connection == null) return;
            ControlApiClient.NetTestResult result;
            try
            {
                result = await _connection.GetNetTestAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The core went away mid-test: stop polling and leave
                // the steps as they stand; the user can run it again.
                Dispatcher.Invoke(() =>
                {
                    _pollTimer.Stop();
                    _running = false;
                    StatusText.Text = Strings.Get("nt_core_old");
                    Refresh();
                });
                return;
            }
            if (result == null) return;
            try { Dispatcher.Invoke(() => ApplyNetTestResult(result)); }
            catch (Exception ex) { _state.OnLog("Network test update failed: " + ex.Message); }
        }

        private void ApplyNetTestResult(ControlApiClient.NetTestResult result)
        {
            if (result == null) return;
            if (result.Running)
            {
                // Live: a step passes as soon as any row passes it;
                // the current stage's step is active.
                ApplyLiveSteps(result);
                PaintSteps();
                return;
            }
            FinishEndpointTest(result);
        }

        private void ApplyLiveSteps(ControlApiClient.NetTestResult result)
        {
            List<ControlApiClient.NetTestRow> rows = result.Rows ?? new List<ControlApiClient.NetTestRow>();
            int plainCount = 0, udpCount = 0, tcpCount = 0, verifiedCount = 0;
            foreach (var row in rows)
            {
                if (row == null) continue;
                if (IsOk(row.PlainUdp) || IsOk(row.PlainTcp)) plainCount++;
                if (IsOk(row.ZoneUdp) || IsOk(row.ZoneAaaa)) udpCount++;
                if (IsOk(row.ZoneTcp)) tcpCount++;
                if (row.Verified) verifiedCount++;
            }
            int activeStep = result.Stage == 1 ? 0 : result.Stage == 2 ? 1 : result.Stage == 3 ? 3 : -1;
            SetLiveStep(0, plainCount, activeStep, rows.Count);
            SetLiveStep(1, udpCount, activeStep, rows.Count);
            SetLiveStep(2, tcpCount, activeStep, rows.Count);
            SetLiveStep(3, verifiedCount, activeStep, rows.Count);
        }

        private void SetLiveStep(int step, int passedCount, int activeStep, int tested)
        {
            if (passedCount > 0)
            {
                _stepState[step] = Passed;
                _stepNote[step] = Strings.F("nt_note_count", "n", passedCount, "m", tested);
            }
            else if (step == activeStep)
            {
                _stepState[step] = Active;
                _stepNote[step] = Strings.Get("nt_step_running");
            }
            else
            {
                _stepState[step] = Pending;
                _stepNote[step] = string.Empty;
            }
        }

        private void FinishEndpointTest(ControlApiClient.NetTestResult result)
        {
            _pollTimer.Stop();
            _running = false;
            _done = true;
            _coreReport = result.Report;
            ControlApiClient.NetTestSummary summary = result.Summary ?? new ControlApiClient.NetTestSummary();
            bool noServer = result.NoServer;

            _stepState[0] = summary.PlainWorks > 0 ? Passed : Failed;
            _stepNote[0] = StepNoteFromCounts(summary.PlainWorks, summary.Tested);
            _stepState[1] = noServer ? Skipped : summary.ZoneReachUdp > 0 ? Passed : Failed;
            _stepNote[1] = noServer ? Strings.Get("nt_verdict_noserver")
                : StepNoteFromCounts(summary.ZoneReachUdp, summary.Tested);
            _stepState[2] = noServer ? Skipped : summary.ZoneReachTcp > 0 ? Passed : Failed;
            _stepNote[2] = noServer ? Strings.Get("nt_verdict_noserver")
                : StepNoteFromCounts(summary.ZoneReachTcp, summary.Tested);
            _stepState[3] = noServer ? Skipped : summary.Verified > 0 ? Passed : Failed;
            _stepNote[3] = noServer ? Strings.Get("nt_verdict_noserver")
                : StepNoteFromCounts(summary.Verified, summary.Tested);

            _hasSuggestion = summary.HasRec;
            if (summary.HasRec)
            {
                _suggestedTcp = string.IsNullOrWhiteSpace(summary.RecTcpMode) ? "auto" : summary.RecTcpMode;
                _suggestedSize = summary.RecMaxAnswer > 0
                    ? summary.RecMaxAnswer.ToString(CultureInfo.InvariantCulture)
                    : "auto";
                SuggestionText.Text = Strings.F("nt_suggest",
                    "tcp", _suggestedTcp == "auto" ? Strings.Get("nt_tcp_auto") : _suggestedTcp,
                    "size", _suggestedSize == "auto" ? Strings.Get("nt_size_auto")
                        : Strings.FaNum(_suggestedSize));
            }
            else
            {
                _suggestedTcp = "auto";
                _suggestedSize = "auto";
                SuggestionText.Text = string.Empty;
            }

            string verdict = summary.Verdict ?? string.Empty;
            if (result.Canceled)
            {
                StatusText.Text = Strings.Get("nt_canceled");
            }
            else if (verdict == "tcp_only")
            {
                StatusText.Text = Strings.Get("nt_verdict_tcp");
            }
            else if (verdict == "zone_blocked")
            {
                StatusText.Text = Strings.Get("nt_verdict_blocked");
            }
            else if (verdict == "dns_blocked")
            {
                StatusText.Text = Strings.Get("nt_verdict_dns");
            }
            else if (verdict == "no_server")
            {
                StatusText.Text = Strings.Get("nt_verdict_noserver");
            }
            else if (verdict == "ok" || summary.Verified > 0)
            {
                StatusText.Text = string.Empty;
                VerdictText.Text = Strings.Get("nt_verdict_ok");
                VerdictText.Visibility = Visibility.Visible;
            }
            else
            {
                StatusText.Text = string.Empty;
            }
            if (!result.Canceled && summary.Tested > 0)
            {
                CountsText.Text = Strings.F("nt_counts",
                    "n", Strings.FaNum(summary.Tested.ToString(CultureInfo.InvariantCulture)),
                    "a", Strings.FaNum(summary.PlainWorks.ToString(CultureInfo.InvariantCulture)),
                    "b", Strings.FaNum(summary.ZoneReach.ToString(CultureInfo.InvariantCulture)),
                    "c", Strings.FaNum(summary.Verified.ToString(CultureInfo.InvariantCulture)));
                CountsText.Visibility = Visibility.Visible;
            }
            OnlyAaaaText.Text = summary.OnlyAaaa ? Strings.Get("nt_only_aaaa") : string.Empty;
            OnlyAaaaText.Visibility = summary.OnlyAaaa ? Visibility.Visible : Visibility.Collapsed;
            BuildResolverRows(result.Rows);
            Refresh();
        }

        private static string StatusWord(string cell)
        {
            switch ((cell ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "ok": return Strings.Get("nt_st_ok");
                case "timeout": return Strings.Get("nt_st_timeout");
                case "refused": return Strings.Get("nt_st_refused");
                case "servfail": return Strings.Get("nt_st_servfail");
                case "": return Strings.Get("nt_st_none");
                default: return Strings.Get("nt_st_error");
            }
        }

        // Per-resolver rows from the core endpoint data. The local
        // fallback has no such rows and shows none (no invented
        // data).
        private void BuildResolverRows(List<ControlApiClient.NetTestRow> rows)
        {
            RowsPanel.Children.Clear();
            if (rows == null) return;
            foreach (ControlApiClient.NetTestRow row in rows)
            {
                if (row == null) continue;
                var card = new Border
                {
                    CornerRadius = (CornerRadius)FindResource("InnerPanelRadius"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                card.SetResourceReference(Border.BackgroundProperty, "SurfaceLowBrush");
                card.SetResourceReference(Border.BorderBrushProperty, "OutlineBrush");
                var body = new StackPanel();
                var title = new TextBlock
                {
                    Text = (row.Resolver ?? string.Empty) +
                        (row.System ? " · " + Strings.Get("nt_network_dns") : string.Empty),
                    FontSize = TypeScale.Body,
                    FontWeight = FontWeights.Bold,
                    FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                    FlowDirection = FlowDirection.LeftToRight,
                    TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                body.Children.Add(title);
                string[] lines =
                {
                    Strings.F("nt_row_plain", "u", StatusWord(row.PlainUdp), "t", StatusWord(row.PlainTcp)),
                    Strings.F("nt_row_server", "u", StatusWord(row.ZoneUdp), "t", StatusWord(row.ZoneTcp)) +
                        (string.IsNullOrEmpty(row.ZoneAaaa) ? string.Empty
                            : Strings.F("nt_row_aaaa", "v", StatusWord(row.ZoneAaaa))),
                    row.Verified
                        ? Strings.F("nt_row_tunnel",
                            "t", string.IsNullOrEmpty(row.Transport) ? "—" : row.Transport.ToUpperInvariant(),
                            "r", string.IsNullOrEmpty(row.RecordType) ? "—" : row.RecordType.ToUpperInvariant(),
                            "b", Strings.FaNum(row.AnswerLimit.ToString(CultureInfo.InvariantCulture)),
                            "m", Strings.FaNum(row.TunnelRttMs.ToString(CultureInfo.InvariantCulture)))
                        : Strings.Get("nt_row_tunnel_none")
                };
                foreach (string line in lines)
                {
                    var text = new TextBlock
                    {
                        Text = line,
                        FontSize = TypeScale.Small,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 2, 0, 0)
                    };
                    text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    body.Children.Add(text);
                }
                card.Child = body;
                RowsPanel.Children.Add(card);
            }
        }

        private static string StepNoteFromCounts(int passed, int tested)
        {
            if (passed <= 0) return Strings.Get("nt_note_none");
            return Strings.F("nt_note_count", "n", passed, "m", tested);
        }

        private static bool IsOk(string cell)
        {
            return string.Equals(cell, "ok", StringComparison.OrdinalIgnoreCase);
        }

        private async void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_running) return;
            if (!_endpointMode)
            {
                _cancelLocal = true;
                StatusText.Text = Strings.Get("nt_canceled");
                return;
            }
            _pollTimer.Stop();
            bool stopped = _connection != null &&
                await _connection.NetTestStopAsync().ConfigureAwait(true);
            if (!stopped)
            {
                Toast.ShowErrorKey("nettest_cancel_fail");
                _pollTimer.Start();
                return;
            }
            // One last poll: the core keeps the partial result, marked
            // canceled, and FinishEndpointTest shows what passed.
            ControlApiClient.NetTestResult result = null;
            try { result = await _connection.GetNetTestAsync().ConfigureAwait(false); }
            catch (Exception) { result = null; }
            Dispatcher.Invoke(() =>
            {
                if (result != null) FinishEndpointTest(result);
                else
                {
                    _running = false;
                    StatusText.Text = Strings.Get("nt_canceled");
                    Refresh();
                }
            });
        }

        // ---- Local probes (fallback only) ----

        private async Task RunLocalProbesAsync()
        {
            string zone = _state.SelectedServer != null ? _state.SelectedServer.Zone : null;
            bool hasServer = !string.IsNullOrWhiteSpace(zone);
            string resolver = FirstTestResolver();
            _testedResolver = resolver ?? string.Empty;

            for (int step = 0; step < 4; step++)
            {
                if (_cancelLocal) break;
                _stepState[step] = Active;
                PaintSteps();
                bool ok = await RunStepAsync(step, zone, hasServer, resolver).ConfigureAwait(true);
                Dispatcher.Invoke(() =>
                {
                    _stepState[step] = ok ? Passed : (_stepNote[step].StartsWith("Skipped", StringComparison.Ordinal) ||
                        _stepNote[step].StartsWith("Not performed", StringComparison.Ordinal) ? Skipped : Failed);
                    PaintSteps();
                });
                if (step < 3) await Task.Delay(350).ConfigureAwait(true);
            }

            _running = false;
            if (_cancelLocal)
            {
                Dispatcher.Invoke(() =>
                {
                    StatusText.Text = Strings.Get("nt_canceled");
                    Refresh();
                });
                return;
            }
            _done = true;
            _hasSuggestion = true;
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
                SuggestionText.Text = Strings.F("nt_suggest",
                    "tcp", _suggestedTcp == "auto" ? Strings.Get("nt_tcp_auto") : _suggestedTcp,
                    "size", _suggestedSize == "auto" ? Strings.Get("nt_size_auto") : Strings.FaNum(_suggestedSize));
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
                    if (done != lookup) { ObserveFault(lookup); _stepNote[0] = "Failed — no answer within 5 s."; return false; }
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

        // "Use for this network" (Android NetworkSettingsStore): the
        // suggested TCP mode and answer size are saved for THIS network
        // only (keyed by a hash, never a name) and override the global
        // Settings on connects here; other networks keep the global
        // ones. At most 16 networks, oldest dropped.
        private void UseButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_done) return;
            NetworkIdentity.Info net = NetworkIdentity.Current();
            if (net == null)
            {
                StatusText.Text = Strings.Get("net_mode_no_dns");
                return;
            }
            int size;
            int maxAnswer = int.TryParse(_suggestedSize, out size) ? size : 0;
            NetworkSettingsStore.Save(_state.Settings, net.Key, _suggestedTcp, maxAnswer);
            _state.Settings.NetProfiles = _state.Settings.NetworkSettingsList.Count;
            if (!_state.SaveSettings())
            {
                Toast.ShowError(Strings.F("save_fail", "e", _state.LastSaveError ?? string.Empty));
                return;
            }
            _saved = true;
            Toast.ShowKey("toast_saved");
            _state.OnLog("Network test settings saved for this network: TCP " + _suggestedTcp + ", answer size " + _suggestedSize + ".");
            Refresh();
        }

        private void ForgetButton_Click(object sender, RoutedEventArgs e)
        {
            NetworkIdentity.Info net = NetworkIdentity.Current();
            if (net != null) NetworkSettingsStore.Forget(_state.Settings, net.Key);
            _state.Settings.NetProfiles = _state.Settings.NetworkSettingsList == null ? 0 : _state.Settings.NetworkSettingsList.Count;
            _state.SaveSettings();
            _saved = false;
            Refresh();
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_done) return;
            // Endpoint path: the core's own report (counts + verdict +
            // suggestion; resolver addresses only, never the server
            // address or key).
            if (_endpointMode && !string.IsNullOrWhiteSpace(_coreReport))
            {
                try
                {
                    Clipboard.SetText(_coreReport);
                    StatusText.Text = string.Empty;
                    Toast.ShowKey("toast_copied");
                }
                catch (Exception ex)
                {
                    StatusText.Text = Strings.F("copy_fail", "e", ex.Message);
                }
                return;
            }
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
                StatusText.Text = string.Empty;
                Toast.ShowKey("toast_copied");
            }
            catch (Exception ex)
            {
                StatusText.Text = Strings.F("copy_fail", "e", ex.Message);
            }
        }

        // ---- Probes ----

        // The system's own DNS servers, as "ip:53" CSV (deduped, in
        // NIC order). Sent as systemResolvers: the core tests them
        // first and marks them as the network's own.
        private static string SystemResolversCsv()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var addrs = new List<string>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (IPAddress dns in nic.GetIPProperties().DnsAddresses)
                    {
                        if (dns.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string addr = dns.ToString() + ":53";
                            if (seen.Add(addr)) addrs.Add(addr);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // No system resolver found; the core reports it.
            }
            return string.Join(",", addrs.ToArray());
        }

        // The resolvers to test: the saved pool for the current list,
        // else the custom list, else empty (the core then tests only
        // the system resolvers). The core caps the list at 12 itself.
        private string TestResolversCsv()
        {
            // The saved pool of the current list (Built-in / Custom /
            // Import / this network), else that list itself.
            AppSettings s = _state.Settings;
            List<string> pool = ResolverLists.Pool(s);
            if (pool.Count > 0) return string.Join(",", pool.ToArray());
            List<string> list = ResolverLists.ModeList(s);
            return list.Count > 0 ? string.Join(",", list.ToArray()) : string.Empty;
        }

        // First resolver to probe: the saved pool for the current list,
        // else that list, else the system's own DNS servers.
        private string FirstTestResolver()
        {
            AppSettings s = _state.Settings;
            List<string> pool = ResolverLists.Pool(s);
            if (pool.Count > 0) return pool[0];
            List<string> list = ResolverLists.ModeList(s);
            if (list.Count > 0) return list[0];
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
                    if (done != connect) { ObserveFault(connect); return false; }
                    if (!client.Connected) return false;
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
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return null;
                Task<int> r = stream.ReadAsync(buf, read, count - read);
                Task done = await Task.WhenAny(r, Task.Delay(remaining)).ConfigureAwait(false);
                if (done != r) { ObserveFault(r); return null; }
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
                mark.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
            }
            else if (state == Active)
            {
                mark.Text = "●";
                mark.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
            }
            else if (state == Failed)
            {
                mark.Text = "✕";
                mark.Foreground = (Brush)mark.FindResource("GreyBrush");
            }
            else if (state == Skipped)
            {
                mark.Text = "–";
                mark.Foreground = (Brush)mark.FindResource("GreyBrush");
            }
            else
            {
                mark.Text = "○";
                mark.Foreground = (Brush)mark.FindResource("GreyBrush");
            }
            if (result != null) result.Text = note ?? string.Empty;
        }
    }
}
