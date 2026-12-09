using System;

namespace PkgStudio
{
    internal enum GameKind
    {
        Game,
        Update,
        Dlc,
        Unknown
    }

    internal class GameItem
    {
        public string Source;        // "PKG" / "FTP"
        public string Origin;        // File path or remote directory
        public string RootUrl;       // FTP root, e.g. ftp://192.168.1.10:2121/
        public string CacheDir;      // Directory extracted during PKG import (used to lazily load remaining files)
        public string Title;
        public string TitleId;
        public string ContentId;
        public string AppVer;
        public string Category;

        public GameKind Kind = GameKind.Unknown;

        public byte[] Param;
        public byte[] Nptitle;
        public byte[] Npbind;
        public byte[] Trophy;        // Main TRP (trophy00, or the lowest-numbered one if absent)
        public System.Collections.Generic.List<byte[]> Trophies;  // All trophyNN.trp files in the package (collections may have several)
        public byte[] Icon0;         // Game's own icon0.png, used as the unlocker icon background

        public bool Usable
        {
            get { return Kind == GameKind.Game; }
        }

        /// <summary>
        /// The two files required for packaging. TRP is optional: games with multiple commids or
        /// trophy groups already use no-trophy-trp (relying on definitions in /user/trophy/conf/
        /// on the console), so a package can be created without a TRP.
        /// Previously, requiring Trophy caused packages whose trophy numbering did not start at
        /// 00 (only trophy01/02) to be marked incomplete; already-read param/nptitle/npbind were
        /// discarded, and the importer then fell back to Orbis, which could not open them.
        /// </summary>
        public bool FilesLoaded
        {
            get { return Nptitle != null && Npbind != null; }
        }

        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case GameKind.Game: return "Game";
                    case GameKind.Update: return "Update";
                    case GameKind.Dlc: return "DLC";
                    default: return "Unknown";
                }
            }
        }

        public string StatusText
        {
            get
            {
                if (Kind == GameKind.Game) return "Packageable";
                if (Kind == GameKind.Unknown) return "Unrecognized category; unavailable";
                return "Unavailable (" + KindText + " cannot be used to create a trophy package)";
            }
        }

        /// <summary>CATEGORY is a two-character code in param.sfo: gd base game, gp update, ac add-on content.</summary>
        public static GameKind KindOf(string category)
        {
            if (string.IsNullOrEmpty(category))
                return GameKind.Unknown;

            switch (category.Trim().ToLowerInvariant())
            {
                case "gd": return GameKind.Game;
                case "gp": return GameKind.Update;
                case "ac": return GameKind.Dlc;
                case "gdd": return GameKind.Dlc;
                case "gdk": return GameKind.Dlc;
                case "gda": return GameKind.Dlc;
                default: return GameKind.Unknown;
            }
        }
    }
}
