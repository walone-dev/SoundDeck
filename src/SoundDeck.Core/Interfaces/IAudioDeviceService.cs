using System;
using System.Collections.Generic;
using SoundDeck.Core.Models;

namespace SoundDeck.Core.Interfaces
{
    public interface IAudioDeviceService : IDisposable
    {
        event EventHandler DevicesChanged;
        event EventHandler<string> DeviceDisconnected;

        IList<AudioDeviceInfo> GetRenderDevices();
        IList<AudioDeviceInfo> GetCaptureDevices();
        AudioDeviceInfo FindBestVirtualCableRenderDevice();
        AudioDeviceInfo GetDeviceById(string deviceId);
        string GetDefaultDeviceId(AudioFlowDirection flow);
        bool IsVirtualCableDriverInstalled();
    }
}
