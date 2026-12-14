using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using SoundDeck.Audio.Wasapi;

namespace SoundDeck.Audio.Decoders
{
    public sealed class MediaFoundationAudioDecoder : IAudioDecoder
    {
        private const int MF_VERSION = 0x00020070;
        private const int MF_SOURCE_READER_FIRST_AUDIO_STREAM = unchecked((int)0xFFFFFFFD);
        private const int MF_SOURCE_READER_ALL_STREAMS = unchecked((int)0xFFFFFFFE);
        private const int MF_SOURCE_READER_MEDIASOURCE = unchecked((int)0xFFFFFFFF);
        private const int MF_SOURCE_READERF_ERROR = 0x00000001;
        private const int MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
        private const int MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED = 0x00000020;

        private static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFAudioFormat_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFAudioFormat_Float = new Guid("00000003-0000-0010-8000-00aa00389b71");
        private static readonly Guid MF_PD_DURATION = new Guid("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

        private static readonly object StartupLock = new object();
        private static volatile bool _mfStarted;

        public bool CanDecode(string filePath)
        {
            string ext = Path.GetExtension(filePath);
            if (string.IsNullOrEmpty(ext))
            {
                return false;
            }
            return ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".aac", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".wma", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".opus", StringComparison.OrdinalIgnoreCase);
        }

        public double ProbeDurationSeconds(string filePath)
        {
            int comHr = NativeMethods.CoInitializeEx(IntPtr.Zero, 0);
            bool comInit = (comHr == 0 || comHr == 1);
            IMFSourceReader reader = null;
            try
            {
                EnsureStarted();
                int hr = MFCreateSourceReaderFromURL(filePath, IntPtr.Zero, out reader);
                if (hr != 0 || reader == null)
                {
                    return 0;
                }
                Guid key = MF_PD_DURATION;
                PROPVARIANT pv;
                hr = reader.GetPresentationAttribute(MF_SOURCE_READER_MEDIASOURCE, ref key, out pv);
                if (hr == 0)
                {
                    try
                    {
                        double sec = 0;
                        if (pv.vt == 21) // VT_UI8
                        {
                            sec = pv.ulongValue / 10000000.0;
                        }
                        else if (pv.vt == 20) // VT_I8 (signed!)
                        {
                            long signedVal = unchecked((long)pv.ulongValue);
                            if (signedVal > 0)
                            {
                                sec = signedVal / 10000000.0;
                            }
                        }
                        // Guard against sentinel/corrupt durations (>100 hours)
                        if (sec > 0 && sec <= 360000.0 && !double.IsNaN(sec) && !double.IsInfinity(sec))
                        {
                            return sec;
                        }
                    }
                    finally
                    {
                        NativeMethods.PropVariantClear(ref pv);
                    }
                }
                return 0;
            }
            finally
            {
                if (reader != null)
                {
                    Marshal.ReleaseComObject(reader);
                }
                if (comInit)
                {
                    NativeMethods.CoUninitialize();
                }
            }
        }

        public DecodedAudioBuffer Decode(string filePath)
        {
            int comHr = NativeMethods.CoInitializeEx(IntPtr.Zero, 0);
            bool comInit = (comHr == 0 || comHr == 1);
            IMFSourceReader reader = null;
            IMFMediaType partialType = null;

            try
            {
                EnsureStarted();
                int hr = MFCreateSourceReaderFromURL(filePath, IntPtr.Zero, out reader);
                Marshal.ThrowExceptionForHR(hr);

                hr = reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);
                Marshal.ThrowExceptionForHR(hr);
                hr = reader.SetStreamSelection(MF_SOURCE_READER_FIRST_AUDIO_STREAM, true);
                Marshal.ThrowExceptionForHR(hr);

                hr = MFCreateMediaType(out partialType);
                Marshal.ThrowExceptionForHR(hr);

                Guid majorKey = MF_MT_MAJOR_TYPE;
                Guid majorAudio = MFMediaType_Audio;
                hr = partialType.SetGUID(ref majorKey, ref majorAudio);
                Marshal.ThrowExceptionForHR(hr);

                Guid subKey = MF_MT_SUBTYPE;
                Guid subFloat = MFAudioFormat_Float;
                hr = partialType.SetGUID(ref subKey, ref subFloat);
                Marshal.ThrowExceptionForHR(hr);

                hr = reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, partialType);
                if (hr != 0)
                {
                    // Fallback to 16-bit PCM for codecs/MFTs that reject IEEE Float output
                    Guid subPcm = MFAudioFormat_PCM;
                    int hr2 = partialType.SetGUID(ref subKey, ref subPcm);
                    Marshal.ThrowExceptionForHR(hr2);
                    hr = reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, partialType);
                    Marshal.ThrowExceptionForHR(hr);
                }

                WasapiWaveFormat fmt = ReadCurrentFormat(reader);

