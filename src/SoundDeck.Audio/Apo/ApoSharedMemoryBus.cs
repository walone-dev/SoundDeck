using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SoundDeck.Audio.Engine;
using SoundDeck.Audio.Wasapi;

namespace SoundDeck.Audio.Apo
{
    /// <summary>
    /// High-precision shared-memory audio bus that streams 48 kHz stereo float PCM
    /// directly to SoundDeckApo.dll running inside Windows audiodg.exe (Soundpad-style).
    /// </summary>
    public sealed class ApoSharedMemoryBus : IDisposable
    {
        public const uint Magic = 0x53444150U; // 'SDAP'
        private const uint MagicInit = 0x53444149U; // 'SDAI'
        public const uint Version = 1U;
        public const int CapacityFrames = 48000;
        public const int SampleRate = 48000;
        public const int Channels = 2;
        public const uint FlagMicMute = 0x00000001U;
        public const uint FlagMixEnable = 0x00000002U;
        public const int FlagMicChannelShift = 2;

        public const string GlobalMappingName = @"Global\SoundDeck_ApoMix_v1";
        public const string LocalMappingName = @"Local\SoundDeck_ApoMix_v1";

        // Byte offsets matching SoundDeckApoSharedState in src/SoundDeck.Apo/apo_interfaces.h
        private const int OffMagic = 0;
        private const int OffVersion = 4;
        private const int OffCapacityFrames = 8;
        private const int OffSourceSampleRate = 12;
        private const int OffWriteFrame = 16;
        private const int OffReadFrame = 24;
        private const int OffLastProducerTickMs = 32;
        private const int OffLastApoTickMs = 40;
        private const int OffApoSampleRate = 48;
        private const int OffApoChannels = 52;
        private const int OffFlags = 56;
        private const int OffActiveInstances = 60;
        private const int OffSoundGain = 64;
        private const int OffMicGain = 68;
        private const int OffMicPeak = 72;
        private const int OffOutputPeak = 76;
        private const int OffChildStatus = 80;
        private const int OffChildLastHr = 84;
        private const int OffChildProcessCount = 88;
        private const int OffSamples = 144;
        public const int TotalSharedBytes = OffSamples + CapacityFrames * Channels * 4;

        private const uint FILE_MAP_READ_WRITE = 0x0006; // FILE_MAP_WRITE (0x02) | FILE_MAP_READ (0x04)
        private const uint PAGE_READWRITE = 0x04;
        private const int ERROR_ALREADY_EXISTS = 183;

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatIntUnion
        {
            [FieldOffset(0)] public float FloatValue;
            [FieldOffset(0)] public int IntValue;
        }

        private readonly RenderAudioCallback _renderCallback;
        private readonly object _lifecycleLock = new object();

        private Thread _workerThread;
        private volatile bool _stopSignal;
        private volatile bool _isRunning;
        private volatile bool _mixEnabled = true;
        private volatile bool _micMuted;
        private volatile int _micChannelMode;
        private volatile float _soundGain = 1.0f;
        private volatile float _micGain = 1.0f;
        private volatile float _peakLevel;
        private volatile float _apoMicPeak;
        private volatile bool _isApoConnected;
        private volatile int _apoSampleRate;
        private volatile int _apoChannels;
        private volatile int _apoActiveInstances;
        private volatile int _apoChildStatus;
        private volatile int _apoChildLastHr;

        public bool IsRunning { get { return _isRunning; } }
        public float PeakLevel { get { return _peakLevel; } }
        public float ApoMicPeak { get { return _apoMicPeak; } }
        public bool IsApoConnected { get { return _isApoConnected; } }
        public int ApoSampleRate { get { return _apoSampleRate; } }
        public int ApoChannels { get { return _apoChannels; } }
        public int ApoActiveInstances { get { return _apoActiveInstances; } }
        public int ApoChildStatus { get { return _apoChildStatus; } }
        public int ApoChildLastHr { get { return _apoChildLastHr; } }

        public ApoSharedMemoryBus(RenderAudioCallback renderCallback)
        {
            _renderCallback = renderCallback;
        }

        public void UpdateControls(bool mixEnabled, bool micMuted, float soundGain, float micGain, int micChannelMode = 0)
        {
            _mixEnabled = mixEnabled;
            _micMuted = micMuted;
            _micChannelMode = micChannelMode & 3;
            _soundGain = soundGain < 0f ? 0f : (soundGain > 4f ? 4f : soundGain);
            _micGain = micGain < 0f ? 0f : (micGain > 4f ? 4f : micGain);
        }

