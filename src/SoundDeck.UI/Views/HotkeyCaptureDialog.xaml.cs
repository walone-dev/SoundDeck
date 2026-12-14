using System;
using System.Windows;
using System.Windows.Input;
using SoundDeck.Core.Models;
using SoundDeck.Hotkeys;
using SoundDeck.UI.Localization;

namespace SoundDeck.UI.Views
{
    public partial class HotkeyCaptureDialog : Window
    {
        private readonly Func<HotkeyBinding, string> _conflictChecker;
        private HotkeyBinding _captured;
        private Key _capturedWpfKey = Key.None;

        public HotkeyBinding ResultBinding
        {
            get { return _captured; }
        }

        public bool Cleared { get; private set; }

        public HotkeyCaptureDialog(string targetLabel, HotkeyBinding initialBinding, Func<HotkeyBinding, string> conflictChecker)
        {
            InitializeComponent();
            MainWindow.ApplyDarkTitleBar(this);
            _conflictChecker = conflictChecker;
            TargetTitleText.Text = targetLabel;

            if (initialBinding != null && !initialBinding.IsEmpty)
            {
                _captured = initialBinding.Clone();
                if (!HotkeyFormatter.IsMouseVirtualKey(_captured.VirtualKey))
                {
                    _capturedWpfKey = KeyInterop.KeyFromVirtualKey((int)_captured.VirtualKey);
                }
                PreviewKeyText.Text = _captured.DisplayText;
                ClearBtn.IsEnabled = true;
            }
            else
            {
                ClearBtn.IsEnabled = false;
            }
            ValidateState();
        }

        private void OnDialogPreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key actualKey = e.Key;
            if (actualKey == Key.System) actualKey = e.SystemKey;
            else if (actualKey == Key.ImeProcessed) actualKey = e.ImeProcessedKey;
            else if (actualKey == Key.DeadCharProcessed) actualKey = e.DeadCharProcessedKey;

            if (actualKey == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                DialogResult = false;
                return;
            }

            if (HotkeyFormatter.IsModifierOnlyKey(actualKey))
            {
                string preview = HotkeyFormatter.FormatModifiersPreview(Keyboard.Modifiers);
                if (!string.IsNullOrEmpty(preview))
                {
                    PreviewKeyText.Text = preview;
                }
                e.Handled = true;
                return;
            }

            HotkeyBinding candidate = HotkeyFormatter.CreateBinding(Keyboard.Modifiers, actualKey);
            if (candidate != null)
            {
                _captured = candidate;
                _capturedWpfKey = actualKey;
                Cleared = false;
                PreviewKeyText.Text = _captured.DisplayText;
                ValidateState();
            }
            e.Handled = true;
        }

        private void OnDialogPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle ||
                e.ChangedButton == MouseButton.XButton1 ||
                e.ChangedButton == MouseButton.XButton2)
            {
                HotkeyBinding candidate = HotkeyFormatter.CreateMouseBinding(Keyboard.Modifiers, e.ChangedButton);
                if (candidate != null)
                {
                    _captured = candidate;
                    _capturedWpfKey = Key.None;
                    Cleared = false;
                    PreviewKeyText.Text = _captured.DisplayText;
                    ValidateState();
                }
                e.Handled = true;
            }
        }

        private void OnDialogPreviewKeyUp(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                PreviewKeyText.Text = (_captured != null && !_captured.IsEmpty)
                    ? _captured.DisplayText
                    : Loc.Get("Str_Dlg_HkPrompt");
            }
        }

        private void ValidateState()
        {
            if (_captured == null || _captured.IsEmpty)
            {
                ConflictWarningText.Text = string.Empty;
                SaveBtn.IsEnabled = false;
                return;
            }

            string conflict = _conflictChecker != null ? _conflictChecker(_captured) : null;
            if (!string.IsNullOrEmpty(conflict))
            {
                ConflictWarningText.Text = conflict;
                SaveBtn.IsEnabled = false;
                return;
            }

            string safety = HotkeyFormatter.GetSafetyWarning(_captured, _capturedWpfKey);
            ConflictWarningText.Text = safety ?? string.Empty;
            SaveBtn.IsEnabled = true;
        }

        private void OnClearClick(object sender, RoutedEventArgs e)
        {
            _captured = new HotkeyBinding();
            Cleared = true;
            DialogResult = true;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            if (_captured == null)
            {
                _captured = new HotkeyBinding();
            }
            DialogResult = true;
        }
    }
}
