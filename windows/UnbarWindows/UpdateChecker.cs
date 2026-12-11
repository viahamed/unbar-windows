using System;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Update check, check-only (review doc decision 14 / preview): the UI
    // asks GitHub for the latest Unbar release and reports whether a newer
    // version exists. It never downloads or installs anything; the user
    // downloads from GitHub / F-Droid themselves. The request bypasses the
    // system proxy (direct HTTPS) so it works even while disconnected.
    public static class UpdateChecker
    {
        public const string CurrentVersion = "1.0.5";
        private const string LatestReleaseUrl = "https://api.github.com/repos/viahamed/unbar-windows/releases/latest";

        public sealed class CheckResult
        {
            public bool UpdateAvailable { get; set; }
            public string LatestVersion { get; set; }
            public string LatestTag { get; set; }
            public string ReleaseUrl { get; set; }
            public string Error { get; set; }
        }

        [DataContract]
        private sealed class ReleaseInfo
        {
            [DataMember(Name = "tag_name")] public string TagName { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "html_url")] public string HtmlUrl { get; set; }
            [DataMember(Name = "draft")] public bool Draft { get; set; }
            [DataMember(Name = "prerelease")] public bool Prerelease { get; set; }
        }

        public static async Task<CheckResult> CheckAsync()
        {
            try
            {
                string body;
                using (var handler = new HttpClientHandler { UseProxy = false })
                using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) })
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("UnbarWindows/1.0.5");
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                    body = await client.GetStringAsync(LatestReleaseUrl).ConfigureAwait(false);
                }
                ReleaseInfo info;
                var serializer = new DataContractJsonSerializer(typeof(ReleaseInfo));
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(body)))
                {
                    info = (ReleaseInfo)serializer.ReadObject(stream);
                }
                if (info == null || string.IsNullOrWhiteSpace(info.TagName))
                    return new CheckResult { Error = "The release answer was empty." };
                string latest = info.TagName.Trim().TrimStart('v', 'V');
                bool newer = CompareVersions(latest, CurrentVersion) > 0;
                try
                {
                    AppState.Current.OnLog(newer && !info.Draft && !info.Prerelease
                        ? "Update check: version " + latest + " is available (current " + CurrentVersion + ")."
                        : "Update check: up to date (current " + CurrentVersion + ", latest " + latest + ").");
                }
                catch (Exception) { /* logging must never break the check */ }
                return new CheckResult
                {
                    UpdateAvailable = newer && !info.Draft && !info.Prerelease,
                    LatestVersion = latest,
                    LatestTag = info.TagName.Trim(),
                    ReleaseUrl = string.IsNullOrWhiteSpace(info.HtmlUrl)
                        ? "https://github.com/viahamed/unbar/releases"
                        : info.HtmlUrl,
                    Error = null
                };
            }
            catch (Exception ex)
            {
                try { AppState.Current.OnLog("ERROR: update check failed: " + ex.Message); }
                catch (Exception) { /* logging must never break the check */ }
                return new CheckResult { Error = "Could not check for updates: " + ex.Message };
            }
        }

        // Numeric dotted-version compare: 1.0.10 > 1.0.5, 1.0.5 == 1.0.5.
        public static int CompareVersions(string a, string b)
        {
            string[] pa = (a ?? string.Empty).Split('.');
            string[] pb = (b ?? string.Empty).Split('.');
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int va = i < pa.Length ? ParsePart(pa[i]) : 0;
                int vb = i < pb.Length ? ParsePart(pb[i]) : 0;
                if (va != vb) return va.CompareTo(vb);
            }
            return 0;
        }

        private static int ParsePart(string s)
        {
            int v;
            // Strip any "-beta" / "+..." suffix before parsing.
            int cut = s.IndexOfAny(new[] { '-', '+' });
            if (cut >= 0) s = s.Substring(0, cut);
            return int.TryParse(s, out v) ? v : 0;
        }
    }
}
