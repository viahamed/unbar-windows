using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace UnbarWindows
{
    // Psiphon UI shared by Settings and Home (Android 1.1.0):
    // the status-line kind, the neutral country selector chip and
    // the exit-country list (Auto first, name + ISO in a fixed
    // end column, selected Auto neutral / manual country accent,
    // 8px chip, no tick).
    public static class PsiphonUi
    {
        public enum StatusKind
        {
            Connected, Connecting, Retrying, Unavailable, Failed, Stopped
        }

        // Android psiphonStatusKind. pendingMs is measured by the
        // caller from the first pending poll (the Windows status
        // has attempts, no pending duration).
        public static StatusKind Kind(bool tunnelConnected, bool connected,
            bool running, string lastErr, long pendingMs, int pendingAttempts)
        {
            if (!tunnelConnected) return StatusKind.Stopped;
            if (connected) return StatusKind.Connected;
            if (lastErr == "no_candidates" || lastErr == "unreachable")
                return StatusKind.Unavailable;
            if (pendingAttempts >= 5 || pendingMs >= 180000)
                return StatusKind.Failed;
            if (pendingAttempts >= 2 || pendingMs >= 30000 ||
                (!running && !string.IsNullOrEmpty(lastErr)))
                return StatusKind.Retrying;
            return StatusKind.Connecting;
        }

        public static string RegionLabel(string region)
        {
            return string.IsNullOrEmpty(region)
                ? Strings.Get("psiphon_auto")
                : CountryNames.FullName(region);
        }

        // Known usable regions plus the selected one (a selected
        // country is a row even before the full list arrives),
        // sorted. No-usable countries are already hidden by the
        // core's reported list.
        public static List<string> Regions(AppSettings settings)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (settings != null && settings.PsiphonKnownRegions != null)
                foreach (string raw in settings.PsiphonKnownRegions)
                {
                    string r = (raw ?? string.Empty).Trim().ToUpperInvariant();
                    if (r.Length == 2 && seen.Add(r)) result.Add(r);
                }
            string selected = settings == null
                ? string.Empty : settings.PsiphonRegionEffective;
            if (selected.Length == 2 && seen.Add(selected)) result.Add(selected);
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        // The selector chip: neutral surfaceVariant fill in both
        // states (never tinted by the custom main colour), paler
        // with muted text while Psiphon is off. The chevron gives
        // way to a spinner while connecting.
        public static void PaintSelector(Border chip, TextBlock label,
            TextBlock chevron, UIElement spinner, string text,
            bool enabled, bool expanded, bool connecting)
        {
            if (label != null)
            {
                label.Text = text;
                label.SetResourceReference(TextBlock.ForegroundProperty,
                    enabled ? "TextBrush" : "MutedBrush");
                label.Opacity = enabled ? 1.0 : 0.55;
            }
            if (chip != null)
            {
                chip.SetResourceReference(Border.BackgroundProperty,
                    "SurfaceVariantBrush");
                chip.Opacity = enabled ? 1.0 : 0.6;
            }
            if (chevron != null)
            {
                chevron.Text = expanded ? "⌃" : "⌄";
                chevron.Visibility = connecting && enabled
                    ? Visibility.Collapsed : Visibility.Visible;
                chevron.Opacity = enabled ? 1.0 : 0.55;
            }
            if (spinner != null)
                spinner.Visibility = connecting && enabled
                    ? Visibility.Visible : Visibility.Collapsed;
        }

        // Keyboard focus for the opened list: the selected row
        // when there is one, otherwise the first enabled row.
        public static void FocusSelectedOrFirst(StackPanel panel)
        {
            if (panel == null) return;
            Button first = null;
            foreach (UIElement child in panel.Children)
            {
                var row = child as Button;
                if (row == null || !row.IsEnabled) continue;
                if (first == null) first = row;
                if (AutomationProperties.GetItemStatus(row) ==
                    Strings.Get("a11y_selected"))
                {
                    row.Focus();
                    return;
                }
            }
            if (first != null) first.Focus();
        }

        // Fills panel with the Auto row, a divider, the empty-list
        // note when there are no countries yet, then one row per
        // country. onPick receives "" for Auto or the ISO code.
        public static void BuildRegionList(StackPanel panel,
            AppSettings settings, Action<string> onPick)
        {
            if (panel == null) return;
            panel.Children.Clear();
            string selected = settings == null
                ? string.Empty : settings.PsiphonRegionEffective;
            panel.Children.Add(BuildRow(Strings.Get("psiphon_auto"),
                string.Empty, selected.Length == 0, true, onPick));
            panel.Children.Add(Divider());
            List<string> regions = Regions(settings);
            if (regions.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = Strings.Get("psiphon_regions_empty"),
                    FontSize = TypeScale.Small,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 8)
                };
                empty.SetResourceReference(TextBlock.ForegroundProperty,
                    "MutedBrush");
                panel.Children.Add(empty);
                return;
            }
            for (int i = 0; i < regions.Count; i++)
            {
                string code = regions[i];
                panel.Children.Add(BuildRow(CountryNames.FullName(code),
                    code, code == selected, false, onPick));
                if (i < regions.Count - 1) panel.Children.Add(Divider());
            }
        }

        private static Border Divider()
        {
            var divider = new Border { Height = 1 };
            divider.SetResourceReference(Border.BackgroundProperty,
                "OutlineBrush");
            return divider;
        }

        private static Button BuildRow(string name, string code,
            bool selected, bool auto, Action<string> onPick)
        {
            var grid = new Grid { MinHeight = 44 };
            grid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(40) });

            UIElement nameElement;
            Border chip = null;
            if (selected)
            {
                // Selected: 8px chip sized to the name, centred
                // text; Auto neutral, a manual country accent.
                chip = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    MinHeight = 30,
                    Padding = new Thickness(18, 4, 18, 4),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1, 1)
                };
                chip.SetResourceReference(Border.BackgroundProperty,
                    auto ? "SurfaceVariantBrush" : "AccentBrush");
                var chipText = new TextBlock
                {
                    Text = name,
                    FontSize = TypeScale.Body,
                    FontWeight = FontWeights.Bold,
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 190,
                    VerticalAlignment = VerticalAlignment.Center
                };
                chipText.SetResourceReference(TextBlock.ForegroundProperty,
                    auto ? "TextBrush" : "OnAccentBrush");
                chip.Child = chipText;
                nameElement = chip;
            }
            else
            {
                var text = new TextBlock
                {
                    Text = name,
                    FontSize = TypeScale.Body,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                text.SetResourceReference(TextBlock.ForegroundProperty,
                    "TextBrush");
                nameElement = text;
            }
            Grid.SetColumn(nameElement, 0);
            grid.Children.Add(nameElement);

            if (code.Length > 0)
            {
                // Fixed-width end column: every ISO tag at the
                // same x, FA and EN.
                var iso = new TextBlock
                {
                    Text = code,
                    FontSize = TypeScale.Small,
                    TextAlignment = TextAlignment.Right,
                    FlowDirection = FlowDirection.LeftToRight,
                    VerticalAlignment = VerticalAlignment.Center
                };
                iso.SetResourceReference(TextBlock.ForegroundProperty,
                    "MutedBrush");
                Grid.SetColumn(iso, 1);
                grid.Children.Add(iso);
            }

            var row = new Button
            {
                Content = grid,
                Tag = "noscale",
                MinHeight = 44,
                Padding = new Thickness(0, 6, 0, 6),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                FocusVisualStyle = null,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            row.SetResourceReference(Control.BackgroundProperty,
                "SurfaceBrush");
            row.Background = Brushes.Transparent;
            row.BorderThickness = new Thickness(0);
            System.Windows.Automation.AutomationProperties.SetName(row, name);
            A11y.Selected(row, selected);
            string pick = code;
            row.Click += (sender, e) => { if (onPick != null) onPick(pick); };
            if (chip != null)
            {
                // The chip scales on the row press; the text row
                // itself never scales.
                Border pressedChip = chip;
                row.PreviewMouseLeftButtonDown += (sender, e) =>
                    ScaleChip(pressedChip, 0.95, false);
                row.PreviewMouseLeftButtonUp += (sender, e) =>
                    ScaleChip(pressedChip, 1, true);
                row.MouseLeave += (sender, e) =>
                    ScaleChip(pressedChip, 1, true);
            }
            return row;
        }

        private static void ScaleChip(Border chip, double to, bool springBack)
        {
            var transform = chip.RenderTransform as ScaleTransform;
            if (transform == null) return;
            var animation = new DoubleAnimation
            {
                To = to,
                Duration = TimeSpan.FromMilliseconds(springBack ? 260 : 110),
                EasingFunction = springBack
                    ? (IEasingFunction)new ElasticEase
                    {
                        Oscillations = 1,
                        Springiness = 6,
                        EasingMode = EasingMode.EaseOut
                    }
                    : new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        }
    }
}
