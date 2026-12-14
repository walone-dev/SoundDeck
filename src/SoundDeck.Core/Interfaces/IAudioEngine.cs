using System;
using System.Threading.Tasks;
using SoundDeck.Core.Models;

namespace SoundDeck.Core.Interfaces
{
    public interface IAudioEngine : IDisposable
    {
        event EventHandler<PlaybackStateSnapshot> StateChanged;
        event EventHandler<string> EngineError;

        void ApplyRoutingSettings(AudioRoutingSettings settings);
        void PlaySound(SoundEntry entry);
        Task PlaySoundAsync(SoundEntry entry);
        Task PlaySoundLocalPreviewAsync(SoundEntry entry);
        void StopSound(string soundId);
        void PauseOrResumeAll();
        void StopAll();
        void SeekPrimary(double positionSeconds);
        void RestartBusesForDeviceChange();
        void SuspendForApoMaintenance();
        void ResumeAfterApoMaintenance();
        void UpdateSoundVoiceParameters(string soundId, float volume, bool isLoopEnabled);
        double ProbeDurationSeconds(string filePath);
        float ComputeNormalizationGain(string filePath);
        void PlayTestTone(bool virtualBus, bool monitorBus);
        PlaybackStateSnapshot GetSnapshot();
    }
}
