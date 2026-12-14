using System;
using System.Collections.Generic;
using System.IO;

namespace SoundDeck.Audio.Decoders
{
    public sealed class AudioDecoderFactory
    {
        private const int MaxCacheEntries = 16;
        private const long MaxCacheBytes = 128L * 1024L * 1024L;

        private sealed class FileLockRef
        {
            public readonly object SyncObj = new object();
            public int RefCount;
        }

        private readonly IAudioDecoder[] _decoders;
        private readonly MediaFoundationAudioDecoder _mfFallback;
        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, FileLockRef> _fileDecodeLocks = new Dictionary<string, FileLockRef>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CacheEntry> _cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _lru = new LinkedList<string>();
        private long _cachedBytes;

        private sealed class CacheEntry
        {
            public DecodedAudioBuffer Buffer;
            public DateTime LastWriteUtc;
            public long FileLength;
            public long ByteSize;
            public LinkedListNode<string> LruNode;
        }

        public AudioDecoderFactory()
        {
            _mfFallback = new MediaFoundationAudioDecoder();
            _decoders = new IAudioDecoder[]
            {
                new WavAudioDecoder(),
                new OggVorbisDecoder(),
                _mfFallback
            };
        }

        public double ProbeDurationSeconds(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return 0;
            }
            for (int i = 0; i < _decoders.Length; i++)
            {
                if (_decoders[i].CanDecode(filePath))
                {
                    try
                    {
                        double d = _decoders[i].ProbeDurationSeconds(filePath);
                        if (d > 0)
                        {
                            return d;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            return 0;
        }

        public DecodedAudioBuffer DecodeCached(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException("Аудиофайл не найден.", filePath);
            }

            string fullPath = Path.GetFullPath(filePath);
            var fi = new FileInfo(fullPath);
            DateTime lastWrite = fi.LastWriteTimeUtc;
            long fileLen = fi.Length;

            FileLockRef lockRef;
            lock (_cacheLock)
            {
                CacheEntry existing;
                if (_cache.TryGetValue(fullPath, out existing))
                {
                    if (existing.LastWriteUtc == lastWrite && existing.FileLength == fileLen)
                    {
                        _lru.Remove(existing.LruNode);
                        _lru.AddFirst(existing.LruNode);
                        return existing.Buffer;
                    }
                    RemoveEntry(fullPath, existing);
                }
                if (!_fileDecodeLocks.TryGetValue(fullPath, out lockRef))
                {
                    lockRef = new FileLockRef();
                    _fileDecodeLocks[fullPath] = lockRef;
                }
                lockRef.RefCount++;
            }

            try
            {
                // Single-flight decode per file path so concurrent plays don't double-decode the same track
                lock (lockRef.SyncObj)
                {
                    var fiFresh = new FileInfo(fullPath);
                    lastWrite = fiFresh.LastWriteTimeUtc;
                    fileLen = fiFresh.Length;

                    lock (_cacheLock)
                    {
                        CacheEntry existing;
                        if (_cache.TryGetValue(fullPath, out existing) && existing.LastWriteUtc == lastWrite && existing.FileLength == fileLen)
                        {
                            _lru.Remove(existing.LruNode);
                            _lru.AddFirst(existing.LruNode);
                            return existing.Buffer;
                        }
                    }

                    DecodedAudioBuffer decoded = DecodeUncached(fullPath);
                    long sizeBytes = (long)decoded.Samples.Length * 4L;
                    if (sizeBytes <= MaxCacheBytes / 2)
                    {
                        lock (_cacheLock)
                        {
                            while ((_cache.Count >= MaxCacheEntries || _cachedBytes + sizeBytes > MaxCacheBytes) && _lru.Last != null)
                            {
                                string oldestKey = _lru.Last.Value;
                                CacheEntry oldest;
                                if (_cache.TryGetValue(oldestKey, out oldest))
                                {
                                    RemoveEntry(oldestKey, oldest);
                                }
                                else
                                {
                                    _lru.RemoveLast();
                                }
                            }

                            CacheEntry stale;
                            if (_cache.TryGetValue(fullPath, out stale))
                            {
                                RemoveEntry(fullPath, stale);
                            }

                            var node = new LinkedListNode<string>(fullPath);
                            _lru.AddFirst(node);
                            _cache[fullPath] = new CacheEntry
                            {
                                Buffer = decoded,
                                LastWriteUtc = lastWrite,
                                FileLength = fileLen,
                                ByteSize = sizeBytes,
                                LruNode = node
                            };
                            _cachedBytes += sizeBytes;
                        }
                    }

                    return decoded;
                }
            }
            finally
            {
                lock (_cacheLock)
                {
                    lockRef.RefCount--;
                    if (lockRef.RefCount <= 0)
                    {
                        _fileDecodeLocks.Remove(fullPath);
                    }
                }
            }
        }

        public DecodedAudioBuffer DecodeUncached(string filePath)
        {
            Exception lastError = null;
            bool triedMf = false;
            for (int i = 0; i < _decoders.Length; i++)
            {
                if (_decoders[i].CanDecode(filePath))
                {
                    if (ReferenceEquals(_decoders[i], _mfFallback))
                    {
                        triedMf = true;
                    }
                    try
                    {
                        return _decoders[i].Decode(filePath);
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                    }
                }
            }

            // Fallback to Media Foundation once if it hasn't already been tried
            if (!triedMf)
            {
                try
                {
                    return _mfFallback.Decode(filePath);
                }
                catch (Exception mfEx)
                {
                    throw lastError ?? mfEx;
                }
            }
            throw lastError ?? new NotSupportedException("Не удалось декодировать аудиофайл.");
        }

        public void ClearCache()
        {
            lock (_cacheLock)
            {
                _cache.Clear();
                _lru.Clear();
                _cachedBytes = 0;
            }
        }

        private void RemoveEntry(string key, CacheEntry entry)
        {
            _cache.Remove(key);
            if (entry.LruNode.List != null)
            {
                _lru.Remove(entry.LruNode);
            }
            _cachedBytes -= entry.ByteSize;
            if (_cachedBytes < 0) _cachedBytes = 0;
        }
    }
}
