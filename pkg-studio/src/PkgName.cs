using System;
using System.IO;

namespace PkgStudio
{
    /// <summary>
    /// Extracts the Content ID / Title ID directly from the pkg filename.
    ///
    /// Official naming format:
    ///   HP0700-CUSA04986_00-PS4TOBERSERIA001-A0100-V0100.pkg
    ///   Service ID - TitleID_00 - Content name - Application version - Content version
    ///
    /// This avoids reading the file contents when adding it, so the Title ID and version are
    /// available immediately; actual extraction runs in the background.
    /// </summary>
    internal static class PkgName
    {
        public static string TitleId(string filePath)
        {
            string[] p = Split(filePath);
            if (p.Length < 2)
                return null;

            string s = p[1];
            int us = s.IndexOf('_');
            if (us > 0)
                s = s.Substring(0, us);

            s = s.Trim().ToUpperInvariant();
            return s.Length == 9 ? s : null;
        }

        public static string ContentId(string filePath)
        {
            string[] p = Split(filePath);
            if (p.Length < 3)
                return null;
            return p[0] + "-" + p[1] + "-" + p[2];
        }

        /// <summary>A0100 -> 01.00</summary>
        public static string AppVer(string filePath)
        {
            string[] p = Split(filePath);
            if (p.Length < 4)
                return null;
            return Dotted(p[3]);
        }

        /// <summary>V0100 -> 01.00</summary>
        public static string Version(string filePath)
        {
            string[] p = Split(filePath);
            if (p.Length < 5)
                return null;
            return Dotted(p[4]);
        }

        /// <summary>Content name, used as the temporary title until extraction completes</summary>
        public static string Label(string filePath)
        {
            string[] p = Split(filePath);
            if (p.Length >= 3 && p[2].Length > 0)
                return p[2];
            return Path.GetFileNameWithoutExtension(filePath);
        }

        private static string Dotted(string s)
        {
            s = s.Trim().ToUpperInvariant();
            if (s.Length < 5)
                return s;

            string digits = s.Substring(1);          // A0100 -> 0100
            if (digits.Length < 4)
                return digits;

            return digits.Substring(0, 2) + "." + digits.Substring(2, 2);
        }

        private static string[] Split(string filePath)
        {
            string name = Path.GetFileNameWithoutExtension(filePath);
            if (string.IsNullOrEmpty(name))
                return new string[0];
            return name.Split('-');
        }
    }
}
