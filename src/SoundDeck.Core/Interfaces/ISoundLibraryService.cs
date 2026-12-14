using System;
using System.Collections.Generic;
using SoundDeck.Core.Models;

namespace SoundDeck.Core.Interfaces
{
    public interface ISoundLibraryService
    {
        event EventHandler LibraryChanged;

        IList<SoundCategory> GetCategories();
        IList<SoundEntry> GetSounds(string categoryId, string searchQuery);
        SoundEntry GetById(string soundId);

        SoundCategory CreateCategory(string name);
        bool RenameCategory(string categoryId, string newName);
        bool DeleteCategory(string categoryId);

        SoundEntry AddSound(string filePath, string categoryId, double durationSeconds);
        IList<SoundEntry> AddSoundsBatch(IEnumerable<Tuple<string, double>> filesWithDuration, string categoryId);
        bool RenameSound(string soundId, string newTitle);
        bool MoveSoundToCategory(string soundId, string categoryId);
        bool RemoveSound(string soundId);
        bool RestoreSound(SoundEntry entry);
        bool UpdateFilePath(string soundId, string newFilePath, double newDurationSeconds);
        int RemoveMissingFiles();
        bool ReorderSound(string soundId, string targetSoundId);
        void UpdateSound(SoundEntry updated);

        bool IsSupportedAudioFile(string filePath);
        void Load();
        void Save();
    }
}
