using System;
using System.IO;
using System.Text;

namespace PkgStudio
{
    /// <summary>Writes logs to pkgstudio.log beside the exe; check this file if something goes wrong.</summary>
    internal static class Log
    {
        private static readonly object Gate = new object();

        public static string FilePath
        {
            get
            {
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pkgstudio.log");
            }
        }

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch
            {
                // A logging failure must never affect the main workflow.
            }
        }

        public static void Error(string where, Exception ex)
        {
            Write("[" + where + "] " + ex.GetType().Name + ": " + ex.Message);
            if (!string.IsNullOrEmpty(ex.StackTrace))
                Write("    " + ex.StackTrace.Replace("\r\n", "\r\n    "));
        }
    }
}
