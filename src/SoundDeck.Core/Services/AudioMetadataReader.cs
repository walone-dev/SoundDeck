using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SoundDeck.Core.Services
{
    /// <summary>
    /// Extracts track Title (and Artist) metadata from audio files (MP3 ID3v1/v2, FLAC, OGG/OPUS,
    /// WAV LIST/INFO, M4A/AAC/WMA via Windows Shell Property Store) with zero NuGet dependencies,
    /// falling back to the filename without extension when metadata is absent.
    /// </summary>
    public static class AudioMetadataReader
    {
        private const uint GPS_DEFAULT = 0x00000000;
        private const ushort VT_LPWSTR = 31;
        private const ushort VT_VECTOR = 0x1000;

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PROPVARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr ptrVal;
            [FieldOffset(8)] public uint vectorCount;
            [FieldOffset(16)] public IntPtr vectorElems;
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
            [PreserveSig] int Commit();
        }

        private static readonly PROPERTYKEY PKEY_Title = new PROPERTYKEY
        {
            fmtid = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"),
            pid = 2
        };

        private static readonly PROPERTYKEY PKEY_Music_Artist = new PROPERTYKEY
        {
            fmtid = new Guid("56A3372E-CE9C-11D2-9F0E-006097C686F6"),
            pid = 2
        };

        /// <summary>
        /// Returns track metadata title ("Artist - Title" or "Title") if present,
        /// otherwise falls back to the filename without extension.
        /// </summary>
        public static string ResolveDisplayTitle(string filePath)
        {
            string fallback = string.Empty;
            try
            {
                fallback = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return fallback;
            }

            string title = null;
            string artist = null;

            // 1. Fast pure-C# tag readers (ID3v2/v1, FLAC, OGG/OPUS, WAV LIST/INFO)
            try
            {
                TryReadNativeTags(filePath, out title, out artist);
            }
            catch
            {
            }

            // 2. Windows Shell Property Store (covers M4A, MP4, AAC, WMA, and acts as fallback for all formats)
            if (string.IsNullOrWhiteSpace(title))
            {
                try
                {
                    string shTitle, shArtist;
                    if (TryReadShellMetadata(filePath, out shTitle, out shArtist))
                    {
                        if (!string.IsNullOrWhiteSpace(shTitle)) title = shTitle;
                        if (string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(shArtist)) artist = shArtist;
                    }
                }
                catch
                {
                }
            }

            title = CleanTagString(title);
            artist = CleanTagString(artist);

            if (!string.IsNullOrWhiteSpace(title))
            {
                if (!string.IsNullOrWhiteSpace(artist) &&
                    title.IndexOf(artist, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return artist + " - " + title;
                }
                return title;
            }

            return fallback;
        }

        private static string CleanTagString(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\0') continue;
                if (c < 0x20 && c != ' ') sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        private static bool TryReadShellMetadata(string filePath, out string title, out string artist)
        {
            title = null;
            artist = null;

            Guid iidPropStore = new Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
            IPropertyStore store = null;
            int hr = SHGetPropertyStoreFromParsingName(filePath, IntPtr.Zero, GPS_DEFAULT, ref iidPropStore, out store);
            if (hr != 0 || store == null)
            {
                return false;
            }

            try
            {
                title = ReadPropString(store, PKEY_Title);
                artist = ReadPropString(store, PKEY_Music_Artist);
                return !string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(artist);
            }
            finally
            {
                try { Marshal.ReleaseComObject(store); } catch { }
            }
        }

        private static string ReadPropString(IPropertyStore store, PROPERTYKEY key)
        {
            PROPVARIANT pv;
            int hr = store.GetValue(ref key, out pv);
            if (hr != 0)
            {
                return null;
            }
            try
            {
                if (pv.vt == VT_LPWSTR && pv.ptrVal != IntPtr.Zero)
                {
                    return Marshal.PtrToStringUni(pv.ptrVal);
                }
                if (pv.vt == (VT_VECTOR | VT_LPWSTR) && pv.vectorCount > 0 && pv.vectorElems != IntPtr.Zero)
                {
                    int count = (int)Math.Min(pv.vectorCount, 4u);
                    var sb = new StringBuilder();
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr elemPtr = Marshal.ReadIntPtr(pv.vectorElems, i * IntPtr.Size);
                        if (elemPtr != IntPtr.Zero)
                        {
                            string s = Marshal.PtrToStringUni(elemPtr);
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                if (sb.Length > 0) sb.Append(", ");
                                sb.Append(s.Trim());
                            }
                        }
                    }
                    return sb.ToString();
                }
                return null;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }

        private static void TryReadNativeTags(string filePath, out string title, out string artist)
        {
            title = null;
            artist = null;

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < 12) return;

                byte[] head = new byte[12];
                if (fs.Read(head, 0, 12) < 12) return;

                // 1. ID3v2 header ("ID3")
                if (head[0] == (byte)'I' && head[1] == (byte)'D' && head[2] == (byte)'3')
                {
                    TryReadId3v2(fs, head, out title, out artist);
                    if (!string.IsNullOrWhiteSpace(title)) return;
                }

                // 2. FLAC ("fLaC")
                if (head[0] == (byte)'f' && head[1] == (byte)'L' && head[2] == (byte)'a' && head[3] == (byte)'C')
                {
                    TryReadFlacVorbisComment(fs, out title, out artist);
                    return;
                }

                // 3. OGG ("OggS") — Vorbis or Opus
                if (head[0] == (byte)'O' && head[1] == (byte)'g' && head[2] == (byte)'g' && head[3] == (byte)'S')
                {
                    TryReadOggVorbisComment(fs, out title, out artist);
                    return;
                }

                // 4. WAV ("RIFF....WAVE") — LIST / INFO chunk
                if (head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F' &&
                    head[8] == (byte)'W' && head[9] == (byte)'A' && head[10] == (byte)'V' && head[11] == (byte)'E')
                {
                    TryReadWavInfo(fs, out title, out artist);
                    return;
                }

                // 5. ID3v1 footer ("TAG" in last 128 bytes, e.g. MP3 without ID3v2)
                if (string.IsNullOrWhiteSpace(title) && fs.Length >= 128)
                {
                    string t1, a1;
                    TryReadId3v1(fs, out t1, out a1);
                    if (!string.IsNullOrWhiteSpace(t1)) title = t1;
                    if (string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(a1)) artist = a1;
                }
            }
        }

        private static void TryReadId3v2(FileStream fs, byte[] head, out string title, out string artist)
        {
            title = null;
            artist = null;

            byte verMajor = head[3];
            if (verMajor < 2 || verMajor > 4) return;
            byte flags = head[5];
            int tagSize = ((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14) | ((head[8] & 0x7F) << 7) | (head[9] & 0x7F);
            if (tagSize <= 0 || tagSize > 4 * 1024 * 1024) return;

            int readLen = (int)Math.Min(tagSize, fs.Length - 10);
            if (readLen <= 0) return;

            fs.Seek(10, SeekOrigin.Begin);
            byte[] buf = new byte[readLen];
            int got = fs.Read(buf, 0, readLen);
            if (verMajor <= 3 && (flags & 0x80) != 0)
            {
                buf = DeUnsynchronize(buf, 0, got);
                got = buf.Length;
            }
            int pos = 0;

            // Skip optional extended header
            if ((flags & 0x40) != 0 && got >= 4)
            {
                int extSize = verMajor == 4
                    ? ((buf[0] & 0x7F) << 21) | ((buf[1] & 0x7F) << 14) | ((buf[2] & 0x7F) << 7) | (buf[3] & 0x7F)
                    : ((buf[0] << 24) | (buf[1] << 16) | (buf[2] << 8) | buf[3]) + 4;
                if (extSize > 0 && extSize < got) pos = extSize;
            }

            int frameHeaderSize = verMajor == 2 ? 6 : 10;
            while (pos + frameHeaderSize <= got)
            {
                if (buf[pos] == 0) break;

                string frameId;
                int frameSize;
                byte frameFlag2 = 0;
                if (verMajor == 2)
                {
                    frameId = Encoding.ASCII.GetString(buf, pos, 3);
                    frameSize = (buf[pos + 3] << 16) | (buf[pos + 4] << 8) | buf[pos + 5];
                }
                else
                {
                    frameId = Encoding.ASCII.GetString(buf, pos, 4);
                    frameSize = verMajor == 4
                        ? ((buf[pos + 4] & 0x7F) << 21) | ((buf[pos + 5] & 0x7F) << 14) | ((buf[pos + 6] & 0x7F) << 7) | (buf[pos + 7] & 0x7F)
                        : (buf[pos + 4] << 24) | (buf[pos + 5] << 16) | (buf[pos + 6] << 8) | buf[pos + 7];
                    frameFlag2 = buf[pos + 9];
                }

                pos += frameHeaderSize;
                if (frameSize <= 0 || pos + frameSize > got) break;

                if (frameId == "TIT2" || frameId == "TT2" || frameId == "TPE1" || frameId == "TP1")
                {
                    int fStart = pos;
                    int fLen = frameSize;
                    byte[] frameBuf = buf;
                    if (verMajor == 4 && ((flags & 0x80) != 0 || (frameFlag2 & 0x02) != 0))
                    {
                        frameBuf = DeUnsynchronize(buf, fStart, fLen);
                        fStart = 0;
                        fLen = frameBuf.Length;
                    }
                    if (verMajor == 4 && (frameFlag2 & 0x01) != 0 && fLen > 4)
                    {
                        fStart += 4;
                        fLen -= 4;
                    }
                    string decoded = DecodeId3TextFrame(frameBuf, fStart, fLen);
                    if (frameId == "TIT2" || frameId == "TT2") title = decoded;
                    else artist = decoded;
                }

                pos += frameSize;
                if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(artist)) break;
            }

            if (string.IsNullOrWhiteSpace(title) && fs.Length >= 128)
            {
                string t1, a1;
                TryReadId3v1(fs, out t1, out a1);
                if (!string.IsNullOrWhiteSpace(t1)) title = t1;
                if (string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(a1)) artist = a1;
            }
        }

        private static string DecodeId3TextFrame(byte[] buf, int offset, int length)
        {
            if (length <= 1) return string.Empty;
            byte enc = buf[offset];
            int dataOff = offset + 1;
            int dataLen = length - 1;

            if (enc == 0) // ISO-8859-1 (or local Windows ANSI such as CP1251 on Cyrillic systems)
            {
                return Encoding.Default.GetString(buf, dataOff, dataLen).Trim('\0', ' ');
            }
            if (enc == 1 && dataLen >= 2) // UTF-16 with BOM
            {
                bool bigEndian = (buf[dataOff] == 0xFE && buf[dataOff + 1] == 0xFF);
                bool littleEndian = (buf[dataOff] == 0xFF && buf[dataOff + 1] == 0xFE);
                if (bigEndian || littleEndian)
                {
                    dataOff += 2;
                    dataLen -= 2;
                }
                Encoding u16 = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
                return u16.GetString(buf, dataOff, dataLen).Trim('\0', ' ');
            }
            if (enc == 2) // UTF-16BE without BOM
            {
                return Encoding.BigEndianUnicode.GetString(buf, dataOff, dataLen).Trim('\0', ' ');
            }
            if (enc == 3) // UTF-8
            {
                return Encoding.UTF8.GetString(buf, dataOff, dataLen).Trim('\0', ' ');
            }
            return string.Empty;
        }

        private static void TryReadId3v1(FileStream fs, out string title, out string artist)
        {
            title = null;
            artist = null;
            fs.Seek(-128, SeekOrigin.End);
            byte[] tag = new byte[128];
            if (fs.Read(tag, 0, 128) < 128) return;
            if (tag[0] == (byte)'T' && tag[1] == (byte)'A' && tag[2] == (byte)'G')
            {
                title = Encoding.Default.GetString(tag, 3, 30).Trim('\0', ' ');
                artist = Encoding.Default.GetString(tag, 33, 30).Trim('\0', ' ');
            }
        }

        private static void TryReadFlacVorbisComment(FileStream fs, out string title, out string artist)
        {
            title = null;
            artist = null;
            fs.Seek(4, SeekOrigin.Begin);
            byte[] hdr = new byte[4];
            for (int blocks = 0; blocks < 32; blocks++)
            {
                if (fs.Read(hdr, 0, 4) < 4) break;
                bool isLast = (hdr[0] & 0x80) != 0;
                int type = hdr[0] & 0x7F;
                int len = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
                if (len < 0 || len > 4 * 1024 * 1024) break;

                if (type == 4) // VORBIS_COMMENT
                {
                    byte[] data = new byte[len];
                    if (fs.Read(data, 0, len) == len)
                    {
                        ParseVorbisCommentBlock(data, 0, len, out title, out artist);
                    }
                    return;
                }
                if (isLast) break;
                fs.Seek(len, SeekOrigin.Current);
            }
        }

        private static void TryReadOggVorbisComment(FileStream fs, out string title, out string artist)
        {
            title = null;
            artist = null;
            byte[] packet = ReadOggCommentPacket(fs);
            if (packet == null || packet.Length < 12) return;

            if (packet[0] == 3 &&
                packet[1] == (byte)'v' && packet[2] == (byte)'o' && packet[3] == (byte)'r' &&
                packet[4] == (byte)'b' && packet[5] == (byte)'i' && packet[6] == (byte)'s')
            {
                ParseVorbisCommentBlock(packet, 7, packet.Length - 7, out title, out artist);
            }
            else if (packet[0] == (byte)'O' && packet[1] == (byte)'p' && packet[2] == (byte)'u' && packet[3] == (byte)'s' &&
                packet[4] == (byte)'T' && packet[5] == (byte)'a' && packet[6] == (byte)'g' && packet[7] == (byte)'s')
            {
                ParseVorbisCommentBlock(packet, 8, packet.Length - 8, out title, out artist);
            }
        }

        private static byte[] ReadOggCommentPacket(FileStream fs)
        {
            fs.Seek(0, SeekOrigin.Begin);
            byte[] pageHdr = new byte[27];
            byte[] segTable = new byte[255];
            int packetIndex = 0;
            bool collecting = false;
            var ms = new MemoryStream();
            const int maxPacketBytes = 12 * 1024 * 1024;

            for (int pages = 0; pages < 512 && fs.Position + 27 <= fs.Length; pages++)
            {
                if (fs.Read(pageHdr, 0, 27) < 27) break;
                if (pageHdr[0] != (byte)'O' || pageHdr[1] != (byte)'g' || pageHdr[2] != (byte)'g' || pageHdr[3] != (byte)'S')
                {
                    break;
                }
                int numSegments = pageHdr[26];
                if (numSegments > 0 && fs.Read(segTable, 0, numSegments) < numSegments) break;

                for (int s = 0; s < numSegments; s++)
                {
                    int segLen = segTable[s];
                    if (packetIndex == 1)
                    {
                        collecting = true;
                        if (segLen > 0)
                        {
                            if (ms.Length + segLen > maxPacketBytes) return null;
                            byte[] chunk = new byte[segLen];
                            if (fs.Read(chunk, 0, segLen) < segLen) return null;
                            ms.Write(chunk, 0, segLen);
                        }
                    }
                    else if (segLen > 0)
                    {
                        fs.Seek(segLen, SeekOrigin.Current);
                    }

                    if (segLen < 255)
                    {
                        if (collecting)
                        {
                            return ms.ToArray();
                        }
                        packetIndex++;
                        if (packetIndex > 1) return null;
                    }
                }
            }
            return collecting && ms.Length > 0 ? ms.ToArray() : null;
        }

        private static byte[] DeUnsynchronize(byte[] data, int offset, int length)
        {
            var ms = new MemoryStream(length);
            int end = offset + length;
            for (int i = offset; i < end; i++)
            {
                byte b = data[i];
                ms.WriteByte(b);
                if (b == 0xFF && i + 1 < end && data[i + 1] == 0x00)
                {
                    i++;
                }
            }
            return ms.ToArray();
        }

        private static void ParseVorbisCommentBlock(byte[] buf, int offset, int length, out string title, out string artist)
        {
            title = null;
            artist = null;
            int end = offset + length;
            if (offset + 4 > end) return;

            int vendorLen = BitConverter.ToInt32(buf, offset);
            int pos = offset + 4;
            if (vendorLen < 0 || pos + vendorLen + 4 > end) return;
            pos += vendorLen;

            int count = BitConverter.ToInt32(buf, pos);
            pos += 4;
            if (count <= 0 || count > 2048) return;

            for (int i = 0; i < count; i++)
            {
                if (pos + 4 > end) break;
                int strLen = BitConverter.ToInt32(buf, pos);
                pos += 4;
                if (strLen <= 0 || pos + strLen > end) break;
                string kv = Encoding.UTF8.GetString(buf, pos, strLen);
                pos += strLen;

                int eq = kv.IndexOf('=');
                if (eq > 0)
                {
                    string k = kv.Substring(0, eq).Trim();
                    string v = kv.Substring(eq + 1).Trim();
                    if (string.Equals(k, "TITLE", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(title))
                    {
                        title = v;
                    }
                    else if (string.Equals(k, "ARTIST", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(artist))
                    {
                        artist = v;
                    }
                }
            }
        }

        private static void TryReadWavInfo(FileStream fs, out string title, out string artist)
        {
            title = null;
            artist = null;
            fs.Seek(12, SeekOrigin.Begin);
            byte[] hdr = new byte[8];
            for (int chunks = 0; chunks < 64 && fs.Position + 8 <= fs.Length; chunks++)
            {
                if (fs.Read(hdr, 0, 8) < 8) break;
                string id = Encoding.ASCII.GetString(hdr, 0, 4);
                uint size = BitConverter.ToUInt32(hdr, 4);
                long chunkDataStart = fs.Position;
                long nextPos = chunkDataStart + size + (size & 1u);

                if (id == "LIST" && size >= 4 && size <= 1024 * 1024)
                {
                    byte[] listData = new byte[size];
                    if (fs.Read(listData, 0, (int)size) == (int)size &&
                        Encoding.ASCII.GetString(listData, 0, 4) == "INFO")
                    {
                        int p = 4;
                        while (p + 8 <= listData.Length)
                        {
                            string subId = Encoding.ASCII.GetString(listData, p, 4);
                            int subSize = BitConverter.ToInt32(listData, p + 4);
                            p += 8;
                            if (subSize < 0 || p + subSize > listData.Length) break;
                            if (subId == "INAM" && string.IsNullOrEmpty(title))
                            {
                                title = Encoding.Default.GetString(listData, p, subSize).Trim('\0', ' ');
                            }
                            else if (subId == "IART" && string.IsNullOrEmpty(artist))
                            {
                                artist = Encoding.Default.GetString(listData, p, subSize).Trim('\0', ' ');
                            }
                            p += subSize + (subSize & 1);
                        }
                        if (!string.IsNullOrWhiteSpace(title)) return;
                    }
                }

                if (nextPos <= chunkDataStart || nextPos > fs.Length) break;
                fs.Seek(nextPos, SeekOrigin.Begin);
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHGetPropertyStoreFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            uint flags,
            ref Guid riid,
            out IPropertyStore ppv);

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        // -------------------------------------------------------------------
        // Embedded Cover Art Extraction (MP3 ID3v2 APIC/PIC, FLAC PICTURE,
        // OGG/OPUS METADATA_BLOCK_PICTURE, M4A/MP4 covr atom)
        // -------------------------------------------------------------------

        public static byte[] ExtractCoverArtBytes(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return null;
            }
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 16) return null;
                    byte[] head = new byte[12];
                    if (fs.Read(head, 0, 12) < 12) return null;

                    if (head[0] == (byte)'I' && head[1] == (byte)'D' && head[2] == (byte)'3')
                    {
                        return ExtractId3v2CoverArt(fs, head);
                    }
                    if (head[0] == (byte)'f' && head[1] == (byte)'L' && head[2] == (byte)'a' && head[3] == (byte)'C')
                    {
                        return ExtractFlacCoverArt(fs);
                    }
                    if (head[0] == (byte)'O' && head[1] == (byte)'g' && head[2] == (byte)'g' && head[3] == (byte)'S')
                    {
                        return ExtractOggCoverArt(fs);
                    }
                    if (head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p')
                    {
                        return ExtractMp4CoverArt(fs);
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static byte[] ExtractId3v2CoverArt(FileStream fs, byte[] head)
        {
            byte verMajor = head[3];
            if (verMajor < 2 || verMajor > 4) return null;
            byte tagFlags = head[5];
            int tagSize = ((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14) | ((head[8] & 0x7F) << 7) | (head[9] & 0x7F);
            if (tagSize <= 0 || tagSize > 12 * 1024 * 1024) return null;

            int readLen = (int)Math.Min(tagSize, fs.Length - 10);
            if (readLen <= 0) return null;

            fs.Seek(10, SeekOrigin.Begin);
            byte[] buf = new byte[readLen];
            int got = fs.Read(buf, 0, readLen);
            if (verMajor <= 3 && (tagFlags & 0x80) != 0)
            {
                buf = DeUnsynchronize(buf, 0, got);
                got = buf.Length;
            }
            int pos = 0;

            if ((tagFlags & 0x40) != 0 && got >= 4)
            {
                int extSize = verMajor == 4
                    ? ((buf[0] & 0x7F) << 21) | ((buf[1] & 0x7F) << 14) | ((buf[2] & 0x7F) << 7) | (buf[3] & 0x7F)
                    : ((buf[0] << 24) | (buf[1] << 16) | (buf[2] << 8) | buf[3]) + 4;
                if (extSize > 0 && extSize < got) pos = extSize;
            }

            byte[] fallbackImg = null;
            int frameHeaderSize = verMajor == 2 ? 6 : 10;
            while (pos + frameHeaderSize <= got)
            {
                if (buf[pos] == 0) break;

                string frameId;
                int frameSize;
                byte frameFlag2 = 0;
                if (verMajor == 2)
                {
                    frameId = Encoding.ASCII.GetString(buf, pos, 3);
                    frameSize = (buf[pos + 3] << 16) | (buf[pos + 4] << 8) | buf[pos + 5];
                }
                else
                {
                    frameId = Encoding.ASCII.GetString(buf, pos, 4);
                    frameSize = verMajor == 4
                        ? ((buf[pos + 4] & 0x7F) << 21) | ((buf[pos + 5] & 0x7F) << 14) | ((buf[pos + 6] & 0x7F) << 7) | (buf[pos + 7] & 0x7F)
                        : (buf[pos + 4] << 24) | (buf[pos + 5] << 16) | (buf[pos + 6] << 8) | buf[pos + 7];
                    frameFlag2 = buf[pos + 9];
                }

                pos += frameHeaderSize;
                if (frameSize <= 0 || pos + frameSize > got) break;

                if (frameId == "APIC" || frameId == "PIC")
                {
                    byte[] frameBuf = buf;
                    int fStart = pos;
                    int fEnd = pos + frameSize;
                    if (verMajor == 4 && ((tagFlags & 0x80) != 0 || (frameFlag2 & 0x02) != 0))
                    {
                        frameBuf = DeUnsynchronize(buf, fStart, fEnd - fStart);
                        fStart = 0;
                        fEnd = frameBuf.Length;
                    }
                    // ID3v2.4 data-length indicator adds 4 bytes at start of frame body
                    if (verMajor == 4 && (frameFlag2 & 0x01) != 0 && fStart + 4 < fEnd)
                    {
                        fStart += 4;
                    }
                    int picType;
                    byte[] img = ParseId3PictureFrame(frameBuf, fStart, fEnd, frameId == "PIC", out picType);
                    if (img != null && img.Length >= 32)
                    {
                        if (picType == 3) return img; // Front Cover — preferred
                        if (fallbackImg == null) fallbackImg = img;
                    }
                }

                pos += frameSize;
            }

            return fallbackImg;
        }

        private static byte[] ParseId3PictureFrame(byte[] buf, int start, int end, bool isV22Pic, out int picType)
        {
            picType = -1;
            if (start + 4 >= end) return null;

            byte enc = buf[start];
            int p = start + 1;

            if (isV22Pic)
            {
                if (p + 3 >= end) return null;
                p += 3; // 3-char image format e.g. "JPG", "PNG"
            }
            else
            {
                // Null-terminated MIME string
                while (p < end && buf[p] != 0) p++;
                if (p >= end) return null;
                p++;
            }

            if (p >= end) return null;
            picType = buf[p++];

            // Null-terminated description (1 zero byte for enc 0/3; 2 zero bytes aligned for enc 1/2)
            if (enc == 1 || enc == 2)
            {
                while (p + 1 < end && !(buf[p] == 0 && buf[p + 1] == 0)) p += 2;
                if (p + 1 >= end) return null;
                p += 2;
            }
            else
            {
                while (p < end && buf[p] != 0) p++;
                if (p >= end) return null;
                p++;
            }

            int imgLen = end - p;
            if (imgLen < 32 || imgLen > 10 * 1024 * 1024) return null;

            byte[] result = new byte[imgLen];
            Buffer.BlockCopy(buf, p, result, 0, imgLen);
            return result;
        }

        private static byte[] ExtractFlacCoverArt(FileStream fs)
        {
            fs.Seek(4, SeekOrigin.Begin);
            byte[] hdr = new byte[4];
            byte[] fallback = null;

            for (int blocks = 0; blocks < 64; blocks++)
            {
                if (fs.Read(hdr, 0, 4) < 4) break;
                bool isLast = (hdr[0] & 0x80) != 0;
                int type = hdr[0] & 0x7F;
                int len = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
                if (len < 0 || len > 12 * 1024 * 1024) break;

                if (type == 6 && len >= 32) // PICTURE
                {
                    byte[] data = new byte[len];
                    if (fs.Read(data, 0, len) == len)
                    {
                        int picType;
                        byte[] img = ParseFlacPictureBlock(data, out picType);
                        if (img != null)
                        {
                            if (picType == 3) return img;
                            if (fallback == null) fallback = img;
                        }
                    }
                }
                else
                {
                    fs.Seek(len, SeekOrigin.Current);
                }

                if (isLast) break;
            }
            return fallback;
        }

        private static byte[] ParseFlacPictureBlock(byte[] data, out int picType)
        {
            picType = -1;
            if (data == null || data.Length < 32) return null;

            int p = 0;
            picType = ReadInt32BE(data, p); p += 4;
            int mimeLen = ReadInt32BE(data, p); p += 4;
            if (mimeLen < 0 || p + mimeLen + 4 > data.Length) return null;
            p += mimeLen;

            int descLen = ReadInt32BE(data, p); p += 4;
            if (descLen < 0 || p + descLen + 20 > data.Length) return null;
            p += descLen;

            p += 16; // width, height, depth, indexed colors
            int imgLen = ReadInt32BE(data, p); p += 4;
            if (imgLen < 32 || imgLen > 10 * 1024 * 1024 || p + imgLen > data.Length) return null;

            byte[] result = new byte[imgLen];
            Buffer.BlockCopy(data, p, result, 0, imgLen);
            return result;
        }

        private static byte[] ExtractOggCoverArt(FileStream fs)
        {
            byte[] packet = ReadOggCommentPacket(fs);
            if (packet == null || packet.Length < 16) return null;

            int offset;
            if (packet[0] == 3 &&
                packet[1] == (byte)'v' && packet[2] == (byte)'o' && packet[3] == (byte)'r' &&
                packet[4] == (byte)'b' && packet[5] == (byte)'i' && packet[6] == (byte)'s')
            {
                offset = 7;
            }
            else if (packet[0] == (byte)'O' && packet[1] == (byte)'p' && packet[2] == (byte)'u' && packet[3] == (byte)'s' &&
                packet[4] == (byte)'T' && packet[5] == (byte)'a' && packet[6] == (byte)'g' && packet[7] == (byte)'s')
            {
                offset = 8;
            }
            else
            {
                return null;
            }

            if (offset + 4 > packet.Length) return null;
            int vendorLen = BitConverter.ToInt32(packet, offset);
            int pos = offset + 4;
            if (vendorLen < 0 || pos + vendorLen + 4 > packet.Length) return null;
            pos += vendorLen;

            int count = BitConverter.ToInt32(packet, pos);
            pos += 4;
            if (count <= 0 || count > 2048) return null;

            const string keyPrefix = "METADATA_BLOCK_PICTURE=";
            byte[] fallback = null;
            for (int i = 0; i < count; i++)
            {
                if (pos + 4 > packet.Length) break;
                int strLen = BitConverter.ToInt32(packet, pos);
                pos += 4;
                if (strLen <= 0 || pos + strLen > packet.Length) break;

                if (strLen > keyPrefix.Length + 32)
                {
                    string prefix = Encoding.ASCII.GetString(packet, pos, keyPrefix.Length);
                    if (string.Equals(prefix, keyPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string b64 = Encoding.ASCII.GetString(packet, pos + keyPrefix.Length, strLen - keyPrefix.Length).Trim();
                            byte[] raw = Convert.FromBase64String(b64);
                            int picType;
                            byte[] img = ParseFlacPictureBlock(raw, out picType);
                            if (img != null)
                            {
                                if (picType == 3) return img;
                                if (fallback == null) fallback = img;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                pos += strLen;
            }
            return fallback;
        }

        private static byte[] ExtractMp4CoverArt(FileStream fs)
        {
            return FindMp4CoverInRange(fs, 0, fs.Length, 0);
        }

        private static byte[] FindMp4CoverInRange(FileStream fs, long rangeStart, long rangeEnd, int depth)
        {
            if (depth > 8 || rangeStart < 0 || rangeEnd > fs.Length || rangeStart + 8 > rangeEnd)
            {
                return null;
            }

            byte[] hdr = new byte[16];
            long pos = rangeStart;
            int boxes = 0;
            while (pos + 8 <= rangeEnd && boxes++ < 256)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                if (fs.Read(hdr, 0, 8) < 8) break;

                uint size32 = (uint)ReadInt32BE(hdr, 0);
                string type = Encoding.ASCII.GetString(hdr, 4, 4);
                long headerSize = 8;
                long boxSize = size32;

                if (size32 == 1)
                {
                    if (pos + 16 > rangeEnd || fs.Read(hdr, 8, 8) < 8) break;
                    long hi = (uint)ReadInt32BE(hdr, 8);
                    long lo = (uint)ReadInt32BE(hdr, 12);
                    boxSize = (hi << 32) | lo;
                    headerSize = 16;
                }
                else if (size32 == 0)
                {
                    boxSize = rangeEnd - pos;
                }

                if (boxSize < headerSize || pos + boxSize > rangeEnd) break;

                long payloadStart = pos + headerSize;
                long payloadEnd = pos + boxSize;

                if (type == "moov" || type == "udta" || type == "ilst")
                {
                    byte[] found = FindMp4CoverInRange(fs, payloadStart, payloadEnd, depth + 1);
                    if (found != null) return found;
                }
                else if (type == "meta")
                {
                    // MP4 "meta" FullBox has 4 bytes of version+flags before child atoms
                    if (payloadStart + 4 < payloadEnd)
                    {
                        byte[] found = FindMp4CoverInRange(fs, payloadStart + 4, payloadEnd, depth + 1);
                        if (found != null) return found;
                    }
                }
                else if (type == "covr")
                {
                    byte[] found = ReadMp4CovrData(fs, payloadStart, payloadEnd);
                    if (found != null) return found;
                }

                pos = payloadEnd;
            }
            return null;
        }

        private static byte[] ReadMp4CovrData(FileStream fs, long start, long end)
        {
            byte[] hdr = new byte[16];
            long pos = start;
            while (pos + 16 <= end)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                if (fs.Read(hdr, 0, 16) < 16) break;
                int atomSize = ReadInt32BE(hdr, 0);
                if (atomSize < 16 || pos + atomSize > end) break;
                if (hdr[4] == (byte)'d' && hdr[5] == (byte)'a' && hdr[6] == (byte)'t' && hdr[7] == (byte)'a')
                {
                    int imgLen = atomSize - 16;
                    if (imgLen >= 32 && imgLen <= 10 * 1024 * 1024)
                    {
                        byte[] img = new byte[imgLen];
                        if (fs.Read(img, 0, imgLen) == imgLen)
                        {
                            return img;
                        }
                    }
                }
                pos += atomSize;
            }
            return null;
        }

        private static int ReadInt32BE(byte[] buf, int offset)
        {
            return (buf[offset] << 24) | (buf[offset + 1] << 16) | (buf[offset + 2] << 8) | buf[offset + 3];
        }

        private static int IndexOfBytes(byte[] haystack, int haystackLen, byte[] needle, int startIndex)
        {
            int limit = haystackLen - needle.Length;
            for (int i = startIndex; i <= limit; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return i;
            }
            return -1;
        }
    }
}
