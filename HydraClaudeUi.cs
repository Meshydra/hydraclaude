// HydraClaude - manager window, tray presence, dialogs and entry point.
//
// The window is one card: a header that names the section and carries the two app-level
// actions, the profile list, and a footer holding system status on the left and exactly one
// primary action on the right. Everything per-row that isn't "open it" lives in the row's
// context menu, so the surface stays quiet (Rams 10).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace HydraClaude
{
    public class MainForm : Form
    {
        readonly Store _store;
        readonly RunningTracker _tracker = new RunningTracker();
        PackageInfo _pkg;

        ProfileList _list;
        Panel _header, _footer;
        FlatButton _open, _edit, _folder, _close, _new, _settings;
        ToolStripItem _closeItem;
        Label _status;
        NotifyIcon _tray;
        ContextMenuStrip _rowMenu;
        System.Windows.Forms.Timer _poll;
        bool _scanning;

        public static readonly int ShowMessage =
            RegisterWindowMessage("HydraClaude.Show." + Environment.UserName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int RegisterWindowMessage(string message);

        public MainForm(Store store, bool startHidden)
        {
            _store = store;
            _pkg = Packaging.Resolve(_store.Config);

            Text = "HydraClaude";
            ClientSize = new Size(Metrics.S(740), Metrics.S(520));
            MinimumSize = new Size(Metrics.S(560), Metrics.S(380));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.P.WindowBg;
            Icon = Assets.Load(Assets.App, 32);
            ShowInTaskbar = true;

            BuildChrome();
            BuildTray();
            ApplyTheme();
            Reload(true);
            FitToContent();

            Theme.Changed += delegate { BeginInvoke((Action)ApplyTheme); };
            if (Demo.OpenNew) Shown += delegate { BeginInvoke((Action)NewProfile); };

            // Only poll while the window is on screen; in the tray the app costs nothing.
            _poll = new System.Windows.Forms.Timer { Interval = 3000 };
            _poll.Tick += delegate { BeginScan(false); SyncStatus(); };

            if (startHidden) { WindowState = FormWindowState.Minimized; ShowInTaskbar = false; }
        }

        // ------------------------------------------------------------ chrome

        void BuildChrome()
        {
            _list = new ProfileList { Dock = DockStyle.Fill };
            _list.Activated += delegate { LaunchSelected(); };
            _list.SelectionChanged += delegate { SyncButtons(); };
            _list.RowContextMenu += (s, e) => _rowMenu.Show(_list, e.Location);

            _header = new Panel { Dock = DockStyle.Top, Height = Metrics.HeaderHeight };
            _header.Paint += (s, e) => PaintBar(e.Graphics, _header, true);

            _new = Ghost("New profile", delegate { NewProfile(); });
            _settings = Ghost("Settings", delegate { ShowSettings(); });
            _header.Controls.Add(_new);
            _header.Controls.Add(_settings);

            _footer = new Panel { Dock = DockStyle.Bottom, Height = Metrics.FooterHeight };
            _footer.Paint += (s, e) => PaintBar(e.Graphics, _footer, false);

            _status = new Label
            {
                AutoSize = false,
                Font = Theme.FontBody,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
            };
            _footer.Controls.Add(_status);
            _status.Click += delegate { if (Links.SignInNeedsSetup(_store.Config)) PasteSignIn(); };

            _close = Ghost("Close", delegate { CloseSelected(); });
            _folder = Ghost("Open folder", delegate { OpenFolder(); });
            _edit = Ghost("Edit", delegate { EditSelected(); });
            _open = new FlatButton { Kind = ButtonKind.Primary, Text = "Open profile", Font = Theme.FontBodyBold };
            _open.Click += delegate { LaunchSelected(); };
            _footer.Controls.Add(_close);
            _footer.Controls.Add(_folder);
            _footer.Controls.Add(_edit);
            _footer.Controls.Add(_open);

            _rowMenu = new ContextMenuStrip();
            _rowMenu.Items.Add("Open profile", null, delegate { LaunchSelected(); });
            _closeItem = _rowMenu.Items.Add("Close Claude window", null, delegate { CloseSelected(); });
            _rowMenu.Items.Add("Edit...", null, delegate { EditSelected(); });
            _rowMenu.Items.Add("Open folder", null, delegate { OpenFolder(); });
            _rowMenu.Items.Add("Paste sign-in link\tCtrl+V", null, delegate { PasteSignIn(); });
            _rowMenu.Items.Add("Create desktop shortcut", null, delegate { MakeShortcut(); });
            _rowMenu.Items.Add(new ToolStripSeparator());
            _rowMenu.Items.Add("Remove...", null, delegate { RemoveSelected(); });

            Controls.Add(_list);
            Controls.Add(_header);
            Controls.Add(_footer);

            Resize += delegate { LayoutBars(); };
            LayoutBars();
            KeyPreview = true;
        }

        FlatButton Ghost(string text, Action onClick)
        {
            var b = new FlatButton { Kind = ButtonKind.Ghost, Text = text };
            b.Click += delegate { onClick(); };
            return b;
        }

        void LayoutBars()
        {
            int g = Metrics.Gutter, h = Metrics.S(30);

            _settings.Size = new Size(Metrics.S(74), h);
            _settings.Location = new Point(_header.Width - g - _settings.Width, (Metrics.HeaderHeight - h) / 2);
            _new.Size = new Size(Metrics.S(98), h);
            _new.Location = new Point(_settings.Left - Metrics.S(8) - _new.Width, _settings.Top);

            int bh = Metrics.S(34);
            _open.Size = new Size(Metrics.S(126), bh);
            _open.Location = new Point(_footer.Width - g - _open.Width, (Metrics.FooterHeight - bh) / 2);
            _edit.Size = new Size(Metrics.S(62), bh);
            _edit.Location = new Point(_open.Left - Metrics.S(8) - _edit.Width, _open.Top);
            _folder.Size = new Size(Metrics.S(96), bh);
            _folder.Location = new Point(_edit.Left - Metrics.S(8) - _folder.Width, _open.Top);
            _close.Size = new Size(Metrics.S(66), bh);
            _close.Location = new Point(_folder.Left - Metrics.S(8) - _close.Width, _open.Top);

            _status.Location = new Point(g, 0);
            _status.Size = new Size(Math.Max(0, _close.Left - g - Metrics.S(12)), Metrics.FooterHeight);
        }

        // Hairline separators, no shadows: one elevation language for the whole window (R10).
        void PaintBar(Graphics g, Panel bar, bool header)
        {
            var p = Theme.P;
            g.Clear(header ? p.SurfaceBg : p.WindowBg);
            int y = header ? bar.Height - 1 : 0;
            g.DrawLine(p.PnHairline, 0, y, bar.Width, y);

            if (!header) return;
            Draw.Text(g, "Profiles", Theme.FontTitle, p.Text,
                new Rectangle(Metrics.Gutter, 0, bar.Width, bar.Height),
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            int w = TextRenderer.MeasureText("Profiles", Theme.FontTitle).Width;
            Draw.Text(g, _list.Rows.Count.ToString(CultureInfo.InvariantCulture),
                Theme.FontBody, p.TextMuted,
                new Rectangle(Metrics.Gutter + w + Metrics.S(8), 0, Metrics.S(40), bar.Height),
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        // Open at the size the content actually needs, then leave resizing to the user.
        void FitToContent()
        {
            int rows = Math.Max(3, _list.Rows.Count);
            int wanted = Metrics.HeaderHeight + Metrics.FooterHeight
                       + rows * Metrics.RowHeight + Metrics.S(8);
            ClientSize = new Size(ClientSize.Width,
                Math.Max(Metrics.S(300), Math.Min(wanted, Metrics.S(700))));
        }

        void ApplyTheme()
        {
            var p = Theme.P;
            BackColor = p.WindowBg;
            SyncStatus();
            _status.BackColor = p.WindowBg;
            _rowMenu.BackColor = p.SurfaceBg;
            _rowMenu.ForeColor = p.Text;
            Theme.ApplyCaption(Handle);
            if (_tray != null) SetTrayIcon();
            Invalidate(true);
            _header.Invalidate();
            _footer.Invalidate();
            _list.Invalidate();
        }

        // ------------------------------------------------------------- tray

        void BuildTray()
        {
            _tray = new NotifyIcon
            {
                Text = "HydraClaude",
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip(),
            };
            SetTrayIcon();
            _tray.MouseDoubleClick += delegate { ShowManager(); };
            _tray.ContextMenuStrip.Opening += delegate { BuildTrayMenu(); };
        }

        void SetTrayIcon()
        {
            var old = _tray.Icon;
            _tray.Icon = Assets.Load(Assets.Tray, 16);
            if (old != null) old.Dispose();
        }

        void BuildTrayMenu()
        {
            var m = _tray.ContextMenuStrip;
            m.Items.Clear();
            foreach (var row in _list.Rows)
            {
                var entry = row.Entry;
                var item = new ToolStripMenuItem(entry.Name, null, delegate { Launch(entry); });
                if (row.Running)
                {
                    item.Font = new Font(item.Font, FontStyle.Bold);
                    item.ToolTipText = "Already running - brings the window forward";
                }
                m.Items.Add(item);
            }
            if (m.Items.Count > 0) m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Open manager", null, delegate { ShowManager(); });
            m.Items.Add("Exit HydraClaude", null, delegate { QuitApp(); });
        }

        public void ShowManager()
        {
            Show();
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Activate();
            _store.Refresh();
            RebuildRows();
            BeginScan(true);
        }

        void HideToTray()
        {
            Hide();
            ShowInTaskbar = false;
            if (!_store.Config.TrayHintShown)
            {
                _store.Config.TrayHintShown = true;
                SaveQuietly();
                _tray.ShowBalloonTip(5000, "HydraClaude is still running",
                    "Find it with the hidden icons arrow. Right-click it to open a profile.",
                    ToolTipIcon.None);
            }
        }

        void QuitApp()
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
            Application.Exit();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the window parks the app in the notification area; Exit on the tray menu
            // is the real quit. The one-time balloon above makes that contract visible (H1).
            //
            // Anything that isn't Windows shutting us down counts as "the user closed the
            // window": a raw WM_CLOSE arrives as CloseReason.None, not UserClosing, so testing
            // for UserClosing alone quietly exits instead of hiding.
            bool systemClose = e.CloseReason == CloseReason.ApplicationExitCall
                            || e.CloseReason == CloseReason.WindowsShutDown
                            || e.CloseReason == CloseReason.TaskManagerClosing;
            if (!systemClose && _tray != null)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == ShowMessage && ShowMessage != 0) { ShowManager(); return; }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.ApplyCaption(Handle);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (_poll == null) return;
            if (Visible) { _poll.Start(); BeginScan(true); }
            else _poll.Stop();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Escape: HideToTray(); return true;
                case Keys.F5: _store.Refresh(); Reload(true); return true;
                case Keys.F2: EditSelected(); return true;
                case Keys.Delete: RemoveSelected(); return true;
                case Keys.Control | Keys.N: NewProfile(); return true;
                case Keys.Control | Keys.V: PasteSignIn(); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ------------------------------------------------------------ state

        void Reload(bool rescan)
        {
            _pkg = Packaging.Resolve(_store.Config);
            RebuildRows();
            SyncStatus();
            if (rescan) BeginScan(true);
        }

        void RebuildRows()
        {
            var keep = _list.Selected != null ? _list.Selected.Entry.Name : null;
            var rows = _store.Config.Profiles.Select(p => new ProfileRow
            {
                Entry = p,
                Running = _tracker.IsRunning(p, _store.Config.Profiles),
                Path = p.IsStock ? Store.StockDir : p.Dir,
                When = FormatWhen(p.LastLaunched),
            }).ToList();
            _list.SetRows(rows, keep);
            _header.Invalidate();
            SyncButtons();
        }

        void SyncButtons()
        {
            bool any = _list.Selected != null;
            _open.Enabled = any;
            _edit.Enabled = any;
            _folder.Enabled = any;
            foreach (ToolStripItem i in _rowMenu.Items) i.Enabled = any;
            bool running = any && _list.Selected.Running;
            _close.Enabled = running;
            _closeItem.Enabled = running;
        }

        void SyncStatus()
        {
            // Without this choice every SSO sign-in lands in the stock window, which looks like
            // the profile "went back to the main one", so it outranks the version line.
            _status.Cursor = Cursors.Default;
            if (Links.SignInNeedsSetup(_store.Config))
            {
                _status.Text = "Sign-in goes to the main Claude: copy the claude:// link from the browser, then right-click the profile → Paste sign-in link";
                _status.ForeColor = Theme.P.Accent;
                _status.Cursor = Cursors.Hand;
                return;
            }
            if (_pkg.Source == "package")
                _status.Text = "Claude " + _pkg.Version + " detected";
            else if (_pkg.Source == "override")
                _status.Text = "Using the AUMID set in Settings";
            else
                _status.Text = "Claude not detected — falling back to a built-in AUMID. Check Settings.";
            _status.ForeColor = _pkg.Source == "fallback" ? Theme.P.Accent : Theme.P.TextMuted;
        }

        static string FormatWhen(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return "";
            DateTime dt;
            if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out dt)) return "";
            var local = dt.ToLocalTime();
            return local.Date == DateTime.Today
                ? local.ToString("HH:mm")
                : local.ToString("d MMM, HH:mm");
        }

        void BeginScan(bool force)
        {
            if (_scanning) return;
            _scanning = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool changed = false;
                try { changed = _tracker.Refresh(force); }
                catch { }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        _scanning = false;
                        // A forced scan always redraws: the first one can finish before the
                        // window exists, and its result would otherwise never be shown.
                        if (changed || force) RebuildRows();
                    });
                }
                catch { _scanning = false; }
            });
        }

        void SaveQuietly()
        {
            try { _store.Save(); }
            catch (Exception ex)
            {
                Alert("Could not save settings",
                    "HydraClaude could not write " + Store.ConfigPath + "\n\n" + ex.Message);
            }
        }

        void Alert(string title, string body)
        {
            MessageBox.Show(this, body, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // ---------------------------------------------------------- actions

        void LaunchSelected()
        {
            if (_list.Selected == null) return;
            Launch(_list.Selected.Entry);
        }

        void Launch(ProfileEntry p)
        {
            Cursor = Cursors.WaitCursor;
            var err = Launcher.Launch(p, _pkg);
            Cursor = Cursors.Default;

            if (err != null)
            {
                MessageBox.Show(this, err, "HydraClaude", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            SaveQuietly();
            RebuildRows();
            BeginScan(true);
        }

        void NewProfile()
        {
            var p = new ProfileEntry { Name = "", Dir = "", ExtraArgs = "", LastLaunched = "" };
            using (var dlg = new ProfileDialog(p, _store, true))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _store.Config.Profiles.Add(p);
                SaveQuietly();
                RebuildRows();
                for (int i = 0; i < _list.Rows.Count; i++)
                    if (_list.Rows[i].Entry == p) _list.SelectedIndex = i;
                AfterBrowserChange(p);
            }
        }

        // A browser only takes effect once Windows sends web links to HydraClaude, which only
        // the user can choose (Settings > Default apps), so say so the first time it matters.
        void AfterBrowserChange(ProfileEntry p)
        {
            if (Links.Register(_store.Config, Application.ExecutablePath)) SaveQuietly();
            if (string.IsNullOrEmpty(p.Browser) || Demo.On || Links.CurrentWebHandler() == Links.WebProgId) return;
            if (Links.LinkHandlingOff())
            {
                Alert("Browser saved", "HydraClaude was installed without link handling, so Windows keeps sending "
                    + "links to your default browser. Reinstall it with Link handling ticked to use this.");
                return;
            }
            var answer = MessageBox.Show(this,
                "Links from \"" + p.Name + "\" will open in " + Browsers.Label(p.Browser)
                + " once HydraClaude handles web links.\n\nIn the Settings page that opens, set HTTP and HTTPS "
                + "to HydraClaude. Links from anywhere else keep going to the browser you use now.\n\nOpen Default apps now?",
                "Browser for " + p.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (answer == DialogResult.Yes) Links.OpenDefaultApps();
        }

        // Windows keeps claude:// for the Claude package, so an SSO sign-in always lands in the
        // stock window. Copying the link from the browser and handing it to the profile here
        // finishes the sign-in where it belongs. The link holds a one-time code: it is never
        // saved, and the clipboard is cleared once it has been passed on.
        void PasteSignIn()
        {
            if (_list.Selected == null) return;
            var p = _list.Selected.Entry;
            string text = "";
            try { text = (Clipboard.GetText() ?? "").Trim(); } catch { }
            if (!text.StartsWith("claude:", StringComparison.OrdinalIgnoreCase))
            {
                Alert("No sign-in link copied",
                    "Sign in from the \"" + p.Name + "\" Claude window. When the browser asks to open Claude, "
                    + "choose Cancel, right-click the Open Claude button or link on the page and copy the link "
                    + "(it starts with claude://). Then come back here and paste it into \"" + p.Name + "\".");
                return;
            }
            var err = Launcher.Launch(p, _pkg, text);
            if (err != null)
            {
                MessageBox.Show(this, err, "HydraClaude", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            try { Clipboard.Clear(); } catch { }
            SaveQuietly();
            RebuildRows();
            BeginScan(true);
        }

        void CloseSelected()
        {
            if (_list.Selected == null || !_list.Selected.Running) return;
            var p = _list.Selected.Entry;
            var answer = MessageBox.Show(this,
                "Close every Claude window of \"" + p.Name + "\"?\n\nClaude stops straight away, so a reply "
                + "it is still writing is lost.",
                "Close profile", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;
            if (RunningScan.Close(p, _store.Config.Profiles) == 0)
                Alert("Nothing closed", "No Claude window of \"" + p.Name + "\" was found.");
            BeginScan(true);
        }

        void EditSelected()
        {
            if (_list.Selected == null) return;
            var p = _list.Selected.Entry;
            var before = p.Browser + "|" + p.BrowserProfile;
            using (var dlg = new ProfileDialog(p, _store, false))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                SaveQuietly();
                RebuildRows();
                if (before != p.Browser + "|" + p.BrowserProfile) AfterBrowserChange(p);
            }
        }

        void RemoveSelected()
        {
            if (_list.Selected == null) return;
            var p = _list.Selected.Entry;

            if (p.IsStock && _store.Config.Profiles.Count(x => x.IsStock) == 1)
            {
                Alert("This entry stays",
                    "\"" + p.Name + "\" opens the normal Claude install, so it cannot be removed. "
                    + "You can rename it with Edit.");
                return;
            }

            using (var dlg = new RemoveDialog(p))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                if (dlg.DeleteFiles && !p.IsStock && Directory.Exists(p.Dir))
                {
                    // Checked again here, not only when the folder was chosen: an older or
                    // hand-edited config can point a profile at a folder that holds other data.
                    var unsafeDir = Store.CheckDir(p.Dir, p, _store.Config.Profiles);
                    if (unsafeDir != null)
                    {
                        Alert("Folder kept", "The folder was not sent to the Recycle Bin.\n\n" + unsafeDir);
                        return;
                    }
                    if (RunningScan.Scan().Contains(RunningScan.Normalize(p.Dir)))
                    {
                        Alert("Profile is open", "Close the Claude window of \"" + p.Name
                            + "\" first, then remove it. Its folder is still in use.");
                        return;
                    }
                    try
                    {
                        // Recycle Bin, never a hard delete - a profile folder holds real history.
                        // AllDialogs so Windows asks before a folder too big for the Bin is
                        // deleted for good, instead of doing it silently.
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                            p.Dir,
                            Microsoft.VisualBasic.FileIO.UIOption.AllDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                    catch (Exception ex)
                    {
                        Alert("Folder kept",
                            "The profile was removed from the list, but its folder could not be "
                            + "moved to the Recycle Bin.\n\n" + ex.Message);
                    }
                }

                _store.Config.Profiles.Remove(p);
                _store.Forget(p.Name);
                SaveQuietly();
                RebuildRows();
            }
        }

        void OpenFolder()
        {
            if (_list.Selected == null) return;
            var p = _list.Selected.Entry;
            var dir = p.IsStock ? Store.StockDir : p.Dir;
            try
            {
                if (!Directory.Exists(dir))
                {
                    if (p.IsStock)
                    {
                        Alert("Nothing there yet",
                            "The stock profile keeps its data in\n\n" + dir
                            + "\n\nwhich Claude has not created yet.");
                        return;
                    }
                    Directory.CreateDirectory(dir);
                }
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex) { Alert("Could not open the folder", ex.Message); }
        }

        void MakeShortcut()
        {
            if (_list.Selected == null) return;
            try
            {
                var lnk = Shortcuts.Create(_list.Selected.Entry, Application.ExecutablePath, Assets.App);
                MessageBox.Show(this, "Created:\n\n" + lnk, "Desktop shortcut",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { Alert("Could not create the shortcut", ex.Message); }
        }

        void ShowSettings()
        {
            using (var dlg = new SettingsDialog(_store.Config))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                SaveQuietly();
                Reload(true);
            }
        }
    }

    // ------------------------------------------------------- themed dialogs

    public class Sheet : Form
    {
        protected Sheet(string title, int w, int h)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(Metrics.S(w), Metrics.S(h));
            Font = Theme.FontBody;
            BackColor = Theme.P.WindowBg;
            ForeColor = Theme.P.Text;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.ApplyCaption(Handle);
        }

        protected Label Caption(string text, int x, int y, int w, bool muted)
        {
            var l = new Label
            {
                Text = text,
                Location = new Point(Metrics.S(x), Metrics.S(y)),
                Size = new Size(Metrics.S(w), Metrics.S(18)),
                ForeColor = muted ? Theme.P.TextMuted : Theme.P.Text,
                Font = muted ? Theme.FontBody : Theme.FontBodyBold,
                UseMnemonic = false,
            };
            Controls.Add(l);
            return l;
        }

        protected Label Hint(string text, int x, int y, int w, int h)
        {
            var l = new Label
            {
                Text = text,
                Location = new Point(Metrics.S(x), Metrics.S(y)),
                Size = new Size(Metrics.S(w), Metrics.S(h)),
                ForeColor = Theme.P.TextMuted,
                Font = Theme.FontBody,
                UseMnemonic = false,
            };
            Controls.Add(l);
            return l;
        }

        // A borderless TextBox inside a painted frame: WinForms draws FixedSingle with the
        // system frame colour, which is far too bright against the dark palette.
        protected TextBox Field(int x, int y, int w, string value)
        {
            var frame = new Panel
            {
                Location = new Point(Metrics.S(x), Metrics.S(y)),
                Size = new Size(Metrics.S(w), Metrics.S(26)),
                BackColor = Theme.P.SurfaceBg,
            };
            var t = new TextBox
            {
                Location = new Point(Metrics.S(7), Metrics.S(5)),
                Size = new Size(Metrics.S(w) - Metrics.S(14), Metrics.S(18)),
                Text = value ?? "",
                BorderStyle = BorderStyle.None,
                BackColor = Theme.P.SurfaceBg,
                ForeColor = Theme.P.Text,
                Font = Theme.FontBody,
            };
            frame.Controls.Add(t);
            frame.Paint += delegate(object s, PaintEventArgs e)
            {
                var r = new Rectangle(0, 0, frame.Width - 1, frame.Height - 1);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Draw.RoundRect(r, Metrics.S(4)))
                using (var pen = new Pen(t.Focused ? Theme.P.Accent : Theme.P.Hairline))
                    e.Graphics.DrawPath(pen, path);
            };
            t.Enter += delegate { frame.Invalidate(); };
            t.Leave += delegate { frame.Invalidate(); };
            t.EnabledChanged += delegate { frame.BackColor = t.BackColor = Theme.P.SurfaceBg; };
            Controls.Add(frame);
            return t;
        }

        public class Choice
        {
            public string Key, Text;
            public override string ToString() { return Text; }
        }

        protected ComboBox Combo(int x, int y, int w)
        {
            var c = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat,
                Location = new Point(Metrics.S(x), Metrics.S(y)),
                Size = new Size(Metrics.S(w), Metrics.S(26)),
                BackColor = Theme.P.SurfaceBg,
                ForeColor = Theme.P.Text,
                Font = Theme.FontBody,
            };
            Controls.Add(c);
            return c;
        }

        protected static void Pick(ComboBox c, string key)
        {
            foreach (Choice i in c.Items)
                if (string.Equals(i.Key, key ?? "", StringComparison.OrdinalIgnoreCase)) { c.SelectedItem = i; return; }
            if (c.Items.Count > 0) c.SelectedIndex = 0;
        }

        protected FlatButton Action(string text, int x, int y, int w, ButtonKind kind)
        {
            var b = new FlatButton
            {
                Text = text,
                Kind = kind,
                Location = new Point(Metrics.S(x), Metrics.S(y)),
                Size = new Size(Metrics.S(w), Metrics.S(32)),
            };
            Controls.Add(b);
            return b;
        }
    }

    public class ProfileDialog : Sheet
    {
        readonly ProfileEntry _p;
        readonly Store _store;
        readonly string _originalName;
        readonly bool _isNew;

        TextBox _name, _dir, _args;
        ComboBox _browser, _browserProfile;
        CheckBox _stock;
        FlatButton _browse;

        // The stock entry is the one Claude installed; a new profile is always its own folder,
        // so that choice is simply absent when creating one (Rams 10 - don't offer an option
        // that has one right answer).
        public ProfileDialog(ProfileEntry p, Store store, bool isNew)
            : base(isNew ? "New profile" : "Edit profile", 540, isNew ? 270 : 302)
        {
            _p = p; _store = store; _originalName = p.Name; _isNew = isNew;

            Caption("Name", 20, 22, 100, false);
            _name = Field(130, 18, 390, p.Name);
            _name.TextChanged += delegate { SyncDefaultDir(); };

            int y = 18;
            if (!isNew)
            {
                _stock = new CheckBox
                {
                    Text = "Use the stock data folder (the normal Claude install)",
                    Location = new Point(Metrics.S(130), Metrics.S(50)),
                    Size = new Size(Metrics.S(390), Metrics.S(22)),
                    Checked = p.IsStock,
                    ForeColor = Theme.P.Text,
                    Font = Theme.FontBody,
                    FlatStyle = FlatStyle.Flat,
                };
                _stock.CheckedChanged += delegate { ApplyStockState(); };
                Controls.Add(_stock);
                y = 50;
            }

            Caption("Data folder", 20, y + 36, 100, false);
            _dir = Field(130, y + 32, 300, p.IsStock ? Store.DefaultDirFor(p.Name) : p.Dir);
            _browse = Action("Browse", 440, y + 30, 80, ButtonKind.Ghost);
            _browse.Click += delegate { Browse(); };

            Caption("Extra args", 20, y + 72, 100, false);
            _args = Field(130, y + 68, 390, p.ExtraArgs);

            Caption("Browser", 20, y + 108, 100, false);
            _browser = Combo(130, y + 104, 150);
            _browser.Items.Add(new Choice { Key = "", Text = Browsers.Label("") });
            foreach (var id in Browsers.Ids)
                if (Browsers.Exe(id) != null || id == p.Browser)
                    _browser.Items.Add(new Choice { Key = id, Text = Browsers.Label(id) });
            _browserProfile = Combo(290, y + 104, 230);
            _browser.SelectedIndexChanged += delegate { FillBrowserProfiles(null); };
            Pick(_browser, p.Browser);
            FillBrowserProfiles(p.BrowserProfile);

            Hint("Each profile is its own Claude login, history and settings. Links it opens go to "
               + "the browser and browser profile chosen here.",
                 130, y + 140, 390, 36);

            var ok = Action(isNew ? "Create" : "Save", 350, y + 202, 84, ButtonKind.Primary);
            var cancel = Action("Cancel", 442, y + 202, 78, ButtonKind.Ghost);
            ok.Click += delegate { if (Commit()) DialogResult = DialogResult.OK; };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            CancelButton = null;
            AcceptButton = null;

            ApplyStockState();
            ActiveControl = _name;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { DialogResult = DialogResult.Cancel; return true; }
            if (keyData == Keys.Enter && !(ActiveControl is FlatButton))
            {
                if (Commit()) DialogResult = DialogResult.OK;
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        bool UseStock { get { return _stock != null && _stock.Checked; } }

        string BrowserKey { get { var c = _browser.SelectedItem as Choice; return c == null ? "" : c.Key; } }

        void FillBrowserProfiles(string keep)
        {
            if (keep == null) { var cur = _browserProfile.SelectedItem as Choice; keep = cur == null ? "" : cur.Key; }
            _browserProfile.Items.Clear();
            var id = BrowserKey;
            _browserProfile.Enabled = id.Length > 0;
            _browserProfile.Items.Add(new Choice { Key = "", Text = id.Length > 0 ? "Last used profile" : "-" });
            if (id.Length > 0)
            {
                var found = Browsers.Profiles(id);
                foreach (var kv in found) _browserProfile.Items.Add(new Choice { Key = kv.Key, Text = kv.Value });
                if (!string.IsNullOrEmpty(keep) && !found.Any(kv => string.Equals(kv.Key, keep, StringComparison.OrdinalIgnoreCase)))
                    _browserProfile.Items.Add(new Choice { Key = keep, Text = keep + " (not found)" });
            }
            Pick(_browserProfile, keep);
        }

        void ApplyStockState()
        {
            _dir.Enabled = !UseStock;
            _browse.Enabled = !UseStock;
            _dir.ForeColor = UseStock ? Theme.P.TextMuted : Theme.P.Text;
        }

        // For a new profile, while the folder is still the default, follow the name as it's
        // typed - one less thing to keep in your head (cognitive load: offload it). An existing
        // profile keeps its folder on rename, or its login and history would seem to vanish.
        void SyncDefaultDir()
        {
            if (UseStock || !_isNew) return;
            var currentDefault = Store.DefaultDirFor(_originalName ?? "");
            if (string.IsNullOrEmpty(_dir.Text)
                || string.Equals(_dir.Text, currentDefault, StringComparison.OrdinalIgnoreCase)
                || (_dir.Text.StartsWith(Store.Root, StringComparison.OrdinalIgnoreCase)
                    && !Directory.Exists(_dir.Text)))
            {
                _dir.Text = Store.DefaultDirFor(_name.Text.Trim());
            }
        }

        void Browse()
        {
            using (var fb = new FolderBrowserDialog
            {
                Description = "Choose the data folder for this profile",
                SelectedPath = Directory.Exists(_dir.Text) ? _dir.Text : Store.Root,
            })
            {
                if (fb.ShowDialog(this) == DialogResult.OK) _dir.Text = fb.SelectedPath;
            }
        }

        bool Commit()
        {
            var name = _name.Text.Trim();
            var badName = Store.CheckName(name);
            if (badName != null) return Fail(badName);

            var clash = _store.Find(name);
            if (clash != null && clash != _p)
                return Fail("There is already a profile called \"" + name + "\".");

            var dir = UseStock ? "" : _dir.Text.Trim().TrimEnd('\\');
            if (!UseStock)
            {
                if (dir.Length == 0)
                    return Fail("Choose a data folder, or tick the stock data folder box.");
                var badDir = Store.CheckDir(dir, _p, _store.Config.Profiles);
                if (badDir != null) return Fail(badDir);
                dir = Path.GetFullPath(dir);

                try { Directory.CreateDirectory(dir); }
                catch (Exception ex) { return Fail("Could not create " + dir + "\n\n" + ex.Message); }
            }

            if (!_isNew && !string.Equals(name, _originalName, StringComparison.OrdinalIgnoreCase))
                _store.Forget(_originalName);
            _p.Name = name;
            _p.Dir = dir;
            _p.ExtraArgs = _args.Text.Trim();
            _p.Browser = BrowserKey;
            var bp = _browserProfile.SelectedItem as Choice;
            _p.BrowserProfile = _p.Browser.Length > 0 && bp != null ? bp.Key : "";
            return true;
        }

        bool Fail(string message)
        {
            MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    public class RemoveDialog : Sheet
    {
        CheckBox _delete;
        public bool DeleteFiles { get { return _delete.Checked && _delete.Enabled; } }

        public RemoveDialog(ProfileEntry p) : base("Remove profile", 460, 200)
        {
            var title = Caption("Remove \"" + p.Name + "\" from HydraClaude?", 20, 22, 420, false);
            title.Font = Theme.FontRow;
            title.Size = new Size(Metrics.S(420), Metrics.S(24));

            Hint(p.IsStock
                    ? "This removes the entry only. The Claude installation is untouched."
                    : "This removes the entry only. The folder and everything in it stays where it is.",
                 20, 54, 420, 36);

            _delete = new CheckBox
            {
                Text = p.IsStock ? "No folder to delete" : "Also send the folder to the Recycle Bin",
                Location = new Point(Metrics.S(20), Metrics.S(96)),
                Size = new Size(Metrics.S(420), Metrics.S(22)),
                Enabled = !p.IsStock && Directory.Exists(p.Dir),
                ForeColor = Theme.P.Text,
                Font = Theme.FontBody,
                FlatStyle = FlatStyle.Flat,
            };
            Controls.Add(_delete);

            if (!p.IsStock) Hint(p.Dir, 40, 118, 400, 18);

            var remove = Action("Remove", 274, 150, 84, ButtonKind.Primary);
            var cancel = Action("Cancel", 366, 150, 74, ButtonKind.Ghost);
            remove.Click += delegate { DialogResult = DialogResult.OK; };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            ActiveControl = cancel;     // destructive action never has default focus (H5)
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { DialogResult = DialogResult.Cancel; return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    public class SettingsDialog : Sheet
    {
        readonly HydraConfig _cfg;
        TextBox _family, _aumid;
        Label _detected;

        public SettingsDialog(HydraConfig cfg) : base("Settings", 560, 320)
        {
            _cfg = cfg;

            Hint("HydraClaude finds the installed Claude package every time it runs, so app "
               + "updates cannot break it. Change these only if detection fails.",
                 20, 18, 520, 34);

            Caption("Package family", 20, 66, 110, false);
            _family = Field(140, 62, 400, cfg.PackageFamilyName);

            Caption("AUMID override", 20, 102, 110, false);
            _aumid = Field(140, 98, 400, cfg.AumidOverride);

            var detect = Action("Detect now", 140, 130, 96, ButtonKind.Ghost);
            detect.Click += delegate { Detect(); };

            _detected = new Label
            {
                Location = new Point(Metrics.S(140), Metrics.S(172)),
                Size = new Size(Metrics.S(400), Metrics.S(74)),
                ForeColor = Theme.P.TextMuted,
                Font = Theme.FontBody,
                UseMnemonic = false,
            };
            Controls.Add(_detected);
            Caption("Detected", 20, 172, 110, false);

            Hint(Store.ConfigPath, 20, 254, 520, 18);

            var ok = Action("Save", 372, 274, 78, ButtonKind.Primary);
            var cancel = Action("Cancel", 458, 274, 78, ButtonKind.Ghost);
            ok.Click += delegate
            {
                _cfg.PackageFamilyName = _family.Text.Trim();
                _cfg.AumidOverride = _aumid.Text.Trim();
                DialogResult = DialogResult.OK;
            };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };

            Detect();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { DialogResult = DialogResult.Cancel; return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        void Detect()
        {
            var info = Packaging.Resolve(new HydraConfig
            {
                PackageFamilyName = _family.Text.Trim(),
                AumidOverride = "",
            });

            var lines = new List<string>
            {
                "AUMID     " + info.Aumid + "   (" + info.Source + ")",
                "Package   " + (info.FullName ?? "-"),
                "Version   " + (info.Version ?? "-"),
            };
            if (info.Error != null) lines.Add("Note      " + info.Error);
            _detected.Text = string.Join(Environment.NewLine, lines.ToArray());
            _detected.ForeColor = info.Resolved ? Theme.P.TextMuted : Theme.P.Accent;
        }
    }

    // ---------------------------------------------------------- entry point

    public static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);

        static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

        [STAThread]
        public static int Main(string[] args)
        {
            var cli = Cli.Parse(args);
            if (cli.SelfTest) return SelfTest.Run();
            if (cli.Unregister) { Links.Unregister(); return 0; }
            if (cli.InstallMachine || cli.UninstallMachine)
            {
                if (!Links.IsAdmin())
                {
                    MessageBox.Show("Run this as administrator: it writes to Program Files and the machine-wide registry.",
                        "HydraClaude", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
                var err = cli.InstallMachine ? Links.InstallMachine(Application.ExecutablePath) : Links.UninstallMachine();
                if (err != null)
                    MessageBox.Show(err, "HydraClaude", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return err == null ? 0 : 1;
            }

            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Links come first: one clicked inside Claude starts this process inside Claude's
            // package, and forwarding a link creates nothing there.
            if (cli.Url != null || cli.Web != null)
            {
                Store linkStore;
                try { linkStore = Store.Load(); }
                catch { linkStore = null; }
                if (cli.Web != null) return OpenWeb(linkStore, cli.Web);
                return linkStore == null ? 1 : OpenUrl(linkStore, cli.Url);
            }

            if (Cli.InsidePackage())
            {
                MessageBox.Show("HydraClaude was started from inside the Claude app, so Windows would "
                    + "keep new profile folders inside Claude's own package, where uninstalling Claude "
                    + "deletes them.\n\nStart HydraClaude from the Start menu, the desktop or File Explorer instead.",
                    "HydraClaude", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }

            Store store;
            try { store = Store.Load(); }
            catch (Exception ex)
            {
                MessageBox.Show("HydraClaude could not read its configuration.\n\n" + ex.Message,
                    "HydraClaude", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            // The launch path stays deliberately thin: no window, no WMI, no theme work.
            if (!cli.Gui && cli.Profile != null) return LaunchDirect(store, cli.Profile);

            if (Links.Register(store.Config, Application.ExecutablePath))
                try { store.Save(); } catch { }

            bool fresh;
            using (var single = new Mutex(true, "HydraClaude.Manager." + Environment.UserName, out fresh))
            {
                if (!fresh && !Demo.On)     // a demo window runs beside the real manager
                {
                    // Already parked in the tray - wake that one instead of starting a second.
                    PostMessage(HWND_BROADCAST, MainForm.ShowMessage, IntPtr.Zero, IntPtr.Zero);
                    return 0;
                }

                using (var g = Graphics.FromHwnd(IntPtr.Zero)) Metrics.Scale = g.DpiX / 96f;
                Application.Run(new MainForm(store, false));
                return 0;
            }
        }

        // `HydraClaude.exe --open-url claude://...` - Windows calls this once HydraClaude is the
        // claude:// handler. One profile open: it gets the link. Several: ask which.
        static int OpenUrl(Store store, string url)
        {
            if (!url.StartsWith("claude:", StringComparison.OrdinalIgnoreCase)) return 1;
            var targets = Links.Targets(store.Config.Profiles, RunningScan.Scan());
            if (targets.Count == 0) return 1;
            var p = targets.Count == 1 ? targets[0] : AskProfile(targets);
            if (p == null) return 0;

            var err = Launcher.Launch(p, Packaging.Resolve(store.Config), url);
            if (!Cli.InsidePackage())
                try { store.Save(); }
                catch { }
            if (err != null)
            {
                MessageBox.Show(err, "Claude - " + p.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            return 0;
        }

        // `HydraClaude.exe --open-web https://...` - Windows calls this once HydraClaude handles
        // web links. A link from a Claude profile that has a browser set opens there; every
        // other link goes to the browser that was the default before.
        static int OpenWeb(Store store, string url)
        {
            url = Browsers.CleanUrl(url);
            if (url == null) return 1;
            if (store != null)
            {
                var profiles = store.Config.Profiles;
                var p = Links.SourceProfile(profiles, RunningScan.Windows(RunningScan.List()),
                    RunningScan.ParentOf(System.Diagnostics.Process.GetCurrentProcess().Id));
                if (p != null && !string.IsNullOrEmpty(p.Browser) && Browsers.Open(p.Browser, p.BrowserProfile, url))
                    return 0;
            }
            if (Browsers.PassThrough(store == null ? null : store.Config.PassThroughProgId, url)) return 0;
            MessageBox.Show("HydraClaude could not open this link in any browser:\n\n" + url,
                "HydraClaude", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        static ProfileEntry AskProfile(List<ProfileEntry> targets)
        {
            ProfileEntry chosen = null;
            using (var f = new Form
            {
                Text = "Open Claude link in...", FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen, MaximizeBox = false, MinimizeBox = false,
                TopMost = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(12), Icon = Assets.Load(Assets.App, 32),
            })
            {
                var list = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill };
                foreach (var t in targets)
                {
                    var p = t;
                    var b = new Button { Text = p.Name, AutoSize = true, MinimumSize = new Size(260, 36) };
                    b.Click += (s, e) => { chosen = p; f.Close(); };
                    list.Controls.Add(b);
                }
                f.Controls.Add(list);
                f.ShowDialog();
            }
            return chosen;
        }

        // `HydraClaude.exe <name>` - what the desktop shortcuts call. An unknown name is
        // created on the spot so a hand-made shortcut still works.
        static int LaunchDirect(Store store, string name)
        {
            var p = store.Find(name);
            if (p == null)
            {
                var badName = Store.CheckName(name);
                if (badName != null)
                {
                    MessageBox.Show(badName, "Claude - " + name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                // A renamed profile keeps its folder, so a shortcut made under the old name
                // still finds it by folder instead of starting an empty profile beside it.
                var dir = RunningScan.Normalize(Store.DefaultDirFor(name));
                p = store.Config.Profiles.FirstOrDefault(x => !x.IsStock
                    && string.Equals(RunningScan.Normalize(x.Dir), dir, StringComparison.OrdinalIgnoreCase));
            }
            if (p == null)
            {
                p = new ProfileEntry
                {
                    Name = name,
                    Dir = Store.DefaultDirFor(name),
                    ExtraArgs = "",
                    LastLaunched = "",
                };
                store.Config.Profiles.Add(p);
            }

            var pkg = Packaging.Resolve(store.Config);
            var err = Launcher.Launch(p, pkg);
            try { store.Save(); }
            catch { }

            if (err != null)
            {
                MessageBox.Show(err, "Claude - " + name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            return 0;
        }
    }
}
