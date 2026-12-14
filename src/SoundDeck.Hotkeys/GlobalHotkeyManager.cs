using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using SoundDeck.Core.Interfaces;
using SoundDeck.Core.Models;

namespace SoundDeck.Hotkeys
{
    public sealed class GlobalHotkeyManager : IHotkeyManager
    {
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_NOREPEAT = 0x4000;
        private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;
        private const int WM_MBUTTONDOWN = 0x0207;
        private const int WM_MBUTTONUP = 0x0208;
        private const int WM_XBUTTONDOWN = 0x020B;
        private const int WM_XBUTTONUP = 0x020C;

        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;

        // Win32 RegisterHotKey requires application IDs strictly in 0x0000..0xBFFF
        public const int StopAllHotkeyId = 0xBFFE;
        public const int MuteMicHotkeyId = 0xBFFD;
        public const int ToggleMicOutputHotkeyId = 0xBFFC;
        private const int MinSoundHotkeyId = 1000;
        private const int MaxSoundHotkeyId = 0xBFF0;

        public const string StopAllOwnerId = "__STOP_ALL__";
        public const string MuteMicOwnerId = "__MUTE_MIC__";
        public const string ToggleMicOutputOwnerId = "__TOGGLE_MIC_OUTPUT__";

        private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private readonly object _syncLock = new object();
        private readonly Dictionary<string, int> _soundToId = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _idToSound = new Dictionary<int, string>();
        private readonly Dictionary<string, HotkeyBinding> _bindings = new Dictionary<string, HotkeyBinding>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _errors = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<uint> _pressedVks = new HashSet<uint>();
        private readonly Dictionary<uint, string> _activeSoundByVk = new Dictionary<uint, string>();

        private readonly LowLevelHookProc _keyboardProc;
        private readonly LowLevelHookProc _mouseProc;
        private IntPtr _keyboardHookHandle;
        private IntPtr _mouseHookHandle;

        private IntPtr _windowHandle;
        private HwndSource _hwndSource;
        private int _nextHotkeyId = MinSoundHotkeyId;
        private HotkeyBinding _stopAllBinding;
        private bool _stopAllRegistered;
        private HotkeyBinding _muteMicBinding;
        private bool _muteMicRegistered;
        private HotkeyBinding _toggleMicOutputBinding;
        private bool _toggleMicOutputRegistered;
        private bool _useLowLevelHooks;
        private bool _holdToPlayTracking;
        private int _suspendDepth;
        private bool _disposed;

        public event EventHandler<string> HotkeyTriggered;
        public event EventHandler<string> HotkeyReleased;
        public event EventHandler StopAllTriggered;
        public event EventHandler MuteMicTriggered;
        public event EventHandler ToggleMicOutputTriggered;

        public bool UseLowLevelHooks
        {
            get
            {
                lock (_syncLock) { return _useLowLevelHooks; }
            }
        }

        public GlobalHotkeyManager()
        {
            _keyboardProc = KeyboardHookCallback;
            _mouseProc = MouseHookCallback;
        }

        public void SetUseLowLevelHooks(bool enabled)
        {
            lock (_syncLock)
            {
                if (_disposed || _useLowLevelHooks == enabled)
                {
                    return;
                }
                _useLowLevelHooks = enabled;
                _pressedVks.Clear();
                _activeSoundByVk.Clear();

                if (_windowHandle != IntPtr.Zero && _suspendDepth == 0)
                {
                    UnregisterAllFromOsLocked();
                    UninstallLowLevelHooksLocked();
                    RegisterAllWithOsLocked();
                }
            }
        }

        public void SetHoldToPlayTracking(bool enabled)
        {
            lock (_syncLock)
            {
                if (_disposed || _holdToPlayTracking == enabled)
                {
                    return;
                }
                _holdToPlayTracking = enabled;
                UpdateLowLevelHooksStateLocked();
            }
        }

