using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Windows;
using System.Windows.Controls;

namespace UnbarWindows.Dialogs
{
    // Export dialog (Android ExportConfigDialog): QR + link for the
    // server config, and — when the server came from a subscription
    // — a Subscription link mode with its own QR/note. Shows the
    // server's unbar:// link (rebuilt from the
    // stored fields as base64url JSON, the same shape ServerLink parses:
    // {"v":1,"name":…,"zone":…,"pubkey":…,"resolverMode":…,
    // "resolvers":[…],"country":…}) in a read-only mono box with a Copy
    // button. No password anywhere in this dialog.
    public partial class ExportDialog : DialogWindow
    {
        [DataContract]
        private sealed class ExportedConfig
        {
            [DataMember(Name = "v")] public int V { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "zone")] public string Zone { get; set; }
            [DataMember(Name = "pubkey")] public string Pubkey { get; set; }
            [DataMember(Name = "resolverMode")] public string ResolverMode { get; set; }
            [DataMember(Name = "resolvers")] public string[] Resolvers { get; set; }
            [DataMember(Name = "country")] public string Country { get; set; }
        }

        private readonly string _configLink;
        private readonly string _subscriptionLink;

        public ExportDialog(StoredServer server)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            InitializeComponent();
            string title = Strings.F("export_title_name", "name", server.Name);
            SetTitle(title, TitleText);
            A11y.Name(LinkBox, title);
            CloseButton.Content = Strings.Get("close");
            CopyButton.Content = Strings.Get("copy");
            A11y.Label(CopyButton, Strings.F("a11y_copy_server_link", "name", server.Name));
            A11y.Label(CloseButton, Strings.Get("close"));
            ConfigChip.Content = Strings.Get("export_mode_config");
            SubChip.Content = Strings.Get("export_mode_sub");
            _configLink = BuildLink(server);
            _subscriptionLink = string.IsNullOrWhiteSpace(server.SubscriptionUrl)
                ? null : server.SubscriptionUrl.Trim();
            ModeChips.Visibility = _subscriptionLink != null
                ? Visibility.Visible : Visibility.Collapsed;
            ShowMode("config");
            // Non-destructive primary focused: Enter copies,
            // Esc closes.
            FocusOnLoaded(CopyButton);
        }

        private void ModeChip_Click(object sender, RoutedEventArgs e)
        {
            var chip = sender as Button;
            ShowMode(chip != null ? chip.Tag as string : "config");
        }

        private void ShowMode(string mode)
        {
            bool subscription = mode == "subscription" && _subscriptionLink != null;
            string text = subscription ? _subscriptionLink : _configLink;
            LinkBox.Text = text;
            NoteText.Text = Strings.Get(subscription ? "export_sub_note" : "export_note");
            ChipPaint.Accent(ConfigChip, !subscription, false);
            ChipPaint.Accent(SubChip, subscription, false);
            // QR of the current mode's text; a too-long link keeps
            // the copyable text and simply shows no QR.
            try
            {
                bool[,] modules = QrCode.Encode(text);
                int scale = Math.Max(2, 220 / (modules.GetLength(0) + 8));
                QrImage.Source = QrCode.ToBitmap(modules, scale);
                QrWrap.Visibility = Visibility.Visible;
            }
            catch (Exception)
            {
                QrImage.Source = null;
                QrWrap.Visibility = Visibility.Collapsed;
            }
        }


        // Standard Android share format (ConfigShareCodec.exportToUri):
        // unbar://<base64url-no-padding of the UTF-8 JSON config>.
        public static string BuildLink(StoredServer server)
        {
            // Android exportServerUri: resolverMode DISCOVERY, plus the
            // user's own Custom / Import list when that is the selected
            // mode (Built-in and Network carry none: a network's DNS
            // means nothing on another network). Never the proxy
            // username/password.
            var resolvers = new List<string>();
            AppSettings settings = AppState.Current != null ? AppState.Current.Settings : null;
            string mode = ResolverLists.Mode(settings);
            if (settings != null && (mode == "custom" || mode == "import"))
                resolvers.AddRange(ResolverLists.ModeList(settings));
            var config = new ExportedConfig
            {
                V = 1,
                Name = server.Name,
                Zone = server.Zone,
                Pubkey = server.Pubkey,
                ResolverMode = "DISCOVERY",
                Resolvers = resolvers.ToArray(),
                Country = string.IsNullOrWhiteSpace(server.Country) ? "IR" : server.Country
            };
            byte[] json;
            var serializer = new DataContractJsonSerializer(typeof(ExportedConfig));
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, config);
                json = stream.ToArray();
            }
            string base64 = Convert.ToBase64String(json)
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            return "unbar://" + base64;
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            ClipboardSafe.TryCopy(LinkBox.Text);
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
