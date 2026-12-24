using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using UnbarWindows.Dialogs;

namespace UnbarWindows.Pages
{
    // Servers page (preview Space renderServers): toolbar, Fastest /
    // Auto-switch switches side by side (1.0.5), subscription card,
    // server cards (select dot, country code, name, subscription badge,
    // latency pill or "Untested", zone, health, Test / Edit / Export /
    // Delete). Clicking a card selects it. Fastest tests every
    // server on every manual connect and picks the fastest
    // reachable one; turning it on also picks once, right away,
    // and turning it off mid-round cancels the pick. Auto-switch
    // moves the session at ~45 s of silence through the core's
    // failover policy; turning it off cancels a pending move.
    // Both live in AppState; this page only flips the toggles.
    public partial class ServersPage : UserControl, IPageRefreshable
    {
        private AppState _state;
        private bool _loaded;
        private bool _syncing;
        private bool _testing;
        // Last subscription result line (shown in the section header
        // until the next refresh); null = derive from state.
        private string _subMessage;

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
            _state.SubscriptionsChanged += OnStateChanged;
            _state.SelectedServerChanged += OnStateChanged;
            _state.SettingsChanged += OnStateChanged;
            Refresh();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_state != null)
            {
                _state.ServersChanged -= OnStateChanged;
                _state.SubscriptionsChanged -= OnStateChanged;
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
            SubNoteText.Text = Strings.Get("sub_https") + " " + Strings.Get("sub_fetch");
            SubAutoCheck.Content = Strings.Get("sub_auto");
            EmptyTitleText.Text = Strings.Get("servers_empty_t");
            EmptyBodyText.Text = Strings.Get("servers_empty_b");
            EmptyAddButton.Content = Strings.Get("add");
            A11y.Label(EmptyAddButton, Strings.Get("servers_empty_add"));

            // Snapshot: background tests/subscription refresh can
            // change the live list while this page renders.
            System.Collections.Generic.List<StoredServer> servers = _state.ServersSnapshot();
            RefreshSubscriptionSection();

            EmptyState.Visibility = servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TestAllButton.IsEnabled = servers.Count > 0 && !_testing;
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
                CornerRadius = (CornerRadius)FindResource("CardRadius"),
                Effect = (Effect)FindResource("CardShadow"),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12),
                BorderBrush = selected ? (Brush)FindResource("BrandBlue") : (Brush)FindResource("OutlineBrush"),
                BorderThickness = new Thickness(selected ? 2 : 1),
                Cursor = Cursors.Hand,
                Tag = server
            };
            card.MouseLeftButtonUp += ServerCard_Click;
            card.Focusable = true;
            AutomationProperties.SetName(card, server.Name);
            card.KeyDown += (sender, e) =>
            {
                if (e.Key == Key.Enter || e.Key == Key.Space)
                {
                    _state.SelectServerManually(server.Id);
                    e.Handled = true;
                }
            };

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

            // (1.0.8-beta3) Shared capsule styles (App.xaml): fixed
            // height, text centred both ways, no optical offset.
            var countryBadge = new Border
            {
                Style = (Style)FindResource("CapsuleSmall"),
                Background = (Brush)FindResource("SurfaceVariantBrush"),
                Margin = new Thickness(8, 0, 0, 0)
            };
            countryBadge.Child = new TextBlock
            {
                Style = (Style)FindResource("CapsuleSmallText"),
                Text = string.IsNullOrWhiteSpace(server.Country) ? "IR" : server.Country.ToUpperInvariant(),
                Foreground = (Brush)FindResource("TextBrush"), FlowDirection = FlowDirection.LeftToRight
            };
            Grid.SetColumn(countryBadge, 1);
            header.Children.Add(countryBadge);

            var nameText = new TextBlock
            {
                Text = server.Name,
                FontSize = TypeScale.BodyLarge, FontWeight = FontWeights.Bold,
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
                // in both themes (radius 6, padding 6/2, labelSmall) —
                // never orange or brown text on a peach tint.
                var subBadge = new Border
                {
                    Style = (Style)FindResource("CapsuleSmall"),
                    Background = (Brush)FindResource("BrandOrange"),
                    Margin = new Thickness(8, 0, 0, 0)
                };
                subBadge.Child = new TextBlock
                {
                    Style = (Style)FindResource("CapsuleSmallText"),
                    Text = Strings.Get("sub_badge"), FontWeight = FontWeights.Medium,
                    Foreground = (Brush)Application.Current.FindResource("OnBrandOrange")
                };
                Grid.SetColumn(subBadge, 3);
                header.Children.Add(subBadge);
            }

            // (Android 1.0.8 ServersScreen) A measured latency is a
            // light-blue pill: primary at 12 % behind primary text,
            // labelMedium Bold, radius 12 (= half its 24px height),
            // padding 10. Untested keeps the same box, unfilled and
            // muted, so the row does not jump when a test finishes.
            bool measured = server.LatencyMs >= 0;
            Brush primary = (Brush)FindResource("PrimaryBrush");
            Brush tint = Brushes.Transparent;
            var primaryColor = primary as SolidColorBrush;
            if (measured && primaryColor != null)
            {
                Color c = primaryColor.Color;
                tint = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * 0.12), c.R, c.G, c.B));
                tint.Freeze();
            }
            var latencyPill = new Border
            {
                Style = (Style)FindResource("Capsule"),
                Background = tint,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 0, 10, 0),
                MinWidth = 52,
                Margin = new Thickness(8, 0, 0, 0)
            };
            latencyPill.Child = new TextBlock
            {
                Style = (Style)FindResource("CapsuleText"),
                Text = !measured ? Strings.Get("untested") : Strings.FaNum(server.LatencyMs.ToString(System.Globalization.CultureInfo.InvariantCulture)) + " ms",
                FontWeight = FontWeights.Bold, FlowDirection = FlowDirection.LeftToRight,
                Foreground = measured ? primary : (Brush)FindResource("MutedBrush")
            };
            Grid.SetColumn(latencyPill, 4);
            header.Children.Add(latencyPill);

            body.Children.Add(header);

            // Zone.
            body.Children.Add(new TextBlock
            {
                Text = server.Zone,
                FontSize = TypeScale.Small,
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
                Text = healthText, FontSize = TypeScale.Small, Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
            });
            body.Children.Add(healthRow);

            // Actions: Test / Edit / Export / Delete.
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            actions.Children.Add(MakeActionButton(Strings.Get("test"), server.Id, TestButton_Click,
                Strings.F("a11y_server_test", "name", server.Name)));
            actions.Children.Add(MakeActionButton(Strings.Get("edit"), server.Id, EditButton_Click,
                Strings.F("a11y_server_edit", "name", server.Name)));
            actions.Children.Add(MakeActionButton(Strings.Get("export_btn"), server.Id, ExportButton_Click,
                Strings.F("a11y_server_export", "name", server.Name)));
            actions.Children.Add(MakeActionButton(Strings.Get("delete"), server.Id, DeleteButton_Click,
                Strings.F("a11y_server_delete", "name", server.Name)));
            body.Children.Add(actions);

            card.Child = body;
            return card;
        }

        // accessibleName names WHICH server/subscription the
        // action applies to (the visible label alone — Edit,
        // Delete, Refresh… — does not); it becomes both the
        // AutomationProperties.Name and the tooltip. Cards are
        // rebuilt on every Refresh, so it follows the language.
        private Button MakeActionButton(string content, int serverId, RoutedEventHandler handler,
            string accessibleName)
        {
            var button = new Button
            {
                Content = content,
                Style = (Style)FindResource("OutlineButton"),
                Tag = serverId,
                IsEnabled = !_testing
            };
            A11y.Label(button, accessibleName);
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
                _state.SelectServerManually(server.Id);
            }
        }

        // ---- Toolbar ----

        // Add stays in its place and opens one window with three
        // modes (Import config / Subscription / Manual server; no
        // QR in the add flow). Config and Manual parse inside the
        // dialog and then run the fingerprint confirm;
        // Subscription fetches and stores inside the dialog.
        private void AddButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new AddDialog { Owner = Window.GetWindow(this) };
            bool? result = dialog.ShowDialog();
            if (result == true &&
                (dialog.ResultChoice == AddDialog.Choice.Config ||
                 dialog.ResultChoice == AddDialog.Choice.Manual) &&
                dialog.ParsedConfig != null)
            {
                // Duplicate guard on normalized zone + canonical
                // key for both import and manual adds.
                if (ServerValidation.IsDuplicate(_state.Servers,
                        dialog.ParsedConfig.Zone, dialog.ParsedConfig.Pubkey))
                {
                    Toast.Show(Strings.Get("edit_duplicate"));
                }
                else
                {
                    var confirm = new ImportConfirmDialog(dialog.ParsedConfig) { Owner = Window.GetWindow(this) };
                    confirm.ShowDialog();
                }
            }
            else if (result == true && dialog.ResultChoice == AddDialog.Choice.SubscriptionPending
                && dialog.PendingSubscription != null)
            {
                AppState.SubscriptionPreview pending = dialog.PendingSubscription;
                var confirm = new ImportConfirmDialog(pending.Url, pending.Servers, pending.Skipped)
                {
                    Owner = Window.GetWindow(this)
                };
                if (confirm.ShowDialog() == true)
                {
                    int added = _state.ConfirmAddSubscription(pending);
                    Toast.Show(Strings.F(added == 1 ? "sub_added_1" : "sub_added_n", "n",
                        Strings.FaNum(added.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                }
            }
            Refresh();
        }

        private async void TestAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_testing) return;
            if (_state.ServersSnapshot().Count == 0)
            {
                Toast.ShowKey("toast_no_server");
                return;
            }
            _testing = true;
            TestAllButton.IsEnabled = false;
            StatusText.Text = Strings.Get("test_all_running");
            Refresh();
            bool failed = false;
            try
            {
                await _state.TestAllLatenciesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failed = true;
                _state.OnLog("ERROR: test all failed: " + ex.Message);
            }
            finally
            {
                Dispatcher.Invoke(() =>
                {
                    _testing = false;
                    TestAllButton.IsEnabled = true;
                    StatusText.Text = Strings.Get(failed ? "test_all_fail" : "test_all_done");
                    if (!failed) Toast.ShowKey("test_all_done");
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
                if (_state.ServersSnapshot().Count == 0)
                    StatusText.Text = Strings.Get("fastest_no_server");
                else
                    _ = RunFastestAsync();
            }
            else
            {
                // Off cancels a running round: no pick, and the
                // user's selection stays exactly as it was.
                _state.CancelFastestSelection();
                StatusText.Text = Strings.Get("fastest_cancelled");
            }
        }

        private void AutoSwitchCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncing) return;
            _state.Settings.AutoSwitch = AutoSwitchCheck.IsChecked == true;
            _state.SaveSettings();
            // On arms it for the live session; off cancels any
            // pending move without touching the selection.
            if (_state.Settings.AutoSwitch) _state.ArmAutoSwitch();
            else _state.CancelAutoSwitch();
        }

        // Fastest switch-on round: AppState measures every server
        // fresh and selects the fastest reachable one. Turning the
        // toggle off mid-round cancels it (best stays null and the
        // selection is unchanged).
        private async Task RunFastestAsync()
        {
            if (_testing || _state.ServersSnapshot().Count == 0) return;
            _testing = true;
            Dispatcher.Invoke(Refresh);
            StoredServer best = null;
            try
            {
                Dispatcher.Invoke(() =>
                {
                    TestAllButton.IsEnabled = false;
                    StatusText.Text = Strings.Get("fastest_measuring");
                });
                best = await _state.MeasureAndPickFastestAsync()
                    .ConfigureAwait(false);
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
                        StatusText.Text = Strings.F("fastest_picked", "name", best.Name, "ms", Strings.FaNum(best.LatencyMs.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    }
                    else if (!_state.Settings.Fastest)
                    {
                        StatusText.Text = Strings.Get("fastest_cancelled");
                    }
                    else
                    {
                        StatusText.Text = Strings.Get("fastest_none");
                    }
                    Refresh();
                });
            }
        }

        // ---- Subscriptions ----
        //
        // Android parity: the section exists only with at least one
        // subscription; the header shows the aggregate status and the
        // auto-update switch, and each subscription gets its own row
        // card (URL, last updated, server count, Refresh/Edit/Delete).

        private void RefreshSubscriptionSection()
        {
            System.Collections.Generic.List<StoredSubscription> subs = _state.SubscriptionsSnapshot();
            SubSection.Visibility = subs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (subs.Count == 0)
            {
                SubscriptionsList.Children.Clear();
                return;
            }

            bool updating = _state.AnySubscriptionUpdating;
            int totalServers = 0;
            long latestTicks = 0;
            foreach (var sub in subs)
            {
                totalServers += sub.ServerCount;
                if (sub.LastUpdatedTicks > latestTicks) latestTicks = sub.LastUpdatedTicks;
            }

            if (updating)
            {
                SubStatusPill.Visibility = Visibility.Collapsed;
                SubStatusText.Visibility = Visibility.Visible;
                SubStatusText.Text = Strings.Get("sub_updating");
            }
            else if (_subMessage != null)
            {
                SubStatusPill.Visibility = Visibility.Collapsed;
                SubStatusText.Visibility = Visibility.Visible;
                SubStatusText.Text = _subMessage;
            }
            else if (latestTicks > 0)
            {
                SubStatusText.Visibility = Visibility.Collapsed;
                SubStatusPill.Visibility = Visibility.Visible;
                SubStatusPillText.Text = Strings.F(totalServers == 1 ? "sub_count_1" : "sub_count_n",
                    "n", Strings.FaNum(totalServers.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                SubStatusPillText.FlowDirection = Strings.Direction;
            }
            else
            {
                SubStatusPill.Visibility = Visibility.Collapsed;
                SubStatusText.Visibility = Visibility.Visible;
                SubStatusText.Text = Strings.Get("sub_never");
            }

            SubscriptionsList.Children.Clear();
            foreach (var sub in subs)
            {
                SubscriptionsList.Children.Add(BuildSubscriptionCard(sub));
            }
        }

        private Border BuildSubscriptionCard(StoredSubscription sub)
        {
            bool updating = _state.IsSubscriptionUpdating(sub.Id);
            var card = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"),
                CornerRadius = (CornerRadius)FindResource("CardRadius"),
                Effect = (Effect)FindResource("CardShadow"),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var body = new StackPanel();

            // URL (LTR, monospace, ellipsised — it can be long).
            body.Children.Add(new TextBlock
            {
                Text = sub.Url,
                FontSize = TypeScale.Small,
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                Foreground = (Brush)FindResource("TextBrush"),
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            string updated = sub.LastUpdatedTicks > 0
                ? Strings.F("sub_updated_at", "d", Strings.FaNum(new DateTime(sub.LastUpdatedTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)))
                : Strings.Get("sub_never");
            // (Android 1.0.8) The row shows only "Last updated"; the
            // server count is in the header pill.
            body.Children.Add(new TextBlock
            {
                Text = updated,
                FontSize = TypeScale.Small,
                Foreground = (Brush)FindResource("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            Button refresh = MakeActionButton(
                updating ? Strings.Get("sub_updating") : Strings.Get("sub_refresh"), sub.Id, SubRefreshButton_Click,
                Strings.Get("a11y_sub_refresh"));
            refresh.IsEnabled = !updating;
            actions.Children.Add(refresh);
            Button subEdit = MakeActionButton(Strings.Get("edit"), sub.Id, SubEditButton_Click,
                Strings.Get("a11y_sub_edit"));
            subEdit.IsEnabled = !updating;
            actions.Children.Add(subEdit);
            Button subDelete = MakeActionButton(Strings.Get("delete"), sub.Id, SubDeleteButton_Click,
                Strings.Get("a11y_sub_delete"));
            subDelete.IsEnabled = !updating;
            actions.Children.Add(subDelete);
            body.Children.Add(actions);

            card.Child = body;
            return card;
        }

        private StoredSubscription FindSubscription(int id)
        {
            foreach (var s in _state.SubscriptionsSnapshot()) if (s.Id == id) return s;
            return null;
        }

        private void SubAutoCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncing) return;
            _state.Settings.SubAuto = SubAutoCheck.IsChecked == true;
            _state.SaveSettings();
        }

        private async void SubRefreshButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button button) || !(button.Tag is int id)) return;
            _subMessage = null;
            try
            {
                AppState.SubscriptionRefreshResult result =
                    await _state.RefreshSubscriptionAsync(id).ConfigureAwait(true);
                if (result.Success)
                {
                    // Refresh success is a toast; the header pill
                    // goes back to the server count. A failure
                    // stays in the persistent header status below.
                    _subMessage = null;
                    Toast.Show(result.Skipped > 0
                        ? Strings.F("sub_refreshed_skipped_msg",
                            "a", Strings.FaNum(result.ServerCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            "s", Strings.FaNum(result.Skipped.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                        : Strings.F("sub_refreshed_msg",
                            "a", Strings.FaNum(result.ServerCount.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                }
                else
                {
                    _subMessage = Strings.F("sub_failed", "e", result.Error ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                _subMessage = Strings.F("sub_failed", "e", ex.Message);
            }
            Refresh();
        }

        private void SubEditButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button button) || !(button.Tag is int id)) return;
            StoredSubscription sub = FindSubscription(id);
            if (sub == null || _state.IsSubscriptionUpdating(id)) return;
            var dialog = new AddDialog(sub) { Owner = Window.GetWindow(this) };
            dialog.ShowDialog();
            Refresh();
        }

        private async void SubDeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button button) || !(button.Tag is int id)) return;
            StoredSubscription sub = FindSubscription(id);
            if (sub == null || _state.IsSubscriptionUpdating(id)) return;
            // Destructive: No is the Enter default; YesNoCancel
            // (not YesNo) so Esc also cancels.
            var confirm = MessageBox.Show(
                Strings.F("sub_delete_b", "n",
                    Strings.FaNum(sub.ServerCount.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                Strings.Get("sub_delete_t"),
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;

            try
            {
                var connection = _state.Connection;
                if (connection != null && connection.IsBusy)
                {
                    Toast.ShowKey("server_busy");
                    return;
                }
                if (connection != null && connection.IsConnected
                    && connection.CurrentServer != null
                    && connection.CurrentServer.SubscriptionId == id)
                {
                    await _state.DisconnectAsync().ConfigureAwait(true);
                }
                _subMessage = null;
                _state.DeleteSubscription(id);
            }
            catch (Exception ex)
            {
                _state.OnLog("ERROR: subscription delete failed: " + ex.Message);
                Toast.Show(Strings.F("save_fail", "e", ex.Message));
            }
            Refresh();
        }

        // ---- Per-server actions ----

        private async void TestButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is int id)
            {
                if (_testing) return;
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
                if (server == null || _testing) return;
                if (_state.Connection != null && _state.Connection.IsConnected &&
                    _state.Connection.CurrentServer != null &&
                    _state.Connection.CurrentServer.Id == id)
                    Toast.ShowKey("edit_connected_note");
                else if (server.IsSubscription)
                    Toast.ShowKey("sub_server_note");
                var dialog = new ImportDialog(server) { Owner = Window.GetWindow(this) };
                dialog.ShowDialog();
                Refresh();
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
                if (server == null || _testing) return;
                if (_state.Connection != null && _state.Connection.IsBusy)
                {
                    Toast.ShowKey("server_busy");
                    return;
                }
                var dialog = new DeleteConfirmDialog(server) { Owner = Window.GetWindow(this) };
                dialog.ShowDialog();
                Refresh();
            }
        }
    }
}
