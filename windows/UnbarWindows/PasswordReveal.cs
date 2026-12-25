using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace UnbarWindows
{
    // Show/Hide reveals the proxy password in the same field (a
    // plain TextBox occupying the PasswordBox's exact slot —
    // PasswordBox itself has no reveal). No dialog. Typing a new
    // password is dotted by default; after Show it stays visible
    // while this field keeps keyboard focus, so the user can
    // verify every character they type. It hides as soon as focus
    // moves elsewhere. The one exception is the Hide button
    // itself: focus may move there so it can be pressed, and a
    // 30-second safety timer hides the password if the user then
    // goes idle. Pressing Hide, leaving the page, a refresh,
    // disconnecting, core death, or turning auth off also put the
    // dots back and clear the plain-text copy (the pages call
    // Hide). Auth off disables Show (canReveal).
    //
    // Shared by Home and Settings, which show the same credential
    // fields; each page keeps its own instance and its own
    // canReveal guard.
    internal sealed class PasswordReveal
    {
        private readonly PasswordBox _box;
        private readonly TextBox _textBox;
        private readonly Button _eyeButton;
        private readonly Func<bool> _canReveal;
        private readonly Func<bool> _isPageVisible;
        private readonly DispatcherTimer _safetyTimer =
            new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };

        public bool Revealed { get; private set; }
        public bool Syncing { get; private set; }

        public PasswordReveal(PasswordBox box, TextBox textBox, Button eyeButton,
            Func<bool> canReveal, Func<bool> isPageVisible)
        {
            _box = box;
            _textBox = textBox;
            _eyeButton = eyeButton;
            _canReveal = canReveal;
            _isPageVisible = isPageVisible;
            _safetyTimer.Tick += (sender, args) => Hide();
            _textBox.GotKeyboardFocus += OnGotKeyboardFocus;
            _textBox.LostKeyboardFocus += OnLostKeyboardFocus;
            _eyeButton.LostKeyboardFocus += OnLostKeyboardFocus;
        }

        public string CurrentPassword
        {
            get { return Revealed ? _textBox.Text : _box.Password; }
        }

        public void RefreshLabel()
        {
            _eyeButton.Content = Strings.Get(Revealed ? "hide" : "show");
            A11y.Label(_eyeButton,
                Strings.Get(Revealed ? "a11y_hide_password" : "a11y_show_password"));
        }

        public void Toggle()
        {
            if (Revealed)
            {
                Hide();
                return;
            }
            if (!_canReveal()) return;
            Syncing = true;
            try { _textBox.Text = _box.Password ?? string.Empty; }
            finally { Syncing = false; }
            _box.Visibility = Visibility.Collapsed;
            _textBox.Visibility = Visibility.Visible;
            Revealed = true;
            RefreshLabel();
            _safetyTimer.Stop();
            _textBox.Focus();
            _textBox.CaretIndex = _textBox.Text.Length;
            // Focus normally lands in the revealed field, where
            // there is deliberately no time limit. If it somehow
            // does not, the safety timer still bounds the exposure.
            if (!_textBox.IsKeyboardFocusWithin)
                _safetyTimer.Start();
        }

        public void Hide(bool restoreFocus = false)
        {
            _safetyTimer.Stop();
            if (!Revealed) return;
            bool hadFocus = _textBox.IsKeyboardFocusWithin;
            Syncing = true;
            try
            {
                // Keep any unsaved edit made while revealed.
                _box.Password = _textBox.Text ?? string.Empty;
                _textBox.Clear();
            }
            finally { Syncing = false; }
            _textBox.Visibility = Visibility.Collapsed;
            _box.Visibility = Visibility.Visible;
            Revealed = false;
            RefreshLabel();
            if (restoreFocus && hadFocus && _isPageVisible()) _box.Focus();
        }

        // The revealed TextBox changed: mirror it into the
        // PasswordBox. True when this was a user edit (the page
        // then marks the credentials dirty); false for the
        // programmatic sync in Toggle/Hide.
        public bool HandleTextChanged()
        {
            if (Syncing || !Revealed) return false;
            _safetyTimer.Stop();
            Syncing = true;
            try { _box.Password = _textBox.Text ?? string.Empty; }
            finally { Syncing = false; }
            return true;
        }

        private void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // Back in the field: editing may continue without a
            // time limit until focus leaves again.
            _safetyTimer.Stop();
        }

        private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (!Revealed) return;
            if (e.NewFocus == _textBox)
            {
                _safetyTimer.Stop();
                return;
            }
            if (e.NewFocus == _eyeButton)
            {
                // Let the user press Hide. If they instead go idle
                // with focus on that button, hide after 30 seconds.
                _safetyTimer.Stop();
                _safetyTimer.Start();
                return;
            }
            Hide();
        }
    }
}
