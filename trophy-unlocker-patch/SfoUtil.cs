// SfoUtil.cs — Reads and writes PS4 param.sfo correctly as UTF-8.
//
// Why it is needed: strings in PS4 param.sfo are UTF-8, but PS4_Tools'
// PARAM_SFO.SaveSFO() uses the system ANSI code page (GBK on Chinese Windows).
// A title such as "Unlocker for a Japanese game" would be corrupted when saved, breaking
// both the XMB display and pkg filename.
//
// Edit fields directly according to the SFO binary structure without touching other bytes,
// then read back and validate the result.
//
// SFO structure:
//   0x00 magic       u32  0x46535000 ("\0PSF")
//   0x04 version     u32
//   0x08 key_start   u32  Absolute key-table offset
//   0x0C data_start  u32  Absolute data-table offset
//   0x10 count       u32  Entry count
//   From 0x14, each entry is 16 bytes:
//     key_offset u16 (relative to key_start)
//     fmt        u16 (0x0404 for strings)
//     len        u32 (actual value length; strings include trailing NUL)
//     max_len    u32 (allocated length)
//     data_offset u32 (relative to data_start)
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TrophyUnlocker
{
    public static class SfoUtil
    {
        private const uint PSF_MAGIC = 0x46535000;

        // Diagnostic switches (unlocker.ini beside the exe):
        //   sfofix=1   Rewrite TITLE in param.sfo (off by default; testing showed rewriting causes PS4 install rejection).
        //   cidfix=1   Allow automatic CONTENT_ID reconstruction (off by default; log only).
        // Both are off by default, matching 1188bf4 (the version verified as installable).
        private static readonly bool Disabled = (ReadIni("sfofix") != "1");

        /// <summary>Whether to enable param.sfo rewriting. Default: false.</summary>
        public static bool Enabled
        {
            get { return !Disabled; }
        }

        /// <summary>Whether to allow automatic CONTENT_ID rewriting. Default: false; log only.</summary>
        public static bool CidFixEnabled
        {
            get { return ReadIni("cidfix") == "1"; }
        }

        private static string ReadIni(string key)
        {
            try
            {
                string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "unlocker.ini");
                if (!File.Exists(p))
                    return null;

                foreach (string line in File.ReadAllLines(p))
                {
                    string s = line.Trim();
                    if (s.Length == 0 || s.StartsWith("#"))
                        continue;
                    int eq = s.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    if (s.Substring(0, eq).Trim().ToLowerInvariant() != key)
                        continue;
                    return s.Substring(eq + 1).Trim();
                }
            }
            catch
            {
            }
            return null;
        }

        private sealed class Entry
        {
            public string Key;
            public ushort Fmt;
            public byte[] Data;
        }

        private static List<Entry> Parse(byte[] buf)
        {
            if (buf == null || buf.Length < 20)
                throw new InvalidDataException("SFO is too small");

            if (BitConverter.ToUInt32(buf, 0) != PSF_MAGIC)
                throw new InvalidDataException("Not an SFO file");

            uint keyStart  = BitConverter.ToUInt32(buf, 8);
            uint dataStart = BitConverter.ToUInt32(buf, 12);
            uint count     = BitConverter.ToUInt32(buf, 16);

            if (count > 512)
                throw new InvalidDataException("Invalid entry count: " + count);
            if (keyStart < 20 || keyStart >= buf.Length)
                throw new InvalidDataException("Invalid key-table offset");
            if (dataStart > buf.Length)
                throw new InvalidDataException("Invalid data-table offset");

            var list = new List<Entry>((int)count);
            for (int i = 0; i < count; i++)
            {
                int e = 20 + i * 16;
                if (e + 16 > buf.Length)
                    throw new InvalidDataException("Entry out of bounds");

                ushort keyOff  = BitConverter.ToUInt16(buf, e);
                ushort fmt     = BitConverter.ToUInt16(buf, e + 2);
                uint   len     = BitConverter.ToUInt32(buf, e + 4);
                uint   dataOff = BitConverter.ToUInt32(buf, e + 12);

                long kp = (long)keyStart + keyOff;
                if (kp >= buf.Length)
                    throw new InvalidDataException("Key out of bounds");

                int keyEnd = (int)kp;
                while (keyEnd < buf.Length && buf[keyEnd] != 0)
                    keyEnd++;

                long dp = (long)dataStart + dataOff;
                if (dp + len > buf.Length)
                    throw new InvalidDataException("Value out of bounds: " + len);

                Entry ne = new Entry();
                ne.Key = Encoding.ASCII.GetString(buf, (int)kp, keyEnd - (int)kp);
                ne.Fmt = fmt;
                ne.Data = new byte[len];
                Array.Copy(buf, (int)dp, ne.Data, 0, (int)len);
                list.Add(ne);
            }
            return list;
        }

        private static string Decode(byte[] data)
        {
            int n = Array.IndexOf(data, (byte)0);
            if (n < 0) n = data.Length;
            return Encoding.UTF8.GetString(data, 0, n);
        }

        /// <summary>Reads a string field; returns null if not found.</summary>
        public static string GetString(byte[] sfo, string key)
        {
            foreach (Entry en in Parse(sfo))
            {
                if (en.Key == key)
                    return Decode(en.Data);
            }
            return null;
        }

        /// <summary>Writes a string field as UTF-8; leaves the original file unchanged on failure.</summary>
        public static void SetString(string path, string key, string value)
        {
            if (Disabled)
                return;

            byte[] original = File.ReadAllBytes(path);
            byte[] output = SetStringInBytes(original, key, value);

            // Read back and validate; restore on invalid structure, never pass a broken SFO to the packaging tool.
            try
            {
                string back = GetString(output, key);
                if (back != value)
                    throw new InvalidDataException("Read-back verification mismatch");
            }
            catch
            {
                File.WriteAllBytes(path, original);
                throw;
            }

            File.WriteAllBytes(path, output);
        }

        private static byte[] SetStringInBytes(byte[] buf, string key, string value)
        {
            List<Entry> list = Parse(buf);
            int idx = list.FindIndex(x => x.Key == key);
            if (idx < 0)
                throw new InvalidDataException("Field not found: " + key);

            // String values must include a trailing NUL.
            list[idx].Data = Encoding.UTF8.GetBytes(value + "\0");

            // The key table and entry order are unchanged, so key offsets can be reconstructed as-is.
            var keys = new MemoryStream();
            var keyOffsets = new List<ushort>(list.Count);
            foreach (Entry en in list)
            {
                keyOffsets.Add((ushort)keys.Length);
                byte[] kb = Encoding.ASCII.GetBytes(en.Key);
                keys.Write(kb, 0, kb.Length);
                keys.WriteByte(0);
            }
            while (keys.Length % 4 != 0)
                keys.WriteByte(0);

            var data = new MemoryStream();
            var dataOffsets = new List<uint>(list.Count);
            foreach (Entry en in list)
            {
                dataOffsets.Add((uint)data.Length);
                data.Write(en.Data, 0, en.Data.Length);
                while (data.Length % 4 != 0)
                    data.WriteByte(0);
            }

            uint keyStart  = (uint)(20 + list.Count * 16);
            uint dataStart = keyStart + (uint)keys.Length;

            var outp = new MemoryStream();
            var bw = new BinaryWriter(outp);
            bw.Write(PSF_MAGIC);
            bw.Write(BitConverter.ToUInt32(buf, 4));   // Preserve version unchanged.
            bw.Write(keyStart);
            bw.Write(dataStart);
            bw.Write((uint)list.Count);

            for (int i = 0; i < list.Count; i++)
            {
                bw.Write(keyOffsets[i]);
                bw.Write(list[i].Fmt);
                bw.Write((uint)list[i].Data.Length);
                bw.Write((uint)list[i].Data.Length);
                bw.Write(dataOffsets[i]);
            }
            bw.Write(keys.ToArray());
            bw.Write(data.ToArray());
            bw.Flush();
            return outp.ToArray();
        }
    }
}
