using System;
using SoundDeck.Audio.Decoders;

namespace SoundDeck.Audio.Engine
{
    public enum RenderBusSlot
    {
        VirtualDiscord = 0,
        LocalMonitor = 1
    }

    public sealed class SoundVoice
    {
        private sealed class BusState
        {
            public readonly object LockObj = new object();
            public double FrameCursor;
            public bool PendingFadeIn = true;
            public bool PendingShortFadeIn;
            public int FadeInRemaining;
            public int FadeInTotal;
            public int FadeOutRemaining;
            public int FadeOutTotal;
            public float SmoothedVolume;
            public bool VolumeInitialized;
            public bool StopInitialized;
            public volatile bool Completed;
        }

        private readonly string _soundId;
        private readonly string _title;
        private readonly DecodedAudioBuffer _buffer;
        private readonly BusState[] _buses;
        private readonly double _startFrame;
        private readonly double _endFrame;
        private readonly int _fadeInMs;
        private readonly int _fadeOutMs;
        private readonly float _playbackRate;
        private readonly bool _allowVirtualBus;
        private readonly float _measuredLoudnessDb;
        private readonly float _measuredPeak;
        private readonly float _manualNormGain;

        private volatile float _baseVolume;
        private volatile float _loudnessGain;
        private volatile bool _isLoopEnabled;
        private volatile bool _stopRequested;

        public string SoundId { get { return _soundId; } }
        public string Title { get { return _title; } }
        public bool IsActiveOnBus(RenderBusSlot slot) { return !_buses[(int)slot].Completed; }
        public double DurationSeconds
        {
            get
            {
                double frames = Math.Max(0.0, _endFrame - _startFrame);
                return (frames / _buffer.SampleRate) / (_playbackRate > 0.1f ? _playbackRate : 1.0f);
            }
        }

        public SoundVoice(
            string soundId,
            string title,
            DecodedAudioBuffer buffer,
            float volume,
            bool isLoopEnabled,
            bool virtualEnabled,
            bool monitorEnabled,
            double trimStartSeconds = 0.0,
            double trimEndSeconds = 0.0,
            int fadeInMs = 0,
            int fadeOutMs = 0,
            float playbackRate = 1.0f,
            bool allowVirtualBus = true,
            float loudnessGain = 1.0f,
            float measuredLoudnessDb = 0f,
            float measuredPeak = 0f,
            float manualNormGain = 1.0f)
        {
            _soundId = soundId;
            _title = title;
            _buffer = buffer;
            _baseVolume = ClampVolume(volume);
            _loudnessGain = ClampVolume(loudnessGain);
            _allowVirtualBus = allowVirtualBus;
            _measuredLoudnessDb = measuredLoudnessDb;
            _measuredPeak = measuredPeak;
            _manualNormGain = ClampVolume(manualNormGain);
            _isLoopEnabled = isLoopEnabled;

            double totalFrames = _buffer.FrameCount;
            double sFrame = (trimStartSeconds > 0 && !double.IsNaN(trimStartSeconds) && !double.IsInfinity(trimStartSeconds))
                ? Math.Min(totalFrames, trimStartSeconds * _buffer.SampleRate)
                : 0.0;
            double eFrame = (trimEndSeconds > 0 && !double.IsNaN(trimEndSeconds) && !double.IsInfinity(trimEndSeconds))
                ? Math.Min(totalFrames, trimEndSeconds * _buffer.SampleRate)
                : totalFrames;
            if (eFrame <= sFrame + 1.0)
            {
                sFrame = 0.0;
                eFrame = totalFrames;
            }
            _startFrame = sFrame;
            _endFrame = eFrame;
            _fadeInMs = Math.Max(0, Math.Min(10000, fadeInMs));
            _fadeOutMs = Math.Max(0, Math.Min(10000, fadeOutMs));
            _playbackRate = (float.IsNaN(playbackRate) || float.IsInfinity(playbackRate) || playbackRate < 0.5f)
                ? 1.0f : Math.Min(2.0f, playbackRate);

            _buses = new[] { new BusState { FrameCursor = _startFrame }, new BusState { FrameCursor = _startFrame } };
            _buses[0].Completed = !virtualEnabled || _buffer.FrameCount == 0;
            _buses[1].Completed = !monitorEnabled || _buffer.FrameCount == 0;
        }

