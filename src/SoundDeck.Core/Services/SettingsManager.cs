using System;
using System.IO;
using System.Text;
using SoundDeck.Core.Interfaces;
using SoundDeck.Core.Models;

namespace SoundDeck.Core.Services
{
    public class SettingsManager : ISettingsManager
    {
        private readonly string _dataDirectory;
        private readonly string _settingsFilePath;
        private readonly object _syncLock = new object();

        public string DataDirectory
        {
            get { return _dataDirectory; }
        }

        public SettingsManager()
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundDeck"))
        {
        }

        public SettingsManager(string dataDirectory)
        {
            if (string.IsNullOrWhiteSpace(dataDirectory))
            {
                throw new ArgumentException("Data directory cannot be empty.", "dataDirectory");
            }
            _dataDirectory = dataDirectory;
            _settingsFilePath = Path.Combine(_dataDirectory, "settings.json");
        }

        public AppSettings Load()
        {
            lock (_syncLock)
            {
                if (!File.Exists(_settingsFilePath))
                {
                    return new AppSettings();
                }

                string json;
                try
                {
                    json = JsonHelper.ReadAllTextWithRetry(_settingsFilePath);
                }
                catch
                {
                    // Transient read lock / permission error: do NOT mark file corrupt or overwrite backup
                    return new AppSettings();
                }

                try
                {
                    AppSettings loaded = JsonHelper.Deserialize<AppSettings>(json);
                    if (loaded == null)
                    {
                        return new AppSettings();
                    }
                    loaded.Sanitize();
                    return loaded;
                }
                catch
                {
                    try
                    {
                        if (File.Exists(_settingsFilePath))
                        {
                            File.Copy(_settingsFilePath, _settingsFilePath + ".corrupt.bak", true);
                        }
                    }
                    catch { }
                    return new AppSettings();
                }
            }
        }

        public void Save(AppSettings settings)
        {
            if (settings == null)
            {
                throw new ArgumentNullException("settings");
            }

            lock (_syncLock)
            {
                Directory.CreateDirectory(_dataDirectory);
                string tempFile = _settingsFilePath + ".tmp";
                string json = JsonHelper.Serialize(settings);
                JsonHelper.AtomicWriteWithRetry(_settingsFilePath, tempFile, json);
            }
        }
    }
}
