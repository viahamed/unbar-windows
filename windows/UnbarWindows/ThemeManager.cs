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
    // re-resolve it on ThemeChanged. In the main theme the only
    // blue is the logo blue #1A5BAA and the only orange is the
    // logo orange #F7853A, in light and dark alike (Android
    // 1.1.1): no lighter/darker or alpha-tint variants. The
    // custom accent is
    // exactly as picked in both themes (ColorPalette).
    //
    // Palettes (preview tokens):
    // Light: bg #F2F6FB, surface #FFFFFF, surface-var #E9F0F8,
    // surface-low #F6F9FD, text #172338, muted #5B6B82,
    // outline #DCE5F0, disabled #E9F0F8.
    // Dark: bg #101722, surface #18212E, surface-var #202B3A,
    // surface-low #141C28, text #E3EAF3, muted #8FA0B6,
    // outline #273345, disabled #2A3646.
    // Grey #8A94A6 (the disconnected pill / unselected marks) is the
    // same in both themes: a mid grey that reads on light and dark.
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
        // High contrast (Android 1.1.1): always light, white
        // surfaces, pure black text/outlines, custom colours ignored.
        public static bool IsHighContrast { get; private set; }

        private const string LightThemeKey = "AppsUseLightTheme";

        // Apply a stored theme setting: "system" | "light" | "dark".
        // Unknown / empty values behave like "system" (the stored
        // default). Safe to call before any window exists.
        public static void Apply(string theme)
        {
            bool hc = string.Equals(theme, "high-contrast", StringComparison.OrdinalIgnoreCase)
                || string.Equals(theme, "HIGH_CONTRAST", StringComparison.OrdinalIgnoreCase);
            IsHighContrast = hc;
            bool dark = !hc && ResolveDark(theme);
            IsDark = dark;
            if (hc)
            {
                AppBackground = ColorFrom("#FFFFFF");
                Surface = ColorFrom("#FFFFFF");
                SurfaceVariant = ColorFrom("#EBEBEB");
                SurfaceLow = ColorFrom("#FFFFFF");
                Text = ColorFrom("#000000");
                Muted = ColorFrom("#000000");
                Outline = ColorFrom("#000000");
                Disabled = ColorFrom("#EBEBEB");
            }
            else if (dark)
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
                Color primary = ColorPalette.DefaultMain;
                SetBrush(app.Resources, "PrimaryBrush", primary);
                // On-colours are white or black only, defaults
                // included: white on the logo blue in both themes;
                // custom colours below.
                SetBrush(app.Resources, "OnPrimaryBrush", ColorPalette.ReadableOn(primary));
                SetBrush(app.Resources, "TextBrush", Text);
                SetBrush(app.Resources, "MutedBrush", Muted);
                SetBrush(app.Resources, "OutlineBrush", Outline);
                SetBrush(app.Resources, "DisabledBrush", Disabled);
                // Scrollbar thumb: blue-grey
                // on both surfaces, darker/lighter on hover.
                SetBrush(app.Resources, "ScrollThumbBrush", ColorFrom(IsHighContrast ? "#767676" : dark ? "#36465C" : "#C3CFDE"));
                SetBrush(app.Resources, "ScrollThumbHoverBrush", ColorFrom(IsHighContrast ? "#000000" : dark ? "#5B6B82" : "#8FA3BC"));
                // GreyBrush is the same colour in both themes; set it
                // once so code that reads it never finds it missing.
                SetBrush(app.Resources, "GreyBrush", ColorFrom(IsHighContrast ? "#767676" : "#8A94A6"));
                // Switch off track/border (Android UnbarSwitch).
                SetBrush(app.Resources, "SwitchOffTrackBrush", ColorFrom(IsHighContrast ? "#767676" : dark ? "#2B3646" : "#E3E7EA"));
                SetBrush(app.Resources, "SwitchOffBorderBrush", ColorFrom(IsHighContrast ? "#000000" : dark ? "#465469" : "#C9D2DA"));
                // Brand colours: Unbar's blue/orange or the user's
                // own pair (ColorPalette, Android).
                ColorPalette.ApplyTo(app.Resources, dark);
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
            if (string.Equals(theme, "high-contrast", StringComparison.OrdinalIgnoreCase)) return false;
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

        internal static void SetBrush(ResourceDictionary resources, string key, Color color)
        {
            if (resources == null) return;
            // Replace, never mutate: the App.xaml brushes are frozen
            // (Application resources are sealed at load), so setting
            //.Color on the existing instance throws. Elements using
            // {DynamicResource} pick the new instance up at once.
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }

        internal static Color ColorFrom(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
    }

    // Colours (Android ColorsSection / UnbarPalette): Unbar (the
    // brand blue and orange) or Custom, where the user picks the main
    // and the accent colour freely. One pick serves both themes and is
    // used exactly as picked; text on filled controls turns white or
    // black by itself (readableOn), and Settings warns when a pick
    // is hard to read on the cards (contrast below 3:1). Main replaces
    // BrandBlue / PrimaryBrush, accent replaces
    // BrandOrange; the two icon layers (IconPrimaryBrush /
    // IconAccentBrush, Android BrandVector) follow the same pair.
    public static class ColorPalette
    {
        // The only main-theme blue/orange (Android 1.1.1): the
        // logo colours, identical in light and dark.
        public static readonly Color DefaultMain = Color.FromRgb(0x1A, 0x5B, 0xAA);
        public static readonly Color DefaultAccent = Color.FromRgb(0xF7, 0x85, 0x3A);

        private static AppSettings CurrentSettings()
        {
            try
            {
                AppState state = AppState.Current;
                return state == null ? null : state.Settings;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static bool IsCustom
        {
            get
            {
                // High contrast ignores custom colours (the picked
                // pair is kept for the other themes).
                if (ThemeManager.IsHighContrast) return false;
                AppSettings s = CurrentSettings();
                return s != null && string.Equals(s.ColorMode, "custom", StringComparison.OrdinalIgnoreCase);
            }
        }

        // The picked pair (kept while Unbar is selected, so choosing
        // Custom again brings it back); the brand pair when none.
        public static Color PickedMain
        {
            get { AppSettings s = CurrentSettings(); return Parse(s == null ? null : s.ColorMain, DefaultMain); }
        }

        public static Color PickedAccent
        {
            get { AppSettings s = CurrentSettings(); return Parse(s == null ? null : s.ColorAccent, DefaultAccent); }
        }

        public static Color Main { get { return IsCustom ? PickedMain : DefaultMain; } }
        public static Color Accent { get { return IsCustom ? PickedAccent : DefaultAccent; } }

        internal static void ApplyTo(ResourceDictionary resources, bool dark)
        {
            if (resources == null) return;
            // The default accent is the logo orange #F7853A in
            // both themes; a custom accent is used exactly as picked
            // in both themes. Its on-colour is white or black
            // only (black on the default orange). The icon
            // primary layer follows the main colour (the logo
            // blue in both themes by default).
            Color accent = IsCustom ? PickedAccent : DefaultAccent;
            // High contrast: orange is a fill only, never a
            // foreground; the accent role itself is black with
            // white content (Android highContrastColors).
            Color accentRole = ThemeManager.IsHighContrast ? Colors.Black : accent;
            Color onAccent = ReadableOn(accent);
            Color iconPrimary = IsCustom ? PickedMain : DefaultMain;
            if (!IsCustom)
            {
                ThemeManager.SetBrush(resources, "BrandBlue", DefaultMain);
            }
            else
            {
                Color main = PickedMain;
                ThemeManager.SetBrush(resources, "BrandBlue", main);
                ThemeManager.SetBrush(resources, "PrimaryBrush", main);
                ThemeManager.SetBrush(resources, "OnPrimaryBrush", ReadableOn(main));
            }
            ThemeManager.SetBrush(resources, "BrandOrange", accent);
            ThemeManager.SetBrush(resources, "AccentBrush", accentRole);
            ThemeManager.SetBrush(resources, "IconPrimaryBrush", iconPrimary);
            ThemeManager.SetBrush(resources, "IconAccentBrush",
                ThemeManager.IsHighContrast ? Colors.Black : accent);
            ThemeManager.SetBrush(resources, "OnAccentBrush", ThemeManager.IsHighContrast ? Colors.White : onAccent);
            resources["WarningIconBrush"] = BuildWarningIcon(iconPrimary, accentRole, AlignmentX.Left);
            resources["WarningIconBrushRtl"] = BuildWarningIcon(iconPrimary, accentRole, AlignmentX.Right);
        }

        // Two-layer warning icon (Android ic_warning): primary
        // outline, accent exclamation. Rebuilt here because a
        // DrawingBrush in App.xaml cannot follow DynamicResource
        // colour swaps; WarningText references it dynamically.
        private static DrawingBrush BuildWarningIcon(Color primary, Color accent, AlignmentX alignment)
        {
            var outline = new GeometryDrawing
            {
                Geometry = Geometry.Parse(
                    "M12,3.8 L21,19.4 C21.35,20.05 20.88,20.8 20.14,20.8 " +
                    "L3.86,20.8 C3.12,20.8 2.65,20.05 3,19.4 Z"),
                Pen = new Pen(new SolidColorBrush(primary), 1.8)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                }
            };
            var stem = new GeometryDrawing
            {
                Geometry = Geometry.Parse("M12,9.6 L12,14.6"),
                Pen = new Pen(new SolidColorBrush(accent), 2.2)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                }
            };
            var dot = new GeometryDrawing
            {
                Geometry = new EllipseGeometry(new Point(12, 17.6), 1.25, 1.25),
                Brush = new SolidColorBrush(accent)
            };
            var group = new DrawingGroup { Transform = new ScaleTransform(0.75, 0.75) };
            group.Children.Add(outline);
            group.Children.Add(stem);
            group.Children.Add(dot);
            var brush = new DrawingBrush(group)
            {
                Stretch = Stretch.None,
                AlignmentX = alignment,
                AlignmentY = AlignmentY.Top
            };
            brush.Freeze();
            return brush;
        }

        // White or black only, whichever has the higher WCAG
        // contrast on the fill (defaults and custom colours
        // alike). The two contrasts are exactly equal when
        // (L + 0.05)^2 = 1.05 * 0.05, i.e. at relative luminance
        // L = sqrt - 0.05 = 0.1791287847...; black reads
        // better above it, white at or below it.
        private const double WhiteBlackEqualityLuminance = 0.17912878474779198;

        public static Color ReadableOn(Color bg)
        {
            return Luminance(bg) > WhiteBlackEqualityLuminance
                ? Colors.Black : Colors.White;
        }

        // WCAG contrast ratio, 1 to 21.
        public static double Contrast(Color fg, Color bg)
        {
            double a = Luminance(fg) + 0.05;
            double b = Luminance(bg) + 0.05;
            return a > b ? a / b : b / a;
        }

        public static double Luminance(Color c)
        {
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }

        private static double Channel(byte v)
        {
            double c = v / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        public static Color Parse(string hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            try
            {
                object o = ColorConverter.ConvertFromString(hex.Trim());
                if (o is Color c) return Color.FromRgb(c.R, c.G, c.B);
            }
            catch (Exception) { }
            return fallback;
        }

        public static string ToHex(Color c)
        {
            return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        // HSL <-> RGB for the free picker (hue 0..360, s/l 0..1),
        // the same model as Android's ColorUtils.
        public static Color FromHsl(double h, double s, double l)
        {
            h = ((h % 360) + 360) % 360;
            double c = (1 - Math.Abs(2 * l - 1)) * s;
            double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
            double m = l - c / 2;
            double r = 0, g = 0, b = 0;
            if (h < 60) { r = c; g = x; }
            else if (h < 120) { r = x; g = c; }
            else if (h < 180) { g = c; b = x; }
            else if (h < 240) { g = x; b = c; }
            else if (h < 300) { r = x; b = c; }
            else { r = c; b = x; }
            return Color.FromRgb(ToByte(r + m), ToByte(g + m), ToByte(b + m));
        }

        public static void ToHsl(Color color, out double h, out double s, out double l)
        {
            double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double d = max - min;
            l = (max + min) / 2;
            if (d == 0) { h = 0; s = 0; return; }
            s = d / (1 - Math.Abs(2 * l - 1));
            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }

        private static byte ToByte(double v)
        {
            int i = (int)Math.Round(v * 255);
            return (byte)Math.Max(0, Math.Min(255, i));
        }
    }
}
