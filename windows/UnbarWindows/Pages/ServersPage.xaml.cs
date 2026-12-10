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
                if (!SubUrlBox.IsFocused) SubUrlBox.Text = _state.Settings.SubUrl ?? string.Empty;
            }
            finally
            {
                _syncing = false;
            }

            int subCount = 0;
            foreach (var s in _state.Servers) if (s.IsSubscription) subCount++;
            string lastUpdated = _state.Settings.SubUpdatedTicks > 0
                ? "Last updated: " + new DateTime(_state.Settings.SubUpdatedTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "Never updated";
            SubInfoText.Text = lastUpdated + " · " + subCount + " subscription server" + (subCount == 1 ? string.Empty : "s");

            EmptyState.Visibility = _state.Servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RebuildServerList();
        }

        // ---- Server cards (built in code; one card per server) ----

        private void RebuildServerList()
        {
            ServersList.Children.Clear();
            foreach (var server in _state.Servers)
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
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            countryBadge.Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(server.Country) ? "IR" : server.Country.ToUpperInvariant(),
                FontSize = 12, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("MutedBrush")
            };
            Grid.SetColumn(countryBadge, 1);
            header.Children.Add(countryBadge);

            var nameText = new TextBlock
            {
                Text = server.Name,
                FontSize = 14, FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("TextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(nameText, 2);
            header.Children.Add(nameText);

            if (server.IsSubscription)
            {
                var subBadge = new Border
                {
                    Background = (Brush)FindResource("BrandBlue"),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 3, 6, 3),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                subBadge.Child = new TextBlock
                {
                    Text = "Subscription", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White
                };
                Grid.SetColumn(subBadge, 3);
                header.Children.Add(subBadge);
            }

            var latencyPill = new Border
            {
                Background = (Brush)FindResource("SurfaceVariantBrush"),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            latencyPill.Child = new TextBlock
            {
                Text = server.LatencyMs < 0 ? "Untested" : server.LatencyMs + " ms",
                FontSize = 12, FontWeight = FontWeights.Bold,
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
                Margin = new Thickness(22, 6, 0, 0)
            });

            // Health: dot + text. Blue = healthy, orange = unhealthy,
            // grey = untested. (No red/green anywhere in the app.)
            string health = string.IsNullOrWhiteSpace(server.Health) ? "unknown" : server.Health;
            string healthColor = health == "ok" ? "#1A5BAA" : health == "bad" ? "#F7853A" : "#8A94A6";
            string healthText = health == "ok" ? "Healthy" : health == "bad" ? "Unhealthy" : "Untested";
            var healthRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 6, 0, 0) };
            healthRow.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(healthColor))
            });
            healthRow.Children.Add(new TextBlock
            {
                Text = healthText, FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
            });
            body.Children.Add(healthRow);

            // Actions: Test / Edit / Export / Delete.
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            actions.Children.Add(MakeActionButton("Test", server.Id, TestButton_Click));
            actions.Children.Add(MakeActionButton("Edit", server.Id, EditButton_Click));
            actions.Children.Add(MakeActionButton("Export", server.Id, ExportButton_Click));
            actions.Children.Add(MakeActionButton("Delete", server.Id, DeleteButton_Click));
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
            foreach (var s in _state.Servers) if (s.Id == id) return s;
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
            if (_testing || _state.Servers.Count == 0) return;
            _testing = true;
            TestAllButton.IsEnabled = false;
            StatusText.Text = "Testing all servers…";
            await _state.TestAllLatenciesAsync().ConfigureAwait(false);
            Dispatcher.Invoke(() =>
            {
                _testing = false;
                TestAllButton.IsEnabled = true;
                StatusText.Text = "Latency test finished.";
                Refresh();
            });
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
            if (_testing || _state.Servers.Count == 0) return;
            _testing = true;
            Dispatcher.Invoke(() =>
            {
                TestAllButton.IsEnabled = false;
                StatusText.Text = "Measuring all servers…";
            });
            await _state.TestAllLatenciesAsync().ConfigureAwait(false);
            StoredServer best = _state.PickFastest();
            Dispatcher.Invoke(() =>
            {
                _testing = false;
                TestAllButton.IsEnabled = true;
                if (best != null)
                {
                    _state.SelectServer(best.Id);
                    StatusText.Text = "Fastest: " + best.Name + " · " + best.LatencyMs + " ms";
                }
                else
                {
                    StatusText.Text = "No server could be measured.";
                }
                Refresh();
            });
        }

        // ---- Subscription ----

        private void SubUrlBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            string url = SubUrlBox.Text.Trim();
            if (url.Length == 0)
            {
                _state.Settings.SubUrl = string.Empty;
                _state.SaveSettings();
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
                ShowSubStatus("Enter a valid https:// subscription URL.");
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
                ShowSubStatus("Enter a valid https:// subscription URL.");
                return;
            }
            _state.Settings.SubUrl = url;
            _state.SaveSettings();
            SubUpdateButton.IsEnabled = false;
            ShowSubStatus("Updating subscription…");
            try
            {
                SubscriptionClient.FetchResult result =
                    await SubscriptionClient.FetchAsync(url, _state.Servers).ConfigureAwait(false);
                int added = 0, updated = 0;
                foreach (var fetched in result.Servers)
                {
                    StoredServer existing = null;
                    foreach (var s in _state.Servers)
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
                string message = "Subscription updated: " + added + " added, " + updated + " updated.";
                if (result.Errors.Count > 0)
                {
                    message += " " + result.Errors.Count + " entr" + (result.Errors.Count == 1 ? "y" : "ies") + " could not be parsed.";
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
                    ShowSubStatus("Subscription update failed: " + ex.Message);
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
                await _state.TestLatencyAsync(server).ConfigureAwait(false);
                Dispatcher.Invoke(() =>
                {
                    button.IsEnabled = true;
                    StatusText.Text = server.Name + ": " +
                        (server.LatencyMs < 0 ? "unreachable." : server.LatencyMs + " ms.");
                    Refresh();
                });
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
