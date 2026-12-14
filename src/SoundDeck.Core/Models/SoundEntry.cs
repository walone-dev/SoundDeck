using System;
using System.Runtime.Serialization;

namespace SoundDeck.Core.Models
{
    [DataContract]
    public class SoundEntry
    {
        [DataMember]
        public string Id { get; set; }

        [DataMember]
        public string Title { get; set; }

        [DataMember]
        public string FilePath { get; set; }

        [DataMember]
        public string CategoryId { get; set; }

        [DataMember]
        public double DurationSeconds { get; set; }

        [DataMember]
        public float Volume { get; set; }

        [DataMember]
        public bool IsLoopEnabled { get; set; }

        [DataMember]
        public HotkeyBinding Hotkey { get; set; }

        [DataMember]
        public int SortOrder { get; set; }

        [DataMember]
        public string AddedAtIso { get; set; }

        [DataMember]
        public bool IsFavorite { get; set; }

        [DataMember]
        public string ColorTag { get; set; }

        [DataMember]
        public float NormalizationGain { get; set; }

        [DataMember]
        public double TrimStartSeconds { get; set; }

        [DataMember]
        public double TrimEndSeconds { get; set; }

        [DataMember]
        public int FadeInMs { get; set; }

        [DataMember]
        public int FadeOutMs { get; set; }

        [DataMember]
        public float PlaybackRate { get; set; }

        [DataMember]
        public bool HoldToPlay { get; set; }

        [DataMember]
        public float MeasuredLoudnessDb { get; set; }

        [DataMember]
        public float MeasuredPeak { get; set; }

        public SoundEntry()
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
            Id = Guid.NewGuid().ToString("N");
            Title = string.Empty;
            FilePath = string.Empty;
            CategoryId = SoundCategory.DefaultCategoryId;
            Volume = 1.0f;
            Hotkey = new HotkeyBinding();
            AddedAtIso = DateTime.UtcNow.ToString("o");
            IsFavorite = false;
            ColorTag = string.Empty;
            NormalizationGain = 1.0f;
            TrimStartSeconds = 0.0;
            TrimEndSeconds = 0.0;
            FadeInMs = 0;
            FadeOutMs = 0;
            PlaybackRate = 1.0f;
            HoldToPlay = false;
            MeasuredLoudnessDb = 0f;
            MeasuredPeak = 0f;
        }

        public SoundEntry Clone()
        {
            return new SoundEntry
            {
                Id = Id,
                Title = Title,
                FilePath = FilePath,
                CategoryId = CategoryId,
                DurationSeconds = DurationSeconds,
                Volume = Volume,
                IsLoopEnabled = IsLoopEnabled,
                Hotkey = Hotkey != null ? Hotkey.Clone() : new HotkeyBinding(),
                SortOrder = SortOrder,
                AddedAtIso = AddedAtIso,
                IsFavorite = IsFavorite,
                ColorTag = ColorTag ?? string.Empty,
                NormalizationGain = NormalizationGain,
                TrimStartSeconds = TrimStartSeconds,
                TrimEndSeconds = TrimEndSeconds,
                FadeInMs = FadeInMs,
                FadeOutMs = FadeOutMs,
                PlaybackRate = PlaybackRate,
                HoldToPlay = HoldToPlay,
                MeasuredLoudnessDb = MeasuredLoudnessDb,
                MeasuredPeak = MeasuredPeak
            };
        }

        public string FormattedDuration
        {
            get
            {
                if (double.IsNaN(DurationSeconds) || double.IsInfinity(DurationSeconds) || DurationSeconds <= 0 || DurationSeconds > 3599999.0)
                {
                    return "00:00";
                }
                var ts = TimeSpan.FromSeconds(DurationSeconds);
                if (ts.TotalHours >= 1.0)
                {
                    return string.Format("{0:00}:{1:00}:{2:00}", (int)ts.TotalHours, ts.Minutes, ts.Seconds);
                }
                return ts.ToString(@"mm\:ss");
            }
        }
    }
}
