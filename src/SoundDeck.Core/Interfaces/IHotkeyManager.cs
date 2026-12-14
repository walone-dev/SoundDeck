using System;
using System.Collections.Generic;
using SoundDeck.Core.Models;

namespace SoundDeck.Core.Interfaces
{
    public class HotkeyRegistrationResult
    {
        public bool Success { get; set; }
        public string ConflictDescription { get; set; }
        public bool IsOsConflict { get; set; }
    }

    public interface IHotkeyManager : IDisposable
    {
        event EventHandler<string> HotkeyTriggered;
        event EventHandler<string> HotkeyReleased;
        event EventHandler StopAllTriggered;
        event EventHandler MuteMicTriggered;
        event EventHandler ToggleMicOutputTriggered;

        bool UseLowLevelHooks { get; }
        void SetUseLowLevelHooks(bool enabled);
        void SetHoldToPlayTracking(bool enabled);

        void Initialize(IntPtr windowHandle);
        HotkeyRegistrationResult RegisterSoundHotkey(string soundId, HotkeyBinding binding);
        void UnregisterSoundHotkey(string soundId);
        HotkeyRegistrationResult RegisterStopAllHotkey(HotkeyBinding binding);
        HotkeyRegistrationResult RegisterMuteMicHotkey(HotkeyBinding binding);
        HotkeyRegistrationResult RegisterToggleMicOutputHotkey(HotkeyBinding binding);
        string FindConflictOwnerId(HotkeyBinding binding, string excludeSoundId);
        IDictionary<string, string> GetRegistrationErrors();
        void Suspend();
        void Resume();
        void ClearAll();
    }
}
