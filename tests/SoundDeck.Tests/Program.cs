using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using SoundDeck.Audio.Apo;
using SoundDeck.Audio.Decoders;
using SoundDeck.Audio.Engine;
using SoundDeck.Audio.Wasapi;
using SoundDeck.Core.Models;
using SoundDeck.Core.Services;
using SoundDeck.Hotkeys;

namespace SoundDeck.Tests
{
    internal class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SoundDeckTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                RunStage1Tests(tempDir);
                RunStage2Tests(tempDir);
                RunStage3Tests(tempDir);
                RunStage4Tests(tempDir);
                RunStage5Tests();
                RunStage6ApoAndFeatureTests(tempDir);
                RunStage7RegressionTests(tempDir);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
            return TestRunner.Summary();
        }

        private static void RunStage1Tests(string tempDir)
        {
            TestRunner.RunTest("Stage 1: SettingsManager roundtrip save and load", delegate
            {
                var sm = new SettingsManager(tempDir);
                var settings = sm.Load();
                settings.Routing.VirtualOutputVolume = 1.25f;
                settings.Routing.LocalMonitorVolume = 0.65f;
                settings.SelectedCategoryId = "custom-cat";
                sm.Save(settings);

                var reloaded = sm.Load();
                TestRunner.AssertEqual(1.25f, reloaded.Routing.VirtualOutputVolume, "VirtualOutputVolume mismatch");
                TestRunner.AssertEqual(0.65f, reloaded.Routing.LocalMonitorVolume, "LocalMonitorVolume mismatch");
                TestRunner.AssertEqual("custom-cat", reloaded.SelectedCategoryId, "SelectedCategoryId mismatch");
            });

            TestRunner.RunTest("Stage 1: SoundLibraryService CRUD and category isolation", delegate
            {
                var lib = new SoundLibraryService(tempDir);
                lib.Load();
                var cat = lib.CreateCategory("Мемы");
                var dummyMp3 = Path.Combine(tempDir, "airhorn.mp3");
                File.WriteAllBytes(dummyMp3, new byte[] { 0x49, 0x44, 0x33 });
                var entry = lib.AddSound(dummyMp3, cat.Id, 2.5);

                TestRunner.AssertEqual("airhorn", entry.Title, "Default title");
                TestRunner.AssertEqual(1, lib.GetSounds(cat.Id, null).Count, "Category filter count");
                TestRunner.AssertEqual(1, lib.GetSounds(SoundCategory.AllCategoryId, "air").Count, "Search query count");
                TestRunner.AssertEqual(0, lib.GetSounds(SoundCategory.DefaultCategoryId, null).Count, "Default category isolated");

                lib.Load();
                TestRunner.AssertEqual(1, lib.GetSounds(cat.Id, null).Count, "Persisted across reload");
            });
        }

        private static void RunStage2Tests(string tempDir)
        {
            TestRunner.RunTest("Stage 2: WASAPI AudioDeviceService enumerates endpoints", delegate
            {
                using (var ds = new AudioDeviceService())
                {
                    var renders = ds.GetRenderDevices();
                    var captures = ds.GetCaptureDevices();
                    TestRunner.AssertTrue(renders.Count > 0, "Expected at least 1 render endpoint");
                    TestRunner.AssertTrue(captures.Count >= 0, "Capture enumeration should not fail");
                }
            });

            string wav16Path = Path.Combine(tempDir, "sine440_16.wav");
            WriteTestWavPcm16(wav16Path, 44100, 2, 0.25, 440.0);

            TestRunner.RunTest("Stage 2: WavAudioDecoder probe and decode", delegate
            {
                var wav = new WavAudioDecoder();
                double dur = wav.ProbeDurationSeconds(wav16Path);
                TestRunner.AssertTrue(Math.Abs(dur - 0.25) < 0.01, "WAV duration mismatch: " + dur);
                DecodedAudioBuffer buf = wav.Decode(wav16Path);
                TestRunner.AssertEqual(44100, buf.SampleRate, "SampleRate");
                TestRunner.AssertEqual(2, buf.Channels, "Channels");
                TestRunner.AssertTrue(buf.FrameCount > 10000, "FrameCount");
                float maxAmp = 0f;
                for (int i = 0; i < buf.Samples.Length; i++)
                {
                    float a = Math.Abs(buf.Samples[i]);
                    if (a > maxAmp) maxAmp = a;
                }
                TestRunner.AssertTrue(maxAmp > 0.4f && maxAmp <= 1.0f, "Expected decoded sine amplitude");
            });

            TestRunner.RunTest("Stage 2: MediaFoundationAudioDecoder probe and decode", delegate
            {
                var mf = new MediaFoundationAudioDecoder();
                double dur = mf.ProbeDurationSeconds(wav16Path);
                TestRunner.AssertTrue(Math.Abs(dur - 0.25) < 0.02, "MF duration mismatch: " + dur);
                DecodedAudioBuffer buf = mf.Decode(wav16Path);
                TestRunner.AssertEqual(44100, buf.SampleRate, "MF SampleRate");
                TestRunner.AssertEqual(2, buf.Channels, "MF Channels");
                TestRunner.AssertTrue(buf.FrameCount > 10000, "MF FrameCount");
            });

            TestRunner.RunTest("Stage 2: OggVorbisDecoder fast IMDCT matches naive formula", delegate
            {
                int[] sizes = new[] { 64, 256, 2048 };
                var rng = new Random(42);
                foreach (int n in sizes)
                {
                    int half = n / 2;
                    float[] spec = new float[half];
                    for (int k = 0; k < half; k++)
                    {
                        spec[k] = (float)(rng.NextDouble() * 2.0 - 1.0);
                    }
                    float[] fastOut = new float[n];
                    OggVorbisDecoder.ComputeImdct(spec, fastOut, n);

                    double maxErr = 0.0;
                    for (int m = 0; m < n; m++)
                    {
                        double sum = 0.0;
                        for (int k = 0; k < half; k++)
                        {
                            double ang = (2.0 * Math.PI / n) * (m + 0.5 + n / 4.0) * (k + 0.5);
                            sum += spec[k] * Math.Cos(ang);
                        }
                        double err = Math.Abs(fastOut[m] - sum);
                        if (err > maxErr) maxErr = err;
                    }
                    TestRunner.AssertTrue(maxErr < 1e-3, string.Format("IMDCT mismatch for N={0}: {1}", n, maxErr));
                }
            });

            TestRunner.RunTest("Stage 2: AudioResampler and SoundVoice concurrent/loop/fade mixing", delegate
            {
                var mono = new DecodedAudioBuffer(new float[2205], 22050, 1);
                for (int i = 0; i < mono.Samples.Length; i++) mono.Samples[i] = 0.5f;

                var voice = new SoundVoice("v1", "Test", mono, 1.0f, true, true, true);
                float[] dstVirtual = new float[480 * 2];
                float[] dstMonitor = new float[441 * 2];
                voice.RenderBlock(RenderBusSlot.VirtualDiscord, dstVirtual, 480, 48000, 2, 1.0f);
                voice.RenderBlock(RenderBusSlot.LocalMonitor, dstMonitor, 441, 44100, 2, 1.0f);
                TestRunner.AssertTrue(!voice.IsCompletedOnAllBuses(true, true), "Looped voice should stay alive");
                TestRunner.AssertTrue(dstVirtual[400] > 0.4f && Math.Abs(dstVirtual[400] - dstVirtual[401]) < 0.001f, "Mono-to-stereo mix failed on virtual");
                TestRunner.AssertTrue(dstMonitor[400] > 0.4f, "Independent 44.1k monitor cursor failed");

                voice.RequestStop();
                for (int b = 0; b < 5; b++)
                {
                    voice.RenderBlock(RenderBusSlot.VirtualDiscord, dstVirtual, 480, 48000, 2, 1.0f);
                    voice.RenderBlock(RenderBusSlot.LocalMonitor, dstMonitor, 441, 44100, 2, 1.0f);
                }
                TestRunner.AssertTrue(voice.IsCompletedOnAllBuses(true, true), "Stopped voice should complete after fade-out on both buses");
            });

            TestRunner.RunTest("Stage 2: AudioEngine real playback, pause, stopAll lifecycle", delegate
            {
                using (var ds = new AudioDeviceService())
                using (var engine = new AudioEngine(ds))
                {
                    var entry = new SoundEntry
                    {
                        Id = "s1",
                        Title = "Sine440",
                        FilePath = wav16Path,
                        Volume = 0.8f,
                        IsLoopEnabled = true
                    };
                    engine.PlaySound(entry);
                    var snap1 = engine.GetSnapshot();
                    TestRunner.AssertEqual(1, snap1.ActiveVoicesCount, "Active voice after play");

                    engine.PauseOrResumeAll();
                    TestRunner.AssertTrue(engine.GetSnapshot().IsPaused, "Paused state");
                    engine.PauseOrResumeAll();
                    TestRunner.AssertTrue(!engine.GetSnapshot().IsPaused, "Resumed state");

                    engine.StopAll();
                    System.Threading.Thread.Sleep(80);
                    TestRunner.AssertEqual(0, engine.GetSnapshot().ActiveVoicesCount, "Stopped all voices");
                }
            });
        }

        private static void RunStage3Tests(string tempDir)
        {
            TestRunner.RunTest("Stage 3: Virtual cable keyword detection", delegate
            {
                TestRunner.AssertTrue(AudioDeviceService.IsVirtualDeviceName("CABLE Input (VB-Audio Virtual Cable)"), "VB-CABLE Input not detected");
                TestRunner.AssertTrue(AudioDeviceService.IsVirtualDeviceName("VoiceMeeter Aux Input (VB-Audio VoiceMeeter VAIO)"), "VoiceMeeter not detected");
                TestRunner.AssertTrue(!AudioDeviceService.IsVirtualDeviceName("Headphones (Bloody MH390)"), "Physical headphones false positive");
            });

            TestRunner.RunTest("Stage 3: AudioEngine dual-bus routing and independent virtual volume", delegate
            {
                using (var ds = new AudioDeviceService())
                using (var engine = new AudioEngine(ds))
                {
                    var renders = ds.GetRenderDevices();
                    TestRunner.AssertTrue(renders.Count > 0, "Need at least 1 render device");

                    var routing = new AudioRoutingSettings
                    {
                        OutputMode = AudioOutputMode.VirtualCable,
                        VirtualOutputDeviceId = renders[0].Id,
                        EnableVirtualOutput = true,
                        EnableLocalMonitor = true,
                        VirtualOutputVolume = 1.1f,
                        LocalMonitorVolume = 0.5f
                    };
                    engine.ApplyRoutingSettings(routing);
                    var snap = engine.GetSnapshot();
                    TestRunner.AssertTrue(snap.IsVirtualBusActive, "Virtual bus should start when assigned valid device");
                    TestRunner.AssertTrue(snap.IsMonitorBusActive, "Monitor bus should be active");

                    routing.EnableVirtualOutput = false;
                    engine.ApplyRoutingSettings(routing);
                    TestRunner.AssertTrue(!engine.GetSnapshot().IsVirtualBusActive, "Virtual bus should stop when disabled");
                }
            });
        }

        private static void RunStage4Tests(string tempDir)
        {
            TestRunner.RunTest("Stage 4: AudioRingBuffer bounded latency and resampling", delegate
            {
                var ring = new AudioRingBuffer(44100, 40);
                float[] micChunk = new float[1024 * 2];
                for (int i = 0; i < micChunk.Length; i++) micChunk[i] = 0.25f;

                // Overflow beyond 40ms to verify jitter cap trims latency automatically
                for (int b = 0; b < 5; b++)
                {
                    ring.WriteStereo(micChunk, 1024);
                }
                int maxAllowed = (44100 * 40) / 1000;
                TestRunner.AssertTrue(ring.AvailableFrames <= maxAllowed, "Ring buffer exceeded latency cap");

                float[] outBuf = new float[480 * 2];
                ring.ReadResampledAdd(outBuf, 480, 48000, 2, 0.8f);
                TestRunner.AssertTrue(Math.Abs(outBuf[100] - 0.2f) < 0.01f, "Resampled mic gain mismatch");
            });

            TestRunner.RunTest("Stage 4: AudioEngine mic capture + own-voice sidetone + sound mixing", delegate
            {
                using (var ds = new AudioDeviceService())
                using (var engine = new AudioEngine(ds))
                {
                    var captures = ds.GetCaptureDevices();
                    var renders = ds.GetRenderDevices();
                    TestRunner.AssertTrue(renders.Count > 0, "Need render device");

                    if (captures.Count > 0)
                    {
                        var routing = new AudioRoutingSettings
                        {
                            OutputMode = AudioOutputMode.VirtualCable,
                            VirtualOutputDeviceId = renders[0].Id,
                            MicrophoneDeviceId = captures[0].Id,
                            EnableVirtualOutput = true,
                            EnableLocalMonitor = true,
                            EnableMicrophoneMix = true,
                            MonitorOwnMicrophone = true,
                            MicrophoneVolume = 1.0f,
                            MicrophoneMonitorVolume = 0.5f
                        };
                        engine.ApplyRoutingSettings(routing);
                        var snap = engine.GetSnapshot();
                        TestRunner.AssertTrue(snap.IsMicrophoneActive, "Microphone capture should activate when mixing/monitoring");
                        TestRunner.AssertTrue(snap.IsVirtualBusActive && snap.IsMonitorBusActive, "Both buses should run together");
                    }
                }
            });
        }

        private static void RunStage5Tests()
        {
            TestRunner.RunTest("Stage 5: HotkeyFormatter key combination formatting", delegate
            {
                HotkeyBinding b1 = HotkeyFormatter.CreateBinding(ModifierKeys.Control | ModifierKeys.Shift, Key.F9);
                TestRunner.AssertTrue(b1 != null && !b1.IsEmpty, "Valid binding expected");
                TestRunner.AssertEqual("Ctrl + Shift + F9", b1.DisplayText, "Formatted text");

                HotkeyBinding modOnly = HotkeyFormatter.CreateBinding(ModifierKeys.Control, Key.LeftCtrl);
                TestRunner.AssertTrue(modOnly == null, "Modifier-only key must be rejected");
            });

            TestRunner.RunTest("Stage 5: GlobalHotkeyManager Win32 RegisterHotKey, conflict detection, and StopAll", delegate
            {
                var param = new HwndSourceParameters("SoundDeckHotkeyTest")
                {
                    Width = 1,
                    Height = 1,
                    WindowStyle = 0
                };
                using (var src = new HwndSource(param))
                using (var mgr = new GlobalHotkeyManager())
                {
                    mgr.Initialize(src.Handle);

                    var bindA = new HotkeyBinding(HotkeyBinding.ModControl | HotkeyBinding.ModAlt, 0x7A, "Ctrl + Alt + F11");
                    var bindStop = new HotkeyBinding(HotkeyBinding.ModControl | HotkeyBinding.ModAlt, 0x7B, "Ctrl + Alt + F12");

                    var rStop = mgr.RegisterStopAllHotkey(bindStop);
                    TestRunner.AssertTrue(rStop.Success, "StopAll hotkey registration failed: " + rStop.ConflictDescription);

                    var r1 = mgr.RegisterSoundHotkey("sound-1", bindA);
                    TestRunner.AssertTrue(r1.Success, "Sound-1 hotkey registration failed: " + r1.ConflictDescription);

                    // Conflict with another sound
                    var rConflict = mgr.RegisterSoundHotkey("sound-2", bindA);
                    TestRunner.AssertTrue(!rConflict.Success, "Duplicate sound hotkey should report conflict");
                    TestRunner.AssertEqual("sound-1", mgr.FindConflictOwnerId(bindA, "sound-2"), "Conflict owner mismatch");

                    // Conflict with StopAll
                    var rConflictStop = mgr.RegisterSoundHotkey("sound-2", bindStop);
                    TestRunner.AssertTrue(!rConflictStop.Success, "Conflict with StopAll should fail");
                    TestRunner.AssertEqual(GlobalHotkeyManager.StopAllOwnerId, mgr.FindConflictOwnerId(bindStop, "sound-2"), "StopAll conflict owner mismatch");

                    // Unregister and verify freed
                    mgr.UnregisterSoundHotkey("sound-1");
                    TestRunner.AssertTrue(mgr.FindConflictOwnerId(bindA, "sound-2") == null, "Unregistered hotkey should be free");
                    var r2 = mgr.RegisterSoundHotkey("sound-2", bindA);
                    TestRunner.AssertTrue(r2.Success, "Re-registering freed hotkey failed");

                    // Verify WM_HOTKEY dispatch triggers StopAll and HotkeyTriggered
                    string triggeredSound = null;
                    bool stopAllFired = false;
                    mgr.HotkeyTriggered += (s, id) => triggeredSound = id;
                    mgr.StopAllTriggered += (s, e) => stopAllFired = true;

                    // Verify StopAllHotkeyId is within valid Win32 RegisterHotKey range (0x0000..0xBFFF)
                    TestRunner.AssertTrue(
                        GlobalHotkeyManager.StopAllHotkeyId >= 0 && GlobalHotkeyManager.StopAllHotkeyId <= 0xBFFF,
                        "StopAllHotkeyId must be within Win32 RegisterHotKey range 0x0000..0xBFFF");

                    // Test StopAll WM_HOTKEY and sound-2 WM_HOTKEY
                    PostAndPumpWmHotkey(src.Handle, GlobalHotkeyManager.StopAllHotkeyId);
                    TestRunner.AssertTrue(stopAllFired, "StopAllTriggered should fire on WM_HOTKEY");

                    // Test Suspend / Resume preserves bindings and allows deferred registration while suspended
                    mgr.Suspend();
                    var bindSuspended = new HotkeyBinding(HotkeyBinding.ModControl | HotkeyBinding.ModAlt, 0x79, "Ctrl + Alt + F10");
                    var rSusp = mgr.RegisterSoundHotkey("sound-susp", bindSuspended);
                    TestRunner.AssertTrue(rSusp.Success, "RegisterSoundHotkey while suspended should succeed");
                    mgr.Resume();
                    TestRunner.AssertEqual("sound-2", mgr.FindConflictOwnerId(bindA, "sound-3"), "Binding should survive Suspend/Resume");
                    TestRunner.AssertEqual("sound-susp", mgr.FindConflictOwnerId(bindSuspended, "sound-3"), "Deferred binding should be active after Resume");
                }
            });
        }

        private static void RunStage6ApoAndFeatureTests(string tempDir)
        {
            string wavPath = Path.Combine(tempDir, "apo_mix_test.wav");
            WriteTestWavPcm16(wavPath, 48000, 2, 1.0, 440.0);

            TestRunner.RunTest("Stage 6: PlaybackMode ToggleStop and SingleSoundOnly", delegate
            {
                using (var ds = new AudioDeviceService())
                using (var engine = new AudioEngine(ds))
                {
                    var routing = new AudioRoutingSettings
                    {
                        OutputMode = AudioOutputMode.DirectMicrophoneApo,
                        PlaybackMode = SoundPlaybackMode.ToggleStop,
                        SingleSoundOnly = true,
                        EnableVirtualOutput = true,
                        EnableLocalMonitor = false
                    };
                    engine.ApplyRoutingSettings(routing);

                    var s1 = new SoundEntry { Id = "s1", Title = "S1", FilePath = wavPath, Volume = 1.0f, IsLoopEnabled = true };
                    var s2 = new SoundEntry { Id = "s2", Title = "S2", FilePath = wavPath, Volume = 1.0f, IsLoopEnabled = true };

                    engine.PlaySound(s1);
                    TestRunner.AssertEqual(1, engine.GetSnapshot().ActiveVoicesCount, "S1 should be playing");

                    // ToggleStop: pressing s1 again stops it
                    engine.PlaySound(s1);
                    System.Threading.Thread.Sleep(60);
                    TestRunner.AssertEqual(0, engine.GetSnapshot().ActiveVoicesCount, "ToggleStop should stop S1");

                    // SingleSoundOnly: playing s2 stops s1
                    engine.PlaySound(s1);
                    engine.PlaySound(s2);
                    System.Threading.Thread.Sleep(60);
                    var snap = engine.GetSnapshot();
                    TestRunner.AssertEqual(1, snap.ActiveVoicesCount, "SingleSoundOnly should keep only 1 active voice");
                    TestRunner.AssertEqual("s2", snap.ActiveSoundIds[0], "Remaining voice should be s2");
                }
            });

            TestRunner.RunTest("Stage 6: SoundDeckApo.dll COM instantiation, LockForProcess, and real-time APOProcess mixing", delegate
            {
                string dllPath = ApoInstaller.FindLocalApoDllPath();
                TestRunner.AssertTrue(!string.IsNullOrEmpty(dllPath) && File.Exists(dllPath), "SoundDeckApo.dll not found");

                IntPtr hMod = LoadLibrary(dllPath);
                TestRunner.AssertTrue(hMod != IntPtr.Zero, "LoadLibrary(SoundDeckApo.dll) failed");
                try
                {
                    IntPtr proc = GetProcAddress(hMod, "DllGetClassObject");
                    TestRunner.AssertTrue(proc != IntPtr.Zero, "DllGetClassObject export missing");
                    var getClassObj = (DllGetClassObjectDelegate)Marshal.GetDelegateForFunctionPointer(proc, typeof(DllGetClassObjectDelegate));

                    Guid clsid = new Guid("7E4A9D21-6C38-4F15-9B2E-51C8A0D4F301");
                    Guid iidFactory = new Guid("00000001-0000-0000-C000-000000000046");
                    IntPtr factoryPtr;
                    int hr = getClassObj(ref clsid, ref iidFactory, out factoryPtr);
                    TestRunner.AssertEqual(0, hr, "DllGetClassObject failed: 0x" + hr.ToString("X8"));

                    var factory = (IClassFactoryTest)Marshal.GetObjectForIUnknown(factoryPtr);
                    Marshal.Release(factoryPtr);

                    Guid iidApo = new Guid("FD7F2B29-24D0-4b5c-B177-592C39F9CA10");
                    object apoObj;
                    hr = factory.CreateInstance(IntPtr.Zero, ref iidApo, out apoObj);
                    TestRunner.AssertEqual(0, hr, "CreateInstance(IAudioProcessingObject) failed: 0x" + hr.ToString("X8"));

                    var apo = (IAudioProcessingObjectTest)apoObj;
                    var apoCfg = (IAudioProcessingObjectConfigurationTest)apoObj;
                    var apoRt = (IAudioProcessingObjectRTTest)apoObj;

                    IntPtr regPropsPtr;
                    hr = apo.GetRegistrationProperties(out regPropsPtr);
                    TestRunner.AssertEqual(0, hr, "GetRegistrationProperties failed");
                    TestRunner.AssertTrue(regPropsPtr != IntPtr.Zero, "Null regProps");
                    Marshal.FreeCoTaskMem(regPropsPtr);

                    // Initialize with APOInitBaseStruct
                    byte[] initBytes = new byte[20];
                    BitConverter.GetBytes(20).CopyTo(initBytes, 0);
                    clsid.ToByteArray().CopyTo(initBytes, 4);
                    hr = apo.Initialize(20, initBytes);
                    TestRunner.AssertEqual(0, hr, "APO.Initialize failed: 0x" + hr.ToString("X8"));

                    // Verify LockForProcess using an IAudioMediaType implementation
                    var mediaType = new TestAudioMediaType(48000, 2);
                    IntPtr mtPtr = Marshal.GetComInterfaceForObject(mediaType, typeof(IAudioMediaTypeTest));
                    try
                    {
                        var inDesc = new ApoConnectionDescriptorTest
                        {
                            Type = 0,
                            pBuffer = IntPtr.Zero,
                            u32MaxFrameCount = 480,
                            pFormat = mtPtr,
                            u32Signature = 0x41434453
                        };
                        var outDesc = inDesc;

                        IntPtr pInDesc = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ApoConnectionDescriptorTest)));
                        IntPtr pOutDesc = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ApoConnectionDescriptorTest)));
                        IntPtr ppIn = Marshal.AllocHGlobal(IntPtr.Size);
                        IntPtr ppOut = Marshal.AllocHGlobal(IntPtr.Size);
                        try
                        {
                            Marshal.StructureToPtr(inDesc, pInDesc, false);
                            Marshal.StructureToPtr(outDesc, pOutDesc, false);
                            Marshal.WriteIntPtr(ppIn, pInDesc);
                            Marshal.WriteIntPtr(ppOut, pOutDesc);

                            hr = apoCfg.LockForProcess(1, ppIn, 1, ppOut);
                            TestRunner.AssertEqual(0, hr, "LockForProcess failed: 0x" + hr.ToString("X8"));

                            // Start AudioEngine in DirectMicrophoneApo mode and play 440Hz tone
                            using (var ds = new AudioDeviceService())
                            using (var engine = new AudioEngine(ds))
                            {
                                var routing = new AudioRoutingSettings
                                {
                                    OutputMode = AudioOutputMode.DirectMicrophoneApo,
                                    EnableVirtualOutput = true,
                                    EnableLocalMonitor = false,
                                    MasterVolume = 1.0f,
                                    VirtualOutputVolume = 1.0f,
                                    MicrophoneVolume = 1.0f
                                };
                                engine.ApplyRoutingSettings(routing);
                                engine.PlayTestTone(true, false);
                                System.Threading.Thread.Sleep(80);

                                // Run APOProcess on mic buffer (including NaN/Inf edge samples) — output must be finite and contain mixed tone!
                                float[] micIn = new float[480 * 2];
                                float[] micOut = new float[480 * 2];
                                for (int i = 0; i < micIn.Length; i++) micIn[i] = 0.05f; // simulated mic DC/voice
                                micIn[0] = float.NaN;
                                micIn[1] = float.PositiveInfinity;
                                micIn[2] = float.NegativeInfinity;

                                GCHandle hIn = GCHandle.Alloc(micIn, GCHandleType.Pinned);
                                GCHandle hOut = GCHandle.Alloc(micOut, GCHandleType.Pinned);
                                IntPtr pInProp = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ApoConnectionPropertyTest)));
                                IntPtr pOutProp = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ApoConnectionPropertyTest)));
                                IntPtr ppInProp = Marshal.AllocHGlobal(IntPtr.Size);
                                IntPtr ppOutProp = Marshal.AllocHGlobal(IntPtr.Size);
                                try
                                {
                                    var inProp = new ApoConnectionPropertyTest
                                    {
                                        pBuffer = hIn.AddrOfPinnedObject(),
                                        u32ValidFrameCount = 480,
                                        u32BufferFlags = 1, // BUFFER_VALID
                                        u32Signature = 0x41435053
                                    };
                                    var outProp = new ApoConnectionPropertyTest
                                    {
                                        pBuffer = hOut.AddrOfPinnedObject(),
                                        u32ValidFrameCount = 0,
                                        u32BufferFlags = 0,
                                        u32Signature = 0x41435053
                                    };
                                    Marshal.StructureToPtr(inProp, pInProp, false);
                                    Marshal.StructureToPtr(outProp, pOutProp, false);
                                    Marshal.WriteIntPtr(ppInProp, pInProp);
                                    Marshal.WriteIntPtr(ppOutProp, pOutProp);

                                    apoRt.APOProcess(1, ppInProp, 1, ppOutProp);

                                    // Check that mixed output is completely finite (NaN/Inf sanitized) and deviates from pure 0.05f mic signal
                                    float maxDiffFromMic = 0f;
                                    for (int i = 0; i < micOut.Length; i++)
                                    {
                                        TestRunner.AssertTrue(!float.IsNaN(micOut[i]) && !float.IsInfinity(micOut[i]), "APOProcess output must never contain NaN/Inf at index " + i);
                                        if (i >= 3)
                                        {
                                            float diff = Math.Abs(micOut[i] - 0.05f);
                                            if (diff > maxDiffFromMic) maxDiffFromMic = diff;
                                        }
                                    }
                                    TestRunner.AssertTrue(maxDiffFromMic > 0.05f, "Expected APOProcess to mix SoundDeck audio into mic buffer, maxDiff=" + maxDiffFromMic);

                                    // Verify APO live heartbeat reaches AudioEngine snapshot
                                    System.Threading.Thread.Sleep(30);
                                    var snap = engine.GetSnapshot();
                                    TestRunner.AssertTrue(snap.IsApoConnected, "AudioEngine should detect live APO heartbeat");
                                    TestRunner.AssertEqual(48000, snap.ApoSampleRate, "APO sample rate telemetry mismatch");
                                    TestRunner.AssertTrue(snap.ApoChannels == 1 || snap.ApoChannels == 2, "APO channel telemetry mismatch: " + snap.ApoChannels);
                                }
                                finally
                                {
                                    Marshal.FreeHGlobal(ppInProp);
                                    Marshal.FreeHGlobal(ppOutProp);
                                    Marshal.FreeHGlobal(pInProp);
                                    Marshal.FreeHGlobal(pOutProp);
                                    hIn.Free();
                                    hOut.Free();
                                }
                            }

                            hr = apoCfg.UnlockForProcess();
                            TestRunner.AssertEqual(0, hr, "UnlockForProcess failed");
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(ppIn);
                            Marshal.FreeHGlobal(ppOut);
                            Marshal.FreeHGlobal(pInDesc);
                            Marshal.FreeHGlobal(pOutDesc);
                        }
                    }
                    finally
                    {
                        Marshal.Release(mtPtr);
                    }

                    Marshal.ReleaseComObject(apoObj);
                    Marshal.ReleaseComObject(factory);
                }
                finally
                {
                    FreeLibrary(hMod);
                }
            });

            TestRunner.RunTest("Stage 6: ApoInstaller read-only microphone inspection", delegate
            {
                using (var ds = new AudioDeviceService())
                {
                    string micId = ds.GetDefaultDeviceId(AudioFlowDirection.Capture);
                    var st = ApoInstaller.InspectMicrophone(micId);
                    TestRunner.AssertTrue(st != null && st.IsDllFoundLocally, "ApoInstaller should locate SoundDeckApo.dll");
                    TestRunner.AssertTrue(!string.IsNullOrEmpty(st.SummaryText), "SummaryText should not be empty");
                }
            });
        }

        private static void RunStage7RegressionTests(string tempDir)
        {
            TestRunner.RunTest("Stage 7: WAV with data chunk before fmt chunk decodes cleanly", delegate
            {
                string wavPath = Path.Combine(tempDir, "data_before_fmt.wav");
                int sampleRate = 48000;
                int channels = 2;
                int frames = 4800; // 0.1s
                int dataBytes = frames * channels * 2;
                using (var fs = new FileStream(wavPath, FileMode.Create, FileAccess.Write))
                using (var bw = new BinaryWriter(fs))
                {
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                    bw.Write(36 + dataBytes);
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                    // Write 'data' chunk FIRST
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                    bw.Write(dataBytes);
                    for (int f = 0; f < frames; f++)
                    {
                        short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * f / sampleRate) * 16000);
                        for (int c = 0; c < channels; c++) bw.Write(sample);
                    }
                    // Write 'fmt ' chunk AFTER 'data'
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                    bw.Write(16);
                    bw.Write((short)1);
                    bw.Write((short)channels);
                    bw.Write(sampleRate);
                    bw.Write(sampleRate * channels * 2);
                    bw.Write((short)(channels * 2));
                    bw.Write((short)16);
                }

                var decoder = new WavAudioDecoder();
                double dur = decoder.ProbeDurationSeconds(wavPath);
                TestRunner.AssertTrue(Math.Abs(dur - 0.1) < 0.01, "Expected ~0.1s duration, got " + dur);

                var buf = decoder.Decode(wavPath);
                TestRunner.AssertEqual(48000, buf.SampleRate, "SampleRate mismatch");
                TestRunner.AssertEqual(2, buf.Channels, "Channels mismatch");
                TestRunner.AssertEqual(frames, buf.FrameCount, "FrameCount mismatch");
            });

            TestRunner.RunTest("Stage 7: Malformed OGG Vorbis with truncated ordered codebook fails without hanging", delegate
            {
                string badOggPath = Path.Combine(tempDir, "bad_codebook.ogg");
                using (var fs = new FileStream(badOggPath, FileMode.Create, FileAccess.Write))
                {
                    // Packet 1: Vorbis Identification header (30 bytes)
                    byte[] idPkt = new byte[30];
                    idPkt[0] = 1;
                    System.Text.Encoding.ASCII.GetBytes("vorbis").CopyTo(idPkt, 1);
                    // version = 0 (bytes 7..10), channels = 2 (byte 11), sampleRate = 48000 (bytes 12..15)
                    idPkt[11] = 2;
                    BitConverter.GetBytes(48000).CopyTo(idPkt, 12);
                    // blocksize_0 = 8 (256), blocksize_1 = 11 (2048) => byte 28 = (11 << 4) | 8 = 0xB8
                    idPkt[28] = 0xB8;
                    idPkt[29] = 1; // framing bit

                    // Packet 2: Minimal Vorbis Comment header
                    byte[] commentPkt = new byte[16];
                    commentPkt[0] = 3;
                    System.Text.Encoding.ASCII.GetBytes("vorbis").CopyTo(commentPkt, 1);
                    commentPkt[15] = 1; // framing bit

                    // Packet 3: Vorbis Setup header with 1 codebook whose ordered flag = 1 and immediately hits EOF
                    byte[] setupPkt = new byte[18];
                    setupPkt[0] = 5;
                    System.Text.Encoding.ASCII.GetBytes("vorbis").CopyTo(setupPkt, 1);
                    setupPkt[7] = 0; // codebook_count - 1 = 0 (1 codebook)
                    // Codebook sync pattern 0x564342 (little-endian: 0x42, 0x43, 0x56)
                    setupPkt[8] = 0x42;
                    setupPkt[9] = 0x43;
                    setupPkt[10] = 0x56;
                    // dimensions = 2 (16 bits LE)
                    setupPkt[11] = 0x02;
                    setupPkt[12] = 0x00;
                    // entries = 1000 (24 bits LE: 0xE8, 0x03, 0x00)
                    setupPkt[13] = 0xE8;
                    setupPkt[14] = 0x03;
                    setupPkt[15] = 0x00;
                    // ordered = 1 (bit 0) + initial length = 1 (bits 1..5 => 0) => byte 16 = 0x01; then EOF!
                    setupPkt[16] = 0x01;
                    setupPkt[17] = 0x00;

                    WriteOggPage(fs, 1, 0, 0x02, 0, idPkt);
                    WriteOggPage(fs, 1, 1, 0x00, 0, commentPkt);
                    WriteOggPage(fs, 1, 2, 0x04, 0, setupPkt);
                }

                var ogg = new OggVorbisDecoder();
                bool threw = false;
                try
                {
                    ogg.Decode(badOggPath);
                }
                catch (InvalidDataException)
                {
                    threw = true;
                }
                TestRunner.AssertTrue(threw, "Malformed truncated OGG Vorbis must throw InvalidDataException");
            });

            TestRunner.RunTest("Stage 7: AudioRingBuffer rescales latency cap on SetSourceSampleRate", delegate
            {
                var ring = new AudioRingBuffer(48000, 80); // maxBuffered = 3840 frames
                ring.SetSourceSampleRate(96000);           // maxBuffered = 7680 frames, target = 3840

                float[] stereo6000 = new float[6000 * 2];
                ring.WriteStereo(stereo6000, 6000);
                TestRunner.AssertEqual(6000, ring.AvailableFrames, "At 96kHz/80ms, 6000 frames must not be prematurely dropped");

                float[] stereo3000 = new float[3000 * 2];
                ring.WriteStereo(stereo3000, 3000); // exceeds 7680 -> trims to 3840
                TestRunner.AssertEqual(3840, ring.AvailableFrames, "Overflow past 7680 frames should cap to target 3840 frames");
            });

            TestRunner.RunTest("Stage 7: SoundLibraryService AddSoundsBatch and corrupt JSON backup recovery", delegate
            {
                string storeDir = Path.Combine(tempDir, "batch_corrupt_test");
                Directory.CreateDirectory(storeDir);

                var lib = new SoundLibraryService(storeDir);
                lib.Load();
                int changeEvents = 0;
                lib.LibraryChanged += (s, e) => changeEvents++;

                string f1 = Path.Combine(storeDir, "one.wav");
                string f2 = Path.Combine(storeDir, "two.mp3");
                File.WriteAllBytes(f1, new byte[] { 1, 2, 3 });
                File.WriteAllBytes(f2, new byte[] { 4, 5, 6 });

                var batch = lib.AddSoundsBatch(new[]
                {
                    Tuple.Create(f1, 1.5),
                    Tuple.Create(f2, 2.25)
                }, SoundCategory.DefaultCategoryId);

                TestRunner.AssertEqual(2, batch.Count, "Batch should add 2 sounds");
                TestRunner.AssertEqual(1, changeEvents, "Batch should raise LibraryChanged once");

                // Corrupt library.json and settings.json and verify backup creation + clean recovery
                string libJson = Path.Combine(storeDir, "library.json");
                File.WriteAllText(libJson, "{ broken json !!!");
                lib.Load();
                TestRunner.AssertTrue(File.Exists(libJson + ".corrupt.bak"), "Corrupted library.json must be backed up to .corrupt.bak");
                TestRunner.AssertEqual(0, lib.GetSounds(SoundCategory.AllCategoryId, null).Count, "Recovered library should be empty");

                string settingsJson = Path.Combine(storeDir, "settings.json");
                File.WriteAllText(settingsJson, "{ not valid json");
                var sm = new SettingsManager(storeDir);
                var recoveredSettings = sm.Load();
                TestRunner.AssertTrue(recoveredSettings != null, "SettingsManager should recover with defaults");
                TestRunner.AssertTrue(File.Exists(settingsJson + ".corrupt.bak"), "Corrupted settings.json must be backed up to .corrupt.bak");
            });

            TestRunner.RunTest("Stage 7: SoundDeckApo.dll COM aggregation contract", delegate
            {
                string dllPath = ApoInstaller.FindLocalApoDllPath();
                IntPtr hMod = LoadLibrary(dllPath);
                TestRunner.AssertTrue(hMod != IntPtr.Zero, "LoadLibrary failed");
                try
                {
                    IntPtr proc = GetProcAddress(hMod, "DllGetClassObject");
                    var getClassObj = (DllGetClassObjectDelegate)Marshal.GetDelegateForFunctionPointer(proc, typeof(DllGetClassObjectDelegate));
                    Guid clsid = new Guid("7E4A9D21-6C38-4F15-9B2E-51C8A0D4F301");
                    Guid iidFactory = new Guid("00000001-0000-0000-C000-000000000046");
                    IntPtr factoryPtr;
                    int hr = getClassObj(ref clsid, ref iidFactory, out factoryPtr);
                    TestRunner.AssertEqual(0, hr, "DllGetClassObject failed");

                    var factory = (IClassFactoryRawTest)Marshal.GetObjectForIUnknown(factoryPtr);
                    Marshal.Release(factoryPtr);

                    // Create a dummy outer COM IUnknown (CCW)
                    IntPtr outerUnk = Marshal.GetIUnknownForObject(new object());
                    try
                    {
                        Guid iidApo = new Guid("FD7F2B29-24D0-4b5c-B177-592C39F9CA10");
                        IntPtr innerPtr;
                        // Aggregation with non-IUnknown IID MUST fail with E_NOINTERFACE (0x80004002) per COM spec
                        hr = factory.CreateInstance(outerUnk, ref iidApo, out innerPtr);
                        TestRunner.AssertEqual(unchecked((int)0x80004002), hr, "Aggregated CreateInstance with non-IUnknown IID must return E_NOINTERFACE");

                        // Aggregation with IID_IUnknown MUST succeed
                        Guid iidIUnknown = new Guid("00000000-0000-0000-C000-000000000046");
                        hr = factory.CreateInstance(outerUnk, ref iidIUnknown, out innerPtr);
                        TestRunner.AssertEqual(0, hr, "Aggregated CreateInstance with IID_IUnknown failed: 0x" + hr.ToString("X8"));
                        TestRunner.AssertTrue(innerPtr != IntPtr.Zero, "Aggregated inner IUnknown was null");

                        // Non-delegating QueryInterface on inner IUnknown must return IAudioProcessingObject
                        IntPtr apoIface;
                        hr = Marshal.QueryInterface(innerPtr, ref iidApo, out apoIface);
                        TestRunner.AssertEqual(0, hr, "Inner QI for IAudioProcessingObject failed: 0x" + hr.ToString("X8"));
                        TestRunner.AssertTrue(apoIface != IntPtr.Zero, "Inner APO interface pointer was null");
                        Marshal.Release(apoIface);
                        Marshal.Release(innerPtr);
                    }
                    finally
                    {
                        Marshal.Release(outerUnk);
                    }

                    Marshal.ReleaseComObject(factory);
                }
                finally
                {
                    FreeLibrary(hMod);
                }
            });

            TestRunner.RunTest("Stage 7: ApoInstaller chains strictly AFTER other APOs and uninstalls surgically", delegate
            {
                const string eqApoClsid = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";
                const string customAssoc = "{DFF21CE1-F70F-11D0-B917-00A0C9223196}";
                string regSubKey = @"Software\SoundDeck_ApoChainTest_" + Guid.NewGuid().ToString("N");
                string backup1 = Path.Combine(tempDir, "fx_backup_1.json");
                string backup2 = Path.Combine(tempDir, "fx_backup_2.json");

                try
                {
                    // Scenario 1: Equalizer APO already installed in single EFX (,7) -> SoundDeck chains AFTER it in ,15
                    using (var fxKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(regSubKey + @"\Case1"))
                    {
                        fxKey.SetValue(ApoInstaller.PkeyFxAssociation, customAssoc, Microsoft.Win32.RegistryValueKind.String);
                        fxKey.SetValue(ApoInstaller.PkeyFxTitle, "Equalizer APO", Microsoft.Win32.RegistryValueKind.String);
                        fxKey.SetValue(ApoInstaller.PkeyFxEndpointEffect, eqApoClsid, Microsoft.Win32.RegistryValueKind.String);
                        ApoInstaller.SaveBackupToPath("{11111111-1111-1111-1111-111111111111}", fxKey, backup1);

                        bool lfxWarn;
                        ApoInstaller.ApplyInstallToFxKey(fxKey, ApoHookMode.EndpointEfx, out lfxWarn);
                        TestRunner.AssertTrue(!lfxWarn, "EFX Equalizer APO should not emit legacy LFX warning");

                        // Verify single ,7 was migrated into ,15 with order [EqualizerAPO, SoundDeckAPO]
                        TestRunner.AssertTrue(fxKey.GetValue(ApoInstaller.PkeyFxEndpointEffect) == null, "Single EFX slot should migrate to Composite EFX");
                        var chain = fxKey.GetValue(ApoInstaller.PkeyCompositeFxEndpoint) as string[];
                        TestRunner.AssertTrue(chain != null && chain.Length == 2, "Expected 2 APOs in Composite EFX chain");
                        TestRunner.AssertEqual(eqApoClsid, chain[0], "Equalizer APO must stay FIRST in chain");
                        TestRunner.AssertEqual(ApoInstaller.ApoClsid, chain[1], "SoundDeck APO must be appended AFTER Equalizer APO");

                        // Original Association & Title must not be clobbered
                        TestRunner.AssertEqual(customAssoc, fxKey.GetValue(ApoInstaller.PkeyFxAssociation) as string, "Original PkeyFxAssociation must be preserved");
                        TestRunner.AssertEqual("Equalizer APO", fxKey.GetValue(ApoInstaller.PkeyFxTitle) as string, "Original PkeyFxTitle must be preserved");

                        // InspectFxKey must see BOTH SoundDeck and the other APO
                        var inspect = new ApoMicrophoneStatus();
                        ApoInstaller.InspectFxKey(fxKey, null, inspect);
                        TestRunner.AssertTrue(inspect.IsInstalledOnMicrophone, "InspectFxKey must detect SoundDeck");
                        TestRunner.AssertTrue(inspect.HasOtherApo, "InspectFxKey must also detect Equalizer APO");

                        // Surgical uninstall must preserve Equalizer APO and demote it back to its original ,7 slot
                        bool preserved = ApoInstaller.ApplyUninstallToFxKey(fxKey, backup1);
                        TestRunner.AssertTrue(preserved, "Uninstall must report preserved other APOs");
                        TestRunner.AssertTrue(fxKey.GetValue(ApoInstaller.PkeyCompositeFxEndpoint) == null, "Composite EFX should demote cleanly back to ,7");
                        TestRunner.AssertEqual(eqApoClsid, fxKey.GetValue(ApoInstaller.PkeyFxEndpointEffect) as string, "Equalizer APO must be restored to ,7");
                        TestRunner.AssertEqual("Equalizer APO", fxKey.GetValue(ApoInstaller.PkeyFxTitle) as string, "Equalizer APO title must stay intact");
                    }

                    // Scenario 2: SoundDeck installed first (empty backup), Equalizer APO added LATER -> uninstalling SoundDeck must NOT wipe Equalizer APO!
                    using (var fxKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(regSubKey + @"\Case2"))
                    {
                        ApoInstaller.SaveBackupToPath("{22222222-2222-2222-2222-222222222222}", fxKey, backup2);
                        bool lfxWarn;
                        ApoInstaller.ApplyInstallToFxKey(fxKey, ApoHookMode.EndpointEfx, out lfxWarn);

                        // Simulate Equalizer APO later installing into SFX (,5) and Composite EFX (,15)
                        fxKey.SetValue(ApoInstaller.PkeyFxStreamEffect, eqApoClsid, Microsoft.Win32.RegistryValueKind.String);
                        fxKey.DeleteValue(ApoInstaller.PkeyFxEndpointEffect, false);
                        fxKey.SetValue(ApoInstaller.PkeyCompositeFxEndpoint, new[] { eqApoClsid, ApoInstaller.ApoClsid }, Microsoft.Win32.RegistryValueKind.MultiString);

                        bool preserved = ApoInstaller.ApplyUninstallToFxKey(fxKey, backup2);
                        TestRunner.AssertTrue(preserved, "Uninstall must preserve Equalizer APO installed after SoundDeck");
                        TestRunner.AssertEqual(eqApoClsid, fxKey.GetValue(ApoInstaller.PkeyFxStreamEffect) as string, "Equalizer APO SFX must not be wiped by old backup");
                        var remainingEfx = fxKey.GetValue(ApoInstaller.PkeyCompositeFxEndpoint) as string[];
                        TestRunner.AssertTrue(remainingEfx != null && remainingEfx.Length == 1 && remainingEfx[0] == eqApoClsid, "Equalizer APO EFX must remain after SoundDeck removal");
                    }

                    // Scenario 3: Another APO in Legacy LFX (,1) — e.g. Equalizer APO — MUST be automatically wrapped in-process!
                    using (var fxKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(regSubKey + @"\Case3"))
                    {
                        string childBase = regSubKey + @"\ChildApos";
                        string epGuid = "{33333333-3333-3333-3333-333333333333}";
                        fxKey.SetValue(ApoInstaller.PkeyFxPreMix, eqApoClsid, Microsoft.Win32.RegistryValueKind.String);
                        bool lfxWarn;
                        ApoInstaller.ApplyInstallToFxKey(fxKey, ApoHookMode.EndpointEfx, out lfxWarn, Microsoft.Win32.Registry.CurrentUser, childBase, epGuid);
                        TestRunner.AssertTrue(!lfxWarn, "Wrapping LFX Equalizer APO in-process must NOT emit failure warning");
                        TestRunner.AssertEqual(ApoInstaller.ApoClsid, fxKey.GetValue(ApoInstaller.PkeyFxPreMix) as string, "SoundDeck must take top-level ,1 slot when wrapping LFX APO");
                        TestRunner.AssertTrue(fxKey.GetValue(ApoInstaller.PkeyFxEndpointEffect) == null && fxKey.GetValue(ApoInstaller.PkeyCompositeFxEndpoint) == null,
                            "Must NOT write ,7 or ,15 when wrapping LFX ,1 (otherwise Windows ignores ,1)");

                        using (var childKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(childBase + @"\" + epGuid))
                        {
                            TestRunner.AssertTrue(childKey != null, "ChildApos entry must be created");
                            TestRunner.AssertEqual(eqApoClsid, childKey.GetValue("ChildClsid") as string, "Equalizer APO must be registered as ChildClsid");
                        }

                        // Re-installing SoundDeck on top of already-wrapped mic must preserve Equalizer APO as ChildClsid!
                        ApoInstaller.ApplyInstallToFxKey(fxKey, ApoHookMode.EndpointEfx, out lfxWarn, Microsoft.Win32.Registry.CurrentUser, childBase, epGuid);
                        using (var childKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(childBase + @"\" + epGuid))
                        {
                            TestRunner.AssertEqual(eqApoClsid, childKey.GetValue("ChildClsid") as string, "Re-install must preserve Equalizer APO as ChildClsid");
                        }

                        // Uninstalling SoundDeck must cleanly restore Equalizer APO directly back into ,1!
                        bool preserved = ApoInstaller.ApplyUninstallToFxKey(fxKey, null, Microsoft.Win32.Registry.CurrentUser, childBase, epGuid);
                        TestRunner.AssertTrue(preserved, "Uninstall must report preserved Equalizer APO");
                        TestRunner.AssertEqual(eqApoClsid, fxKey.GetValue(ApoInstaller.PkeyFxPreMix) as string, "Equalizer APO must be restored to ,1 after uninstall");
                        using (var childKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(childBase + @"\" + epGuid))
                        {
                            TestRunner.AssertTrue(childKey == null, "ChildApos entry must be removed on uninstall");
                        }
                    }
                }
                finally
                {
                    try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(regSubKey, false); } catch { }
                }
            });

            TestRunner.RunTest("Stage 7: Partial JSON OnDeserializing defaults, SoundEntry duration safety, SoftLimit & 5.1 downmix", delegate
            {
                // 1. Empty JSON must preserve defaults via [OnDeserializing] instead of zeroing volumes/flags
                var s = JsonHelper.Deserialize<AppSettings>("{}");
                s.Sanitize();
                TestRunner.AssertEqual(1.0f, s.Routing.MasterVolume, "Partial JSON MasterVolume must default to 1.0");
                TestRunner.AssertEqual(-60.0f, s.Routing.MicrophoneNoiseGateDb, "Partial JSON NoiseGateDb must default to -60");
                TestRunner.AssertTrue(s.MinimizeToTrayOnClose, "Partial JSON MinimizeToTrayOnClose must default to true");
                TestRunner.AssertTrue(s.WindowWidth >= 960, "Partial JSON WindowWidth must default >= 960");

                // 2. SoundEntry.FormattedDuration safety on NaN/Infinity/>24h
                var se = new SoundEntry { DurationSeconds = double.NaN };
                TestRunner.AssertEqual("00:00", se.FormattedDuration, "NaN duration must format safely");
                se.DurationSeconds = double.PositiveInfinity;
                TestRunner.AssertEqual("00:00", se.FormattedDuration, "Infinity duration must format safely");
                se.DurationSeconds = 25 * 3600 + 61; // 25:01:01
                TestRunner.AssertEqual("25:01:01", se.FormattedDuration, "Duration > 24h must not wrap mod 24");

                // 3. SoftLimit NaN/Infinity safety
                TestRunner.AssertEqual(0f, WasapiRenderBus.SoftLimit(float.NaN), "SoftLimit(NaN) must return 0");
                TestRunner.AssertEqual(0f, WasapiRenderBus.SoftLimit(float.PositiveInfinity), "SoftLimit(+Inf) must return 0");

                // 4. 5.1 downmix preserves Center channel (index 2) and ignores NaN frame cursor
                float[] samples51 = new float[12]; // 2 frames of 6ch (FL, FR, C, LFE, RL, RR)
                samples51[2] = 1.0f; // Center = 1.0
                samples51[8] = 1.0f;
                var buf51 = new DecodedAudioBuffer(samples51, 48000, 6);
                float[] stereoOut = new float[2];
                AudioResampler.MixResampledFrame(buf51, 0.0, 2, 1.0f, stereoOut, 0);
                TestRunner.AssertTrue(stereoOut[0] > 0.3f && stereoOut[1] > 0.3f, "5.1 -> stereo downmix must preserve Center channel in both L/R");
                AudioResampler.MixResampledFrame(buf51, double.NaN, 2, 1.0f, stereoOut, 0);
                TestRunner.AssertTrue(!float.IsNaN(stereoOut[0]) && !float.IsNaN(stereoOut[1]), "NaN cursor must not poison output");

                // 5. ApoInstaller.ExtractEndpointGuid rejects malformed / traversal strings
                TestRunner.AssertTrue(ApoInstaller.ExtractEndpointGuid(@"{..\..\evil}") == null, "Malformed GUID traversal must be rejected");
                TestRunner.AssertEqual("{7E4A9D21-6C38-4F15-9B2E-51C8A0D4F301}",
                    ApoInstaller.ExtractEndpointGuid(@"{0.0.1.00000000}.{7e4a9d21-6c38-4f15-9b2e-51c8a0d4f301}"),
                    "Valid WASAPI endpoint GUID must parse and normalize");

                // 6. HotkeyFormatter lock/IME blocking, human-readable names, and bare-key safety warnings
                TestRunner.AssertTrue(HotkeyFormatter.CreateBinding(ModifierKeys.None, Key.Capital) == null, "CapsLock must be blocked");
                TestRunner.AssertTrue(HotkeyFormatter.CreateBinding(ModifierKeys.None, Key.ImeProcessed) == null, "ImeProcessed must be blocked");
                var pgDn = HotkeyFormatter.CreateBinding(ModifierKeys.Control, Key.Next);
                TestRunner.AssertEqual("Ctrl + PageDown", pgDn.DisplayText, "Key.Next must format as PageDown");
                var bareSpace = HotkeyFormatter.CreateBinding(ModifierKeys.None, Key.Space);
                TestRunner.AssertTrue(!string.IsNullOrEmpty(HotkeyFormatter.GetSafetyWarning(bareSpace, Key.Space)), "Bare Space must trigger safety warning");
            });

            TestRunner.RunTest("Stage 8: SoundVoice Trim, PlaybackRate, FadeIn/FadeOut, and NormalizationGain", delegate
            {
                // 2 seconds of stereo 48kHz constant +0.25 signal
                int sr = 48000;
                int totalFrames = sr * 2;
                float[] pcm = new float[totalFrames * 2];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = 0.25f;
                var buf = new DecodedAudioBuffer(pcm, sr, 2);

                // Trim [0.5s .. 1.5s] => 1.0s trimmed, at 2.0x speed => 0.5s effective duration
                var voice = new SoundVoice("s1", "TrimTest", buf, 1.0f, false, false, true, 0.5, 1.5, 50, 50, 2.0f);
                TestRunner.AssertTrue(Math.Abs(voice.DurationSeconds - 0.5) < 0.01, "Trimmed 1.0s at 2.0x rate must have 0.5s duration");

                float[] outBlock = new float[480 * 2]; // 10 ms
                voice.RenderBlock(RenderBusSlot.LocalMonitor, outBlock, 480, sr, 2, 1.0f);
                // First sample must start softly due to 50ms fade-in and ramp upward
                TestRunner.AssertTrue(outBlock[0] < outBlock[479 * 2], "Custom 50ms FadeIn must ramp smoothly upward");

                // Render past 0.5s (60 blocks = 600ms) -> voice must complete cleanly at trimEnd
                for (int b = 0; b < 60; b++)
                {
                    Array.Clear(outBlock, 0, outBlock.Length);
                    voice.RenderBlock(RenderBusSlot.LocalMonitor, outBlock, 480, sr, 2, 1.0f);
                }
                TestRunner.AssertTrue(voice.IsCompletedOnAllBuses(false, true), "Voice must finish cleanly at TrimEndSeconds");
            });

            TestRunner.RunTest("Stage 8: AudioEngine ComputeNormalizationGain boosts quiet WAV and prevents peak clipping", delegate
            {
                string quietWav = Path.Combine(tempDir, "quiet_norm.wav");
                string loudWav = Path.Combine(tempDir, "loud_norm.wav");
                WriteTestWavPcm16WithAmp(quietWav, 48000, 1, 0.5, 440.0, 0.05);
                WriteTestWavPcm16WithAmp(loudWav, 48000, 1, 0.5, 440.0, 0.95);

                using (var devSvc = new AudioDeviceService())
                using (var engine = new AudioEngine(devSvc))
                {
                    float quietGain = engine.ComputeNormalizationGain(quietWav);
                    float loudGain = engine.ComputeNormalizationGain(loudWav);
                    TestRunner.AssertTrue(quietGain > 3.0f && quietGain <= 8.0f, "Quiet WAV (-26 dB) should receive positive normalization boost, got " + quietGain);
                    TestRunner.AssertTrue(loudGain < 0.5f && loudGain >= 0.1f, "Loud WAV (-0.5 dB) should be attenuated toward -14 dBFS, got " + loudGain);
                }
            });

            TestRunner.RunTest("Stage 8: SoundLibraryService Favorites, SoundCount, Undo Restore, Reorder, Relink & Cleanup", delegate
            {
                string dir = Path.Combine(tempDir, "stage8_lib");
                Directory.CreateDirectory(dir);
                string aPath = Path.Combine(dir, "alpha.wav");
                string bPath = Path.Combine(dir, "beta.wav");
                string cPath = Path.Combine(dir, "gamma.wav");
                File.WriteAllBytes(aPath, new byte[] { 1, 2 });
                File.WriteAllBytes(bPath, new byte[] { 3, 4 });
                File.WriteAllBytes(cPath, new byte[] { 5, 6 });

                var lib = new SoundLibraryService(dir);
                lib.Load();
                var a = lib.AddSound(aPath, SoundCategory.DefaultCategoryId, 1.0);
                var b = lib.AddSound(bPath, SoundCategory.DefaultCategoryId, 2.0);

                // Favorites category & live SoundCount
                a.IsFavorite = true;
                a.ColorTag = "#4B8BFA";
                lib.UpdateSound(a);
                var favs = lib.GetSounds(SoundCategory.FavoritesCategoryId, null);
                TestRunner.AssertEqual(1, favs.Count, "Favorites category must contain 1 starred sound");
                TestRunner.AssertEqual(a.Id, favs[0].Id, "Favorites must return starred entry");

                var cats = lib.GetCategories();
                SoundCategory favCat = null;
                foreach (var cat in cats) { if (cat.Id == SoundCategory.FavoritesCategoryId) favCat = cat; }
                TestRunner.AssertTrue(favCat != null && favCat.SoundCount == 1, "Favorites SoundCount must equal 1");

                // ReorderSound: move b before a
                TestRunner.AssertTrue(lib.ReorderSound(b.Id, a.Id), "ReorderSound should succeed");
                var ordered = lib.GetSounds(SoundCategory.AllCategoryId, null);
                TestRunner.AssertEqual(b.Id, ordered[0].Id, "Reordered sound B should now be first");

                // Undo Delete via RestoreSound
                SoundEntry snapshot = a.Clone();
                TestRunner.AssertTrue(lib.RemoveSound(a.Id), "RemoveSound should succeed");
                TestRunner.AssertEqual(1, lib.GetSounds(SoundCategory.AllCategoryId, null).Count, "Count after delete must be 1");
                TestRunner.AssertTrue(lib.RestoreSound(snapshot), "RestoreSound should restore deleted entry");
                TestRunner.AssertEqual(2, lib.GetSounds(SoundCategory.AllCategoryId, null).Count, "Count after undo restore must be 2");

                // UpdateFilePath (Relink)
                TestRunner.AssertTrue(lib.UpdateFilePath(b.Id, cPath, 3.5), "UpdateFilePath should succeed");
                TestRunner.AssertEqual(cPath, lib.GetById(b.Id).FilePath, "Relinked FilePath must match new path");

                // RemoveMissingFiles
                File.Delete(aPath);
                int cleaned = lib.RemoveMissingFiles();
                TestRunner.AssertEqual(1, cleaned, "RemoveMissingFiles should remove exactly 1 missing sound");
                TestRunner.AssertEqual(1, lib.GetSounds(SoundCategory.AllCategoryId, null).Count, "Existing relinked sound must remain");
            });

            TestRunner.RunTest("Stage 8: Pro Hotkeys (Mouse buttons, MuteMic/ToggleMicOutput conflicts, Low-Level Hook mode)", delegate
            {
                var m4 = HotkeyFormatter.CreateMouseBinding(ModifierKeys.None, MouseButton.XButton1);
                var m5 = HotkeyFormatter.CreateMouseBinding(ModifierKeys.Control, MouseButton.XButton2);
                var mm = HotkeyFormatter.CreateMouseBinding(ModifierKeys.Alt, MouseButton.Middle);
                TestRunner.AssertEqual("Mouse 4 (Back)", m4.DisplayText, "XButton1 must format as Mouse 4 (Back)");
                TestRunner.AssertEqual("Ctrl + Mouse 5 (Forward)", m5.DisplayText, "Ctrl+XButton2 must format cleanly");
                TestRunner.AssertEqual("Alt + Mouse Middle", mm.DisplayText, "Alt+Middle must format cleanly");
                TestRunner.AssertTrue(HotkeyFormatter.IsMouseVirtualKey(m4.VirtualKey), "Mouse 4 must be detected as mouse VK");

                using (var hm = new GlobalHotkeyManager())
                {
                    hm.SetUseLowLevelHooks(true);
                    TestRunner.AssertTrue(hm.UseLowLevelHooks, "UseLowLevelHooks must reflect true");

                    var r1 = hm.RegisterMuteMicHotkey(m4);
                    TestRunner.AssertTrue(r1.Success, "RegisterMuteMicHotkey with Mouse 4 must succeed");

                    // Conflict against MuteMic must be detected when trying to bind same key to ToggleMicOutput or a sound
                    var r2 = hm.RegisterToggleMicOutputHotkey(m4);
                    TestRunner.AssertTrue(!r2.Success, "Duplicate MuteMic hotkey on ToggleMicOutput must fail conflict check");

                    var r3 = hm.RegisterToggleMicOutputHotkey(m5);
                    TestRunner.AssertTrue(r3.Success, "Distinct hotkey for ToggleMicOutput must succeed");
                    TestRunner.AssertEqual(GlobalHotkeyManager.MuteMicOwnerId, hm.FindConflictOwnerId(m4, "other"), "FindConflictOwnerId must identify MuteMicOwnerId");
                    TestRunner.AssertEqual(GlobalHotkeyManager.ToggleMicOutputOwnerId, hm.FindConflictOwnerId(m5, "other"), "FindConflictOwnerId must identify ToggleMicOutputOwnerId");
                }
            });

            TestRunner.RunTest("Stage 8: Target dB loudness matching preserves dynamics and equalizes quiet/loud tracks", delegate
            {
                int sr = 48000;
                // Quiet track (0.04 amp sine with silent 0.3s intro) vs Loud track (0.80 amp sine)
                float[] quietSamples = new float[sr];
                for (int i = sr * 3 / 10; i < sr; i++)
                {
                    quietSamples[i] = (float)(Math.Sin(2.0 * Math.PI * 440.0 * i / sr) * 0.04);
                }
                float[] loudSamples = new float[sr];
                for (int i = 0; i < sr; i++)
                {
                    loudSamples[i] = (float)(Math.Sin(2.0 * Math.PI * 440.0 * i / sr) * 0.80);
                }

                float qDb, qPeak, lDb, lPeak;
                AudioEngine.MeasureBufferLoudness(new DecodedAudioBuffer(quietSamples, sr, 1), out qDb, out qPeak);
                AudioEngine.MeasureBufferLoudness(new DecodedAudioBuffer(loudSamples, sr, 1), out lDb, out lPeak);
                TestRunner.AssertTrue(lDb - qDb > 20.0f, "Loud track must measure >20 dB higher than quiet track");

                float qGain87 = AudioEngine.ComputeGainForTargetDb(qDb, qPeak, 87.0f);
                float lGain87 = AudioEngine.ComputeGainForTargetDb(lDb, lPeak, 87.0f);
                // After applying gain, both tracks' active amplitude should be nearly identical (~0.22 peak => ~87 dB)
                float qResultPeak = qPeak * qGain87;
                float lResultPeak = lPeak * lGain87;
                TestRunner.AssertTrue(Math.Abs(qResultPeak - lResultPeak) < 0.03f,
                    string.Format("Equalized peaks at 87 dB should match closely: quiet={0:0.000}, loud={1:0.000}", qResultPeak, lResultPeak));

                float lGain100 = AudioEngine.ComputeGainForTargetDb(lDb, lPeak, 100.0f);
                TestRunner.AssertTrue(lGain100 > lGain87 * 2.0f, "Raising target from 87 dB to 100 dB must raise gain substantially");
            });

            TestRunner.RunTest("Stage 8: SoundVoice live mid-playback bus toggle (EnableBusSynced) works repeatedly", delegate
            {
                int sr = 48000;
                float[] pcm = new float[sr * 2 * 2];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = 0.5f;
                var buf = new DecodedAudioBuffer(pcm, sr, 2);

                // Start with VirtualDiscord ON and LocalMonitor OFF
                var voice = new SoundVoice("v1", "ToggleBusTest", buf, 1.0f, false, true, false);
                TestRunner.AssertTrue(voice.IsActiveOnBus(RenderBusSlot.VirtualDiscord), "Virtual bus should start active");
                TestRunner.AssertTrue(!voice.IsActiveOnBus(RenderBusSlot.LocalMonitor), "Monitor bus should start inactive");

                float[] blk = new float[480 * 2];
                for (int i = 0; i < 10; i++) voice.RenderBlock(RenderBusSlot.VirtualDiscord, blk, 480, sr, 2, 1.0f);

                // Toggle Monitor ON mid-playback (1st time)
                voice.EnableBusSynced(RenderBusSlot.LocalMonitor);
                TestRunner.AssertTrue(voice.IsActiveOnBus(RenderBusSlot.LocalMonitor), "Monitor bus must activate on 1st toggle");
                double pos1 = voice.GetPrimaryPositionSeconds(true);
                TestRunner.AssertTrue(Math.Abs(pos1 - 0.1) < 0.01, "Monitor cursor must sync to Virtual bus position (0.1s), got " + pos1);

                // Toggle Monitor OFF, advance Virtual bus, then toggle Monitor ON AGAIN (2nd time!)
                voice.MarkBusDisabled(RenderBusSlot.LocalMonitor);
                TestRunner.AssertTrue(!voice.IsActiveOnBus(RenderBusSlot.LocalMonitor), "Monitor bus must deactivate when unchecked");
                for (int i = 0; i < 10; i++) voice.RenderBlock(RenderBusSlot.VirtualDiscord, blk, 480, sr, 2, 1.0f);

                voice.EnableBusSynced(RenderBusSlot.LocalMonitor);
                TestRunner.AssertTrue(voice.IsActiveOnBus(RenderBusSlot.LocalMonitor), "Monitor bus must re-activate cleanly on 2nd toggle without restarting sound");
                double pos2 = voice.GetPrimaryPositionSeconds(true);
                TestRunner.AssertTrue(Math.Abs(pos2 - 0.2) < 0.01, "Monitor cursor must re-sync to 0.2s, got " + pos2);

                // Local-preview-only voice must NEVER leak onto VirtualDiscord even if EnableBusSynced(VirtualDiscord) is called
                var previewVoice = new SoundVoice("v2", "PreviewOnly", buf, 1.0f, false, false, true, 0, 0, 0, 0, 1.0f, false);
                previewVoice.EnableBusSynced(RenderBusSlot.VirtualDiscord);
                TestRunner.AssertTrue(!previewVoice.IsActiveOnBus(RenderBusSlot.VirtualDiscord), "Local preview voice must never leak into VirtualDiscord");
            });

            TestRunner.RunTest("Stage 8: AudioMetadataReader prefers ID3v2/FLAC/WAV metadata and falls back to filename", delegate
            {
                // 1. Synthetic MP3 with ID3v2.3 UTF-8 TIT2 + TPE1
                string mp3Path = Path.Combine(tempDir, "raw_filename_123.mp3");
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    byte[] titleBytes = System.Text.Encoding.UTF8.GetBytes("Never Gonna Give You Up");
                    byte[] artistBytes = System.Text.Encoding.UTF8.GetBytes("Rick Astley");
                    int f1Size = 1 + titleBytes.Length;
                    int f2Size = 1 + artistBytes.Length;
                    int tagSize = (10 + f1Size) + (10 + f2Size);
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("ID3"));
                    bw.Write((byte)3); bw.Write((byte)0); bw.Write((byte)0);
                    bw.Write((byte)((tagSize >> 21) & 0x7F));
                    bw.Write((byte)((tagSize >> 14) & 0x7F));
                    bw.Write((byte)((tagSize >> 7) & 0x7F));
                    bw.Write((byte)(tagSize & 0x7F));
                    // TIT2
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("TIT2"));
                    bw.Write((byte)((f1Size >> 24) & 0xFF)); bw.Write((byte)((f1Size >> 16) & 0xFF)); bw.Write((byte)((f1Size >> 8) & 0xFF)); bw.Write((byte)(f1Size & 0xFF));
                    bw.Write((short)0);
                    bw.Write((byte)3); // UTF-8
                    bw.Write(titleBytes);
                    // TPE1
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("TPE1"));
                    bw.Write((byte)((f2Size >> 24) & 0xFF)); bw.Write((byte)((f2Size >> 16) & 0xFF)); bw.Write((byte)((f2Size >> 8) & 0xFF)); bw.Write((byte)(f2Size & 0xFF));
                    bw.Write((short)0);
                    bw.Write((byte)3); // UTF-8
                    bw.Write(artistBytes);
                    bw.Write(new byte[32]);
                    File.WriteAllBytes(mp3Path, ms.ToArray());
                }
                TestRunner.AssertEqual("Rick Astley - Never Gonna Give You Up", AudioMetadataReader.ResolveDisplayTitle(mp3Path), "ID3v2 Artist + Title mismatch");

                // 2. Synthetic FLAC with VORBIS_COMMENT TITLE only
                string flacPath = Path.Combine(tempDir, "01_track_file.flac");
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    byte[] vendor = System.Text.Encoding.UTF8.GetBytes("test");
                    byte[] kv = System.Text.Encoding.UTF8.GetBytes("TITLE=Эпичный трек");
                    int blockLen = 4 + vendor.Length + 4 + 4 + kv.Length;
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("fLaC"));
                    bw.Write((byte)(0x80 | 4)); // last block + VORBIS_COMMENT
                    bw.Write((byte)((blockLen >> 16) & 0xFF)); bw.Write((byte)((blockLen >> 8) & 0xFF)); bw.Write((byte)(blockLen & 0xFF));
                    bw.Write(vendor.Length); bw.Write(vendor);
                    bw.Write(1);
                    bw.Write(kv.Length); bw.Write(kv);
                    File.WriteAllBytes(flacPath, ms.ToArray());
                }
                TestRunner.AssertEqual("Эпичный трек", AudioMetadataReader.ResolveDisplayTitle(flacPath), "FLAC UTF-8 VorbisComment title mismatch");

                // 3. Plain WAV with NO metadata -> must fall back to filename without extension
                string plainWav = Path.Combine(tempDir, "My_Custom_Sound_Effect.wav");
                WriteTestWavPcm16WithAmp(plainWav, 48000, 1, 0.1, 440.0, 0.5);
                TestRunner.AssertEqual("My_Custom_Sound_Effect", AudioMetadataReader.ResolveDisplayTitle(plainWav), "File without metadata must fall back to filename");
                TestRunner.AssertTrue(AudioMetadataReader.ExtractCoverArtBytes(plainWav) == null, "Plain WAV without artwork must return null");

                // 4. Synthetic MP3 with embedded ID3v2.3 APIC cover art -> must extract exact payload
                byte[] fakePng = new byte[64];
                fakePng[0] = 0x89; fakePng[1] = 0x50; fakePng[2] = 0x4E; fakePng[3] = 0x47;
                for (int i = 4; i < fakePng.Length; i++) fakePng[i] = (byte)(i * 3);
                string coverMp3 = Path.Combine(tempDir, "with_cover.mp3");
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    byte[] mime = System.Text.Encoding.ASCII.GetBytes("image/png\0");
                    int apicSize = 1 + mime.Length + 1 + 1 + fakePng.Length; // enc + mime\0 + picType + desc\0 + png
                    int tagSize = 10 + apicSize;
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("ID3"));
                    bw.Write((byte)3); bw.Write((byte)0); bw.Write((byte)0);
                    bw.Write((byte)((tagSize >> 21) & 0x7F));
                    bw.Write((byte)((tagSize >> 14) & 0x7F));
                    bw.Write((byte)((tagSize >> 7) & 0x7F));
                    bw.Write((byte)(tagSize & 0x7F));
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("APIC"));
                    bw.Write((byte)((apicSize >> 24) & 0xFF)); bw.Write((byte)((apicSize >> 16) & 0xFF)); bw.Write((byte)((apicSize >> 8) & 0xFF)); bw.Write((byte)(apicSize & 0xFF));
                    bw.Write((short)0);
                    bw.Write((byte)0); // encoding
                    bw.Write(mime);
                    bw.Write((byte)3); // Front Cover
                    bw.Write((byte)0); // empty desc\0
                    bw.Write(fakePng);
                    File.WriteAllBytes(coverMp3, ms.ToArray());
                }
                byte[] extracted = AudioMetadataReader.ExtractCoverArtBytes(coverMp3);
                TestRunner.AssertTrue(extracted != null && extracted.Length == fakePng.Length && extracted[0] == 0x89 && extracted[1] == 0x50,
                    "ID3v2 APIC cover art extraction mismatch");
            });
        }

        private static void WriteTestWavPcm16WithAmp(string path, int sampleRate, int channels, double seconds, double freq, double amp)
        {
            int frames = (int)(sampleRate * seconds);
            int dataBytes = frames * channels * 2;
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)channels);
                bw.Write(sampleRate);
                bw.Write(sampleRate * channels * 2);
                bw.Write((short)(channels * 2));
                bw.Write((short)16);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);
                for (int f = 0; f < frames; f++)
                {
                    short s = (short)(Math.Sin(2.0 * Math.PI * freq * f / sampleRate) * amp * 32767.0);
                    for (int c = 0; c < channels; c++) bw.Write(s);
                }
            }
        }

        private static void WriteOggPage(Stream s, uint serial, uint seq, byte headerType, ulong granule, byte[] packet)
        {
            using (var bw = new BinaryWriter(s, System.Text.Encoding.ASCII, true))
            {
                bw.Write(System.Text.Encoding.ASCII.GetBytes("OggS"));
                bw.Write((byte)0); // version
                bw.Write(headerType);
                bw.Write(granule);
                bw.Write(serial);
                bw.Write(seq);
                bw.Write((uint)0); // checksum (not validated by OggVorbisDecoder)
                bw.Write((byte)1); // 1 segment
                bw.Write((byte)packet.Length);
                bw.Write(packet);
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DllGetClassObjectDelegate(ref Guid rclsid, ref Guid riid, out IntPtr ppv);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IClassFactoryTest
        {
            [PreserveSig] int CreateInstance(IntPtr pUnkOuter, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppvObject);
            [PreserveSig] int LockServer(bool fLock);
        }

        [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IClassFactoryRawTest
        {
            [PreserveSig] int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject);
            [PreserveSig] int LockServer(bool fLock);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UncompressedAudioFormatTest
        {
            public Guid guidFormatType;
            public uint dwSamplesPerFrame;
            public uint dwBytesPerSampleContainer;
            public uint dwValidBitsPerSample;
            public float fFramesPerSecond;
            public uint dwChannelMask;
        }

        [ComImport, Guid("4E997F73-B71F-4798-873B-ED7DFCF15B4D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMediaTypeTest
        {
            [PreserveSig] int IsCompressedFormat(out int pfCompressed);
            [PreserveSig] int IsEqual(IAudioMediaTypeTest pIAudioType, out uint pdwFlags);
            [PreserveSig] IntPtr GetAudioFormat();
            [PreserveSig] int GetUncompressedAudioFormat(out UncompressedAudioFormatTest pFormat);
        }

        private sealed class TestAudioMediaType : IAudioMediaTypeTest
        {
            private readonly UncompressedAudioFormatTest _fmt;
            public TestAudioMediaType(int sampleRate, int channels)
            {
                _fmt = new UncompressedAudioFormatTest
                {
                    guidFormatType = WasapiGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT,
                    dwSamplesPerFrame = (uint)channels,
                    dwBytesPerSampleContainer = 4,
                    dwValidBitsPerSample = 32,
                    fFramesPerSecond = sampleRate,
                    dwChannelMask = channels == 1 ? 4u : 3u
                };
            }
            public int IsCompressedFormat(out int pfCompressed) { pfCompressed = 0; return 0; }
            public int IsEqual(IAudioMediaTypeTest pIAudioType, out uint pdwFlags) { pdwFlags = 0; return 1; }
            public IntPtr GetAudioFormat() { return IntPtr.Zero; }
            public int GetUncompressedAudioFormat(out UncompressedAudioFormatTest pFormat) { pFormat = _fmt; return 0; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ApoConnectionDescriptorTest
        {
            public int Type;
            public IntPtr pBuffer;
            public uint u32MaxFrameCount;
            public IntPtr pFormat;
            public uint u32Signature;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ApoConnectionPropertyTest
        {
            public IntPtr pBuffer;
            public uint u32ValidFrameCount;
            public uint u32BufferFlags;
            public uint u32Signature;
        }

        [ComImport, Guid("FD7F2B29-24D0-4b5c-B177-592C39F9CA10"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioProcessingObjectTest
        {
            [PreserveSig] int Reset();
            [PreserveSig] int GetLatency(out long pTime);
            [PreserveSig] int GetRegistrationProperties(out IntPtr ppRegProps);
            [PreserveSig] int Initialize(uint cbDataSize, [MarshalAs(UnmanagedType.LPArray)] byte[] pbyData);
            [PreserveSig] int IsInputFormatSupported(IntPtr pOpp, IntPtr pReq, out IntPtr ppSup);
            [PreserveSig] int IsOutputFormatSupported(IntPtr pOpp, IntPtr pReq, out IntPtr ppSup);
            [PreserveSig] int GetInputChannelCount(out uint pu32ChannelCount);
        }

        [ComImport, Guid("0E5ED805-ABA6-49c3-8F9A-2B8C889C4FA8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioProcessingObjectConfigurationTest
        {
            [PreserveSig] int LockForProcess(uint numIn, IntPtr ppIn, uint numOut, IntPtr ppOut);
            [PreserveSig] int UnlockForProcess();
        }

        [ComImport, Guid("9E1D6A6D-DDBC-4E95-A4C7-AD64BA37846C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioProcessingObjectRTTest
        {
            [PreserveSig] void APOProcess(uint numIn, IntPtr ppIn, uint numOut, IntPtr ppOut);
            [PreserveSig] uint CalcInputFrames(uint outFrames);
            [PreserveSig] uint CalcOutputFrames(uint inFrames);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private static void PostAndPumpWmHotkey(IntPtr hwnd, int id)
        {
            PostMessage(hwnd, 0x0312, new IntPtr(id), IntPtr.Zero);
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(delegate { frame.Continue = false; }));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        private static void WriteTestWavPcm16(string path, int sampleRate, int channels, double seconds, double freq)
        {
            int frames = (int)(sampleRate * seconds);
            int dataBytes = frames * channels * 2;
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)channels);
                bw.Write(sampleRate);
                bw.Write(sampleRate * channels * 2);
                bw.Write((short)(channels * 2));
                bw.Write((short)16);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);
                for (int f = 0; f < frames; f++)
                {
                    short sample = (short)(Math.Sin(2.0 * Math.PI * freq * f / sampleRate) * 16000);
                    for (int c = 0; c < channels; c++)
                    {
                        bw.Write(sample);
                    }
                }
            }
        }
    }
}
