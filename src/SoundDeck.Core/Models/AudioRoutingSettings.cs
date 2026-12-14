using System;
using System.Runtime.Serialization;

namespace SoundDeck.Core.Models
{
    public enum AudioOutputMode
    {
        DirectMicrophoneApo = 0,
        VirtualCable = 1
    }

    public enum SoundPlaybackMode
    {
        Restart = 0,
        ToggleStop = 1,
        Overlap = 2
    }

    public enum ApoHookMode
    {
        EndpointEfx = 0,
        CompositeEndpointEfx = 1,
        StreamSfx = 2,
        LegacyLfx = 3
    }

    public enum MicrophoneChannelMode
    {
        Stereo = 0,
        MonoSum = 1,
        LeftOnly = 2,
        RightOnly = 3
    }

    [DataContract]
    public class AudioRoutingSettings
    {
        [DataMember]
        public AudioOutputMode OutputMode { get; set; }

        [DataMember]
        public SoundPlaybackMode PlaybackMode { get; set; }

        [DataMember]
        public bool SingleSoundOnly { get; set; }

        [DataMember]
        public bool PreferCompositeSfxApo { get; set; }

        [DataMember]
        public ApoHookMode ApoHookMode { get; set; }

        [DataMember]
        public string VirtualOutputDeviceId { get; set; }

        [DataMember]
        public string MonitorOutputDeviceId { get; set; }

        [DataMember]
        public string MicrophoneDeviceId { get; set; }

        [DataMember]
        public bool EnableVirtualOutput { get; set; }

        [DataMember]
        public bool EnableLocalMonitor { get; set; }

        [DataMember]
        public bool EnableMicrophoneMix { get; set; }

        [DataMember]
        public bool MonitorOwnMicrophone { get; set; }

        [DataMember]
        public bool IsMicrophoneMuted { get; set; }

        [DataMember]
        public float MasterVolume { get; set; }

        [DataMember]
        public float VirtualOutputVolume { get; set; }

        [DataMember]
        public float LocalMonitorVolume { get; set; }

        [DataMember]
        public float MicrophoneVolume { get; set; }

        [DataMember]
        public float MicrophoneMonitorVolume { get; set; }

        [DataMember]
        public float MicrophoneNoiseGateDb { get; set; }

        [DataMember]
        public int BufferLatencyMs { get; set; }

        [DataMember]
        public MicrophoneChannelMode MicChannelMode { get; set; }

        [DataMember]
        public bool AutoDuckMicWhilePlaying { get; set; }

        [DataMember]
        public float AutoDuckMicLevel { get; set; }

        [DataMember]
        public bool AutoDuckSoundsWhenSpeaking { get; set; }

        [DataMember]
        public bool EnableAutoLoudnessMatch { get; set; }

        [DataMember]
        public float TargetLoudnessDb { get; set; }

        public AudioRoutingSettings()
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
            OutputMode = AudioOutputMode.DirectMicrophoneApo;
            PlaybackMode = SoundPlaybackMode.Restart;
            SingleSoundOnly = false;
            PreferCompositeSfxApo = false;
            ApoHookMode = ApoHookMode.EndpointEfx;
            VirtualOutputDeviceId = string.Empty;
            MonitorOutputDeviceId = string.Empty;
            MicrophoneDeviceId = string.Empty;
            EnableVirtualOutput = true;
            EnableLocalMonitor = true;
            EnableMicrophoneMix = true;
            MonitorOwnMicrophone = false;
            IsMicrophoneMuted = false;
            MasterVolume = 1.0f;
            VirtualOutputVolume = 1.0f;
            LocalMonitorVolume = 0.85f;
            MicrophoneVolume = 1.0f;
            MicrophoneMonitorVolume = 0.50f;
            MicrophoneNoiseGateDb = -60.0f;
            BufferLatencyMs = 20;
            MicChannelMode = MicrophoneChannelMode.Stereo;
            AutoDuckMicWhilePlaying = false;
            AutoDuckMicLevel = 0.25f;
            AutoDuckSoundsWhenSpeaking = false;
            EnableAutoLoudnessMatch = true;
            TargetLoudnessDb = 87.0f;
        }

