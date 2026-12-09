using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PkgStudio
{
    internal class MainForm : Form
    {
        private DataGridView grid;
        private ListView outputs;
        private TextBox txtHost;
        private TextBox txtOut;
        private ToolStripStatusLabel lblStatus;
        private Button btnBuild;
        private readonly ToolTip tips = new ToolTip();

        private readonly List<GameItem> items = new List<GameItem>();
        private readonly string workRoot;

        public MainForm()
        {
            workRoot = Path.Combine(Path.GetTempPath(), "pkgstudio");
            Directory.CreateDirectory(workRoot);

            Text = "PS4 Trophy PKG Studio";
            ClientSize = new Size(1180, 700);
            MinimumSize = new Size(900, 520);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);

            BuildUi();

            // Create the default output directory (PKG beside the exe) at startup so it need not be created before the first build.
            try { Directory.CreateDirectory(ResolveOutDir(txtOut.Text)); }
            catch (Exception ex) { Log.Write("Failed to create default output directory: " + ex.Message); }

            // Keep only the last two weeks of import cache to prevent it growing indefinitely.
            Task.Run(new Action(CleanupCache));
        }

        private void CleanupCache()
        {
            try
            {
                string root = Path.Combine(workRoot, "pkgcache");
                if (!Directory.Exists(root))
                    return;

                DateTime limit = DateTime.UtcNow.AddDays(-14);
                int removed = 0;
                foreach (string d in Directory.GetDirectories(root))
                {
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(d) < limit)
                        {
                            Directory.Delete(d, true);
                            removed++;
                        }
                    }
                    catch { }
                }
                if (removed > 0)
                    Log.Write("Removed " + removed + " expired import cache entries");
            }
            catch { }
        }

        private string TemplateDir
        {
            get
            {
                // The template is fixed at template beside the exe; manual changes are no longer offered.
                // Relative paths follow the program and remain valid if moved to another machine or directory.
                string def = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "template");
                if (Directory.Exists(def))
                    return def;

                return AppDomain.CurrentDomain.BaseDirectory;
            }
        }

        /// <summary>Default output directory: PKG beside the exe (created at startup).</summary>
        private static string DefaultOutDir
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PKG"); }
        }

        /// <summary>
        /// Converts the input field to a usable absolute path: blank = default PKG directory;
        /// relative paths are resolved from the exe directory so a value such as "PKG" does not
        /// resolve from the current working directory.
        /// </summary>
        private static string ResolveOutDir(string raw)
        {
            string t = (raw ?? "").Trim().Trim('"');
            if (t.Length == 0)
                t = DefaultOutDir;
            if (!Path.IsPathRooted(t))
                t = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, t);
            return t;
        }

        private string OrbisExe
        {
            get { return Path.Combine(TemplateDir, "orbis-pub-cmd.exe"); }
        }

        private void BuildUi()
        {
            // ---- Top toolbar (two rows: regular buttons + editable path field) ----
            Panel bar = BuildTopBar();

            // ---- Left: game list ----
            grid = new DataGridView();
            grid.Dock = DockStyle.Fill;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.ReadOnly = true;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = true;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.BackgroundColor = Color.White;
            grid.BorderStyle = BorderStyle.None;
            grid.AllowDrop = true;
            grid.DragEnter += GridDragEnter;
            grid.DragDrop += GridDragDrop;

            grid.Columns.Add(MakeCol("Source", 60, 8));
            grid.Columns.Add(MakeCol("Title", 300, 40));
            grid.Columns.Add(MakeCol("Title ID", 90, 12));
            grid.Columns.Add(MakeCol("Type", 60, 8));
            grid.Columns.Add(MakeCol("Status", 220, 22));

            // Right-click to edit/upload this game's trophy unlock order file.
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem miOrder = new ToolStripMenuItem("Unlock Order (edit; included in pkg during packaging)");
            miOrder.Click += OnEditOrder;
            menu.Items.Add(miOrder);
            grid.ContextMenuStrip = menu;

            grid.CellMouseDown += OnGridRightClick;

            Label lblLeft = new Label();
            lblLeft.Text = "  Game List — drag .pkg files here (multiple files supported), or click \"Import PKG\"";
            lblLeft.Dock = DockStyle.Top;
            lblLeft.Height = 26;
            lblLeft.TextAlign = ContentAlignment.MiddleLeft;
            lblLeft.BackColor = Color.FromArgb(245, 247, 250);

            Panel pnlLeft = new Panel();
            pnlLeft.Dock = DockStyle.Fill;
            pnlLeft.Controls.Add(grid);
            pnlLeft.Controls.Add(lblLeft);

            // ---- Right: output files ----
            outputs = new ListView();
            outputs.Dock = DockStyle.Fill;
            outputs.View = View.Details;
            outputs.FullRowSelect = true;
            outputs.GridLines = false;
            outputs.Columns.Add("File", 300);
            outputs.Columns.Add("Size", 80, HorizontalAlignment.Right);
            outputs.Columns.Add("Date", 90, HorizontalAlignment.Right);
            outputs.DoubleClick += delegate { OpenSelectedOutput(); };

            Label lblRight = new Label();
            lblRight.Text = "  Output Files (double-click to open containing folder)";
            lblRight.Dock = DockStyle.Top;
            lblRight.Height = 26;
            lblRight.TextAlign = ContentAlignment.MiddleLeft;
            lblRight.BackColor = Color.FromArgb(245, 247, 250);

            Panel pnlRight = new Panel();
            pnlRight.Dock = DockStyle.Fill;
            pnlRight.Controls.Add(outputs);
            pnlRight.Controls.Add(lblRight);

            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Orientation = Orientation.Vertical;
            split.SplitterDistance = 720;
            split.Panel1.Controls.Add(pnlLeft);
            split.Panel2.Controls.Add(pnlRight);

            // ---- Bottom status bar ----
            StatusStrip status = new StatusStrip();
            lblStatus = new ToolStripStatusLabel("Ready");
            lblStatus.Spring = true;
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            status.Items.Add(lblStatus);

            Controls.Add(split);
            Controls.Add(status);
            Controls.Add(bar);

            AllowDrop = true;
            DragEnter += GridDragEnter;
            DragDrop += GridDragDrop;
        }

        /// <summary>
        /// Two rows at the top: actions (Import / Clear / Scan FTP) on the first row and output
        /// directory on the second. Previously, controls were crowded into one ToolStrip and
        /// moved into its overflow menu when the window was narrow; the output path was also
        /// inaccessible and uneditable. Replaced with regular controls and buttons.
        /// </summary>
        private Panel BuildTopBar()
        {
            Panel bar = new Panel();
            bar.Dock = DockStyle.Top;
            bar.Height = 96;
            bar.BackColor = Color.FromArgb(247, 249, 252);
            bar.Padding = new Padding(12, 10, 12, 8);

            // ---- First row ----
            FlowLayoutPanel row1 = new FlowLayoutPanel();
            row1.Dock = DockStyle.Top;
            row1.Height = 36;
            row1.WrapContents = false;
            row1.AutoScroll = false;

            Button btnImport = MakeButton("Import PKG...");
            btnImport.Click += OnImportClick;

            Button btnClear = MakeButton("Clear List");
            btnClear.Click += delegate { ClearList(); };

            Button btnFtp = MakeButton("Scan FTP");
            btnFtp.Click += OnScanFtpClick;

            // "Connected Unlocking": opens the trophy timestamp editor (connects to the PS4 and
            // modifies trophy_local.db without packaging a PKG; see TrophyEditor comments for verified safety rules).
            Button btnTrophyEditor = MakeButton("Connected Unlocking", true);
            btnTrophyEditor.Click += delegate
            {
                var editor = new TrophyEditor(txtHost.Text);
                editor.Show(this);
            };
            tips.SetToolTip(btnTrophyEditor, "Connect directly to the PS4 to edit trophy unlock state and timestamps (no PKG packaging required)");

            Label lblHost = MakeLabel("PS4 IP");
            txtHost = MakeText("192.168.1.10", 130);
            tips.SetToolTip(txtHost, "PS4 IP address (GoldHEN FTP port 2121)");

            row1.Controls.Add(btnImport);
            row1.Controls.Add(btnClear);
            row1.Controls.Add(MakeSep());
            row1.Controls.Add(lblHost);
            row1.Controls.Add(txtHost);
            row1.Controls.Add(btnFtp);
            row1.Controls.Add(MakeSep());
            row1.Controls.Add(btnTrophyEditor);

            // ---- Second row ----
            TableLayoutPanel row2 = new TableLayoutPanel();
            row2.Dock = DockStyle.Top;
            row2.Height = 38;
            row2.ColumnCount = 4;
            row2.RowCount = 1;
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            Label lblOut = MakeLabel("Output Directory");
            txtOut = MakeText(DefaultOutDir, 10);
            txtOut.Dock = DockStyle.Fill;
            txtOut.Margin = new Padding(0, 5, 8, 0);
            tips.SetToolTip(txtOut, "Generated pkg files are saved here; defaults to the PKG folder beside the exe (editable)");

            Button btnOut = MakeButton("Browse...");
            btnOut.Click += OnPickOutClick;
            tips.SetToolTip(btnOut, "Select output folder");

            btnBuild = MakeButton("Build PKG", true);
            btnBuild.Click += OnBuildClick;

            row2.Controls.Add(lblOut, 0, 0);
            row2.Controls.Add(txtOut, 1, 0);
            row2.Controls.Add(btnOut, 2, 0);
            row2.Controls.Add(btnBuild, 3, 0);

            // With Dock=Top, later controls appear above earlier ones, so add the second row first.
            bar.Controls.Add(row2);
            bar.Controls.Add(row1);
            return bar;
        }

        private static Button MakeButton(string text, bool primary = false)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.MinimumSize = new Size(0, 30);
            b.Padding = new Padding(14, 2, 14, 2);
            b.Margin = new Padding(0, 0, 8, 0);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;

            if (primary)
            {
                b.BackColor = Color.FromArgb(47, 111, 237);
                b.ForeColor = Color.White;
                b.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
                b.FlatAppearance.BorderColor = Color.FromArgb(36, 92, 205);
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(62, 126, 246);
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(33, 86, 194);
                b.Margin = new Padding(4, 0, 0, 0);
            }
            else
            {
                b.BackColor = Color.White;
                b.ForeColor = Color.FromArgb(32, 38, 48);
                b.FlatAppearance.BorderColor = Color.FromArgb(196, 202, 212);
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(236, 241, 249);
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(214, 224, 240);
            }

            return b;
        }

        private static Label MakeLabel(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.ForeColor = Color.FromArgb(72, 80, 92);
            l.Margin = new Padding(0, 8, 7, 0);
            return l;
        }

        private static TextBox MakeText(string text, int width)
        {
            TextBox t = new TextBox();
            t.Text = text;
            t.Width = width;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Margin = new Padding(0, 5, 8, 0);
            t.Font = new Font("Microsoft YaHei UI", 9f);
            return t;
        }

        private static Panel MakeSep()
        {
            Panel p = new Panel();
            p.Width = 1;
            p.Height = 22;
            p.BackColor = Color.FromArgb(210, 216, 226);
            p.Margin = new Padding(6, 6, 14, 0);
            return p;
        }

        private void OnPickOutClick(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select the pkg output directory";
                dlg.ShowNewFolderButton = true;
                string cur = ResolveOutDir(txtOut.Text);
                if (Directory.Exists(cur))
                    dlg.SelectedPath = cur;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    txtOut.Text = dlg.SelectedPath;
            }
        }

        private static DataGridViewTextBoxColumn MakeCol(string header, int width, int fill)
        {
            DataGridViewTextBoxColumn c = new DataGridViewTextBoxColumn();
            c.HeaderText = header;
            c.Width = width;
            c.FillWeight = fill;
            return c;
        }

        // ---------------- Drag and drop ----------------

        private void GridDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private async void GridDragDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            string[] paths = (string[])e.Data.GetData(DataFormats.FileDrop);
            await ImportAsync(paths);
        }

        // ---------------- Unlock order file ----------------

        private void OnGridRightClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0)
                return;

            grid.ClearSelection();
            grid.Rows[e.RowIndex].Selected = true;
        }

        private void OnEditOrder(object sender, EventArgs e)
        {
            if (grid.SelectedRows.Count == 0)
            {
                Status("Select a game first");
                return;
            }

            GameItem it = grid.SelectedRows[0].Tag as GameItem;
            if (it == null || string.IsNullOrEmpty(it.TitleId))
            {
                Status("This entry has no Title ID");
                return;
            }

            string dir = ResolveOutDir(txtOut.Text);
            Directory.CreateDirectory(dir);

            // Store in the output directory; packaging automatically adds it to /app0/trophy_order.csv in the pkg.
            string local = Path.Combine(dir, "trophy_order_" + it.TitleId + ".csv");

            bool created = false;
            if (!File.Exists(local))
            {
                File.WriteAllText(local, OrderTemplate(it), new UTF8Encoding(false));
                created = true;
                Log.Write("Generated unlock order template: " + local);
            }

            OpenInNotepad(local);

            if (created)
                Status("Unlock order file created. Edit it and build the PKG to include it.");
            else
                Status("Opened existing unlock order file (used when building the PKG)");
        }

        private static void OpenInNotepad(string file)
        {
            try
            {
                System.Diagnostics.Process.Start("notepad.exe", "\"" + file + "\"");
            }
            catch (Exception ex)
            {
                Log.Write("Failed to open Notepad: " + ex.Message);
            }
        }

        private static string OrderTemplate(GameItem it)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Trophy unlock order for " + (it.Title ?? "") + "  " + it.TitleId);
            sb.AppendLine("# One entry per line: trophy ID,delay in seconds (how long to wait after unlocking this trophy before the next)");
            sb.AppendLine("# This file is included in the pkg as /app0/trophy_order.csv and used by the Unlocker at startup.");
            sb.AppendLine("#");
            sb.AppendLine("# If all entries are commented out, the default is to unlock all except Platinum and move Platinum trophy 0 to the end.");
            sb.AppendLine("# To customize, remove the # from the lines below and enter your desired order.");
            sb.AppendLine("# Trophy 0 is Platinum; unlocking it early causes an error, so the program automatically moves it to the end.");
            sb.AppendLine("#");
            sb.AppendLine("# 1,2");
            sb.AppendLine("# 2,2");
            sb.AppendLine("# 3,3");
            return sb.ToString();
        }

        // ---------------- Import ----------------

        private async void OnImportClick(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Select pkg files to import (multiple selection supported)";
                dlg.Filter = "PS4 PKG (*.pkg)|*.pkg|All files (*.*)|*.*";
                dlg.Multiselect = true;
                if (dlg.ShowDialog() != DialogResult.OK)
                    return;
                await ImportAsync(dlg.FileNames);
            }
        }

        private async void OnScanFtpClick(object sender, EventArgs e)
        {
            await ScanFtpAsync();
        }

        private async void OnBuildClick(object sender, EventArgs e)
        {
            await BuildAsync();
        }

        private async Task ImportAsync(string[] paths)
        {
            List<string> pkgs = new List<string>();
            foreach (string p in paths)
            {
                if (p.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                    pkgs.Add(p);
            }

            if (pkgs.Count == 0)
            {
                if (paths.Length == 1)
                    MessageBox.Show("The dropped file is not a .pkg file.", "Import",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            int ok = 0, notGame = 0, bad = 0;
            string singleError = null;
            string notGameTitle = null;

            SetBusy(true, "Reading pkg...");

            foreach (string p in pkgs)
            {
                // The filename already contains the Content ID / Title ID; show a row immediately instead of making the user wait.
                GameItem quick = new GameItem();
                quick.Source = "PKG";
                quick.Origin = p;
                quick.TitleId = PkgName.TitleId(p) ?? "";
                quick.ContentId = PkgName.ContentId(p) ?? "";
                quick.AppVer = PkgName.AppVer(p) ?? "";
                quick.Title = PkgName.Label(p);
                quick.Kind = GameKind.Game;

                int row = AddRow(quick);
                grid.Rows[row].Cells[4].Value = "Reading...";

                Status("Reading " + Path.GetFileName(p) + "...");

                try
                {
                    // As in the original, Read_PKG reads the four files directly from the entry table without extraction.
                    bool fast = await Task.Run(() => PkgFast.Fill(quick));

                    // Fall back to Orbis only if even the entries cannot be read (not expected under normal conditions).
                    if (!fast || !quick.FilesLoaded)
                    {
                        Log.Write("Direct entry read incomplete; using orbis-pub-cmd to extract: " + p);
                        string path = p;
                        GameItem full = await Task.Run(() => PkgReader.FromPkg(path, TemplateDir, workRoot));

                        quick.Title = full.Title;
                        quick.TitleId = full.TitleId;
                        quick.ContentId = full.ContentId;
                        quick.Category = full.Category;
                        quick.AppVer = full.AppVer;
                        quick.Kind = full.Kind;
                        quick.Param = full.Param;
                        quick.Nptitle = full.Nptitle;
                        quick.Npbind = full.Npbind;
                        quick.Trophy = full.Trophy;
                        quick.CacheDir = full.CacheDir;
                    }

                    if (!quick.Usable)
                    {
                        notGame++;
                        notGameTitle = quick.Title;
                        Log.Write("Skipping non-game: " + quick.Title + " / " + quick.TitleId + " / CATEGORY=" + quick.Category);
                        items.Remove(quick);
                        grid.Rows.RemoveAt(row);
                        continue;
                    }

                    UpdateRow(row, quick);
                    ok++;
                }
                catch (Exception ex)
                {
                    bad++;
                    Log.Error("Import " + Path.GetFileName(p), ex);
                    singleError = Path.GetFileName(p) + "\r\n\r\n" + ex.Message;
                    quick.Kind = GameKind.Unknown;
                    grid.Rows[row].Cells[4].Value = "Read failed (see pkgstudio.log)";
                    Status("Import failed " + Path.GetFileName(p) + " : " + FirstLine(ex.Message));
                }
            }

            SetBusy(false, "Import complete: " + ok + " succeeded, " + notGame + " non-games, " + bad + " failed");

            // Show a specific reason for a single dropped file; for batches, report only the counts below.
            if (pkgs.Count == 1)
            {
                if (notGame == 1)
                {
                    MessageBox.Show("This is not a base game"
                        + (string.IsNullOrEmpty(notGameTitle) ? "" : "（" + notGameTitle + "）")
                        + "; it may be an update or DLC and cannot be used to create a trophy package.",
                        "Not a game", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else if (bad == 1 && singleError != null)
                {
                    MessageBox.Show(singleError, "Import failed",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void ClearList()
        {
            if (items.Count == 0)
            {
                Status("The list is already empty");
                return;
            }
            if (MessageBox.Show("Clear the game list? Existing pkg files will not be deleted.", "Clear List",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;

            grid.Rows.Clear();
            items.Clear();
            Status("List cleared");
        }

        private void ShowErrors(string title, List<string> errs)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(errs.Count + " failures:");
            sb.AppendLine();

            int n = 0;
            foreach (string e in errs)
            {
                string text = e.Length > 900 ? e.Substring(0, 900) + "…" : e;
                sb.AppendLine("• " + text);
                sb.AppendLine();
                if (++n >= 5)
                {
                    sb.AppendLine("(" + (errs.Count - n) + " more; see pkgstudio.log beside the exe for the full details)");
                    break;
                }
            }

            MessageBox.Show(sb.ToString(), title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private int AddRow(GameItem it)
        {
            items.Add(it);

            int i = grid.Rows.Add(
                it.Source,
                string.IsNullOrEmpty(it.Title) ? "(untitled)" : it.Title,
                it.TitleId,
                it.KindText,
                it.StatusText);

            DataGridViewRow row = grid.Rows[i];
            row.Tag = it;
            if (!it.Usable)
                row.DefaultCellStyle.ForeColor = Color.Firebrick;

            return i;
        }

        private void UpdateRow(int index, GameItem it)
        {
            if (index < 0 || index >= grid.Rows.Count)
                return;

            DataGridViewRow row = grid.Rows[index];
            row.Cells[0].Value = it.Source;
            row.Cells[1].Value = string.IsNullOrEmpty(it.Title) ? "(untitled)" : it.Title;
            row.Cells[2].Value = it.TitleId;
            row.Cells[3].Value = it.KindText;
            row.Cells[4].Value = it.StatusText;
            row.Tag = it;
            row.DefaultCellStyle.ForeColor = it.Usable ? Color.Black : Color.Firebrick;
        }

        // ---------------- FTP ----------------

        private async Task ScanFtpAsync()
        {
            string host = txtHost.Text.Trim();
            if (host.Length == 0)
            {
                MessageBox.Show("Enter the PS4 IP address first", "Scan FTP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "Scanning FTP " + host + "...");
            try
            {
                string h = host;
                List<GameItem> found = await Task.Run(() => FtpSource.Scan(h, Status));

                int added = 0;
                foreach (GameItem it in found)
                {
                    bool dup = false;
                    foreach (GameItem old in items)
                    {
                        if (string.Equals(old.TitleId, it.TitleId, StringComparison.OrdinalIgnoreCase))
                        { dup = true; break; }
                    }
                    if (dup) continue;
                    AddRow(it);
                    added++;
                }
                SetBusy(false, "FTP scan complete: found " + found.Count + ", added " + added);
            }
            catch (Exception ex)
            {
                SetBusy(false, "FTP scan failed: " + FirstLine(ex.Message));
            }
        }

        // ---------------- Package ----------------

        private async Task BuildAsync()
        {
            List<GameItem> todo = new List<GameItem>();
            foreach (DataGridViewRow row in grid.SelectedRows)
            {
                GameItem it = row.Tag as GameItem;
                if (it != null && !todo.Contains(it))
                    todo.Add(it);
            }
            if (todo.Count == 0)
            {
                foreach (GameItem it in items)
                    todo.Add(it);
            }
            if (todo.Count == 0)
            {
                MessageBox.Show("The list is empty; import a pkg or scan FTP first", "Build PKG");
                return;
            }

            string outDir = ResolveOutDir(txtOut.Text);
            if (outDir.Length == 0)
            {
                MessageBox.Show("Set the output path first", "Build PKG");
                return;
            }
            try
            {
                Directory.CreateDirectory(outDir);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not create the output directory:\r\n" + outDir + "\r\n\r\n" + ex.Message,
                    "Build PKG", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "Starting packaging...");
            int ok = 0, skip = 0, fail = 0;
            List<string> errs = new List<string>();

            Log.Write("==== Starting packaging ====");
            Log.Write("Template directory: " + TemplateDir);
            Log.Write("Orbis: " + OrbisExe + "  exists=" + File.Exists(OrbisExe));
            Log.Write("Output directory: " + outDir);

            foreach (GameItem it in todo)
            {
                if (!it.Usable)
                {
                    skip++;
                    Status("Skipping " + it.Title + ": " + it.KindText + " is not packageable");
                    continue;
                }

                Status("Packaging " + it.Title + "...");
                try
                {
                    GameItem cur = it;
                    string tpl = TemplateDir;
                    string od = outDir;
                    string wr = workRoot;

                    if (cur.Source == "FTP")
                        await Task.Run(() => FtpSource.EnsureFiles(cur, delegate (string s) { }));
                    else if (!cur.FilesLoaded)
                        await Task.Run(() => PkgReader.EnsureFiles(cur, tpl, wr, delegate (string s) { }));

                    string pkg = await Task.Run(() => PkgBuilder.Build(cur, tpl, od, wr,
                        delegate (string s) { }));

                    AddOutput(pkg);
                    Log.Write("Packaging succeeded: " + pkg);
                    ok++;
                }
                catch (Exception ex)
                {
                    fail++;
                    Log.Error("Package " + it.Title + " (" + it.TitleId + ")", ex);
                    errs.Add(it.Title + " [" + it.TitleId + "]\r\n" + ex.Message);
                    Status("Packaging failed " + it.Title + " : " + FirstLine(ex.Message));
                }
            }

            SetBusy(false, "Complete: " + ok + " succeeded, " + skip + " skipped, " + fail + " failed");
            if (errs.Count > 0)
                ShowErrors("Packaging failed", errs);
        }

        private void AddOutput(string path)
        {
            FileInfo fi = new FileInfo(path);
            ListViewItem lvi = new ListViewItem(fi.Name);
            lvi.SubItems.Add((fi.Length / 1024.0 / 1024.0).ToString("0.0") + " MB");
            lvi.SubItems.Add(fi.CreationTime.ToString("HH:mm:ss"));
            lvi.Tag = path;
            outputs.Items.Insert(0, lvi);
        }

        private void OpenSelectedOutput()
        {
            if (outputs.SelectedItems.Count == 0)
                return;
            string p = outputs.SelectedItems[0].Tag as string;
            if (p != null && File.Exists(p))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + p + "\"");
        }

        // ---------------- Miscellaneous ----------------

        private void SetBusy(bool busy, string message)
        {
            btnBuild.Enabled = !busy;
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
            Status(message);
        }

        private void Status(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(Status), message);
                return;
            }
            lblStatus.Text = "  " + message;
        }

        private static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            int i = s.IndexOfAny(new char[] { '\r', '\n' });
            return i < 0 ? s : s.Substring(0, i);
        }
    }
}
