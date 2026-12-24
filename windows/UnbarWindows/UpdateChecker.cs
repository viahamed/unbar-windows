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
        // "1.0.8", or "1.0.8-betaN" in a beta built from its tag
        // (Properties/BuildVersion.cs, stamped by CI).
        public const string CurrentVersion = BuildVersion.Label;
        public const string UserAgent = "UnbarWindows/" + CurrentVersion;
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
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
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

        // Dotted-version compare: 1.0.10 > 1.0.5, 1.0.5 == 1.0.5, and a
        // pre-release ranks below its plain version (semver): 1.0.8 >
        // 1.0.8-beta2 > 1.0.8-beta1 > 1.0.7. Pre-release labels compare
        // by their letters, then their number (beta10 > beta9, rc1 >
        // beta3). "+build" metadata is ignored.
        public static int CompareVersions(string a, string b)
        {
            string coreA, preA, coreB, preB;
            Split(a, out coreA, out preA);
            Split(b, out coreB, out preB);
            string[] pa = coreA.Split('.');
            string[] pb = coreB.Split('.');
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int va = i < pa.Length ? ParsePart(pa[i]) : 0;
                int vb = i < pb.Length ? ParsePart(pb[i]) : 0;
                if (va != vb) return va.CompareTo(vb);
            }
            if (preA.Length == 0 && preB.Length == 0) return 0;
            if (preA.Length == 0) return 1;
            if (preB.Length == 0) return -1;
            return ComparePreRelease(preA, preB);
        }

        private static void Split(string version, out string core, out string pre)
        {
            string v = (version ?? string.Empty).Trim().TrimStart('v', 'V');
            int plus = v.IndexOf('+');
            if (plus >= 0) v = v.Substring(0, plus);
            int dash = v.IndexOf('-');
            core = dash >= 0 ? v.Substring(0, dash) : v;
            pre = dash >= 0 ? v.Substring(dash + 1) : string.Empty;
        }

        private static int ComparePreRelease(string a, string b)
        {
            string[] pa = a.Split('.');
            string[] pb = b.Split('.');
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                // Fewer identifiers rank lower (semver).
                if (i >= pa.Length) return -1;
                if (i >= pb.Length) return 1;
                int c = CompareIdentifier(pa[i], pb[i]);
                if (c != 0) return c;
            }
            return 0;
        }

        // "beta2" vs "beta10": letters first (ordinal, case-insensitive),
        // then the trailing number.
        private static int CompareIdentifier(string a, string b)
        {
            string letA, letB;
            int numA, numB;
            SplitIdentifier(a, out letA, out numA);
            SplitIdentifier(b, out letB, out numB);
            int c = string.Compare(letA, letB, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            return numA.CompareTo(numB);
        }

        private static void SplitIdentifier(string s, out string letters, out int number)
        {
            int i = s.Length;
            while (i > 0 && char.IsDigit(s[i - 1])) i--;
            letters = s.Substring(0, i);
            if (!int.TryParse(s.Substring(i), out number)) number = -1;
        }

        private static int ParsePart(string s)
        {
            int v;
            return int.TryParse(s, out v) ? v : 0;
        }
    }
}
