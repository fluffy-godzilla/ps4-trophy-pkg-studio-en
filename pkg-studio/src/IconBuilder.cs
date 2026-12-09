using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace PkgStudio
{
    /// <summary>
    /// Generates icon0.png for the unlocker PKG: the game's cover is the background, with a trophy icon overlaid in the center.
    ///
    /// Outputs a fixed 512x512 PNG without alpha — this is the required format for PS4 icon0.png;
    /// the template's icon is also 512x512 and fully opaque. The gp4 already has a sce_sys/icon0.png
    /// entry, so only the file under CONTENTS needs to be replaced; the project file is unchanged.
    /// </summary>
    internal static class IconBuilder
    {
        private const int SizePx = 512;

        /// <summary>
        /// gameIcon = the game's icon0.png (from a local PKG or FTP), may be null;
        /// trophy = transparent trophy icon (template/icon1.png), if null the icon is unchanged;
        /// templateIcon = icon0.png extracted from the template, used as a fallback background
        /// when no game cover is available.
        /// Returns PNG bytes; returns null if no background or trophy assets are available, so the caller keeps the template unchanged.
        /// </summary>
        public static byte[] Compose(byte[] gameIcon, byte[] trophy, string templateIcon)
        {
            if (trophy == null || trophy.Length == 0)
                return null;

            Bitmap baseImg = LoadBitmap(gameIcon);
            bool fromGame = baseImg != null;

            if (baseImg == null && File.Exists(templateIcon))
            {
                try { baseImg = new Bitmap(templateIcon); }
                catch { baseImg = null; }
            }
            if (baseImg == null)
                return null;

            try
            {
                using (baseImg)
                using (Image cup = LoadBitmap(trophy))
                using (Bitmap canvas = new Bitmap(SizePx, SizePx, PixelFormat.Format24bppRgb))
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    if (cup == null)
                        return null;

                    g.Clear(Color.Black);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;

                    // 1. Scale the background proportionally, center-crop, and fill 512x512.
                    float k = Math.Max((float)SizePx / baseImg.Width, (float)SizePx / baseImg.Height);
                    float dw = baseImg.Width * k, dh = baseImg.Height * k;
                    g.DrawImage(baseImg,
                        new RectangleF((SizePx - dw) / 2f, (SizePx - dh) / 2f, dw, dh));

                    // 2. Overlay the trophy slightly above center, at about 64% of the image height (matching the reference).
                    float cupH = SizePx * 0.64f;
                    float cupK = cupH / cup.Height;
                    float cupW = cup.Width * cupK;
                    float cupX = (SizePx - cupW) / 2f;
                    float cupY = SizePx * 0.03f;

                    // Simple overlay: the reference shows the trophy directly on the cover, without a background disc.
                    g.DrawImage(cup, new RectangleF(cupX, cupY, cupW, cupH));

                    using (MemoryStream ms = new MemoryStream())
                    {
                        canvas.Save(ms, ImageFormat.Png);
                        return ms.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Icon composition failed (keeping template icon): " + ex.Message);
                return null;
            }
            finally
            {
                // For logging only: tell the caller where the background came from.
                Log.Write("Icon background: " + (fromGame ? "game icon0.png" : "template icon0.png"));
            }
        }

        /// <summary>Loads a byte array into a standalone Bitmap (independent of the MemoryStream lifetime).</summary>
        private static Bitmap LoadBitmap(byte[] data)
        {
            if (data == null || data.Length == 0)
                return null;
            try
            {
                using (MemoryStream ms = new MemoryStream(data))
                using (Image tmp = Image.FromStream(ms))
                    return new Bitmap(tmp);
            }
            catch
            {
                return null;
            }
        }
    }
}
