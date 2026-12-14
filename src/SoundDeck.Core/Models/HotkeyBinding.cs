using System;
using System.Runtime.Serialization;

namespace SoundDeck.Core.Models
{
    [DataContract]
    public class HotkeyBinding
    {
        public const uint ModAlt = 0x0001;
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;

        public const uint ValidModifierMask = ModAlt | ModControl | ModShift | ModWin;

        [DataMember]
        public uint Modifiers { get; set; }

        [DataMember]
        public uint VirtualKey { get; set; }

        [DataMember]
        public string DisplayText { get; set; }

        public HotkeyBinding()
        {
            DisplayText = string.Empty;
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            DisplayText = string.Empty;
        }

        public HotkeyBinding(uint modifiers, uint virtualKey, string displayText)
        {
            Modifiers = modifiers & ValidModifierMask;
            VirtualKey = virtualKey <= 0xFE ? virtualKey : 0u;
            DisplayText = displayText ?? string.Empty;
        }

        public void Sanitize()
        {
            Modifiers &= ValidModifierMask;
            if (VirtualKey > 0xFE)
            {
                VirtualKey = 0;
            }
            if (DisplayText == null)
            {
                DisplayText = string.Empty;
            }
        }

        public bool IsEmpty
        {
            get { return VirtualKey == 0; }
        }

        public HotkeyBinding Clone()
        {
            return new HotkeyBinding(Modifiers & ValidModifierMask, VirtualKey, DisplayText);
        }

        public bool Matches(HotkeyBinding other)
        {
            if (other == null || IsEmpty || other.IsEmpty)
            {
                return false;
            }
            return (Modifiers & ValidModifierMask) == (other.Modifiers & ValidModifierMask) && VirtualKey == other.VirtualKey;
        }
    }
}
