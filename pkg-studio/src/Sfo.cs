using System;
using System.Collections.Generic;
using System.Text;

namespace PkgStudio
{
    /// <summary>
    /// Reads param.sfo and performs "equal-length in-place replacement".
    ///
    /// Only equal-length replacements are performed; no table structures are rebuilt. A previous
    /// attempt to rewrite param.sfo entirely caused the PS4 to reject the installation (CE-34629).
    /// TITLE_ID is 9 characters, and the same 9 characters are embedded in CONTENT_ID, so an
    /// equal-length replacement can be made in place without changing file size, offsets, or alignment.
    /// </summary>
    internal static class Sfo
    {
        private const uint Magic = 0x46535000;

        internal struct Field
        {
            public string Key;
            public int DataOffset;
            public int Len;
        }

        public static List<Field> Parse(byte[] buf)
        {
            if (buf == null || buf.Length < 20)
                throw new Exception("SFO is too small");

            if (BitConverter.ToUInt32(buf, 0) != Magic)
                throw new Exception("Not a param.sfo file (incorrect magic)");

            uint keyStart = BitConverter.ToUInt32(buf, 8);
            uint dataStart = BitConverter.ToUInt32(buf, 12);
            uint count = BitConverter.ToUInt32(buf, 16);

            if (count > 512 || keyStart >= buf.Length || dataStart > buf.Length)
                throw new Exception("Invalid SFO header");

            List<Field> list = new List<Field>();
            for (int i = 0; i < count; i++)
            {
                int e = 20 + i * 16;
                if (e + 16 > buf.Length)
                    throw new Exception("SFO entry out of bounds");

                ushort ko = BitConverter.ToUInt16(buf, e);
                uint len = BitConverter.ToUInt32(buf, e + 4);
                uint dOff = BitConverter.ToUInt32(buf, e + 12);

                int kp = (int)(keyStart + ko);
                if (kp < 0 || kp >= buf.Length)
                    throw new Exception("SFO key out of bounds");

                int ke = kp;
                while (ke < buf.Length && buf[ke] != 0)
                    ke++;

                long dp = (long)dataStart + dOff;
                if (dp + len > buf.Length)
                    throw new Exception("SFO value out of bounds");

                Field f = new Field();
                f.Key = Encoding.ASCII.GetString(buf, kp, ke - kp);
                f.DataOffset = (int)dp;
                f.Len = (int)len;
                list.Add(f);
            }
            return list;
        }

        public static string Get(byte[] buf, string key)
        {
            foreach (Field f in Parse(buf))
            {
                if (f.Key != key)
                    continue;

                int n = f.Len;
                while (n > 0 && buf[f.DataOffset + n - 1] == 0)
                    n--;
                return Encoding.UTF8.GetString(buf, f.DataOffset, n);
            }
            return null;
        }

        /// <summary>Replaces part of a field value in place with equal-length text, without changing structure or file size.</summary>
        public static void ReplaceInPlace(byte[] buf, string key, string oldText, string newText)
        {
            if (oldText == null || newText == null || oldText.Length != newText.Length)
                throw new Exception("Equal-length replacement requires old and new text to have the same length");

            foreach (Field f in Parse(buf))
            {
                if (f.Key != key)
                    continue;

                string cur = Encoding.UTF8.GetString(buf, f.DataOffset, f.Len);
                int idx = cur.IndexOf(oldText, StringComparison.Ordinal);
                if (idx < 0)
                    throw new Exception("Could not find " + oldText + " in field " + key);

                byte[] nb = Encoding.UTF8.GetBytes(newText);
                if (f.DataOffset + idx + nb.Length > buf.Length)
                    throw new Exception("Replacement is out of bounds");

                Buffer.BlockCopy(nb, 0, buf, f.DataOffset + idx, nb.Length);
                return;
            }
            throw new Exception("Field not found: " + key);
        }

        /// <summary>
        /// Replaces a UTF-8 string field with a new value: writes only the data area and updates
        /// used_len, without changing the key table, rebuilding the structure, or changing the
        /// file size. If the value does not fit, truncates at UTF-8 character boundaries.
        /// Uses the same approach as PrefixTitles; verified to install correctly on PS4.
        /// </summary>
        public static void SetString(byte[] buf, string key, string value)
        {
            if (buf == null || buf.Length < 20 || key == null || value == null)
                throw new Exception("Invalid SetString arguments");

            uint keyStart = BitConverter.ToUInt32(buf, 8);
            uint dataStart = BitConverter.ToUInt32(buf, 12);
            uint count = BitConverter.ToUInt32(buf, 16);
            if (count > 512)
                throw new Exception("Invalid SFO entry count");

            for (int i = 0; i < count; i++)
            {
                int e = 20 + i * 16;
                if (e + 16 > buf.Length)
                    break;

                ushort fmt = BitConverter.ToUInt16(buf, e + 2);
                if (fmt != 0x0204)                 // UTF-8 string fields only.
                    continue;

                ushort ko = BitConverter.ToUInt16(buf, e);
                uint max = BitConverter.ToUInt32(buf, e + 8);
                uint dOff = BitConverter.ToUInt32(buf, e + 12);

                int kp = (int)(keyStart + ko);
                long dp = (long)dataStart + dOff;
                if (kp < 0 || kp >= buf.Length || dp < 0 || dp + max > buf.Length || max == 0)
                    continue;

                int ke = kp;
                while (ke < buf.Length && buf[ke] != 0)
                    ke++;
                string k = Encoding.ASCII.GetString(buf, kp, ke - kp);
                if (k != key)
                    continue;

                StringBuilder sb = new StringBuilder();
                int usedBytes = 1;                 // Trailing NUL.
                foreach (char ch in value)
                {
                    int cb = Encoding.UTF8.GetByteCount(ch.ToString());
                    if (usedBytes + cb > max)
                        break;
                    sb.Append(ch);
                    usedBytes += cb;
                }
                byte[] nb = Encoding.UTF8.GetBytes(sb.ToString() + "\0");

                Array.Clear(buf, (int)dp, (int)max);
                Buffer.BlockCopy(nb, 0, buf, (int)dp, nb.Length);
                byte[] ul = BitConverter.GetBytes((uint)nb.Length);
                Buffer.BlockCopy(ul, 0, buf, e + 4, 4);
                return;
            }
            throw new Exception("String field not found: " + key);
        }

