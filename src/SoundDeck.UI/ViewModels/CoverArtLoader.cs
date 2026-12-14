using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoundDeck.Core.Services;

namespace SoundDeck.UI.ViewModels
{
    /// <summary>
    /// Asynchronous, deduplicated, memory-bounded thumbnail cache for embedded audio cover art (96 px frozen BitmapImage).
    /// </summary>
    internal static class CoverArtLoader
    {
        private sealed class CacheEntry
        {
            public ImageSource Image;
        }

        private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
            new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly object InFlightLock = new object();
        private static readonly Dictionary<string, List<Action<ImageSource>>> InFlight =
            new Dictionary<string, List<Action<ImageSource>>>(StringComparer.OrdinalIgnoreCase);

        public static bool TryGetCached(string filePath, out ImageSource image)
        {
            image = null;
            if (string.IsNullOrWhiteSpace(filePath)) return true;
            CacheEntry entry;
            if (Cache.TryGetValue(filePath, out entry))
            {
                image = entry.Image;
                return true;
            }
            return false;
        }

        public static void Invalidate(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            CacheEntry removed;
            Cache.TryRemove(filePath, out removed);
        }

        public static void LoadAsync(string filePath, Action<ImageSource> onLoaded)
        {
            if (string.IsNullOrWhiteSpace(filePath) || onLoaded == null)
            {
                return;
            }

            ImageSource cached;
            if (TryGetCached(filePath, out cached))
            {
                if (cached != null)
                {
                    onLoaded(cached);
                }
                return;
            }

            bool startTask = false;
            lock (InFlightLock)
            {
                if (TryGetCached(filePath, out cached))
                {
                    if (cached != null) onLoaded(cached);
                    return;
                }

                List<Action<ImageSource>> waiters;
                if (!InFlight.TryGetValue(filePath, out waiters))
                {
                    waiters = new List<Action<ImageSource>>();
                    InFlight[filePath] = waiters;
                    startTask = true;
                }
                waiters.Add(onLoaded);
            }

            if (!startTask)
            {
                return;
            }

            Task.Run(delegate
            {
                bool shouldCache;
                ImageSource decoded = DecodeThumbnail(filePath, out shouldCache);

                List<Action<ImageSource>> callbacks;
                lock (InFlightLock)
                {
                    if (shouldCache)
                    {
                        if (Cache.Count > 1000)
                        {
                            Cache.Clear();
                        }
                        Cache[filePath] = new CacheEntry { Image = decoded };
                    }
                    InFlight.TryGetValue(filePath, out callbacks);
                    InFlight.Remove(filePath);
                }

                if (decoded == null || callbacks == null || callbacks.Count == 0)
                {
                    return;
                }

                var app = Application.Current;
                var disp = app != null ? app.Dispatcher : null;
                if (disp != null && !disp.HasShutdownStarted)
                {
                    disp.BeginInvoke(new Action(delegate
                    {
                        for (int i = 0; i < callbacks.Count; i++)
                        {
                            try { callbacks[i](decoded); } catch { }
                        }
                    }));
                }
            });
        }

        private static ImageSource DecodeThumbnail(string filePath, out bool shouldCache)
        {
            shouldCache = false;
            try
            {
                if (!File.Exists(filePath))
                {
                    return null;
                }
                // Probe readability so transient file locks aren't permanently cached as null
                using (new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { }
                shouldCache = true;

                byte[] bytes = AudioMetadataReader.ExtractCoverArtBytes(filePath);
                if (bytes == null || bytes.Length < 32)
                {
                    return null;
                }

                using (var ms = new MemoryStream(bytes))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 96;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
