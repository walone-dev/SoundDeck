using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SoundDeck.Audio.Apo;
using SoundDeck.Audio.Decoders;
using SoundDeck.Audio.Wasapi;
using SoundDeck.Core.Interfaces;
using SoundDeck.Core.Models;

namespace SoundDeck.Audio.Engine
{
    public sealed class AudioEngine : IAudioEngine
    {
        private readonly AudioDeviceService _deviceService;
        private readonly AudioDecoderFactory _decoderFactory;
        private readonly WasapiRenderBus _virtualBus;
        private readonly ApoSharedMemoryBus _apoBus;
        private readonly WasapiRenderBus _monitorBus;
        private readonly AudioRingBuffer _virtualMicRing;
        private readonly AudioRingBuffer _monitorMicRing;
        private readonly WasapiCaptureBus _captureBus;
        private readonly object _lifecycleLock = new object();
        private readonly object _voicesLock = new object();
        private readonly List<SoundVoice> _voices = new List<SoundVoice>();
        private readonly Dictionary<string, long> _soundStopVersions = new Dictionary<string, long>(StringComparer.Ordinal);
        private long _stopAllVersion;
        private readonly SoundVoice[] _renderScratchVirtual = new SoundVoice[32];
        private readonly SoundVoice[] _renderScratchMonitor = new SoundVoice[32];

        private volatile AudioRoutingSettings _routing = new AudioRoutingSettings();
        private volatile bool _isPaused;
        private volatile bool _inApoMaintenance;
        private double _testTonePhaseVirtual;
        private double _testTonePhaseMonitor;
        private int _triggerTestToneVirtual;
        private int _triggerTestToneMonitor;
        private int _testToneFramesVirtual;
        private int _testToneFramesMonitor;
        private string _lastStatus = "Аудиодвижок готов.";
        private long _statusSequence = 1;
        private volatile bool _wasMicAutoDisabledByFeedback;
        private volatile bool _disposed;
        private float _micDuckEnvelope = 1.0f;
        private float _soundDuckVirtual = 1.0f;
        private float _soundDuckMonitor = 1.0f;
        private double _speechHoldVirtualSec;
        private double _speechHoldMonitorSec;

        public event EventHandler<PlaybackStateSnapshot> StateChanged;
        public event EventHandler<string> EngineError;

        public AudioEngine(AudioDeviceService deviceService)
        {
            _deviceService = deviceService;
            _decoderFactory = new AudioDecoderFactory();

            _virtualMicRing = new AudioRingBuffer(48000, 60);
            _monitorMicRing = new AudioRingBuffer(48000, 60);
            _captureBus = new WasapiCaptureBus(_deviceService, _virtualMicRing, _monitorMicRing);

            _virtualBus = new WasapiRenderBus("VirtualDiscord", _deviceService, RenderVirtualBus);
            _apoBus = new ApoSharedMemoryBus(RenderApoBus);
            _monitorBus = new WasapiRenderBus("LocalMonitor", _deviceService, RenderMonitorBus);

            _virtualBus.BusFailed += OnBusFailed;
            _monitorBus.BusFailed += OnBusFailed;
            _captureBus.CaptureFailed += OnBusFailed;
            _deviceService.DeviceDisconnected += OnDeviceDisconnected;

            _monitorBus.Start(_routing.MonitorOutputDeviceId, _routing.BufferLatencyMs);
        }

        private bool IsMicOutputBusRunning()
        {
            return _routing.OutputMode == AudioOutputMode.DirectMicrophoneApo
                ? (_routing.EnableVirtualOutput && _apoBus.IsRunning)
                : _virtualBus.IsRunning;
        }

        public void ApplyRoutingSettings(AudioRoutingSettings settings)
        {
            ApplyRoutingSettingsInternal(settings, false);
        }

        public void RestartBusesForDeviceChange()
        {
            if (_disposed || _inApoMaintenance)
            {
                return;
            }
            ApplyRoutingSettingsInternal(_routing, true);
        }

