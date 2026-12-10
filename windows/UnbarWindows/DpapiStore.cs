using System;
using System.Security.Cryptography;
using System.Text;

namespace UnbarWindows
{
    // DPAPI storage for the proxy password (review doc decision 13: the
    // shared proxy password is user-chosen, persistent, and DPAPI-stored).
    // CurrentUser scope: only this Windows user can decrypt it. The
    // encrypted blob is base64 text so it can live in settings.json.
    // The clear-text password is never written to a file or a log.
    public static class DpapiStore
    {
        public static string Protect(string clearText)
        {
            if (clearText == null) throw new ArgumentNullException(nameof(clearText));
            byte[] plain = Encoding.UTF8.GetBytes(clearText);
            byte[] cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(cipher);
        }

        public static string Unprotect(string protectedBase64)
        {
            if (string.IsNullOrEmpty(protectedBase64)) return string.Empty;
            byte[] cipher = Convert.FromBase64String(protectedBase64);
            byte[] plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
    }
}
