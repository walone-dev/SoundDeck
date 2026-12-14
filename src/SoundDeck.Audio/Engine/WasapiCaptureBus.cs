using System;
using System.Runtime.InteropServices;
using System.Threading;
using SoundDeck.Audio.Wasapi;
using SoundDeck.Core.Models;

namespace SoundDeck.Audio.Engine
{
    /// <summary>
    /// Low-latency WASAPI shared-mode microphone capture worker with format conversion,
    /// optional RMS noise gate, peak metering, and dual ring buffer distribution.
    /// </summary>
    public sealed class WasapiCaptureBus : IDisposable
    {
        private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        private const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

        private sealed class CaptureScratch
        {
            public float[] FloatBuf;
            public short[] Pcm16;
            public byte[] Pcm24;
            public int[] Pcm32;
            public float GateEnvelope;
            public bool GateOpen;
            public int GateHoldFramesRemaining;
        }

        private readonly AudioDeviceService _deviceService;
        private readonly AudioRingBuffer _virtualRing;
        private readonly AudioRingBuffer _monitorRing;
        private readonly object _lifecycleLock = new object();

        private Thread _workerThread;
        private long _generation;
        private volatile bool _stopSignal;
        private volatile bool _isRunning;
        private volatile float _peakLevel;
        private volatile float _noiseGateDb = -60.0f;
        private volatile bool _isMuted;
        private volatile bool _feedVirtual = true;
        private volatile bool _feedMonitor;
        private volatile MicrophoneChannelMode _micChannelMode = MicrophoneChannelMode.Stereo;
        private volatile string _activeDeviceId = string.Empty;
        private int _latencyMs = 20;

        public event EventHandler<string> CaptureFailed;

        public bool IsRunning { get { return _isRunning; } }
        public float PeakLevel { get { return _peakLevel; } }
        public string ActiveDeviceId { get { return _activeDeviceId; } }

        public WasapiCaptureBus(AudioDeviceService deviceService, AudioRingBuffer virtualRing, AudioRingBuffer monitorRing)
        {
            _deviceService = deviceService;
            _virtualRing = virtualRing;
            _monitorRing = monitorRing;
        }

        public void UpdateProcessingOptions(bool isMuted, bool feedVirtual, bool feedMonitor, float noiseGateDb, MicrophoneChannelMode micChannelMode = MicrophoneChannelMode.Stereo)
        {
            _isMuted = isMuted;
            _feedVirtual = feedVirtual;
            _feedMonitor = feedMonitor;
            _noiseGateDb = noiseGateDb;
            _micChannelMode = micChannelMode;
        }

        public bool Start(string deviceId, int latencyMs)
        {
            lock (_lifecycleLock)
            {
                StopInternal();

                _latencyMs = Math.Max(10, Math.Min(100, latencyMs));
                string requestedId = deviceId ?? string.Empty;
                _activeDeviceId = requestedId;
                _stopSignal = false;
                _virtualRing.Clear();
                _monitorRing.Clear();
                long myGen = Interlocked.Increment(ref _generation);

                var startLock = new object();
                bool signaled = false;
                bool startedOk = false;

                _workerThread = new Thread(delegate()
                {
                    RunCaptureLoop(myGen, requestedId, startLock, ref signaled, ref startedOk);
                });
                _workerThread.IsBackground = true;
                _workerThread.Name = "SoundDeck_MicCapture";
                _workerThread.Start();

                lock (startLock)
                {
                    if (!signaled)
                    {
                        Monitor.Wait(startLock, 2500);
                    }
                    if (!startedOk)
                    {
                        _stopSignal = true;
                    }
                    return startedOk;
                }
            }
        }

        public void Stop()
        {
            lock (_lifecycleLock)
            {
                StopInternal();
            }
        }

        private void StopInternal()
        {
            _stopSignal = true;
            if (_workerThread != null)
            {
                if (_workerThread.IsAlive)
                {
                    _workerThread.Join(1000);
                }
                _workerThread = null;
            }
            _isRunning = false;
            _peakLevel = 0f;
            _virtualRing.Clear();
            _monitorRing.Clear();
        }

