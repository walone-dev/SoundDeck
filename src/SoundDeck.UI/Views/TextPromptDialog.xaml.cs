using System.Windows;
using System.Windows.Input;

namespace SoundDeck.UI.Views
{
    public partial class TextPromptDialog : Window
    {
        public string ValueText { get; private set; }

        public TextPromptDialog(string title, string prompt, string initialValue)
        {
            InitializeComponent();
            MainWindow.ApplyDarkTitleBar(this);
            Title = title;
            PromptLabel.Text = prompt;
            InputBox.Text = initialValue ?? string.Empty;
            UpdateOkEnabled();
            Loaded += delegate
            {
                InputBox.Focus();
                InputBox.SelectAll();
            };
        }

        private void OnInputTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            UpdateOkEnabled();
        }

        private void UpdateOkEnabled()
        {
            OkBtn.IsEnabled = !string.IsNullOrWhiteSpace(InputBox.Text);
        }

        private void OnOkClick(object sender, RoutedEventArgs e)
        {
            Accept();
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void Accept()
        {
            string trimmed = (InputBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return;
            }
            ValueText = trimmed;
            DialogResult = true;
        }
    }
}
