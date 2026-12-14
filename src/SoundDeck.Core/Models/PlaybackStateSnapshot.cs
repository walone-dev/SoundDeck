using System;
using System.Collections.Generic;

namespace SoundDeck.Core.Models
{
    public class PlaybackStateSnapshot
    {
        public int ActiveVoicesCount { get; set; }
        public bool IsPaused { get; set; }
        public IList<string> ActiveSoundIds { get; set; }
        public double PrimarySoundProgress { get; set; }
        public double PrimarySoundDuration { get; set; }
        public string PrimarySoundTitle { get; set; }
        public float VirtualBusPeak { get; set; }
        public float MonitorBusPeak { get; set; }
        public float MicrophonePeak { get; set; }
        public bool IsVirtualBusActive { get; set; }
        public bool IsMonitorBusActive { get; set; }
        public bool IsMicrophoneActive { get; set; }
        public bool IsApoConnected { get; set; }
        public int ApoSampleRate { get; set; }
        public int ApoChannels { get; set; }
        public int ApoActiveInstances { get; set; }
        public int ApoChildStatus { get; set; }
        public int ApoChildLastHr { get; set; }
        public bool WasMicAutoDisabledByFeedback { get; set; }
        public long StatusSequence { get; set; }
        public string StatusMessage { get; set; }

        public PlaybackStateSnapshot()
        {
            ActiveSoundIds = new List<string>();
            StatusMessage = string.Empty;
        }
    }
}
