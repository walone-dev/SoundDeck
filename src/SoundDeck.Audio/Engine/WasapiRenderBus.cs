using System;
using System.Runtime.InteropServices;
using System.Threading;
using SoundDeck.Audio.Wasapi;

namespace SoundDeck.Audio.Engine
{
    public delegate void RenderAudioCallback(float[] outputBuffer, int frameCount, int sampleRate, int channels);

    /// <summary>
    /// Low-latency WASAPI shared-mode render output bus with automatic event/timer fallback,
    /// MMCSS Pro Audio thread priority, format conversion, and graceful disconnect recovery.
    /// </summary>
    public sealed class WasapiRenderBus : IDisposable
    {
        private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2u;

        private sealed class FormatScratch
        {
            public short[] Pcm16;
            public byte[] Pcm24;
            public int[] Pcm32;
        }

        private readonly string _busName;
        private readonly AudioDeviceService _deviceService;
        private readonly RenderAudioCallback _renderCallback;
        private readonly object _lifecycleLock = new object();

        private Thread _workerThread;
        private long _generation;
        private volatile bool _stopSignal;
        private volatile bool _isRunning;
        private volatile float _peakLevel;
        private volatile string _activeDeviceId = string.Empty;
        private int _latencyMs = 20;

        public event EventHandler<string> BusFailed;

        public string BusName { get { return _busName; } }
        public bool IsRunning { get { return _isRunning; } }
        public float PeakLevel { get { return _peakLevel; } }
        public string ActiveDeviceId { get { return _activeDeviceId; } }

