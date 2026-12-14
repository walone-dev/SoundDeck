using System;
using System.Runtime.Serialization;

namespace SoundDeck.Core.Models
{
    [DataContract]
    public class AppSettings
    {
        [DataMember]
        public int SchemaVersion { get; set; }

        [DataMember]
        public AudioRoutingSettings Routing { get; set; }

        [DataMember]
        public HotkeyBinding StopAllHotkey { get; set; }

        [DataMember]
        public string SelectedCategoryId { get; set; }

        [DataMember]
        public double WindowWidth { get; set; }

        [DataMember]
        public double WindowHeight { get; set; }

        [DataMember]
        public double WindowLeft { get; set; }

        [DataMember]
        public double WindowTop { get; set; }

        [DataMember]
        public bool IsWindowMaximized { get; set; }

        [DataMember]
        public bool MinimizeToTrayOnClose { get; set; }

        [DataMember]
        public bool UseCompactListView { get; set; }

        [DataMember]
        public bool StartWithWindows { get; set; }

        [DataMember]
        public bool StartMinimizedToTray { get; set; }

        [DataMember]
        public bool HasShownTrayMinimizeBalloon { get; set; }

        [DataMember]
        public bool AutoNormalizeOnImport { get; set; }

        [DataMember]
        public bool UseLowLevelHooks { get; set; }

        [DataMember]
        public HotkeyBinding MuteMicHotkey { get; set; }

        [DataMember]
        public HotkeyBinding ToggleMicOutputHotkey { get; set; }

        [DataMember]
        public string UiLanguage { get; set; }

        public AppSettings()
        {
            ApplyDefaults();
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ApplyDefaults();
        }

        private void ApplyDefaults()
        {
            SchemaVersion = 1;
            Routing = new AudioRoutingSettings();
            StopAllHotkey = new HotkeyBinding(
                HotkeyBinding.ModControl | HotkeyBinding.ModShift,
                0x23, // VK_END
                "Ctrl + Shift + End");
            MuteMicHotkey = new HotkeyBinding();
            ToggleMicOutputHotkey = new HotkeyBinding();
            SelectedCategoryId = SoundCategory.AllCategoryId;
            WindowWidth = 1180;
            WindowHeight = 760;
            WindowLeft = double.NaN;
            WindowTop = double.NaN;
            IsWindowMaximized = false;
            MinimizeToTrayOnClose = true;
            UseCompactListView = false;
            StartWithWindows = false;
            StartMinimizedToTray = false;
            HasShownTrayMinimizeBalloon = false;
            AutoNormalizeOnImport = false;
            UseLowLevelHooks = false;
            UiLanguage = DetectDefaultLanguage();
        }

        public static string DetectDefaultLanguage()
        {
            try
            {
                string iso = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
                if (iso == "uk") return "uk";
                if (iso == "ru" || iso == "be" || iso == "kk") return "ru";
                return "en";
            }
            catch
            {
                return "en";
            }
        }

        public void Sanitize()
        {
            if (Routing == null) Routing = new AudioRoutingSettings();
            Routing.Sanitize();
            if (StopAllHotkey == null) StopAllHotkey = new AppSettings().StopAllHotkey;
            StopAllHotkey.Sanitize();
            if (MuteMicHotkey == null) MuteMicHotkey = new HotkeyBinding();
            MuteMicHotkey.Sanitize();
            if (ToggleMicOutputHotkey == null) ToggleMicOutputHotkey = new HotkeyBinding();
            ToggleMicOutputHotkey.Sanitize();
            if (string.IsNullOrWhiteSpace(SelectedCategoryId)) SelectedCategoryId = SoundCategory.AllCategoryId;
            if (double.IsNaN(WindowWidth) || double.IsInfinity(WindowWidth) || WindowWidth < 960 || WindowWidth > 8192) WindowWidth = 1180;
            if (double.IsNaN(WindowHeight) || double.IsInfinity(WindowHeight) || WindowHeight < 600 || WindowHeight > 4320) WindowHeight = 760;
            if (double.IsInfinity(WindowLeft)) WindowLeft = double.NaN;
            if (double.IsInfinity(WindowTop)) WindowTop = double.NaN;
            UiLanguage = NormalizeLanguageCode(UiLanguage);
        }

        public static string NormalizeLanguageCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return DetectDefaultLanguage();
            string c = code.Trim().ToLowerInvariant();
            if (c == "ru" || c == "en" || c == "uk") return c;
            if (c == "ua") return "uk";
            return "en";
        }
    }
}
