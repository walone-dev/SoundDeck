using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using SoundDeck.Core.Interfaces;
using SoundDeck.Core.Models;

namespace SoundDeck.Audio.Wasapi
{
    public sealed class AudioDeviceService : IAudioDeviceService, IMMNotificationClient
    {
        private static readonly string[] VirtualCableKeywords = new[]
        {
            "VB-Audio",
            "CABLE Input",
            "CABLE Output",
            "Virtual Audio Cable",
            "VoiceMeeter",
            "Virtual Cable",
            "Line 1 (Virtual"
        };

        private readonly IMMDeviceEnumerator _enumerator;
        private readonly object _syncLock = new object();
        private Timer _devicesChangedDebounceTimer;
        private volatile bool _disposed;

        public event EventHandler DevicesChanged;
        public event EventHandler<string> DeviceDisconnected;

        public AudioDeviceService()
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }

        public IList<AudioDeviceInfo> GetRenderDevices()
        {
            return EnumerateDevices(AudioFlowDirection.Render);
        }

        public IList<AudioDeviceInfo> GetCaptureDevices()
        {
            return EnumerateDevices(AudioFlowDirection.Capture);
        }

        public AudioDeviceInfo FindBestVirtualCableRenderDevice()
        {
            IList<AudioDeviceInfo> render = GetRenderDevices();
            foreach (AudioDeviceInfo dev in render)
            {
                if (dev.IsVirtualCable && dev.FriendlyName.IndexOf("CABLE Input", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return dev;
                }
            }
            foreach (AudioDeviceInfo dev in render)
            {
                if (dev.IsVirtualCable)
                {
                    return dev;
                }
            }
            return null;
        }

        public AudioDeviceInfo GetDeviceById(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId) || _disposed)
            {
                return null;
            }
            IMMDeviceEnumerator localEnum = null;
            IMMDevice dev = null;
            try
            {
                localEnum = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                int hr = localEnum.GetDevice(deviceId, out dev);
                if (hr != 0 || dev == null)
                {
                    return null;
                }
                int state;
                dev.GetState(out state);
                if (state != DeviceStateFlags.Active)
                {
                    return null;
                }
                string name = ReadFriendlyName(dev);
                bool isCapture = deviceId.IndexOf("{0.0.1.", StringComparison.OrdinalIgnoreCase) >= 0;
                return new AudioDeviceInfo
                {
                    Id = deviceId,
                    FriendlyName = name,
                    Flow = isCapture ? AudioFlowDirection.Capture : AudioFlowDirection.Render,
                    IsDefault = false,
                    IsVirtualCable = IsVirtualDeviceName(name),
                    IsOnline = true
                };
            }
            catch
            {
                return null;
            }
            finally
            {
                if (dev != null)
                {
                    try { Marshal.ReleaseComObject(dev); } catch { }
                }
                if (localEnum != null)
                {
                    try { Marshal.ReleaseComObject(localEnum); } catch { }
                }
            }
        }

        public bool IsVirtualCableDriverInstalled()
        {
            return FindBestVirtualCableRenderDevice() != null;
        }

        public IMMDevice OpenEndpointDevice(string deviceId, EDataFlow fallbackFlow)
        {
            return OpenEndpointDeviceOnCurrentThread(deviceId, fallbackFlow);
        }

        /// <summary>
        /// Opens a WASAPI IMMDevice using a thread-local IMMDeviceEnumerator on the caller's COM apartment
        /// (avoids cross-apartment STA/MTA marshaling stalls when invoked from real-time audio worker threads).
        /// </summary>
        public static IMMDevice OpenEndpointDeviceOnCurrentThread(string deviceId, EDataFlow fallbackFlow)
        {
            IMMDeviceEnumerator localEnum = null;
            try
            {
                localEnum = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice dev = null;
                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    int hr = localEnum.GetDevice(deviceId, out dev);
                    if (hr == 0 && dev != null)
                    {
                        int state;
                        if (dev.GetState(out state) == 0 && state == DeviceStateFlags.Active)
                        {
                            return dev;
                        }
                        Marshal.ReleaseComObject(dev);
                        dev = null;
                    }
                    return null;
                }

                int hrDefault = localEnum.GetDefaultAudioEndpoint(fallbackFlow, ERole.Multimedia, out dev);
                if (hrDefault == 0 && dev != null)
                {
                    return dev;
                }
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (localEnum != null)
                {
                    try { Marshal.ReleaseComObject(localEnum); } catch { }
                }
            }
        }

        public string GetDefaultDeviceId(AudioFlowDirection flow)
        {
            if (_disposed)
            {
                return string.Empty;
            }
            IMMDeviceEnumerator localEnum = null;
            IMMDevice dev = null;
            try
            {
                localEnum = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                EDataFlow dataFlow = flow == AudioFlowDirection.Capture ? EDataFlow.Capture : EDataFlow.Render;
                if (localEnum.GetDefaultAudioEndpoint(dataFlow, ERole.Multimedia, out dev) == 0 && dev != null)
                {
                    string id;
                    if (dev.GetId(out id) == 0)
                    {
                        return id;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (dev != null)
                {
                    try { Marshal.ReleaseComObject(dev); } catch { }
                }
                if (localEnum != null)
                {
                    try { Marshal.ReleaseComObject(localEnum); } catch { }
                }
            }
            return string.Empty;
        }

        private IList<AudioDeviceInfo> EnumerateDevices(AudioFlowDirection flow)
        {
            var list = new List<AudioDeviceInfo>();
            if (_disposed)
            {
                return list;
            }
            string defaultId = GetDefaultDeviceId(flow);
            EDataFlow dataFlow = flow == AudioFlowDirection.Capture ? EDataFlow.Capture : EDataFlow.Render;

            IMMDeviceEnumerator localEnum = null;
            IMMDeviceCollection collection = null;
            try
            {
                localEnum = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                int hr = localEnum.EnumAudioEndpoints(dataFlow, DeviceStateFlags.Active, out collection);
                if (hr != 0 || collection == null)
                {
                    return list;
                }
                int count;
                collection.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    try
                    {
                        if (collection.Item(i, out dev) != 0 || dev == null)
                        {
                            continue;
                        }
                        string id;
                        if (dev.GetId(out id) != 0)
                        {
                            continue;
                        }
                        string name = ReadFriendlyName(dev);
                        list.Add(new AudioDeviceInfo
                        {
                            Id = id,
                            FriendlyName = name,
                            Flow = flow,
                            IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
                            IsVirtualCable = IsVirtualDeviceName(name),
                            IsOnline = true
                        });
                    }
                    finally
                    {
                        if (dev != null)
                        {
                            try { Marshal.ReleaseComObject(dev); } catch { }
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (collection != null)
                {
                    try { Marshal.ReleaseComObject(collection); } catch { }
                }
                if (localEnum != null)
                {
                    try { Marshal.ReleaseComObject(localEnum); } catch { }
                }
            }
            return list;
        }

        private static string ReadFriendlyName(IMMDevice dev)
        {
            IPropertyStore props = null;
            try
            {
                if (dev.OpenPropertyStore(0, out props) != 0 || props == null)
                {
                    return "Неизвестное устройство";
                }
                PROPERTYKEY key = PROPERTYKEY.PKEY_Device_FriendlyName;
                PROPVARIANT pv;
                if (props.GetValue(ref key, out pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.pointerValue != IntPtr.Zero) // VT_LPWSTR
                        {
                            return Marshal.PtrToStringUni(pv.pointerValue) ?? "Аудиоустройство";
                        }
                    }
                    finally
                    {
                        NativeMethods.PropVariantClear(ref pv);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (props != null)
                {
                    Marshal.ReleaseComObject(props);
                }
            }
            return "Аудиоустройство";
        }

        public static bool IsVirtualDeviceName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }
            for (int i = 0; i < VirtualCableKeywords.Length; i++)
            {
                if (name.IndexOf(VirtualCableKeywords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        int IMMNotificationClient.OnDeviceStateChanged(string pwstrDeviceId, int dwNewState)
        {
            if (dwNewState != DeviceStateFlags.Active)
            {
                RaiseDeviceDisconnected(pwstrDeviceId);
            }
            RaiseDevicesChanged();
            return 0;
        }

        int IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId)
        {
            RaiseDevicesChanged();
            return 0;
        }

        int IMMNotificationClient.OnDeviceRemoved(string pwstrDeviceId)
        {
            RaiseDeviceDisconnected(pwstrDeviceId);
            RaiseDevicesChanged();
            return 0;
        }

        int IMMNotificationClient.OnDefaultDeviceChanged(EDataFlow flow, ERole role, string pwstrDefaultDeviceId)
        {
            RaiseDevicesChanged();
            return 0;
        }

        int IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key)
        {
            return 0;
        }

        private void RaiseDevicesChanged()
        {
            if (_disposed)
            {
                return;
            }
            // Coalesce burst MMDevApi notifications (Console/Multimedia/Communications) off the MMDevApi callback thread
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }
                if (_devicesChangedDebounceTimer == null)
                {
                    _devicesChangedDebounceTimer = new Timer(OnDevicesChangedDebounceElapsed, null, 250, Timeout.Infinite);
                }
                else
                {
                    _devicesChangedDebounceTimer.Change(250, Timeout.Infinite);
                }
            }
        }

        private void OnDevicesChangedDebounceElapsed(object state)
        {
            if (_disposed)
            {
                return;
            }
            var handler = DevicesChanged;
            if (handler != null)
            {
                try { handler(this, EventArgs.Empty); } catch { }
            }
        }

        private void RaiseDeviceDisconnected(string deviceId)
        {
            if (_disposed || string.IsNullOrEmpty(deviceId))
            {
                return;
            }
            // Dispatch asynchronously so listeners never call WASAPI Stop()/Release inside MMDevApi locks (deadlock)
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (_disposed)
                {
                    return;
                }
                var handler = DeviceDisconnected;
                if (handler != null)
                {
                    try { handler(this, deviceId); } catch { }
                }
            });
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
                if (_devicesChangedDebounceTimer != null)
                {
                    try { _devicesChangedDebounceTimer.Dispose(); } catch { }
                    _devicesChangedDebounceTimer = null;
                }
                try
                {
                    _enumerator.UnregisterEndpointNotificationCallback(this);
                }
                catch
                {
                }
                try
                {
                    Marshal.ReleaseComObject(_enumerator);
                }
                catch
                {
                }
            }
        }
    }
}