        public WasapiRenderBus(string busName, AudioDeviceService deviceService, RenderAudioCallback renderCallback)
        {
            _busName = busName;
            _deviceService = deviceService;
            _renderCallback = renderCallback;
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
                long myGen = Interlocked.Increment(ref _generation);

                var startLock = new object();
                bool signaled = false;
                bool startedOk = false;

                _workerThread = new Thread(delegate()
                {
                    RunRenderLoop(myGen, requestedId, startLock, ref signaled, ref startedOk);
                });
                _workerThread.IsBackground = true;
                _workerThread.Name = "SoundDeck_Render_" + _busName;
                _workerThread.Start();

                lock (startLock)
                {
                    if (!signaled)
                    {
                        Monitor.Wait(startLock, 2500);
                    }
                    if (!startedOk)
                    {
                        // If initialization timed out or failed, abort the worker so it cannot run orphaned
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
        }

        private void RunRenderLoop(long myGen, string requestedDeviceId, object startLock, ref bool startSignaled, ref bool startedOk)
        {
            IMMDevice device = null;
            IAudioClient audioClient = null;
            IAudioRenderClient renderClient = null;
            IntPtr mixFormatPtr = IntPtr.Zero;
            IntPtr eventHandle = IntPtr.Zero;
            IntPtr avrtHandle = IntPtr.Zero;
            bool signaled = false;
            string failureMessage = null;
            var scratch = new FormatScratch();
            int comInitHr = NativeMethods.CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED
            bool comInitialized = (comInitHr == 0 || comInitHr == 1);

            try
            {
                device = AudioDeviceService.OpenEndpointDeviceOnCurrentThread(requestedDeviceId, EDataFlow.Render);
                if (device == null)
                {
                    failureMessage = string.Format("[{0}] Выбранное устройство вывода недоступно.", _busName);
                    return;
                }

                // Resolve actual endpoint GUID even when default device ("") was requested
                string resolvedId;
                if (device.GetId(out resolvedId) == 0 && !string.IsNullOrEmpty(resolvedId))
                {
                    _activeDeviceId = resolvedId;
                }

                object clientObj;
                Guid iidClient = WasapiGuids.IID_IAudioClient;
                int hr = device.Activate(ref iidClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out clientObj);
                Marshal.ThrowExceptionForHR(hr);
                audioClient = (IAudioClient)clientObj;

                hr = audioClient.GetMixFormat(out mixFormatPtr);
                Marshal.ThrowExceptionForHR(hr);
                WasapiWaveFormat format = WasapiWaveFormat.FromPointer(mixFormatPtr);

                long defaultPeriod, minPeriod;
                audioClient.GetDevicePeriod(out defaultPeriod, out minPeriod);
                long requestedDuration = Math.Max(minPeriod, (long)_latencyMs * 10000L);

                bool useEventMode = true;
                int flags = (int)AudioClientStreamFlags.EventCallback;
                hr = audioClient.Initialize(AudioClientShareMode.Shared, flags, requestedDuration, 0, mixFormatPtr, IntPtr.Zero);
                if (hr != 0)
                {
                    // Per MSDN WASAPI contract, release failed IAudioClient and activate a fresh one before retrying
                    try { Marshal.ReleaseComObject(audioClient); } catch { }
                    audioClient = null;
                    hr = device.Activate(ref iidClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out clientObj);
                    Marshal.ThrowExceptionForHR(hr);
                    audioClient = (IAudioClient)clientObj;

                    useEventMode = false;
                    hr = audioClient.Initialize(AudioClientShareMode.Shared, 0, requestedDuration, 0, mixFormatPtr, IntPtr.Zero);
                    Marshal.ThrowExceptionForHR(hr);
                }

                uint bufferFrameCount;
                hr = audioClient.GetBufferSize(out bufferFrameCount);
                Marshal.ThrowExceptionForHR(hr);

                object renderObj;
                Guid iidRender = WasapiGuids.IID_IAudioRenderClient;
                hr = audioClient.GetService(ref iidRender, out renderObj);
                Marshal.ThrowExceptionForHR(hr);
                renderClient = (IAudioRenderClient)renderObj;

                if (useEventMode)
                {
                    eventHandle = NativeMethods.CreateEvent(IntPtr.Zero, false, false, null);
                    hr = audioClient.SetEventHandle(eventHandle);
                    if (hr != 0)
                    {
                        useEventMode = false;
                    }
                }

                if (_stopSignal || Interlocked.Read(ref _generation) != myGen)
                {
                    return;
                }

                // Pre-fill silent buffer before Start()
                IntPtr initData;
                if (renderClient.GetBuffer(bufferFrameCount, out initData) == 0)
                {
                    int initBytes = (int)bufferFrameCount * format.BlockAlign;
                    ZeroMemory(initData, initBytes);
                    renderClient.ReleaseBuffer(bufferFrameCount, 0);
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

                float[] mixBuf = new float[bufferFrameCount * format.Channels];
                int sleepMs = Math.Max(2, _latencyMs / 2);

                while (!_stopSignal && Interlocked.Read(ref _generation) == myGen)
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

                    uint padding;
                    hr = audioClient.GetCurrentPadding(out padding);
                    if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                    {
                        failureMessage = string.Format("[{0}] Аудиоустройство было отключено.", _busName);
                        break;
                    }
                    if (hr != 0)
                    {
                        failureMessage = string.Format("[{0}] Ошибка потока WASAPI (0x{1:X8}).", _busName, hr);
                        break;
                    }

                    int availableFrames = (int)(bufferFrameCount - padding);
                    if (availableFrames <= 0)
                    {
                        continue;
                    }

                    int neededFloats = availableFrames * format.Channels;
                    if (mixBuf.Length < neededFloats)
                    {
                        mixBuf = new float[neededFloats];
                    }
                    Array.Clear(mixBuf, 0, neededFloats);

                    _renderCallback(mixBuf, availableFrames, format.SampleRate, format.Channels);

                    float peak = 0f;
                    for (int i = 0; i < neededFloats; i++)
                    {
                        float s = SoftLimit(mixBuf[i]);
                        mixBuf[i] = s;
                        float abs = s < 0f ? -s : s;
                        if (abs > peak) peak = abs;
                    }
                    _peakLevel = peak;

                    IntPtr dstPtr;
                    hr = renderClient.GetBuffer((uint)availableFrames, out dstPtr);
                    if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                    {
                        failureMessage = string.Format("[{0}] Аудиоустройство было отключено.", _busName);
                        break;
                    }
                    if (hr != 0)
                    {
                        failureMessage = string.Format("[{0}] Ошибка буфера WASAPI (0x{1:X8}).", _busName, hr);
                        break;
                    }

                    bool wroteOk = false;
                    try
                    {
                        WriteSamplesToWasapiBuffer(mixBuf, neededFloats, dstPtr, format, scratch);
                        wroteOk = true;
                    }
                    finally
                    {
                        hr = renderClient.ReleaseBuffer((uint)availableFrames, wroteOk ? 0u : AUDCLNT_BUFFERFLAGS_SILENT);
                    }
                    if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                    {
                        failureMessage = string.Format("[{0}] Аудиоустройство было отключено.", _busName);
                        break;
                    }
                    if (hr != 0)
                    {
                        failureMessage = string.Format("[{0}] Ошибка ReleaseBuffer WASAPI (0x{1:X8}).", _busName, hr);
                        break;
                    }
                }

                try { audioClient.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                failureMessage = string.Format("[{0}] Ошибка WASAPI: {1}", _busName, ex.Message);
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
                if (renderClient != null)
                {
                    try { Marshal.ReleaseComObject(renderClient); } catch { }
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
                // Fire failure notification AFTER _isRunning is cleared and COM resources are released
                if (failureMessage != null && Interlocked.Read(ref _generation) == myGen)
                {
                    RaiseBusFailed(failureMessage);
                }
            }
        }

        private static void WriteSamplesToWasapiBuffer(float[] src, int count, IntPtr dstPtr, WasapiWaveFormat format, FormatScratch scratch)
        {
            if (format.IsFloat && format.BitsPerSample == 32)
            {
                Marshal.Copy(src, 0, dstPtr, count);
                return;
            }
            if (format.BitsPerSample == 16)
            {
                if (scratch.Pcm16 == null || scratch.Pcm16.Length < count)
                {
                    scratch.Pcm16 = new short[count];
                }
                short[] buf = scratch.Pcm16;
                for (int i = 0; i < count; i++)
                {
                    float clamped = src[i];
                    if (float.IsNaN(clamped) || float.IsInfinity(clamped)) clamped = 0f;
                    else if (clamped > 1f) clamped = 1f;
                    else if (clamped < -1f) clamped = -1f;
                    buf[i] = (short)(clamped * 32767.0f);
                }
                Marshal.Copy(buf, 0, dstPtr, count);
                return;
            }
            if (format.BitsPerSample == 24 && !format.IsFloat)
            {
                int byteLen = count * 3;
                if (scratch.Pcm24 == null || scratch.Pcm24.Length < byteLen)
                {
                    scratch.Pcm24 = new byte[byteLen];
                }
                byte[] buf = scratch.Pcm24;
                for (int i = 0; i < count; i++)
                {
                    float clamped = src[i];
                    if (float.IsNaN(clamped) || float.IsInfinity(clamped)) clamped = 0f;
                    else if (clamped > 1f) clamped = 1f;
                    else if (clamped < -1f) clamped = -1f;
                    int v = (int)(clamped * 8388607.0f);
                    int o = i * 3;
                    buf[o] = (byte)(v & 0xFF);
                    buf[o + 1] = (byte)((v >> 8) & 0xFF);
                    buf[o + 2] = (byte)((v >> 16) & 0xFF);
                }
                Marshal.Copy(buf, 0, dstPtr, byteLen);
                return;
            }
            if (format.BitsPerSample == 32 && !format.IsFloat)
            {
                if (scratch.Pcm32 == null || scratch.Pcm32.Length < count)
                {
                    scratch.Pcm32 = new int[count];
                }
                int[] buf = scratch.Pcm32;
                for (int i = 0; i < count; i++)
                {
                    float clamped = src[i];
                    if (float.IsNaN(clamped) || float.IsInfinity(clamped)) clamped = 0f;
                    else if (clamped > 1f) clamped = 1f;
                    else if (clamped < -1f) clamped = -1f;
                    buf[i] = (int)(clamped * 2147483647.0);
                }
                Marshal.Copy(buf, 0, dstPtr, count);
                return;
            }
            ZeroMemory(dstPtr, count * (format.BitsPerSample / 8));
        }

        private static void ZeroMemory(IntPtr ptr, int byteCount)
        {
            byte[] zeros = new byte[Math.Min(4096, byteCount)];
            int offset = 0;
            while (offset < byteCount)
            {
                int chunk = Math.Min(zeros.Length, byteCount - offset);
                Marshal.Copy(zeros, 0, IntPtr.Add(ptr, offset), chunk);
                offset += chunk;
            }
        }

        public static float SoftLimit(float x)
        {
            if (float.IsNaN(x) || float.IsInfinity(x))
            {
                return 0f;
            }
            if (x > 0.92f)
            {
                float excess = x - 0.92f;
                return 0.92f + 0.07f * (excess / (1.0f + excess));
            }
            if (x < -0.92f)
            {
                float excess = -x - 0.92f;
                return -(0.92f + 0.07f * (excess / (1.0f + excess)));
            }
            return x;
        }

        private void RaiseBusFailed(string message)
        {
            var handler = BusFailed;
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
