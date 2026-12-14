using System;
using System.Windows;
using SoundDeck.Core.Models;

namespace SoundDeck.UI.Localization
{
    public static class Loc
    {
        private static string _currentLanguage = "ru";
        private static ResourceDictionary _activeDictionary;

        public static event EventHandler LanguageChanged;

        public static string CurrentLanguage
        {
            get { return _currentLanguage; }
        }

        public static void ApplyLanguage(string langCode)
        {
            string normalized = AppSettings.NormalizeLanguageCode(langCode);
            string uriStr = string.Format("pack://application:,,,/Resources/Lang/Strings.{0}.xaml", normalized);

            try
            {
                var nextDict = new ResourceDictionary { Source = new Uri(uriStr, UriKind.Absolute) };
                Application app = Application.Current;
                if (app != null && app.Resources != null)
                {
                    var merged = app.Resources.MergedDictionaries;
                    int replaceIndex = -1;
                    for (int i = 0; i < merged.Count; i++)
                    {
                        ResourceDictionary d = merged[i];
                        if (ReferenceEquals(d, _activeDictionary) ||
                            (d.Source != null && d.Source.OriginalString.IndexOf("Resources/Lang/Strings.", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            replaceIndex = i;
                            break;
                        }
                    }

                    if (replaceIndex >= 0)
                    {
                        merged[replaceIndex] = nextDict;
                    }
                    else
                    {
                        merged.Add(nextDict);
                    }
                }
                _activeDictionary = nextDict;
                _currentLanguage = normalized;

                var h = LanguageChanged;
                if (h != null)
                {
                    h(null, EventArgs.Empty);
                }
            }
            catch
            {
            }
        }

        public static string Get(string key)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            try
            {
                if (_activeDictionary != null && _activeDictionary.Contains(key))
                {
                    object val = _activeDictionary[key];
                    if (val != null) return val.ToString();
                }
                Application app = Application.Current;
                if (app != null && app.Resources != null && app.Resources.Contains(key))
                {
                    object val = app.Resources[key];
                    if (val != null) return val.ToString();
                }
            }
            catch
            {
            }
            return key;
        }

        public static string Format(string key, params object[] args)
        {
            string tpl = Get(key);
            try
            {
                return string.Format(tpl, args);
            }
            catch
            {
                return tpl;
            }
        }
    }
}
