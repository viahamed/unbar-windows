using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Settings page, scan + saved-resolvers sections (partial;
    // see SettingsPage.xaml.cs for the rest of the page).
    public partial class SettingsPage
    {
        // ---- Scan ----

        // One Scan / Stop button (Android, no Pause).
        private async void ScanButton_Click(object sender, RoutedEventArgs e)
        {
            ScanTracker tracker = _state == null ? null : _state.Scans;
            if (tracker == null) return;
            if (tracker.Running)
            {
                ScanButton.IsEnabled = false;
                try { await tracker.StopAsync().ConfigureAwait(true); }
                finally { RenderScan(); }
                return;
            }
            if (tracker.Busy) return;
            StoredServer server = _state.SelectedServer;
            if (server == null)
            {
                ScanStatusText.Text = Strings.Get("scan_no_server");
                ScanStatusText.Visibility = Visibility.Visible;
                A11y.Announce(ScanStatusText);
                return;
            }
            // A Custom list typed but not saved yet (focus still in
            // the box) is saved first, so the scan reads it (Android
            // pendingCustomResolvers).
            if (ResolverLists.Mode(_state.Settings) == "custom" && CustomBox.IsKeyboardFocusWithin)
                CustomBox_LostFocus(CustomBox, null);
            // Nothing to scan: say so (the list itself, never an old
            // pool key, decides).
            if (ResolverLists.Mode(_state.Settings) != "builtin" && ResolverLists.ModeList(_state.Settings).Count == 0)
            {
                ScanStatusText.Text = ResolverLists.Mode(_state.Settings) == "network"
                    ? Strings.Get("net_mode_no_dns") : Strings.Get("res_list_empty");
                return;
            }
            await tracker.StartAsync(server).ConfigureAwait(true);
            RenderScan();
        }

        private void OnScanChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(RenderScan));
        }

        // Paints the Scan button, the status line, the stepper and the
        // saved box from the shared tracker, for the current tab only.
        private void RenderScan()
        {
            if (_state == null || _state.Scans == null || ScanButton == null) return;
            ScanTracker tracker = _state.Scans;
            string key = ResolverLists.PoolKey(_state.Settings);
            bool runningHere = tracker.IsRunningFor(key);
            bool runningElsewhere = tracker.Running && !runningHere;
            bool busy = tracker.Busy;
            ScanText.PaintScanButton(ScanButton, runningHere,
                runningHere ? !tracker.StopRequested : !busy, true);
            bool tcp = string.Equals(tracker.RunningScanOver, "udptcp", StringComparison.OrdinalIgnoreCase);
            ScanText.PaintScanOver(ScanUdpChip, ScanUdpTcpChip, ScanOverRunningText, runningHere, tcp);
            ScanUdpChip.IsEnabled = !busy;
            ScanUdpTcpChip.IsEnabled = !busy;
            ResModeBuiltinChip.IsEnabled = !busy;
            ResModeCustomChip.IsEnabled = !busy;
            ResModeImportChip.IsEnabled = !busy;
            ResModeNetworkChip.IsEnabled = !busy;
            ImportButton.IsEnabled = !busy;
            CustomClearButton.IsEnabled = !busy;
            CustomViewButton.IsEnabled = !busy;
            ImportClearButton.IsEnabled = !busy;
            ImportViewButton.IsEnabled = !busy;

            CompletedScan done = runningHere ? null : tracker.CompletedFor(key);
            if (runningHere)
            {
                ControlApiClient.ScanInfo live = tracker.Live ?? new ControlApiClient.ScanInfo();
                // No status line while running: the fixed stage
                // rows show the counts; repeating them duplicated.
                ScanStatusText.Text = string.Empty;
                UpdateStepper(true, false, live.Stage, live.Tested, live.Total, live.RespondingResolvers, live.ScanVerifiedCount, 0);
            }
            else if (done != null)
            {
                ScanStatusText.Text = tracker.StatusFor(key) ?? string.Empty;
                UpdateStepper(true, true, 3, done.Tested, done.Total, done.Responding, done.Verified,
                    done.Rows == null
                        ? Math.Min(done.Verified, ResolverLists.PoolCap)
                        : Math.Min(done.Rows.Count, ResolverLists.PoolCap));
            }
            else
            {
                ScanStatusText.Text = runningElsewhere ? Strings.Get("scan_scanning") : (tracker.StatusFor(key) ?? string.Empty);
                UpdateStepper(false, false, 0, 0, 0, 0, 0, 0);
            }
            ScanStatusText.Visibility = string.IsNullOrEmpty(ScanStatusText.Text)
                ? Visibility.Collapsed : Visibility.Visible;
            if (!string.IsNullOrEmpty(ScanStatusText.Text) &&
                _announcedScanStatus != null && _announcedScanStatus != ScanStatusText.Text)
                A11y.Announce(ScanStatusText);
            _announcedScanStatus = ScanStatusText.Text;
            RefreshSavedList();
        }

        // Stepper states: live while this tab's scan runs (real core
        // stage: 1 screening, 2 vetting, 3 ranking/saving), final once
        // it finished, hidden before the tab's first scan.
        private void UpdateStepper(bool show, bool completed, int coreStage, int tested, int total, int responding, int verified, int saved)
        {
            if (!show)
            {
                StepperPanel.Visibility = Visibility.Collapsed;
                StopSetScanSlide();
                return;
            }
            StepperPanel.Visibility = Visibility.Visible;
            int stage = completed ? 3 : (coreStage < 1 ? 1 : coreStage);
            bool stage1Done = completed || stage > 1 || (total > 0 && tested >= total);
            ScanStepState s1 = stage1Done ? ScanStepState.Done : ScanStepState.Active;
            ScanStepState s2 = completed || stage > 2 ? ScanStepState.Done
                : (stage == 2 || stage1Done ? ScanStepState.Active : ScanStepState.Pending);
            ScanStepState s3 = completed ? ScanStepState.Done
                : (stage == 3 ? ScanStepState.Active : ScanStepState.Pending);
            Step1Stat.Text = ScanText.Stage1Counts(tested, total, responding);
            Step2Stat.Text = ScanText.Verified(verified);
            Step3Stat.Text = completed ? ScanText.Saved(saved) : "—";
            ScanStepper.PaintNode(SetScanNode1Halo, SetScanNode1Ring, SetScanNode1Dot, SetScanNode1Check, s1);
            ScanStepper.PaintNode(SetScanNode2Halo, SetScanNode2Ring, SetScanNode2Dot, SetScanNode2Check, s2);
            ScanStepper.PaintNode(SetScanNode3Halo, SetScanNode3Ring, SetScanNode3Dot, SetScanNode3Check, s3);
            double fraction = ScanText.Fraction(tested, total, completed);
            SetScanLine1Scale.BeginAnimation(
                System.Windows.Media.ScaleTransform.ScaleXProperty,
                new System.Windows.Media.Animation.DoubleAnimation(
                    stage1Done ? 1.0 : fraction, TimeSpan.FromMilliseconds(300)));
            SetScanLine2Scale.BeginAnimation(
                System.Windows.Media.ScaleTransform.ScaleXProperty, null);
            SetScanLine2Scale.ScaleX = completed ? 1.0 : 0.0;
            bool slide = s2 == ScanStepState.Active && !completed;
            SetScanLine2Segment.Visibility = slide ? Visibility.Visible : Visibility.Collapsed;
            if (slide) StartSetScanSlide(); else StopSetScanSlide();
        }

        private System.Windows.Threading.DispatcherTimer _setScanSlideTimer;
        private readonly System.Diagnostics.Stopwatch _setScanSlideWatch =
            new System.Diagnostics.Stopwatch();

        private void StartSetScanSlide()
        {
            if (_setScanSlideTimer == null)
            {
                _setScanSlideTimer = new System.Windows.Threading.DispatcherTimer
                { Interval = TimeSpan.FromMilliseconds(33) };
                _setScanSlideTimer.Tick += (sender, args) =>
                    ScanStepper.MoveSlide(SetScanLine2, SetScanLine2Segment,
                        SetScanLine2Slide, _setScanSlideWatch);
            }
            if (!_setScanSlideTimer.IsEnabled)
            {
                _setScanSlideWatch.Restart();
                _setScanSlideTimer.Start();
            }
        }

        private void StopSetScanSlide()
        {
            if (_setScanSlideTimer != null) _setScanSlideTimer.Stop();
            _setScanSlideWatch.Reset();
        }

        // ---- Saved resolvers list ----

        // The saved frame stays open after this tab's scan
        // finishes (every mode) and whenever a saved pool exists,
        // so the resolvers can always be seen and checked. It
        // lists the best 24; Copy all copies the whole pool.
        private void RefreshSavedList()
        {
            if (SavedResolversPanel == null) return;
            SavedResolversPanel.Children.Clear();
            List<ScanRow> rows = RowsForCurrentList();
            string key = ResolverLists.PoolKey(_state.Settings);
            bool show = rows.Count > 0 ||
                (_state.Scans != null && _state.Scans.CompletedFor(key) != null);
            SavedBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                SavedEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                int shown = Math.Min(ResolverLists.SeedCount, rows.Count);
                for (int i = 0; i < shown; i++)
                    SavedResolversPanel.Children.Add(BuildResolverRow(rows[i]));
                UpdateSavedBoxChrome(rows.Count);
            }
        }

        // This list's saved resolvers: the finished scan's rows (with
        // RTT and transport), else the pool itself.
        private List<ScanRow> RowsForCurrentList()
        {
            var rows = new List<ScanRow>();
            if (_state == null) return rows;
            string key = ResolverLists.PoolKey(_state.Settings);
            CompletedScan done = _state.Scans == null ? null : _state.Scans.CompletedFor(key);
            if (done != null && done.Rows != null && done.Rows.Count > 0)
            {
                foreach (ScanResolver r in done.Rows)
                {
                    rows.Add(new ScanRow { Addr = r.Addr, RttMs = r.RttMs, Transport = r.Transport ?? string.Empty });
                    if (rows.Count >= ResolverLists.PoolCap) break;
                }
                return rows;
            }
            foreach (string addr in ResolverLists.Pool(_state.Settings))
                rows.Add(new ScanRow { Addr = addr, RttMs = -1, Transport = string.Empty });
            return rows;
        }

        private UIElement BuildResolverRow(ScanRow row)
        {
            // Android saved-resolvers row: 32px, LTR. The address,
            // transport tag and RTT stay together at the start
            // (tag immediately right of IP:port); only the copy
            // icon sits at the far end.
            var grid = new Grid { Height = 32, FlowDirection = FlowDirection.LeftToRight };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var ip = new TextBlock
            {
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                FontSize = TypeScale.Body,
                FlowDirection = FlowDirection.LeftToRight,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            string addr = row.Addr ?? string.Empty;
            int colon = addr.LastIndexOf(':');
            bool hasPort = colon > 0 && colon < addr.Length - 1 &&
                addr.IndexOf(':') == colon;
            var ipRun = new System.Windows.Documents.Run(
                hasPort ? addr.Substring(0, colon) : addr);
            ipRun.SetResourceReference(
                System.Windows.Documents.TextElement.ForegroundProperty, "TextBrush");
            ip.Inlines.Add(ipRun);
            if (hasPort)
            {
                var portRun = new System.Windows.Documents.Run(addr.Substring(colon));
                portRun.SetResourceReference(
                    System.Windows.Documents.TextElement.ForegroundProperty, "MutedBrush");
                ip.Inlines.Add(portRun);
            }
            Grid.SetColumn(ip, 0);
            grid.Children.Add(ip);

            string tag = TransportTag(row.Transport);
            if (!string.IsNullOrEmpty(tag))
            {
                var tagText = new TextBlock
                {
                    FontSize = TypeScale.Caption,
                    FontWeight = FontWeights.SemiBold,
                    FlowDirection = FlowDirection.LeftToRight,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                System.Windows.Documents.Run TagRun(string text, string brushKey)
                {
                    var run = new System.Windows.Documents.Run(text);
                    run.SetResourceReference(
                        System.Windows.Documents.TextElement.ForegroundProperty, brushKey);
                    return run;
                }
                if (tag == "UDP·TCP")
                {
                    tagText.Inlines.Add(TagRun("UDP", "PrimaryBrush"));
                    tagText.Inlines.Add(TagRun("·", "MutedBrush"));
                    tagText.Inlines.Add(TagRun("TCP", "IconAccentBrush"));
                }
                else
                {
                    tagText.Inlines.Add(TagRun(tag,
                        tag == "TCP" ? "IconAccentBrush" : "PrimaryBrush"));
                }
                Grid.SetColumn(tagText, 1);
                grid.Children.Add(tagText);
            }

            var ms = new TextBlock
            {
                Text = row.RttMs >= 0
                    ? row.RttMs.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms"
                    : "—",
                FontSize = TypeScale.Small,
                FlowDirection = FlowDirection.LeftToRight,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            ms.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            Grid.SetColumn(ms, 2);
            grid.Children.Add(ms);

            var copy = new Button
            {
                Content = "⧉",
                FontFamily = new FontFamily("Segoe UI Symbol"),
                Style = (Style)FindResource("CopyIconButton"),
                Width = 40,
                Height = 32,
                Tag = row.Addr
            };
            copy.SetResourceReference(Control.ForegroundProperty, "PrimaryBrush");
            A11y.Label(copy, Strings.F("a11y_copy_value", "v", row.Addr));
            copy.ToolTip = Strings.Get("copy");
            copy.Click += ResolverCopy_Click;
            Grid.SetColumn(copy, 4);
            grid.Children.Add(copy);
            return grid;
        }

        private static string TransportTag(string transport)
        {
            if (string.IsNullOrWhiteSpace(transport)) return string.Empty;
            string t = transport.Trim().ToLowerInvariant();
            if (t == "udp") return "UDP";
            if (t == "tcp") return "TCP";
            if (t == "udp+tcp" || t == "udp/tcp" || t == "both") return "UDP·TCP";
            return transport;
        }

        private void ResolverCopy_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            if (button == null || button.Tag == null) return;
            ClipboardSafe.TryCopy(button.Tag.ToString());
        }

        private void ScanCopyAllButton_Click(object sender, RoutedEventArgs e)
        {
            CopyAllResolvers();
        }

        private void CopyAllResolvers()
        {
            var lines = new List<string>();
            foreach (ScanRow row in RowsForCurrentList()) lines.Add(row.Addr);
            if (lines.Count == 0)
            {
                Toast.ShowError(Strings.Get("copy_nothing"));
                return;
            }
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, lines.ToArray()));
                Toast.Show(Strings.F(lines.Count == 1 ? "copied_1" : "copied_n", "n", Strings.FaNum(lines.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
            catch (Exception ex)
            {
                // Toast, not ScanStatusText: from the Paths subpage
                // that status line is hidden and the failure was
                // invisible.
                Toast.ShowError(Strings.F("copy_fail", "e", ex.Message));
            }
        }
    }
}
