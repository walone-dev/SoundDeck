using System;

namespace SoundDeck.Audio.Engine
{
    /// <summary>
    /// Bounded stereo ring buffer for live microphone frames with automatic latency capping
    /// and linear resampling when reading into an output bus of arbitrary sample rate/channels.
    /// </summary>
    public sealed class AudioRingBuffer
    {
        private float[] _stereoBuffer;
        private int _capacityFrames;
        private int _maxBufferedFrames;
        private int _targetBufferedFrames;
        private readonly int _maxLatencyMs;
        private readonly object _lock = new object();

        private int _writeFrame;
        private int _readFrame;
        private int _availableFrames;
        private int _sourceSampleRate;
        private double _fractionalPhase;

        public AudioRingBuffer(int sourceSampleRate, int maxLatencyMs)
        {
            _maxLatencyMs = Math.Max(20, Math.Min(200, maxLatencyMs));
            ConfigureForSampleRateLocked(Math.Max(8000, sourceSampleRate));
        }

        private void ConfigureForSampleRateLocked(int sampleRate)
        {
            _sourceSampleRate = sampleRate;
            _capacityFrames = Math.Max(8000, _sourceSampleRate); // 1 full second capacity
            _stereoBuffer = new float[_capacityFrames * 2];
            _maxBufferedFrames = Math.Max(512, (_sourceSampleRate * _maxLatencyMs) / 1000);
            _targetBufferedFrames = Math.Max(256, _maxBufferedFrames / 2);
            _writeFrame = 0;
            _readFrame = 0;
            _availableFrames = 0;
            _fractionalPhase = 0.0;
        }

        public int AvailableFrames
        {
            get
            {
                lock (_lock)
                {
                    return _availableFrames;
                }
            }
        }

        public void SetSourceSampleRate(int sampleRate)
        {
            int clamped = Math.Max(8000, sampleRate);
            lock (_lock)
            {
                if (_sourceSampleRate != clamped)
                {
                    ConfigureForSampleRateLocked(clamped);
                }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _writeFrame = 0;
                _readFrame = 0;
                _availableFrames = 0;
                _fractionalPhase = 0.0;
            }
        }

        public void WriteStereo(float[] interleavedStereo, int frameCount)
        {
            if (interleavedStereo == null || frameCount <= 0)
            {
                return;
            }

            lock (_lock)
            {
                for (int f = 0; f < frameCount; f++)
                {
                    int wIdx = _writeFrame * 2;
                    int sIdx = f * 2;
                    _stereoBuffer[wIdx] = interleavedStereo[sIdx];
                    _stereoBuffer[wIdx + 1] = interleavedStereo[sIdx + 1];
                    _writeFrame = (_writeFrame + 1) % _capacityFrames;
                    if (_availableFrames < _capacityFrames)
                    {
                        _availableFrames++;
                    }
                    else
                    {
                        _readFrame = (_readFrame + 1) % _capacityFrames;
                    }
                }

                // Cap latency drift if producer runs slightly faster than consumer, with short crossfade to avoid clicks
                if (_availableFrames > _maxBufferedFrames)
                {
                    int skip = _availableFrames - _targetBufferedFrames;
                    int xfade = Math.Min(64, Math.Min(skip, _targetBufferedFrames));
                    int oldStart = _readFrame;
                    int newStart = (_readFrame + skip) % _capacityFrames;
                    for (int i = 0; i < xfade; i++)
                    {
                        float t = (i + 1) / (float)(xfade + 1);
                        int oIdx = ((oldStart + i) % _capacityFrames) * 2;
                        int nIdx = ((newStart + i) % _capacityFrames) * 2;
                        _stereoBuffer[nIdx] = _stereoBuffer[oIdx] * (1.0f - t) + _stereoBuffer[nIdx] * t;
                        _stereoBuffer[nIdx + 1] = _stereoBuffer[oIdx + 1] * (1.0f - t) + _stereoBuffer[nIdx + 1] * t;
                    }
                    _readFrame = newStart;
                    _availableFrames -= skip;
                }
            }
        }

        public void ReadResampledAdd(float[] dstBuffer, int dstFrames, int dstSampleRate, int dstChannels, float gain)
        {
            if (dstFrames <= 0)
            {
                return;
            }
            if (gain <= 0.0001f)
            {
                Clear();
                return;
            }

            lock (_lock)
            {
                if (_availableFrames < 2)
                {
                    return;
                }

                double step = _sourceSampleRate / (double)dstSampleRate;
                double pos = _fractionalPhase;

                for (int f = 0; f < dstFrames; f++)
                {
                    int intPos = (int)pos;
                    if (intPos + 1 >= _availableFrames)
                    {
                        // Consume what we advanced and stop cleanly without corrupting fractional phase
                        int consumed = Math.Min(intPos, _availableFrames);
                        _readFrame = (_readFrame + consumed) % _capacityFrames;
                        _availableFrames -= consumed;
                        double rem = pos - consumed;
                        _fractionalPhase = rem < 0.0 ? 0.0 : (rem >= 1.0 ? 0.0 : rem);
                        return;
                    }

                    int idx0 = ((_readFrame + intPos) % _capacityFrames) * 2;
                    int idx1 = ((_readFrame + intPos + 1) % _capacityFrames) * 2;
                    float frac = (float)(pos - intPos);

                    float l = _stereoBuffer[idx0] + (_stereoBuffer[idx1] - _stereoBuffer[idx0]) * frac;
                    float r = _stereoBuffer[idx0 + 1] + (_stereoBuffer[idx1 + 1] - _stereoBuffer[idx0 + 1]) * frac;

                    int dOff = f * dstChannels;
                    if (dstChannels == 1)
                    {
                        dstBuffer[dOff] += (l + r) * 0.5f * gain;
                    }
                    else
                    {
                        dstBuffer[dOff] += l * gain;
                        dstBuffer[dOff + 1] += r * gain;
                    }

                    pos += step;
                }

                int advance = (int)pos;
                if (advance > _availableFrames)
                {
                    advance = _availableFrames;
                }
                _readFrame = (_readFrame + advance) % _capacityFrames;
                _availableFrames -= advance;
                _fractionalPhase = pos - advance;
            }
        }
    }
}