        public void MarkBusDisabled(RenderBusSlot slot)
        {
            BusState st = _buses[(int)slot];
            lock (st.LockObj)
            {
                st.Completed = true;
            }
        }

        public void EnableBusSynced(RenderBusSlot targetSlot)
        {
            if (_stopRequested || _buffer.FrameCount == 0)
            {
                return;
            }
            if (targetSlot == RenderBusSlot.VirtualDiscord && !_allowVirtualBus)
            {
                return;
            }

            BusState other = _buses[targetSlot == RenderBusSlot.LocalMonitor ? 0 : 1];
            double syncedCursor;
            bool otherActive;
            lock (other.LockObj)
            {
                otherActive = !other.Completed;
                syncedCursor = other.FrameCursor;
            }
            if (!otherActive)
            {
                return;
            }

            BusState target = _buses[(int)targetSlot];
            lock (target.LockObj)
            {
                if (target.Completed)
                {
                    target.FrameCursor = Math.Max(_startFrame, Math.Min(_endFrame, syncedCursor));
                    target.PendingFadeIn = false;
                    target.PendingShortFadeIn = true;
                    target.Completed = false;
                }
            }
        }

        public void UpdateLoudnessMatch(bool enableAutoLoudnessMatch, float targetLoudnessDb)
        {
            if (enableAutoLoudnessMatch && _measuredLoudnessDb > 1.0f)
            {
                _loudnessGain = ClampVolume(AudioEngine.ComputeGainForTargetDb(_measuredLoudnessDb, _measuredPeak, targetLoudnessDb));
            }
            else
            {
                _loudnessGain = _manualNormGain;
            }
        }

        public bool IsCompletedOnAllBuses(bool virtualActive, bool monitorActive)
        {
            bool vDone = !virtualActive || _buses[0].Completed;
            bool mDone = !monitorActive || _buses[1].Completed;
            return vDone && mDone;
        }

        public double GetPrimaryPositionSeconds(bool monitorActive)
        {
            BusState st = monitorActive && !_buses[1].Completed ? _buses[1] : _buses[0];
            lock (st.LockObj)
            {
                double relFrames = Math.Max(0.0, st.FrameCursor - _startFrame);
                return (relFrames / _buffer.SampleRate) / (_playbackRate > 0.1f ? _playbackRate : 1.0f);
            }
        }

        public void UpdateParameters(float volume, bool isLoopEnabled)
        {
            _baseVolume = ClampVolume(volume);
            _isLoopEnabled = isLoopEnabled;
        }

        public bool IsStopping
        {
            get { return _stopRequested; }
        }

        public void RequestStop()
        {
            _stopRequested = true;
        }

        public void SeekSeconds(double seconds)
        {
            double clamped = Math.Max(0.0, Math.Min(DurationSeconds, seconds));
            double framePos = _startFrame + clamped * _playbackRate * _buffer.SampleRate;
            if (framePos > _endFrame) framePos = _endFrame;
            for (int i = 0; i < _buses.Length; i++)
            {
                BusState st = _buses[i];
                lock (st.LockObj)
                {
                    if (!st.Completed)
                    {
                        st.FrameCursor = framePos;
                        st.PendingFadeIn = false;
                        st.PendingShortFadeIn = true;
                    }
                }
            }
        }