        private void RunCaptureLoop(long myGen, string requestedDeviceId, object startLock, ref bool startSignaled, ref bool startedOk)
        {
            IMMDevice device = null;
            IAudioClient audioClient = null;
            IAudioCaptureClient captureClient = null;
            IntPtr mixFormatPtr = IntPtr.Zero;
            IntPtr eventHandle = IntPtr.Zero;
            IntPtr avrtHandle = IntPtr.Zero;
            bool signaled = false;
            string failureMessage = null;
            var scratch = new CaptureScratch();
            int comInitHr = NativeMethods.CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED
            bool comInitialized = (comInitHr == 0 || comInitHr == 1);

            try
            {
                device = AudioDeviceService.OpenEndpointDeviceOnCurrentThread(requestedDeviceId, EDataFlow.Capture);
                if (device == null)
                {
                    failureMessage = "Выбранный микрофон недоступен.";
                    return;
                }

                // Resolve actual endpoint GUID even when default microphone ("") was requested
                string resolvedId;
                if (device.GetId(out resolvedId) == 0 && !string.IsNullOrEmpty(resolvedId))
                {
                    _activeDeviceId = resolvedId;
                }

                object clientObj;
                Guid iidClient = WasapiGuids.IID_IAudioClient;
                int hr = device.Activate(ref iidClient, 23, IntPtr.Zero, out clientObj);
                Marshal.ThrowExceptionForHR(hr);
                audioClient = (IAudioClient)clientObj;

                hr = audioClient.GetMixFormat(out mixFormatPtr);
                Marshal.ThrowExceptionForHR(hr);
                WasapiWaveFormat format = WasapiWaveFormat.FromPointer(mixFormatPtr);

                _virtualRing.SetSourceSampleRate(format.SampleRate);
                _monitorRing.SetSourceSampleRate(format.SampleRate);

                long defaultPeriod, minPeriod;
                audioClient.GetDevicePeriod(out defaultPeriod, out minPeriod);
                long requestedDuration = Math.Max(minPeriod, (long)_latencyMs * 10000L);

                bool useEventMode = true;
                hr = audioClient.Initialize(AudioClientShareMode.Shared, (int)AudioClientStreamFlags.EventCallback, requestedDuration, 0, mixFormatPtr, IntPtr.Zero);
                if (hr != 0)
                {
                    // Per MSDN WASAPI contract, release failed IAudioClient and re-activate before retrying
                    try { Marshal.ReleaseComObject(audioClient); } catch { }
                    audioClient = null;
                    hr = device.Activate(ref iidClient, 23, IntPtr.Zero, out clientObj);
                    Marshal.ThrowExceptionForHR(hr);
                    audioClient = (IAudioClient)clientObj;

                    useEventMode = false;
                    hr = audioClient.Initialize(AudioClientShareMode.Shared, 0, requestedDuration, 0, mixFormatPtr, IntPtr.Zero);
                    Marshal.ThrowExceptionForHR(hr);
                }

                object capObj;
                Guid iidCapture = WasapiGuids.IID_IAudioCaptureClient;
                hr = audioClient.GetService(ref iidCapture, out capObj);
                Marshal.ThrowExceptionForHR(hr);
                captureClient = (IAudioCaptureClient)capObj;

                if (useEventMode)
                {
                    eventHandle = NativeMethods.CreateEvent(IntPtr.Zero, false, false, null);
                    if (audioClient.SetEventHandle(eventHandle) != 0)
                    {
                        useEventMode = false;
                    }
                }

                if (_stopSignal || Interlocked.Read(ref _generation) != myGen)
                {
                    return;
                }

                uint taskIdx = 0;
                avrtHandle = NativeMethods.AvSetMmThreadCharacteristics("Pro Audio", out taskIdx);

                hr = audioClient.Start();
                Marshal.ThrowExceptionForHR(hr);

                _isRunning = true;
                lock (startLock)
                {
                    startedOk = true;
                    startSignaled = true;
                    Monitor.PulseAll(startLock);
                }
                signaled = true;

                float[] stereoScratch = new float[4096 * 2];
                int sleepMs = Math.Max(2, _latencyMs / 2);
                bool fatalError = false;

                while (!_stopSignal && !fatalError && Interlocked.Read(ref _generation) == myGen)
                {
                    if (useEventMode && eventHandle != IntPtr.Zero)
                    {
                        NativeMethods.WaitForSingleObject(eventHandle, 100);
                    }
                    else
                    {
                        Thread.Sleep(sleepMs);
                    }

                    if (_stopSignal || Interlocked.Read(ref _generation) != myGen)
                    {
                        break;
                    }

                    while (!_stopSignal && Interlocked.Read(ref _generation) == myGen)
                    {
                        uint packetSize;
                        hr = captureClient.GetNextPacketSize(out packetSize);
                        if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                        {
                            failureMessage = "Микрофон был отключён.";
                            fatalError = true;
                            break;
                        }
                        if (hr != 0)
                        {
                            failureMessage = string.Format("Ошибка захвата микрофона (0x{0:X8}).", hr);
                            fatalError = true;
                            break;
                        }
                        if (packetSize == 0)
                        {
                            break;
                        }

                        IntPtr dataPtr;
                        uint framesToRead;
                        uint flags;
                        ulong devPos, qpcPos;
                        hr = captureClient.GetBuffer(out dataPtr, out framesToRead, out flags, out devPos, out qpcPos);
                        if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                        {
                            failureMessage = "Микрофон был отключён.";
                            fatalError = true;
                            break;
                        }
                        if (hr != 0)
                        {
                            failureMessage = string.Format("Ошибка буфера микрофона (0x{0:X8}).", hr);
                            fatalError = true;
                            break;
                        }

                        try
                        {
                            int frames = (int)framesToRead;
                            if (frames > 0)
                            {
                                if (stereoScratch.Length < frames * 2)
                                {
                                    stereoScratch = new float[frames * 2];
                                }

                                if (_isMuted || (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero)
                                {
                                    Array.Clear(stereoScratch, 0, frames * 2);
                                    _peakLevel = 0f;
                                    scratch.GateEnvelope = 0f;
                                    scratch.GateOpen = false;
                                    scratch.GateHoldFramesRemaining = 0;
                                }
                                else
                                {
                                    ReadToStereoFloat(dataPtr, frames, format, stereoScratch, scratch, _micChannelMode);
                                    ApplyNoiseGateAndPeak(stereoScratch, frames, format.SampleRate, scratch);
                                }

                                if (_feedVirtual)
                                {
                                    _virtualRing.WriteStereo(stereoScratch, frames);
                                }
                                if (_feedMonitor)
                                {
                                    _monitorRing.WriteStereo(stereoScratch, frames);
                                }
                            }
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(framesToRead);
                        }
                    }
                }

                try { audioClient.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                failureMessage = "Ошибка захвата микрофона: " + ex.Message;
            }
            finally
            {
                if (Interlocked.Read(ref _generation) == myGen)
                {
                    _isRunning = false;
                    _peakLevel = 0f;
                }
                if (!signaled)
                {
                    lock (startLock)
                    {
                        startSignaled = true;
                        Monitor.PulseAll(startLock);
                    }
                }
                if (avrtHandle != IntPtr.Zero)
                {
                    NativeMethods.AvRevertMmThreadCharacteristics(avrtHandle);
                }
                if (eventHandle != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(eventHandle);
                }
                if (mixFormatPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(mixFormatPtr);
                }
                if (captureClient != null)
                {
                    try { Marshal.ReleaseComObject(captureClient); } catch { }
                }
                if (audioClient != null)
                {
                    try { Marshal.ReleaseComObject(audioClient); } catch { }
                }
                if (device != null)
                {
                    try { Marshal.ReleaseComObject(device); } catch { }
                }
                if (comInitialized)
                {
                    NativeMethods.CoUninitialize();
                }
                if (failureMessage != null && Interlocked.Read(ref _generation) == myGen)
                {
                    RaiseCaptureFailed(failureMessage);
                }
            }
        }

        private void ApplyNoiseGateAndPeak(float[] stereo, int frames, int sampleRate, CaptureScratch scratch)
        {
            float peak = 0f;
            double sumSq = 0.0;
            int total = frames * 2;
            for (int i = 0; i < total; i++)
            {
                float s = stereo[i];
                if (float.IsNaN(s) || float.IsInfinity(s))
                {
                    s = 0f;
                    stereo[i] = 0f;
                }
                float a = s < 0f ? -s : s;
                if (a > peak) peak = a;
                sumSq += s * s;
            }
            _peakLevel = peak;

            float gateDb = _noiseGateDb;
            if (gateDb <= -59.5f)
            {
                scratch.GateEnvelope = 1.0f;
                scratch.GateOpen = true;
                return;
            }

            // True RMS noise gate with 5 dB hysteresis + 150 ms hold time to prevent syllable chattering
            int sr = sampleRate > 0 ? sampleRate : 48000;
            float rms = total > 0 ? (float)Math.Sqrt(sumSq / total) : 0f;
            float openThreshold = (float)Math.Pow(10.0, gateDb / 20.0);
            float closeThreshold = (float)Math.Pow(10.0, (gateDb - 5.0) / 20.0);
            int holdFrames = Math.Max(1, (sr * 150) / 1000);

            if (rms >= openThreshold)
            {
                scratch.GateOpen = true;
                scratch.GateHoldFramesRemaining = holdFrames;
            }
            else if (scratch.GateOpen)
            {
                if (rms >= closeThreshold)
                {
                    scratch.GateHoldFramesRemaining = holdFrames;
                }
                else if (scratch.GateHoldFramesRemaining > frames)
                {
                    scratch.GateHoldFramesRemaining -= frames;
                }
                else
                {
                    scratch.GateHoldFramesRemaining = 0;
                    scratch.GateOpen = false;
                }
            }

            float target = scratch.GateOpen ? 1.0f : 0.0f;
            float attackCoeff = (float)(1.0 - Math.Exp(-1.0 / (0.004 * sr)));
            float releaseCoeff = (float)(1.0 - Math.Exp(-1.0 / (0.080 * sr)));
            float env = scratch.GateEnvelope;

            for (int f = 0; f < frames; f++)
            {
                float coeff = target > env ? attackCoeff : releaseCoeff;
                env += (target - env) * coeff;
                stereo[f * 2] *= env;
                stereo[f * 2 + 1] *= env;
            }
            scratch.GateEnvelope = env;
        }

        private static void ReadToStereoFloat(IntPtr srcPtr, int frames, WasapiWaveFormat fmt, float[] dstStereo, CaptureScratch scratch, MicrophoneChannelMode channelMode)
        {
            int ch = fmt.Channels;
            int count = frames * ch;

            if (scratch.FloatBuf == null || scratch.FloatBuf.Length < count)
            {
                scratch.FloatBuf = new float[count];
            }
            float[] floatBuf = scratch.FloatBuf;

            if (fmt.IsFloat && fmt.BitsPerSample == 32)
            {
                Marshal.Copy(srcPtr, floatBuf, 0, count);
                MapChannelsToStereo(floatBuf, frames, ch, dstStereo, channelMode);
                return;
            }

            if (fmt.BitsPerSample == 16)
            {
                if (scratch.Pcm16 == null || scratch.Pcm16.Length < count) scratch.Pcm16 = new short[count];
                Marshal.Copy(srcPtr, scratch.Pcm16, 0, count);
                for (int i = 0; i < count; i++) floatBuf[i] = scratch.Pcm16[i] / 32768.0f;
            }
            else if (fmt.BitsPerSample == 24)
            {
                int byteLen = count * 3;
                if (scratch.Pcm24 == null || scratch.Pcm24.Length < byteLen) scratch.Pcm24 = new byte[byteLen];
                Marshal.Copy(srcPtr, scratch.Pcm24, 0, byteLen);
                for (int i = 0; i < count; i++)
                {
                    int o = i * 3;
                    int v = scratch.Pcm24[o] | (scratch.Pcm24[o + 1] << 8) | (scratch.Pcm24[o + 2] << 16);
                    if ((v & 0x800000) != 0)
                    {
                        v |= unchecked((int)0xFF000000);
                    }
                    floatBuf[i] = v / 8388608.0f;
                }
            }
            else if (fmt.BitsPerSample == 32 && !fmt.IsFloat)
            {
                if (scratch.Pcm32 == null || scratch.Pcm32.Length < count) scratch.Pcm32 = new int[count];
                Marshal.Copy(srcPtr, scratch.Pcm32, 0, count);
                for (int i = 0; i < count; i++) floatBuf[i] = (float)(scratch.Pcm32[i] / 2147483648.0);
            }
            else
            {
                Array.Clear(dstStereo, 0, frames * 2);
                return;
            }

            MapChannelsToStereo(floatBuf, frames, ch, dstStereo, channelMode);
        }

        private static void MapChannelsToStereo(float[] src, int frames, int srcChannels, float[] dstStereo, MicrophoneChannelMode channelMode)
        {
            if (srcChannels == 1)
            {
                for (int f = 0; f < frames; f++)
                {
                    float v = src[f];
                    dstStereo[f * 2] = v;
                    dstStereo[f * 2 + 1] = v;
                }
            }
            else if (channelMode == MicrophoneChannelMode.MonoSum)
            {
                for (int f = 0; f < frames; f++)
                {
                    int s = f * srcChannels;
                    float v = 0.5f * (src[s] + src[s + 1]);
                    dstStereo[f * 2] = v;
                    dstStereo[f * 2 + 1] = v;
                }
            }
            else if (channelMode == MicrophoneChannelMode.LeftOnly)
            {
                for (int f = 0; f < frames; f++)
                {
                    float v = src[f * srcChannels];
                    dstStereo[f * 2] = v;
                    dstStereo[f * 2 + 1] = v;
                }
            }
            else if (channelMode == MicrophoneChannelMode.RightOnly)
            {
                for (int f = 0; f < frames; f++)
                {
                    float v = src[f * srcChannels + 1];
                    dstStereo[f * 2] = v;
                    dstStereo[f * 2 + 1] = v;
                }
            }
            else
            {
                for (int f = 0; f < frames; f++)
                {
                    int s = f * srcChannels;
                    dstStereo[f * 2] = src[s];
                    dstStereo[f * 2 + 1] = src[s + 1];
                }
            }
        }

        private void RaiseCaptureFailed(string message)
        {
            var handler = CaptureFailed;
            if (handler != null)
            {
                handler(this, message);
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
