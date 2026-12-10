using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace UnbarWindows
{
    // Owns the real Windows startup entry for Unbar: a value named
    // "Unbar" under HKCU\Software\Microsoft\Windows\CurrentVersion\Run
    // pointing at this app's exe. The Settings toggle reads the REAL
    // state (IsEnabled), not the stored preference — if the entry was
    // removed externally, the toggle shows OFF.
    //
    // Rules:
    // - Enable() refuses to create an entry for an exe that does not
    //   exist, or that runs from the temp folder (a temp copy is
    //   cleaned up by Windows, so the entry would point at nothing).
    //   Any other location (Downloads, a portable folder, an install
    //   folder) is fine: the entry points at the real exe path.
    // - IsEnabled() is true only when the value exists AND points at
    //   this exact exe. A value pointing elsewhere (or at a missing
    //   file) counts as OFF. IsEnabled() never throws.
    // - Enable()/Disable() throw InvalidOperationException with a
    //   user-safe message when the registry refuses the change; the
    //   caller reverts the toggle and shows the failure note.
    public static class AutostartManager
    {
        public const string ValueName = "Unbar";

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool IsEnabled()
        {
            try
            {
                string exePath = CurrentExePath();
                if (string.IsNullOrEmpty(exePath)) return false;
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    string value = key.GetValue(ValueName) as string;
                    if (string.IsNullOrWhiteSpace(value)) return false;
                    string target = TargetFromValue(value);
                    if (string.IsNullOrEmpty(target)) return false;
                    return string.Equals(
                        Path.GetFullPath(target).TrimEnd('\\'),
                        Path.GetFullPath(exePath).TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void Enable()
        {
            string exePath = CurrentExePath();
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                throw new InvalidOperationException("Cannot find the Unbar exe to start with Windows.");
            string temp = Path.GetTempPath();
            if (!string.IsNullOrEmpty(temp) &&
                Path.GetFullPath(exePath).StartsWith(Path.GetFullPath(temp), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unbar is running from a temporary folder; move it somewhere permanent first.");
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (key == null)
                        throw new InvalidOperationException("Could not open the Windows startup registry key.");
                    key.SetValue(ValueName, "\"" + exePath + "\"", RegistryValueKind.String);
                }
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Could not create the Windows startup entry: " + ex.Message, ex);
            }
        }

        public static void Disable()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return;
                    if (key.GetValue(ValueName) != null)
                        key.DeleteValue(ValueName, false);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Could not remove the Windows startup entry: " + ex.Message, ex);
            }
        }

        // The exe that is actually running: the entry assembly's
        // location, falling back to the current process image.
        private static string CurrentExePath()
        {
            try
            {
                Assembly entry = Assembly.GetEntryAssembly();
                if (entry != null && !string.IsNullOrEmpty(entry.Location))
                    return entry.Location;
            }
            catch (Exception)
            {
                // Fall through to the process image.
            }
            try
            {
                Process process = Process.GetCurrentProcess();
                if (process != null && process.MainModule != null)
                    return process.MainModule.FileName;
            }
            catch (Exception)
            {
                // No usable path.
            }
            return null;
        }

        // A Run value is a command line: "\"C:\path\Unbar.exe\"" or
        // "C:\path\Unbar.exe" (plus optional arguments we never add).
        // Take the first quoted (or first whitespace-delimited) token.
        private static string TargetFromValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string v = value.Trim();
            if (v.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = v.IndexOf('"', 1);
                if (end <= 1) return null;
                return v.Substring(1, end - 1);
            }
            int space = v.IndexOfAny(new[] { ' ', '\t' });
            return space < 0 ? v : v.Substring(0, space);
        }
    }
}
