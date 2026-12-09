using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PkgStudio
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // Diagnostic mode: PkgStudio.exe --probe <pkg path> <output file>
            // Runs one PKG read without opening the UI and writes the results to a file for large-package verification.
            string[] args = Environment.GetCommandLineArgs();
            if (args.Length >= 3 && args[1] == "--probe")
            {
                Probe(args[2], args[3]);
                return;
            }

            // Fallback: log and display any unhandled exception (including those in BeginInvoke callbacks)
            // instead of silently crashing, so the user can see and diagnose the specific error.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                CrashLog("UI thread exception", e.Exception);
                MessageBox.Show("An error occurred (logged to " + CrashPath + "):\n\n" + e.Exception.Message,
                    "PkgStudio Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                CrashLog("Background thread exception", e.ExceptionObject as Exception);
            };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }

        private static void Probe(string pkg, string outFile)
        {
            StringBuilder sb = new StringBuilder();
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                GameItem it = new GameItem { Origin = pkg, Source = "PKG" };
                bool ok = PkgFast.Fill(it);
                sb.AppendLine("ok=" + ok);
                sb.AppendLine("elapsed_ms=" + watch.ElapsedMilliseconds);
                sb.AppendLine("title=" + it.Title);
                sb.AppendLine("title_id=" + it.TitleId);
                sb.AppendLine("category=" + it.Category);
                sb.AppendLine("files_loaded=" + it.FilesLoaded);
                sb.AppendLine("param=" + (it.Param == null ? "null" : it.Param.Length.ToString()));
                sb.AppendLine("nptitle=" + (it.Nptitle == null ? "null" : it.Nptitle.Length.ToString()));
                sb.AppendLine("npbind=" + (it.Npbind == null ? "null" : it.Npbind.Length.ToString()));
                sb.AppendLine("trophy=" + (it.Trophy == null ? "null" : it.Trophy.Length.ToString()));
                sb.AppendLine("trophies=" + (it.Trophies == null ? 0 : it.Trophies.Count));
                sb.AppendLine("sfo_magic=" + (it.Param == null ? "-" :
                    Encoding.ASCII.GetString(it.Param, 0, Math.Min(4, it.Param.Length))));
                sb.AppendLine("nptitle_head=" + Hex(it.Nptitle, 8));
                sb.AppendLine("npbind_head=" + Hex(it.Npbind, 8));
                sb.AppendLine("trophy_head=" + Hex(it.Trophy, 8));
            }
            catch (Exception ex)
            {
                sb.AppendLine("exception=" + ex);
            }
            try { File.WriteAllText(outFile, sb.ToString(), Encoding.UTF8); } catch { }
        }

        private static string Hex(byte[] b, int n)
        {
            if (b == null) return "null";
            StringBuilder s = new StringBuilder();
            for (int i = 0; i < Math.Min(n, b.Length); i++)
                s.Append(b[i].ToString("x2"));
            return s.ToString();
        }

        private static string CrashPath
        {
            get { return Path.Combine(Path.GetTempPath(), "pkgstudio-crash.log"); }
        }

        private static void CrashLog(string where, Exception ex)
        {
            try
            {
                string msg = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + where +
                             "\n" + (ex == null ? "(null)" : ex.ToString()) + "\n\n";
                File.AppendAllText(CrashPath, msg);
            }
            catch { }
        }
    }
}