        public void SuspendForApoMaintenance()
        {
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }
                _inApoMaintenance = true;
                StopAll();
                _captureBus.Stop();
                _apoBus.Stop();
                _virtualBus.Stop();
                _monitorBus.Stop();
            }
        }

        public void ResumeAfterApoMaintenance()
        {
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }
                _inApoMaintenance = false;
                ApplyRoutingSettingsLocked(_routing, true);
            }
        }

        private void ApplyRoutingSettingsInternal(AudioRoutingSettings settings, bool forceRestartDefaultDevices)
        {
            if (settings == null || _disposed)
            {
                return;
            }
            lock (_lifecycleLock)
            {
                if (_disposed || _inApoMaintenance)
                {
                    return;
                }
                ApplyRoutingSettingsLocked(settings, forceRestartDefaultDevices);
            }
        }

        private void ApplyRoutingSettingsLocked(AudioRoutingSettings settings, bool forceRestartDefaultDevices)
        {

            AudioRoutingSettings next = settings.Clone();
            bool isApoMode = next.OutputMode == AudioOutputMode.DirectMicrophoneApo;
            bool feedbackRisk = false;

            if (!isApoMode)
            {
                // Auto-select VB-CABLE if virtual device is not yet assigned
                if (string.IsNullOrWhiteSpace(next.VirtualOutputDeviceId))
                {
                    AudioDeviceInfo vb = _deviceService.FindBestVirtualCableRenderDevice();
                    if (vb != null)
                    {
                        next.VirtualOutputDeviceId = vb.Id;
                    }
                }

                // Prevent feedback loop even when MicrophoneDeviceId is empty (system default mic!)
                if (next.EnableMicrophoneMix && next.EnableVirtualOutput)
                {
                    string resolvedMicId = string.IsNullOrWhiteSpace(next.MicrophoneDeviceId)
                        ? _deviceService.GetDefaultDeviceId(AudioFlowDirection.Capture)
                        : next.MicrophoneDeviceId;
                    AudioDeviceInfo micInfo = _deviceService.GetDeviceById(resolvedMicId);
                    if (micInfo != null && micInfo.IsVirtualCable)
                    {
                        feedbackRisk = true;
                        next.EnableMicrophoneMix = false;
                        SetStatus("Обнаружена петля обратной связи: физическим микрофоном выбрано виртуальное устройство.");
                        RaiseError(_lastStatus);
                    }
                }
            }

            _wasMicAutoDisabledByFeedback = feedbackRisk;

            bool modeChanged = _routing.OutputMode != next.OutputMode;

            bool virtualChanged =
                modeChanged ||
                !string.Equals(_routing.VirtualOutputDeviceId, next.VirtualOutputDeviceId, StringComparison.OrdinalIgnoreCase) ||
                _routing.EnableVirtualOutput != next.EnableVirtualOutput ||
                _routing.BufferLatencyMs != next.BufferLatencyMs ||
                (!isApoMode && next.EnableVirtualOutput && !string.IsNullOrWhiteSpace(next.VirtualOutputDeviceId) && !_virtualBus.IsRunning) ||
                (isApoMode && !_apoBus.IsRunning);

            bool monitorChanged =
                !string.Equals(_routing.MonitorOutputDeviceId, next.MonitorOutputDeviceId, StringComparison.OrdinalIgnoreCase) ||
                _routing.EnableLocalMonitor != next.EnableLocalMonitor ||
                _routing.BufferLatencyMs != next.BufferLatencyMs ||
                (next.EnableLocalMonitor && !_monitorBus.IsRunning) ||
                (!next.EnableLocalMonitor && _monitorBus.IsRunning) ||
                (forceRestartDefaultDevices && next.EnableLocalMonitor && string.IsNullOrWhiteSpace(next.MonitorOutputDeviceId));

            bool shouldRunMic = ShouldRunMicrophoneCapture(next);
            bool micChanged =
                modeChanged ||
                !string.Equals(_routing.MicrophoneDeviceId, next.MicrophoneDeviceId, StringComparison.OrdinalIgnoreCase) ||
                ShouldRunMicrophoneCapture(_routing) != shouldRunMic ||
                _routing.BufferLatencyMs != next.BufferLatencyMs ||
                (shouldRunMic && !_captureBus.IsRunning) ||
                (forceRestartDefaultDevices && shouldRunMic && string.IsNullOrWhiteSpace(next.MicrophoneDeviceId));

            bool loudnessChanged =
                _routing.EnableAutoLoudnessMatch != next.EnableAutoLoudnessMatch ||
                Math.Abs(_routing.TargetLoudnessDb - next.TargetLoudnessDb) > 0.05f;

            _routing = next;

            if (loudnessChanged)
            {
                lock (_voicesLock)
                {
                    for (int i = 0; i < _voices.Count; i++)
                    {
                        _voices[i].UpdateLoudnessMatch(_routing.EnableAutoLoudnessMatch, _routing.TargetLoudnessDb);
                    }
                }
            }

            _apoBus.UpdateControls(
                _routing.EnableVirtualOutput,
                _routing.IsMicrophoneMuted,
                1.0f, // MasterVolume * VirtualOutputVolume already applied in RenderApoBus
                _routing.MicrophoneVolume * _micDuckEnvelope,
                (int)_routing.MicChannelMode);

            bool feedVirtualMic = !isApoMode && _routing.EnableMicrophoneMix && _routing.EnableVirtualOutput;
            _captureBus.UpdateProcessingOptions(
                _routing.IsMicrophoneMuted,
                feedVirtualMic,
                _routing.MonitorOwnMicrophone && _routing.EnableLocalMonitor,
                _routing.MicrophoneNoiseGateDb,
                _routing.MicChannelMode);

            if (virtualChanged)
            {
                if (isApoMode)
                {
                    _virtualBus.Stop();
                    // Keep _apoBus alive in DirectMicrophoneApo mode even when EnableVirtualOutput == false,
                    // so mic mute, mic gain, channel mode, mic peak and auto-ducking keep working!
                    bool apoRunning = _apoBus.IsRunning || _apoBus.Start();
                    if (_routing.EnableVirtualOutput && apoRunning)
                    {
                        EnableActiveVoicesBus(RenderBusSlot.VirtualDiscord);
                    }
                    else
                    {
                        MarkActiveVoicesBusDisabled(RenderBusSlot.VirtualDiscord);
                    }
                }
                else
                {
                    _apoBus.Stop();
                    if (_routing.EnableVirtualOutput && !string.IsNullOrWhiteSpace(_routing.VirtualOutputDeviceId))
                    {
                        if (_virtualBus.Start(_routing.VirtualOutputDeviceId, _routing.BufferLatencyMs))
                        {
                            EnableActiveVoicesBus(RenderBusSlot.VirtualDiscord);
                        }
                        else
                        {
                            MarkActiveVoicesBusDisabled(RenderBusSlot.VirtualDiscord);
                        }
                    }
                    else
                    {
                        _virtualBus.Stop();
                        MarkActiveVoicesBusDisabled(RenderBusSlot.VirtualDiscord);
                    }
                }
            }

            if (monitorChanged)
            {
                if (_routing.EnableLocalMonitor)
                {
                    if (_monitorBus.Start(_routing.MonitorOutputDeviceId, _routing.BufferLatencyMs))
                    {
                        EnableActiveVoicesBus(RenderBusSlot.LocalMonitor);
                    }
                    else
                    {
                        MarkActiveVoicesBusDisabled(RenderBusSlot.LocalMonitor);
                    }
                }
                else
                {
                    _monitorBus.Stop();
                    MarkActiveVoicesBusDisabled(RenderBusSlot.LocalMonitor);
                }
            }

            if (micChanged || feedbackRisk)
            {
                if (shouldRunMic)
                {
                    _captureBus.Start(_routing.MicrophoneDeviceId, _routing.BufferLatencyMs);
                }
                else
                {
                    _captureBus.Stop();
                }
            }

            PublishSnapshot();
        }

        public void PlaySound(SoundEntry entry)
        {
            if (entry == null || _disposed)
            {
                return;
            }
            try
            {
                if (TryHandleToggleStopBeforeDecode(entry))
                {
                    return;
                }

                DecodedAudioBuffer buffer = _decoderFactory.DecodeCached(entry.FilePath);
                StartDecodedVoice(entry, buffer);
            }
            catch (Exception ex)
            {
                SetStatus(string.Format("Ошибка воспроизведения '{0}': {1}", entry.Title, ex.Message));
                RaiseError(_lastStatus);
                PublishSnapshot();
            }
        }

        public Task PlaySoundAsync(SoundEntry entry)
        {
            return PlaySoundInternalAsync(entry, false);
        }

        public Task PlaySoundLocalPreviewAsync(SoundEntry entry)
        {
            return PlaySoundInternalAsync(entry, true);
        }

        private Task PlaySoundInternalAsync(SoundEntry entry, bool localMonitorOnly)
        {
            if (entry == null || _disposed)
            {
                return Task.FromResult(0);
            }

            if (!localMonitorOnly && TryHandleToggleStopBeforeDecode(entry))
            {
                return Task.FromResult(0);
            }

            string filePath = entry.FilePath;
            string soundId = entry.Id;
            long capturedStopAllVer;
            long capturedSoundStopVer;
            lock (_voicesLock)
            {
                capturedStopAllVer = _stopAllVersion;
                _soundStopVersions.TryGetValue(soundId ?? string.Empty, out capturedSoundStopVer);
            }
            return Task.Run(delegate
            {
                if (_disposed)
                {
                    return;
                }
                try
                {
                    DecodedAudioBuffer buffer = _decoderFactory.DecodeCached(filePath);
                    StartDecodedVoice(entry, buffer, localMonitorOnly, capturedStopAllVer, capturedSoundStopVer);
                }
                catch (Exception ex)
                {
                    SetStatus(string.Format("Ошибка воспроизведения '{0}': {1}", entry.Title, ex.Message));
                    RaiseError(_lastStatus);
                    PublishSnapshot();
                }
            });
        }

        /// <summary>
        /// Measures EBU-style relative-gated integrated loudness on the ReplayGain/Soundpad dB scale
        /// (87 dB = -16 dBFS, 89 dB = -14 dBFS, 110 dB = max) while ignoring silence so track dynamics are preserved.
        /// </summary>
        public static void MeasureBufferLoudness(DecodedAudioBuffer buf, out float loudnessDb, out float peak)
        {
            loudnessDb = 87.0f;
            peak = 0f;
            if (buf == null || buf.Samples == null || buf.Samples.Length == 0)
            {
                return;
            }

            float[] samples = buf.Samples;
            int ch = Math.Max(1, buf.Channels);
            int sr = buf.SampleRate > 0 ? buf.SampleRate : 48000;
            int blockSamples = Math.Max(ch * 64, (sr / 10) * ch); // ~100 ms blocks
            int numBlocks = (samples.Length + blockSamples - 1) / blockSamples;

            var blockRms = new float[numBlocks];
            float maxBlockRms = 0f;
            float maxPeak = 0f;

            for (int b = 0; b < numBlocks; b++)
            {
                int start = b * blockSamples;
                int end = Math.Min(samples.Length, start + blockSamples);
                double sumSq = 0.0;
                int cnt = 0;
                for (int i = start; i < end; i++)
                {
                    float s = samples[i];
                    if (float.IsNaN(s) || float.IsInfinity(s)) continue;
                    float a = s < 0f ? -s : s;
                    if (a > maxPeak) maxPeak = a;
                    sumSq += s * s;
                    cnt++;
                }
                float rms = cnt > 0 ? (float)Math.Sqrt(sumSq / cnt) : 0f;
                blockRms[b] = rms;
                if (rms > maxBlockRms) maxBlockRms = rms;
            }

            peak = maxPeak;
            if (maxPeak < 0.0005f || maxBlockRms < 0.0005f)
            {
                loudnessDb = 87.0f;
                return;
            }

            // Relative gate: keep active blocks within ~16 dB of the main energy so silent intro/outro never skews loudness
            float gateThreshold = Math.Max(0.003f, maxBlockRms * 0.15f);
            double gatedEnergySum = 0.0;
            int gatedCount = 0;
            for (int b = 0; b < numBlocks; b++)
            {
                if (blockRms[b] >= gateThreshold)
                {
                    gatedEnergySum += (double)blockRms[b] * blockRms[b];
                    gatedCount++;
                }
            }

            float activeRms = gatedCount > 0 ? (float)Math.Sqrt(gatedEnergySum / gatedCount) : maxBlockRms;
            if (activeRms < 0.0001f) activeRms = 0.0001f;

            // Calibration: -16 dBFS active RMS => 87 dB, -14 dBFS => 89 dB
            float db = 103.0f + 20.0f * (float)Math.Log10(activeRms);
            if (db < 30.0f) db = 30.0f;
            if (db > 115.0f) db = 115.0f;
            loudnessDb = db;
        }

        public static float ComputeGainForTargetDb(float measuredLoudnessDb, float measuredPeak, float targetLoudnessDb)
        {
            if (float.IsNaN(measuredLoudnessDb) || float.IsInfinity(measuredLoudnessDb) || measuredLoudnessDb <= 1.0f)
            {
                return 1.0f;
            }
            float target = Math.Max(40.0f, Math.Min(110.0f, targetLoudnessDb));
            float gain = (float)Math.Pow(10.0, (target - measuredLoudnessDb) / 20.0);

            // Preserve full dynamics at normal levels (<=92 dB) with 0.95 peak ceiling;
            // allow progressively higher drive toward 110 dB (handled smoothly by SoftLimit).
            if (measuredPeak > 0.0005f)
            {
                float peakCeiling = target <= 92.0f ? 0.95f : (0.95f + (target - 92.0f) * 0.05f);
                float maxGainByPeak = peakCeiling / measuredPeak;
                if (gain > maxGainByPeak)
                {
                    gain = maxGainByPeak;
                }
            }

            if (gain < 0.05f) gain = 0.05f;
            if (gain > 10.0f) gain = 10.0f;
            return gain;
        }

        public float ComputeNormalizationGain(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
            {
                return 1.0f;
            }
            try
            {
                DecodedAudioBuffer buf = _decoderFactory.DecodeCached(filePath);
                float loudnessDb, peak;
                MeasureBufferLoudness(buf, out loudnessDb, out peak);
                return ComputeGainForTargetDb(loudnessDb, peak, _routing.TargetLoudnessDb);
            }
            catch
            {
                return 1.0f;
            }
        }

        private bool TryHandleToggleStopBeforeDecode(SoundEntry entry)
        {
            if (_routing.PlaybackMode != SoundPlaybackMode.ToggleStop)
            {
                return false;
            }
            bool stoppedAny = false;
            lock (_voicesLock)
            {
                for (int i = 0; i < _voices.Count; i++)
                {
                    if (_voices[i].SoundId == entry.Id && !_voices[i].IsStopping)
                    {
                        _voices[i].RequestStop();
                        stoppedAny = true;
                    }
                }
            }
            if (stoppedAny)
            {
                SetStatus(string.Format("Остановлено: {0}", entry.Title));
                PublishSnapshot();
            }
            return stoppedAny;
        }

        private void StartDecodedVoice(
            SoundEntry entry,
            DecodedAudioBuffer buffer,
            bool localMonitorOnly = false,
            long expectedStopAllVer = -1,
            long expectedSoundStopVer = -1)
        {
            if (expectedStopAllVer >= 0)
            {
                lock (_voicesLock)
                {
                    long curSoundStopVer;
                    _soundStopVersions.TryGetValue(entry.Id ?? string.Empty, out curSoundStopVer);
                    if (_stopAllVersion != expectedStopAllVer || curSoundStopVer != expectedSoundStopVer)
                    {
                        return;
                    }
                }
            }

            bool virtualActive;
            bool monitorActive;
            lock (_lifecycleLock)
            {
                if (_disposed || _inApoMaintenance)
                {
                    return;
                }
                virtualActive = !localMonitorOnly && EnsureMicOutputBusStartedIfEnabled();
                if (localMonitorOnly)
                {
                    monitorActive = _monitorBus.IsRunning || _monitorBus.Start(_routing.MonitorOutputDeviceId, _routing.BufferLatencyMs);
                }
                else
                {
                    monitorActive = EnsureMonitorBusStartedIfEnabled();
                }
            }

            if (!virtualActive && !monitorActive)
            {
                SetStatus(localMonitorOnly
                    ? "Нет доступного устройства для прослушивания в наушниках."
                    : "Нет активных устройств вывода звука (проверьте настройки аудио).");
                RaiseError(_lastStatus);
                PublishSnapshot();
                return;
            }

            AudioRoutingSettings routing = _routing;
            float measuredDb = entry.MeasuredLoudnessDb;
            float measuredPeak = entry.MeasuredPeak;
            if (measuredDb <= 1.0f || measuredPeak <= 0.0001f)
            {
                MeasureBufferLoudness(buffer, out measuredDb, out measuredPeak);
                entry.MeasuredLoudnessDb = measuredDb;
                entry.MeasuredPeak = measuredPeak;
            }

            float manualNorm = entry.NormalizationGain >= 0.049f ? entry.NormalizationGain : 1.0f;
            float loudnessGain = routing.EnableAutoLoudnessMatch
                ? ComputeGainForTargetDb(measuredDb, measuredPeak, routing.TargetLoudnessDb)
                : manualNorm;

            var voice = new SoundVoice(
                entry.Id,
                entry.Title,
                buffer,
                1.0f,
                entry.IsLoopEnabled,
                virtualActive,
                monitorActive,
                entry.TrimStartSeconds,
                entry.TrimEndSeconds,
                entry.FadeInMs,
                entry.FadeOutMs,
                entry.PlaybackRate,
                !localMonitorOnly,
                loudnessGain,
                measuredDb,
                measuredPeak,
                manualNorm);

            bool stoppedByToggle = false;
            bool abortedByStop = false;
            lock (_voicesLock)
            {
                if (expectedStopAllVer >= 0)
                {
                    long curSoundStopVer;
                    _soundStopVersions.TryGetValue(entry.Id ?? string.Empty, out curSoundStopVer);
                    if (_stopAllVersion != expectedStopAllVer || curSoundStopVer != expectedSoundStopVer)
                    {
                        abortedByStop = true;
                    }
                }

                if (!abortedByStop)
                {
                    // Guard against double-tap race during async decode in ToggleStop mode
                    if (!localMonitorOnly && routing.PlaybackMode == SoundPlaybackMode.ToggleStop)
                    {
                        for (int i = 0; i < _voices.Count; i++)
                        {
                            if (_voices[i].SoundId == entry.Id && !_voices[i].IsStopping)
                            {
                                _voices[i].RequestStop();
                                stoppedByToggle = true;
                            }
                        }
                    }

                    if (!stoppedByToggle)
                    {
                        _isPaused = false;
                        if (routing.SingleSoundOnly)
                        {
                            for (int i = 0; i < _voices.Count; i++)
                            {
                                _voices[i].RequestStop();
                            }
                        }
                        else if (routing.PlaybackMode == SoundPlaybackMode.Restart)
                        {
                            for (int i = 0; i < _voices.Count; i++)
                            {
                                if (_voices[i].SoundId == entry.Id)
                                {
                                    _voices[i].RequestStop();
                                }
                            }
                        }

                        if (_voices.Count >= 16)
                        {
                            // Fade out oldest voice cleanly instead of hard-evicting with a click
                            _voices[0].RequestStop();
                            if (_voices.Count >= 24)
                            {
                                _voices.RemoveAt(0);
                            }
                        }
                        _voices.Add(voice);
                    }
                }
            }
            if (abortedByStop)
            {
                return;
            }
            if (stoppedByToggle)
            {
                SetStatus(string.Format("Остановлено: {0}", entry.Title));
                PublishSnapshot();
                return;
            }
            SetStatus(localMonitorOnly
                ? string.Format("Предпрослушка (только себе): {0}", entry.Title)
                : string.Format("Воспроизведение: {0}", entry.Title));
            PublishSnapshot();
        }

        public void StopSound(string soundId)
        {
            if (string.IsNullOrEmpty(soundId))
            {
                return;
            }
            lock (_voicesLock)
            {
                long prev;
                _soundStopVersions.TryGetValue(soundId, out prev);
                _soundStopVersions[soundId] = prev + 1;
                for (int i = 0; i < _voices.Count; i++)
                {
                    if (_voices[i].SoundId == soundId)
                    {
                        _voices[i].RequestStop();
                    }
                }
            }
            PublishSnapshot();
        }

        public void PauseOrResumeAll()
        {
            lock (_voicesLock)
            {
                if (_voices.Count == 0)
                {
                    _isPaused = false;
                }
                else
                {
                    _isPaused = !_isPaused;
                    SetStatus(_isPaused ? "Воспроизведение на паузе." : "Воспроизведение возобновлено.");
                }
            }
            PublishSnapshot();
        }

        public void StopAll()
        {
            lock (_voicesLock)
            {
                _stopAllVersion++;
                for (int i = 0; i < _voices.Count; i++)
                {
                    _voices[i].RequestStop();
                }
                _isPaused = false;
            }
            SetStatus("Все звуки остановлены.");
            PublishSnapshot();
        }

        public void SeekPrimary(double positionSeconds)
        {
            lock (_voicesLock)
            {
                if (_voices.Count > 0)
                {
                    SoundVoice primary = _voices[_voices.Count - 1];
                    primary.SeekSeconds(positionSeconds);
                }
            }
            PublishSnapshot();
        }

        public void UpdateSoundVoiceParameters(string soundId, float volume, bool isLoopEnabled)
        {
            lock (_voicesLock)
            {
                for (int i = 0; i < _voices.Count; i++)
                {
                    if (_voices[i].SoundId == soundId)
                    {
                        _voices[i].UpdateParameters(volume, isLoopEnabled);
                    }
                }
            }
        }

        public double ProbeDurationSeconds(string filePath)
        {
            return _decoderFactory.ProbeDurationSeconds(filePath);
        }

        public void PlayTestTone(bool virtualBus, bool monitorBus)
        {
            bool virtualStarted = false;
            bool monitorStarted = false;
            bool virtualRequestedFailed = false;
            lock (_lifecycleLock)
            {
                if (_disposed || _inApoMaintenance)
                {
                    return;
                }
                if (virtualBus)
                {
                    virtualStarted = EnsureMicOutputBusStartedIfEnabled();
                    if (!virtualStarted)
                    {
                        virtualRequestedFailed = true;
                    }
                }
                if (monitorBus)
                {
                    if (!_monitorBus.IsRunning)
                    {
                        _monitorBus.Start(_routing.MonitorOutputDeviceId, _routing.BufferLatencyMs);
                    }
                    monitorStarted = _monitorBus.IsRunning;
                }
            }
            if (virtualRequestedFailed)
            {
                SetStatus(_routing.OutputMode == AudioOutputMode.DirectMicrophoneApo
                    ? "Передача в микрофон (APO) отключена."
                    : "Виртуальное устройство вывода (VB-CABLE) не выбрано или недоступно.");
                RaiseError(_lastStatus);
                PublishSnapshot();
                return;
            }
            if (virtualStarted)
            {
                Interlocked.Exchange(ref _triggerTestToneVirtual, 1);
            }
            if (monitorStarted)
            {
                Interlocked.Exchange(ref _triggerTestToneMonitor, 1);
            }
            SetStatus("Запущен тестовый сигнал (440 Гц, 1 сек).");
            PublishSnapshot();
        }

        public PlaybackStateSnapshot GetSnapshot()
        {
            var snap = new PlaybackStateSnapshot();
            AudioRoutingSettings r = _routing;
            bool isApoMode = r.OutputMode == AudioOutputMode.DirectMicrophoneApo;
            bool vActive = isApoMode ? (r.EnableVirtualOutput && _apoBus.IsRunning) : _virtualBus.IsRunning;
            bool mActive = _monitorBus.IsRunning;
            bool micActive = isApoMode ? (_apoBus.IsApoConnected || _captureBus.IsRunning) : _captureBus.IsRunning;

            lock (_voicesLock)
            {
                CleanupCompletedVoicesLocked(vActive, mActive);
                snap.ActiveVoicesCount = _voices.Count;
                snap.IsPaused = _isPaused;
                for (int i = 0; i < _voices.Count; i++)
                {
                    snap.ActiveSoundIds.Add(_voices[i].SoundId);
                }
                if (_voices.Count > 0)
                {
                    SoundVoice primary = _voices[_voices.Count - 1];
                    snap.PrimarySoundTitle = primary.Title;
                    snap.PrimarySoundProgress = primary.GetPrimaryPositionSeconds(mActive);
                    snap.PrimarySoundDuration = primary.DurationSeconds;
                }
            }

            snap.VirtualBusPeak = isApoMode ? _apoBus.PeakLevel : _virtualBus.PeakLevel;
            snap.MonitorBusPeak = _monitorBus.PeakLevel;
            snap.MicrophonePeak = isApoMode
                ? (_apoBus.IsApoConnected ? _apoBus.ApoMicPeak : _captureBus.PeakLevel)
                : _captureBus.PeakLevel;
            snap.IsVirtualBusActive = vActive;
            snap.IsMonitorBusActive = mActive;
            snap.IsMicrophoneActive = micActive;
            snap.IsApoConnected = _apoBus.IsApoConnected;
            snap.ApoSampleRate = _apoBus.ApoSampleRate;
            snap.ApoChannels = _apoBus.ApoChannels;
            snap.ApoActiveInstances = _apoBus.ApoActiveInstances;
            snap.ApoChildStatus = _apoBus.ApoChildStatus;
            snap.ApoChildLastHr = _apoBus.ApoChildLastHr;
            snap.WasMicAutoDisabledByFeedback = _wasMicAutoDisabledByFeedback;
            snap.StatusSequence = Interlocked.Read(ref _statusSequence);
            snap.StatusMessage = _lastStatus;
            return snap;
        }

        private static bool ShouldRunMicrophoneCapture(AudioRoutingSettings s)
        {
            if (s.OutputMode == AudioOutputMode.DirectMicrophoneApo)
            {
                // In APO mode audiodg.exe mixes the real microphone natively; we only capture locally for sidetone
                return s.MonitorOwnMicrophone && s.EnableLocalMonitor;
            }
            bool neededByVirtual = s.EnableMicrophoneMix && s.EnableVirtualOutput && !string.IsNullOrWhiteSpace(s.VirtualOutputDeviceId);
            bool neededByMonitor = s.MonitorOwnMicrophone && s.EnableLocalMonitor;
            bool neededByDucking = s.AutoDuckSoundsWhenSpeaking && !s.IsMicrophoneMuted;
            return neededByVirtual || neededByMonitor || neededByDucking;
        }

        private bool EnsureMicOutputBusStartedIfEnabled()
        {
            if (!_routing.EnableVirtualOutput)
            {
                return false;
            }
            if (_routing.OutputMode == AudioOutputMode.DirectMicrophoneApo)
            {
                return _apoBus.IsRunning || _apoBus.Start();
            }
            if (string.IsNullOrWhiteSpace(_routing.VirtualOutputDeviceId))
            {
                return false;
            }
            if (!_virtualBus.IsRunning)
            {
                return _virtualBus.Start(_routing.VirtualOutputDeviceId, _routing.BufferLatencyMs);
            }
            return true;
        }

        private bool EnsureMonitorBusStartedIfEnabled()
        {
            if (!_routing.EnableLocalMonitor)
            {
                return false;
            }
            if (!_monitorBus.IsRunning)
            {
                return _monitorBus.Start(_routing.MonitorOutputDeviceId, _routing.BufferLatencyMs);
            }
            return true;
        }

        private void RenderApoBus(float[] outputBuffer, int frameCount, int sampleRate, int channels)
        {
            AudioRoutingSettings routing = _routing;
            float duckSound = ComputeSoundDuckMultiplier(routing, frameCount, sampleRate, ref _soundDuckVirtual, ref _speechHoldVirtualSec);
            bool hasActiveSound = false;
            if (routing.EnableVirtualOutput)
            {
                float busGain = routing.MasterVolume * routing.VirtualOutputVolume * duckSound;
                RenderTestTone(ref _triggerTestToneVirtual, ref _testToneFramesVirtual, ref _testTonePhaseVirtual, outputBuffer, frameCount, sampleRate, channels, routing.MasterVolume * routing.VirtualOutputVolume);

                if (!_isPaused)
                {
                    hasActiveSound = RenderActiveVoices(RenderBusSlot.VirtualDiscord, outputBuffer, frameCount, sampleRate, channels, busGain, false) > 0;
                }
            }

            float micDuck = UpdateMicDuckEnvelope(routing, hasActiveSound, frameCount, sampleRate);
            _apoBus.SetDynamicMicGain(routing.MicrophoneVolume * micDuck);
        }

        private void RenderVirtualBus(float[] outputBuffer, int frameCount, int sampleRate, int channels)
        {
            AudioRoutingSettings routing = _routing;
            float duckSound = ComputeSoundDuckMultiplier(routing, frameCount, sampleRate, ref _soundDuckVirtual, ref _speechHoldVirtualSec);
            float busGain = routing.MasterVolume * routing.VirtualOutputVolume * duckSound;
            RenderTestTone(ref _triggerTestToneVirtual, ref _testToneFramesVirtual, ref _testTonePhaseVirtual, outputBuffer, frameCount, sampleRate, channels, routing.MasterVolume * routing.VirtualOutputVolume);

            if (routing.EnableMicrophoneMix && _captureBus.IsRunning)
            {
                if (routing.IsMicrophoneMuted)
                {
                    _virtualMicRing.Clear();
                }
                else
                {
                    _virtualMicRing.ReadResampledAdd(
                        outputBuffer,
                        frameCount,
                        sampleRate,
                        channels,
                        routing.MicrophoneVolume * _micDuckEnvelope);
                }
            }

            bool hasActiveSound = false;
            if (!_isPaused)
            {
                hasActiveSound = RenderActiveVoices(RenderBusSlot.VirtualDiscord, outputBuffer, frameCount, sampleRate, channels, busGain, false) > 0;
            }
            UpdateMicDuckEnvelope(routing, hasActiveSound, frameCount, sampleRate);
        }

        private void RenderMonitorBus(float[] outputBuffer, int frameCount, int sampleRate, int channels)
        {
            AudioRoutingSettings routing = _routing;
            float duckSound = ComputeSoundDuckMultiplier(routing, frameCount, sampleRate, ref _soundDuckMonitor, ref _speechHoldMonitorSec);
            float busGain = routing.MasterVolume * routing.LocalMonitorVolume * duckSound;
            RenderTestTone(ref _triggerTestToneMonitor, ref _testToneFramesMonitor, ref _testTonePhaseMonitor, outputBuffer, frameCount, sampleRate, channels, routing.MasterVolume * routing.LocalMonitorVolume);

            bool capturingPostApo = routing.OutputMode == AudioOutputMode.DirectMicrophoneApo
                && routing.MonitorOwnMicrophone
                && !routing.IsMicrophoneMuted
                && _captureBus.IsRunning
                && _apoBus.IsApoConnected;

            if (routing.MonitorOwnMicrophone && _captureBus.IsRunning)
            {
                if (routing.IsMicrophoneMuted)
                {
                    _monitorMicRing.Clear();
                }
                else
                {
                    _monitorMicRing.ReadResampledAdd(
                        outputBuffer,
                        frameCount,
                        sampleRate,
                        channels,
                        routing.MicrophoneMonitorVolume);
                }
            }

            if (_isPaused)
            {
                return;
            }

            // Prevent double-sound echo in APO mode when MonitorOwnMicrophone captures the post-APO stream
            // (which already contains mixed soundboard audio from audiodg.exe): suppress ONLY voices that are
            // actually active on VirtualDiscord, so local-only preview voices remain audible!
            RenderActiveVoices(RenderBusSlot.LocalMonitor, outputBuffer, frameCount, sampleRate, channels, busGain, capturingPostApo);
        }

        private float ComputeSoundDuckMultiplier(AudioRoutingSettings routing, int frameCount, int sampleRate, ref float env, ref double holdSec)
        {
            double dt = sampleRate > 0 ? ((double)frameCount / sampleRate) : 0.01;
            if (!routing.AutoDuckSoundsWhenSpeaking || routing.IsMicrophoneMuted)
            {
                holdSec = 0.0;
                float rel = (float)(1.0 - Math.Exp(-dt / 0.12));
                env += (1.0f - env) * rel;
                return env;
            }

            float micPeak = routing.OutputMode == AudioOutputMode.DirectMicrophoneApo
                ? (_apoBus.IsApoConnected ? _apoBus.ApoMicPeak : _captureBus.PeakLevel)
                : _captureBus.PeakLevel;

            if (micPeak > 0.045f)
            {
                holdSec = 0.30;
            }
            else if (holdSec > 0.0)
            {
                holdSec = Math.Max(0.0, holdSec - dt);
            }

            float target = holdSec > 0.0 ? 0.30f : 1.0f;
            double tau = target < env ? 0.025 : 0.25;
            float coeff = (float)(1.0 - Math.Exp(-dt / tau));
            env += (target - env) * coeff;
            return env;
        }

        private float UpdateMicDuckEnvelope(AudioRoutingSettings routing, bool soundPlaying, int frameCount, int sampleRate)
        {
            double dt = sampleRate > 0 ? ((double)frameCount / sampleRate) : 0.01;
            float target = (routing.AutoDuckMicWhilePlaying && soundPlaying)
                ? routing.AutoDuckMicLevel
                : 1.0f;
            double tau = target < _micDuckEnvelope ? 0.025 : 0.25;
            float coeff = (float)(1.0 - Math.Exp(-dt / tau));
            _micDuckEnvelope += (target - _micDuckEnvelope) * coeff;
            return _micDuckEnvelope;
        }

        private static void RenderTestTone(
            ref int triggerFlag,
            ref int remainingFrames,
            ref double phase,
            float[] outputBuffer,
            int frameCount,
            int sampleRate,
            int channels,
            float busGain)
        {
            if (Interlocked.Exchange(ref triggerFlag, 0) != 0 && sampleRate > 0)
            {
                remainingFrames = sampleRate; // exact 1.0 second at bus sample rate
                phase = 0.0;
            }
            if (remainingFrames <= 0 || sampleRate <= 0)
            {
                return;
            }
            int frames = Math.Min(frameCount, remainingFrames);
            double phaseStep = 2.0 * Math.PI * 440.0 / sampleRate;
            for (int f = 0; f < frames; f++)
            {
                float s = (float)(Math.Sin(phase) * 0.20 * busGain);
                phase += phaseStep;
                for (int c = 0; c < channels; c++)
                {
                    outputBuffer[f * channels + c] += s;
                }
            }
            remainingFrames -= frames;
            if (remainingFrames < 0)
            {
                remainingFrames = 0;
            }
        }

        private int RenderActiveVoices(
            RenderBusSlot slot,
            float[] outputBuffer,
            int frameCount,
            int sampleRate,
            int channels,
            float busGain,
            bool suppressVirtualVoices)
        {
            SoundVoice[] scratch = slot == RenderBusSlot.VirtualDiscord ? _renderScratchVirtual : _renderScratchMonitor;
            int count = 0;
            lock (_voicesLock)
            {
                int n = _voices.Count;
                if (n == 0)
                {
                    return 0;
                }
                count = Math.Min(n, scratch.Length);
                for (int i = 0; i < count; i++)
                {
                    scratch[i] = _voices[i];
                }
            }

            int activeOnSlot = 0;
            for (int i = 0; i < count; i++)
            {
                SoundVoice v = scratch[i];
                if (v.IsActiveOnBus(slot))
                {
                    activeOnSlot++;
                }
                float effectiveGain = (suppressVirtualVoices && slot == RenderBusSlot.LocalMonitor && v.IsActiveOnBus(RenderBusSlot.VirtualDiscord))
                    ? 0f
                    : busGain;
                v.RenderBlock(slot, outputBuffer, frameCount, sampleRate, channels, effectiveGain);
                scratch[i] = null;
            }

            lock (_voicesLock)
            {
                CleanupCompletedVoicesLocked(IsMicOutputBusRunning(), _monitorBus.IsRunning);
            }
            return activeOnSlot;
        }

        private void CleanupCompletedVoicesLocked(bool virtualActive, bool monitorActive)
        {
            for (int i = _voices.Count - 1; i >= 0; i--)
            {
                if (_voices[i].IsCompletedOnAllBuses(virtualActive, monitorActive))
                {
                    _voices.RemoveAt(i);
                }
            }
        }

        private void MarkActiveVoicesBusDisabled(RenderBusSlot slot)
        {
            lock (_voicesLock)
            {
                for (int i = 0; i < _voices.Count; i++)
                {
                    _voices[i].MarkBusDisabled(slot);
                }
                CleanupCompletedVoicesLocked(IsMicOutputBusRunning(), _monitorBus.IsRunning);
            }
        }

        private void EnableActiveVoicesBus(RenderBusSlot slot)
        {
            lock (_voicesLock)
            {
                for (int i = 0; i < _voices.Count; i++)
                {
                    _voices[i].EnableBusSynced(slot);
                }
            }
        }

        private void OnDeviceDisconnected(object sender, string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId) || _disposed || _inApoMaintenance)
            {
                return;
            }
            lock (_lifecycleLock)
            {
                if (_disposed || _inApoMaintenance)
                {
                    return;
                }
                if (_virtualBus.IsRunning && string.Equals(_virtualBus.ActiveDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _virtualBus.Stop();
                    MarkActiveVoicesBusDisabled(RenderBusSlot.VirtualDiscord);
                    SetStatus("Виртуальное аудиоустройство (VB-CABLE) было отключено.");
                    RaiseError(_lastStatus);
                    PublishSnapshot();
                }
                if (_monitorBus.IsRunning && string.Equals(_monitorBus.ActiveDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _monitorBus.Stop();
                    MarkActiveVoicesBusDisabled(RenderBusSlot.LocalMonitor);
                    SetStatus("Устройство локального прослушивания было отключено.");
                    RaiseError(_lastStatus);
                    PublishSnapshot();
                }
                if (_captureBus.IsRunning && string.Equals(_captureBus.ActiveDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _captureBus.Stop();
                    SetStatus("Физический микрофон был отключён.");
                    RaiseError(_lastStatus);
                    PublishSnapshot();
                }
            }
        }

        private void OnBusFailed(object sender, string error)
        {
            if (_disposed || _inApoMaintenance)
            {
                return;
            }
            if (ReferenceEquals(sender, _virtualBus))
            {
                MarkActiveVoicesBusDisabled(RenderBusSlot.VirtualDiscord);
            }
            else if (ReferenceEquals(sender, _monitorBus))
            {
                MarkActiveVoicesBusDisabled(RenderBusSlot.LocalMonitor);
            }
            SetStatus(error);
            RaiseError(error);
            PublishSnapshot();
        }

        private void SetStatus(string status)
        {
            _lastStatus = status ?? string.Empty;
            Interlocked.Increment(ref _statusSequence);
        }

        private void PublishSnapshot()
        {
            var handler = StateChanged;
            if (handler != null)
            {
                handler(this, GetSnapshot());
            }
        }

        private void RaiseError(string message)
        {
            var handler = EngineError;
            if (handler != null)
            {
                handler(this, message);
            }
        }

        public void Dispose()
        {
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                _deviceService.DeviceDisconnected -= OnDeviceDisconnected;
                _virtualBus.BusFailed -= OnBusFailed;
                _monitorBus.BusFailed -= OnBusFailed;
                _captureBus.CaptureFailed -= OnBusFailed;
                _captureBus.Dispose();
                _apoBus.Dispose();
                _virtualBus.Dispose();
                _monitorBus.Dispose();
                _decoderFactory.ClearCache();
            }
        }
    }
}
