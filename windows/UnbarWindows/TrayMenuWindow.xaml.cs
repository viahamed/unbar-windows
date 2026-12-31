using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace UnbarWindows
{
    // Model 1 tray menu: a small WPF status card instead of the
    // dry WinForms ContextMenuStrip. It inherits the app theme,
    // custom two-layer logo colours, fonts and accessibility
    // names; MainWindow owns every command and state decision.
    public partial class TrayMenuWindow : Window
    {
        private readonly Action<string> _command;
        private bool _closing;

        public TrayMenuWindow(Action<string> command)
        {
            _command = command;
            InitializeComponent();
            Deactivated += (sender, e) => CloseMenu();
            PreviewKeyDown += OnPreviewKeyDown;
        }

        public void Refresh(string status, bool connected, bool established, bool busy,
            ConnectionMode mode, bool vpnUnavailable)
        {
            FlowDirection = Strings.Direction;
            StatusText.Text = status;
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
                established ? "PrimaryBrush" : "GreyBrush");
            A11y.Name(StatusText, status);

            SetRow(ShowButton, ShowLabel, "tray_show", true);
            SetRow(ConnectButton, ConnectLabel, "tray_connect", !busy && !connected);
            SetRow(DisconnectButton, DisconnectLabel, "tray_disconnect", !busy && connected);
            ModeLabel.Text = Strings.Get("connection_mode");
            A11y.Heading(ModeLabel);
            PaintMode(VpnButton, ConnectionMode.Vpn, mode, !busy && !vpnUnavailable);
            PaintMode(ProxyButton, ConnectionMode.Proxy, mode, !busy);
            SetRow(SettingsButton, SettingsLabel, "nav_settings", true);
            SetRow(GuideButton, GuideLabel, "nav_help", true);
            SetRow(ExitButton, ExitLabel, "tray_exit", true);
        }

        public void FocusFirst()
        {
            Activate();
            ShowButton.Focus();
            Keyboard.Focus(ShowButton);
        }

        public void CloseMenu()
        {
            if (_closing || !IsVisible) return;
            _closing = true;
            try { Close(); }
            finally { _closing = false; }
        }

        private static void SetRow(Button button, TextBlock label, string key, bool enabled)
        {
            string text = Strings.Get(key);
            label.Text = text;
            button.IsEnabled = enabled;
            A11y.Name(button, text);
        }

        private static void PaintMode(Button button, ConnectionMode value,
            ConnectionMode selectedMode, bool enabled)
        {
            bool selected = value == selectedMode;
            string text = Strings.Get(value == ConnectionMode.Vpn ? "mode_vpn" : "mode_proxy");
            button.Content = text;
            button.IsEnabled = enabled;
            A11y.Name(button, Strings.Get("connection_mode") + ": " + text);
            A11y.Selected(button, selected);
            if (value == ConnectionMode.Vpn)
            {
                if (selected)
                {
                    button.SetResourceReference(Control.BackgroundProperty, "PrimaryBrush");
                    button.SetResourceReference(Control.BorderBrushProperty, "PrimaryBrush");
                    button.SetResourceReference(Control.ForegroundProperty, "OnPrimaryBrush");
                }
                else
                {
                    button.Background = Brushes.Transparent;
                    button.SetResourceReference(Control.BorderBrushProperty, "PrimaryBrush");
                    button.SetResourceReference(Control.ForegroundProperty, "PrimaryBrush");
                }
            }
            else if (selected)
            {
                button.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
                button.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
                button.SetResourceReference(Control.ForegroundProperty, "OnAccentBrush");
            }
            else
            {
                button.Background = Brushes.Transparent;
                button.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
                button.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
            }
        }

        private void Command_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            string command = button == null ? null : button.Tag as string;
            CloseMenu();
            if (_command != null && !string.IsNullOrEmpty(command)) _command(command);
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CloseMenu();
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Down && e.Key != Key.Up &&
                e.Key != Key.Home && e.Key != Key.End) return;
            var buttons = new List<Button>();
            foreach (Button button in new[]
            {
                ShowButton, ConnectButton, DisconnectButton, VpnButton,
                ProxyButton, SettingsButton, GuideButton, ExitButton
            })
                if (button.IsEnabled && button.IsVisible) buttons.Add(button);
            if (buttons.Count == 0) return;
            int index = buttons.IndexOf(Keyboard.FocusedElement as Button);
            if (e.Key == Key.Home) index = 0;
            else if (e.Key == Key.End) index = buttons.Count - 1;
            else if (e.Key == Key.Down) index = index < 0 ? 0 : (index + 1) % buttons.Count;
            else index = index < 0 ? buttons.Count - 1 : (index - 1 + buttons.Count) % buttons.Count;
            buttons[index].Focus();
            Keyboard.Focus(buttons[index]);
            e.Handled = true;
        }
    }
}
