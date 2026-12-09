using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PkgStudio
{
    /// <summary>
    /// "Connected Unlocking" tool: connects directly to the PS4's GoldHEN FTP, reads
    /// trophy_local.db, and writes the unlock state and a custom timestamp for selected trophies.
    ///
    /// ★ Safety rules (verified in testing; see project log dated 2026-11-26):
    ///   Modify only unlocked / time_unlocked / time_unlocked_uc in tbl_trophy_flag,
    ///   and the five progress-statistic fields in tbl_trophy_title.
    ///   Never modify identity fields such as revision / conf_file_revision / title /
    ///   instsrc_digest: the service will detect a mismatch with conf/img and rebuild everything
    ///   (the first experiment failed this way).
    ///   Testing confirmed that changing only the fields above persists after a reboot and
    ///   opening the trophy screen; the UI shows the custom timestamps.
    ///
    /// ★ After writing, fully restart the PS4 (shut down and power on) and **do not launch this game first**.
    ///   Testing (2026-11-26, Flower / NPWR05426_00): after writing the db, entering the game
    ///   to view trophies caused the game to rebuild trophy data from the old trophy.img state,
    ///   resetting statistics to 0% within 67 seconds. The same write followed by a full reboot
    ///   (without touching the game) preserved 100%.
    ///   Launching the game triggers initialization / rewriting of the trophy data volume using
    ///   the current in-memory img. Similarly, opening the trophy application without rebooting
    ///   may be overwritten by the memory cache; a reboot is the only reliable method.
    ///
    /// ★ Before writing, always creates a .bak backup in /data/trophy_bak/; only processes
    ///   games/trophies explicitly selected by the user.
    /// ★ Does not modify trophy.img (encrypted volume) or connect to PSN (whose servers are authoritative).
    /// </summary>
    internal class TrophyEditor : Form
    {
        private const string DB_REMOTE = "/user/home/10000000/trophy/db/trophy_local.db";
        /// <summary>Backups are kept here for easy cleanup; this is outside the trophy directory so they are not mixed with system files.</summary>
        private const string BACKUP_DIR = "/data/trophy_bak";
        private static readonly string[] UIDS = { "10000000", "10000002", "10000004", "1d8fccf0" };

        private TextBox txtHost;
        private Button btnConnect;
        private ListBox lstGame;
        private DataGridView grid;
        private TextBox txtTime;
        private DateTimePicker dtp;
        private Button btnApplyTime;
        private Button btnImport;
        private Button btnWrite;
        private CheckBox chkPlatinum;
        private CheckBox chkKeepTime;
        private ToolStripStatusLabel lblStatus;
        private TextBox txtLog;

        private string localDb;                 // Local copy of the downloaded db.
        private string selectedNp;              // Currently selected trophy_title_id.
        private bool dirty;                     // Whether there are unsaved changes.

        private class TrophyRow
        {
            public int TrophyId;
            public string Grade;
            public string Title;
            public bool Unlocked;
            public string Time;       // PS4 format "2024-03-15T12:34:56.00Z".
            public string Revision;   // Read-only, for display.
            // Original console state when read; used to decide whether to skip when the "do not overwrite" option is checked.
            public bool OrigUnlocked;
            public string OrigTime;
        }
        private readonly List<TrophyRow> rows = new List<TrophyRow>();

        public TrophyEditor(string host)
        {
            Text = "Connected Unlocking · PS4 Trophy Timestamp Editor";
            ClientSize = new Size(1060, 720);
            MinimumSize = new Size(1076, 760);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);

            BuildUi();
            if (!string.IsNullOrWhiteSpace(host)) txtHost.Text = host.Trim();
            Log("Tip: click \"Connect and Read\", select a game → select trophies → enter a time → write to the PS4");
            Log("Safety: only unlock states and timestamps are changed; identity fields are untouched. Backups are stored in " + BACKUP_DIR + "/");
            Log("Important: fully restart the PS4 after writing. Do not launch the game first, or progress will reset to 0.");
        }

        private void BuildUi()
        {
            // ---- Top bar: IP + connection ----
            Panel top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 52;
            top.BackColor = Color.FromArgb(247, 249, 252);
            top.Padding = new Padding(12, 10, 12, 8);

            Label ipLabel = new Label { Text = "PS4 IP", AutoSize = true, Location = new Point(14, 15) };
            txtHost = new TextBox { Text = "192.168.1.10", Width = 140, Location = new Point(62, 11), BorderStyle = BorderStyle.FixedSingle };
            btnConnect = MakeBtn("Connect and Read", false);
            btnConnect.Location = new Point(212, 8);
            btnConnect.Click += OnConnect;

            Button btnRefresh = MakeBtn("Read Again", false);
            btnRefresh.Location = new Point(330, 8);
            btnRefresh.Click += delegate { if (File.Exists(localDb)) LoadGames(); else OnConnect(null, null); };

            top.Controls.Add(ipLabel);
            top.Controls.Add(txtHost);
            top.Controls.Add(btnConnect);
            top.Controls.Add(btnRefresh);

            // ---- Main: game list on left / trophy table in center / time editor on right ----
            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.Padding = new Padding(12, 8, 12, 8);

            // ---- Left: trophy sets found over FTP ----
            Label gameLbl = new Label { Text = "Games (Trophy Sets)", AutoSize = true, Location = new Point(14, 8) };
            lstGame = new ListBox();
            lstGame.Location = new Point(14, 30);
            lstGame.Size = new Size(252, 570);
            lstGame.IntegralHeight = false;
            lstGame.BorderStyle = BorderStyle.FixedSingle;
            lstGame.HorizontalScrollbar = true;
            lstGame.SelectedIndexChanged += OnGameChanged;
            body.Controls.Add(gameLbl);
            body.Controls.Add(lstGame);

            // ---- Center: trophy details ----
            grid = new DataGridView();
            grid.Location = new Point(276, 30);
            grid.Size = new Size(474, 570);
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.ReadOnly = true;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = false;
            grid.BackgroundColor = Color.White;
            grid.BorderStyle = BorderStyle.FixedSingle;
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "id", HeaderText = "ID", Width = 40 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "grade", HeaderText = "Grade", Width = 42 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "title", HeaderText = "Trophy Name", Width = 180 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "unlocked", HeaderText = "Status", Width = 56 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "time", HeaderText = "Unlock Time (UTC)", Width = 136 });
            grid.SelectionChanged += OnRowSelected;
            body.Controls.Add(grid);

            // Right-side editor
            int rx = 762;
            Label editLbl = new Label { Text = "Edit Time (local time zone; converted to UTC when written)", AutoSize = true, Location = new Point(rx, 30) };
            body.Controls.Add(editLbl);

            Label dateLbl = new Label { Text = "Date", AutoSize = true, Location = new Point(rx, 64) };
            dtp = new DateTimePicker { Format = DateTimePickerFormat.Short, Location = new Point(rx + 46, 60), Width = 150 };
            body.Controls.Add(dateLbl);
            body.Controls.Add(dtp);

            Label timeLbl = new Label { Text = "Time", AutoSize = true, Location = new Point(rx, 98) };
            txtTime = new TextBox { Text = "12:34:56", Width = 100, Location = new Point(rx + 46, 94), BorderStyle = BorderStyle.FixedSingle };
            body.Controls.Add(timeLbl);
            body.Controls.Add(txtTime);

            Label fmtLbl = new Label { Text = "Format HH:mm:ss (24-hour)", AutoSize = true, ForeColor = Color.Gray, Location = new Point(rx + 152, 98) };
            body.Controls.Add(fmtLbl);

            btnApplyTime = MakeBtn("Apply to Selected Trophy", true);
            btnApplyTime.Location = new Point(rx, 136);
            btnApplyTime.Click += OnApplyTime;
            body.Controls.Add(btnApplyTime);

            chkPlatinum = new CheckBox { Text = "Allow Platinum Unlock (use caution)", AutoSize = true, Location = new Point(rx, 178), Checked = false };
            body.Controls.Add(chkPlatinum);

            chkKeepTime = new CheckBox();
            chkKeepTime.Text = "Do not overwrite time for unlocked trophies (keep existing time)";
            chkKeepTime.AutoSize = true;
            chkKeepTime.Checked = true;
            chkKeepTime.Location = new Point(rx, 204);
            chkKeepTime.CheckedChanged += delegate { RedrawRows(); };
            body.Controls.Add(chkKeepTime);

            btnImport = MakeBtn("Import Times from CSV...", false);
            btnImport.Location = new Point(rx, 234);
            btnImport.Click += OnImport;
            body.Controls.Add(btnImport);

            Label tips = new Label();
            tips.Text = "CSV format (one per line): ID,YYYY-MM-DD HH:mm:ss\n1,2024-03-15 12:34:56\n2,2024-03-16 09:00:00\n\nA header row is allowed and skipped automatically.\nTime uses local time zone and is converted to UTC when written.\nPlatinum is skipped by default; check the option to allow it.\nLight blue row = already unlocked.";
            tips.Location = new Point(rx, 274);
            tips.Size = new Size(290, 140);
            tips.ForeColor = Color.FromArgb(70, 78, 90);
            body.Controls.Add(tips);

            btnWrite = MakeBtn("Write to PS4 (Auto Backup)", true);
            btnWrite.Location = new Point(rx, 424);
            btnWrite.Size = new Size(290, 42);
            btnWrite.Click += OnWrite;
            body.Controls.Add(btnWrite);

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.Location = new Point(rx, 478);
            txtLog.Size = new Size(290, 122);
            txtLog.BackColor = Color.FromArgb(250, 250, 250);
            body.Controls.Add(txtLog);

            Controls.Add(body);
            Controls.Add(top);

            StatusStrip status = new StatusStrip();
            lblStatus = new ToolStripStatusLabel("Ready");
            status.Items.Add(lblStatus);
            Controls.Add(status);
        }

        private static Button MakeBtn(string text, bool primary)
        {
            Button b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(0, 30), Cursor = Cursors.Hand, FlatStyle = FlatStyle.Flat };
            b.Padding = new Padding(12, 2, 12, 2);
            b.FlatAppearance.BorderSize = 1;
            if (primary)
            {
                b.BackColor = Color.FromArgb(47, 111, 237);
                b.ForeColor = Color.White;
                b.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
                b.FlatAppearance.BorderColor = Color.FromArgb(36, 92, 205);
            }
            else
            {
                b.BackColor = Color.White;
                b.ForeColor = Color.FromArgb(32, 38, 48);
                b.FlatAppearance.BorderColor = Color.FromArgb(196, 202, 212);
            }
            return b;
        }

        private void Log(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg;
            if (!IsHandleCreated) return;
            if (txtLog.InvokeRequired) { txtLog.BeginInvoke(new Action(() => txtLog.AppendText(line + "\r\n"))); return; }
            txtLog.AppendText(line + "\r\n");
        }

        private void Status(string s)
        {
            // ToolStripStatusLabel is not a Control and has no InvokeRequired; use the Form to check instead.
            if (!IsHandleCreated) return;
            if (InvokeRequired) { BeginInvoke(new Action(() => lblStatus.Text = s)); return; }
            lblStatus.Text = s;
        }

        /// <summary>Dialogs must be shown on the UI thread; switches back to it when called from a background thread.</summary>
        private void ShowError(string msg, string title)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => MessageBox.Show(this, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Error))); return; }
            MessageBox.Show(this, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void ShowInfo(string msg, string title)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => MessageBox.Show(this, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Information))); return; }
            MessageBox.Show(this, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------------- FTP ----------------
        private static FtpWebRequest Req(string host, string path, string method)
        {
            FtpWebRequest r = (FtpWebRequest)WebRequest.Create("ftp://" + host + ":2121" + path);
            r.Method = method;
            r.Credentials = new NetworkCredential("anonymous", "anonymous");
            r.UseBinary = true;
            r.KeepAlive = false;
            r.Timeout = 60000;
            r.ReadWriteTimeout = 60000;
            return r;
        }

        private static void FtpDownload(string host, string remote, string local)
        {
            FtpWebRequest r = Req(host, remote, WebRequestMethods.Ftp.DownloadFile);
            using (FtpWebResponse resp = (FtpWebResponse)r.GetResponse())
            using (Stream src = resp.GetResponseStream())
            using (FileStream dst = File.Create(local))
                src.CopyTo(dst);
        }

        private static void FtpUpload(string host, string remote, string local)
        {
            FtpWebRequest r = Req(host, remote, WebRequestMethods.Ftp.UploadFile);
            using (FileStream src = File.OpenRead(local))
            using (Stream dst = r.GetRequestStream())
                src.CopyTo(dst);
            using (FtpWebResponse resp = (FtpWebResponse)r.GetResponse())
                if (resp.StatusCode != FtpStatusCode.CommandOK && resp.StatusCode != FtpStatusCode.ClosingData)
                    throw new Exception("Upload returned " + resp.StatusCode);
        }

        private static bool FtpExists(string host, string remote)
        {
            try
            {
                FtpWebRequest r = Req(host, remote, WebRequestMethods.Ftp.GetFileSize);
                using (FtpWebResponse resp = (FtpWebResponse)r.GetResponse()) { }
                return true;
            }
            catch { return false; }
        }

        /// <summary>Creates a directory; most FTP servers return 550 if it already exists, which is ignored.</summary>
        private static void FtpMkdir(string host, string remoteDir)
        {
            try
            {
                FtpWebRequest r = Req(host, remoteDir, WebRequestMethods.Ftp.MakeDirectory);
                using (FtpWebResponse resp = (FtpWebResponse)r.GetResponse()) { }
            }
            catch { }
        }

        /// <summary>Finds a uid with a trophy/db directory (usually 10000000).</summary>
        private string FindUid(string host)
        {
            foreach (string uid in UIDS)
            {
                try
                {
                    FtpWebRequest r = Req(host, "/user/home/" + uid + "/trophy/db/trophy_local.db", WebRequestMethods.Ftp.GetFileSize);
                    using (FtpWebResponse resp = (FtpWebResponse)r.GetResponse())
                    {
                        if (resp.ContentLength > 0) return uid;
                    }
                }
                catch { }
            }
            throw new Exception("trophy_local.db was not found in any of the " + UIDS.Length + " user directories");
        }

        // ---------------- Connect / Read ----------------
        private void OnConnect(object sender, EventArgs e)
        {
            string host = txtHost.Text.Trim();
            if (host.Length == 0) { MessageBox.Show("Enter the PS4 IP address first", "Connected Unlocking"); return; }

            btnConnect.Enabled = false;
            Status("Connecting...");
            Task.Run(() =>
            {
                try
                {
                    string uid = FindUid(host);
                    Log("Found user directory: " + uid);

                    string tmp = Path.Combine(Path.GetTempPath(), "pkgstudio", "trophy_edit");
                    Directory.CreateDirectory(tmp);
                    string local = Path.Combine(tmp, "trophy_local.db");
                    FtpDownload(host, "/user/home/" + uid + "/trophy/db/trophy_local.db", local);
                    Log("Downloaded trophy_local.db (" + new FileInfo(local).Length + " bytes)");

                    BeginInvoke(new Action(() =>
                    {
                        // ★ Exceptions in UI-thread callbacks must be caught here; otherwise WinForms crashes the process.
                        try
                        {
                            localDb = local;
                            dirty = false;
                            LoadGames();
                            Status("Connected to " + host + " · " + uid);
                        }
                        catch (Exception ex)
                        {
                            Log("Failed to read trophy database: " + ex.Message);
                            Status("Read failed");
                            ShowError("Failed to read trophy database:\n" + ex.Message + "\n\nSee the log at the lower right.", "Read failed");
                        }
                    }));
                }
                catch (Exception ex)
                {
                    Log("Connection failed: " + ex.Message);
                    BeginInvoke(new Action(() => { Status("Connection failed"); ShowError(ex.Message, "Connection failed"); }));
                }
                finally { BeginInvoke(new Action(() => btnConnect.Enabled = true)); }
            });
        }

        private void LoadGames()
        {
            lstGame.Items.Clear();
            rows.Clear();
            grid.Rows.Clear();
            selectedNp = null;

            using (Sqlite3 db = new Sqlite3(localDb, true))
            {
                var t = db.Query("SELECT trophy_title_id, title, trophy_num, unlocked_trophy_num FROM tbl_trophy_title ORDER BY title COLLATE NOCASE");
                for (int i = 1; i < t.Count; i++)
                {
                    string np = t[i][0];
                    string name = t[i][1];
                    string n = t[i][2], u = t[i][3];
                    lstGame.Items.Add(new GameEntry(np, name + "  " + u + "/" + n));
                }
            }
            Log("Read " + lstGame.Items.Count + " trophy sets");
            if (lstGame.Items.Count > 0) lstGame.SelectedIndex = 0;
        }

        private class GameEntry
        {
            public readonly string Np;
            public readonly string Label;
            public GameEntry(string np, string label) { Np = np; Label = label; }
            public override string ToString() { return Label; }
        }

        private void OnGameChanged(object sender, EventArgs e)
        {
            if (lstGame.SelectedItem == null) return;
            GameEntry ge = (GameEntry)lstGame.SelectedItem;
            selectedNp = ge.Np;
            LoadTrophies();
            Status(ge.Np + " · " + ge.Label);
        }

        private void LoadTrophies()
        {
            grid.Rows.Clear();
            rows.Clear();
            using (Sqlite3 db = new Sqlite3(localDb, true))
            {
                // Parameterization is not practical (get_table accepts only complete SQL statements);
                // np comes from the database itself and is safe.
                var t = db.Query("SELECT trophyid, grade, title, unlocked, time_unlocked, revision " +
                                 "FROM tbl_trophy_flag WHERE trophy_title_id='" + Esc(selectedNp) + "' ORDER BY trophyid");
                for (int i = 1; i < t.Count; i++)
                {
                    var r = new TrophyRow
                    {
                        TrophyId = int.Parse(t[i][0]),
                        Grade = GradeName(t[i][1]),
                        Title = t[i][2],
                        Unlocked = t[i][3] == "1",
                        Time = t[i][4],
                        Revision = t[i][5],
                        OrigUnlocked = t[i][3] == "1",
                        OrigTime = t[i][4]
                    };
                    rows.Add(r);
                    int idx = grid.Rows.Add(r.TrophyId.ToString(), r.Grade, r.Title,
                        r.Unlocked ? "Unlocked" : "Locked", r.Unlocked ? ToLocal(r.Time) : "");
                    // Highlight already-unlocked trophies in light blue; they are protected when "do not overwrite" is checked.
                    if (r.OrigUnlocked) grid.Rows[idx].DefaultCellStyle.BackColor = Color.FromArgb(232, 240, 254);
                }
            }
            Status("Loaded " + rows.Count + " trophies");
        }

        private static string Esc(string s) { return (s ?? "").Replace("'", "''"); }

        private static string GradeName(string g)
        {
            switch (g)
            {
                case "1": return "Platinum";
                case "2": return "Gold";
                case "3": return "Silver";
                case "4": return "Bronze";
                default: return g;
            }
        }

        /// <summary>Converts a UTC string stored by PS4 to local time for display.</summary>
        private static string ToLocal(string utc)
        {
            DateTime d;
            if (DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
                return d.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            return utc;
        }

        private void OnRowSelected(object sender, EventArgs e)
        {
            if (grid.SelectedRows.Count == 0) return;
            int idx = grid.SelectedRows[0].Index;
            if (idx < 0 || idx >= rows.Count) return;
            TrophyRow r = rows[idx];
            if (r.Unlocked && !string.IsNullOrEmpty(r.Time))
            {
                DateTime d;
                if (DateTime.TryParse(r.Time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
                {
                    d = d.ToLocalTime();
                    dtp.Value = d.Date;
                    txtTime.Text = d.ToString("HH:mm:ss");
                }
            }
        }

        // ---------------- Apply time / Import ----------------
        private void OnApplyTime(object sender, EventArgs e)
        {
            if (grid.SelectedRows.Count == 0) { MessageBox.Show("Select a trophy first"); return; }
            int idx = grid.SelectedRows[0].Index;
            TrophyRow r = rows[idx];

            DateTime local;
            if (!DateTime.TryParseExact(txtTime.Text.Trim(), "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out local))
            {
                MessageBox.Show("Time must use the HH:mm:ss format, e.g. 12:34:56", "Invalid Format");
                return;
            }
            DateTime stamp = dtp.Value.Date.Add(local.TimeOfDay);

            if (r.TrophyId == 0 || r.Grade == "Platinum")
            {
                if (!chkPlatinum.Checked)
                {
                    MessageBox.Show("This is a Platinum trophy and is skipped by default (the system awards it automatically after all other trophies are earned).\nTo write it anyway, enable \"Allow Platinum Unlock\".", "Platinum Trophy");
                    return;
                }
            }

            if (chkKeepTime.Checked && r.OrigUnlocked)
            {
                MessageBox.Show("\"" + r.Title + "\" was already unlocked on the console.\n\n" +
                                "\"Do not overwrite time for unlocked trophies\" is enabled, so its existing time is kept and this change is skipped.\n" +
                                "To change its time, uncheck that option first.", "Already Unlocked · Skipped");
                return;
            }

            r.Unlocked = true;
            r.Time = ToUtc(stamp);
            dirty = true;
            RefreshRow(idx);
            Log("Marked as unlocked: ID=" + r.TrophyId + " \"" + r.Title + "\" → " + r.Time);
        }

        private static string ToUtc(DateTime local)
        {
            DateTime utc = local.ToUniversalTime();
            return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.00'Z'", CultureInfo.InvariantCulture);
        }

        private void RedrawRows()
        {
            for (int i = 0; i < rows.Count && i < grid.Rows.Count; i++) RefreshRow(i);
        }

        private void RefreshRow(int idx)
        {
            TrophyRow r = rows[idx];
            grid.Rows[idx].Cells[3].Value = r.Unlocked ? "Unlocked" : "Locked";
            grid.Rows[idx].Cells[4].Value = r.Unlocked ? ToLocal(r.Time) : "";
            bool guarded = chkKeepTime.Checked && r.OrigUnlocked;
            grid.Rows[idx].DefaultCellStyle.BackColor = guarded
                ? Color.FromArgb(232, 240, 254)
                : (r.Unlocked ? Color.FromArgb(235, 250, 235) : Color.White);
        }

        private void OnImport(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Import Times from CSV";
                dlg.Filter = "CSV files|*.csv|Text files|*.txt|All files|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                int applied = 0, skipped = 0, kept = 0;
                var lines = File.ReadAllLines(dlg.FileName, Encoding.UTF8);
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                    string[] parts = line.Split(',');
                    if (parts.Length < 2) { skipped++; continue; }
                    int id;
                    if (!int.TryParse(parts[0].Trim(), out id)) { skipped++; continue; } // Skip header automatically.
                    DateTime local;
                    if (!DateTime.TryParse(parts[1].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out local)) { skipped++; continue; }

                    TrophyRow r = rows.Find(x => x.TrophyId == id);
                    if (r == null) { skipped++; continue; }
                    if ((r.TrophyId == 0 || r.Grade == "Platinum") && !chkPlatinum.Checked) { skipped++; continue; }
                    if (chkKeepTime.Checked && r.OrigUnlocked) { kept++; continue; }   // Already unlocked: keep the original time.

                    r.Unlocked = true;
                    r.Time = ToUtc(local);
                    applied++;
                    RefreshRow(rows.IndexOf(r));
                }
                if (applied > 0) dirty = true;
                string keepNote = kept > 0 ? ("\n" + kept + " were already unlocked and kept their original time.") : "";
                Log("Import complete: applied " + applied + ", skipped " + skipped + ", already-unlocked trophies kept " + kept);
                MessageBox.Show("Import complete: applied " + applied + ", skipped " + skipped + "." + keepNote, "Import CSV");
            }
        }

        // ---------------- Write ----------------
        private void OnWrite(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(localDb)) { MessageBox.Show("Connect and read first"); return; }
            if (string.IsNullOrEmpty(selectedNp)) { MessageBox.Show("Select a game first"); return; }
            if (!dirty) { MessageBox.Show("There are no changes to write"); return; }

            int unlockCount = rows.FindAll(r => r.Unlocked).Count;
            int keepCount = chkKeepTime.Checked ? rows.FindAll(r => r.OrigUnlocked).Count : 0;
            if (MessageBox.Show(this,
                "Write changes for game [" + selectedNp + "]?\n" +
                "  " + rows.Count + " trophies; " + unlockCount + " marked unlocked (including manually entered / imported times)\n" +
                (keepCount > 0 ? "  " + keepCount + " were already unlocked and will keep their original time\n" : "") + "\n" +
                "The database will be backed up to " + BACKUP_DIR + "/ before writing.\n" +
                "Only unlock states and timestamps are changed; identity fields are untouched.\n\n" +
                "★ After writing, fully restart the PS4. Do not launch this game first.\n" +
                "Launching the game rebuilds trophy data from the old img and resets new unlocks to 0.\n\n" +
                "Proceed with write?", "Write to PS4", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            btnWrite.Enabled = false;
            Status("Writing...");
            string host = txtHost.Text.Trim();
            Task.Run(() =>
            {
                try
                {
                    string uid = FindUid(host);
                    string remote = "/user/home/" + uid + "/trophy/db/trophy_local.db";
                    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    // Store backups in /data/trophy_bak/, outside the trophy directory for easy cleanup.
                    string backup = BACKUP_DIR + "/trophy_local_" + selectedNp + "_" + stamp + ".db";

                    // 1) Download the latest copy from the console to avoid overwriting changes made in the meantime.
                    string fresh = Path.Combine(Path.GetDirectoryName(localDb), "fresh_" + stamp + ".db");
                    FtpDownload(host, remote, fresh);
                    Log("Downloaded the latest console db for merging changes");

                    // 2) Keep a backup on the console (create the directory if needed).
                    FtpMkdir(host, BACKUP_DIR);
                    FtpUpload(host, backup, fresh);
                    Log("Console backup: " + backup);

                    // 3) Modify only the necessary fields in the latest copy.
                    using (Sqlite3 db = new Sqlite3(fresh))
                    {
                        // Confirm the game record exists (it must be a real record registered by the system).
                        string exists = db.Scalar("SELECT COUNT(*) FROM tbl_trophy_title WHERE trophy_title_id='" + Esc(selectedNp) + "'");
                        if (exists != "1") throw new Exception("Game record is missing or duplicated; write refused (launch the game once so the system can register it)");

                        // The trophy data volume must have been initialized by the system; otherwise the write will be overwritten as an empty volume.
                        if (!FtpExists(host, "/user/home/" + uid + "/trophy/data/" + selectedNp + "/trophy.img"))
                            throw new Exception("This game has no trophy.img (the system has not initialized its trophy data).\nLaunch the game once and exit before writing.");

                        // Use the actual console state at write time (it may have changed since the database was read).
                        var curUnlocked = new Dictionary<int, bool>();
                        var ct = db.Query("SELECT trophyid, unlocked FROM tbl_trophy_flag WHERE trophy_title_id='" + Esc(selectedNp) + "'");
                        for (int i = 1; i < ct.Count; i++)
                            curUnlocked[int.Parse(ct[i][0])] = ct[i][1] == "1";

                        int keptRows = 0;
                        foreach (TrophyRow r in rows)
                        {
                            bool wasUnlocked = curUnlocked.ContainsKey(r.TrophyId) && curUnlocked[r.TrophyId];
                            // If "do not overwrite time" is checked, leave trophies already unlocked on the console unchanged.
                            if (chkKeepTime.Checked && wasUnlocked) { keptRows++; continue; }
                            if (!r.Unlocked) continue;
                            // ★ Modify only unlocked + the two timestamp fields; do not touch revision, etc.
                            db.Exec("UPDATE tbl_trophy_flag SET unlocked=1, " +
                                    "time_unlocked='" + Esc(r.Time) + "', " +
                                    "time_unlocked_uc='" + Esc(UcTime(r.Time)) + "' " +
                                    "WHERE trophy_title_id='" + Esc(selectedNp) + "' AND trophyid=" + r.TrophyId);
                        }

                        // Recalculate title statistics from the actual post-write unlocked set (including trophies already unlocked on the console).
                        int unlocked = 0, plat = 0, gold = 0, silver = 0, bronze = 0;
                        foreach (TrophyRow r in rows)
                        {
                            bool on = r.Unlocked || (curUnlocked.ContainsKey(r.TrophyId) && curUnlocked[r.TrophyId]);
                            if (!on) continue;
                            unlocked++;
                            if (r.Grade == "Platinum") plat++;
                            else if (r.Grade == "Gold") gold++;
                            else if (r.Grade == "Silver") silver++;
                            else if (r.Grade == "Bronze") bronze++;
                        }
                        // progress is an integer percentage.
                        int total = rows.Count;
                        int progress = total > 0 ? (int)Math.Round(unlocked * 100.0 / total) : 0;
                        db.Exec("UPDATE tbl_trophy_title SET progress=" + progress +
                                ", unlocked_trophy_num=" + unlocked +
                                ", unlocked_platinum_num=" + plat +
                                ", unlocked_gold_num=" + gold +
                                ", unlocked_silver_num=" + silver +
                                ", unlocked_bronze_num=" + bronze +
                                ", sync_req_num=" + unlocked +
                                ", sync_pending_num=" + unlocked +
                                " WHERE trophy_title_id='" + Esc(selectedNp) + "'");
                        Log("Statistics: " + unlocked + "/" + total + " = " + progress + "%");
                        if (keptRows > 0) Log("Kept original times: " + keptRows + " already-unlocked trophies were not overwritten");
                    }

                    // 4) Validate integrity, then upload.
                    using (Sqlite3 db = new Sqlite3(fresh, true))
                    {
                        string ic = db.Scalar("PRAGMA integrity_check");
                        if (ic != "ok") throw new Exception("Integrity check failed after writing: " + ic);
                    }
                    FtpUpload(host, remote, fresh);
                    Log("✅ Write complete. Fully restart the PS4 now; do not launch the game before restarting (or img will reset progress to 0).");
                    BeginInvoke(new Action(() =>
                    {
                        dirty = false;
                        Status("Write complete");
                        ShowInfo("Write complete!\n\n" +
                                 "① Fully restart the PS4 now (shut down and power on; do not use Rest Mode)\n" +
                                 "② Do not launch this game or open the trophy application before restarting\n" +
                                 "   Launching the game rebuilds trophy data from the old img and resets progress to 0\n" +
                                 "③ After startup, open the trophy application to check\n\n" +
                                 "To undo: console backup is at " + backup, "Complete");
                    }));
                }
                catch (Exception ex)
                {
                    Log("Write failed: " + ex.Message);
                    BeginInvoke(new Action(() => { Status("Write failed"); ShowError(ex.Message, "Write failed"); }));
                }
                finally { BeginInvoke(new Action(() => btnWrite.Enabled = true)); }
            });
        }

        /// <summary>time_unlocked_uc: about 0.84 seconds earlier than the main time (PS4's original high-precision field); does not affect display.</summary>
        private static string UcTime(string utc)
        {
            DateTime d;
            if (DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
                return d.AddMilliseconds(-840).ToString("yyyy-MM-dd'T'HH:mm:ss.ff'Z'", CultureInfo.InvariantCulture);
            return utc;
        }
    }
}
