using System;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows
{
    // Selected-chip painting, shared by every page and dialog:
    // selected is a solid fill with white-or-black on-colour text,
    // unselected is transparent with an outline border and theme
    // text. Resource references, so a custom-colour / theme change
    // repaints every chip live.
    //
    // The fill is the caller's choice and follows the main/accent
    // matrix: accent for ordinary option chips, main (PrimaryBrush)
    // for the UDP transport chip, the Unbar colours chip and the
    // System/Auto chips; manual values stay accent. Servers'
    // Fastest / Auto switch chips are main too, but keep their
    // checkmark (stripCheck: false); everywhere else selection
    // shows by colour alone, so the label (and chip width) never
    // changes and any stale check is stripped.
    internal static class ChipPaint
    {
        public static void Accent(Button chip, bool selected, bool stripCheck = true)
        {
            Paint(chip, selected, "AccentBrush", "OnAccentBrush", stripCheck);
        }

        public static void Primary(Button chip, bool selected, bool stripCheck = true)
        {
            Paint(chip, selected, "PrimaryBrush", "OnPrimaryBrush", stripCheck);
        }

        // Transport segment: UDP is main, UDP + TCP is accent.
        public static void Transport(Button chip, bool selected, bool udp)
        {
            if (udp) Primary(chip, selected);
            else Accent(chip, selected);
        }

        private static void Paint(Button chip, bool selected,
            string fillKey, string onFillKey, bool stripCheck)
        {
            if (chip == null) return;
            System.Windows.Automation.AutomationProperties.SetItemStatus(chip,
                selected ? Strings.Get("a11y_selected")
                         : Strings.Get("a11y_not_selected"));
            if (selected)
            {
                chip.SetResourceReference(Control.BackgroundProperty, fillKey);
                chip.SetResourceReference(Control.BorderBrushProperty, fillKey);
                chip.SetResourceReference(Control.ForegroundProperty, onFillKey);
            }
            else
            {
                chip.Background = Brushes.Transparent;
                chip.SetResourceReference(Control.BorderBrushProperty, "OutlineBrush");
                chip.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            }
            if (!stripCheck) return;
            string label = chip.Content as string ?? string.Empty;
            if (label.StartsWith("✓ ", StringComparison.Ordinal))
                chip.Content = label.Substring(2);
        }
    }
}
