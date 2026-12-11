using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace UnbarWindows
{
    // Dark theme (1.0.5 gap 1). The palette lives in App.xaml as shared
    // SolidColorBrush resources (AppBackground, SurfaceBrush,
    // SurfaceVariantBrush, SurfaceLowBrush, TextBrush, MutedBrush,
    // OutlineBrush, GreyBrush, DisabledBrush); the XAML and the
    // code-behind reference those resources, never a literal colour.
    // Applying a theme REPLACES each brush resource with a new
    // instance: brushes in the Application resource dictionary are
    // frozen by WPF at load, so mutating the shared brush's Colour
    // throws InvalidOperationException (that was the beta 1 startup
    // crash). XAML therefore references the theme brushes with
    // {DynamicResource} so existing elements repaint when the
    // instance is swapped; code that resolves a brush once must
    // re-resolve it on ThemeChanged. Brand blue #1A5BAA / orange
    // #F7853A are the same in both themes and are never touched here.
    //
    // Palettes (preview Space tokens):
    //   Light: bg #F2F6FB, surface #FFFFFF, surface-var #E9F0F8,
    //          surface-low #F6F9FD, text #172338, muted #5B6B82,
    //          outline #DCE5F0, disabled #E9F0F8.
    //   Dark:  bg #101722, surface #18212E, surface-var #202B3A,
    //          surface-low #141C28, text #E3EAF3, muted #8FA0B6,
    //          outline #273345, disabled #2A3646.
    //   Grey #8A94A6 (the disconnected pill / unselected marks) is the
    //   same in both themes: a mid grey that reads on light and dark.
    //
    // "system" follows Windows: AppsUseLightTheme = 0 means dark.
    // The shell re-checks on a system theme change (see App.xaml.cs).
    public static class ThemeManager
    {
        public static event EventHandler ThemeChanged;

        // The palette currently applied (also used by the tray menu,
        // which is WinForms and cannot read WPF resources).
        public static Color AppBackground { get; private set; }
        public static Color Surface { get; private set; }
        public static Color SurfaceVariant { get; private set; }
        public static Color SurfaceLow { get; private set; }
        public static Color Text { get; private set; }
        public static Color Muted { get; private set; }
        public static Color Outline { get; private set; }
        public static Color Disabled { get; private set; }
        public static bool IsDark { get; private set; }

        private const string LightThemeKey = "AppsUseLightTheme";

        // Apply a stored theme setting: "system" | "light" | "dark".
        // Unknown / empty values behave like "system" (the stored
        // default). Safe to call before any window exists.
        public static void Apply(string theme)
        {
            bool dark = ResolveDark(theme);
            IsDark = dark;
            if (dark)
            {
                AppBackground = ColorFrom("#101722");
                Surface = ColorFrom("#18212E");
                SurfaceVariant = ColorFrom("#202B3A");
                SurfaceLow = ColorFrom("#141C28");
                Text = ColorFrom("#E3EAF3");
                Muted = ColorFrom("#8FA0B6");
                Outline = ColorFrom("#273345");
                Disabled = ColorFrom("#2A3646");
            }
            else
            {
                AppBackground = ColorFrom("#F2F6FB");
                Surface = ColorFrom("#FFFFFF");
                SurfaceVariant = ColorFrom("#E9F0F8");
                SurfaceLow = ColorFrom("#F6F9FD");
                Text = ColorFrom("#172338");
                Muted = ColorFrom("#5B6B82");
                Outline = ColorFrom("#DCE5F0");
                Disabled = ColorFrom("#E9F0F8");
            }

            Application app = Application.Current;
            if (app != null)
            {
                SetBrush(app.Resources, "AppBackground", AppBackground);
                SetBrush(app.Resources, "SurfaceBrush", Surface);
                SetBrush(app.Resources, "SurfaceVariantBrush", SurfaceVariant);
                SetBrush(app.Resources, "SurfaceLowBrush", SurfaceLow);
                SetBrush(app.Resources, "PrimaryBrush", ColorFrom(dark ? "#6E9FDB" : "#1A5BAA"));
                SetBrush(app.Resources, "TextBrush", Text);
                SetBrush(app.Resources, "MutedBrush", Muted);
                SetBrush(app.Resources, "OutlineBrush", Outline);
                SetBrush(app.Resources, "DisabledBrush", Disabled);
                // Scrollbar thumb (design proposal 8): blue-grey
                // on both surfaces, darker/lighter on hover.
                SetBrush(app.Resources, "ScrollThumbBrush", ColorFrom(dark ? "#36465C" : "#C3CFDE"));
                SetBrush(app.Resources, "ScrollThumbHoverBrush", ColorFrom(dark ? "#5B6B82" : "#8FA3BC"));
                // GreyBrush is the same colour in both themes; set it
                // once so code that reads it never finds it missing.
                SetBrush(app.Resources, "GreyBrush", ColorFrom("#8A94A6"));
            }

            if (ThemeChanged != null) ThemeChanged(null, EventArgs.Empty);
        }

        // Re-apply the stored setting (used when the Windows theme
        // changes while the setting is "system").
        public static void ReapplyFromSettings()
        {
            string theme = null;
            try
            {
                AppState state = AppState.Current;
                if (state != null && state.Settings != null) theme = state.Settings.Theme;
            }
            catch (Exception)
            {
                theme = null;
            }
            Apply(theme);
        }

        public static bool ResolveDark(string theme)
        {
            if (string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)) return false;
            return IsSystemDark();
        }

        // Windows "Apps use light theme" setting. Missing key / value
        // (Windows 7/8, or a locked-down machine) means light.
        public static bool IsSystemDark()
        {
            try
            {
                object value = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    LightThemeKey, null);
                if (value is int light) return light == 0;
                if (value is string text && int.TryParse(text, out int parsed)) return parsed == 0;
            }
            catch (Exception)
            {
                // A registry we cannot read means "light", not a crash.
            }
            return false;
        }

        private static void SetBrush(ResourceDictionary resources, string key, Color color)
        {
            if (resources == null) return;
            // Replace, never mutate: the App.xaml brushes are frozen
            // (Application resources are sealed at load), so setting
            // .Color on the existing instance throws. Elements using
            // {DynamicResource} pick the new instance up at once.
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }

        private static Color ColorFrom(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
    }
}
