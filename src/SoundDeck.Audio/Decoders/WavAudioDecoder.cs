using System;
using System.IO;
using System.Text;

namespace SoundDeck.Audio.Decoders
{
    public sealed class WavAudioDecoder : IAudioDecoder
    {
        public bool CanDecode(string filePath)
        {
            return string.Equals(Path.GetExtension(filePath), ".wav", StringComparison.OrdinalIgnoreCase);
        }

        public double ProbeDurationSeconds(string filePath)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var br = new BinaryReader(fs, Encoding.ASCII))
            {
                WavHeader header = ParseHeader(br, fs);
                long safeBytes = Math.Min(header.DataLength, Math.Max(0, fs.Length - header.DataOffset));
                if (header.BytesPerSecond <= 0 || safeBytes <= 0)
                {
                    return 0;
                }
                return safeBytes / (double)header.BytesPerSecond;
            }
        }

        public DecodedAudioBuffer Decode(string filePath)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var br = new BinaryReader(fs, Encoding.ASCII))
            {
                WavHeader header = ParseHeader(br, fs);
                if (header.FormatTag != 1 && header.FormatTag != 3)
                {
                    throw new NotSupportedException("Неподдерживаемый кодек WAV (требуется PCM или IEEE Float).");
                }
                if (header.DataLength <= 0 || header.Channels <= 0 || header.SampleRate <= 0)
                {
                    throw new InvalidDataException("WAV-файл не содержит аудиоданных.");
                }

                // Validate bit depth BEFORE allocating output buffer
                bool validBits = (header.FormatTag == 3)
                    ? (header.BitsPerSample == 32 || header.BitsPerSample == 64)
                    : (header.BitsPerSample == 8 || header.BitsPerSample == 16 || header.BitsPerSample == 24 || header.BitsPerSample == 32);
                if (!validBits)
                {
                    throw new NotSupportedException("Неподдерживаемая разрядность WAV: " + header.BitsPerSample);
                }

                fs.Position = header.DataOffset;
                long safeBytes = Math.Min(header.DataLength, Math.Max(0, fs.Length - header.DataOffset));
                int bytesPerSample = header.BitsPerSample / 8;
                long totalSamples = safeBytes / bytesPerSample;
                const long MaxDecodedFloats = 128L * 1024L * 1024L; // 512 MB decoded float PCM cap
                if (totalSamples > MaxDecodedFloats)
                {
                    throw new InvalidDataException("WAV-файл превышает максимальный допустимый размер в памяти (512 МБ PCM).");
                }
                if (totalSamples <= 0)
                {
                    throw new InvalidDataException("WAV-файл не содержит аудиоданных.");
                }

                float[] samples = new float[totalSamples];
                // Stream-decode in 64 KB chunks so peak memory is only 1x float[] instead of raw + float[]
                int chunkBytes = (65536 / bytesPerSample) * bytesPerSample;
                byte[] chunk = new byte[chunkBytes];
                long remainingBytes = totalSamples * bytesPerSample;
                int outIndex = 0;

                while (remainingBytes > 0)
                {
                    int toRead = (int)Math.Min(chunkBytes, remainingBytes);
                    int bytesRead = fs.Read(chunk, 0, toRead);
                    if (bytesRead <= 0)
                    {
                        break;
                    }
                    int count = bytesRead / bytesPerSample;
                    if (count <= 0)
                    {
                        break;
                    }
                    if (header.FormatTag == 3)
                    {
                        if (header.BitsPerSample == 32)
                        {
                            Buffer.BlockCopy(chunk, 0, samples, outIndex * 4, count * 4);
                            for (int i = 0; i < count; i++)
                            {
                                float v = samples[outIndex + i];
                                if (float.IsNaN(v) || float.IsInfinity(v)) samples[outIndex + i] = 0f;
                            }
                        }
                        else
                        {
                            for (int i = 0; i < count; i++)
                            {
                                float v = (float)BitConverter.ToDouble(chunk, i * 8);
                                samples[outIndex + i] = (float.IsNaN(v) || float.IsInfinity(v)) ? 0f : v;
                            }
                        }
                    }
                    else
                    {
                        switch (header.BitsPerSample)
                        {
                            case 8:
                                for (int i = 0; i < count; i++)
                                {
                                    samples[outIndex + i] = (chunk[i] - 128) / 128.0f;
                                }
                                break;
                            case 16:
                                for (int i = 0; i < count; i++)
                                {
                                    samples[outIndex + i] = BitConverter.ToInt16(chunk, i * 2) / 32768.0f;
                                }
                                break;
                            case 24:
                                for (int i = 0; i < count; i++)
                                {
                                    int o = i * 3;
                                    int v = chunk[o] | (chunk[o + 1] << 8) | (chunk[o + 2] << 16);
                                    if ((v & 0x800000) != 0)
                                    {
                                        v |= unchecked((int)0xFF000000);
                                    }
                                    samples[outIndex + i] = v / 8388608.0f;
                                }
                                break;
                            case 32:
                                for (int i = 0; i < count; i++)
                                {
                                    samples[outIndex + i] = (float)(BitConverter.ToInt32(chunk, i * 4) / 2147483648.0);
                                }
                                break;
                        }
                    }

                    outIndex += count;
                    remainingBytes -= count * bytesPerSample;
                }

                if (outIndex < samples.Length)
                {
                    Array.Resize(ref samples, outIndex);
                }

                return new DecodedAudioBuffer(samples, header.SampleRate, header.Channels);
            }
        }

        private struct WavHeader
        {
            public ushort FormatTag;
            public int Channels;
            public int SampleRate;
            public int BytesPerSecond;
            public int BitsPerSample;
            public long DataOffset;
            public long DataLength;
        }

        private static WavHeader ParseHeader(BinaryReader br, FileStream fs)
        {
            if (fs.Length < 12)
            {
                throw new InvalidDataException("Файл слишком мал для WAV.");
            }
            string riff = new string(br.ReadChars(4));
            br.ReadUInt32(); // file size
            string wave = new string(br.ReadChars(4));
            if (riff != "RIFF" || wave != "WAVE")
            {
                throw new InvalidDataException("Некорректный заголовок RIFF/WAVE.");
            }

            var header = new WavHeader();
            bool foundFmt = false;
            bool foundData = false;

            while (fs.Position + 8 <= fs.Length)
            {
                string chunkId = new string(br.ReadChars(4));
                uint chunkSize = br.ReadUInt32();
                long chunkStart = fs.Position;

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16 || chunkStart + 16 > fs.Length)
                    {
                        throw new InvalidDataException("Секция fmt WAV повреждена или усечена.");
                    }
                    ushort tag = br.ReadUInt16();
                    ushort ch = br.ReadUInt16();
                    uint sr = br.ReadUInt32();
                    uint avgBytes = br.ReadUInt32();
                    br.ReadUInt16(); // block align
                    ushort bps = br.ReadUInt16();

                    if (tag == 0xFFFE && chunkSize >= 40 && chunkStart + 40 <= fs.Length)
                    {
                        br.ReadUInt16(); // cbSize
                        br.ReadUInt16(); // validBits
                        br.ReadUInt32(); // channelMask
                        byte[] subGuid = br.ReadBytes(16);
                        if (subGuid.Length == 16)
                        {
                            var guid = new Guid(subGuid);
                            if (guid == Wasapi.WasapiGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT)
                            {
                                tag = 3;
                            }
                            else if (guid == Wasapi.WasapiGuids.KSDATAFORMAT_SUBTYPE_PCM)
                            {
                                tag = 1;
                            }
                        }
                    }

                    header.FormatTag = tag;
                    header.Channels = ch;
                    header.SampleRate = (int)sr;
                    header.BytesPerSecond = (int)avgBytes;
                    header.BitsPerSample = bps;
                    foundFmt = true;
                }
                else if (chunkId == "data")
                {
                    header.DataOffset = chunkStart;
                    header.DataLength = chunkSize;
                    foundData = true;
                }

                if (foundFmt && foundData)
                {
                    break;
                }

                long nextPos = chunkStart + chunkSize + (chunkSize % 2);
                if (nextPos > fs.Length)
                {
                    break;
                }
                fs.Position = nextPos;
            }

            if (!foundFmt || !foundData)
            {
                throw new InvalidDataException("В WAV отсутствуют секции fmt или data.");
            }
            return header;
        }
    }
}
