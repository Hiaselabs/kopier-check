using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Media;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KopierCheck
{
    /// <summary>
    /// Copy-Paste-Begleiter: zeigt immer, was in der Zwischenablage ist,
    /// leuchtet bei Strg+C / Strg+V auf und warnt, wenn alter Inhalt eingefügt wird.
    /// </summary>
    internal sealed class MainForm : Form
    {
        // ---- Schwellen ---------------------------------------------------
        const int SlowThresholdMs = 400;   // ab hier: Programm hat getrödelt
        const int TimeoutMs = 2500;        // ab hier: nichts kopiert
        const int DebounceMs = 250;        // mehrere Updates pro Kopiervorgang zusammenfassen
        const int HoldMs = 900;            // so lange volle Farbe
        const int CtrlAloneWaitMs = 450;   // kurz warten, ob doch noch ein C/V kommt
        const int BounceMs = 30;           // Taste löst schneller wieder aus als ein Mensch kann
        const int KeepKeysMs = 10000;      // Tasten-Spur: danach aus dem RAM werfen
        const int OldContentWindowMs = 60000;
        const int MaxShownChars = 50000;

        const string Legend =
            "Kopier-Check – dein Begleiter beim Kopieren und Einfügen\n\n" +
            "„In der Zwischenablage“ zeigt immer, was gerade drin ist:\n" +
            "Text, Bild oder Dateien – plus Hinweise wie „Leerzeichen am Ende“.\n\n" +
            "Die Zeile oben leuchtet kurz auf:\n" +
            "✓ Grün – kopiert\n" +
            "↓ Türkis – eingefügt (Strg+V)\n" +
            "! Orange – kopiert, aber das Programm hat getrödelt\n" +
            "✕ Rot – nicht kopiert, oder du hast ALTEN Inhalt eingefügt\n" +
            "✓ Blau – kopiert ohne Tastenkürzel (Maus/Menü)\n" +
            "~ Lila – knapp daneben (Strg und C/V nicht gleichzeitig)\n\n" +
            "Leuchtet gar nichts, kam die Taste nicht an. Die Tasten-Spur zeigt,\n" +
            "was wirklich ankam: „Strg + C“ = richtig, „Strg › C“ = nacheinander.\n" +
            "Die Tasten-Spur liegt nur im Arbeitsspeicher und ist nach 8 s weg.\n\n" +
            "Nichts verlässt den PC. Gespeichert wird nur die Notiz.";

        // ---- UI ----------------------------------------------------------
        readonly float s;
        readonly TableLayoutPanel layout;
        readonly StatusView status;
        readonly KeyStripView strip;
        readonly Label clipHeader;
        readonly Panel clipFrame;
        readonly TextBox clipText;
        readonly PictureBox clipImage;
        readonly Label clipHints;
        readonly Label historyHeader;
        readonly ListBox historyList;
        readonly Label notesHeader;
        readonly TextBox notes;
        readonly ContextMenuStrip menu;
        readonly ToolStripMenuItem miTop, miTrace, miShow, miMiss, miSound;
        readonly List<ToolStripMenuItem> fadeItems = new List<ToolStripMenuItem>();
        readonly Timer tick;
        readonly Timer saveTimer;
        readonly Timer clipTimer;
        readonly ToolTip tip;
        readonly Font histBold, histSmall, histMono, hintFont, hintBold;
        readonly uint cfExclude, cfIgnore;

        // ---- Einstellungen -----------------------------------------------
        int fadeSeconds = 5;

        // ---- Zustand: Kopieren/Einfügen ----------------------------------
        long pendingKeyMs = -1;
        string pendingKeyName;
        string pendingApp;
        CopyEvent failEvent;
        long failKeyMs = -1;
        string failKeyName;
        string failApp;
        long lastClipMs = -100000;
        long lastCopyKeyMs = -100000;
        long lastMissMs = -100000;
        long ctrlAloneMs = -1;
        CopyEvent snippetTarget;

        // ---- Zustand: Inhalt der Zwischenablage --------------------------
        string clipSummary = "leer";
        string clipSnippet = "";
        string clipOwner = "";
        long clipTimeMs = -1;
        bool clipEmpty = true;
        bool clipHidden;
        string clipStoredText;
        string clipStoredHints = "";
        bool clipStoredWarn;

        // ---- Zustand: Anzeige --------------------------------------------
        Color flashColor = Palette.Note;
        Kind flashKind = Kind.None;
        long flashStartMs = -100000;
        bool holdFlash;
        Color currentBg = Color.Empty, currentBorder = Color.Empty, currentFrame = Color.Empty;
        long lastResultMs = -1;
        int cntCopy, cntPaste, cntFail, cntSlow, cntMiss;

        // Tasten-Spur – nur im Arbeitsspeicher
        readonly List<KeyHit> presses = new List<KeyHit>();
        readonly Dictionary<uint, KeyHit> openByVk = new Dictionary<uint, KeyHit>();
        readonly Dictionary<uint, long> lastUpByVk = new Dictionary<uint, long>();
        bool stripDirty;

        KeyboardWatcher watcher;
        bool hookOk;
        bool clipboardOk;
        bool loading;

        readonly string dataDir, notesPath, settingsPath;

        public MainForm()
        {
            loading = true;
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KopierCheck");
            notesPath = Path.Combine(dataDir, "notiz.txt");
            settingsPath = Path.Combine(dataDir, "einstellungen.ini");
            cfExclude = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            cfIgnore = Native.RegisterClipboardFormat("Clipboard Viewer Ignore");

            using (var g = Graphics.FromHwnd(IntPtr.Zero)) s = g.DpiX / 96f;

            AutoScaleMode = AutoScaleMode.None;
            Text = "Kopier-Check";
            FormBorderStyle = FormBorderStyle.SizableToolWindow;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            TopMost = true;
            Font = new Font("Segoe UI", 9f);
            MinimumSize = new Size(S(280), S(360));
            Padding = new Padding(S(4));
            BackColor = Palette.BorderRest;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            tip = new ToolTip { AutoPopDelay = 30000, InitialDelay = 500 };
            histBold = new Font("Segoe UI", 9f, FontStyle.Bold);
            histSmall = new Font("Segoe UI", 8.5f);
            histMono = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            hintFont = new Font("Segoe UI", 8.5f);
            hintBold = new Font("Segoe UI", 8.5f, FontStyle.Bold);

            // ---- Menü -----------------------------------------------------
            menu = new ContextMenuStrip();
            miTop = CheckItem("Immer im Vordergrund", true, (o, e) => { TopMost = miTop.Checked; SaveSettings(); });
            miShow = CheckItem("Inhalt der Zwischenablage anzeigen", true, (o, e) => { ShowClip(); SaveSettings(); });
            miTrace = CheckItem("Tasten-Spur anzeigen (nur RAM)", true, (o, e) => { ApplyTrace(); SaveSettings(); });
            miMiss = CheckItem("Fehlgriffe melden (lila)", true, (o, e) => SaveSettings());
            miSound = CheckItem("Ton bei Problemen", false, (o, e) => SaveSettings());
            var miFade = new ToolStripMenuItem("Leuchtdauer");
            foreach (int sec in new[] { 2, 5, 10, 20 })
            {
                int captured = sec;
                var it = new ToolStripMenuItem(sec + " Sekunden") { Tag = sec };
                it.Click += (o, e) => { fadeSeconds = captured; UpdateFadeChecks(); SaveSettings(); };
                fadeItems.Add(it);
                miFade.DropDownItems.Add(it);
            }
            menu.Items.Add(miTop);
            menu.Items.Add(miShow);
            menu.Items.Add(miTrace);
            menu.Items.Add(miMiss);
            menu.Items.Add(miSound);
            menu.Items.Add(miFade);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Verlauf und Zähler leeren", null, (o, e) => ResetAll()));
            menu.Items.Add(new ToolStripMenuItem("Was bedeuten die Farben?", null, (o, e) => ShowLegend()));
            menu.Items.Add(new ToolStripMenuItem("Ordner mit der Notiz öffnen", null, (o, e) => OpenDataDir()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Beenden", null, (o, e) => Close()));

            // ---- Layout ---------------------------------------------------
            layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 9,
                Padding = new Padding(0),
                Margin = new Padding(0),
                BackColor = Palette.Note
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50 * s));   // 0 Status
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34 * s));   // 1 Tasten-Spur
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24 * s));   // 2 "In der Zwischenablage"
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 48f));       // 3 Inhalt
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20 * s));   // 4 Hinweise
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24 * s));   // 5 "Verlauf"
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 30f));       // 6 Verlauf
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24 * s));   // 7 "Notizen"
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 22f));       // 8 Notizen

            status = new StatusView(s) { Dock = DockStyle.Fill, Margin = new Padding(0), ContextMenuStrip = menu };
            status.SettingsButton.Click += (o, e) => menu.Show(status.SettingsButton, new Point(0, status.SettingsButton.Height));
            tip.SetToolTip(status, "Was gerade passiert ist · Rechtsklick oder ⚙ = Einstellungen");
            tip.SetToolTip(status.SettingsButton, "Einstellungen und Erklärung");

            strip = new KeyStripView(s)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                BackColor = Color.FromArgb(250, 240, 175),
                Presses = presses,
                ContextMenuStrip = menu
            };
            tip.SetToolTip(strip, "Was die Tastatur wirklich geschickt hat.\n" +
                                  "„Strg + C“ = gleichzeitig · „Strg › C“ = nacheinander · rot umrandet = doppelt ausgelöst\n" +
                                  "Nur im Arbeitsspeicher, nach 8 Sekunden ausgeblendet, nach 10 Sekunden gelöscht.");

            clipHeader = MakeHeader("In der Zwischenablage");
            clipHeader.ContextMenuStrip = menu;

            clipFrame = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(S(6), 0, S(6), 0),
                Padding = new Padding(S(3)),
                BackColor = Palette.FrameRest
            };
            clipText = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 10f),
                ForeColor = Palette.Text
            };
            clipText.BackColor = Color.FromArgb(255, 254, 240); // nach ReadOnly setzen, sonst grau
            clipText.KeyDown += (o, e) =>
            {
                if (e.Control && e.KeyCode == Keys.A) { clipText.SelectAll(); e.SuppressKeyPress = true; }
            };
            clipImage = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.FromArgb(255, 254, 240),
                Visible = false
            };
            clipFrame.Controls.Add(clipImage);
            clipFrame.Controls.Add(clipText);
            tip.SetToolTip(clipText, "Genau das wird bei Strg+V eingefügt");

            clipHints = new Label
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(S(8), 0, S(6), 0),
                Font = hintFont,
                ForeColor = Palette.SubText,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };

            historyHeader = MakeHeader("Verlauf");
            historyHeader.ContextMenuStrip = menu;
            tip.SetToolTip(historyHeader, Legend);

            historyList = new ListBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(S(6), 0, S(6), 0),
                BorderStyle = BorderStyle.None,
                BackColor = Palette.Note,
                IntegralHeight = false,
                SelectionMode = SelectionMode.None,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = Math.Min(255, S(52)),
                ContextMenuStrip = menu
            };
            historyList.DrawItem += DrawHistoryItem;

            notesHeader = MakeHeader("Notizen  (wird automatisch gespeichert)");

            notes = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(S(8), 0, S(6), S(4)),
                Multiline = true,
                AcceptsReturn = true,
                AcceptsTab = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None,
                BackColor = Palette.Note,
                Font = new Font("Segoe UI", 10.5f)
            };
            notes.KeyDown += (o, e) =>
            {
                if (e.Control && e.KeyCode == Keys.A) { notes.SelectAll(); e.SuppressKeyPress = true; }
            };

            layout.Controls.Add(status, 0, 0);
            layout.Controls.Add(strip, 0, 1);
            layout.Controls.Add(clipHeader, 0, 2);
            layout.Controls.Add(clipFrame, 0, 3);
            layout.Controls.Add(clipHints, 0, 4);
            layout.Controls.Add(historyHeader, 0, 5);
            layout.Controls.Add(historyList, 0, 6);
            layout.Controls.Add(notesHeader, 0, 7);
            layout.Controls.Add(notes, 0, 8);
            Controls.Add(layout);

            // Standardgröße/-position: unten rechts
            var wa = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(S(380), S(680));
            Location = new Point(wa.Right - Width - S(24), wa.Bottom - Height - S(24));

            LoadSettings();
            LoadNotes();
            UpdateFadeChecks();
            TopMost = miTop.Checked;
            ApplyTrace();

            saveTimer = new Timer { Interval = 1000 };
            saveTimer.Tick += (o, e) => { saveTimer.Stop(); SaveNotes(); };
            notes.TextChanged += (o, e) => { if (!loading) { saveTimer.Stop(); saveTimer.Start(); } };

            clipTimer = new Timer { Interval = 60 };
            clipTimer.Tick += (o, e) => { clipTimer.Stop(); ReadClip(); };

            tick = new Timer { Interval = 40 };
            tick.Tick += OnTick;

            UpdateColor(Clock.Ms);
            UpdateCounters();
            loading = false;
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }

        int S(float v)
        {
            return (int)Math.Round(v * s);
        }

        ToolStripMenuItem CheckItem(string text, bool initial, EventHandler changed)
        {
            var it = new ToolStripMenuItem(text) { CheckOnClick = true, Checked = initial };
            it.CheckedChanged += (o, e) => { if (!loading) changed(o, e); };
            return it;
        }

        Label MakeHeader(string text)
        {
            return new Label
            {
                Text = text,
                Dock = DockStyle.Fill,
                Margin = new Padding(S(8), 0, S(6), 0),
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = Palette.SubText,
                TextAlign = ContentAlignment.BottomLeft,
                AutoEllipsis = true
            };
        }

        // ================================================================
        //  Start / Ende
        // ================================================================

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            watcher = new KeyboardWatcher();
            watcher.CopyKey += (name, hwnd, t) => Post(() => OnCopyKey(name, hwnd, t));
            watcher.PasteKey += (name, hwnd, t) => Post(() => OnPasteKey(name, hwnd, t));
            watcher.LateKey += (key, gap, t) => Post(() => OnLateKey(key, gap, t));
            watcher.CtrlAlone += t => Post(() => { if (pendingKeyMs < 0) ctrlAloneMs = t; });
            watcher.KeyRaw += (vk, scan, flags, down, t) => Post(() => OnKeyRaw(vk, scan, flags, down, t));
            hookOk = watcher.Start();

            ReadClip();
            clipOwner = "";  // Herkunft des schon vorhandenen Inhalts unbekannt
            clipTimeMs = -1;
            UpdateClipHeader(Clock.Ms);
            ShowIdle();
            tick.Start();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            clipboardOk = Native.AddClipboardFormatListener(Handle);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            Native.RemoveClipboardFormatListener(Handle);
            base.OnHandleDestroyed(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            tick.Stop();
            saveTimer.Stop();
            SaveNotes();
            SaveSettings();
            presses.Clear();
            base.OnFormClosing(e);
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            SaveSettings();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_CLIPBOARDUPDATE)
            {
                OnClipboardUpdate();
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        void Post(Action a)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(a);
            }
            catch
            {
                // Fenster wird gerade geschlossen
            }
        }

        // ================================================================
        //  Tasten-Spur (nur RAM)
        // ================================================================

        void OnKeyRaw(uint vk, uint scan, uint flags, bool down, long t)
        {
            if (!miTrace.Checked) return;
            if (down)
            {
                var p = new KeyHit
                {
                    Vk = vk,
                    Label = Native.KeyName(vk, scan, flags),
                    DownMs = t,
                    IsCtrl = vk == 0xA2 || vk == 0xA3 || vk == 0x11,
                    IsCopy = vk == 0x43 || vk == 0x58 || vk == 0x2D || vk == 0x56
                };
                long lastUp;
                if (lastUpByVk.TryGetValue(vk, out lastUp) && t - lastUp < BounceMs) p.Bounce = true;
                presses.Add(p);
                openByVk[vk] = p;
                while (presses.Count > 80) presses.RemoveAt(0);

                if (p.Bounce && (p.IsCtrl || p.IsCopy) && miMiss.Checked)
                {
                    cntMiss++;
                    AddEvent(Kind.Miss, "Taste " + p.Label + " hat doppelt ausgelöst",
                        "nach nur " + (t - lastUp) + " ms – Taste prellt?", BuildTrace(t - 1000, t));
                    UpdateCounters();
                }
            }
            else
            {
                KeyHit p;
                if (openByVk.TryGetValue(vk, out p))
                {
                    p.UpMs = t;
                    openByVk.Remove(vk);
                }
                lastUpByVk[vk] = t;
            }
            stripDirty = true;
        }

        void ApplyTrace()
        {
            strip.TraceOn = miTrace.Checked;
            strip.Visible = miTrace.Checked;
            layout.RowStyles[1].Height = miTrace.Checked ? 34 * s : 0;
            if (!miTrace.Checked)
            {
                presses.Clear();
                openByVk.Clear();
                lastUpByVk.Clear();
            }
            strip.Invalidate();
        }

        /// <summary>PC gesperrt oder Benutzer gewechselt: Tasten-Spur sofort vergessen.</summary>
        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.SessionLogon) return;
            Post(() =>
            {
                presses.Clear();
                openByVk.Clear();
                lastUpByVk.Clear();
                strip.Invalidate();
            });
        }

        string BuildTrace(long from, long to)
        {
            if (!miTrace.Checked) return null;
            var list = new List<KeyHit>();
            foreach (var p in presses)
                if (p.DownMs >= from && p.DownMs <= to) list.Add(p);
            if (list.Count == 0) return "(keine Taste gesehen)";
            int start = Math.Max(0, list.Count - 6);
            var sb = new StringBuilder();
            for (int i = start; i < list.Count; i++)
            {
                if (i > start) sb.Append(' ').Append(KeyStripView.Separator(list[i - 1], list[i])).Append(' ');
                sb.Append(list[i].Label);
                if (list[i].Bounce) sb.Append("(doppelt)");
            }
            return sb.ToString();
        }

        // ================================================================
        //  Kopieren
        // ================================================================

        void OnCopyKey(string name, IntPtr hwnd, long t)
        {
            pendingKeyMs = t;
            pendingKeyName = name;
            pendingApp = Native.ProcessNameOf(hwnd);
            failEvent = null;
            lastCopyKeyMs = t;
            ctrlAloneMs = -1;
            Flash(Kind.Pending, name + " angekommen …", "warte, ob " + AppName(pendingApp) + " kopiert", true);
        }

        void OnClipboardUpdate()
        {
            long now = Clock.Ms;
            clipTimer.Stop();
            clipTimer.Start(); // Inhalt kurz danach lesen (Quelle schreibt evtl. noch)

            if (now - lastClipMs < DebounceMs)
            {
                lastClipMs = now; // gehört noch zum selben Kopiervorgang
                return;
            }
            lastClipMs = now;
            clipTimeMs = now;

            string owner = Native.ProcessNameOf(Native.GetClipboardOwner());
            clipOwner = owner;
            CopyEvent ev;

            if (pendingKeyMs >= 0)
            {
                long d = Math.Max(0, now - pendingKeyMs);
                string name = pendingKeyName;
                string app = pendingApp;
                string trace = BuildTrace(pendingKeyMs - 1500, pendingKeyMs + 50);
                pendingKeyMs = -1;
                if (app != "?") clipOwner = app;
                cntCopy++;

                if (d <= SlowThresholdMs)
                {
                    Flash(Kind.Ok, "Kopiert aus " + AppName(app), name + " → sofort kopiert (" + d + " ms)", false);
                    ev = AddEvent(Kind.Ok, "Kopiert aus " + AppName(app), name + " · " + d + " ms", trace);
                }
                else
                {
                    cntSlow++;
                    Flash(Kind.Slow, "Kopiert – aber langsam", AppName(app) + " brauchte " + FormatMs(d) + " – Programm hing", false);
                    ev = AddEvent(Kind.Slow, "Kopiert aus " + AppName(app) + " – " + FormatMs(d) + " gedauert", name + " · Programm hing", trace);
                }
            }
            else if (failEvent != null && now - failKeyMs < 30000)
            {
                long d = now - failKeyMs;
                if (cntFail > 0) cntFail--;
                cntCopy++;
                cntSlow++;
                if (failApp != "?") clipOwner = failApp;
                Flash(Kind.Slow, "Doch noch kopiert – sehr spät", AppName(failApp) + " hing " + FormatMs(d), false);
                failEvent.Kind = Kind.Slow;
                failEvent.Headline = "Kopiert aus " + AppName(failApp) + " – erst nach " + FormatMs(d);
                failEvent.Meta = failKeyName + " · Programm hing richtig";
                ev = failEvent;
                failEvent = null;
                historyList.Invalidate();
            }
            else
            {
                cntCopy++;
                Flash(Kind.Mouse, "Kopiert (ohne Strg+C)", "über Maus/Menü · von " + owner, false);
                ev = AddEvent(Kind.Mouse, "Kopiert ohne Strg+C", "von " + owner, null);
            }

            snippetTarget = ev; // Inhalt wird nach dem Lesen angehängt
            UpdateCounters();
        }

        void OnLateKey(string key, long gap, long t)
        {
            ctrlAloneMs = -1;
            if (!miMiss.Checked) return;
            cntMiss++;
            lastMissMs = t;
            string what = key == "C" ? "nichts kopiert" : "nichts eingefügt";
            AddEvent(Kind.Miss, "Knapp daneben: Strg zu früh losgelassen", key + " kam " + gap + " ms nach Strg – " + what, BuildTrace(t - 1200, t));
            if (pendingKeyMs < 0)
            {
                Flash(Kind.Miss, "Knapp daneben – " + what, "Strg " + gap + " ms vor dem " + key + " losgelassen", false);
                Beep();
            }
            UpdateCounters();
        }

        void ReportCtrlAlone(long t)
        {
            if (!miMiss.Checked) return;
            cntMiss++;
            lastMissMs = t;
            AddEvent(Kind.Miss, "Nur Strg gedrückt – kein C/V", "Finger daneben oder Taste hakt?", BuildTrace(t - 1000, t));
            if (lastCopyKeyMs < t && pendingKeyMs < 0)
            {
                Flash(Kind.Miss, "Nur Strg – kein C/V angekommen", "Finger daneben? Es ist nichts passiert", false);
                Beep();
            }
            UpdateCounters();
        }

        // ================================================================
        //  Einfügen
        // ================================================================

        void OnPasteKey(string name, IntPtr hwnd, long t)
        {
            string app = Native.ProcessNameOf(hwnd);
            ctrlAloneMs = -1;
            string what = clipHidden ? "verborgener Inhalt" : clipSummary;
            string snip = clipHidden || string.IsNullOrEmpty(clipSnippet) ? "" : " · „" + clipSnippet + "“";
            string trace = BuildTrace(t - 1500, t);

            if (pendingKeyMs >= 0)
            {
                cntFail++;
                Flash(Kind.Fail, "Zu früh eingefügt!", "Kopieren war noch nicht fertig – evtl. alter Inhalt", false);
                AddEvent(Kind.Fail, "Zu früh eingefügt in " + AppName(app), name + " kam, bevor " + pendingKeyName + " fertig war" + snip, trace);
                Beep();
            }
            else if (failKeyMs >= 0 && t - failKeyMs < OldContentWindowMs && lastClipMs < failKeyMs)
            {
                cntFail++;
                Flash(Kind.Fail, "Alter Inhalt eingefügt!", "Dein letztes " + failKeyName + " hat nicht kopiert", false);
                AddEvent(Kind.Fail, "Alter Inhalt eingefügt in " + AppName(app), "letztes Kopieren ging schief" + snip, trace);
                Beep();
            }
            else if (t - lastMissMs < OldContentWindowMs && lastClipMs < lastMissMs && lastMissMs > lastCopyKeyMs)
            {
                cntFail++;
                Flash(Kind.Fail, "Alter Inhalt eingefügt!", "Dein letzter Kopierversuch ging daneben", false);
                AddEvent(Kind.Fail, "Alter Inhalt eingefügt in " + AppName(app), "letzter Kopierversuch ging daneben" + snip, trace);
                Beep();
            }
            else if (clipEmpty)
            {
                cntFail++;
                Flash(Kind.Fail, "Zwischenablage ist leer", name + " in " + AppName(app) + " – nichts zum Einfügen", false);
                AddEvent(Kind.Fail, "Nichts zum Einfügen", name + " in " + AppName(app) + " · Zwischenablage leer", trace);
                Beep();
            }
            else
            {
                cntPaste++;
                Flash(Kind.Paste, "Eingefügt in " + AppName(app), name + " · " + what, false);
                AddEvent(Kind.Paste, "Eingefügt in " + AppName(app), what + snip, trace);
            }
            UpdateCounters();
        }

        // ================================================================
        //  Takt
        // ================================================================

        void OnTick(object sender, EventArgs e)
        {
            long now = Clock.Ms;

            if (ctrlAloneMs >= 0 && now - ctrlAloneMs > CtrlAloneWaitMs)
            {
                long t = ctrlAloneMs;
                ctrlAloneMs = -1;
                ReportCtrlAlone(t);
            }

            if (pendingKeyMs >= 0)
            {
                long waited = now - pendingKeyMs;
                if (waited > TimeoutMs)
                {
                    cntFail++;
                    failKeyMs = pendingKeyMs;
                    failKeyName = pendingKeyName;
                    failApp = pendingApp;
                    string trace = BuildTrace(pendingKeyMs - 1500, pendingKeyMs + 50);
                    pendingKeyMs = -1;
                    Flash(Kind.Fail, "Nicht kopiert!", failKeyName + " kam an, " + AppName(failApp) + " hat nichts kopiert – alter Inhalt bleibt", false);
                    failEvent = AddEvent(Kind.Fail, failKeyName + " kam an – nichts kopiert",
                        AppName(failApp) + " hat nicht reagiert (nichts markiert? hängt?)", trace);
                    UpdateCounters();
                    Beep();
                }
                else if (waited > SlowThresholdMs)
                {
                    status.Detail = AppName(pendingApp) + " lässt auf sich warten … " + waited + " ms";
                    status.Invalidate();
                }
            }

            while (presses.Count > 0 && now - presses[0].DownMs > KeepKeysMs && (presses[0].UpMs >= 0 || now - presses[0].DownMs > 60000))
            {
                presses.RemoveAt(0);
                stripDirty = true;
            }
            if (stripDirty || (presses.Count > 0 && now - presses[presses.Count - 1].DownMs < KeyStripView.VisibleMs + 200))
            {
                strip.Invalidate();
                stripDirty = false;
            }

            status.SetAgo(lastResultMs < 0 || pendingKeyMs >= 0 ? "" : "vor " + Ago(now - lastResultMs));
            UpdateClipHeader(now);
            UpdateColor(now);
        }

        // ================================================================
        //  Inhalt der Zwischenablage (nur lesen, nur lokal)
        // ================================================================

        void ReadClip()
        {
            string summary = "leer", snippet = "", hints = "";
            string text = null;
            Image img = null;
            bool warn = false, hidden = false, empty = false, locked = false;

            try
            {
                hidden = (cfExclude != 0 && Native.IsClipboardFormatAvailable(cfExclude)) ||
                         (cfIgnore != 0 && Native.IsClipboardFormatAvailable(cfIgnore));

                if (Native.CountClipboardFormats() == 0)
                {
                    empty = true;
                }
                else if (Clipboard.ContainsFileDropList())
                {
                    StringCollection files = Clipboard.GetFileDropList();
                    summary = files.Count == 1 ? "1 Datei" : files.Count + " Dateien";
                    var sb = new StringBuilder();
                    foreach (string f in files) sb.AppendLine(f);
                    text = sb.ToString();
                    snippet = files.Count > 0 ? Path.GetFileName(files[0]) + (files.Count > 1 ? " …" : "") : "";
                    hints = "Dateien – Strg+V im Explorer kopiert sie dorthin";
                }
                else if (Clipboard.ContainsText())
                {
                    string t = Clipboard.GetText();
                    summary = "Text, " + t.Length + " Zeichen";
                    text = t.Length > MaxShownChars ? t.Substring(0, MaxShownChars) + "\r\n… (gekürzt)" : t;
                    snippet = Snippet(t);
                    hints = TextHints(t, out warn);
                }
                else if (Clipboard.ContainsImage())
                {
                    img = Clipboard.GetImage();
                    summary = img != null ? "Bild, " + img.Width + " × " + img.Height + " px" : "Bild";
                    hints = "Bild – einfügen geht nur, wo Bilder erlaubt sind";
                }
                else
                {
                    IDataObject data = Clipboard.GetDataObject();
                    string[] fmts = data != null ? data.GetFormats() : new string[0];
                    summary = "anderes Format";
                    text = fmts.Length > 0 ? "Formate:\r\n" + string.Join("\r\n", fmts) : "";
                    hints = "Kein Text, kein Bild – das versteht nur das Ursprungsprogramm";
                }
            }
            catch
            {
                locked = true;
                summary = "gerade gesperrt";
                text = "(Die Zwischenablage ist gerade von einem anderen Programm belegt – versuche es gleich nochmal.)";
            }

            clipSummary = summary;
            clipSnippet = hidden ? "" : snippet;
            clipEmpty = empty;
            clipHidden = hidden;

            if (locked)
            {
                clipTimer.Interval = 300;
                clipTimer.Start(); // gleich nochmal versuchen
            }
            else
            {
                clipTimer.Interval = 60;
            }

            Image old = clipImage.Image;
            clipImage.Image = img;
            if (old != null && old != img) old.Dispose();
            clipStoredText = text;
            clipStoredHints = hints;
            clipStoredWarn = warn;
            ShowClip();

            if (snippetTarget != null && !locked)
            {
                string add = hidden ? "verborgen (Passwort-Manager)" : summary + (snippet.Length > 0 ? " · „" + snippet + "“" : "");
                snippetTarget.Meta += " · " + add;
                snippetTarget = null;
                historyList.Invalidate();
            }
            UpdateClipHeader(Clock.Ms);
        }

        void ShowClip()
        {
            bool show = miShow.Checked && !clipHidden;
            bool isImage = show && clipImage.Image != null;
            clipImage.Visible = isImage;
            clipText.Visible = !isImage;

            string txt;
            if (clipHidden) txt = "Vom Passwort-Manager kopiert – der Inhalt wird absichtlich nicht angezeigt.";
            else if (!miShow.Checked) txt = "Inhalt ausgeblendet (⚙ → „Inhalt der Zwischenablage anzeigen“).";
            else if (clipEmpty) txt = "Die Zwischenablage ist leer – Strg+V würde nichts einfügen.";
            else txt = clipStoredText ?? "";
            if (!isImage && clipText.Text != txt) clipText.Text = txt;

            bool warn = clipStoredWarn && !clipHidden;
            clipHints.Text = clipHidden ? "verborgen" : clipStoredHints;
            clipHints.ForeColor = warn ? Color.FromArgb(170, 80, 10) : Palette.SubText;
            clipHints.Font = warn ? hintBold : hintFont;
        }

        void UpdateClipHeader(long now)
        {
            string h = "In der Zwischenablage:  " + (clipHidden ? "verborgen" : clipSummary);
            if (!clipEmpty && !string.IsNullOrEmpty(clipOwner) && clipOwner != "?") h += "  ·  aus " + clipOwner;
            if (clipTimeMs >= 0) h += "  ·  vor " + Ago(now - clipTimeMs);
            if (clipHeader.Text != h) clipHeader.Text = h;
        }

        static string Snippet(string t)
        {
            var sb = new StringBuilder();
            foreach (char ch in t)
            {
                if (sb.Length >= 40) break;
                sb.Append(char.IsControl(ch) ? ' ' : ch);
            }
            string r = sb.ToString().Trim();
            return t.Length > 40 ? r + "…" : r;
        }

        /// <summary>Typische Copy-Paste-Stolperfallen sichtbar machen.</summary>
        static string TextHints(string t, out bool warn)
        {
            warn = false;
            var parts = new List<string>();
            int lines = 1;
            foreach (char ch in t) if (ch == '\n') lines++;
            if (t.EndsWith("\n")) lines--;
            parts.Add(lines == 1 ? "1 Zeile" : lines + " Zeilen");
            if (t.Length > 0 && t.Trim().Length == 0) { parts.Add("nur Leerzeichen!"); warn = true; }
            else
            {
                string end = t.Substring(t.TrimEnd(' ', '\t', '\r', '\n').Length);
                if (end.IndexOf('\n') >= 0 || end.IndexOf('\r') >= 0) { parts.Add("Zeilenumbruch am Ende"); warn = true; }
                if (end.IndexOf(' ') >= 0 || end.IndexOf('\t') >= 0) { parts.Add("Leerzeichen am Ende"); warn = true; }
                if (t.StartsWith(" ") || t.StartsWith("\t")) { parts.Add("Leerzeichen am Anfang"); warn = true; }
            }
            if (t.IndexOf('\t') >= 0) parts.Add("Tabs drin (Tabelle)");
            return string.Join("  ·  ", parts);
        }

        // ================================================================
        //  Anzeige
        // ================================================================

        void Flash(Kind k, string head, string detail, bool hold)
        {
            status.Set(k, head, detail);
            flashKind = k;
            flashColor = Palette.For(k);
            flashStartMs = Clock.Ms;
            holdFlash = hold;
            if (k != Kind.Pending) lastResultMs = flashStartMs;
            UpdateColor(flashStartMs);
        }

        void ShowIdle()
        {
            if (!clipboardOk)
            {
                Flash(Kind.Fail, "Zwischenablage nicht erreichbar", "Windows lässt Kopier-Check nicht zuschauen", false);
                lastResultMs = -1;
                return;
            }
            if (watcher != null && !hookOk)
            {
                Flash(Kind.Slow, "Tastatur wird nicht beobachtet", "Inhalt wird angezeigt, Strg+C/V aber nicht erkannt", false);
                lastResultMs = -1;
                return;
            }
            status.Set(Kind.None, "Bereit", "Kopier etwas – unten siehst du immer, was drin ist");
            flashKind = Kind.None;
            flashColor = Palette.Note;
            holdFlash = false;
            lastResultMs = -1;
        }

        void UpdateColor(long now)
        {
            double t;
            if (holdFlash) t = 0;
            else
            {
                long el = now - flashStartMs;
                double fade = fadeSeconds * 1000.0;
                if (el <= HoldMs) t = 0;
                else if (el >= HoldMs + fade) t = 1;
                else t = (el - HoldMs) / fade;
            }

            Color restCard = flashKind == Kind.None ? Color.FromArgb(255, 251, 215) : Palette.Lerp(flashColor, Color.FromArgb(255, 251, 215), 0.78);
            Color strong = flashKind == Kind.None ? Palette.BorderRest : Palette.Strong(flashColor);
            Color bg = Palette.Lerp(flashColor, restCard, t);
            Color border = Palette.Lerp(strong, Palette.BorderRest, t);
            Color frame = Palette.Lerp(flashKind == Kind.None ? Palette.FrameRest : flashColor, Palette.FrameRest, t);

            if (bg.ToArgb() != currentBg.ToArgb())
            {
                currentBg = bg;
                status.BackColor = bg;
                status.SettingsButton.FlatAppearance.MouseOverBackColor = Palette.Lerp(bg, Color.Black, 0.08);
            }
            if (border.ToArgb() != currentBorder.ToArgb())
            {
                currentBorder = border;
                BackColor = border;
            }
            if (frame.ToArgb() != currentFrame.ToArgb())
            {
                currentFrame = frame;
                clipFrame.BackColor = frame;
            }
        }

        CopyEvent AddEvent(Kind k, string head, string meta, string trace)
        {
            var ev = new CopyEvent { Kind = k, When = DateTime.Now, Headline = head, Meta = meta, Trace = trace };
            historyList.Items.Insert(0, ev);
            while (historyList.Items.Count > 100) historyList.Items.RemoveAt(historyList.Items.Count - 1);
            return ev;
        }

        void UpdateCounters()
        {
            historyHeader.Text = "Verlauf     ✓ kopiert " + cntCopy + "    ↓ eingefügt " + cntPaste +
                                 "    ✕ " + cntFail + "    ~ " + cntMiss;
        }

        void DrawHistoryItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= historyList.Items.Count) return;
            var ev = historyList.Items[e.Index] as CopyEvent;
            var g = e.Graphics;
            var r = e.Bounds;
            using (var bg = new SolidBrush(Palette.Note)) g.FillRectangle(bg, r);
            if (ev == null) return;

            Color c = Palette.For(ev.Kind);
            Color strong = Palette.Strong(c);
            var card = new Rectangle(r.X, r.Y + S(2), r.Width - 1, r.Height - S(4));
            Color cardBg = Palette.Lerp(c, Color.White, 0.62);
            using (var b = new SolidBrush(cardBg)) g.FillRectangle(b, card);
            using (var b = new SolidBrush(strong)) g.FillRectangle(b, new Rectangle(card.X, card.Y, S(5), card.Height));

            int x = card.X + S(12);
            int w = Math.Max(10, card.Right - x - S(4));
            var flags = TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

            TextRenderer.DrawText(g, Palette.Symbol(ev.Kind) + "  " + ev.Headline, histBold,
                new Rectangle(x, card.Y + S(1), w, S(17)), Palette.Text, cardBg, flags);
            TextRenderer.DrawText(g, ev.When.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  ·  " + ev.Meta, histSmall,
                new Rectangle(x, card.Y + S(17), w, S(15)), Palette.SubText, cardBg, flags);
            if (!string.IsNullOrEmpty(ev.Trace))
                TextRenderer.DrawText(g, "⌨  " + ev.Trace, histMono,
                    new Rectangle(x, card.Y + S(32), w, S(15)), Color.FromArgb(70, 70, 110), cardBg, flags);
        }

        void ResetAll()
        {
            cntCopy = cntPaste = cntFail = cntSlow = cntMiss = 0;
            historyList.Items.Clear();
            presses.Clear();
            openByVk.Clear();
            lastUpByVk.Clear();
            failEvent = null;
            failKeyMs = -1;
            lastMissMs = -100000;
            UpdateCounters();
            ShowIdle();
            strip.Invalidate();
        }

        void UpdateFadeChecks()
        {
            foreach (var it in fadeItems) it.Checked = (int)it.Tag == fadeSeconds;
        }

        void Beep()
        {
            if (miSound.Checked)
            {
                try { SystemSounds.Exclamation.Play(); } catch { }
            }
        }

        void ShowLegend()
        {
            bool top = TopMost;
            TopMost = false;
            MessageBox.Show(this, Legend, "Kopier-Check – Erklärung", MessageBoxButtons.OK, MessageBoxIcon.Information);
            TopMost = top;
        }

        void OpenDataDir()
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                Process.Start("explorer.exe", "\"" + dataDir + "\"");
            }
            catch
            {
            }
        }

        static string AppName(string proc)
        {
            return string.IsNullOrEmpty(proc) || proc == "?" ? "dem Programm" : proc;
        }

        static string Ago(long ms)
        {
            long sec = ms / 1000;
            if (sec < 60) return sec + " s";
            if (sec < 3600) return (sec / 60) + " min";
            return (sec / 3600) + " h";
        }

        static string FormatMs(long ms)
        {
            if (ms < 1000) return ms + " ms";
            return (ms / 1000.0).ToString("0.0", CultureInfo.GetCultureInfo("de-DE")) + " s";
        }

        // ================================================================
        //  Speichern (lokal unter %APPDATA%\KopierCheck) – nur Notiz + Einstellungen
        // ================================================================

        void LoadNotes()
        {
            try
            {
                if (File.Exists(notesPath)) notes.Text = File.ReadAllText(notesPath, Encoding.UTF8);
            }
            catch
            {
            }
        }

        void SaveNotes()
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                string tmp = notesPath + ".tmp";
                File.WriteAllText(tmp, notes.Text, new UTF8Encoding(false));
                if (File.Exists(notesPath)) File.Replace(tmp, notesPath, null);
                else File.Move(tmp, notesPath);
            }
            catch
            {
            }
        }

        void LoadSettings()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(settingsPath))
                {
                    foreach (string line in File.ReadAllLines(settingsPath, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i > 0) d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                    }
                }
            }
            catch
            {
            }

            int x, y, w, h;
            if (TryInt(d, "x", out x) && TryInt(d, "y", out y) && TryInt(d, "breite", out w) && TryInt(d, "hoehe", out h))
            {
                var r = new Rectangle(x, y, Math.Max(w, MinimumSize.Width), Math.Max(h, MinimumSize.Height));
                foreach (var sc in Screen.AllScreens)
                {
                    if (sc.WorkingArea.IntersectsWith(r)) { Bounds = r; break; }
                }
            }

            miTop.Checked = Flag(d, "immer_vorne", miTop.Checked);
            miShow.Checked = Flag(d, "inhalt", miShow.Checked);
            miTrace.Checked = Flag(d, "tastenspur", miTrace.Checked);
            miMiss.Checked = Flag(d, "fehlgriffe", miMiss.Checked);
            miSound.Checked = Flag(d, "ton", miSound.Checked);
            int f;
            if (TryInt(d, "leuchten_s", out f)) fadeSeconds = Math.Max(1, Math.Min(30, f));
        }

        void SaveSettings()
        {
            if (loading) return;
            try
            {
                Directory.CreateDirectory(dataDir);
                Rectangle r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                var sb = new StringBuilder();
                sb.AppendLine("x=" + r.X);
                sb.AppendLine("y=" + r.Y);
                sb.AppendLine("breite=" + r.Width);
                sb.AppendLine("hoehe=" + r.Height);
                sb.AppendLine("immer_vorne=" + B(miTop.Checked));
                sb.AppendLine("inhalt=" + B(miShow.Checked));
                sb.AppendLine("tastenspur=" + B(miTrace.Checked));
                sb.AppendLine("fehlgriffe=" + B(miMiss.Checked));
                sb.AppendLine("ton=" + B(miSound.Checked));
                sb.AppendLine("leuchten_s=" + fadeSeconds);
                File.WriteAllText(settingsPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        static string B(bool v)
        {
            return v ? "1" : "0";
        }

        static bool Flag(Dictionary<string, string> d, string key, bool fallback)
        {
            string v;
            return d.TryGetValue(key, out v) ? v == "1" : fallback;
        }

        static bool TryInt(Dictionary<string, string> d, string key, out int value)
        {
            value = 0;
            string str;
            return d.TryGetValue(key, out str) && int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
    }
}
