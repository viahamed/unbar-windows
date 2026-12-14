using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Dialogs
{
    // The Servers "Add" window (user correction 2026-12-11): the Add
    // button stays in its place on the Servers page and opens this
    // one window holding all THREE add modes, switched by chips —
    // Import config (paste an unbar:// link or JSON, parsed here;
    // the caller then shows ImportConfirmDialog with the
    // fingerprint, unchanged), Manual server (optional name,
    // zone, public key; same fingerprint confirmation) and
    // Subscription (paste a
    // subscription link; several subscriptions can be added, each
    // fetched and stored separately by AppState). Each mode has its
    // own field and Paste button. No QR in the add flow.
    // Constructed with a StoredSubscription it opens straight on
    // the subscription mode, chips hidden, to edit that
    // subscription's URL (Android edit pencil).
    public partial class AddDialog : Window
    {
        public enum Choice { None, Config, Subscription, Manual }

        private readonly StoredSubscription _editSubscription;
        private bool _busy;

        // Which mode completed; Subscription also means the fetch
        // already ran and succeeded inside this dialog.
        public Choice ResultChoice { get; private set; }

        // Set on a successful config parse; the caller confirms the
        // fingerprint before anything is added.
        public ServerConfig ParsedConfig { get; private set; }

        public AddDialog()
        {
            InitializeComponent();
            FlowDirection = Strings.Direction;
            Title = Strings.Get("add_title");
            TitleText.Text = Strings.Get("add_title");
            ConfigChip.Content = Strings.Get("add_import_t");
            SubChip.Content = Strings.Get("add_sub_t");
            ConfigHintText.Text = Strings.Get("add_import_s");
            ConfigPasteButton.Content = Strings.Get("sub_paste");
            ConfigCancelButton.Content = Strings.Get("cancel");
            ConfigOkButton.Content = Strings.Get("add");
            SubHintText.Text = Strings.Get("add_sub_s");
            SubUrlLabel.Text = Strings.Get("sub_url");
            SubNoteText.Text = Strings.Get("sub_https") + " " + Strings.Get("sub_fetch");
            PasteButton.Content = Strings.Get("sub_paste");
            SubCancelButton.Content = Strings.Get("cancel");
            SubOkButton.Content = Strings.Get("add");
            ManualChip.Content = Strings.Get("manual_server");
            ManualHintText.Text = Strings.Get("manual_hint");
            ManualNameLabel.Text = Strings.Get("manual_name_optional");
            ManualZoneLabel.Text = Strings.Get("manual_zone");
            ManualPubkeyLabel.Text = Strings.Get("manual_pubkey");
            ManualTestButton.Content = Strings.Get("manual_test");
            ManualCancelButton.Content = Strings.Get("cancel");
            ManualOkButton.Content = Strings.Get("add");
            ShowMode("config");
            // Focus the active mode's field once shown (the
            // Focus() in ShowMode runs before the window exists
            // on screen when called from a constructor). In edit
            // mode the subscription panel is the visible one.
            Loaded += (sender, args) =>
            {
                if (SubPanel.Visibility == Visibility.Visible) SubUrlBox.Focus();
                else if (ManualPanel.Visibility == Visibility.Visible) ManualNameBox.Focus();
                else ConfigInputBox.Focus();
            };
        }

        public AddDialog(StoredSubscription subscription) : this()
        {
            if (subscription == null) throw new ArgumentNullException(nameof(subscription));
            _editSubscription = subscription;
            Title = Strings.Get("sub_title");
            TitleText.Text = Strings.Get("sub_title");
            SubOkButton.Content = Strings.Get("save");
            SubUrlBox.Text = subscription.Url ?? string.Empty;
            ModeChips.Visibility = Visibility.Collapsed;
            ShowMode("subscription");
            SubUrlBox.SelectAll();
        }

        private void ModeChip_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            var chip = sender as Button;
            ShowMode(chip != null ? chip.Tag as string : "config");
        }

        private void ShowMode(string mode)
        {
            bool subscription = string.Equals(mode, "subscription", StringComparison.Ordinal);
            bool manual = string.Equals(mode, "manual", StringComparison.Ordinal);
            ConfigPanel.Visibility = !subscription && !manual ? Visibility.Visible : Visibility.Collapsed;
            SubPanel.Visibility = subscription ? Visibility.Visible : Visibility.Collapsed;
            ManualPanel.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            // Only the visible panel owns Enter (IsDefault) and
            // Esc (IsCancel); the hidden panel's buttons must
            // never take either key. While a subscription fetch
            // is busy, Cancel's handler already refuses, and the
            // disabled primary cannot take Enter.
            ConfigOkButton.IsDefault = !subscription && !manual;
            ConfigCancelButton.IsCancel = !subscription && !manual;
            SubOkButton.IsDefault = subscription;
            SubCancelButton.IsCancel = subscription;
            ManualOkButton.IsDefault = manual;
            ManualCancelButton.IsCancel = manual;
            PaintChip(ConfigChip, !subscription && !manual);
            PaintChip(SubChip, subscription);
            PaintChip(ManualChip, manual);
            if (subscription) SubUrlBox.Focus();
            else if (manual) ManualNameBox.Focus();
            else ConfigInputBox.Focus();
        }

        // Same selected-chip painting as Settings (solid brand
        // orange, white text, no checkmark).
        private static void PaintChip(Button chip, bool selected)
        {
            if (chip == null) return;
            chip.Background = selected
                ? (Brush)chip.FindResource("BrandOrange")
                : Brushes.Transparent;
            chip.BorderBrush = selected
                ? (Brush)chip.FindResource("BrandOrange")
                : (Brush)chip.FindResource("OutlineBrush");
            chip.Foreground = selected ? Brushes.White : (Brush)chip.FindResource("TextBrush");
            // No checkmark on selected chips anywhere; selection
            // shows by colour alone. Strip any stale check.
            string label = chip.Content as string ?? string.Empty;
            if (label.StartsWith("✓ ", StringComparison.Ordinal)) chip.Content = label.Substring(2);
        }

        private void ConfigPasteButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string pasted = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(pasted))
                    ConfigInputBox.Text = pasted.Trim();
            }
            catch (Exception)
            {
                // Clipboard busy/unavailable: leave the field as is.
            }
            ConfigInputBox.Focus();
        }

        private void ConfigOkButton_Click(object sender, RoutedEventArgs e)
        {
            ServerConfig config;
            try
            {
                config = ServerLink.Parse(ConfigInputBox.Text);
            }
            catch (Exception ex)
            {
                // Stay open and show the error; the input is never
                // logged (it may hold a key).
                ConfigErrorText.Text = Strings.F("import_fail", "e", ex.Message);
                ConfigErrorText.Visibility = Visibility.Visible;
                return;
            }
            ParsedConfig = config;
            ResultChoice = Choice.Config;
            DialogResult = true;
        }

        // Manual server: strict hostname + canonical Base64 key
        // (exactly 32 bytes). The key is never logged or echoed
        // in an error; duplicate normalized zone + canonical key
        // is refused here and again by the caller.
        private bool TryBuildManualServer(out ServerConfig config)
        {
            config = null;
            string zone;
            if (!ServerValidation.TryNormalizeZone(ManualZoneBox.Text, out zone))
            {
                ShowManualError(Strings.Get("edit_zone_invalid"));
                return false;
            }
            string pubkey;
            if (!ServerValidation.TryCanonicalPubkey(ManualPubkeyBox.Text, out pubkey))
            {
                ShowManualError(Strings.Get("edit_pubkey_invalid"));
                return false;
            }
            string name = (ManualNameBox.Text ?? string.Empty).Trim();
            if (name.Length == 0) name = zone;
            config = new ServerConfig
            {
                Name = name,
                Zone = zone,
                Pubkey = pubkey,
                Country = string.Empty
            };
            ManualErrorText.Visibility = Visibility.Collapsed;
            return true;
        }

        private void ShowManualError(string message)
        {
            ManualErrorText.Text = message;
            ManualErrorText.Visibility = Visibility.Visible;
        }

        private void ManualOkButton_Click(object sender, RoutedEventArgs e)
        {
            ServerConfig config;
            if (!TryBuildManualServer(out config)) return;
            AppState state = AppState.Current;
            if (state != null && ServerValidation.IsDuplicate(
                    state.Servers, config.Zone, config.Pubkey))
            {
                ShowManualError(Strings.Get("edit_duplicate"));
                return;
            }
            ParsedConfig = config;
            ResultChoice = Choice.Manual;
            DialogResult = true;
        }

        // Optional connection test: reports latency or failure
        // and never blocks adding.
        private async void ManualTestButton_Click(object sender, RoutedEventArgs e)
        {
            ServerConfig config;
            if (!TryBuildManualServer(out config)) return;
            AppState state = AppState.Current;
            if (state == null || state.Connection == null) return;
            ManualTestButton.IsEnabled = false;
            ManualTestResultText.Text = Strings.Get("manual_testing");
            try
            {
                var probe = new StoredServer
                {
                    Name = config.Name,
                    Zone = config.Zone,
                    Pubkey = config.Pubkey
                };
                long ms = await state.Connection.TestServerAsync(probe, state.Settings)
                    .ConfigureAwait(true);
                ManualTestResultText.Text = ms >= 0
                    ? Strings.F("manual_test_ok", "ms",
                        ms.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    : Strings.Get("manual_test_fail");
            }
            catch
            {
                ManualTestResultText.Text = Strings.Get("manual_test_fail");
            }
            finally
            {
                ManualTestButton.IsEnabled = true;
            }
        }

        private void PasteButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string pasted = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(pasted))
                    SubUrlBox.Text = pasted.Trim();
            }
            catch (Exception)
            {
                // Clipboard busy/unavailable: leave the field as is.
            }
            SubUrlBox.Focus();
        }

        private async void SubOkButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            string url = SubUrlBox.Text.Trim();
            if (!SubscriptionClient.IsValidSubscriptionUrl(url))
            {
                ShowError(Strings.Get("sub_err_new"));
                return;
            }

            AppState state = AppState.Current;
            StoredSubscription target;
            if (_editSubscription != null)
            {
                if (!state.UpdateSubscriptionUrl(_editSubscription.Id, url))
                {
                    ShowError(Strings.Get("sub_duplicate_url"));
                    return;
                }
                target = _editSubscription;
            }
            else
            {
                // Same URL again = refresh the existing subscription
                // (Android addOrUpdateSubscription), never a duplicate.
                target = state.AddOrGetSubscription(url);
                if (target == null)
                {
                    ShowError(Strings.Get("sub_err_new"));
                    return;
                }
            }

            _busy = true;
            SubOkButton.IsEnabled = false;
            PasteButton.IsEnabled = false;
            ConfigChip.IsEnabled = false;
            SubChip.IsEnabled = false;
            ManualChip.IsEnabled = false;
            SubErrorText.Visibility = Visibility.Collapsed;
            SubStatusText.Text = Strings.Get("sub_updating");
            SubStatusText.Visibility = Visibility.Visible;
            try
            {
                AppState.SubscriptionRefreshResult result =
                    await state.RefreshSubscriptionAsync(target.Id).ConfigureAwait(true);
                if (result.Success)
                {
                    Toast.ShowKey("toast_sub_updated");
                    ResultChoice = Choice.Subscription;
                    DialogResult = true;
                    return;
                }
                ShowError(Strings.F("sub_failed", "e", result.Error ?? string.Empty));
            }
            catch (Exception ex)
            {
                ShowError(Strings.F("sub_failed", "e", ex.Message));
            }
            finally
            {
                _busy = false;
                SubOkButton.IsEnabled = true;
                PasteButton.IsEnabled = true;
                ConfigChip.IsEnabled = true;
                SubChip.IsEnabled = true;
                ManualChip.IsEnabled = true;
                SubStatusText.Visibility = Visibility.Collapsed;
            }
        }

        private void ShowError(string message)
        {
            SubErrorText.Text = message;
            SubErrorText.Visibility = Visibility.Visible;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            DialogResult = false;
        }
    }
}