        /// <summary>
        /// Adds a prefix in place to all display-name fields (TITLE / STITLE / localized TITLE_xx fields).
        ///
        /// Writes only the data area and updates used_len; **does not change the key table,
        /// rebuild the structure, or change the file size**. Rewriting param.sfo entirely caused
        /// the PS4 to reject installations (CE-34629). If the value does not fit, truncates the
        /// original name at UTF-8 character boundaries to avoid splitting a character.
        /// </summary>
        public static int PrefixTitles(byte[] buf, string prefix)
        {
            if (buf == null || buf.Length < 20 || string.IsNullOrEmpty(prefix))
                return 0;

            uint keyStart = BitConverter.ToUInt32(buf, 8);
            uint dataStart = BitConverter.ToUInt32(buf, 12);
            uint count = BitConverter.ToUInt32(buf, 16);
            if (count > 512)
                return 0;

            int changed = 0;
            for (int i = 0; i < count; i++)
            {
                int e = 20 + i * 16;
                if (e + 16 > buf.Length)
                    break;

                ushort fmt = BitConverter.ToUInt16(buf, e + 2);
                if (fmt != 0x0204)                 // Modify UTF-8 string fields only.
                    continue;

                ushort ko = BitConverter.ToUInt16(buf, e);
                uint used = BitConverter.ToUInt32(buf, e + 4);
                uint max = BitConverter.ToUInt32(buf, e + 8);
                uint dOff = BitConverter.ToUInt32(buf, e + 12);

                int kp = (int)(keyStart + ko);
                long dp = (long)dataStart + dOff;
                if (kp < 0 || kp >= buf.Length || dp < 0 || dp + max > buf.Length || max == 0)
                    continue;

                int ke = kp;
                while (ke < buf.Length && buf[ke] != 0)
                    ke++;
                string key = Encoding.ASCII.GetString(buf, kp, ke - kp);
                if (!IsTitleKey(key))
                    continue;

                int n = (int)Math.Min(used, max);
                while (n > 0 && buf[(int)dp + n - 1] == 0)
                    n--;
                string cur = n > 0 ? Encoding.UTF8.GetString(buf, (int)dp, n) : "";

                // Skip values that already have the prefix (SFOs extracted from legacy unlockers
                // may contain "Trophy: XXX") to avoid generating "Trophy: Trophy: XXX".
                if (cur.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                byte[] nb = Encoding.UTF8.GetBytes(prefix + cur + "\0");
                if (nb.Length > max)
                {
                    // If the prefix itself does not fit, skip this field (STITLE can be only a few dozen bytes).
                    int pbytes = Encoding.UTF8.GetByteCount(prefix);
                    if (pbytes + 1 > max)
                        continue;

                    StringBuilder sb = new StringBuilder(prefix);
                    int usedBytes = pbytes;
                    foreach (char ch in cur)
                    {
                        int cb = Encoding.UTF8.GetByteCount(ch.ToString());
                        if (usedBytes + cb + 1 > max)
                            break;
                        sb.Append(ch);
                        usedBytes += cb;
                    }
                    nb = Encoding.UTF8.GetBytes(sb.ToString() + "\0");
                }

                Array.Clear(buf, (int)dp, (int)max);
                Buffer.BlockCopy(nb, 0, buf, (int)dp, nb.Length);
                byte[] ul = BitConverter.GetBytes((uint)nb.Length);
                Buffer.BlockCopy(ul, 0, buf, e + 4, 4);
                changed++;
            }
            return changed;
        }

        private static bool IsTitleKey(string key)
        {
            if (key == "TITLE" || key == "STITLE")
                return true;
            if (key == "TITLE_ID")
                return false;
            return key.StartsWith("TITLE_", StringComparison.Ordinal)
                || key.StartsWith("STITLE_", StringComparison.Ordinal);
        }

        /// <summary>Replaces an equal-length byte sequence in binary data (used for nptitle.dat).</summary>
        public static byte[] ReplaceBytes(byte[] data, byte[] oldBytes, byte[] newBytes)
        {
            if (oldBytes.Length != newBytes.Length)
                throw new Exception("nptitle replacement requires equal lengths");

            for (int i = 0; i + oldBytes.Length <= data.Length; i++)
            {
                bool hit = true;
                for (int j = 0; j < oldBytes.Length; j++)
                {
                    if (data[i + j] != oldBytes[j]) { hit = false; break; }
                }
                if (!hit)
                    continue;

                byte[] outBuf = (byte[])data.Clone();
                Buffer.BlockCopy(newBytes, 0, outBuf, i, newBytes.Length);
                return outBuf;
            }
            throw new Exception("Original Title ID not found in nptitle.dat");
        }
    }
}
