using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    // Export dialog: shows the server's unbar:// link (rebuilt from the
    // stored fields as base64url JSON, the same shape ServerLink parses:
    // {"v":1,"name":…,"zone":…,"pubkey":…,"resolverMode":…,
    // "resolvers":[…],"country":…}) in a read-only mono box with a Copy
    // button. No password anywhere in this dialog.
    public partial class ExportDialog : Window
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

        public ExportDialog(StoredServer server)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            InitializeComponent();
            FlowDirection = Strings.Direction;
            Title = Strings.Get("export_t");
            NoteText.Text = Strings.Get("export_note");
            CloseButton.Content = Strings.Get("close");
            CopyButton.Content = Strings.Get("copy");
            A11y.Label(CopyButton, Strings.F("a11y_copy_server_link", "name", server.Name));
            A11y.Label(CloseButton, Strings.Get("close"));
            TitleText.Text = Strings.Get("export_t") + " — " + server.Name;
            LinkBox.Text = BuildLink(server);
            // Non-destructive primary focused: Enter copies,
            // Esc closes.
            Loaded += (sender, args) => CopyButton.Focus();
        }

        // Standard Android share format (ConfigShareCodec.exportToUri):
        // unbar://<base64url-no-padding of the UTF-8 JSON config>.
        public static string BuildLink(StoredServer server)
        {
            var resolvers = new List<string>();
            if (!string.IsNullOrWhiteSpace(server.ResolversCsv))
            {
                foreach (string part in server.ResolversCsv.Split(','))
                {
                    string trimmed = part.Trim();
                    if (trimmed.Length > 0) resolvers.Add(trimmed);
                }
            }
            var config = new ExportedConfig
            {
                V = 1,
                Name = server.Name,
                Zone = server.Zone,
                Pubkey = server.Pubkey,
                ResolverMode = string.IsNullOrWhiteSpace(server.ResolverMode) ? "DISCOVERY" : server.ResolverMode,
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
            Clipboard.SetText(LinkBox.Text);
            Toast.ShowKey("toast_copied");
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
