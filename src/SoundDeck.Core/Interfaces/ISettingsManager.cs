using SoundDeck.Core.Models;

namespace SoundDeck.Core.Interfaces
{
    public interface ISettingsManager
    {
        string DataDirectory { get; }
        AppSettings Load();
        void Save(AppSettings settings);
    }
}