        public void RenderBlock(
            RenderBusSlot slot,
            float[] dstBuffer,
            int frameCount,
            int dstSampleRate,
            int dstChannels,
            float busGain)
        {
            BusState st = _buses[(int)slot];
            if (st.Completed || _buffer.FrameCount == 0)
            {
                return;
            }

            lock (st.LockObj)
            {
                if (st.Completed)
                {
                    return;
                }

                int sr = dstSampleRate > 0 ? dstSampleRate : 48000;
                if (st.PendingFadeIn || st.PendingShortFadeIn)
                {
                    int fadeInMs = st.PendingFadeIn ? (_fadeInMs > 3 ? _fadeInMs : 3) : 3;
                    st.PendingFadeIn = false;
                    st.PendingShortFadeIn = false;
                    int fadeInFrames = Math.Max(32, (int)((sr * (long)fadeInMs) / 1000));
                    st.FadeInTotal = fadeInFrames;
                    st.FadeInRemaining = fadeInFrames;
                }

                if (_stopRequested && !st.StopInitialized)
                {
                    st.StopInitialized = true;
                    int fadeOutFrames = Math.Max(64, (sr * 6) / 1000); // ~6 ms click-free stop fade-out
                    st.FadeOutTotal = fadeOutFrames;
                    st.FadeOutRemaining = fadeOutFrames;
                }

                double step = (_buffer.SampleRate / (double)sr) * _playbackRate;
                double spanFrames = Math.Max(1.0, _endFrame - _startFrame);
                double tailFadeSrcFrames = _fadeOutMs > 0 ? (_fadeOutMs * 0.001 * _buffer.SampleRate * _playbackRate) : 0.0;
                double cursor = st.FrameCursor;
                int fadeInRem = st.FadeInRemaining;
                int fadeInTot = st.FadeInTotal > 0 ? st.FadeInTotal : 1;
                int fadeOutRem = st.FadeOutRemaining;
                int fadeOutTot = st.FadeOutTotal > 0 ? st.FadeOutTotal : 1;
                bool stopping = st.StopInitialized;
                bool completed = false;
                float targetVol = ClampVolume(_baseVolume * _loudnessGain);
                float curVol = st.VolumeInitialized ? st.SmoothedVolume : targetVol;
                st.VolumeInitialized = true;
                float volSmoothCoeff = (float)(1.0 - Math.Exp(-1.0 / (0.005 * sr))); // ~5 ms anti-zipper
                bool loop = _isLoopEnabled;

                for (int f = 0; f < frameCount; f++)
                {
                    if (cursor >= _endFrame)
                    {
                        if (loop && !stopping)
                        {
                            cursor = _startFrame + ((cursor - _startFrame) % spanFrames);
                        }
                        else
                        {
                            completed = true;
                            break;
                        }
                    }

                    curVol += (targetVol - curVol) * volSmoothCoeff;
                    float env = 1.0f;
                    if (fadeInRem > 0)
                    {
                        env *= (fadeInTot - fadeInRem) / (float)fadeInTot;
                        fadeInRem--;
                    }
                    if (!loop && tailFadeSrcFrames > 1.0)
                    {
                        double remSrc = _endFrame - cursor;
                        if (remSrc < tailFadeSrcFrames)
                        {
                            env *= (float)Math.Max(0.0, remSrc / tailFadeSrcFrames);
                        }
                    }
                    if (stopping)
                    {
                        if (fadeOutRem <= 0)
                        {
                            completed = true;
                            break;
                        }
                        env *= fadeOutRem / (float)fadeOutTot;
                        fadeOutRem--;
                    }

                    float gain = curVol * busGain * env;
                    if (gain > 0.0001f)
                    {
                        AudioResampler.MixResampledFrame(_buffer, cursor, dstChannels, gain, dstBuffer, f * dstChannels);
                    }

                    cursor += step;
                }

                st.FrameCursor = cursor;
                st.FadeInRemaining = fadeInRem;
                st.FadeOutRemaining = fadeOutRem;
                st.SmoothedVolume = curVol;
                if (completed)
                {
                    st.Completed = true;
                }
            }
        }

        private static float ClampVolume(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v))
            {
                return 1.0f;
            }
            return v < 0f ? 0f : (v > 10.0f ? 10.0f : v);
        }
    }
}