                const int MaxDecodedFloats = 128 * 1024 * 1024; // 512 MB float PCM cap (~22 min stereo 48kHz)
                var chunks = new List<float[]>();
                int totalFloats = 0;
                int consecutiveEmptyTicks = 0;

                while (true)
                {
                    int actualStreamIndex;
                    int streamFlags;
                    long timestamp;
                    IMFSample sample = null;

                    hr = reader.ReadSample(
                        MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                        0,
                        out actualStreamIndex,
                        out streamFlags,
                        out timestamp,
                        out sample);
                    Marshal.ThrowExceptionForHR(hr);

                    if ((streamFlags & MF_SOURCE_READERF_ERROR) != 0)
                    {
                        if (sample != null) Marshal.ReleaseComObject(sample);
                        throw new InvalidDataException("Ошибка декодирования потока Media Foundation.");
                    }

                    if ((streamFlags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                    {
                        fmt = ReadCurrentFormat(reader);
                    }

                    if (sample != null)
                    {
                        consecutiveEmptyTicks = 0;
                        IMFMediaBuffer buffer = null;
                        try
                        {
                            hr = sample.ConvertToContiguousBuffer(out buffer);
                            Marshal.ThrowExceptionForHR(hr);

                            IntPtr dataPtr;
                            int maxLen;
                            int curLen;
                            hr = buffer.Lock(out dataPtr, out maxLen, out curLen);
                            Marshal.ThrowExceptionForHR(hr);
                            try
                            {
                                if (curLen > 0)
                                {
                                    float[] arr = ConvertLockedBufferToFloat(dataPtr, curLen, fmt);
                                    if (arr != null && arr.Length > 0)
                                    {
                                        if ((long)totalFloats + arr.Length > MaxDecodedFloats)
                                        {
                                            throw new InvalidDataException("Аудиофайл слишком длинный для загрузки в память (>512 МБ PCM).");
                                        }
                                        chunks.Add(arr);
                                        totalFloats += arr.Length;
                                    }
                                }
                            }
                            finally
                            {
                                buffer.Unlock();
                            }
                        }
                        finally
                        {
                            if (buffer != null)
                            {
                                Marshal.ReleaseComObject(buffer);
                            }
                            Marshal.ReleaseComObject(sample);
                        }
                    }
                    else if ((streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) == 0)
                    {
                        consecutiveEmptyTicks++;
                        if (consecutiveEmptyTicks > 256)
                        {
                            throw new InvalidDataException("Декодер Media Foundation не вернул аудиоданных (поток повреждён).");
                        }
                    }

                    if ((streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                    {
                        break;
                    }
                }

                var result = new float[totalFloats];
                int offset = 0;
                for (int i = 0; i < chunks.Count; i++)
                {
                    float[] c = chunks[i];
                    Buffer.BlockCopy(c, 0, result, offset * 4, c.Length * 4);
                    offset += c.Length;
                    chunks[i] = null; // allow GC of chunk sooner
                }

                return new DecodedAudioBuffer(result, fmt.SampleRate, fmt.Channels);
            }
            finally
            {
                if (partialType != null)
                {
                    Marshal.ReleaseComObject(partialType);
                }
                if (reader != null)
                {
                    Marshal.ReleaseComObject(reader);
                }
                if (comInit)
                {
                    NativeMethods.CoUninitialize();
                }
            }
        }

        private static WasapiWaveFormat ReadCurrentFormat(IMFSourceReader reader)
        {
            IMFMediaType outputType = null;
            IntPtr waveFormatPtr = IntPtr.Zero;
            try
            {
                int hr = reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, out outputType);
                Marshal.ThrowExceptionForHR(hr);

                int wfSize;
                hr = MFCreateWaveFormatExFromMFMediaType(outputType, out waveFormatPtr, out wfSize, 0);
                Marshal.ThrowExceptionForHR(hr);

                WasapiWaveFormat fmt = WasapiWaveFormat.FromPointer(waveFormatPtr);
                if (fmt.Channels <= 0 || fmt.SampleRate <= 0)
                {
                    throw new InvalidDataException("Некорректные параметры декодируемого аудиопотока.");
                }
                bool supported = (fmt.IsFloat && fmt.BitsPerSample == 32)
                    || (!fmt.IsFloat && (fmt.BitsPerSample == 16 || fmt.BitsPerSample == 24 || fmt.BitsPerSample == 32));
                if (!supported)
                {
                    throw new NotSupportedException(string.Format("Неподдерживаемый формат вывода Media Foundation ({0}-bit, float={1}).", fmt.BitsPerSample, fmt.IsFloat));
                }
                return fmt;
            }
            finally
            {
                if (waveFormatPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(waveFormatPtr);
                }
                if (outputType != null)
                {
                    Marshal.ReleaseComObject(outputType);
                }
            }
        }

        private static float[] ConvertLockedBufferToFloat(IntPtr dataPtr, int curLen, WasapiWaveFormat fmt)
        {
            if (fmt.IsFloat && fmt.BitsPerSample == 32)
            {
                int count = curLen / 4;
                if (count <= 0) return null;
                var arr = new float[count];
                Marshal.Copy(dataPtr, arr, 0, count);
                for (int i = 0; i < count; i++)
                {
                    if (float.IsNaN(arr[i]) || float.IsInfinity(arr[i])) arr[i] = 0f;
                }
                return arr;
            }
            if (!fmt.IsFloat && fmt.BitsPerSample == 16)
            {
                int count = curLen / 2;
                if (count <= 0) return null;
                var pcm16 = new short[count];
                Marshal.Copy(dataPtr, pcm16, 0, count);
                var arr = new float[count];
                for (int i = 0; i < count; i++) arr[i] = pcm16[i] / 32768.0f;
                return arr;
            }
            if (!fmt.IsFloat && fmt.BitsPerSample == 24)
            {
                int count = curLen / 3;
                if (count <= 0) return null;
                var raw = new byte[count * 3];
                Marshal.Copy(dataPtr, raw, 0, raw.Length);
                var arr = new float[count];
                for (int i = 0; i < count; i++)
                {
                    int o = i * 3;
                    int v = raw[o] | (raw[o + 1] << 8) | (raw[o + 2] << 16);
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    arr[i] = v / 8388608.0f;
                }
                return arr;
            }
            if (!fmt.IsFloat && fmt.BitsPerSample == 32)
            {
                int count = curLen / 4;
                if (count <= 0) return null;
                var pcm32 = new int[count];
                Marshal.Copy(dataPtr, pcm32, 0, count);
                var arr = new float[count];
                for (int i = 0; i < count; i++) arr[i] = (float)(pcm32[i] / 2147483648.0);
                return arr;
            }
            return null;
        }

        private static void EnsureStarted()
        {
            if (_mfStarted)
            {
                return;
            }
            lock (StartupLock)
            {
                if (!_mfStarted)
                {
                    int hr = MFStartup(MF_VERSION, 0);
                    Marshal.ThrowExceptionForHR(hr);
                    _mfStarted = true;
                }
            }
        }

        [DllImport("mfplat.dll")]
        private static extern int MFStartup(int version, int dwFlags);

        [DllImport("mfplat.dll")]
        private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

        [DllImport("mfplat.dll")]
        private static extern int MFCreateWaveFormatExFromMFMediaType(
            IMFMediaType pMFType,
            out IntPtr ppWF,
            out int pcbSize,
            uint Flags);

        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
        private static extern int MFCreateSourceReaderFromURL(
            string pwszURL,
            IntPtr pAttributes,
            out IMFSourceReader ppSourceReader);

        [ComImport]
        [Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSourceReader
        {
            [PreserveSig] int GetStreamSelection(int dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
            [PreserveSig] int SetStreamSelection(int dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
            [PreserveSig] int GetNativeMediaType(int dwStreamIndex, int dwMediaTypeIndex, out IMFMediaType ppMediaType);
            [PreserveSig] int GetCurrentMediaType(int dwStreamIndex, out IMFMediaType ppMediaType);
            [PreserveSig] int SetCurrentMediaType(int dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
            [PreserveSig] int SetCurrentPosition(ref Guid guidTimeFormat, ref PROPVARIANT varPosition);
            [PreserveSig] int ReadSample(int dwStreamIndex, int dwControlFlags, out int pdwActualStreamIndex, out int pdwStreamFlags, out long pllTimestamp, out IMFSample ppSample);
            [PreserveSig] int Flush(int dwStreamIndex);
            [PreserveSig] int GetServiceForStream(int dwStreamIndex, ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppvObject);
            [PreserveSig] int GetPresentationAttribute(int dwStreamIndex, ref Guid guidAttribute, out PROPVARIANT pvarAttribute);
        }

        [ComImport]
        [Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaType
        {
            // IMFAttributes (30 methods)
            [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] int Compare(IntPtr pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] out string ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
            [PreserveSig] int DeleteItem(ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IntPtr pDest);

            // IMFMediaType
            [PreserveSig] int GetMajorType(out Guid pguidMajorType);
            [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
            [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
            [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
            [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
        }

        [ComImport]
        [Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSample
        {
            // IMFAttributes (30 methods)
            [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] int Compare(IntPtr pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] out string ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
            [PreserveSig] int DeleteItem(ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IntPtr pDest);

            // IMFSample
            [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
            [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
            [PreserveSig] int GetSampleTime(out long phnsSampleTime);
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
            [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
            [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
            [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
            [PreserveSig] int RemoveAllBuffers();
            [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
            [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
        }

        [ComImport]
        [Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(int cbCurrentLength);
            [PreserveSig] int GetMaxLength(out int pcbMaxLength);
        }
    }
}
