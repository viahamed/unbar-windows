using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UnbarWindows.Dialogs;

namespace UnbarWindows.Pages
{
    // Servers page (preview Space renderServers): toolbar, Fastest /
    // Auto-switch switches side by side (1.0.5), subscription card,
    // server cards (select dot, country code, name, subscription badge,
    // latency pill or "Untested", zone, health, Test / Edit / Export /
    // Delete). Clicking a card selects it. Selecting Fastest measures
    // untested servers first, then really picks the fastest measured
    // one (AppState.TestAllLatenciesAsync + PickFastest) — never random.
    // Auto-switch is a stored setting only: the core fails over at
    // ~45 s; the UI does not switch servers itself.
    public partial class ServersPage : UserControl, IPageRefreshable
    {
        private AppState _state;
        private bool _loaded;
        private bool _syncing;
        private bool _testing;

        public ServersPage()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            _state = AppState.Current;
            _state.ServersChanged += OnStateChanged;
            _state.SelectedServerChanged += OnStateChanged;
            _state.SettingsChanged += OnStateChanged;
            Refresh();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_state != null)
            {
                _state.ServersChanged -= OnStateChanged;
                _state.SelectedServerChanged -= OnStateChanged;
                _state.SettingsChanged -= OnStateChanged;
            }
            _loaded = false;
        }

        private void OnStateChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() => Refresh());
        }

        public void Refresh()
        {
            if (_state == null) return;
            _syncing = true;
            try
            {
                FastestCheck.IsChecked = _state.Settings.Fastest;
                AutoSwitchCheck.IsChecked = _state.Settings.AutoSwitch;
                SubAutoCheck.IsChecked = _state.Settings.SubAuto;
                if (!SubUrlBox.IsKeyboardFocusWithin) SubUrlBox.Text = _state.Settings.SubUrl ?? string.Empty;
            }
            finally
            {
                _syncing = false;
            }

            // Static labels (re-applied on every language change).
            TitleText.Text = Strings.Get("nav_servers");
            AddButton.Content = Strings.Get("add");
            TestAllButton.Content = Strings.Get("latency_test_all");
            FastestCheck.Content = Strings.Get("fastest");
            FastestBody.Text = Strings.Get("fastest_sub");
            AutoSwitchCheck.Content = Strings.Get("autoswitch");
            AutoSwitchBody.Text = Strings.Get("autoswitch_sub");
            SubTitleText.Text = Strings.Get("sub_title");
            SubUpdateButton.Content = Strings.Get("sub_update");
            SubNoteText.Text = Strings.Get("sub_https") + " " + Strings.Get("sub_fetch");
            SubAutoCheck.Content = Strings.Get("sub_auto");
            EmptyTitleText.Text = Strings.Get("servers_empty_t");
            EmptyBodyText.Text = Strings.Get("servers_empty_b");

            // Snapshot: background tests/subscription refresh can
            // change the live list while this page renders.
            System.Collections.Generic.List<StoredServer> servers = _state.ServersSnapshot();
            int subCount = 0;
            foreach (var s in servers) if (s.IsSubscription) subCount++;
            string lastUpdated = _state.Settings.SubUpdatedTicks > 0
                ? Strings.F("sub_updated_at", "d", Strings.FaNum(new DateTime(_state.Settings.SubUpdatedTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)))
                : Strings.Get("sub_never");
            SubInfoText.Text = lastUpdated + " · " + Strings.F(subCount == 1 ? "sub_count_1" : "sub_count_n", "n", Strings.FaNum(subCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));

            EmptyState.Visibility = servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RebuildServerList(servers);
        }

        // ---- Server cards (built in code; one card per server) ----

        private void RebuildServerList(System.Collections.Generic.List<StoredServer> servers)
        {
            ServersList.Children.Clear();
            foreach (var server in servers)
            {
                ServersList.Children.Add(BuildServerCard(server));
            }
        }

        private Border BuildServerCard(StoredServer server)
        {
            bool selected = _state.SelectedServerId == server.Id;

            var card = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12),
                BorderBrush = selected ? (Brush)FindResource("BrandBlue") : (Brush)FindResource("OutlineBrush"),
                BorderThickness = new Thickness(selected ? 2 : 1),
                Cursor = Cursors.Hand,
                Tag = server
            };
            card.MouseLeftButtonUp += ServerCard_Click;

            var body = new StackPanel();

            // Header row: select dot, country code, name, subscription badge, latency.
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center,
                Fill = selected ? (Brush)FindResource("BrandBlue") : Brushes.Transparent,
                Stroke = selected ? (Brush)FindResource("BrandBlue") : (Brush)FindResource("OutlineBrush"),
                StrokeThickness = 2
            };
            Grid.SetColumn(dot, 0);
            header.Children.Add(dot);

            var countryBadge = new Border
            {
                Background = (Brush)FindResource("SurfaceVariantBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            countryBadge.Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(server.Country) ? "IR" : server.Country.ToUpperInvariant(),
                FontSize = 11, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("TextBrush"), FlowDirection = FlowDirection.LeftToRight, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(countryBadge, 1);
            header.Children.Add(countryBadge);

            var nameText = new TextBlock
            {
                Text = server.Name,
                FontSize = 14, FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("TextBrush"),
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(nameText, 2);
            header.Children.Add(nameText);

            if (server.IsSubscription)
            {
                // Android ServersScreen badge: like the Android orange
                // buttons, solid logo orange (#F7853A) with white text
                // in both themes (radius 6, padding 6/2) — never
                // orange or brown text on a peach tint.
                var subBadge = new Border
                {
                    Background = (Brush)FindResource("BrandOrange"),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                subBadge.Child = new TextBlock
                {
                    Text = Strings.Get("sub_badge"), FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(subBadge, 3);
                header.Children.Add(subBadge);
            }

            var latencyPill = new Border
            {
                Background = (Brush)FindResource("SurfaceVariantBrush"),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 4, 10, 4),
                MinWidth = 52,
                MinHeight = 24,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            latencyPill.Child = new TextBlock
            {
                Text = server.LatencyMs < 0 ? Strings.Get("untested") : Strings.FaNum(server.LatencyMs.ToString(System.Globalization.CultureInfo.InvariantCulture)) + " ms",
                FontSize = 13.5, FontWeight = FontWeights.ExtraBold, FlowDirection = FlowDirection.LeftToRight,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = server.LatencyMs < 0 ? (Brush)FindResource("MutedBrush") : (Brush)FindResource("TextBrush")
            };
            Grid.SetColumn(latencyPill, 4);
            header.Children.Add(latencyPill);

            body.Children.Add(header);

            // Zone.
            body.Children.Add(new TextBlock
            {
                Text = server.Zone,
                FontSize = 12,
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                Foreground = (Brush)FindResource("MutedBrush"),
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                Margin = new Thickness(22, 6, 0, 0)
            });

            // Health: dot + text. Blue = healthy, orange = unhealthy,
            // grey = untested. (No red/green anywhere in the app.)
            string health = string.IsNullOrWhiteSpace(server.Health) ? "unknown" : server.Health;
            Brush healthBrush = health == "ok" ? (Brush)FindResource("BrandBlue")
                : health == "bad" ? (Brush)FindResource("BrandOrange")
                : (Brush)FindResource("GreyBrush");
            string healthText = health == "ok" ? Strings.Get("healthy") : health == "bad" ? Strings.Get("unhealthy") : Strings.Get("untested");
            var healthRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 6, 0, 0) };
            healthRow.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center,
                Fill = healthBrush
            });
            healthRow.Children.Add(new TextBlock
            {
                Text = healthText, FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
            });
            body.Children.Add(healthRow);

            // Actions: Test / Edit / Export / Delete.
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            actions.Children.Add(MakeActionButton(Strings.Get("test"), server.Id, TestButton_Click));
            actions.Children.Add(MakeActionButton(Strings.Get("edit"), server.Id, EditButton_Click));
            actions.Children.Add(MakeActionButton(Strings.Get("export_btn"), server.Id, ExportButton_Click));
            actions.Children.Add(MakeActionButton(Strings.Get("delete"), server.Id, DeleteButton_Click));
            body.Children.Add(actions);

            card.Child = body;
            return card;
        }

        private Button MakeActionButton(string content, int serverId, RoutedEventHandler handler)
        {
            var button = new Button
            {
                Content = content,
                Style = (Style)FindResource("OutlineButton"),
                Tag = serverId
            };
            button.Click += handler;
            return button;
        }

        private StoredServer FindServer(int id)
        {
            foreach (var s in _state.ServersSnapshot()) if (s.Id == id) return s;
            return null;
        }

        // Clicking a card selects it; clicks on its action buttons do not
        // (the button handles its own click — the walk below is the guard
        // for the MouseLeftButtonUp event bubbling up from a button).
        private void ServerCard_Click(object sender, MouseButtonEventArgs e)
        {
            DependencyObject source = e.OriginalSource as DependencyObject;
            while (source != null)
            {
                if (source is Button) return;
                source = VisualTreeHelper.GetParent(source);
            }
            if (sender is Border card && card.Tag is StoredServer server)
            {
                _state.SelectServer(server.Id);
            }
        }

        // ---- Toolbar ----

        private void AddButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ImportDialog { Owner = Window.GetWindow(this) };
            bool? result = dialog.ShowDialog();
            if (result == true && dialog.ParsedConfig != null)
            {
                var confirm = new ImportConfirmDialog(dialog.ParsedConfig) { Owner = Window.GetWindow(this) };
                confirm.ShowDialog();
            }
        }

        private async void TestAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_testing || _state.ServersSnapshot().Count == 0) return;
            _testing = true;
            TestAllButton.IsEnabled = false;
            StatusText.Text = Strings.Get("test_all_running");
            try
            {
                await _state.TestAllLatenciesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Observed here: a failed test run must never surface
                // as a background-error dialog.
                _state.OnLog("ERROR: test all failed: " + ex.Message);
            }
            finally
            {
                Dispatcher.Invoke(() =>
                {
                    _testing = false;
                    TestAllButton.IsEnabled = true;
                    StatusText.Text = Strings.Get("test_all_done");
                    Refresh();
                });
            }
        }

        // ---- Fastest / Auto-switch ----

        private void FastestCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncing) return;
            _state.Settings.Fastest = FastestCheck.IsChecked == true;
            _state.SaveSettings();
            if (_state.Settings.Fastest)
            {
                _ = RunFastestAsync();
            }
        }

        private void AutoSwitchCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncing) return;
            _state.Settings.AutoSwitch = AutoSwitchCheck.IsChecked == true;
            _state.SaveSettings();
        }

        // Fastest: measure every server, then pick the fastest measured
        // one. Untested servers are measured first — the pick is never
        // made on stale or random values.
        private async Task RunFastestAsync()
        {
            if (_testing || _state.ServersSnapshot().Count == 0) return;
            _testing = true;
            StoredServer best = null;
            try
            {
                Dispatcher.Invoke(() =>
                {
                    TestAllButton.IsEnabled = false;
                    StatusText.Text = Strings.Get("fastest_measuring");
                });
                await _state.TestAllLatenciesAsync().ConfigureAwait(false);
                best = _state.PickFastest();
            }
            catch (Exception ex)
            {
                // Fire-and-forget caller: observe everything here so
                // a failed measurement keeps the current selection
                // instead of becoming an unobserved task exception.
                _state.OnLog("ERROR: fastest measurement failed: " + ex.Message);
            }
            finally
            {
                Dispatcher.Invoke(() =>
                {
                    _testing = false;
                    TestAllButton.IsEnabled = true;
                    if (best != null)
                    {
                        _state.SelectServer(best.Id);
                        StatusText.Text = Strings.F("fastest_picked", "name", best.Name, "ms", Strings.FaNum(best.LatencyMs.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    }
                    else
                    {
                        StatusText.Text = Strings.Get("fastest_none");
                    }
                    Refresh();
                });
            }
        }

        // ---- Subscription ----

        private void SubUrlBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            string url = SubUrlBox.Text.Trim();
            if (url.Length == 0)
            {
                // Never erase a stored subscription URL just because
                // the box was clicked into and out of; restore it.
                SubUrlBox.Text = _state.Settings.SubUrl ?? string.Empty;
                return;
            }
            if (SubscriptionClient.IsValidSubscriptionUrl(url))
            {
                _state.Settings.SubUrl = url;
                _state.SaveSettings();
            }
            else
            {
                SubUrlBox.Text = _state.Settings.SubUrl ?? string.Empty;
                ShowSubStatus(Strings.Get("sub_err"));
            }
        }

        private void SubAutoCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncing) return;
            _state.Settings.SubAuto = SubAutoCheck.IsChecked == true;
            _state.SaveSettings();
        }

        private async void SubUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            string url = SubUrlBox.Text.Trim();
            if (!SubscriptionClient.IsValidSubscriptionUrl(url))
            {
                ShowSubStatus(Strings.Get("sub_err"));
                return;
            }
            _state.Settings.SubUrl = url;
            _state.SaveSettings();
            SubUpdateButton.IsEnabled = false;
            ShowSubStatus(Strings.Get("sub_updating"));
            try
            {
                SubscriptionClient.FetchResult result =
                    await SubscriptionClient.FetchAsync(url, _state.ServersSnapshot()).ConfigureAwait(false);
                int added = 0, updated = 0;
                foreach (var fetched in result.Servers)
                {
                    StoredServer existing = null;
                    foreach (var s in _state.ServersSnapshot())
                    {
                        if (string.Equals(s.Zone, fetched.Zone, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(s.Pubkey, fetched.Pubkey, StringComparison.Ordinal))
                        {
                            existing = s;
                            break;
                        }
                    }
                    if (existing != null)
                    {
                        // Keep the stored id and the measured latency/health.
                        existing.Name = fetched.Name;
                        existing.Zone = fetched.Zone;
                        existing.Pubkey = fetched.Pubkey;
                        existing.ResolverMode = fetched.ResolverMode;
                        existing.ResolversCsv = fetched.ResolversCsv;
                        existing.Country = fetched.Country;
                        existing.IsSubscription = true;
                        existing.SubscriptionUrl = url;
                        _state.UpdateServer(existing);
                        updated++;
                    }
                    else
                    {
                        _state.AddServer(fetched);
                        added++;
                    }
                }
                _state.Settings.SubUpdatedTicks = DateTime.UtcNow.Ticks;
                _state.SaveSettings();
                string message = Strings.F("sub_updated_msg", "a", Strings.FaNum(added.ToString(System.Globalization.CultureInfo.InvariantCulture)), "u", Strings.FaNum(updated.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (result.Errors.Count > 0)
                {
                    message += " " + Strings.F("sub_unparsed", "n", Strings.FaNum(result.Errors.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                string logged = message;
                Dispatcher.Invoke(() =>
                {
                    SubUpdateButton.IsEnabled = true;
                    ShowSubStatus(message);
                    Refresh();
                });
                _state.OnLog(logged);
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    SubUpdateButton.IsEnabled = true;
                    ShowSubStatus(Strings.F("sub_failed", "e", ex.Message));
                });
                _state.OnLog("ERROR: subscription update failed: " + ex.Message);
            }
        }

        private void ShowSubStatus(string message)
        {
            SubStatusText.Text = message;
            SubStatusText.Visibility = Visibility.Visible;
        }

        // ---- Per-server actions ----

        private async void TestButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is int id)
            {
                StoredServer server = FindServer(id);
                if (server == null) return;
                button.IsEnabled = false;
                try
                {
                    await _state.TestLatencyAsync(server).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _state.OnLog("ERROR: server test failed: " + ex.Message);
                }
                finally
                {
                    Dispatcher.Invoke(() =>
                    {
                        button.IsEnabled = true;
                        StatusText.Text = server.LatencyMs < 0
                            ? Strings.F("test_unreachable", "name", server.Name)
                            : Strings.F("test_result", "name", server.Name, "ms", Strings.FaNum(server.LatencyMs.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                        Refresh();
                    });
                }
            }
        }

        private void EditButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is int id)
            {
                StoredServer server = FindServer(id);
                if (server == null) return;
                var dialog = new ImportDialog(server) { Owner = Window.GetWindow(this) };
                dialog.ShowDialog();
            }
        }

        private void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is int id)
            {
                StoredServer server = FindServer(id);
                if (server == null) return;
                var dialog = new ExportDialog(server) { Owner = Window.GetWindow(this) };
                dialog.ShowDialog();
            }
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is int id)
            {
                StoredServer server = FindServer(id);
                if (server == null) return;
                var dialog = new DeleteConfirmDialog(server) { Owner = Window.GetWindow(this) };
                dialog.ShowDialog();
            }
        }
    }
}
