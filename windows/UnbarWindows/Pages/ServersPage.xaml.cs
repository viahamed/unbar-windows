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
    // Servers page (Android ServersScreen): Fastest chip |
    // Auto switch chip | orange + (Test all Windows-retained),
    // subscription accordion, server cards (selection dot,
    // name, subscription badge, latency pill or Unreachable,
    // divider, test/export/edit/delete icon buttons). Clicking a
    // card selects it. Fastest tests every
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
        private bool _fastestBusy;
        // Last subscription result line (shown in the section header
        // until the next refresh); null = derive from state.
        private string _subMessage;
        // Guide-style accordion state; survives list rebuilds.
        private bool _subscriptionsExpanded;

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
                SubAutoCheck.IsChecked = _state.Settings.SubAuto;
            }
            finally
            {
                _syncing = false;
            }
            ChipPaint.Primary(FastestChip, _state.Settings.Fastest, false);
            ChipPaint.Primary(AutoSwitchChip, _state.Settings.AutoSwitch, false);

            // Static labels (re-applied on every language change).
            FastestChip.Content = (_fastestBusy ? "…  " : _state.Settings.Fastest ? "✓  " : "✦  ") + Strings.Get("fastest");
            AutoSwitchChip.Content = (_state.Settings.AutoSwitch ? "✓  " : "⇄  ") + Strings.Get("autoswitch");
            A11y.Label(AddButton, Strings.Get("add_server_t"));
            AddButton.ToolTip = Strings.Get("add_server_t");
            TestAllButton.Content = Strings.Get("latency_test_all");
            SubTitleText.Text = Strings.Get("sub_title");
            A11y.Label(SubHeaderButton, Strings.Get("sub_title"));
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
            // Preserve keyboard focus across rebuilds: remember
            // the focused card's server and refocus its new card,
            // so Narrator/Tab users are not dropped to the window.
            int? focusedId = null;
            var focused = System.Windows.Input.Keyboard.FocusedElement as Border;
            if (focused != null && focused.Tag is StoredServer fs)
                focusedId = fs.Id;
            ServersList.Children.Clear();
            Border refocus = null;
            foreach (var server in servers)
            {
                Border card = BuildServerCard(server);
                ServersList.Children.Add(card);
                if (focusedId.HasValue && server.Id == focusedId.Value)
                    refocus = card;
            }
            if (refocus != null) refocus.Focus();
        }

        private Border BuildServerCard(StoredServer server)
        {
            bool selected = _state.SelectedServerId == server.Id;

            var card = new Border
            {
                CornerRadius = (CornerRadius)FindResource("CardRadius"),
                Effect = (Effect)FindResource("CardShadow"),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12),
                BorderThickness = new Thickness(selected ? 2 : 1),
                Cursor = Cursors.Hand,
                Tag = server
            };
            // Resource references: custom colours repaint live.
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty,
                selected ? "PrimaryBrush" : "OutlineBrush");
            card.MouseLeftButtonUp += ServerCard_Click;
            card.Focusable = true;
            AutomationProperties.SetName(card, server.Name);
            A11y.Selected(card, selected);
            card.KeyDown += (sender, e) =>
            {
                if (e.Key == Key.Enter || e.Key == Key.Space)
                {
                    _state.SelectServerManually(server.Id);
                    e.Handled = true;
                }
            };

            var body = new StackPanel();

            // Header: selection dot, name, subscription badge,
            // latency pill / Unreachable. No country badge, no
            // zone, no health row.
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center,
                StrokeThickness = 2
            };
            if (selected)
            {
                dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "PrimaryBrush");
                dot.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "PrimaryBrush");
            }
            else
            {
                dot.Fill = Brushes.Transparent;
                dot.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "OutlineBrush");
            }
            Grid.SetColumn(dot, 0);
            header.Children.Add(dot);

            var nameText = new TextBlock
            {
                Text = server.Name,
                FontSize = TypeScale.BodyLarge, FontWeight = FontWeights.Bold,
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            Grid.SetColumn(nameText, 1);
            header.Children.Add(nameText);

            if (server.IsSubscription)
            {
                var subBadge = new Border
                {
                    Style = (Style)FindResource("CapsuleSmall"),
                    Margin = new Thickness(8, 0, 0, 0)
                };
                subBadge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                var badgeText = new TextBlock
                {
                    Style = (Style)FindResource("CapsuleSmallText"),
                    Text = Strings.Get("sub_badge"), FontWeight = FontWeights.Medium
                };
                badgeText.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
                subBadge.Child = badgeText;
                Grid.SetColumn(subBadge, 2);
                header.Children.Add(subBadge);
            }

            // Measured + healthy: neutral pill, logo-blue text,
            // Latin digits (no blue tint, Android 1.1.1).
            // Tested unhealthy: Unreachable in accent. Untested:
            // no pill at all.
            string health = string.IsNullOrWhiteSpace(server.Health) ? "unknown" : server.Health;
            if (server.LatencyMs >= 0 && health == "ok")
            {
                var latencyPill = new Border
                {
                    Style = (Style)FindResource("Capsule"),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(10, 0, 10, 0),
                    MinWidth = 52,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                latencyPill.SetResourceReference(Border.BackgroundProperty, "SurfaceVariantBrush");
                var latencyText = new TextBlock
                {
                    Style = (Style)FindResource("CapsuleText"),
                    Text = "\u200E" + server.LatencyMs.ToString(
                        System.Globalization.CultureInfo.InvariantCulture) + " ms",
                    FontWeight = FontWeights.Bold, FlowDirection = FlowDirection.LeftToRight
                };
                latencyText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
                latencyPill.Child = latencyText;
                Grid.SetColumn(latencyPill, 3);
                header.Children.Add(latencyPill);
            }
            else if (health == "bad")
            {
                var unreachable = new TextBlock
                {
                    Text = Strings.Get("server_unreachable"),
                    FontSize = TypeScale.Body, FontWeight = FontWeights.Medium,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                unreachable.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                Grid.SetColumn(unreachable, 3);
                header.Children.Add(unreachable);
            }
            body.Children.Add(header);

            var divider = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 4) };
            divider.SetResourceReference(Border.BackgroundProperty, "OutlineBrush");
            body.Children.Add(divider);

            // Icon actions, Android order: test, export, edit, delete.
            var actions = new Grid();
            for (int i = 0; i < 4; i++)
                actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Button[] buttons =
            {
                MakeIconActionButton("test", server.Id, TestButton_Click,
                    Strings.F("a11y_server_test", "name", server.Name)),
                MakeIconActionButton("export", server.Id, ExportButton_Click,
                    Strings.F("a11y_server_export", "name", server.Name)),
                MakeIconActionButton("edit", server.Id, EditButton_Click,
                    Strings.F("a11y_server_edit", "name", server.Name)),
                MakeIconActionButton("delete", server.Id, DeleteButton_Click,
                    Strings.F("a11y_server_delete", "name", server.Name))
            };
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].HorizontalAlignment = HorizontalAlignment.Center;
                Grid.SetColumn(buttons[i], i);
                actions.Children.Add(buttons[i]);
            }
            body.Children.Add(actions);

            card.Child = body;
            return card;
        }

        // Single-layer action glyphs in the accent colour only
        // (Hamed: trash/edit/share/ping follow custom accent, not two-layer),
        // 24px in a 40px button; the word lives in tooltip +
        // accessible name.
        private Button MakeIconActionButton(string kind, int serverId,
            RoutedEventHandler handler, string accessibleName)
        {
            var glyph = new Grid { Width = 24, Height = 24, FlowDirection = FlowDirection.LeftToRight };
            void AddPath(string data, string brushKey, double thickness, bool fill)
            {
                var path = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(data),
                    StrokeThickness = thickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                if (fill)
                {
                    path.Fill = Brushes.Transparent;
                    path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brushKey);
                }
                else
                {
                    path.Fill = Brushes.Transparent;
                    path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, brushKey);
                }
                glyph.Children.Add(path);
            }
            switch (kind)
            {
                case "test": // speed gauge
                    AddPath("M4,19 A9,9 0 1 1 20,19", "IconAccentBrush", 1.8, false);
                    AddPath("M12,15 L16.5,8.5", "IconAccentBrush", 2.2, false);
                    AddPath("M12,15 m-1.6,0 a1.6,1.6 0 1 0 3.2,0 a1.6,1.6 0 1 0 -3.2,0", "IconAccentBrush", 0, true);
                    break;
                case "export": // QR
                    AddPath("M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z", "IconAccentBrush", 1.8, false);
                    AddPath("M14,14 H17 V17 H14 Z M17,17 H20 V20 H17 Z", "IconAccentBrush", 0, true);
                    AddPath("M7,7 m-1.3,0 a1.3,1.3 0 1 0 2.6,0 a1.3,1.3 0 1 0 -2.6,0", "IconAccentBrush", 0, true);
                    break;
                case "edit": // pencil
                    AddPath("M4,20 L5.2,15.8 L16.6,4.4 A2.1,2.1 0 0 1 19.6,7.4 L8.2,18.8 Z", "IconAccentBrush", 1.8, false);
                    AddPath("M14.6,6.4 L17.6,9.4", "IconAccentBrush", 2.2, false);
                    break;
                default: // delete / trash
                    AddPath("M5,7 H19 M10,7 V4.5 H14 V7 M7,7 L8,20 H16 L17,7", "IconAccentBrush", 1.8, false);
                    AddPath("M10.5,10.5 V16.5 M13.5,10.5 V16.5", "IconAccentBrush", 2, false);
                    break;
            }
            var button = new Button
            {
                Content = glyph,
                Style = (Style)FindResource("ServerActionButton"),
                Tag = serverId,
                IsEnabled = !_testing
            };
            button.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
            A11y.Label(button, accessibleName);
            button.Click += handler;
            return button;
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
                Style = (Style)FindResource("CompactAccentOutlineButton"),
                Tag = serverId,
                IsEnabled = !_testing
            };
            button.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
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
            AddDialog dialog;
            bool? result = DialogWindow.ShowSafe(
                () => new AddDialog { Owner = Window.GetWindow(this) },
                out dialog);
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
                    Toast.ShowError(Strings.Get("edit_duplicate"));
                }
                else
                {
                    ImportConfirmDialog confirm;
                    DialogWindow.ShowSafe(
                        () => new ImportConfirmDialog(dialog.ParsedConfig)
                            { Owner = Window.GetWindow(this) },
                        out confirm);
                }
            }
            else if (result == true && dialog.ResultChoice == AddDialog.Choice.SubscriptionPending
                && dialog.PendingSubscription != null)
            {
                AppState.SubscriptionPreview pending = dialog.PendingSubscription;
                ImportConfirmDialog confirm;
                if (DialogWindow.ShowSafe(
                        () => new ImportConfirmDialog(pending.Url, pending.Servers, pending.Skipped)
                        {
                            Owner = Window.GetWindow(this)
                        }, out confirm) == true)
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
                Toast.ShowErrorKey("toast_no_server");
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
                    _fastestBusy = false;
                    TestAllButton.IsEnabled = true;
                    StatusText.Text = Strings.Get(failed ? "test_all_fail" : "test_all_done");
                    if (!failed) Toast.ShowKey("test_all_done");
                    Refresh();
                });
            }
        }

        // ---- Fastest / Auto-switch ----

        private void FastestChip_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncing) return;
            _state.Settings.Fastest = !_state.Settings.Fastest;
            ChipPaint.Primary(FastestChip, _state.Settings.Fastest, false);
            _state.SaveSettings();
            if (_state.Settings.Fastest)
            {
                if (_state.ServersSnapshot().Count == 0)
                    StatusText.Text = Strings.Get("fastest_no_server");
                else if (_state.Connection == null || (!_state.Connection.IsConnected && !_state.Connection.IsBusy))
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

        private void AutoSwitchChip_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncing) return;
            _state.Settings.AutoSwitch = !_state.Settings.AutoSwitch;
            ChipPaint.Primary(AutoSwitchChip, _state.Settings.AutoSwitch, false);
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
            _fastestBusy = true;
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
                    _fastestBusy = false;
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
        // One Guide-style collapsible card: the header shows the
        // aggregate status; expanding it reveals auto-update and
        // every subscription as a row inside the same card.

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
            for (int i = 0; i < subs.Count; i++)
            {
                if (i > 0)
                {
                    var divider = new Border
                    {
                        Height = 1,
                        Margin = new Thickness(0, 12, 0, 12)
                    };
                    divider.SetResourceReference(Border.BackgroundProperty, "OutlineBrush");
                    SubscriptionsList.Children.Add(divider);
                }
                SubscriptionsList.Children.Add(BuildSubscriptionRow(subs[i]));
            }
            ApplySubscriptionExpanded();
        }

        private void SubHeaderButton_Click(object sender, RoutedEventArgs e)
        {
            _subscriptionsExpanded = !_subscriptionsExpanded;
            ApplySubscriptionExpanded();
        }

        private void ApplySubscriptionExpanded()
        {
            SubBody.Visibility = _subscriptionsExpanded
                ? Visibility.Visible : Visibility.Collapsed;
            SubChevronRotate.Angle = _subscriptionsExpanded ? -90 : 90;
            AutomationProperties.SetItemStatus(SubHeaderButton,
                Strings.Get(_subscriptionsExpanded ? "state_expanded" : "state_collapsed"));
        }

        private StackPanel BuildSubscriptionRow(StoredSubscription sub)
        {
            bool updating = _state.IsSubscriptionUpdating(sub.Id);
            var body = new StackPanel();

            // URL (LTR, monospace, ellipsised — it can be long).
            var urlText = new TextBlock
            {
                Text = sub.Url,
                FontSize = TypeScale.Small,
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            urlText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            body.Children.Add(urlText);

            string updated = sub.LastUpdatedTicks > 0
                ? Strings.F("sub_updated_at", "d", Strings.FaNum(new DateTime(sub.LastUpdatedTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)))
                : Strings.Get("sub_never");
            // The row shows only "Last updated"; the
            // server count is in the header pill.
            var updatedText = new TextBlock
            {
                Text = updated,
                FontSize = TypeScale.Small,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            updatedText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            body.Children.Add(updatedText);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            Button refresh = MakeActionButton(
                updating ? Strings.Get("sub_updating") : Strings.Get("sub_refresh"), sub.Id, SubRefreshButton_Click,
                Strings.Get("a11y_sub_refresh"));
            refresh.IsEnabled = !updating;
            actions.Children.Add(refresh);
            Button subEdit = MakeActionButton(Strings.Get("edit"), sub.Id, SubEditButton_Click,
                Strings.Get("a11y_sub_edit"));
            subEdit.Margin = new Thickness(8, 0, 0, 0);
            subEdit.IsEnabled = !updating;
            actions.Children.Add(subEdit);
            Button subDelete = MakeActionButton(Strings.Get("delete"), sub.Id, SubDeleteButton_Click,
                Strings.Get("a11y_sub_delete"));
            subDelete.Margin = new Thickness(8, 0, 0, 0);
            subDelete.IsEnabled = !updating;
            actions.Children.Add(subDelete);
            body.Children.Add(actions);

            return body;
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
            AddDialog dialog;
            DialogWindow.ShowSafe(
                () => new AddDialog(sub) { Owner = Window.GetWindow(this) },
                out dialog);
            Refresh();
        }

        private async void SubDeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button button) || !(button.Tag is int id)) return;
            StoredSubscription sub = FindSubscription(id);
            if (sub == null || _state.IsSubscriptionUpdating(id)) return;
            // Destructive: No is the Enter default; YesNoCancel
            // (not YesNo) so Esc also cancels.
            var confirm = UnbarWindows.Dialogs.MessageDialog.Show(Window.GetWindow(this),
                Strings.Get("sub_delete_t"),
                Strings.F("sub_delete_b", "n",
                    Strings.FaNum(sub.ServerCount.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                Strings.Get("dialog_yes"), Strings.Get("dialog_no"), Strings.Get("cancel"));
            if (confirm != UnbarWindows.Dialogs.MessageDialogResult.Primary) return;

            try
            {
                var connection = _state.Connection;
                if (connection != null && connection.IsBusy)
                {
                    Toast.ShowErrorKey("server_busy");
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
                Toast.ShowError(Strings.F("save_fail", "e", ex.Message));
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
                ImportDialog dialog;
                DialogWindow.ShowSafe(
                    () => new ImportDialog(server) { Owner = Window.GetWindow(this) },
                    out dialog);
                Refresh();
            }
        }

        private void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is int id)
            {
                StoredServer server = FindServer(id);
                if (server == null) return;
                ExportDialog dialog;
                DialogWindow.ShowSafe(
                    () => new ExportDialog(server) { Owner = Window.GetWindow(this) },
                    out dialog);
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
                    Toast.ShowErrorKey("server_busy");
                    return;
                }
                DeleteConfirmDialog dialog;
                DialogWindow.ShowSafe(
                    () => new DeleteConfirmDialog(server) { Owner = Window.GetWindow(this) },
                    out dialog);
                Refresh();
            }
        }
    }
}