        public void SetDynamicMicGain(float micGain)
        {
            _micGain = micGain < 0f ? 0f : (micGain > 4f ? 4f : micGain);
        }

        public bool Start()
        {
            lock (_lifecycleLock)
            {
                if (_isRunning)
                {
                    return true;
                }
                StopInternal();
                _stopSignal = false;
                _isRunning = true;
                _workerThread = new Thread(RunLoop)
                {
                    IsBackground = true,
                    Name = "SoundDeck_ApoSharedBus"
                };
                _workerThread.Start();
                return true;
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
            _apoMicPeak = 0f;
            _isApoConnected = false;
            _apoActiveInstances = 0;
        }

        private void RunLoop()
        {
            IntPtr hMap = IntPtr.Zero;
            IntPtr view = IntPtr.Zero;
            IntPtr avrtHandle = IntPtr.Zero;
            bool attachedGlobal = false;
            bool timerPeriodSet = false;

            try
            {
                if (timeBeginPeriod(1) == 0)
                {
                    timerPeriodSet = true;
                }
                uint taskIdx = 0;
                avrtHandle = NativeMethods.AvSetMmThreadCharacteristics("Pro Audio", out taskIdx);

                const int blockFrames = 480; // 10 ms @ 48 kHz
                float[] mixBuf = new float[blockFrames * Channels];
                float[] silencePrimeBuf = new float[blockFrames * 3 * Channels]; // 30 ms silence prime
                var sw = Stopwatch.StartNew();
                long renderedFrames = 0;
                long lastReconnectCheckMs = -1000;
                bool hasPrimedMapping = false;

                while (!_stopSignal)
                {
                    long nowTick = (long)GetTickCount64();

                    // Probe Global\ mapping every 300ms when not yet attached to it.
                    // Once attached to Global\, keep the handle open — any restarted audiodg.exe will
                    // open the exact same named Global\ section without thrashing or audio drop gaps.
                    if (!attachedGlobal && (nowTick - lastReconnectCheckMs >= 300))
                    {
                        lastReconnectCheckMs = nowTick;
                        IntPtr gMap = OpenFileMapping(FILE_MAP_READ_WRITE, false, GlobalMappingName);
                        if (gMap != IntPtr.Zero)
                        {
                            IntPtr gView = MapViewOfFile(gMap, FILE_MAP_READ_WRITE, 0, 0, (UIntPtr)TotalSharedBytes);
                            if (gView != IntPtr.Zero)
                            {
                                if (view != IntPtr.Zero)
                                {
                                    Marshal.WriteInt64(view, OffLastProducerTickMs, 0);
                                    Marshal.WriteInt32(view, OffFlags, 0);
                                }
                                CloseMapping(ref hMap, ref view);
                                hMap = gMap;
                                view = gView;
                                attachedGlobal = true;
                                hasPrimedMapping = false;
                                EnsureInitialized(view);
                            }
                            else
                            {
                                CloseHandle(gMap);
                            }
                        }
                        else if (view == IntPtr.Zero)
                        {
                            OpenOrCreateLocal(out hMap, out view);
                            hasPrimedMapping = false;
                        }
                    }

                    // Prime freshly attached mapping with 30 ms of silence before raising FlagMixEnable
                    // so APO never replays stale audio left over from a previous session.
                    if (view != IntPtr.Zero && !hasPrimedMapping)
                    {
                        WriteToSharedMemory(view, silencePrimeBuf, blockFrames * 3, nowTick);
                        hasPrimedMapping = true;
                    }

                    // Render 10 ms of audio paced by high-resolution Stopwatch
                    double targetFrames = sw.Elapsed.TotalSeconds * SampleRate;
                    int blocksThisTick = 0;
                    while (renderedFrames + blockFrames <= (long)targetFrames && blocksThisTick < 4)
                    {
                        Array.Clear(mixBuf, 0, mixBuf.Length);
                        _renderCallback(mixBuf, blockFrames, SampleRate, Channels);

                        float peak = 0f;
                        for (int i = 0; i < mixBuf.Length; i++)
                        {
                            float s = WasapiRenderBus.SoftLimit(mixBuf[i]);
                            mixBuf[i] = s;
                            float a = s < 0f ? -s : s;
                            if (a > peak) peak = a;
                        }
                        _peakLevel = peak;

                        if (view != IntPtr.Zero)
                        {
                            WriteToSharedMemory(view, mixBuf, blockFrames, (long)GetTickCount64());
                        }

                        renderedFrames += blockFrames;
                        blocksThisTick++;
                    }

                    // Prevent runaway catch-up after system sleep
                    if (targetFrames - renderedFrames > SampleRate * 0.2)
                    {
                        renderedFrames = (long)targetFrames;
                    }

                    if (view != IntPtr.Zero && hasPrimedMapping)
                    {
                        UpdateControlHeaderAndReadStatus(view, (long)GetTickCount64());
                    }
                    else
                    {
                        _isApoConnected = false;
                        _apoMicPeak = 0f;
                        _apoActiveInstances = 0;
                    }

                    Thread.Sleep(5);
                }
            }
            catch
            {
                _isApoConnected = false;
            }
            finally
            {
                // Always clear producer heartbeat/flags so APO switches immediately to clean passthrough
                if (view != IntPtr.Zero)
                {
                    try
                    {
                        Marshal.WriteInt64(view, OffLastProducerTickMs, 0);
                        Marshal.WriteInt32(view, OffFlags, 0);
                    }
                    catch
                    {
                    }
                }
                CloseMapping(ref hMap, ref view);
                if (avrtHandle != IntPtr.Zero)
                {
                    NativeMethods.AvRevertMmThreadCharacteristics(avrtHandle);
                }
                if (timerPeriodSet)
                {
                    timeEndPeriod(1);
                }
                _isRunning = false;
                _peakLevel = 0f;
                _apoMicPeak = 0f;
                _isApoConnected = false;
                _apoActiveInstances = 0;
            }
        }

        private void WriteToSharedMemory(IntPtr view, float[] interleavedStereo, int frames, long nowMs)
        {
            EnsureInitialized(view);

            long writeFrame = Marshal.ReadInt64(view, OffWriteFrame);
            if (writeFrame < 0) writeFrame = 0;

            int cap = Marshal.ReadInt32(view, OffCapacityFrames);
            if (cap <= 0 || cap > CapacityFrames) cap = CapacityFrames;

            int startIdx = (int)(writeFrame % cap);
            int firstPart = Math.Min(frames, cap - startIdx);
            int secondPart = frames - firstPart;

            IntPtr dstFirst = IntPtr.Add(view, OffSamples + startIdx * Channels * 4);
            Marshal.Copy(interleavedStereo, 0, dstFirst, firstPart * Channels);

            if (secondPart > 0)
            {
                IntPtr dstSecond = IntPtr.Add(view, OffSamples);
                Marshal.Copy(interleavedStereo, firstPart * Channels, dstSecond, secondPart * Channels);
            }

            Thread.MemoryBarrier();
            Marshal.WriteInt64(view, OffWriteFrame, writeFrame + frames);
            Marshal.WriteInt64(view, OffLastProducerTickMs, nowMs);
        }

        private void UpdateControlHeaderAndReadStatus(IntPtr view, long nowMs)
        {
            uint flags = 0;
            if (_mixEnabled) flags |= FlagMixEnable;
            if (_micMuted) flags |= FlagMicMute;
            flags |= ((uint)(_micChannelMode & 3) << FlagMicChannelShift);

            Marshal.WriteInt32(view, OffSourceSampleRate, SampleRate);
            Marshal.WriteInt32(view, OffFlags, unchecked((int)flags));
            WriteFloat(view, OffSoundGain, _soundGain);
            WriteFloat(view, OffMicGain, _micGain);
            Marshal.WriteInt64(view, OffLastProducerTickMs, nowMs);

            long lastApoTick = Marshal.ReadInt64(view, OffLastApoTickMs);
            int activeInst = Marshal.ReadInt32(view, OffActiveInstances);
            int sr = Marshal.ReadInt32(view, OffApoSampleRate);
            int ch = Marshal.ReadInt32(view, OffApoChannels);

            bool live = lastApoTick > 0 && activeInst > 0 && Math.Abs(nowMs - lastApoTick) <= 1500;
            _isApoConnected = live;
            _apoActiveInstances = activeInst > 0 ? activeInst : 0;
            _apoSampleRate = sr;
            _apoChannels = ch;
            _apoMicPeak = live ? ReadFloat(view, OffMicPeak) : 0f;
            _apoChildStatus = live ? Marshal.ReadInt32(view, OffChildStatus) : 0;
            _apoChildLastHr = live ? Marshal.ReadInt32(view, OffChildLastHr) : 0;
        }

        private static unsafe void EnsureInitialized(IntPtr view)
        {
            int* magicPtr = (int*)view.ToPointer();
            for (int attempt = 0; attempt < 50; attempt++)
            {
                int curRaw = Thread.VolatileRead(ref *magicPtr);
                uint magic = unchecked((uint)curRaw);
                uint ver = unchecked((uint)Marshal.ReadInt32(view, OffVersion));
                int cap = Marshal.ReadInt32(view, OffCapacityFrames);
                if (magic == Magic && ver == Version && cap == CapacityFrames)
                {
                    return;
                }
                if (magic == MagicInit)
                {
                    Thread.Sleep(1);
                    continue;
                }
                if (Interlocked.CompareExchange(ref *magicPtr, unchecked((int)MagicInit), curRaw) != curRaw)
                {
                    Thread.Sleep(1);
                    continue;
                }
                Thread.MemoryBarrier();
                Marshal.WriteInt32(view, OffVersion, unchecked((int)Version));
                Marshal.WriteInt32(view, OffCapacityFrames, CapacityFrames);
                Marshal.WriteInt32(view, OffSourceSampleRate, SampleRate);
                Marshal.WriteInt64(view, OffWriteFrame, 0);
                Marshal.WriteInt64(view, OffReadFrame, 0);
                WriteFloat(view, OffSoundGain, 1.0f);
                WriteFloat(view, OffMicGain, 1.0f);
                Thread.MemoryBarrier();
                Interlocked.Exchange(ref *magicPtr, unchecked((int)Magic));
                return;
            }
        }

        private static void OpenOrCreateLocal(out IntPtr hMap, out IntPtr view)
        {
            // Try opening an existing Local\ section with minimal RW access first
            // (CreateFileMapping requests SECTION_ALL_ACCESS on existing sections which fails under hardened GRGW SDDL).
            hMap = OpenFileMapping(FILE_MAP_READ_WRITE, false, LocalMappingName);
            bool existed = (hMap != IntPtr.Zero);
            if (hMap == IntPtr.Zero)
            {
                hMap = CreateFileMapping(new IntPtr(-1), IntPtr.Zero, PAGE_READWRITE, 0, (uint)TotalSharedBytes, LocalMappingName);
                existed = (Marshal.GetLastWin32Error() == ERROR_ALREADY_EXISTS);
            }
            view = IntPtr.Zero;
            if (hMap == IntPtr.Zero)
            {
                return;
            }
            view = MapViewOfFile(hMap, FILE_MAP_READ_WRITE, 0, 0, (UIntPtr)TotalSharedBytes);
            if (view == IntPtr.Zero)
            {
                CloseHandle(hMap);
                hMap = IntPtr.Zero;
                return;
            }
            if (!existed)
            {
                EnsureInitialized(view);
            }
        }

        private static void CloseMapping(ref IntPtr hMap, ref IntPtr view)
        {
            if (view != IntPtr.Zero)
            {
                UnmapViewOfFile(view);
                view = IntPtr.Zero;
            }
            if (hMap != IntPtr.Zero)
            {
                CloseHandle(hMap);
                hMap = IntPtr.Zero;
            }
        }

        private static void WriteFloat(IntPtr basePtr, int offset, float value)
        {
            var u = new FloatIntUnion { FloatValue = float.IsNaN(value) || float.IsInfinity(value) ? 0f : value };
            Marshal.WriteInt32(basePtr, offset, u.IntValue);
        }

        private static float ReadFloat(IntPtr basePtr, int offset)
        {
            var u = new FloatIntUnion { IntValue = Marshal.ReadInt32(basePtr, offset) };
            return (float.IsNaN(u.FloatValue) || float.IsInfinity(u.FloatValue)) ? 0f : u.FloatValue;
        }

        public void Dispose()
        {
            Stop();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenFileMapping(uint dwDesiredAccess, bool bInheritHandle, string lpName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileMapping(IntPtr hFile, IntPtr lpAttributes, uint flProtect, uint dwMaximumSizeHigh, uint dwMaximumSizeLow, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);
    }
}
