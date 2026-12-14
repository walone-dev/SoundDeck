using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using SoundDeck.Core.Interfaces;
using SoundDeck.Core.Models;

namespace SoundDeck.Core.Services
{
    [DataContract]
    internal class SoundLibraryDocument
    {
        [DataMember]
        public int SchemaVersion { get; set; }

        [DataMember]
        public List<SoundCategory> Categories { get; set; }

        [DataMember]
        public List<SoundEntry> Sounds { get; set; }

        public SoundLibraryDocument()
        {
            SchemaVersion = 1;
            Categories = new List<SoundCategory>();
            Sounds = new List<SoundEntry>();
        }
    }

    public class SoundLibraryService : ISoundLibraryService
    {
        private static readonly HashSet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".wav", ".ogg", ".flac", ".m4a", ".aac", ".wma", ".opus"
        };

        private readonly string _dataDirectory;
        private readonly string _libraryFilePath;
        private readonly object _syncLock = new object();
        private readonly List<SoundCategory> _categories = new List<SoundCategory>();
        private readonly List<SoundEntry> _sounds = new List<SoundEntry>();

        public event EventHandler LibraryChanged;

        public SoundLibraryService(string dataDirectory)
        {
            if (string.IsNullOrWhiteSpace(dataDirectory))
            {
                throw new ArgumentException("Data directory cannot be empty.", "dataDirectory");
            }
            _dataDirectory = dataDirectory;
            _libraryFilePath = Path.Combine(_dataDirectory, "library.json");
            EnsureDefaultCategory();
        }

