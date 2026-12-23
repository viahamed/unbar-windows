using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace UnbarWindows
{
    // Read-only check of the tg:// protocol handler against the
    // Telegram Desktop processes that are actually running.
    //
    // The failure this guards: Windows points tg:// at a different
    // Telegram install/profile than the one the user is signed in
    // to, so the proxy link opens a fresh logged-out Telegram
    // window and looks like the proxy details are wrong (manual
    // entry in the signed-in instance works). When the running
    // Telegram.exe path differs from the registered handler's exe
    // path, the UI warns and offers a choice instead of silently
    // opening the wrong instance.
    //
    // This never writes the registry, never touches Telegram's
    // tdata, and never logs or shows a filesystem path (paths can
    // carry the Windows username).
    public static class TelegramHandler
    {
        public sealed class CheckResult
        {
            // A Telegram.exe process is running.
            public bool TelegramRunning { get; set; }
            // The registered tg:// handler exe could be read.
            public bool HandlerKnown { get; set; }
            // A running Telegram.exe is a different file than the
            // registered handler's exe.
            public bool Mismatch { get; set; }
        }

        public static CheckResult Check()
        {
            var result = new CheckResult();
            string handlerExe = RegisteredHandlerExe();
            result.HandlerKnown = !string.IsNullOrEmpty(handlerExe);

            List<string> running = RunningTelegramExes();
            result.TelegramRunning = running.Count > 0;
            if (result.HandlerKnown)
            {
                foreach (string exe in running)
                {
                    if (!PathsEqual(exe, handlerExe))
                        result.Mismatch = true;
                }
            }
            return result;
        }

        private static bool PathsEqual(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a), Path.GetFullPath(b),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static List<string> RunningTelegramExes()
        {
            var exes = new List<string>();
            Process[] processes;
            try { processes = Process.GetProcessesByName("Telegram"); }
            catch (Exception) { return exes; }
            foreach (Process process in processes)
            {
                try
                {
                    string path = process.MainModule != null
                        ? process.MainModule.FileName
                        : null;
                    if (!string.IsNullOrEmpty(path) &&
                        !exes.Exists(e => PathsEqual(e, path)))
                        exes.Add(path);
                }
                catch (Exception)
                {
                    // Access denied / process exited mid-check:
                    // that instance simply cannot be compared.
                }
                finally
                {
                    process.Dispose();
                }
            }
            return exes;
        }

        // The exe the tg:// handler will launch, from the
        // per-user UserChoice ProgId when present, else the
        // Classes registration. Read-only; null when unknown.
        private static string RegisteredHandlerExe()
        {
            try
            {
                string progId = null;
                using (RegistryKey choice = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\tg\UserChoice"))
                {
                    if (choice != null)
                        progId = choice.GetValue("ProgId") as string;
                }
                string command = null;
                if (!string.IsNullOrWhiteSpace(progId))
                    command = ReadShellOpenCommand(
                        Registry.ClassesRoot, progId.Trim());
                if (string.IsNullOrWhiteSpace(command))
                    command = ReadShellOpenCommand(
                        Registry.CurrentUser, @"Software\Classes\tg");
                if (string.IsNullOrWhiteSpace(command))
                    command = ReadShellOpenCommand(
                        Registry.ClassesRoot, "tg");
                return ExeFromCommand(command);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ReadShellOpenCommand(RegistryKey root, string basePath)
        {
            try
            {
                using (RegistryKey key = root.OpenSubKey(
                    basePath + @"\shell\open\command"))
                {
                    return key != null ? key.GetValue(null) as string : null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Parses the exe path out of a shell open command such as
        //   "C:\...\Telegram.exe" -- "%1"
        // or an unquoted path ending in .exe. Environment
        // variables are expanded; the result is compared, never
        // displayed or logged.
        private static string ExeFromCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            string text = Environment.ExpandEnvironmentVariables(command.Trim());
            string exe;
            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = text.IndexOf('"', 1);
                if (end <= 1) return null;
                exe = text.Substring(1, end - 1);
            }
            else
            {
                int exeEnd = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeEnd < 0) return null;
                exe = text.Substring(0, exeEnd + 4);
            }
            exe = exe.Trim();
            return exe.Length > 0 ? exe : null;
        }
    }
}
