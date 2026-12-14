using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using SoundDeck.Core.Models;
using SoundDeck.UI.Localization;

namespace SoundDeck.UI.Views
{
    public partial class SoundSettingsDialog : Window
    {
        private readonly Func<float> _autoNormalizeFunc;
        private readonly double _trackDuration;
        private readonly bool _autoLoudnessMatchEnabled;
        private float _normalizationGain = 1.0f;

        public double TrimStartSeconds { get; private set; }
        public double TrimEndSeconds { get; private set; }
        public int FadeInMs { get; private set; }
        public int FadeOutMs { get; private set; }
        public float PlaybackRate { get; private set; }
        public float NormalizationGain { get { return _normalizationGain; } }
        public bool HoldToPlay { get; private set; }

        public SoundSettingsDialog(SoundEntry entry, Func<float> autoNormalizeFunc, bool autoLoudnessMatchEnabled = true)
        {
            InitializeComponent();
            MainWindow.ApplyDarkTitleBar(this);
            _autoNormalizeFunc = autoNormalizeFunc;
            _trackDuration = entry.DurationSeconds;
            _autoLoudnessMatchEnabled = autoLoudnessMatchEnabled;

            TitleHeaderText.Text = string.Format("{0} ({1})", entry.Title, entry.FormattedDuration);
            TrimStartBox.Text = entry.TrimStartSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            TrimEndBox.Text = entry.TrimEndSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            FadeInBox.Text = entry.FadeInMs.ToString(CultureInfo.InvariantCulture);
            FadeOutBox.Text = entry.FadeOutMs.ToString(CultureInfo.InvariantCulture);
            RateSlider.Value = (entry.PlaybackRate >= 0.5f && entry.PlaybackRate <= 2.0f) ? entry.PlaybackRate : 1.0;
            _normalizationGain = entry.NormalizationGain >= 0.049f ? entry.NormalizationGain : 1.0f;
            HoldToPlayCheck.IsChecked = entry.HoldToPlay;

            if (_autoLoudnessMatchEnabled && NormButtonsPanel != null)
            {
                NormButtonsPanel.Visibility = Visibility.Collapsed;
            }

            UpdateNormText();
            UpdateRateText();
        }

        private void OnRateSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateRateText();
        }

        private void UpdateRateText()
        {
            if (RateValueText != null)
            {
                RateValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.00}x", RateSlider.Value);
            }
        }

        private void UpdateNormText()
        {
            if (_autoLoudnessMatchEnabled)
            {
                NormGainText.Text = Loc.Get("Str_Dlg_NormAutoActive");
                return;
            }
            NormGainText.Text = Math.Abs(_normalizationGain - 1.0f) < 0.02f
                ? Loc.Get("Str_Dlg_NormOriginal")
                : string.Format(CultureInfo.InvariantCulture, "{0:0.00}x ({1:+0.0;-0.0} {2})", _normalizationGain, 20.0 * Math.Log10(_normalizationGain), Loc.Get("Str_Unit_Db"));
        }

        private async void OnAutoNormalizeClick(object sender, RoutedEventArgs e)
        {
            if (_autoNormalizeFunc == null || _autoLoudnessMatchEnabled) return;
            AutoNormBtn.IsEnabled = false;
            ResetNormBtn.IsEnabled = false;
            NormGainText.Text = "Анализ файла...";
            try
            {
                float gain = await Task.Run(() => _autoNormalizeFunc());
                _normalizationGain = (float.IsNaN(gain) || float.IsInfinity(gain) || gain < 0.049f) ? 1.0f : Math.Min(10.0f, gain);
                UpdateNormText();
            }
            catch (Exception ex)
            {
                ErrorText.Text = "Ошибка анализа: " + ex.Message;
                UpdateNormText();
            }
            finally
            {
                AutoNormBtn.IsEnabled = true;
                ResetNormBtn.IsEnabled = true;
            }
        }

        private void OnResetNormalizeClick(object sender, RoutedEventArgs e)
        {
            _normalizationGain = 1.0f;
            UpdateNormText();
        }

        private void OnResetAllClick(object sender, RoutedEventArgs e)
        {
            TrimStartBox.Text = "0";
            TrimEndBox.Text = "0";
            FadeInBox.Text = "0";
            FadeOutBox.Text = "0";
            RateSlider.Value = 1.0;
            _normalizationGain = 1.0f;
            HoldToPlayCheck.IsChecked = false;
            UpdateNormText();
            ErrorText.Text = string.Empty;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            double tStart, tEnd;
            int fIn, fOut;
            if (!TryParseDoubleFlexible(TrimStartBox.Text, out tStart) || tStart < 0)
            {
                ErrorText.Text = "Некорректное время начала обрезки.";
                return;
            }
            if (!TryParseDoubleFlexible(TrimEndBox.Text, out tEnd) || tEnd < 0)
            {
                ErrorText.Text = "Некорректное время конца обрезки.";
                return;
            }
            if (tEnd > 0 && tEnd <= tStart)
            {
                ErrorText.Text = "Время конца обрезки должно быть больше времени начала (или 0 для конца трека).";
                return;
            }
            if (_trackDuration > 0 && tStart >= _trackDuration)
            {
                ErrorText.Text = "Время начала обрезки превышает длительность файла.";
                return;
            }
            if (_trackDuration > 0 && tEnd > _trackDuration + 0.05)
            {
                ErrorText.Text = string.Format(CultureInfo.InvariantCulture, "Время конца обрезки превышает длительность файла ({0:0.##} с).", _trackDuration);
                return;
            }
            if (!int.TryParse((FadeInBox.Text ?? "0").Trim(), out fIn) || fIn < 0 || fIn > 10000)
            {
                ErrorText.Text = "Fade-In должен быть от 0 до 10000 мс.";
                return;
            }
            if (!int.TryParse((FadeOutBox.Text ?? "0").Trim(), out fOut) || fOut < 0 || fOut > 10000)
            {
                ErrorText.Text = "Fade-Out должен быть от 0 до 10000 мс.";
                return;
            }

            TrimStartSeconds = tStart;
            TrimEndSeconds = tEnd;
            FadeInMs = fIn;
            FadeOutMs = fOut;
            PlaybackRate = (float)RateSlider.Value;
            HoldToPlay = HoldToPlayCheck.IsChecked == true;
            DialogResult = true;
        }

        private static bool TryParseDoubleFlexible(string text, out double val)
        {
            string s = (text ?? "0").Trim().Replace(',', '.');
            if (string.IsNullOrEmpty(s)) { val = 0; return true; }
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
            {
                return false;
            }
            return !double.IsNaN(val) && !double.IsInfinity(val);
        }
    }
}