        public bool IsSupportedAudioFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return false;
            }
            try
            {
                string ext = Path.GetExtension(filePath);
                return !string.IsNullOrEmpty(ext) && SupportedExtensions.Contains(ext);
            }
            catch
            {
                return false;
            }
        }

        public IList<SoundCategory> GetCategories()
        {
            lock (_syncLock)
            {
                var result = new List<SoundCategory>();
                result.Add(new SoundCategory
                {
                    Id = SoundCategory.AllCategoryId,
                    Name = "Все звуки",
                    SortOrder = -2,
                    IsSystem = true,
                    SoundCount = _sounds.Count
                });
                result.Add(new SoundCategory
                {
                    Id = SoundCategory.FavoritesCategoryId,
                    Name = "★ Избранное",
                    SortOrder = -1,
                    IsSystem = true,
                    SoundCount = _sounds.Count(s => s.IsFavorite)
                });
                foreach (SoundCategory c in _categories
                    .OrderBy(c => c.SortOrder)
                    .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    c.SoundCount = _sounds.Count(s => string.Equals(s.CategoryId, c.Id, StringComparison.Ordinal));
                    result.Add(c);
                }
                return result;
            }
        }

        public IList<SoundEntry> GetSounds(string categoryId, string searchQuery)
        {
            lock (_syncLock)
            {
                IEnumerable<SoundEntry> query = _sounds;
                if (string.Equals(categoryId, SoundCategory.FavoritesCategoryId, StringComparison.Ordinal))
                {
                    query = query.Where(s => s.IsFavorite);
                }
                else if (!string.IsNullOrEmpty(categoryId) && categoryId != SoundCategory.AllCategoryId)
                {
                    query = query.Where(s => string.Equals(s.CategoryId, categoryId, StringComparison.Ordinal));
                }
                if (!string.IsNullOrWhiteSpace(searchQuery))
                {
                    string needle = searchQuery.Trim();
                    query = query.Where(s =>
                        (!string.IsNullOrEmpty(s.Title) && s.Title.IndexOf(needle, StringComparison.CurrentCultureIgnoreCase) >= 0) ||
                        (!string.IsNullOrEmpty(s.FilePath) && SafeGetFileName(s.FilePath).IndexOf(needle, StringComparison.CurrentCultureIgnoreCase) >= 0));
                }
                return query.OrderBy(s => s.SortOrder).ThenBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }

        public SoundEntry GetById(string soundId)
        {
            if (string.IsNullOrEmpty(soundId))
            {
                return null;
            }
            lock (_syncLock)
            {
                return _sounds.FirstOrDefault(s => s.Id == soundId);
            }
        }

        public SoundCategory CreateCategory(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Название категории не может быть пустым.", "name");
            }
            string trimmed = name.Trim();
            if (string.Equals(trimmed, "Все звуки", StringComparison.CurrentCultureIgnoreCase) ||
                string.Equals(trimmed, "★ Избранное", StringComparison.CurrentCultureIgnoreCase) ||
                string.Equals(trimmed, "Избранное", StringComparison.CurrentCultureIgnoreCase))
            {
                throw new InvalidOperationException("Это системное название категории зарезервировано.");
            }
            SoundCategory created;
            lock (_syncLock)
            {
                if (_categories.Any(c => string.Equals(c.Name, trimmed, StringComparison.CurrentCultureIgnoreCase)))
                {
                    throw new InvalidOperationException("Категория с таким названием уже существует.");
                }
                int maxOrder = _categories.Count > 0 ? _categories.Max(c => c.SortOrder) : 0;
                created = new SoundCategory
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = trimmed,
                    SortOrder = maxOrder + 1,
                    IsSystem = false
                };
                _categories.Add(created);
                SaveInternal();
            }
            RaiseLibraryChanged();
            return created;
        }

        public bool RenameCategory(string categoryId, string newName)
        {
            if (string.IsNullOrWhiteSpace(categoryId) ||
                categoryId == SoundCategory.AllCategoryId ||
                categoryId == SoundCategory.FavoritesCategoryId ||
                string.IsNullOrWhiteSpace(newName))
            {
                return false;
            }
            string trimmed = newName.Trim();
            if (string.Equals(trimmed, "Все звуки", StringComparison.CurrentCultureIgnoreCase) ||
                string.Equals(trimmed, "★ Избранное", StringComparison.CurrentCultureIgnoreCase) ||
                string.Equals(trimmed, "Избранное", StringComparison.CurrentCultureIgnoreCase))
            {
                return false;
            }
            lock (_syncLock)
            {
                SoundCategory cat = _categories.FirstOrDefault(c => c.Id == categoryId);
                if (cat == null)
                {
                    return false;
                }
                if (_categories.Any(c => c.Id != categoryId && string.Equals(c.Name, trimmed, StringComparison.CurrentCultureIgnoreCase)))
                {
                    return false;
                }
                cat.Name = trimmed;
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public bool DeleteCategory(string categoryId)
        {
            if (string.IsNullOrWhiteSpace(categoryId) ||
                categoryId == SoundCategory.AllCategoryId ||
                categoryId == SoundCategory.FavoritesCategoryId ||
                categoryId == SoundCategory.DefaultCategoryId)
            {
                return false;
            }
            lock (_syncLock)
            {
                SoundCategory cat = _categories.FirstOrDefault(c => c.Id == categoryId);
                if (cat == null)
                {
                    return false;
                }
                _categories.Remove(cat);
                foreach (SoundEntry sound in _sounds)
                {
                    if (sound.CategoryId == categoryId)
                    {
                        sound.CategoryId = SoundCategory.DefaultCategoryId;
                    }
                }
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public SoundEntry AddSound(string filePath, string categoryId, double durationSeconds)
        {
            if (!IsSupportedAudioFile(filePath))
            {
                throw new NotSupportedException("Поддерживаются аудиофайлы MP3, WAV, OGG, FLAC, M4A, AAC, WMA и OPUS.");
            }
            string fullPath = Path.GetFullPath(filePath);
            SoundEntry entry;
            lock (_syncLock)
            {
                bool markFavorite = string.Equals(categoryId, SoundCategory.FavoritesCategoryId, StringComparison.Ordinal);
                string targetCategory = ResolveCategoryId(categoryId);
                int nextOrder = _sounds.Count > 0 ? _sounds.Max(s => s.SortOrder) + 1 : 0;
                entry = new SoundEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Title = AudioMetadataReader.ResolveDisplayTitle(fullPath),
                    FilePath = fullPath,
                    CategoryId = targetCategory,
                    DurationSeconds = durationSeconds > 0 ? durationSeconds : 0,
                    Volume = 1.0f,
                    IsLoopEnabled = false,
                    IsFavorite = markFavorite,
                    Hotkey = new HotkeyBinding(),
                    SortOrder = nextOrder,
                    AddedAtIso = DateTime.UtcNow.ToString("o")
                };
                _sounds.Add(entry);
                SaveInternal();
            }
            RaiseLibraryChanged();
            return entry;
        }

        public IList<SoundEntry> AddSoundsBatch(IEnumerable<Tuple<string, double>> filesWithDuration, string categoryId)
        {
            var added = new List<SoundEntry>();
            if (filesWithDuration == null)
            {
                return added;
            }

            lock (_syncLock)
            {
                bool markFavorite = string.Equals(categoryId, SoundCategory.FavoritesCategoryId, StringComparison.Ordinal);
                string targetCategory = ResolveCategoryId(categoryId);
                int nextOrder = _sounds.Count > 0 ? _sounds.Max(s => s.SortOrder) + 1 : 0;

                foreach (Tuple<string, double> item in filesWithDuration)
                {
                    if (item == null || !IsSupportedAudioFile(item.Item1))
                    {
                        continue;
                    }
                    string fullPath;
                    try
                    {
                        fullPath = Path.GetFullPath(item.Item1);
                    }
                    catch
                    {
                        continue;
                    }
                    double safeDur = SanitizeDuration(item.Item2);
                    var entry = new SoundEntry
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Title = AudioMetadataReader.ResolveDisplayTitle(fullPath),
                        FilePath = fullPath,
                        CategoryId = targetCategory,
                        DurationSeconds = safeDur,
                        Volume = 1.0f,
                        IsLoopEnabled = false,
                        IsFavorite = markFavorite,
                        Hotkey = new HotkeyBinding(),
                        SortOrder = nextOrder++,
                        AddedAtIso = DateTime.UtcNow.ToString("o")
                    };
                    _sounds.Add(entry);
                    added.Add(entry);
                }

                if (added.Count > 0)
                {
                    SaveInternal();
                }
            }

            if (added.Count > 0)
            {
                RaiseLibraryChanged();
            }
            return added;
        }

        public bool RenameSound(string soundId, string newTitle)
        {
            if (string.IsNullOrWhiteSpace(soundId) || string.IsNullOrWhiteSpace(newTitle))
            {
                return false;
            }
            lock (_syncLock)
            {
                SoundEntry sound = _sounds.FirstOrDefault(s => s.Id == soundId);
                if (sound == null)
                {
                    return false;
                }
                sound.Title = newTitle.Trim();
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public bool MoveSoundToCategory(string soundId, string categoryId)
        {
            if (string.IsNullOrWhiteSpace(soundId))
            {
                return false;
            }
            lock (_syncLock)
            {
                SoundEntry sound = _sounds.FirstOrDefault(s => s.Id == soundId);
                if (sound == null)
                {
                    return false;
                }
                sound.CategoryId = ResolveCategoryId(categoryId);
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public bool RemoveSound(string soundId)
        {
            if (string.IsNullOrWhiteSpace(soundId))
            {
                return false;
            }
            lock (_syncLock)
            {
                SoundEntry sound = _sounds.FirstOrDefault(s => s.Id == soundId);
                if (sound == null)
                {
                    return false;
                }
                _sounds.Remove(sound);
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public bool RestoreSound(SoundEntry entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Id))
            {
                return false;
            }
            lock (_syncLock)
            {
                if (_sounds.Any(s => s.Id == entry.Id))
                {
                    return false;
                }
                SoundEntry restored = entry.Clone();
                restored.CategoryId = ResolveCategoryId(restored.CategoryId);
                _sounds.Add(restored);
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public bool UpdateFilePath(string soundId, string newFilePath, double newDurationSeconds)
        {
            if (string.IsNullOrWhiteSpace(soundId) || !IsSupportedAudioFile(newFilePath))
            {
                return false;
            }
            string fullPath;
            try { fullPath = Path.GetFullPath(newFilePath); } catch { return false; }

            lock (_syncLock)
            {
                SoundEntry sound = _sounds.FirstOrDefault(s => s.Id == soundId);
                if (sound == null)
                {
                    return false;
                }
                bool pathChanged = !string.Equals(sound.FilePath, fullPath, StringComparison.OrdinalIgnoreCase);
                sound.FilePath = fullPath;
                if (newDurationSeconds > 0)
                {
                    sound.DurationSeconds = SanitizeDuration(newDurationSeconds);
                }
                if (pathChanged)
                {
                    sound.MeasuredLoudnessDb = 0f;
                    sound.MeasuredPeak = 0f;
                    sound.NormalizationGain = 1.0f;
                    sound.TrimStartSeconds = 0.0;
                    sound.TrimEndSeconds = 0.0;
                }
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public int RemoveMissingFiles()
        {
            int removed;
            lock (_syncLock)
            {
                removed = _sounds.RemoveAll(s => string.IsNullOrWhiteSpace(s.FilePath) || !File.Exists(s.FilePath));
                if (removed > 0)
                {
                    SaveInternal();
                }
            }
            if (removed > 0)
            {
                RaiseLibraryChanged();
            }
            return removed;
        }

        public bool ReorderSound(string soundId, string targetSoundId)
        {
            if (string.IsNullOrWhiteSpace(soundId) || string.IsNullOrWhiteSpace(targetSoundId) || soundId == targetSoundId)
            {
                return false;
            }
            lock (_syncLock)
            {
                List<SoundEntry> ordered = _sounds
                    .OrderBy(s => s.SortOrder)
                    .ThenBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                int srcIdx = ordered.FindIndex(s => s.Id == soundId);
                int dstIdx = ordered.FindIndex(s => s.Id == targetSoundId);
                if (srcIdx < 0 || dstIdx < 0)
                {
                    return false;
                }
                SoundEntry moved = ordered[srcIdx];
                ordered.RemoveAt(srcIdx);
                ordered.Insert(dstIdx, moved);
                for (int i = 0; i < ordered.Count; i++)
                {
                    ordered[i].SortOrder = i;
                }
                SaveInternal();
            }
            RaiseLibraryChanged();
            return true;
        }

        public void UpdateSound(SoundEntry updated)
        {
            if (updated == null || string.IsNullOrWhiteSpace(updated.Id))
            {
                return;
            }
            lock (_syncLock)
            {
                SoundEntry existing = _sounds.FirstOrDefault(s => s.Id == updated.Id);
                if (existing == null)
                {
                    return;
                }
                if (!string.IsNullOrWhiteSpace(updated.Title))
                {
                    existing.Title = updated.Title.Trim();
                }
                existing.Volume = 1.0f;
                existing.IsLoopEnabled = updated.IsLoopEnabled;
                existing.IsFavorite = updated.IsFavorite;
                existing.ColorTag = updated.ColorTag ?? string.Empty;
                existing.NormalizationGain = SanitizeNormalizationGain(updated.NormalizationGain);
                existing.TrimStartSeconds = SanitizeDuration(updated.TrimStartSeconds);
                existing.TrimEndSeconds = SanitizeDuration(updated.TrimEndSeconds);
                existing.FadeInMs = Math.Max(0, Math.Min(10000, updated.FadeInMs));
                existing.FadeOutMs = Math.Max(0, Math.Min(10000, updated.FadeOutMs));
                existing.PlaybackRate = (float.IsNaN(updated.PlaybackRate) || float.IsInfinity(updated.PlaybackRate) || updated.PlaybackRate < 0.5f)
                    ? 1.0f : Math.Min(2.0f, updated.PlaybackRate);
                existing.HoldToPlay = updated.HoldToPlay;
                if (!float.IsNaN(updated.MeasuredLoudnessDb) && !float.IsInfinity(updated.MeasuredLoudnessDb) && updated.MeasuredLoudnessDb >= 0f && updated.MeasuredLoudnessDb <= 130f)
                {
                    existing.MeasuredLoudnessDb = updated.MeasuredLoudnessDb;
                }
                if (!float.IsNaN(updated.MeasuredPeak) && !float.IsInfinity(updated.MeasuredPeak) && updated.MeasuredPeak >= 0f && updated.MeasuredPeak <= 10f)
                {
                    existing.MeasuredPeak = updated.MeasuredPeak;
                }
                existing.CategoryId = ResolveCategoryId(updated.CategoryId);
                existing.DurationSeconds = SanitizeDuration(updated.DurationSeconds);
                if (updated.Hotkey != null)
                {
                    var cloned = updated.Hotkey.Clone();
                    cloned.Sanitize();
                    existing.Hotkey = cloned;
                }
                else
                {
                    existing.Hotkey = new HotkeyBinding();
                }
                SaveInternal();
            }
            RaiseLibraryChanged();
        }

        public void Load()
        {
            lock (_syncLock)
            {
                if (!File.Exists(_libraryFilePath))
                {
                    _categories.Clear();
                    _sounds.Clear();
                    EnsureDefaultCategory();
                }
                else
                {
                    string json = null;
                    bool readOk = false;
                    try
                    {
                        json = JsonHelper.ReadAllTextWithRetry(_libraryFilePath);
                        readOk = true;
                    }
                    catch
                    {
                        // Transient file lock (e.g. AV scanner) — keep any existing in-memory library intact
                    }

                    if (readOk)
                    {
                        var loadedCategories = new List<SoundCategory>();
                        var loadedSounds = new List<SoundEntry>();
                        try
                        {
                            SoundLibraryDocument doc = JsonHelper.Deserialize<SoundLibraryDocument>(json);
                            if (doc != null)
                            {
                                var seenCatIds = new HashSet<string>(StringComparer.Ordinal);
                                if (doc.Categories != null)
                                {
                                    foreach (SoundCategory c in doc.Categories)
                                    {
                                        if (c != null && !string.IsNullOrWhiteSpace(c.Id) &&
                                            c.Id != SoundCategory.AllCategoryId &&
                                            c.Id != SoundCategory.FavoritesCategoryId &&
                                            seenCatIds.Add(c.Id))
                                        {
                                            if (string.IsNullOrWhiteSpace(c.Name)) c.Name = "Категория";
                                            loadedCategories.Add(c);
                                        }
                                    }
                                }
                                var seenSoundIds = new HashSet<string>(StringComparer.Ordinal);
                                if (doc.Sounds != null)
                                {
                                    foreach (SoundEntry s in doc.Sounds)
                                    {
                                        if (s != null && !string.IsNullOrWhiteSpace(s.Id) && seenSoundIds.Add(s.Id))
                                        {
                                            if (s.Hotkey == null) s.Hotkey = new HotkeyBinding();
                                            s.Hotkey.Sanitize();
                                            s.Volume = 1.0f;
                                            s.DurationSeconds = SanitizeDuration(s.DurationSeconds);
                                            s.NormalizationGain = SanitizeNormalizationGain(s.NormalizationGain);
                                            s.TrimStartSeconds = SanitizeDuration(s.TrimStartSeconds);
                                            s.TrimEndSeconds = SanitizeDuration(s.TrimEndSeconds);
                                            s.FadeInMs = Math.Max(0, Math.Min(10000, s.FadeInMs));
                                            s.FadeOutMs = Math.Max(0, Math.Min(10000, s.FadeOutMs));
                                            s.PlaybackRate = (float.IsNaN(s.PlaybackRate) || float.IsInfinity(s.PlaybackRate) || s.PlaybackRate < 0.5f)
                                                ? 1.0f : Math.Min(2.0f, s.PlaybackRate);
                                            if (float.IsNaN(s.MeasuredLoudnessDb) || float.IsInfinity(s.MeasuredLoudnessDb) || s.MeasuredLoudnessDb < 0f || s.MeasuredLoudnessDb > 130f)
                                                s.MeasuredLoudnessDb = 0f;
                                            if (float.IsNaN(s.MeasuredPeak) || float.IsInfinity(s.MeasuredPeak) || s.MeasuredPeak < 0f || s.MeasuredPeak > 10f)
                                                s.MeasuredPeak = 0f;
                                            if (s.ColorTag == null) s.ColorTag = string.Empty;
                                            if (s.FilePath == null) s.FilePath = string.Empty;
                                            if (string.IsNullOrWhiteSpace(s.Title))
                                            {
                                                s.Title = SafeGetFileName(s.FilePath);
                                            }
                                            loadedSounds.Add(s);
                                        }
                                    }
                                }
                            }
                        }
                        catch
                        {
                            BackupCorruptFile(_libraryFilePath);
                        }

                        _categories.Clear();
                        _categories.AddRange(loadedCategories);
                        EnsureDefaultCategory();

                        _sounds.Clear();
                        for (int i = 0; i < loadedSounds.Count; i++)
                        {
                            loadedSounds[i].CategoryId = ResolveCategoryId(loadedSounds[i].CategoryId);
                            _sounds.Add(loadedSounds[i]);
                        }
                    }
                    else
                    {
                        EnsureDefaultCategory();
                    }
                }
            }
            RaiseLibraryChanged();
        }

        private static float SanitizeNormalizationGain(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0.049f) return 1.0f;
            return Math.Min(10.0f, v);
        }

        private static string SafeGetFileName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try { return Path.GetFileName(path) ?? string.Empty; } catch { return path; }
        }

        private static double SanitizeDuration(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d) || d < 0.0 || d > 3599999.0) return 0.0;
            return d;
        }

        public void Save()
        {
            lock (_syncLock)
            {
                SaveInternal();
            }
        }

        private void EnsureDefaultCategory()
        {
            if (!_categories.Any(c => c.Id == SoundCategory.DefaultCategoryId))
            {
                _categories.Insert(0, new SoundCategory
                {
                    Id = SoundCategory.DefaultCategoryId,
                    Name = "Основные",
                    SortOrder = 0,
                    IsSystem = false
                });
            }
        }

        private string ResolveCategoryId(string categoryId)
        {
            if (string.IsNullOrWhiteSpace(categoryId) ||
                categoryId == SoundCategory.AllCategoryId ||
                categoryId == SoundCategory.FavoritesCategoryId)
            {
                return SoundCategory.DefaultCategoryId;
            }
            if (_categories.Any(c => c.Id == categoryId))
            {
                return categoryId;
            }
            return SoundCategory.DefaultCategoryId;
        }

        private void SaveInternal()
        {
            Directory.CreateDirectory(_dataDirectory);
            var doc = new SoundLibraryDocument
            {
                SchemaVersion = 1,
                Categories = _categories.ToList(),
                Sounds = _sounds.ToList()
            };
            string tempFile = _libraryFilePath + ".tmp";
            string json = JsonHelper.Serialize(doc);
            JsonHelper.AtomicWriteWithRetry(_libraryFilePath, tempFile, json);
        }

        private static void BackupCorruptFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Copy(path, path + ".corrupt.bak", true);
                }
            }
            catch
            {
            }
        }

        private void RaiseLibraryChanged()
        {
            var handler = LibraryChanged;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }
    }
}
