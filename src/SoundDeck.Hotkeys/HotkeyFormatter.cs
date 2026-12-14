using System;
using System.Collections.Generic;
using System.Windows.Input;
using SoundDeck.Core.Models;

namespace SoundDeck.Hotkeys
{
    public static class HotkeyFormatter
    {
        public const uint VkMouseMiddle = 0x04;
        public const uint VkMouseX1 = 0x05;
        public const uint VkMouseX2 = 0x06;

        public static bool IsMouseVirtualKey(uint vk)
        {
            return vk == VkMouseMiddle || vk == VkMouseX1 || vk == VkMouseX2;
        }

        public static bool IsModifierOnlyKey(Key key)
        {
            return key == Key.LeftCtrl || key == Key.RightCtrl ||
                   key == Key.LeftShift || key == Key.RightShift ||
                   key == Key.LeftAlt || key == Key.RightAlt ||
                   key == Key.LWin || key == Key.RWin ||
                   key == Key.System || key == Key.None ||
                   key == Key.ImeProcessed || key == Key.DeadCharProcessed ||
                   key == Key.Capital || key == Key.NumLock || key == Key.Scroll;
        }

        public static string FormatModifiersPreview(ModifierKeys modifiers)
        {
            var parts = new List<string>();
            if ((modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
            if ((modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
            if ((modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
            if ((modifiers & ModifierKeys.Windows) != 0) parts.Add("Win");
            return parts.Count > 0 ? string.Join(" + ", parts.ToArray()) + " + ..." : string.Empty;
        }

        public static string GetSafetyWarning(HotkeyBinding binding, Key wpfKey)
        {
            if (binding == null || binding.IsEmpty)
            {
                return null;
            }
            if (IsMouseVirtualKey(binding.VirtualKey))
            {
                return null;
            }
            // Bare F12 is reserved by Windows for the debugger
            if (binding.Modifiers == 0 && binding.VirtualKey == 0x7B)
            {
                return "Одиночная клавиша F12 зарезервирована Windows — используйте с Ctrl/Alt/Shift.";
            }
            // Shift + Numpad 0..9 does not fire WM_HOTKEY when NumLock is ON
            if ((binding.Modifiers & HotkeyBinding.ModShift) != 0 &&
                binding.VirtualKey >= 0x60 && binding.VirtualKey <= 0x69)
            {
                return "Shift + Numpad 0–9 не срабатывает при включённом NumLock в Windows — лучше Ctrl/Alt + Numpad.";
            }
            // Bare typing keys steal keyboard input across all Windows applications!
            if (binding.Modifiers == 0)
            {
                bool isBareTypingKey =
                    (wpfKey >= Key.A && wpfKey <= Key.Z) ||
                    (wpfKey >= Key.D0 && wpfKey <= Key.D9) ||
                    wpfKey == Key.Space || wpfKey == Key.Enter || wpfKey == Key.Return ||
                    wpfKey == Key.Tab || wpfKey == Key.Back || wpfKey == Key.Delete;
                if (isBareTypingKey)
                {
                    return "Внимание: одиночная клавиша без Ctrl/Alt/Shift перехватит ввод текста во всех программах и играх!";
                }
            }
            return null;
        }

        public static HotkeyBinding CreateBinding(ModifierKeys modifiers, Key key)
        {
            if (IsModifierOnlyKey(key))
            {
                return null;
            }

            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            if (vk == 0 || vk == 0xE5 || vk > 0xFE) // Reject 0 and VK_PROCESSKEY
            {
                return null;
            }

            uint modFlags = 0;
            if ((modifiers & ModifierKeys.Control) != 0) modFlags |= HotkeyBinding.ModControl;
            if ((modifiers & ModifierKeys.Alt) != 0) modFlags |= HotkeyBinding.ModAlt;
            if ((modifiers & ModifierKeys.Shift) != 0) modFlags |= HotkeyBinding.ModShift;
            if ((modifiers & ModifierKeys.Windows) != 0) modFlags |= HotkeyBinding.ModWin;

            string display = FormatDisplayText(modFlags, vk, key);
            return new HotkeyBinding(modFlags, vk, display);
        }

        public static HotkeyBinding CreateMouseBinding(ModifierKeys modifiers, MouseButton button)
        {
            uint vk = 0;
            if (button == MouseButton.Middle) vk = VkMouseMiddle;
            else if (button == MouseButton.XButton1) vk = VkMouseX1;
            else if (button == MouseButton.XButton2) vk = VkMouseX2;
            else return null;

            uint modFlags = 0;
            if ((modifiers & ModifierKeys.Control) != 0) modFlags |= HotkeyBinding.ModControl;
            if ((modifiers & ModifierKeys.Alt) != 0) modFlags |= HotkeyBinding.ModAlt;
            if ((modifiers & ModifierKeys.Shift) != 0) modFlags |= HotkeyBinding.ModShift;
            if ((modifiers & ModifierKeys.Windows) != 0) modFlags |= HotkeyBinding.ModWin;

            string display = FormatDisplayText(modFlags, vk, Key.None);
            return new HotkeyBinding(modFlags, vk, display);
        }

        public static string FormatDisplayText(uint modFlags, uint virtualKey, Key wpfKey = Key.None)
        {
            if (virtualKey == 0)
            {
                return string.Empty;
            }
            var parts = new List<string>();
            if ((modFlags & HotkeyBinding.ModControl) != 0) parts.Add("Ctrl");
            if ((modFlags & HotkeyBinding.ModAlt) != 0) parts.Add("Alt");
            if ((modFlags & HotkeyBinding.ModShift) != 0) parts.Add("Shift");
            if ((modFlags & HotkeyBinding.ModWin) != 0) parts.Add("Win");

            if (virtualKey == VkMouseMiddle)
            {
                parts.Add("Mouse Middle");
                return string.Join(" + ", parts.ToArray());
            }
            if (virtualKey == VkMouseX1)
            {
                parts.Add("Mouse 4 (Back)");
                return string.Join(" + ", parts.ToArray());
            }
            if (virtualKey == VkMouseX2)
            {
                parts.Add("Mouse 5 (Forward)");
                return string.Join(" + ", parts.ToArray());
            }

            Key k = wpfKey != Key.None ? wpfKey : KeyInterop.KeyFromVirtualKey((int)virtualKey);
            parts.Add(FormatKeyName(k, virtualKey));
            return string.Join(" + ", parts.ToArray());
        }

        private static string FormatKeyName(Key k, uint vk)
        {
            if (k >= Key.D0 && k <= Key.D9)
            {
                return ((int)(k - Key.D0)).ToString();
            }
            if (k >= Key.NumPad0 && k <= Key.NumPad9)
            {
                return "Numpad " + ((int)(k - Key.NumPad0)).ToString();
            }
            switch (k)
            {
                case Key.OemPlus: return "+";
                case Key.OemMinus: return "-";
                case Key.OemComma: return ",";
                case Key.OemPeriod: return ".";
                case Key.Oem3: return "~";
                case Key.Oem1: return ";";
                case Key.Oem2: return "/";
                case Key.Oem4: return "[";
                case Key.Oem5: return "\\";
                case Key.Oem6: return "]";
                case Key.Oem7: return "'";
                case Key.Add: return "Num +";
                case Key.Subtract: return "Num -";
                case Key.Multiply: return "Num *";
                case Key.Divide: return "Num /";
                case Key.Decimal: return "Num .";
                case Key.Prior: return "PageUp";
                case Key.Next: return "PageDown";
                case Key.Back: return "Backspace";
                case Key.Return: return "Enter";
                case Key.Snapshot: return "PrintScreen";
                case Key.MediaPlayPause: return "Play/Pause";
                case Key.MediaStop: return "MediaStop";
                case Key.MediaNextTrack: return "NextTrack";
                case Key.MediaPreviousTrack: return "PrevTrack";
                case Key.VolumeUp: return "Vol+";
                case Key.VolumeDown: return "Vol-";
                case Key.VolumeMute: return "VolMute";
                case Key.None: return "VK_" + vk;
                default: return k.ToString();
            }
        }
    }
}
