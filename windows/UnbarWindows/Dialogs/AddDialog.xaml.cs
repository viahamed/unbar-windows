using System;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    // The Servers "Add" dialog, mirroring Android's Add sheet without
    // QR in the add flow: first a choice of two cards — Import config (paste an
    // unbar:// link or JSON; the caller then opens ImportDialog +
    // ImportConfirmDialog, unchanged) and Subscription (enter a
    // subscription link; several subscriptions can be added, each
    // fetched and stored separately by AppState). Constructed with a
    // StoredSubscription it opens straight on the subscription page
    // to edit that subscription's URL (Android edit pencil).
    public partial class AddDialog : Window
    {
        public enum Choice { None, Config, Subscription }

        private readonly StoredSubscription _editSubscription;
        private bool _busy;

        // Which card was picked; Subscription also means the fetch
        // already ran and succeeded inside this dialog.
        public Choice ResultChoice { get; private set; }

        public AddDialog()
        {
            InitializeComponent();
            FlowDirection = Strings.Direction;
            Title = Strings.Get("add_title");
            TitleText.Text = Strings.Get("add_title");
            ConfigTitleText.Text = Strings.Get("add_import_t");
            ConfigSubText.Text = Strings.Get("add_import_s");
            SubCardTitleText.Text = Strings.Get("add_sub_t");
            SubCardSubText.Text = Strings.Get("add_sub_s");
            string chevron = Strings.IsPersian ? "‹" : "›";
            ConfigChevron.Text = chevron;
            SubChevron.Text = chevron;
            ChoiceCancelButton.Content = Strings.Get("cancel");
            BackButton.Content = (Strings.IsPersian ? "› " : "‹ ") + Strings.Get("back");
            SubUrlLabel.Text = Strings.Get("sub_url");
            SubNoteText.Text = Strings.Get("sub_https") + " " + Strings.Get("sub_fetch");
            PasteButton.Content = Strings.Get("sub_paste");
            SubCancelButton.Content = Strings.Get("cancel");
            SubOkButton.Content = Strings.Get("add");
        }

        public AddDialog(StoredSubscription subscription) : this()
        {
            if (subscription == null) throw new ArgumentNullException(nameof(subscription));
            _editSubscription = subscription;
            Title = Strings.Get("sub_title");
            TitleText.Text = Strings.Get("sub_title");
            SubOkButton.Content = Strings.Get("save");
            SubUrlBox.Text = subscription.Url ?? string.Empty;
            ShowSubscriptionPage();
            BackButton.Visibility = Visibility.Collapsed;
        }

        private void ShowSubscriptionPage()
        {
            ChoicePanel.Visibility = Visibility.Collapsed;
            SubPanel.Visibility = Visibility.Visible;
            SubUrlBox.Focus();
            SubUrlBox.SelectAll();
        }

        private void ConfigCardButton_Click(object sender, RoutedEventArgs e)
        {
            ResultChoice = Choice.Config;
            DialogResult = true;
        }

        private void SubCardButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubscriptionPage();
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            SubPanel.Visibility = Visibility.Collapsed;
            ChoicePanel.Visibility = Visibility.Visible;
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
            SubErrorText.Visibility = Visibility.Collapsed;
            SubStatusText.Text = Strings.Get("sub_updating");
            SubStatusText.Visibility = Visibility.Visible;
            try
            {
                AppState.SubscriptionRefreshResult result =
                    await state.RefreshSubscriptionAsync(target.Id).ConfigureAwait(true);
                if (result.Success)
                {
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
