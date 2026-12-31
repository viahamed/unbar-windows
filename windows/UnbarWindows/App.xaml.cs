using System;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;

namespace UnbarWindows
{
    // Application entry. Review doc decisions:
    // 18 — single instance (a named mutex); closing the window goes to
    // the tray, real exit is only from the tray menu.
    // 22 — TLS 1.2 on Windows 7 via AppContext switches in the app
    // itself (no Admin, no registry writes); the installer checks
    // KB3140245. Never silently fall back to HTTP or old TLS.
    // S11 — the dirty-flag proxy restore runs at startup, BEFORE
    // anything else, so a crash in the previous run cannot leave
    // the user's internet broken.
    public partial class App : Application
    {
        private static bool _restoreProxyOnly;
        private static Mutex _singleInstanceMutex;
        private static bool _ownsSingleInstanceMutex;

        // Set in OnStartup; the main window shows it in the log.
        public static string StartupProxyRestoreSummary { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Uninstaller mode: restore the system proxy from the
            // dirty-flag file and exit without a window, tray icon
            // or single-instance mutex, so uninstall can then
            // delete every Unbar data folder. Exit code 0 only
            // when the restore completed (or nothing was dirty).
            foreach (string arg in e.Args)
            {
                if (string.Equals(arg, "--restore-system-proxy",
                        StringComparison.OrdinalIgnoreCase))
                {
                    _restoreProxyOnly = true;
                    bool ok;
                    try { ProxyRestoreStore.RestoreIfNeeded(out ok); }
                    catch (Exception) { ok = false; }
                    Shutdown(ok ? 0 : 1);
                    return;
                }
            }

            // Crash handler + log before anything else, so a startup
            // failure is recorded and shown instead of dying silently.
            CrashLog.Install();
            FocusGlow.Install();
            PressScale.Install();

            // Single instance: only one UI (and therefore one core) runs.
            bool createdNew;
            _singleInstanceMutex = new Mutex(true, @"Local\UnbarWindows", out createdNew);
            _ownsSingleInstanceMutex = createdNew;
            if (!createdNew)
            {
                Dialogs.MessageDialog.Show(null, "Unbar",
                    Strings.Get("already_running"), Strings.Get("dialog_ok"));
                Shutdown();
                return;
            }

            // TLS 1.2 first (decision 22): AppContext switches, then the
            // explicit protocol flag. No fallback to HTTP or TLS 1.0/1.1.
            AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false);
            AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            // Crash recovery BEFORE anything else (S11): if the previous
            // run died with the system proxy on, restore the user's
            // previous setting now — but only if the current setting is
            // still exactly what the app set (exact-match rule).
            try
            {
                StartupProxyRestoreSummary = ProxyRestoreStore.RestoreIfNeeded();
            }
            catch (Exception ex)
            {
                StartupProxyRestoreSummary = "proxy restore check failed: " + ex.Message;
            }

            // Theme BEFORE the window is shown: the stored setting
            // (ThemeManager reads the same settings.json the app
            // loads), so the first frame already has the right
            // palette — no light flash on a dark setting. "system"
            // follows Windows; see ThemeManager.
            try
            {
                ThemeManager.Apply(SettingsStore.Load().Theme);
            }
            catch (Exception)
            {
                // Keep the App.xaml default (light) palette. Never
                // retry Apply here: the beta 1 crash was exactly a
                // second Apply inside this catch re-throwing.
            }

            // Re-check when the Windows theme changes (only matters
            // while the setting is "system"; ThemeManager ignores the
            // call otherwise by re-reading the stored setting).
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            base.OnStartup(e);
            // No StartupUri: the window is created here so the
            // uninstaller mode above never creates it.
            new MainWindow().Show();
        }

