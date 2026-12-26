using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace UnbarWindows
{
    internal enum ScanStepState { Pending, Active, Done }

    // Scan stepper pieces shared by the Home card and Settings:
    // node painting and the sliding segment on line 2. The pages
    // keep their own layout, timers and stage-state rules.
    internal static class ScanStepper
    {
        // Pending = hollow grey ring; active = accent ring with an
        // accent centre dot on a soft accent halo; done = filled
        // accent with a check. Brushes are resource references, so
        // theme and custom colour changes follow.
        public static void PaintNode(Ellipse halo, Ellipse ring, Ellipse dot,
            Path check, ScanStepState state)
        {
            halo.Visibility = state == ScanStepState.Active ? Visibility.Visible : Visibility.Collapsed;
            dot.Visibility = state == ScanStepState.Active ? Visibility.Visible : Visibility.Collapsed;
            check.Visibility = state == ScanStepState.Done ? Visibility.Visible : Visibility.Collapsed;
            switch (state)
            {
                case ScanStepState.Done:
                    ring.Width = 16; ring.Height = 16;
                    ring.SetResourceReference(Shape.FillProperty, "AccentBrush");
                    ring.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
                    ring.StrokeThickness = 2;
                    break;
                case ScanStepState.Active:
                    ring.Width = 13; ring.Height = 13;
                    ring.SetResourceReference(Shape.FillProperty, "SurfaceBrush");
                    ring.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
                    ring.StrokeThickness = 2.5;
                    break;
                default:
                    ring.Width = 16; ring.Height = 16;
                    ring.SetResourceReference(Shape.FillProperty, "SurfaceBrush");
                    ring.SetResourceReference(Shape.StrokeProperty, "SurfaceVariantBrush");
                    ring.StrokeThickness = 2;
                    break;
            }
        }

        // A soft accent segment, 35 % of the line, sliding from
        // the start side to the end every 1.2 s (FlowDirection
        // mirrors it in RTL).
        public static void MoveSlide(FrameworkElement line, FrameworkElement segment,
            TranslateTransform slide, Stopwatch watch)
        {
            double w = line.ActualWidth;
            if (w <= 0) return;
            double len = w * 0.35;
            segment.Width = len;
            double t = (watch.ElapsedMilliseconds % 1200) / 1200.0;
            slide.X = -len + (w + len) * t;
        }
    }

    // Scan labels shared by Home and Settings, so both surfaces
    // word the same scan identically.
    internal static class ScanText
    {
        private static string Num(long value)
        {
            return Strings.FaNum(value.ToString(CultureInfo.InvariantCulture));
        }

        public static string RunningOver(bool tcp)
        {
            return Strings.F("scan_running_over", "v", tcp ? "UDP + TCP" : "UDP");
        }

        public static string Stage1Counts(long tested, long total, long responding)
        {
            return (total > 0
                    ? Strings.F("st_scanned", "x", Num(tested), "y", Num(total)) + " · "
                    : string.Empty) +
                Strings.F("st_responding", "n", Num(responding));
        }

        public static string Verified(long count)
        {
            return Strings.F("st_verified", "n", Num(count));
        }

        // Saved is the best-24 pool, never the whole verified
        // count; cap here too so no surface can show 1641 again.
        public static string Saved(long count)
        {
            long capped = Math.Max(0, Math.Min(count, ResolverLists.SeedCount));
            return Strings.F("st_saved", "n", Num(capped));
        }

        public static double Fraction(long tested, long total, bool completed)
        {
            return completed ? 1.0
                : total > 0 ? Math.Max(0.0, Math.Min(1.0, (double)tested / total))
                : 0.0;
        }

        // "1. DNS + RTT screening — Scanned: x / y · Responding: n",
        // then "2.... — Verified: n", then "3.... — Saved: n".
        public static string StageText(ControlApiClient.ScanInfo scan)
        {
            string stage = Strings.Get(scan.Stage <= 1 ? "scan_s1" : scan.Stage == 2 ? "scan_s2" : "scan_s3");
            string counts;
            if (scan.Stage <= 1)
                counts = Stage1Counts(scan.Tested, scan.Total, scan.RespondingResolvers);
            else if (scan.Stage == 2)
                counts = Verified(scan.ScanVerifiedCount);
            else
                counts = Saved(scan.SavedCount > 0
                    ? scan.SavedCount : scan.ScanVerifiedCount);
            return stage + " — " + counts;
        }

        // The one Scan / Stop button: accent Scan pill, tinted
        // Stop while running. Settings uses the long label.
        public static void PaintScanButton(Button button, bool running,
            bool enabled, bool longLabel)
        {
            button.Content = Strings.Get(running ? "scan_stop"
                : longLabel ? "scan_btn_long" : "scan_btn");
            button.Style = (Style)button.FindResource(
                running ? "ScanStopButton" : "ScanPillButton");
            button.IsEnabled = enabled;
        }

        // While running, the transport chips give way to the
        // "scanning over UDP / UDP + TCP" line.
        public static void PaintScanOver(Button udpChip, Button udpTcpChip,
            TextBlock overText, bool running, bool tcp)
        {
            udpChip.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
            udpTcpChip.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
            overText.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            if (running) overText.Text = RunningOver(tcp);
        }
    }
}
