using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace UnbarWindows
{
    // Uniform spring press feedback (Android 1.1.0, Hamed
    // 2026-12-28): chips, switches and buttons shrink to 0.95
    // while pressed and spring back; chevron / icon-only controls
    // to 0.85; plain texts never scale (only ButtonBase controls
    // are handled, and a row button whose content is text rows is
    // left alone via Tag="noscale" where needed). One handler for
    // the whole app so the feel is identical everywhere; the
    // templates keep no press opacity of their own for these
    // controls beyond hover/disabled.
    public static class PressScale
    {
        private static bool _installed;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            EventManager.RegisterClassHandler(typeof(ButtonBase),
                UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler(OnDown), true);
            EventManager.RegisterClassHandler(typeof(ButtonBase),
                UIElement.PreviewMouseLeftButtonUpEvent,
                new MouseButtonEventHandler(OnUp), true);
            EventManager.RegisterClassHandler(typeof(ButtonBase),
                UIElement.MouseLeaveEvent,
                new MouseEventHandler(OnLeave), true);
            EventManager.RegisterClassHandler(typeof(ButtonBase),
                UIElement.PreviewKeyDownEvent,
                new KeyEventHandler(OnKeyDown), true);
            EventManager.RegisterClassHandler(typeof(ButtonBase),
                UIElement.PreviewKeyUpEvent,
                new KeyEventHandler(OnKeyUp), true);
        }

        // Row/nav/mode controls carry text rows: texts never
        // scale, so these styles are left alone (the mode
        // segment scales only its background in its template).
        private static readonly string[] NoScaleStyles =
        {
            "ListRowButton", "LinkRowButton", "NavButton",
            "ModeSegmentButton", "ScrollTrackButton"
        };

        private static bool Skip(ButtonBase button)
        {
            if (button == null || !button.IsEnabled) return true;
            string tag = button.Tag as string;
            if (string.Equals(tag, "noscale", StringComparison.Ordinal))
                return true;
            if (button.Style != null && Application.Current != null)
            {
                foreach (string key in NoScaleStyles)
                {
                    object style = Application.Current.TryFindResource(key);
                    if (style != null && ReferenceEquals(button.Style, style))
                        return true;
                }
            }
            return false;
        }

        private static double Target(ButtonBase button)
        {
            string tag = button.Tag as string;
            if (string.Equals(tag, "chevron", StringComparison.Ordinal) ||
                string.Equals(tag, "icon", StringComparison.Ordinal))
                return 0.85;
            // Icon-only square buttons (copy, server actions).
            if (button.ActualWidth > 0 && button.ActualWidth <= 44 &&
                button.ActualHeight > 0 && button.ActualHeight <= 44 &&
                (!(button.Content is string) ||
                 ((string)button.Content).Length <= 2))
                return 0.85;
            return 0.95;
        }

        private static ScaleTransform TransformOf(ButtonBase button)
        {
            var existing = button.RenderTransform as ScaleTransform;
            if (existing != null) return existing;
            // Never replace another transform (mode segments scale
            // their background in the template instead).
            if (button.RenderTransform != null &&
                button.RenderTransform != Transform.Identity)
                return null;
            var transform = new ScaleTransform(1, 1);
            button.RenderTransformOrigin = new Point(0.5, 0.5);
            button.RenderTransform = transform;
            return transform;
        }

        private static void Animate(ButtonBase button, double to, bool springBack)
        {
            ScaleTransform transform = TransformOf(button);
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

        private static void OnDown(object sender, MouseButtonEventArgs e)
        {
            var button = sender as ButtonBase;
            if (!Skip(button)) Animate(button, Target(button), false);
        }

        private static void OnUp(object sender, MouseButtonEventArgs e)
        {
            var button = sender as ButtonBase;
            if (button != null) Animate(button, 1, true);
        }

        private static void OnLeave(object sender, MouseEventArgs e)
        {
            var button = sender as ButtonBase;
            if (button != null && Mouse.LeftButton != MouseButtonState.Pressed)
                Animate(button, 1, true);
        }

        private static void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Space && e.Key != Key.Enter) return;
            var button = sender as ButtonBase;
            if (!Skip(button)) Animate(button, Target(button), false);
        }

        private static void OnKeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Space && e.Key != Key.Enter) return;
            var button = sender as ButtonBase;
            if (button != null) Animate(button, 1, true);
        }
    }
}
