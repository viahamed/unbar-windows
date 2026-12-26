using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace UnbarWindows
{
    // System proxy via WinINet (decision 8, 14; specialist review S11).
    // Settings are per-user and need no Admin. The proxy is set for HTTP and
    // HTTPS to 127.0.0.1:8080 with a local bypass; SOCKS is NOT set in
    // WinINet (manual configuration in the app). The UI's own HTTPS
    // (subscription fetch, update check) must bypass the system proxy
    // (decision 14) — that is the caller's job, not this class's.
    //
    // S11 failure modes this class handles:
    // - WinINet settings are per-connection (LAN and each dial-up/RAS
    // entry separately). SetForAllConnections applies to the LAN entry
    // and to every RAS entry RasEnumEntries returns; if enumeration
    // fails it applies to the LAN only and reports that.
    // - The exact-match restore rule lives in ProxyRestoreStore, which
    // uses GetCurrent below to compare before restoring.
    public static class SystemProxy
    {
        private const int InternetOptionPerConnectionOption = 75;
        private const int InternetOptionSettingsChanged = 39;
        private const int InternetOptionRefresh = 37;

        private const int InternetPerConnFlags = 1;
        private const int InternetPerConnProxyServer = 2;
        private const int InternetPerConnProxyBypass = 3;
        private const int InternetPerConnAutoConfigUrl = 4;
        private const int InternetPerConnAutoDiscoveryFlags = 5;

        private const int ProxyTypeDirect = 0x00000001;
        private const int ProxyTypeProxy = 0x00000002;

        // The proxy string WinINet expects for per-protocol proxies.
        // Decision 14: http/https on 127.0.0.1:8080, local bypass
        // (<local>, 127.0.0.1,::1).
        public static string ProxyServerForPort(int httpPort)
        {
            return "http=127.0.0.1:" + httpPort + ";https=127.0.0.1:" + httpPort;
        }

        public const string ProxyBypass = "<local>;127.0.0.1;::1";

        public sealed class ProxySetting
        {
            public bool Enabled { get; set; }
            public string ProxyServer { get; set; } // Empty when disabled.
            public string Bypass { get; set; }      // Empty when disabled.
            public int Flags { get; set; }
            public string AutoConfigUrl { get; set; }
            public int AutoDiscoveryFlags { get; set; }

            public bool EqualsExactly(ProxySetting other)
            {
                if (other == null) return false;
                int flags = Flags != 0 ? Flags : (Enabled ? ProxyTypeProxy : ProxyTypeDirect);
                int otherFlags = other.Flags != 0 ? other.Flags : (other.Enabled ? ProxyTypeProxy : ProxyTypeDirect);
                return Enabled == other.Enabled && flags == otherFlags &&
                    AutoDiscoveryFlags == other.AutoDiscoveryFlags &&
                    string.Equals(ProxyServer ?? string.Empty, other.ProxyServer ?? string.Empty, StringComparison.Ordinal) &&
                    string.Equals(Bypass ?? string.Empty, other.Bypass ?? string.Empty, StringComparison.Ordinal) &&
                    string.Equals(AutoConfigUrl ?? string.Empty, other.AutoConfigUrl ?? string.Empty, StringComparison.Ordinal);
            }

            // Ownership match for restore/read-back. WinINet
            // normalises what we wrote before we read it back
            // (auto-discovery bookkeeping bits, entry order,
            // spacing, trailing separators, case), so the exact
            // match above refused to restore our own setting and
            // left the system proxy pointing at Unbar (user QA
            // 2026-12-26). This compares meaning instead: same
            // enabled state, same proxy entries, same bypass
            // tokens, same PAC URL, and no auto-detect/PAC flag
            // we did not set. A manual change to another proxy,
            // bypass list or PAC still fails the match and is
            // left alone.
            public bool MatchesSemantically(ProxySetting other)
            {
                if (other == null) return false;
                if (Enabled != other.Enabled) return false;
                int flags = Flags != 0 ? Flags : (Enabled ? ProxyTypeProxy : ProxyTypeDirect);
                int otherFlags = other.Flags != 0 ? other.Flags : (other.Enabled ? ProxyTypeProxy : ProxyTypeDirect);
                // DIRECT may be OR-ed in by WinINet; the proxy /
                // PAC / auto-detect bits must agree exactly.
                const int Meaningful = 0x00000002 | 0x00000004 | 0x00000008;
                if ((flags & Meaningful) != (otherFlags & Meaningful)) return false;
                return SameTokens(ProxyServer, other.ProxyServer) &&
                    SameTokens(Bypass, other.Bypass) &&
                    string.Equals((AutoConfigUrl ?? string.Empty).Trim(),
                        (other.AutoConfigUrl ?? string.Empty).Trim(),
                        StringComparison.OrdinalIgnoreCase);
            }

            private static bool SameTokens(string a, string b)
            {
                var left = Tokens(a);
                var right = Tokens(b);
                if (left.Count != right.Count) return false;
                foreach (string token in left)
                    if (!right.Contains(token)) return false;
                return true;
            }

            private static List<string> Tokens(string value)
            {
                var tokens = new List<string>();
                foreach (string part in (value ?? string.Empty).Split(';'))
                {
                    string token = part.Trim().ToLowerInvariant();
                    if (token.Length > 0 && !tokens.Contains(token))
                        tokens.Add(token);
                }
                return tokens;
            }

            public override string ToString()
            {
                return "flags=" + Flags + " proxy=" + ProxyServer + " bypass=" + Bypass +
                    " autoconfig=" + AutoConfigUrl;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InternetPerConnOptionList
        {
            public int dwSize;
            public IntPtr pszConnection; // null = LAN
            public int dwOptionCount;
            public int dwOptionError;
            public IntPtr pOptions;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InternetPerConnOption
        {
            public int dwOption;
            public InternetPerConnOptionValue Value;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InternetPerConnOptionValue
        {
            [FieldOffset(0)] public int dwValue;
            [FieldOffset(0)] public IntPtr pszValue;
        }

        // CharSet.Unicode is load-bearing: without it P/Invoke binds the
        // ANSI entry points (InternetSetOptionA) while the strings below
        // are marshalled as UTF-16 (StringToHGlobalAuto), so WinINet read
        // only the first character — "http=127.0.0.1:8080" became the
        // address "h" with default port 80 in LAN settings.
        [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetSetOption(
            IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetQueryOption(
            IntPtr hInternet, int dwOption, IntPtr lpBuffer, ref int lpdwBufferLength);

        // WinINet allocates the proxy-server / bypass strings returned by
        // InternetQueryOption; the caller must free them with GlobalFree.
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RasEntryName
        {
            public int dwSize;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256 + 1)]
            public string szEntryName;
        }

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RasEnumEntries(
            IntPtr reserved, string lpszPhonebook,
            [In, Out] RasEntryName[] lprasentryname,
            ref int lpcb, ref int lpcEntries);

        // All connection names to apply the proxy to: the LAN entry
        // (null name) plus every RAS/dial-up entry. If enumeration fails,
        // the LAN entry alone is returned and the caller is told.
        public static List<string> ConnectionNames(out bool rasEnumerationFailed)
        {
            var names = new List<string> { null }; // null = LAN.
            rasEnumerationFailed = false;
            int size = 0;
            int count = 0;
            var entries = new RasEntryName[0];
            uint result = RasEnumEntries(IntPtr.Zero, null, entries, ref size, ref count);
            // ERROR_BUFFER_TOO_SMALL (603) is expected on the first call.
            if (result == 603 && size > 0)
            {
                int entrySize = Marshal.SizeOf(typeof(RasEntryName));
                int n = size / entrySize;
                entries = new RasEntryName[n];
                for (int i = 0; i < n; i++) entries[i].dwSize = entrySize;
                count = 0;
                result = RasEnumEntries(IntPtr.Zero, null, entries, ref size, ref count);
                if (result == 0)
                {
                    for (int i = 0; i < count && i < entries.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(entries[i].szEntryName))
                            names.Add(entries[i].szEntryName);
                    }
                }
                else
                {
                    rasEnumerationFailed = true;
                }
            }
            else if (result != 0 && count == 0)
            {
                // No entries (or an error with no entries): LAN only.
                // ERROR_SUCCESS with count 0 is the normal no-dial-up case.
                rasEnumerationFailed = result != 0;
            }
            return names;
        }

        // Read the current proxy setting for one connection (null = LAN).
        public static ProxySetting GetCurrent(string connectionName)
        {
            int optionSize = Marshal.SizeOf(typeof(InternetPerConnOption));
            IntPtr optionsPtr = Marshal.AllocHGlobal(optionSize * 5);
            try
            {
                var options = new InternetPerConnOption[5];
                options[0].dwOption = InternetPerConnFlags;
                options[1].dwOption = InternetPerConnProxyServer;
                options[2].dwOption = InternetPerConnProxyBypass;
                options[3].dwOption = InternetPerConnAutoConfigUrl;
                options[4].dwOption = InternetPerConnAutoDiscoveryFlags;
                for (int i = 0; i < 5; i++)
                {
                    IntPtr p = new IntPtr(optionsPtr.ToInt64() + i * optionSize);
                    Marshal.StructureToPtr(options[i], p, false);
                }
                var list = new InternetPerConnOptionList
                {
                    dwSize = Marshal.SizeOf(typeof(InternetPerConnOptionList)),
                    pszConnection = connectionName == null ? IntPtr.Zero : Marshal.StringToHGlobalAuto(connectionName),
                    dwOptionCount = 5,
                    dwOptionError = 0,
                    pOptions = optionsPtr
                };
                IntPtr listPtr = Marshal.AllocHGlobal(list.dwSize);
                try
                {
                    Marshal.StructureToPtr(list, listPtr, false);
                    int length = list.dwSize;
                    if (!InternetQueryOption(IntPtr.Zero, InternetOptionPerConnectionOption, listPtr, ref length))
                        throw new InvalidOperationException("InternetQueryOption failed (Win32 " + Marshal.GetLastWin32Error() + ")");
                    var result = new ProxySetting();
                    IntPtr serverString = IntPtr.Zero;
                    IntPtr bypassString = IntPtr.Zero;
                    IntPtr autoConfigString = IntPtr.Zero;
                    for (int i = 0; i < 5; i++)
                    {
                        IntPtr p = new IntPtr(optionsPtr.ToInt64() + i * optionSize);
                        var opt = (InternetPerConnOption)Marshal.PtrToStructure(p, typeof(InternetPerConnOption));
                        switch (opt.dwOption)
                        {
                            case InternetPerConnFlags:
                                result.Flags = opt.Value.dwValue;
                                result.Enabled = (opt.Value.dwValue & ProxyTypeProxy) != 0;
                                break;
                            case InternetPerConnProxyServer:
                                serverString = opt.Value.pszValue;
                                result.ProxyServer = serverString != IntPtr.Zero
                                    ? Marshal.PtrToStringAuto(serverString) : string.Empty;
                                break;
                            case InternetPerConnProxyBypass:
                                bypassString = opt.Value.pszValue;
                                result.Bypass = bypassString != IntPtr.Zero
                                    ? Marshal.PtrToStringAuto(bypassString) : string.Empty;
                                break;
                            case InternetPerConnAutoConfigUrl:
                                autoConfigString = opt.Value.pszValue;
                                result.AutoConfigUrl = autoConfigString != IntPtr.Zero
                                    ? Marshal.PtrToStringAuto(autoConfigString) : string.Empty;
                                break;
                            case InternetPerConnAutoDiscoveryFlags:
                                result.AutoDiscoveryFlags = opt.Value.dwValue;
                                break;
                        }
                    }
                    // WinINet allocated these strings; free them.
                    if (serverString != IntPtr.Zero) GlobalFree(serverString);
                    if (bypassString != IntPtr.Zero) GlobalFree(bypassString);
                    if (autoConfigString != IntPtr.Zero) GlobalFree(autoConfigString);
                    return result;
                }
                finally
                {
                    if (list.pszConnection != IntPtr.Zero) Marshal.FreeHGlobal(list.pszConnection);
                    Marshal.FreeHGlobal(listPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(optionsPtr);
            }
        }

        // Apply a setting to one connection (null = LAN). Returns false
        // (with the Win32 error) instead of throwing, so the caller can
        // report a partial failure per connection.
        public static bool TrySet(string connectionName, ProxySetting setting, out int win32Error)
        {
            win32Error = 0;
            int optionSize = Marshal.SizeOf(typeof(InternetPerConnOption));
            IntPtr optionsPtr = Marshal.AllocHGlobal(optionSize * 5);
            IntPtr serverPtr = IntPtr.Zero;
            IntPtr bypassPtr = IntPtr.Zero;
            IntPtr autoConfigPtr = IntPtr.Zero;
            try
            {
                serverPtr = Marshal.StringToHGlobalAuto(setting.ProxyServer ?? string.Empty);
                bypassPtr = Marshal.StringToHGlobalAuto(setting.Bypass ?? string.Empty);
                autoConfigPtr = Marshal.StringToHGlobalAuto(setting.AutoConfigUrl ?? string.Empty);
                var options = new InternetPerConnOption[5];
                options[0].dwOption = InternetPerConnFlags;
                options[0].Value.dwValue = setting.Flags != 0 ? setting.Flags
                    : (setting.Enabled ? ProxyTypeProxy : ProxyTypeDirect);
                options[1].dwOption = InternetPerConnProxyServer;
                options[1].Value.pszValue = serverPtr;
                options[2].dwOption = InternetPerConnProxyBypass;
                options[2].Value.pszValue = bypassPtr;
                options[3].dwOption = InternetPerConnAutoConfigUrl;
                options[3].Value.pszValue = autoConfigPtr;
                options[4].dwOption = InternetPerConnAutoDiscoveryFlags;
                options[4].Value.dwValue = setting.AutoDiscoveryFlags;
                for (int i = 0; i < 5; i++)
                {
                    IntPtr p = new IntPtr(optionsPtr.ToInt64() + i * optionSize);
                    Marshal.StructureToPtr(options[i], p, false);
                }
                var list = new InternetPerConnOptionList
                {
                    dwSize = Marshal.SizeOf(typeof(InternetPerConnOptionList)),
                    pszConnection = connectionName == null ? IntPtr.Zero : Marshal.StringToHGlobalAuto(connectionName),
                    dwOptionCount = 5,
                    dwOptionError = 0,
                    pOptions = optionsPtr
                };
                IntPtr listPtr = Marshal.AllocHGlobal(list.dwSize);
                try
                {
                    Marshal.StructureToPtr(list, listPtr, false);
                    if (!InternetSetOption(IntPtr.Zero, InternetOptionPerConnectionOption, listPtr, list.dwSize))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }
                finally
                {
                    if (list.pszConnection != IntPtr.Zero) Marshal.FreeHGlobal(list.pszConnection);
                    Marshal.FreeHGlobal(listPtr);
                }
                // Notify the system the settings changed.
                InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
                return true;
            }
            finally
            {
                if (serverPtr != IntPtr.Zero) Marshal.FreeHGlobal(serverPtr);
                if (bypassPtr != IntPtr.Zero) Marshal.FreeHGlobal(bypassPtr);
                if (autoConfigPtr != IntPtr.Zero) Marshal.FreeHGlobal(autoConfigPtr);
                Marshal.FreeHGlobal(optionsPtr);
            }
        }

        // Apply a setting to the LAN entry and every RAS entry. Returns the
        // per-connection results so the caller can report partial failures.
        public static List<KeyValuePair<string, bool>> SetForAllConnections(ProxySetting setting, out bool rasEnumerationFailed)
        {
            var results = new List<KeyValuePair<string, bool>>();
            List<string> names = ConnectionNames(out rasEnumerationFailed);
            foreach (string name in names)
            {
                int error;
                bool ok = TrySet(name, setting, out error);
                results.Add(new KeyValuePair<string, bool>(name ?? "LAN", ok));
            }
            return results;
        }
    }
}
