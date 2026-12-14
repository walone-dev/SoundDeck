using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SoundDeck.Audio.Decoders
{
    /// <summary>
    /// Pure C# Ogg container and Vorbis I audio decoder (RFC 3533 + Xiph Vorbis I specification).
    /// Automatically falls back to Media Foundation if an .ogg stream carries Opus packets.
    /// </summary>
    public sealed class OggVorbisDecoder : IAudioDecoder
    {
        private static readonly float[] Floor1FromDbLookup = new float[256]
        {
            1.0649863e-07f, 1.1341951e-07f, 1.2079015e-07f, 1.2863978e-07f,
            1.3699951e-07f, 1.4590251e-07f, 1.5538408e-07f, 1.6548181e-07f,
            1.7623575e-07f, 1.8768855e-07f, 1.9988561e-07f, 2.1287530e-07f,
            2.2670913e-07f, 2.4144197e-07f, 2.5713223e-07f, 2.7384213e-07f,
            2.9163793e-07f, 3.1059021e-07f, 3.3077411e-07f, 3.5226968e-07f,
            3.7516214e-07f, 3.9954229e-07f, 4.2550680e-07f, 4.5315863e-07f,
            4.8260743e-07f, 5.1396998e-07f, 5.4737065e-07f, 5.8294187e-07f,
            6.2082472e-07f, 6.6116941e-07f, 7.0413592e-07f, 7.4989464e-07f,
            7.9862701e-07f, 8.5052630e-07f, 9.0579828e-07f, 9.6466216e-07f,
            1.0273513e-06f, 1.0941144e-06f, 1.1652161e-06f, 1.2409384e-06f,
            1.3215816e-06f, 1.4074654e-06f, 1.4989305e-06f, 1.5963394e-06f,
            1.7000785e-06f, 1.8105592e-06f, 1.9282195e-06f, 2.0535261e-06f,
            2.1869758e-06f, 2.3290978e-06f, 2.4804557e-06f, 2.6416497e-06f,
            2.8133190e-06f, 2.9961443e-06f, 3.1908506e-06f, 3.3982101e-06f,
            3.6190449e-06f, 3.8542308e-06f, 4.1047004e-06f, 4.3714470e-06f,
            4.6555282e-06f, 4.9580707e-06f, 5.2802740e-06f, 5.6234160e-06f,
            5.9888572e-06f, 6.3780469e-06f, 6.7925283e-06f, 7.2339451e-06f,
            7.7040476e-06f, 8.2047000e-06f, 8.7378876e-06f, 9.3057248e-06f,
            9.9104632e-06f, 1.0554501e-05f, 1.1240392e-05f, 1.1970856e-05f,
            1.2748789e-05f, 1.3577278e-05f, 1.4459606e-05f, 1.5399272e-05f,
            1.6400004e-05f, 1.7465768e-05f, 1.8600792e-05f, 1.9809576e-05f,
            2.1096914e-05f, 2.2467911e-05f, 2.3928002e-05f, 2.5482978e-05f,
            2.7139006e-05f, 2.8902651e-05f, 3.0780908e-05f, 3.2781225e-05f,
            3.4911534e-05f, 3.7180282e-05f, 3.9596466e-05f, 4.2169667e-05f,
            4.4910090e-05f, 4.7828601e-05f, 5.0936773e-05f, 5.4246931e-05f,
            5.7772202e-05f, 6.1526565e-05f, 6.5524908e-05f, 6.9783085e-05f,
            7.4317983e-05f, 7.9147585e-05f, 8.4291040e-05f, 8.9768747e-05f,
            9.5602426e-05f, 0.00010181521f, 0.00010843174f, 0.00011547824f,
            0.00012298267f, 0.00013097477f, 0.00013948625f, 0.00014855085f,
            0.00015820453f, 0.00016848555f, 0.00017943469f, 0.00019109536f,
            0.00020351382f, 0.00021673929f, 0.00023082423f, 0.00024582449f,
            0.00026179955f, 0.00027881276f, 0.00029693158f, 0.00031622787f,
            0.00033677814f, 0.00035866388f, 0.00038197188f, 0.00040679456f,
            0.00043323036f, 0.00046138411f, 0.00049136745f, 0.00052329927f,
            0.00055730621f, 0.00059352311f, 0.00063209358f, 0.00067317058f,
            0.00071691700f, 0.00076350630f, 0.00081312324f, 0.00086596457f,
            0.00092223983f, 0.00098217216f, 0.0010459992f, 0.0011139742f,
            0.0011863665f, 0.0012634633f, 0.0013455702f, 0.0014330129f,
            0.0015261382f, 0.0016253153f, 0.0017309374f, 0.0018434235f,
            0.0019632195f, 0.0020908006f, 0.0022266726f, 0.0023713743f,
            0.0025254795f, 0.0026895994f, 0.0028643847f, 0.0030505286f,
            0.0032487691f, 0.0034598925f, 0.0036847358f, 0.0039241906f,
            0.0041792066f, 0.0044507950f, 0.0047400328f, 0.0050480668f,
            0.0053761186f, 0.0057254891f, 0.0060975636f, 0.0064938176f,
            0.0069158225f, 0.0073652516f, 0.0078438871f, 0.0083536271f,
            0.0088964928f, 0.009474637f, 0.010090352f, 0.010746080f,
            0.011444421f, 0.012188144f, 0.012980198f, 0.013823725f,
            0.014722068f, 0.015678791f, 0.016697687f, 0.017782797f,
            0.018938423f, 0.020169149f, 0.021479854f, 0.022875735f,
            0.024362330f, 0.025945531f, 0.027631618f, 0.029427276f,
            0.031339626f, 0.033376252f, 0.035545228f, 0.037855157f,
            0.040315199f, 0.042935108f, 0.045725273f, 0.048696758f,
            0.051861348f, 0.055231591f, 0.058820850f, 0.062643361f,
            0.066714279f, 0.071049749f, 0.075666962f, 0.080584227f,
            0.085821044f, 0.091398179f, 0.097337747f, 0.10366330f,
            0.11039993f, 0.11757434f, 0.12521498f, 0.13335215f,
            0.14201813f, 0.15124727f, 0.16107617f, 0.17154380f,
            0.18269168f, 0.19456402f, 0.20720788f, 0.22067342f,
            0.23501402f, 0.25028656f, 0.26655159f, 0.28387361f,
            0.30232132f, 0.32196786f, 0.34289114f, 0.36517414f,
            0.38890521f, 0.41417847f, 0.44109412f, 0.46975890f,
            0.50028648f, 0.53279791f, 0.56742212f, 0.60429640f,
            0.64356699f, 0.68538959f, 0.72993007f, 0.77736504f,
            0.82788260f, 0.88168307f, 0.9389798f, 1.0f
        };

        public bool CanDecode(string filePath)
        {
            return string.Equals(Path.GetExtension(filePath), ".ogg", StringComparison.OrdinalIgnoreCase);
        }

        public double ProbeDurationSeconds(string filePath)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < 58)
                {
                    return 0;
                }
                List<OggPacket> firstPackets = ReadFirstPackets(fs, 1);
                if (firstPackets.Count == 0)
                {
                    return 0;
                }
                byte[] pkt = firstPackets[0].Data;
                if (pkt.Length >= 8 && Encoding.ASCII.GetString(pkt, 0, 8) == "OpusHead")
                {
                    ulong lastGranule = FindLastGranulePosition(fs);
                    return lastGranule > 0 ? lastGranule / 48000.0 : 0;
                }
                if (pkt.Length >= 30 && pkt[0] == 1 && Encoding.ASCII.GetString(pkt, 1, 6) == "vorbis")
                {
                    int sampleRate = BitConverter.ToInt32(pkt, 12);
                    ulong lastGranule = FindLastGranulePosition(fs);
                    if (sampleRate > 0 && lastGranule > 0)
                    {
                        return lastGranule / (double)sampleRate;
                    }
                }
                return 0;
            }
        }

        public DecodedAudioBuffer Decode(string filePath)
        {
            byte[] allBytes = File.ReadAllBytes(filePath);
            List<OggPacket> packets = ReadAllPackets(allBytes);
            if (packets.Count < 3)
            {
                throw new InvalidDataException("Файл OGG содержит недостаточно пакетов.");
            }

            if (packets[0].Data.Length >= 8 && Encoding.ASCII.GetString(packets[0].Data, 0, 8) == "OpusHead")
            {
                var mf = new MediaFoundationAudioDecoder();
                return mf.Decode(filePath);
            }

            var decoder = new VorbisStreamDecoder();
            return decoder.DecodePackets(packets);
        }

        /// <summary>
        /// Fast O(N log N) Vorbis inverse MDCT:
        /// y[m] = sum_{k=0}^{N/2 - 1} X[k] * cos((2*pi/N) * (m + 0.5 + N/4) * (k + 0.5))
        /// </summary>
        public static void ComputeImdct(float[] spectrum, float[] output, int n)
        {
            int half = n >> 1;
            int quarter = n >> 2;
            if (quarter <= 0 || (n & (n - 1)) != 0)
            {
                throw new ArgumentException("IMDCT size must be a power of two >= 4.", "n");
            }

            // Use direct O(N^2) only for tiny block sizes, and O(N log N) FFT-based IMDCT for normal sizes
            double[] re = new double[quarter];
            double[] im = new double[quarter];
            double angleBase = Math.PI / half;

            for (int j = 0; j < quarter; j++)
            {
                double a = spectrum[2 * j];
                double b = spectrum[half - 1 - 2 * j];
                double theta = angleBase * (j + 0.25);
                double c = Math.Cos(theta);
                double s = Math.Sin(theta);
                // (a + i*b) * (c - i*s)
                re[j] = a * c + b * s;
                im[j] = b * c - a * s;
            }

            Radix2Fft(re, im, quarter);

            double[] z = new double[half];
            for (int p = 0; p < quarter; p++)
            {
                double theta = angleBase * p;
                double c = Math.Cos(theta);
                double s = Math.Sin(theta);
                double sr = re[p] * c + im[p] * s;
                double si = im[p] * c - re[p] * s;
                z[2 * p] = sr;
                z[half - 1 - 2 * p] = -si;
            }

            for (int m = 0; m < quarter; m++)
            {
                output[m] = (float)z[quarter + m];
                output[3 * quarter + m] = (float)(-z[m]);
            }
            for (int m = quarter; m < 3 * quarter; m++)
            {
                output[m] = (float)(-z[3 * quarter - 1 - m]);
            }
        }

        private static void Radix2Fft(double[] re, double[] im, int n)
        {
            // Bit-reversal permutation
            int j = 0;
            for (int i = 0; i < n; i++)
            {
                if (i < j)
                {
                    double tr = re[i]; re[i] = re[j]; re[j] = tr;
                    double ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
                int bit = n >> 1;
                while (bit > 0 && (j & bit) != 0)
                {
                    j ^= bit;
                    bit >>= 1;
                }
                j |= bit;
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                double wLenRe = Math.Cos(ang);
                double wLenIm = Math.Sin(ang);
                int halfLen = len >> 1;

                for (int i = 0; i < n; i += len)
                {
                    double wRe = 1.0;
                    double wIm = 0.0;
                    for (int k = 0; k < halfLen; k++)
                    {
                        int uIdx = i + k;
                        int vIdx = uIdx + halfLen;
                        double vRe = re[vIdx] * wRe - im[vIdx] * wIm;
                        double vIm = re[vIdx] * wIm + im[vIdx] * wRe;

                        re[vIdx] = re[uIdx] - vRe;
                        im[vIdx] = im[uIdx] - vIm;
                        re[uIdx] += vRe;
                        im[uIdx] += vIm;

                        double nextWRe = wRe * wLenRe - wIm * wLenIm;
                        wIm = wRe * wLenIm + wIm * wLenRe;
                        wRe = nextWRe;
                    }
                }
            }
        }

        private struct OggPacket
        {
            public byte[] Data;
            public long GranulePosition;
        }

        private static List<OggPacket> ReadFirstPackets(Stream fs, int maxPackets)
        {
            int len = (int)Math.Min(65536L, fs.Length);
            byte[] buf = new byte[len];
            int read = fs.Read(buf, 0, buf.Length);
            if (read < buf.Length)
            {
                Array.Resize(ref buf, read);
            }
            return ReadAllPackets(buf, maxPackets);
        }

        private static ulong FindLastGranulePosition(Stream fs)
        {
            long scanLen = Math.Min(65536, fs.Length);
            fs.Position = fs.Length - scanLen;
            byte[] tail = new byte[scanLen];
            int read = fs.Read(tail, 0, tail.Length);
            for (int i = read - 27; i >= 0; i--)
            {
                if (tail[i] == 'O' && tail[i + 1] == 'g' && tail[i + 2] == 'g' && tail[i + 3] == 'S' && tail[i + 4] == 0)
                {
                    ulong gran = BitConverter.ToUInt64(tail, i + 6);
                    if (gran != ulong.MaxValue)
                    {
                        return gran;
                    }
                }
            }
            return 0;
        }

        private static List<OggPacket> ReadAllPackets(byte[] data, int maxPackets = int.MaxValue)
        {
            var packets = new List<OggPacket>();
            var currentPacket = new MemoryStream();
            int? targetSerial = null;
            int pos = 0;

            while (pos + 27 <= data.Length && packets.Count < maxPackets)
            {
                if (data[pos] != 'O' || data[pos + 1] != 'g' || data[pos + 2] != 'g' || data[pos + 3] != 'S' || data[pos + 4] != 0)
                {
                    pos++;
                    continue;
                }

                byte headerType = data[pos + 5];
                long granule = BitConverter.ToInt64(data, pos + 6);
                int serial = BitConverter.ToInt32(data, pos + 14);
                int pageSegments = data[pos + 26];
                if (pos + 27 + pageSegments > data.Length)
                {
                    break;
                }

                if (!targetSerial.HasValue)
                {
                    targetSerial = serial;
                }

                int segTablePos = pos + 27;
                int payloadPos = segTablePos + pageSegments;
                int totalPayload = 0;
                for (int s = 0; s < pageSegments; s++)
                {
                    totalPayload += data[segTablePos + s];
                }
                if (payloadPos + totalPayload > data.Length)
                {
                    break;
                }

                if (serial == targetSerial.Value)
                {
                    // If this page is NOT a continuation of a packet, discard any incomplete trailing fragment
                    if ((headerType & 0x01) == 0 && currentPacket.Length > 0)
                    {
                        currentPacket.SetLength(0);
                    }
                    int cur = payloadPos;
                    for (int s = 0; s < pageSegments; s++)
                    {
                        int segLen = data[segTablePos + s];
                        if (segLen > 0)
                        {
                            currentPacket.Write(data, cur, segLen);
                            cur += segLen;
                        }
                        if (segLen < 255)
                        {
                            packets.Add(new OggPacket
                            {
                                Data = currentPacket.ToArray(),
                                GranulePosition = granule
                            });
                            currentPacket.SetLength(0);
                            if (packets.Count >= maxPackets)
                            {
                                break;
                            }
                        }
                    }
                    // Stop after EOS page of the first logical bitstream (avoid feeding chained headers into decoder)
                    if ((headerType & 0x04) != 0)
                    {
                        break;
                    }
                }

                pos = payloadPos + totalPayload;
            }
            return packets;
        }

        private sealed class LsbBitReader
        {
            private readonly byte[] _data;
            private int _bytePos;
            private int _bitPos;

            public LsbBitReader(byte[] data)
            {
                _data = data;
            }

            public bool IsEof
            {
                get { return _bytePos >= _data.Length; }
            }

            public int ReadBit()
            {
                if (_bytePos >= _data.Length)
                {
                    return 0;
                }
                int bit = (_data[_bytePos] >> _bitPos) & 1;
                _bitPos++;
                if (_bitPos == 8)
                {
                    _bitPos = 0;
                    _bytePos++;
                }
                return bit;
            }

            public uint ReadBits(int count)
            {
                uint val = 0;
                for (int i = 0; i < count; i++)
                {
                    if (_bytePos >= _data.Length)
                    {
                        return val;
                    }
                    int bit = (_data[_bytePos] >> _bitPos) & 1;
                    val |= (uint)(bit << i);
                    _bitPos++;
                    if (_bitPos == 8)
                    {
                        _bitPos = 0;
                        _bytePos++;
                    }
                }
                return val;
            }

            public int ReadSignedInt(int count)
            {
                return unchecked((int)ReadBits(count));
            }
        }

        private sealed class VorbisCodebook
        {
            public int Dimensions;
            public int Entries;
            public float[] ValueVectors;
            private int[] _left;
            private int[] _right;
            private int[] _symbol;
            private int _nodeCount;

            public static VorbisCodebook Read(LsbBitReader br)
            {
                uint sync = br.ReadBits(24);
                if (sync != 0x564342)
                {
                    throw new InvalidDataException("Повреждённый маркер кодовой книги Vorbis.");
                }

                var cb = new VorbisCodebook();
                cb.Dimensions = (int)br.ReadBits(16);
                cb.Entries = (int)br.ReadBits(24);
                if (cb.Entries <= 0 || cb.Entries > (1 << 20) || cb.Dimensions < 0 || cb.Dimensions > 65535)
                {
                    throw new InvalidDataException("Некорректные размеры кодовой книги Vorbis.");
                }

                int[] lengths = new int[cb.Entries];
                bool ordered = br.ReadBit() == 1;
                if (!ordered)
                {
                    bool sparse = br.ReadBit() == 1;
                    for (int i = 0; i < cb.Entries; i++)
                    {
                        if (br.IsEof)
                        {
                            throw new InvalidDataException("Неожиданный конец кодовой книги Vorbis.");
                        }
                        if (sparse)
                        {
                            if (br.ReadBit() == 1)
                            {
                                lengths[i] = (int)br.ReadBits(5) + 1;
                            }
                            else
                            {
                                lengths[i] = 0;
                            }
                        }
                        else
                        {
                            lengths[i] = (int)br.ReadBits(5) + 1;
                        }
                    }
                }
                else
                {
                    int currentEntry = 0;
                    int currentLength = (int)br.ReadBits(5) + 1;
                    while (currentEntry < cb.Entries)
                    {
                        if (br.IsEof || currentLength > 32)
                        {
                            throw new InvalidDataException("Повреждённая упорядоченная кодовая книга Vorbis.");
                        }
                        int bits = ILog(cb.Entries - currentEntry);
                        int number = (int)br.ReadBits(bits);
                        if (number == 0 && br.IsEof)
                        {
                            throw new InvalidDataException("Обрыв данных в кодовой книге Vorbis.");
                        }
                        for (int k = 0; k < number && currentEntry < cb.Entries; k++)
                        {
                            lengths[currentEntry++] = currentLength;
                        }
                        currentLength++;
                    }
                }

                cb.BuildHuffmanTree(lengths);

                int lookupType = (int)br.ReadBits(4);
                if (lookupType == 1 || lookupType == 2)
                {
                    float minVal = Float32Unpack(br.ReadBits(32));
                    float deltaVal = Float32Unpack(br.ReadBits(32));
                    int valueBits = (int)br.ReadBits(4) + 1;
                    bool seqP = br.ReadBit() == 1;

                    if (cb.Dimensions <= 0)
                    {
                        throw new InvalidDataException("Нулевая размерность VQ кодовой книги Vorbis.");
                    }
                    long totalVecLen = (long)cb.Entries * cb.Dimensions;
                    if (totalVecLen <= 0 || totalVecLen > 32L * 1024 * 1024)
                    {
                        throw new InvalidDataException("Слишком большая таблица VQ кодовой книги Vorbis.");
                    }

                    int lookupValues = lookupType == 1
                        ? Lookup1Values(cb.Entries, cb.Dimensions)
                        : (int)totalVecLen;
                    if (lookupValues <= 0)
                    {
                        throw new InvalidDataException("Некорректный размер таблицы lookup Vorbis.");
                    }

                    uint[] multiplicands = new uint[lookupValues];
                    for (int i = 0; i < lookupValues; i++)
                    {
                        if (br.IsEof)
                        {
                            throw new InvalidDataException("Неожиданный конец кодовой книги Vorbis (multiplicands).");
                        }
                        multiplicands[i] = br.ReadBits(valueBits);
                    }

                    cb.ValueVectors = new float[totalVecLen];
                    for (int e = 0; e < cb.Entries; e++)
                    {
                        if (lengths[e] == 0)
                        {
                            continue;
                        }
                        float last = 0f;
                        int baseOff = e * cb.Dimensions;
                        if (lookupType == 1)
                        {
                            int indexDivisor = 1;
                            for (int d = 0; d < cb.Dimensions; d++)
                            {
                                int off = (e / indexDivisor) % lookupValues;
                                float val = multiplicands[off] * deltaVal + minVal + last;
                                cb.ValueVectors[baseOff + d] = val;
                                if (seqP) last = val;
                                indexDivisor *= lookupValues;
                            }
                        }
                        else
                        {
                            int off = e * cb.Dimensions;
                            for (int d = 0; d < cb.Dimensions; d++)
                            {
                                float val = multiplicands[off + d] * deltaVal + minVal + last;
                                cb.ValueVectors[baseOff + d] = val;
                                if (seqP) last = val;
                            }
                        }
                    }
                }
                else if (lookupType != 0)
                {
                    throw new InvalidDataException("Неподдерживаемый lookupType кодовой книги Vorbis: " + lookupType);
                }

                return cb;
            }

            public int DecodeScalar(LsbBitReader br)
            {
                if (_nodeCount == 0)
                {
                    return 0;
                }
                int node = 0;
                while (_symbol[node] < 0)
                {
                    if (br.IsEof)
                    {
                        return -1;
                    }
                    int bit = br.ReadBit();
                    node = bit == 0 ? _left[node] : _right[node];
                    if (node < 0)
                    {
                        return -1;
                    }
                }
                return _symbol[node];
            }

            private void BuildHuffmanTree(int[] lengths)
            {
                int maxNodes = Math.Max(4, Entries * 4 + 64);
                _left = new int[maxNodes];
                _right = new int[maxNodes];
                _symbol = new int[maxNodes];
                bool[] full = new bool[maxNodes];
                for (int i = 0; i < maxNodes; i++)
                {
                    _left[i] = -1;
                    _right[i] = -1;
                    _symbol[i] = -1;
                }
                _nodeCount = 1;

                int usedCount = 0;
                for (int i = 0; i < Entries; i++)
                {
                    if (lengths[i] > 0)
                    {
                        usedCount++;
                    }
                }

                if (usedCount == 0)
                {
                    _symbol[0] = 0;
                    return;
                }

                for (int i = 0; i < Entries; i++)
                {
                    int len = lengths[i];
                    if (len <= 0)
                    {
                        continue;
                    }
                    if (len > 32)
                    {
                        throw new InvalidDataException("Недопустимая длина кода Хаффмана Vorbis.");
                    }
                    if (!InsertSymbol(0, 0, len, i, ref maxNodes, ref full))
                    {
                        throw new InvalidDataException("Переполнение дерева Хаффмана Vorbis.");
                    }
                }
            }

            private bool InsertSymbol(int node, int depth, int targetDepth, int sym, ref int capacity, ref bool[] full)
            {
                if (full[node])
                {
                    return false;
                }
                if (depth == targetDepth)
                {
                    if (_left[node] >= 0 || _right[node] >= 0 || _symbol[node] >= 0)
                    {
                        return false;
                    }
                    _symbol[node] = sym;
                    full[node] = true;
                    return true;
                }
                if (_symbol[node] >= 0)
                {
                    return false;
                }

                if (_left[node] < 0)
                {
                    EnsureCapacity(ref capacity, ref full);
                    _left[node] = _nodeCount++;
                }
                if (InsertSymbol(_left[node], depth + 1, targetDepth, sym, ref capacity, ref full))
                {
                    full[node] = _left[node] >= 0 && full[_left[node]] && _right[node] >= 0 && full[_right[node]];
                    return true;
                }

                if (_right[node] < 0)
                {
                    EnsureCapacity(ref capacity, ref full);
                    _right[node] = _nodeCount++;
                }
                if (InsertSymbol(_right[node], depth + 1, targetDepth, sym, ref capacity, ref full))
                {
                    full[node] = _left[node] >= 0 && full[_left[node]] && _right[node] >= 0 && full[_right[node]];
                    return true;
                }

                return false;
            }

            private void EnsureCapacity(ref int capacity, ref bool[] full)
            {
                if (_nodeCount < capacity)
                {
                    return;
                }
                int nextCap = capacity * 2;
                int oldCap = capacity;
                Array.Resize(ref _left, nextCap);
                Array.Resize(ref _right, nextCap);
                Array.Resize(ref _symbol, nextCap);
                Array.Resize(ref full, nextCap);
                for (int i = oldCap; i < nextCap; i++)
                {
                    _left[i] = -1;
                    _right[i] = -1;
                    _symbol[i] = -1;
                }
                capacity = nextCap;
            }
        }

        private sealed class FloorDecodeData
        {
            public int[] Floor1Y;
            public float[] Floor0Lsp;
            public uint Floor0Amp;
        }

        private sealed class VorbisFloor
        {
            public int Type;
            // Floor 0 fields
            public int Order;
            public int Rate;
            public int BarkMapSize;
            public int AmpBits;
            public int AmpDb;
            public int[] Books0;
            // Floor 1 fields
            public int Partitions;
            public int[] PartitionClassList;
            public int[] ClassDimensions;
            public int[] ClassSubclasses;
            public int[] ClassMasterbooks;
            public int[][] SubclassBooks;
            public int Multiplier;
            public int[] XList;
            public int[] SortedIndices;

            public static VorbisFloor Read(LsbBitReader br)
            {
                var f = new VorbisFloor();
                f.Type = (int)br.ReadBits(16);
                if (f.Type == 0)
                {
                    f.Order = (int)br.ReadBits(8);
                    f.Rate = (int)br.ReadBits(16);
                    f.BarkMapSize = (int)br.ReadBits(16);
                    f.AmpBits = (int)br.ReadBits(6);
                    f.AmpDb = (int)br.ReadBits(8);
                    int numBooks = (int)br.ReadBits(4) + 1;
                    if (f.Order <= 0 || f.Rate <= 0 || f.BarkMapSize <= 0 || f.AmpBits <= 0)
                    {
                        throw new InvalidDataException("Некорректные параметры Floor0 Vorbis.");
                    }
                    f.Books0 = new int[numBooks];
                    for (int i = 0; i < numBooks; i++)
                    {
                        f.Books0[i] = (int)br.ReadBits(8);
                    }
                    return f;
                }
                if (f.Type == 1)
                {
                    f.Partitions = (int)br.ReadBits(5);
                    f.PartitionClassList = new int[f.Partitions];
                    int maxClass = -1;
                    for (int i = 0; i < f.Partitions; i++)
                    {
                        int c = (int)br.ReadBits(4);
                        f.PartitionClassList[i] = c;
                        if (c > maxClass) maxClass = c;
                    }
                    int classCount = maxClass + 1;
                    f.ClassDimensions = new int[classCount];
                    f.ClassSubclasses = new int[classCount];
                    f.ClassMasterbooks = new int[classCount];
                    f.SubclassBooks = new int[classCount][];

                    for (int c = 0; c < classCount; c++)
                    {
                        f.ClassDimensions[c] = (int)br.ReadBits(3) + 1;
                        int sub = (int)br.ReadBits(2);
                        f.ClassSubclasses[c] = sub;
                        if (sub > 0)
                        {
                            f.ClassMasterbooks[c] = (int)br.ReadBits(8);
                        }
                        int subCount = 1 << sub;
                        f.SubclassBooks[c] = new int[subCount];
                        for (int s = 0; s < subCount; s++)
                        {
                            f.SubclassBooks[c][s] = (int)br.ReadBits(8) - 1;
                        }
                    }

                    f.Multiplier = (int)br.ReadBits(2) + 1;
                    int rangeBits = (int)br.ReadBits(4);
                    if (rangeBits <= 0)
                    {
                        throw new InvalidDataException("Некорректный rangeBits в Floor1 Vorbis.");
                    }
                    var xList = new List<int> { 0, 1 << rangeBits };
                    var seenX = new HashSet<int> { 0, 1 << rangeBits };
                    for (int i = 0; i < f.Partitions; i++)
                    {
                        int cls = f.PartitionClassList[i];
                        for (int j = 0; j < f.ClassDimensions[cls]; j++)
                        {
                            int xVal = (int)br.ReadBits(rangeBits);
                            if (xList.Count >= 65 || !seenX.Add(xVal))
                            {
                                throw new InvalidDataException("Некорректный или дублирующийся XList в Floor1 Vorbis.");
                            }
                            xList.Add(xVal);
                        }
                    }
                    f.XList = xList.ToArray();
                    f.SortedIndices = new int[f.XList.Length];
                    for (int i = 0; i < f.SortedIndices.Length; i++) f.SortedIndices[i] = i;
                    Array.Sort(f.SortedIndices, (a, b) => f.XList[a].CompareTo(f.XList[b]));
                    return f;
                }
                throw new InvalidDataException("Неподдерживаемый тип Floor Vorbis: " + f.Type);
            }

            public FloorDecodeData DecodePacket(LsbBitReader br, VorbisCodebook[] codebooks)
            {
                if (Type == 0)
                {
                    uint amp = br.ReadBits(AmpBits);
                    if (amp == 0) return null;
                    int bookIdx = (int)br.ReadBits(ILog(Books0.Length));
                    if (bookIdx < 0 || bookIdx >= Books0.Length) return null;
                    int cbId = Books0[bookIdx];
                    if (cbId < 0 || cbId >= codebooks.Length) return null;
                    VorbisCodebook cb = codebooks[cbId];
                    if (cb == null || cb.ValueVectors == null || cb.Dimensions <= 0) return null;
                    var coeffs = new float[Order];
                    int read = 0;
                    float last = 0f;
                    while (read < Order)
                    {
                        int entry = cb.DecodeScalar(br);
                        if (entry < 0) return null;
                        int baseOff = entry * cb.Dimensions;
                        for (int d = 0; d < cb.Dimensions && read < Order; d++)
                        {
                            coeffs[read++] = cb.ValueVectors[baseOff + d] + last;
                        }
                        last = coeffs[read - 1];
                    }
                    return new FloorDecodeData { Floor0Amp = amp, Floor0Lsp = coeffs };
                }

                if (br.ReadBit() == 0)
                {
                    return null;
                }
                int[] rangeTable = new[] { 256, 128, 86, 64 };
                int range = rangeTable[Multiplier - 1];
                int bits = ILog(range - 1);
                int[] y = new int[XList.Length];
                y[0] = (int)br.ReadBits(bits);
                y[1] = (int)br.ReadBits(bits);
                int offset = 2;

                for (int i = 0; i < Partitions; i++)
                {
                    int cls = PartitionClassList[i];
                    int cdim = ClassDimensions[cls];
                    int cbits = ClassSubclasses[cls];
                    int csub = (1 << cbits) - 1;
                    int cval = 0;
                    if (cbits > 0)
                    {
                        int masterBook = ClassMasterbooks[cls];
                        if (masterBook < 0 || masterBook >= codebooks.Length) return null;
                        cval = codebooks[masterBook].DecodeScalar(br);
                        if (cval < 0) return null;
                    }
                    for (int j = 0; j < cdim; j++)
                    {
                        int book = SubclassBooks[cls][cval & csub];
                        cval >>= cbits;
                        if (book >= 0)
                        {
                            if (book >= codebooks.Length) return null;
                            int val = codebooks[book].DecodeScalar(br);
                            if (val < 0) return null;
                            y[offset + j] = val;
                        }
                        else
                        {
                            y[offset + j] = 0;
                        }
                    }
                    offset += cdim;
                }

                // Unwrap Floor 1 Y values
                bool[] step2Flag = new bool[XList.Length];
                int[] finalY = new int[XList.Length];
                step2Flag[0] = true;
                step2Flag[1] = true;
                finalY[0] = y[0];
                finalY[1] = y[1];

                for (int i = 2; i < XList.Length; i++)
                {
                    int lowNeighbor = FindLowNeighbor(XList, i);
                    int highNeighbor = FindHighNeighbor(XList, i);
                    int predicted = RenderPoint(XList[lowNeighbor], finalY[lowNeighbor], XList[highNeighbor], finalY[highNeighbor], XList[i]);
                    int val = y[i];
                    int highroom = range - predicted;
                    int lowroom = predicted;
                    int room = (highroom < lowroom ? highroom : lowroom) * 2;
                    if (val != 0)
                    {
                        step2Flag[lowNeighbor] = true;
                        step2Flag[highNeighbor] = true;
                        step2Flag[i] = true;
                        if (val >= room)
                        {
                            finalY[i] = highroom > lowroom
                                ? val - lowroom + predicted
                                : predicted - val + highroom - 1;
                        }
                        else
                        {
                            finalY[i] = (val & 1) != 0
                                ? predicted - ((val + 1) >> 1)
                                : predicted + (val >> 1);
                        }
                    }
                    else
                    {
                        step2Flag[i] = false;
                        finalY[i] = predicted;
                    }
                }

                // Mark unused indices with -1
                for (int i = 0; i < finalY.Length; i++)
                {
                    if (!step2Flag[i])
                    {
                        finalY[i] = -1;
                    }
                }
                return new FloorDecodeData { Floor1Y = finalY };
            }

            public void SynthesizeFloor0(FloorDecodeData data, float[] target, int halfN)
            {
                if (data == null || data.Floor0Lsp == null || data.Floor0Amp == 0)
                {
                    Array.Clear(target, 0, halfN);
                    return;
                }
                double linearAmpScale = (data.Floor0Amp / ((double)((1L << AmpBits) - 1))) * AmpDb;
                double maxBark = Bark(Rate * 0.5);
                double[] cosLsp = new double[Order];
                for (int j = 0; j < Order; j++)
                {
                    cosLsp[j] = 2.0 * Math.Cos(data.Floor0Lsp[j]);
                }

                for (int i = 0; i < halfN; i++)
                {
                    double barkIdx = Math.Floor(Bark((Rate * 0.5 * i) / halfN) * BarkMapSize / maxBark);
                    if (barkIdx >= BarkMapSize) barkIdx = BarkMapSize - 1;
                    double omega = Math.PI * barkIdx / BarkMapSize;
                    double twoCosW = 2.0 * Math.Cos(omega);
                    double p = 1.0;
                    double q = 1.0;
                    for (int j = 0; j + 1 < Order; j += 2)
                    {
                        q *= (cosLsp[j] - twoCosW);
                        p *= (cosLsp[j + 1] - twoCosW);
                    }
                    if ((Order & 1) != 0)
                    {
                        q *= (cosLsp[Order - 1] - twoCosW);
                        p *= p * (1.0 - twoCosW * twoCosW * 0.25) * 4.0;
                        q *= q * 0.25;
                    }
                    else
                    {
                        p *= p * (1.0 - Math.Cos(omega));
                        q *= q * (1.0 + Math.Cos(omega));
                    }
                    double linearFloor = Math.Exp(0.11512925 * (linearAmpScale / Math.Sqrt(Math.Max(1e-12, p + q)) - AmpDb));
                    target[i] *= (float)linearFloor;
                }
            }

            private static double Bark(double hz)
            {
                return 13.1 * Math.Atan(0.00074 * hz) + 2.24 * Math.Atan(hz * hz * 1.85e-8) + 1e-4 * hz;
            }

            public void SynthesizeFloor1(int[] finalY, float[] target, int halfN)
            {
                int hx = 0;
                int hy = finalY[0] * Multiplier;
                int lx = 0;
                int ly = hy;
                for (int idx = 1; idx < SortedIndices.Length; idx++)
                {
                    int i = SortedIndices[idx];
                    if (finalY[i] >= 0)
                    {
                        ly = hy;
                        lx = hx;
                        hy = finalY[i] * Multiplier;
                        hx = XList[i];
                        RenderLine(lx, ly, hx, hy, target, halfN);
                    }
                }
                if (hx < halfN)
                {
                    RenderLine(hx, hy, halfN, hy, target, halfN);
                }
            }

            private static int FindLowNeighbor(int[] v, int x)
            {
                int bestIdx = 0;
                int bestVal = -1;
                for (int i = 0; i < x; i++)
                {
                    if (v[i] < v[x] && v[i] > bestVal)
                    {
                        bestVal = v[i];
                        bestIdx = i;
                    }
                }
                return bestIdx;
            }

            private static int FindHighNeighbor(int[] v, int x)
            {
                int bestIdx = 1;
                int bestVal = int.MaxValue;
                for (int i = 0; i < x; i++)
                {
                    if (v[i] > v[x] && v[i] < bestVal)
                    {
                        bestVal = v[i];
                        bestIdx = i;
                    }
                }
                return bestIdx;
            }

            private static int RenderPoint(int x0, int y0, int x1, int y1, int x)
            {
                int dy = y1 - y0;
                int adx = x1 - x0;
                if (adx == 0) return y0;
                int ady = Math.Abs(dy);
                int err = ady * (x - x0);
                int off = err / adx;
                return dy < 0 ? y0 - off : y0 + off;
            }

            private static void RenderLine(int x0, int y0, int x1, int y1, float[] dst, int limit)
            {
                int dy = y1 - y0;
                int adx = x1 - x0;
                if (adx <= 0) return;
                int ady = Math.Abs(dy);
                int baseVal = dy / adx;
                int y = y0;
                int err = 0;
                int sy = dy < 0 ? baseVal - 1 : baseVal + 1;
                ady -= Math.Abs(baseVal) * adx;

                if (x0 < limit)
                {
                    dst[x0] *= Floor1FromDbLookup[Clamp255(y)];
                }
                int end = Math.Min(x1, limit);
                for (int x = x0 + 1; x < end; x++)
                {
                    err += ady;
                    if (err >= adx)
                    {
                        err -= adx;
                        y += sy;
                    }
                    else
                    {
                        y += baseVal;
                    }
                    dst[x] *= Floor1FromDbLookup[Clamp255(y)];
                }
            }

            private static int Clamp255(int v)
            {
                return v < 0 ? 0 : (v > 255 ? 255 : v);
            }
        }

        private sealed class VorbisResidue
        {
            public int Type;
            public int Begin;
            public int End;
            public int PartitionSize;
            public int Classifications;
            public int Classbook;
            public int[][] Books;

            public static VorbisResidue Read(LsbBitReader br)
            {
                var r = new VorbisResidue();
                r.Type = (int)br.ReadBits(16);
                if (r.Type > 2)
                {
                    throw new InvalidDataException("Неподдерживаемый тип Residue Vorbis: " + r.Type);
                }
                r.Begin = (int)br.ReadBits(24);
                r.End = (int)br.ReadBits(24);
                r.PartitionSize = (int)br.ReadBits(24) + 1;
                r.Classifications = (int)br.ReadBits(6) + 1;
                r.Classbook = (int)br.ReadBits(8);

                int[] cascade = new int[r.Classifications];
                for (int i = 0; i < r.Classifications; i++)
                {
                    int lowBits = (int)br.ReadBits(3);
                    int highBits = br.ReadBit() == 1 ? (int)br.ReadBits(5) : 0;
                    cascade[i] = (highBits << 3) | lowBits;
                }

                r.Books = new int[r.Classifications][];
                for (int i = 0; i < r.Classifications; i++)
                {
                    r.Books[i] = new int[8];
                    for (int b = 0; b < 8; b++)
                    {
                        r.Books[i][b] = ((cascade[i] & (1 << b)) != 0) ? (int)br.ReadBits(8) : -1;
                    }
                }
                return r;
            }

            public void Decode(LsbBitReader br, VorbisCodebook[] codebooks, float[][] vectors, bool[] doNotDecode, int ch, int halfN)
            {
                int actualSize = halfN;
                int nToRead = Math.Min(End, (Type == 2 ? ch * actualSize : actualSize)) - Begin;
                if (nToRead <= 0) return;

                int partitionsToRead = nToRead / PartitionSize;
                if (Classbook < 0 || Classbook >= codebooks.Length) return;
                int classwordsPerCodeword = codebooks[Classbook].Dimensions;
                if (classwordsPerCodeword <= 0) return;

                int partCount = partitionsToRead;
                if (Type == 2)
                {
                    bool anyDecode = false;
                    for (int c = 0; c < ch; c++)
                    {
                        if (!doNotDecode[c]) { anyDecode = true; break; }
                    }
                    if (!anyDecode) return;

                    int[][] classifications = new int[1][];
                    classifications[0] = new int[partCount + classwordsPerCodeword];

                    for (int pass = 0; pass < 8; pass++)
                    {
                        int partitionCount = 0;
                        while (partitionCount < partCount)
                        {
                            if (pass == 0)
                            {
                                int temp = codebooks[Classbook].DecodeScalar(br);
                                if (temp < 0) return;
                                for (int i = classwordsPerCodeword - 1; i >= 0; i--)
                                {
                                    classifications[0][partitionCount + i] = temp % Classifications;
                                    temp /= Classifications;
                                }
                            }
                            for (int i = 0; i < classwordsPerCodeword && partitionCount < partCount; i++)
                            {
                                int vqClass = classifications[0][partitionCount];
                                if (vqClass >= 0 && vqClass < Classifications)
                                {
                                    int vqBook = Books[vqClass][pass];
                                    if (vqBook >= 0 && vqBook < codebooks.Length)
                                    {
                                        int offset = Begin + partitionCount * PartitionSize;
                                        DecodePartitionType2(br, codebooks[vqBook], vectors, ch, offset, PartitionSize, halfN);
                                    }
                                }
                                partitionCount++;
                            }
                        }
                    }
                }
                else
                {
                    int[][] classifications = new int[ch][];
                    for (int c = 0; c < ch; c++)
                    {
                        classifications[c] = new int[partCount + classwordsPerCodeword];
                    }

                    for (int pass = 0; pass < 8; pass++)
                    {
                        int partitionCount = 0;
                        while (partitionCount < partCount)
                        {
                            if (pass == 0)
                            {
                                for (int j = 0; j < ch; j++)
                                {
                                    if (doNotDecode[j]) continue;
                                    int temp = codebooks[Classbook].DecodeScalar(br);
                                    if (temp < 0) return;
                                    for (int i = classwordsPerCodeword - 1; i >= 0; i--)
                                    {
                                        classifications[j][partitionCount + i] = temp % Classifications;
                                        temp /= Classifications;
                                    }
                                }
                            }
                            for (int i = 0; i < classwordsPerCodeword && partitionCount < partCount; i++)
                            {
                                for (int j = 0; j < ch; j++)
                                {
                                    if (doNotDecode[j]) continue;
                                    int vqClass = classifications[j][partitionCount];
                                    if (vqClass >= 0 && vqClass < Classifications)
                                    {
                                        int vqBook = Books[vqClass][pass];
                                        if (vqBook >= 0 && vqBook < codebooks.Length)
                                        {
                                            int offset = Begin + partitionCount * PartitionSize;
                                            if (Type == 0)
                                                DecodePartitionType0(br, codebooks[vqBook], vectors[j], offset, PartitionSize);
                                            else
                                                DecodePartitionType1(br, codebooks[vqBook], vectors[j], offset, PartitionSize);
                                        }
                                    }
                                }
                                partitionCount++;
                            }
                        }
                    }
                }
            }

            private static void DecodePartitionType0(LsbBitReader br, VorbisCodebook cb, float[] vec, int offset, int size)
            {
                if (cb == null || cb.ValueVectors == null || cb.Dimensions <= 0) return;
                int dim = cb.Dimensions;
                int step = size / dim;
                for (int i = 0; i < step; i++)
                {
                    int entry = cb.DecodeScalar(br);
                    if (entry < 0) return;
                    int baseOff = entry * dim;
                    if (baseOff + dim > cb.ValueVectors.Length) return;
                    for (int d = 0; d < dim; d++)
                    {
                        int idx = offset + i + d * step;
                        if (idx < vec.Length) vec[idx] += cb.ValueVectors[baseOff + d];
                    }
                }
            }

            private static void DecodePartitionType1(LsbBitReader br, VorbisCodebook cb, float[] vec, int offset, int size)
            {
                if (cb == null || cb.ValueVectors == null || cb.Dimensions <= 0) return;
                int dim = cb.Dimensions;
                int i = 0;
                while (i < size)
                {
                    int entry = cb.DecodeScalar(br);
                    if (entry < 0) return;
                    int baseOff = entry * dim;
                    if (baseOff + dim > cb.ValueVectors.Length) return;
                    for (int d = 0; d < dim && i < size; d++, i++)
                    {
                        int idx = offset + i;
                        if (idx < vec.Length) vec[idx] += cb.ValueVectors[baseOff + d];
                    }
                }
            }

            private static void DecodePartitionType2(LsbBitReader br, VorbisCodebook cb, float[][] vectors, int ch, int offset, int size, int halfN)
            {
                if (cb == null || cb.ValueVectors == null || cb.Dimensions <= 0) return;
                int dim = cb.Dimensions;
                int i = 0;
                while (i < size)
                {
                    int entry = cb.DecodeScalar(br);
                    if (entry < 0) return;
                    int baseOff = entry * dim;
                    if (baseOff + dim > cb.ValueVectors.Length) return;
                    for (int d = 0; d < dim && i < size; d++, i++)
                    {
                        int pos = offset + i;
                        int c = pos % ch;
                        int sampleIdx = pos / ch;
                        if (sampleIdx < halfN)
                        {
                            vectors[c][sampleIdx] += cb.ValueVectors[baseOff + d];
                        }
                    }
                }
            }
        }

        private sealed class VorbisMapping
        {
            public int Submaps;
            public int[] MagnitudeChannels;
            public int[] AngleChannels;
            public int[] Mux;
            public int[] SubmapFloor;
            public int[] SubmapResidue;

            public static VorbisMapping Read(LsbBitReader br, int channels, int floorCount, int residueCount)
            {
                int type = (int)br.ReadBits(16);
                if (type != 0)
                {
                    throw new InvalidDataException("Неподдерживаемый тип Mapping Vorbis: " + type);
                }
                var m = new VorbisMapping();
                m.Submaps = br.ReadBit() == 1 ? (int)br.ReadBits(4) + 1 : 1;
                int couplingSteps = br.ReadBit() == 1 ? (int)br.ReadBits(8) + 1 : 0;
                m.MagnitudeChannels = new int[couplingSteps];
                m.AngleChannels = new int[couplingSteps];
                int chBits = ILog(channels - 1);
                for (int i = 0; i < couplingSteps; i++)
                {
                    int mag = (int)br.ReadBits(chBits);
                    int ang = (int)br.ReadBits(chBits);
                    if (mag < 0 || mag >= channels || ang < 0 || ang >= channels || mag == ang)
                    {
                        throw new InvalidDataException("Некорректные каналы coupling в Mapping Vorbis.");
                    }
                    m.MagnitudeChannels[i] = mag;
                    m.AngleChannels[i] = ang;
                }
                br.ReadBits(2); // reserved = 0
                m.Mux = new int[channels];
                if (m.Submaps > 1)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        int mux = (int)br.ReadBits(4);
                        if (mux < 0 || mux >= m.Submaps)
                        {
                            throw new InvalidDataException("Некорректный индекс submap в Mapping Vorbis.");
                        }
                        m.Mux[c] = mux;
                    }
                }
                m.SubmapFloor = new int[m.Submaps];
                m.SubmapResidue = new int[m.Submaps];
                for (int s = 0; s < m.Submaps; s++)
                {
                    br.ReadBits(8); // time
                    int fl = (int)br.ReadBits(8);
                    int res = (int)br.ReadBits(8);
                    if (fl < 0 || fl >= floorCount || res < 0 || res >= residueCount)
                    {
                        throw new InvalidDataException("Некорректный индекс floor/residue в Mapping Vorbis.");
                    }
                    m.SubmapFloor[s] = fl;
                    m.SubmapResidue[s] = res;
                }
                return m;
            }
        }

        private sealed class VorbisMode
        {
            public bool BlockFlag;
            public int Mapping;
        }

        private sealed class VorbisStreamDecoder
        {
            private int _channels;
            private int _sampleRate;
            private int _blockSize0;
            private int _blockSize1;
            private VorbisCodebook[] _codebooks;
            private VorbisFloor[] _floors;
            private VorbisResidue[] _residues;
            private VorbisMapping[] _mappings;
            private VorbisMode[] _modes;
            private float[] _window0;
            private float[] _window1;

            public DecodedAudioBuffer DecodePackets(List<OggPacket> packets)
            {
                ParseIdentHeader(packets[0].Data);
                // packets[1] is comment header
                ParseSetupHeader(packets[2].Data);

                _window0 = BuildVorbisWindow(_blockSize0);
                _window1 = BuildVorbisWindow(_blockSize1);

                var pcmOut = new List<float>();
                float[][] prevHalf = new float[_channels][];
                int prevWindowSize = 0;
                bool hasPrevBlock = false;

                for (int p = 3; p < packets.Count; p++)
                {
                    byte[] data = packets[p].Data;
                    if (data.Length == 0) continue;

                    var br = new LsbBitReader(data);
                    if (br.ReadBit() != 0)
                    {
                        continue; // Non-audio packet
                    }

                    int modeBits = ILog(_modes.Length - 1);
                    int modeIdx = modeBits > 0 ? (int)br.ReadBits(modeBits) : 0;
                    if (modeIdx < 0 || modeIdx >= _modes.Length) continue;

                    VorbisMode mode = _modes[modeIdx];
                    int n = mode.BlockFlag ? _blockSize1 : _blockSize0;
                    int halfN = n >> 1;

                    int prevFlag = 0;
                    int nextFlag = 0;
                    if (mode.BlockFlag)
                    {
                        prevFlag = br.ReadBit();
                        nextFlag = br.ReadBit();
                    }

                    VorbisMapping mapping = _mappings[mode.Mapping];
                    FloorDecodeData[] floorPackets = new FloorDecodeData[_channels];
                    bool[] noResidue = new bool[_channels];
                    float[][] spectrum = new float[_channels][];

                    for (int c = 0; c < _channels; c++)
                    {
                        spectrum[c] = new float[halfN];
                        int submap = mapping.Mux[c];
                        int floorIdx = mapping.SubmapFloor[submap];
                        floorPackets[c] = _floors[floorIdx].DecodePacket(br, _codebooks);
                        noResidue[c] = floorPackets[c] == null;
                    }

                    // Nonzero propagate across coupled pairs
                    for (int i = 0; i < mapping.MagnitudeChannels.Length; i++)
                    {
                        int mCh = mapping.MagnitudeChannels[i];
                        int aCh = mapping.AngleChannels[i];
                        if (!noResidue[mCh] || !noResidue[aCh])
                        {
                            noResidue[mCh] = false;
                            noResidue[aCh] = false;
                        }
                    }

                    // Decode residues grouped by submap
                    for (int s = 0; s < mapping.Submaps; s++)
                    {
                        var chList = new List<int>();
                        var doNotDecode = new List<bool>();
                        for (int c = 0; c < _channels; c++)
                        {
                            if (mapping.Mux[c] == s)
                            {
                                chList.Add(c);
                                doNotDecode.Add(noResidue[c]);
                            }
                        }
                        if (chList.Count == 0) continue;

                        float[][] subVecs = new float[chList.Count][];
                        for (int k = 0; k < chList.Count; k++)
                        {
                            subVecs[k] = spectrum[chList[k]];
                        }
                        _residues[mapping.SubmapResidue[s]].Decode(
                            br, _codebooks, subVecs, doNotDecode.ToArray(), chList.Count, halfN);
                    }

                    // Inverse polar stereo coupling (reverse order)
                    for (int i = mapping.MagnitudeChannels.Length - 1; i >= 0; i--)
                    {
                        float[] mVec = spectrum[mapping.MagnitudeChannels[i]];
                        float[] aVec = spectrum[mapping.AngleChannels[i]];
                        for (int k = 0; k < halfN; k++)
                        {
                            float m = mVec[k];
                            float a = aVec[k];
                            float newM, newA;
                            if (m > 0)
                            {
                                if (a > 0) { newM = m; newA = m - a; }
                                else { newA = m; newM = m + a; }
                            }
                            else
                            {
                                if (a > 0) { newM = m; newA = m + a; }
                                else { newA = m; newM = m - a; }
                            }
                            mVec[k] = newM;
                            aVec[k] = newA;
                        }
                    }

                    // Dot product with floor curve
                    for (int c = 0; c < _channels; c++)
                    {
                        if (floorPackets[c] == null)
                        {
                            Array.Clear(spectrum[c], 0, halfN);
                        }
                        else
                        {
                            int submap = mapping.Mux[c];
                            VorbisFloor fl = _floors[mapping.SubmapFloor[submap]];
                            if (fl.Type == 1)
                            {
                                fl.SynthesizeFloor1(floorPackets[c].Floor1Y, spectrum[c], halfN);
                            }
                            else
                            {
                                fl.SynthesizeFloor0(floorPackets[c], spectrum[c], halfN);
                            }
                        }
                    }

                    // IMDCT + Windowing + Overlap-Add
                    float[][] timeDomain = new float[_channels][];
                    float[] win = mode.BlockFlag ? _window1 : _window0;
                    for (int c = 0; c < _channels; c++)
                    {
                        timeDomain[c] = new float[n];
                        ComputeImdct(spectrum[c], timeDomain[c], n);

                        // Apply Vorbis slope window (handling long-to-short transition if needed)
                        if (mode.BlockFlag && prevFlag == 0)
                        {
                            int leftStart = (n - _blockSize0) >> 2;
                            int leftEnd = leftStart + (_blockSize0 >> 1);
                            for (int i = 0; i < leftStart; i++) timeDomain[c][i] = 0f;
                            for (int i = leftStart; i < leftEnd; i++) timeDomain[c][i] *= _window0[i - leftStart];
                        }
                        else
                        {
                            for (int i = 0; i < halfN; i++) timeDomain[c][i] *= win[i];
                        }

                        if (mode.BlockFlag && nextFlag == 0)
                        {
                            int rightStart = (n * 3 - _blockSize0) >> 2;
                            int rightEnd = rightStart + (_blockSize0 >> 1);
                            for (int i = rightStart; i < rightEnd; i++) timeDomain[c][i] *= _window0[(_blockSize0 >> 1) + (i - rightStart)];
                            for (int i = rightEnd; i < n; i++) timeDomain[c][i] = 0f;
                        }
                        else
                        {
                            for (int i = halfN; i < n; i++) timeDomain[c][i] *= win[i];
                        }
                    }

                    if (hasPrevBlock)
                    {
                        int outFrames = (prevWindowSize + n) >> 2;
                        int prevStart = 0;
                        int curStart = 0;
                        int overlapLen = Math.Min(prevWindowSize >> 1, halfN);

                        if (prevWindowSize > n)
                        {
                            prevStart = (prevWindowSize - n) >> 2;
                        }
                        else if (n > prevWindowSize)
                        {
                            curStart = (n - prevWindowSize) >> 2;
                        }

                        if (pcmOut.Count + (long)outFrames * _channels > 128L * 1024L * 1024L)
                        {
                            throw new InvalidDataException("OGG-файл превышает максимальный допустимый размер в памяти (512 МБ PCM).");
                        }
                        // Leading samples from previous window before overlap (if prev was long and cur is short)
                        for (int f = 0; f < prevStart; f++)
                        {
                            for (int c = 0; c < _channels; c++) pcmOut.Add(prevHalf[c][f]);
                        }
                        // Overlap-add region
                        for (int f = 0; f < overlapLen; f++)
                        {
                            for (int c = 0; c < _channels; c++)
                            {
                                pcmOut.Add(prevHalf[c][prevStart + f] + timeDomain[c][curStart + f]);
                            }
                        }
                        // Trailing samples before right half (if cur is long and prev was short)
                        for (int f = curStart + overlapLen; f < halfN; f++)
                        {
                            for (int c = 0; c < _channels; c++) pcmOut.Add(timeDomain[c][f]);
                        }
                    }

                    for (int c = 0; c < _channels; c++)
                    {
                        if (prevHalf[c] == null || prevHalf[c].Length != halfN)
                        {
                            prevHalf[c] = new float[halfN];
                        }
                        Array.Copy(timeDomain[c], halfN, prevHalf[c], 0, halfN);
                    }
                    prevWindowSize = n;
                    hasPrevBlock = true;
                }

                // Trim trailing overlap-add padding using final packet GranulePosition (for seamless looping)
                long finalGranule = -1;
                for (int p = packets.Count - 1; p >= 3; p--)
                {
                    if (packets[p].GranulePosition > 0)
                    {
                        finalGranule = packets[p].GranulePosition;
                        break;
                    }
                }
                int finalSampleCount = pcmOut.Count;
                if (finalGranule > 0 && finalGranule * _channels < finalSampleCount)
                {
                    finalSampleCount = (int)(finalGranule * _channels);
                }

                float[] finalSamples = new float[finalSampleCount];
                pcmOut.CopyTo(0, finalSamples, 0, finalSampleCount);

                // Remap 5.1 Vorbis channel order (FL, C, FR, RL, RR, LFE) to Windows/WASAPI order (FL, FR, C, LFE, RL, RR)
                if (_channels == 6)
                {
                    int frames = finalSampleCount / 6;
                    for (int f = 0; f < frames; f++)
                    {
                        int b = f * 6;
                        float fl = finalSamples[b + 0];
                        float fc = finalSamples[b + 1];
                        float fr = finalSamples[b + 2];
                        float rl = finalSamples[b + 3];
                        float rr = finalSamples[b + 4];
                        float lfe = finalSamples[b + 5];
                        finalSamples[b + 0] = fl;
                        finalSamples[b + 1] = fr;
                        finalSamples[b + 2] = fc;
                        finalSamples[b + 3] = lfe;
                        finalSamples[b + 4] = rl;
                        finalSamples[b + 5] = rr;
                    }
                }

                return new DecodedAudioBuffer(finalSamples, _sampleRate, _channels);
            }

            private void ParseIdentHeader(byte[] pkt)
            {
                if (pkt.Length < 30 || pkt[0] != 1 || Encoding.ASCII.GetString(pkt, 1, 6) != "vorbis")
                {
                    throw new InvalidDataException("Некорректный идентификационный заголовок Vorbis.");
                }
                _channels = pkt[11];
                _sampleRate = BitConverter.ToInt32(pkt, 12);
                byte bs = pkt[28];
                int exp0 = bs & 0x0F;
                int exp1 = (bs >> 4) & 0x0F;
                if (exp0 < 6 || exp0 > 13 || exp1 < exp0 || exp1 > 13)
                {
                    throw new InvalidDataException("Некорректные размеры блоков Vorbis (допустимо 64..8192).");
                }
                _blockSize0 = 1 << exp0;
                _blockSize1 = 1 << exp1;
                if (_channels <= 0 || _sampleRate <= 0)
                {
                    throw new InvalidDataException("Некорректные параметры потока Vorbis.");
                }
            }

            private void ParseSetupHeader(byte[] pkt)
            {
                if (pkt.Length < 8 || pkt[0] != 5 || Encoding.ASCII.GetString(pkt, 1, 6) != "vorbis")
                {
                    throw new InvalidDataException("Некорректный заголовок настройки Vorbis.");
                }
                var br = new LsbBitReader(pkt);
                br.ReadBits(56); // skip packet type + "vorbis"

                int codebookCount = (int)br.ReadBits(8) + 1;
                _codebooks = new VorbisCodebook[codebookCount];
                for (int i = 0; i < codebookCount; i++)
                {
                    _codebooks[i] = VorbisCodebook.Read(br);
                }

                int timeCount = (int)br.ReadBits(6) + 1;
                for (int i = 0; i < timeCount; i++)
                {
                    br.ReadBits(16);
                }

                int floorCount = (int)br.ReadBits(6) + 1;
                _floors = new VorbisFloor[floorCount];
                for (int i = 0; i < floorCount; i++)
                {
                    _floors[i] = VorbisFloor.Read(br);
                }

                int residueCount = (int)br.ReadBits(6) + 1;
                _residues = new VorbisResidue[residueCount];
                for (int i = 0; i < residueCount; i++)
                {
                    _residues[i] = VorbisResidue.Read(br);
                }

                int mappingCount = (int)br.ReadBits(6) + 1;
                _mappings = new VorbisMapping[mappingCount];
                for (int i = 0; i < mappingCount; i++)
                {
                    _mappings[i] = VorbisMapping.Read(br, _channels, floorCount, residueCount);
                }

                int modeCount = (int)br.ReadBits(6) + 1;
                _modes = new VorbisMode[modeCount];
                for (int i = 0; i < modeCount; i++)
                {
                    bool flag = br.ReadBit() == 1;
                    br.ReadBits(16); // windowtype
                    br.ReadBits(16); // transformtype
                    int mapIdx = (int)br.ReadBits(8);
                    if (mapIdx < 0 || mapIdx >= _mappings.Length)
                    {
                        throw new InvalidDataException("Некорректный индекс Mapping в Mode Vorbis.");
                    }
                    _modes[i] = new VorbisMode { BlockFlag = flag, Mapping = mapIdx };
                }

                if (br.ReadBit() != 1)
                {
                    throw new InvalidDataException("Нарушен маркер конца setup-заголовка Vorbis.");
                }
            }

            private static float[] BuildVorbisWindow(int n)
            {
                float[] w = new float[n];
                for (int i = 0; i < n; i++)
                {
                    double s = Math.Sin((i + 0.5) * Math.PI / n);
                    w[i] = (float)Math.Sin(0.5 * Math.PI * s * s);
                }
                return w;
            }
        }

        private static int ILog(int x)
        {
            int ret = 0;
            while (x > 0)
            {
                ret++;
                x >>= 1;
            }
            return ret;
        }

        private static float Float32Unpack(uint x)
        {
            int mantissa = (int)(x & 0x1FFFFF);
            if ((x & 0x80000000u) != 0)
            {
                mantissa = -mantissa;
            }
            int exponent = (int)((x & 0x7FE00000u) >> 21);
            double v = mantissa * Math.Pow(2.0, exponent - 788);
            if (double.IsNaN(v) || double.IsInfinity(v))
            {
                return 0f;
            }
            float f = (float)v;
            return (float.IsNaN(f) || float.IsInfinity(f)) ? 0f : f;
        }

        private static int Lookup1Values(int entries, int dimensions)
        {
            if (entries <= 0 || dimensions <= 0)
            {
                return 0;
            }
            int r = (int)Math.Floor(Math.Pow(entries, 1.0 / dimensions));
            if (r < 1) r = 1;
            while (IntPow(r + 1, dimensions) <= entries) r++;
            while (r > 0 && IntPow(r, dimensions) > entries) r--;
            return r;
        }

        private static long IntPow(int baseVal, int exp)
        {
            long res = 1;
            for (int i = 0; i < exp; i++)
            {
                if (res > long.MaxValue / Math.Max(1, baseVal))
                {
                    return long.MaxValue;
                }
                res *= baseVal;
            }
            return res;
        }
    }
}