        public void Sanitize()
        {
            if (!Enum.IsDefined(typeof(AudioOutputMode), OutputMode)) OutputMode = AudioOutputMode.DirectMicrophoneApo;
            if (!Enum.IsDefined(typeof(SoundPlaybackMode), PlaybackMode)) PlaybackMode = SoundPlaybackMode.Restart;
            if (!Enum.IsDefined(typeof(ApoHookMode), ApoHookMode)) ApoHookMode = ApoHookMode.EndpointEfx;
            if (!Enum.IsDefined(typeof(MicrophoneChannelMode), MicChannelMode)) MicChannelMode = MicrophoneChannelMode.Stereo;
            if (VirtualOutputDeviceId == null) VirtualOutputDeviceId = string.Empty;
            if (MonitorOutputDeviceId == null) MonitorOutputDeviceId = string.Empty;
            if (MicrophoneDeviceId == null) MicrophoneDeviceId = string.Empty;
            MasterVolume = ClampFloat(MasterVolume, 0f, 2.0f, 1.0f);
            VirtualOutputVolume = ClampFloat(VirtualOutputVolume, 0f, 2.0f, 1.0f);
            LocalMonitorVolume = ClampFloat(LocalMonitorVolume, 0f, 2.0f, 0.85f);
            MicrophoneVolume = ClampFloat(MicrophoneVolume, 0f, 2.0f, 1.0f);
            MicrophoneMonitorVolume = ClampFloat(MicrophoneMonitorVolume, 0f, 2.0f, 0.50f);
            MicrophoneNoiseGateDb = ClampFloat(MicrophoneNoiseGateDb, -60.0f, -10.0f, -60.0f);
            AutoDuckMicLevel = ClampFloat(AutoDuckMicLevel, 0.0f, 1.0f, 0.25f);
            TargetLoudnessDb = ClampFloat(TargetLoudnessDb, 40.0f, 110.0f, 87.0f);
            if (BufferLatencyMs < 10 || BufferLatencyMs > 100) BufferLatencyMs = 20;
        }

        private static float ClampFloat(float v, float min, float max, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return v < min ? min : (v > max ? max : v);
        }

        public AudioRoutingSettings Clone()
        {
            return new AudioRoutingSettings
            {
                OutputMode = OutputMode,
                PlaybackMode = PlaybackMode,
                SingleSoundOnly = SingleSoundOnly,
                PreferCompositeSfxApo = PreferCompositeSfxApo,
                ApoHookMode = ApoHookMode,
                VirtualOutputDeviceId = VirtualOutputDeviceId,
                MonitorOutputDeviceId = MonitorOutputDeviceId,
                MicrophoneDeviceId = MicrophoneDeviceId,
                EnableVirtualOutput = EnableVirtualOutput,
                EnableLocalMonitor = EnableLocalMonitor,
                EnableMicrophoneMix = EnableMicrophoneMix,
                MonitorOwnMicrophone = MonitorOwnMicrophone,
                IsMicrophoneMuted = IsMicrophoneMuted,
                MasterVolume = MasterVolume,
                VirtualOutputVolume = VirtualOutputVolume,
                LocalMonitorVolume = LocalMonitorVolume,
                MicrophoneVolume = MicrophoneVolume,
                MicrophoneMonitorVolume = MicrophoneMonitorVolume,
                MicrophoneNoiseGateDb = MicrophoneNoiseGateDb,
                BufferLatencyMs = BufferLatencyMs,
                MicChannelMode = MicChannelMode,
                AutoDuckMicWhilePlaying = AutoDuckMicWhilePlaying,
                AutoDuckMicLevel = AutoDuckMicLevel,
                AutoDuckSoundsWhenSpeaking = AutoDuckSoundsWhenSpeaking,
                EnableAutoLoudnessMatch = EnableAutoLoudnessMatch,
                TargetLoudnessDb = TargetLoudnessDb
            };
        }
    }
}