        public void Initialize(IntPtr windowHandle)
        {
            if (windowHandle == IntPtr.Zero)
            {
                throw new ArgumentException("Window handle cannot be zero.", "windowHandle");
            }
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }
                if (_windowHandle != IntPtr.Zero)
                {
                    UnregisterAllFromOsLocked();
                    UninstallLowLevelHooksLocked();
                }
                if (_hwndSource != null)
                {
                    _hwndSource.RemoveHook(WndProc);
                    _hwndSource = null;
                }
                _windowHandle = windowHandle;
                _hwndSource = HwndSource.FromHwnd(_windowHandle);
                if (_hwndSource != null)
                {
                    _hwndSource.AddHook(WndProc);
                }
                if (_suspendDepth == 0)
                {
                    RegisterAllWithOsLocked();
                }
            }
        }

        public HotkeyRegistrationResult RegisterSoundHotkey(string soundId, HotkeyBinding binding)
        {
            if (string.IsNullOrWhiteSpace(soundId))
            {
                return new HotkeyRegistrationResult { Success = false, ConflictDescription = "Некорректный идентификатор звука." };
            }

            lock (_syncLock)
            {
                if (_disposed)
                {
                    return new HotkeyRegistrationResult { Success = false, ConflictDescription = "Менеджер клавиш уже остановлен." };
                }

                if (binding == null || binding.IsEmpty)
                {
                    UnregisterSoundHotkeyLocked(soundId);
                    UpdateLowLevelHooksStateLocked();
                    return new HotkeyRegistrationResult { Success = true };
                }

                HotkeyBinding sanitized = binding.Clone();
                sanitized.Sanitize();
                if (sanitized.IsEmpty)
                {
                    UnregisterSoundHotkeyLocked(soundId);
                    UpdateLowLevelHooksStateLocked();
                    return new HotkeyRegistrationResult { Success = true };
                }

                string conflictOwner = FindConflictOwnerLocked(sanitized, soundId);
                if (conflictOwner != null)
                {
                    string desc = DescribeOwnerConflict(conflictOwner);
                    _errors[soundId] = desc;
                    return new HotkeyRegistrationResult { Success = false, ConflictDescription = desc, IsOsConflict = false };
                }

                HotkeyBinding prevBinding;
                _bindings.TryGetValue(soundId, out prevBinding);
                UnregisterSoundHotkeyLocked(soundId);

                int id = AllocateNextHotkeyIdLocked();
                if (id < 0)
                {
                    string desc = "Достигнут лимит одновременно зарегистрированных горячих клавиш.";
                    _errors[soundId] = desc;
                    return new HotkeyRegistrationResult { Success = false, ConflictDescription = desc, IsOsConflict = false };
                }

                bool isMouse = HotkeyFormatter.IsMouseVirtualKey(sanitized.VirtualKey);
                if (!_useLowLevelHooks && !isMouse && _windowHandle != IntPtr.Zero && _suspendDepth == 0)
                {
                    uint mods = (sanitized.Modifiers & HotkeyBinding.ValidModifierMask) | MOD_NOREPEAT;
                    if (!RegisterHotKey(_windowHandle, id, mods, sanitized.VirtualKey))
                    {
                        int err = Marshal.GetLastWin32Error();
                        string msg = err == ERROR_HOTKEY_ALREADY_REGISTERED
                            ? "Комбинация уже занята другой программой или системой Windows."
                            : string.Format("Не удалось зарегистрировать клавишу (код {0}).", err);

                        if (prevBinding != null && !prevBinding.IsEmpty)
                        {
                            if (HotkeyFormatter.IsMouseVirtualKey(prevBinding.VirtualKey))
                            {
                                _soundToId[soundId] = id;
                                _idToSound[id] = soundId;
                                _bindings[soundId] = prevBinding;
                            }
                            else
                            {
                                uint prevMods = (prevBinding.Modifiers & HotkeyBinding.ValidModifierMask) | MOD_NOREPEAT;
                                if (RegisterHotKey(_windowHandle, id, prevMods, prevBinding.VirtualKey))
                                {
                                    _soundToId[soundId] = id;
                                    _idToSound[id] = soundId;
                                    _bindings[soundId] = prevBinding;
                                }
                            }
                        }
                        _errors[soundId] = msg;
                        UpdateLowLevelHooksStateLocked();
                        return new HotkeyRegistrationResult { Success = false, ConflictDescription = msg, IsOsConflict = true };
                    }
                }

                _soundToId[soundId] = id;
                _idToSound[id] = soundId;
                _bindings[soundId] = sanitized;
                _errors.Remove(soundId);
                UpdateLowLevelHooksStateLocked();
                return new HotkeyRegistrationResult { Success = true };
            }
        }

        public void UnregisterSoundHotkey(string soundId)
        {
            if (string.IsNullOrWhiteSpace(soundId))
            {
                return;
            }
            lock (_syncLock)
            {
                if (_disposed) return;
                UnregisterSoundHotkeyLocked(soundId);
                UpdateLowLevelHooksStateLocked();
            }
        }

        public HotkeyRegistrationResult RegisterStopAllHotkey(HotkeyBinding binding)
        {
            return RegisterSpecialHotkey(StopAllOwnerId, StopAllHotkeyId, "Stop All", binding, ref _stopAllBinding, ref _stopAllRegistered);
        }

        public HotkeyRegistrationResult RegisterMuteMicHotkey(HotkeyBinding binding)
        {
            return RegisterSpecialHotkey(MuteMicOwnerId, MuteMicHotkeyId, "Mute микрофона", binding, ref _muteMicBinding, ref _muteMicRegistered);
        }

        public HotkeyRegistrationResult RegisterToggleMicOutputHotkey(HotkeyBinding binding)
        {
            return RegisterSpecialHotkey(ToggleMicOutputOwnerId, ToggleMicOutputHotkeyId, "Вкл/Выкл вывод в микрофон", binding, ref _toggleMicOutputBinding, ref _toggleMicOutputRegistered);
        }

        private HotkeyRegistrationResult RegisterSpecialHotkey(
            string ownerId,
            int win32Id,
            string displayName,
            HotkeyBinding binding,
            ref HotkeyBinding fieldBinding,
            ref bool fieldRegistered)
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return new HotkeyRegistrationResult { Success = false, ConflictDescription = "Менеджер клавиш уже остановлен." };
                }

                if (binding == null || binding.IsEmpty)
                {
                    if (fieldRegistered && _windowHandle != IntPtr.Zero)
                    {
                        UnregisterHotKey(_windowHandle, win32Id);
                        fieldRegistered = false;
                    }
                    _errors.Remove(ownerId);
                    fieldBinding = null;
                    UpdateLowLevelHooksStateLocked();
                    return new HotkeyRegistrationResult { Success = true };
                }

                HotkeyBinding sanitized = binding.Clone();
                sanitized.Sanitize();
                if (sanitized.IsEmpty)
                {
                    if (fieldRegistered && _windowHandle != IntPtr.Zero)
                    {
                        UnregisterHotKey(_windowHandle, win32Id);
                        fieldRegistered = false;
                    }
                    _errors.Remove(ownerId);
                    fieldBinding = null;
                    UpdateLowLevelHooksStateLocked();
                    return new HotkeyRegistrationResult { Success = true };
                }

                string conflictOwner = FindConflictOwnerLocked(sanitized, ownerId);
                if (conflictOwner != null)
                {
                    string desc = DescribeOwnerConflict(conflictOwner);
                    _errors[ownerId] = desc;
                    return new HotkeyRegistrationResult { Success = false, ConflictDescription = desc, IsOsConflict = false };
                }

                HotkeyBinding prev = fieldBinding;
                if (fieldRegistered && _windowHandle != IntPtr.Zero)
                {
                    UnregisterHotKey(_windowHandle, win32Id);
                    fieldRegistered = false;
                }
                _errors.Remove(ownerId);

                bool isMouse = HotkeyFormatter.IsMouseVirtualKey(sanitized.VirtualKey);
                if (!_useLowLevelHooks && !isMouse && _windowHandle != IntPtr.Zero && _suspendDepth == 0)
                {
                    uint mods = (sanitized.Modifiers & HotkeyBinding.ValidModifierMask) | MOD_NOREPEAT;
                    if (!RegisterHotKey(_windowHandle, win32Id, mods, sanitized.VirtualKey))
                    {
                        int err = Marshal.GetLastWin32Error();
                        string msg = err == ERROR_HOTKEY_ALREADY_REGISTERED
                            ? string.Format("Комбинация {0} уже занята другой программой.", displayName)
                            : string.Format("Ошибка регистрации {0} (код {1}).", displayName, err);

                        if (prev != null && !prev.IsEmpty)
                        {
                            if (HotkeyFormatter.IsMouseVirtualKey(prev.VirtualKey))
                            {
                                fieldBinding = prev;
                            }
                            else
                            {
                                uint prevMods = (prev.Modifiers & HotkeyBinding.ValidModifierMask) | MOD_NOREPEAT;
                                if (RegisterHotKey(_windowHandle, win32Id, prevMods, prev.VirtualKey))
                                {
                                    fieldBinding = prev;
                                    fieldRegistered = true;
                                }
                            }
                        }
                        _errors[ownerId] = msg;
                        UpdateLowLevelHooksStateLocked();
                        return new HotkeyRegistrationResult { Success = false, ConflictDescription = msg, IsOsConflict = true };
                    }
                    fieldRegistered = true;
                }

                fieldBinding = sanitized;
                UpdateLowLevelHooksStateLocked();
                return new HotkeyRegistrationResult { Success = true };
            }
        }

        private static string DescribeOwnerConflict(string ownerId)
        {
            if (ownerId == StopAllOwnerId) return "Комбинация уже назначена для Stop All.";
            if (ownerId == MuteMicOwnerId) return "Комбинация уже назначена для Mute микрофона.";
            if (ownerId == ToggleMicOutputOwnerId) return "Комбинация уже назначена для переключения вывода в микрофон.";
            return "Комбинация уже назначена другому звуку.";
        }

        public string FindConflictOwnerId(HotkeyBinding binding, string excludeOwnerId)
        {
            lock (_syncLock)
            {
                return FindConflictOwnerLocked(binding, excludeOwnerId);
            }
        }

        public IDictionary<string, string> GetRegistrationErrors()
        {
            lock (_syncLock)
            {
                return new Dictionary<string, string>(_errors, StringComparer.Ordinal);
            }
        }

        public void Suspend()
        {
            lock (_syncLock)
            {
                if (_disposed) return;
                _suspendDepth++;
                if (_suspendDepth == 1)
                {
                    if (_windowHandle != IntPtr.Zero)
                    {
                        UnregisterAllFromOsLocked();
                    }
                    UninstallLowLevelHooksLocked();
                    _pressedVks.Clear();
                    _activeSoundByVk.Clear();
                }
            }
        }

        public void Resume()
        {
            lock (_syncLock)
            {
                if (_disposed || _suspendDepth <= 0)
                {
                    return;
                }
                _suspendDepth--;
                if (_suspendDepth > 0 || _windowHandle == IntPtr.Zero)
                {
                    return;
                }
                RegisterAllWithOsLocked();
            }
        }

        private void UnregisterAllFromOsLocked()
        {
            if (_windowHandle == IntPtr.Zero) return;
            foreach (int id in _idToSound.Keys)
            {
                UnregisterHotKey(_windowHandle, id);
            }
            if (_stopAllRegistered)
            {
                UnregisterHotKey(_windowHandle, StopAllHotkeyId);
                _stopAllRegistered = false;
            }
            if (_muteMicRegistered)
            {
                UnregisterHotKey(_windowHandle, MuteMicHotkeyId);
                _muteMicRegistered = false;
            }
            if (_toggleMicOutputRegistered)
            {
                UnregisterHotKey(_windowHandle, ToggleMicOutputHotkeyId);
                _toggleMicOutputRegistered = false;
            }
        }

        private void RegisterAllWithOsLocked()
        {
            if (_windowHandle == IntPtr.Zero) return;
            _errors.Clear();

            if (!_useLowLevelHooks)
            {
                RegisterSpecialWithOsLocked(_stopAllBinding, StopAllOwnerId, StopAllHotkeyId, "Stop All", ref _stopAllRegistered);
                RegisterSpecialWithOsLocked(_muteMicBinding, MuteMicOwnerId, MuteMicHotkeyId, "Mute микрофона", ref _muteMicRegistered);
                RegisterSpecialWithOsLocked(_toggleMicOutputBinding, ToggleMicOutputOwnerId, ToggleMicOutputHotkeyId, "вывода в микрофон", ref _toggleMicOutputRegistered);

                foreach (KeyValuePair<string, int> kv in _soundToId)
                {
                    HotkeyBinding b;
                    if (_bindings.TryGetValue(kv.Key, out b) && b != null && !b.IsEmpty && !HotkeyFormatter.IsMouseVirtualKey(b.VirtualKey))
                    {
                        uint mods = (b.Modifiers & HotkeyBinding.ValidModifierMask) | MOD_NOREPEAT;
                        if (RegisterHotKey(_windowHandle, kv.Value, mods, b.VirtualKey))
                        {
                            _errors.Remove(kv.Key);
                        }
                        else
                        {
                            int err = Marshal.GetLastWin32Error();
                            _errors[kv.Key] = err == ERROR_HOTKEY_ALREADY_REGISTERED
                                ? "Комбинация занята другой программой или системой Windows."
                                : string.Format("Ошибка восстановления клавиши (код {0}).", err);
                        }
                    }
                }
            }

            UpdateLowLevelHooksStateLocked();
        }

        private void RegisterSpecialWithOsLocked(HotkeyBinding b, string ownerId, int win32Id, string label, ref bool registered)
        {
            if (b == null || b.IsEmpty || HotkeyFormatter.IsMouseVirtualKey(b.VirtualKey))
            {
                registered = false;
                return;
            }
            uint mods = (b.Modifiers & HotkeyBinding.ValidModifierMask) | MOD_NOREPEAT;
            if (RegisterHotKey(_windowHandle, win32Id, mods, b.VirtualKey))
            {
                registered = true;
                _errors.Remove(ownerId);
            }
            else
            {
                registered = false;
                int err = Marshal.GetLastWin32Error();
                _errors[ownerId] = err == ERROR_HOTKEY_ALREADY_REGISTERED
                    ? string.Format("Комбинация {0} занята другой программой.", label)
                    : string.Format("Ошибка восстановления {0} (код {1}).", label, err);
            }
        }

        private bool HasAnyMouseBindingLocked()
        {
            if (_stopAllBinding != null && HotkeyFormatter.IsMouseVirtualKey(_stopAllBinding.VirtualKey)) return true;
            if (_muteMicBinding != null && HotkeyFormatter.IsMouseVirtualKey(_muteMicBinding.VirtualKey)) return true;
            if (_toggleMicOutputBinding != null && HotkeyFormatter.IsMouseVirtualKey(_toggleMicOutputBinding.VirtualKey)) return true;
            foreach (HotkeyBinding b in _bindings.Values)
            {
                if (b != null && HotkeyFormatter.IsMouseVirtualKey(b.VirtualKey)) return true;
            }
            return false;
        }

        private void UpdateLowLevelHooksStateLocked()
        {
            if (_disposed || _suspendDepth > 0 || _windowHandle == IntPtr.Zero)
            {
                UninstallLowLevelHooksLocked();
                return;
            }

            bool needKeyboard = _useLowLevelHooks || _holdToPlayTracking;
            bool needMouse = _useLowLevelHooks || HasAnyMouseBindingLocked();

            IntPtr hMod = GetCurrentModuleHandle();

            if (needKeyboard && _keyboardHookHandle == IntPtr.Zero)
            {
                _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
                if (_keyboardHookHandle == IntPtr.Zero)
                {
                    _errors["__hook_kb__"] = string.Format("Не удалось установить хук клавиатуры (код {0}).", Marshal.GetLastWin32Error());
                }
                else
                {
                    _errors.Remove("__hook_kb__");
                }
            }
            else if (!needKeyboard && _keyboardHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_keyboardHookHandle);
                _keyboardHookHandle = IntPtr.Zero;
                _errors.Remove("__hook_kb__");
            }

            if (needMouse && _mouseHookHandle == IntPtr.Zero)
            {
                _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
                if (_mouseHookHandle == IntPtr.Zero)
                {
                    _errors["__hook_mouse__"] = string.Format("Не удалось установить хук мыши (код {0}).", Marshal.GetLastWin32Error());
                }
                else
                {
                    _errors.Remove("__hook_mouse__");
                }
            }
            else if (!needMouse && _mouseHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHookHandle);
                _mouseHookHandle = IntPtr.Zero;
                _errors.Remove("__hook_mouse__");
            }
        }

        private void UninstallLowLevelHooksLocked()
        {
            if (_keyboardHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_keyboardHookHandle);
                _keyboardHookHandle = IntPtr.Zero;
            }
            if (_mouseHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHookHandle);
                _mouseHookHandle = IntPtr.Zero;
            }
        }

        private static IntPtr GetCurrentModuleHandle()
        {
            try
            {
                using (Process curProcess = Process.GetCurrentProcess())
                using (ProcessModule curModule = curProcess.MainModule)
                {
                    return GetModuleHandle(curModule != null ? curModule.ModuleName : null);
                }
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYUP)
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    uint vk = info.vkCode;
                    bool isDown = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
                    HandleLowLevelInput(vk, isDown);
                }
            }
            // NEVER swallow input: always pass through to games / Discord / Windows!
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                uint vk = 0;
                bool isDown = false;
                if (msg == WM_MBUTTONDOWN || msg == WM_MBUTTONUP)
                {
                    vk = HotkeyFormatter.VkMouseMiddle;
                    isDown = (msg == WM_MBUTTONDOWN);
                }
                else if (msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP)
                {
                    MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    uint xBtn = (info.mouseData >> 16) & 0xFFFF;
                    if (xBtn == 1) vk = HotkeyFormatter.VkMouseX1;
                    else if (xBtn == 2) vk = HotkeyFormatter.VkMouseX2;
                    isDown = (msg == WM_XBUTTONDOWN);
                }
                if (vk != 0)
                {
                    HandleLowLevelInput(vk, isDown);
                }
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private void HandleLowLevelInput(uint vk, bool isDown)
        {
            string triggeredSoundId = null;
            string releasedSoundId = null;
            bool triggerStopAll = false;
            bool triggerMuteMic = false;
            bool triggerToggleMicOut = false;

            lock (_syncLock)
            {
                if (_disposed || _suspendDepth > 0)
                {
                    return;
                }

                if (!isDown)
                {
                    _pressedVks.Remove(vk);
                    if (_activeSoundByVk.TryGetValue(vk, out releasedSoundId))
                    {
                        _activeSoundByVk.Remove(vk);
                    }
                }
                else
                {
                    // Ignore auto-repeat while key is held down
                    if (_pressedVks.Contains(vk))
                    {
                        return;
                    }
                    _pressedVks.Add(vk);

                    // When UseLowLevelHooks is OFF and keyboard hook is only active to track Hold-to-Play key-up,
                    // do NOT double-fire keyboard bindings here (WM_HOTKEY already triggers press).
                    if (!_useLowLevelHooks && !HotkeyFormatter.IsMouseVirtualKey(vk))
                    {
                        return;
                    }

                    uint mods = ReadLiveModifierMask();
                    if (_stopAllBinding != null && _stopAllBinding.VirtualKey == vk && (_stopAllBinding.Modifiers & HotkeyBinding.ValidModifierMask) == mods)
                    {
                        triggerStopAll = true;
                    }
                    else if (_muteMicBinding != null && _muteMicBinding.VirtualKey == vk && (_muteMicBinding.Modifiers & HotkeyBinding.ValidModifierMask) == mods)
                    {
                        triggerMuteMic = true;
                    }
                    else if (_toggleMicOutputBinding != null && _toggleMicOutputBinding.VirtualKey == vk && (_toggleMicOutputBinding.Modifiers & HotkeyBinding.ValidModifierMask) == mods)
                    {
                        triggerToggleMicOut = true;
                    }
                    else
                    {
                        foreach (KeyValuePair<string, HotkeyBinding> kv in _bindings)
                        {
                            HotkeyBinding b = kv.Value;
                            if (b != null && b.VirtualKey == vk && (b.Modifiers & HotkeyBinding.ValidModifierMask) == mods)
                            {
                                triggeredSoundId = kv.Key;
                                _activeSoundByVk[vk] = kv.Key;
                                break;
                            }
                        }
                    }
                }
            }

            // Dispatch asynchronously so the low-level hook returns to Windows immediately (<1 ms)
            if (triggerStopAll)
            {
                DispatchUi(delegate
                {
                    var h = StopAllTriggered;
                    if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
                });
            }
            else if (triggerMuteMic)
            {
                DispatchUi(delegate
                {
                    var h = MuteMicTriggered;
                    if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
                });
            }
            else if (triggerToggleMicOut)
            {
                DispatchUi(delegate
                {
                    var h = ToggleMicOutputTriggered;
                    if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
                });
            }
            else if (!string.IsNullOrEmpty(triggeredSoundId))
            {
                string sid = triggeredSoundId;
                DispatchUi(delegate
                {
                    var h = HotkeyTriggered;
                    if (h != null) { try { h(this, sid); } catch { } }
                });
            }
            else if (!string.IsNullOrEmpty(releasedSoundId))
            {
                string sid = releasedSoundId;
                DispatchUi(delegate
                {
                    var h = HotkeyReleased;
                    if (h != null) { try { h(this, sid); } catch { } }
                });
            }
        }

        private void DispatchUi(Action action)
        {
            HwndSource src = _hwndSource;
            if (src != null && src.Dispatcher != null)
            {
                src.Dispatcher.BeginInvoke(action);
            }
            else
            {
                action();
            }
        }

        private static uint ReadLiveModifierMask()
        {
            uint mods = 0;
            if ((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0) mods |= HotkeyBinding.ModControl;
            if ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0) mods |= HotkeyBinding.ModAlt;
            if ((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0) mods |= HotkeyBinding.ModShift;
            if (((GetAsyncKeyState(VK_LWIN) & 0x8000) != 0) || ((GetAsyncKeyState(VK_RWIN) & 0x8000) != 0))
            {
                mods |= HotkeyBinding.ModWin;
            }
            return mods;
        }

        private int AllocateNextHotkeyIdLocked()
        {
            int totalSlots = MaxSoundHotkeyId - MinSoundHotkeyId + 1;
            for (int attempts = 0; attempts < totalSlots; attempts++)
            {
                int candidate = _nextHotkeyId++;
                if (_nextHotkeyId > MaxSoundHotkeyId)
                {
                    _nextHotkeyId = MinSoundHotkeyId;
                }
                if (!_idToSound.ContainsKey(candidate))
                {
                    return candidate;
                }
            }
            return -1;
        }

        public void ClearAll()
        {
            lock (_syncLock)
            {
                if (_windowHandle != IntPtr.Zero && _suspendDepth == 0)
                {
                    UnregisterAllFromOsLocked();
                }
                _soundToId.Clear();
                _idToSound.Clear();
                _bindings.Clear();
                _errors.Clear();
                _pressedVks.Clear();
                _activeSoundByVk.Clear();
                _stopAllBinding = null;
                _stopAllRegistered = false;
                _muteMicBinding = null;
                _muteMicRegistered = false;
                _toggleMicOutputBinding = null;
                _toggleMicOutputRegistered = false;
                _nextHotkeyId = MinSoundHotkeyId;
                UpdateLowLevelHooksStateLocked();
            }
        }

        private string FindConflictOwnerLocked(HotkeyBinding binding, string excludeOwnerId)
        {
            if (binding == null || binding.IsEmpty)
            {
                return null;
            }
            if (!string.Equals(excludeOwnerId, StopAllOwnerId, StringComparison.Ordinal) &&
                _stopAllBinding != null && _stopAllBinding.Matches(binding))
            {
                return StopAllOwnerId;
            }
            if (!string.Equals(excludeOwnerId, MuteMicOwnerId, StringComparison.Ordinal) &&
                _muteMicBinding != null && _muteMicBinding.Matches(binding))
            {
                return MuteMicOwnerId;
            }
            if (!string.Equals(excludeOwnerId, ToggleMicOutputOwnerId, StringComparison.Ordinal) &&
                _toggleMicOutputBinding != null && _toggleMicOutputBinding.Matches(binding))
            {
                return ToggleMicOutputOwnerId;
            }
            foreach (KeyValuePair<string, HotkeyBinding> kv in _bindings)
            {
                if (string.Equals(kv.Key, excludeOwnerId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (kv.Value.Matches(binding))
                {
                    return kv.Key;
                }
            }
            return null;
        }

        private void UnregisterSoundHotkeyLocked(string soundId)
        {
            int id;
            if (_soundToId.TryGetValue(soundId, out id))
            {
                if (_windowHandle != IntPtr.Zero)
                {
                    UnregisterHotKey(_windowHandle, id);
                }
                _soundToId.Remove(soundId);
                _idToSound.Remove(id);
            }
            _bindings.Remove(soundId);
            _errors.Remove(soundId);
            List<uint> staleVks = null;
            foreach (KeyValuePair<uint, string> kv in _activeSoundByVk)
            {
                if (string.Equals(kv.Value, soundId, StringComparison.Ordinal))
                {
                    if (staleVks == null) staleVks = new List<uint>();
                    staleVks.Add(kv.Key);
                }
            }
            if (staleVks != null)
            {
                for (int i = 0; i < staleVks.Count; i++)
                {
                    _activeSoundByVk.Remove(staleVks[i]);
                }
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY)
            {
                int id = unchecked((int)(wParam.ToInt64() & 0xFFFF));
                bool isStopAll = false;
                bool isMuteMic = false;
                bool isToggleMicOut = false;
                string soundId = null;

                lock (_syncLock)
                {
                    if (_disposed || _suspendDepth > 0 || _useLowLevelHooks)
                    {
                        return IntPtr.Zero;
                    }
                    if (id == StopAllHotkeyId) isStopAll = _stopAllRegistered;
                    else if (id == MuteMicHotkeyId) isMuteMic = _muteMicRegistered;
                    else if (id == ToggleMicOutputHotkeyId) isToggleMicOut = _toggleMicOutputRegistered;
                    else if (_idToSound.TryGetValue(id, out soundId) && !string.IsNullOrEmpty(soundId))
                    {
                        HotkeyBinding triggeredBinding;
                        if (_bindings.TryGetValue(soundId, out triggeredBinding) && triggeredBinding != null && triggeredBinding.VirtualKey != 0)
                        {
                            _activeSoundByVk[triggeredBinding.VirtualKey] = soundId;
                        }
                    }
                }

                if (isStopAll)
                {
                    handled = true;
                    var h = StopAllTriggered;
                    if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
                    return IntPtr.Zero;
                }
                if (isMuteMic)
                {
                    handled = true;
                    var h = MuteMicTriggered;
                    if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
                    return IntPtr.Zero;
                }
                if (isToggleMicOut)
                {
                    handled = true;
                    var h = ToggleMicOutputTriggered;
                    if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
                    return IntPtr.Zero;
                }
                if (!string.IsNullOrEmpty(soundId))
                {
                    handled = true;
                    var h = HotkeyTriggered;
                    if (h != null) { try { h(this, soundId); } catch { } }
                }
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                UninstallLowLevelHooksLocked();
                if (_windowHandle != IntPtr.Zero)
                {
                    UnregisterAllFromOsLocked();
                }
                _soundToId.Clear();
                _idToSound.Clear();
                _bindings.Clear();
                _errors.Clear();
                _pressedVks.Clear();
                _activeSoundByVk.Clear();
                _stopAllBinding = null;
                _stopAllRegistered = false;
                _muteMicBinding = null;
                _muteMicRegistered = false;
                _toggleMicOutputBinding = null;
                _toggleMicOutputRegistered = false;
                if (_hwndSource != null)
                {
                    try { _hwndSource.RemoveHook(WndProc); } catch { }
                    _hwndSource = null;
                }
                _windowHandle = IntPtr.Zero;
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
    }
}
