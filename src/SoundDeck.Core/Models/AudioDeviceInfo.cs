using System;
using System.Runtime.Serialization;

namespace SoundDeck.Core.Models
{
    public enum AudioFlowDirection
    {
        Render = 0,
        Capture = 1
    }

    [DataContract]
    public class AudioDeviceInfo
    {
        [DataMember]
        public string Id { get; set; }

        [DataMember]
        public string FriendlyName { get; set; }

        [DataMember]
        public AudioFlowDirection Flow { get; set; }

        [DataMember]
        public bool IsDefault { get; set; }

        [DataMember]
        public bool IsVirtualCable { get; set; }

        [DataMember]
        public bool IsOnline { get; set; }

        public AudioDeviceInfo()
        {
            Id = string.Empty;
            FriendlyName = string.Empty;
            IsOnline = true;
        }

        public string DisplayLabel
        {
            get
            {
                if (IsVirtualCable && IsDefault)
                {
                    return FriendlyName + " [Виртуальное устройство, по умолчанию]";
                }
                if (IsVirtualCable)
                {
                    return FriendlyName + " [Виртуальное устройство]";
                }
                if (IsDefault)
                {
                    return FriendlyName + " [По умолчанию]";
                }
                return FriendlyName;
            }
        }
    }
}