        private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
            Dispatcher.Invoke(() => ThemeManager.ReapplyFromSettings());
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_restoreProxyOnly) { base.OnExit(e); return; }
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            try { if (AppState.Current.Usage != null) AppState.Current.Usage.Flush(); }
            catch (Exception) { /* exiting anyway */ }
            try { if (AppState.Current.PoolSaver != null) AppState.Current.PoolSaver.Flush(); }
            catch (Exception) { /* exiting anyway */ }
            // Lines still queued for unbar.log (written every 250 ms).
            try { AppState.Current.FlushLog(); }
            catch (Exception) { /* exiting anyway */ }
            if (_singleInstanceMutex != null)
            {
                // Only the owning instance may release; the second
                // instance (which showed "already running") never
                // owned it and ReleaseMutex would throw.
                if (_ownsSingleInstanceMutex)
                {
                    try { _singleInstanceMutex.ReleaseMutex(); }
                    catch (Exception) { /* exiting anyway */ }
                    _ownsSingleInstanceMutex = false;
                }
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
            }
            base.OnExit(e);
        }
    }

    // Converts a button Border's ActualHeight to a CornerRadius of
    // half that height — a true pill with semicircular ends, matching
    // the preview's CSS border-radius:999px (CSS clamps the radius to
    // half the height; WPF Border does not, so CornerRadius=999 drew
    // elliptical arcs and short buttons looked like ovals).
    public sealed class PillRadiusConverter : IValueConverter
    {
        public const double ButtonCornerRadius = 12;

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double height = value is double ? (double)value : 0;
            if (double.IsNaN(height) || height <= 0) return new CornerRadius(0);
            // Buttons are rounded rectangles with 12 px
            // corners, not pills; a button lower than 24 px keeps
            // half its height so the corners never overlap.
            return new CornerRadius(Math.Min(ButtonCornerRadius, height / 2));
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    // Type scale for code-built text: the
    // same fixed steps as the Type11-Type24 tokens in App.xaml,
    // which every XAML FontSize references. Keep the two lists in
    // sync; no other font size may appear anywhere, and text is
    // never scaled by a transform.
    public static class TypeScale
    {
        public const double Caption = 11;
        public const double Small = 12;
        public const double Body = 13;
        public const double BodyLarge = 14;
        public const double Heading = 18;
    }

    // Sidebar navigation selection: the shell
    // marks the current page's nav button with this attached
    // property and the NavButton template paints the orange
    // selection bar at the start edge (NavigationView style) while
    // it is true. Background/foreground are painted by the shell
    // alongside it; the bar itself lives only in the template, so
    // no page or button content has to know about it.
    public static class NavSelection
    {
        public static readonly DependencyProperty IsSelectedProperty =
            DependencyProperty.RegisterAttached(
                "IsSelected", typeof(bool), typeof(NavSelection),
                new PropertyMetadata(false));

        public static bool GetIsSelected(DependencyObject obj)
        {
            return (bool)obj.GetValue(IsSelectedProperty);
        }

        public static void SetIsSelected(DependencyObject obj, bool value)
        {
            obj.SetValue(IsSelectedProperty, value);
        }
    }

    // Keyboard-focus shadow glow (user decision 2026-12-11: option
    // 7's shadow state instead of option 1's focus ring). WPF's
    // IsKeyboardFocused is also true after a mouse click, so it
    // cannot tell Tab navigation from clicking; this tracks the
    // input modality instead. Tab turns the glow on for the newly
    // focused element, a mouse press turns it off, and losing
    // keyboard focus always clears it. Templates trigger on the
    // attached IsGlowing property and paint FocusShadow; the stock
    // dotted focus visual is nulled in every style.
    public static class FocusGlow
    {
        public static readonly DependencyProperty IsGlowingProperty =
            DependencyProperty.RegisterAttached(
                "IsGlowing", typeof(bool), typeof(FocusGlow),
                new PropertyMetadata(false));

        public static bool GetIsGlowing(DependencyObject obj)
        {
            return (bool)obj.GetValue(IsGlowingProperty);
        }

        public static void SetIsGlowing(DependencyObject obj, bool value)
        {
            obj.SetValue(IsGlowingProperty, value);
        }

        private static bool _installed;
        private static bool _keyboardModality;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            EventManager.RegisterClassHandler(typeof(UIElement),
                UIElement.PreviewMouseDownEvent,
                new MouseButtonEventHandler(OnPreviewMouseDown), true);
            EventManager.RegisterClassHandler(typeof(UIElement),
                UIElement.PreviewKeyDownEvent,
                new KeyEventHandler(OnPreviewKeyDown), true);
            EventManager.RegisterClassHandler(typeof(UIElement),
                UIElement.GotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnGotKeyboardFocus), true);
            EventManager.RegisterClassHandler(typeof(UIElement),
                UIElement.LostKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnLostKeyboardFocus), true);
        }

        private static void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            _keyboardModality = false;
            var focused = Keyboard.FocusedElement as UIElement;
            if (focused != null) SetIsGlowing(focused, false);
        }

        private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Tab || e.Key == Key.Up || e.Key == Key.Down
                || e.Key == Key.Left || e.Key == Key.Right
                || e.Key == Key.Space || e.Key == Key.Enter)
            {
                _keyboardModality = true;
                var focused = Keyboard.FocusedElement as UIElement;
                if (focused != null) SetIsGlowing(focused, true);
            }
        }

        private static void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            var element = sender as UIElement;
            if (element != null) SetIsGlowing(element, _keyboardModality);
        }

        private static void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            var element = sender as UIElement;
            if (element != null) SetIsGlowing(element, false);
        }
    }
}
