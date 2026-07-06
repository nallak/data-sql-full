// =====================================================
// TwoLifeCrew WotLK - Windows Server Manager (GUI)
// Pirate Fleet Edition - native C# WinForms app
//
// Build:  run build-wotlk-menu.ps1  (uses the C# compiler
//         that ships with Windows - nothing to install)
// Target: .NET Framework 4.x (preinstalled on Win10/11)
// Code:   C# 5 compatible on purpose, so the built-in
//         csc.exe can compile it. No string interpolation,
//         no ?. operators - keep it that way when editing!
// =====================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace WotlkMenu
{
    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    public class MainForm : Form
    {
        // -- Paths (mirror wotlk-menu.ps1) --------------------------------
        static readonly string InstallDir     = @"C:\Azerothcore";
        static readonly string ConfigsDir     = InstallDir + @"\configs";
        static readonly string ModulesDir     = ConfigsDir + @"\modules";
        static readonly string PlayerbotsConf = ModulesDir + @"\playerbots.conf";
        static readonly string PlayerbotsDist = ModulesDir + @"\playerbots.conf.dist";
        static readonly string WorldConf      = ConfigsDir + @"\worldserver.conf";
        static readonly string LlmConf        = ModulesDir + @"\mod_llm_chatter.conf";
        static readonly string AhbotConf      = ModulesDir + @"\mod_ahbot.conf";
        static readonly string LogsDir        = InstallDir + @"\logs";
        static readonly string WorldExe       = InstallDir + @"\worldserver.exe";
        static readonly string AuthExe        = InstallDir + @"\authserver.exe";
        static readonly string MyCnfFile      = InstallDir + @"\.my.cnf";
        static readonly string BackupDir      = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "wotlk-backups");

        static readonly string AcoreSrcDir = @"C:\Azerothcore";
        static readonly string BridgeDir   = AcoreSrcDir + @"\modules\mod-llm-chatter\tools";
        static readonly string BridgePy    = BridgeDir + @"\venv\Scripts\python.exe";
        static readonly string BridgeScript= BridgeDir + @"\llm_chatter_bridge.py";
        static readonly string BridgePid   = Path.Combine(Path.GetTempPath(), "wotlk-llm-bridge.pid");

        // -- Portable Ollama (repack) -------------------------------------
        // The repack ships a self-contained ollama.exe under the install dir.
        // Prefer that bundled copy; fall back to a system install so existing
        // (non-repack) setups keep working unchanged.
        static readonly string OllamaDir       = InstallDir + @"\ollama";
        static readonly string OllamaPortable  = OllamaDir + @"\ollama.exe";
        static readonly string OllamaSystem    = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Ollama\ollama.exe");
        static readonly string OllamaModelsDir = OllamaDir + @"\models";
        const string LlmModel = "mistral-nemo:12b";

        // -- Portable MariaDB (repack) ------------------------------------
        // The repack ships a self-contained MariaDB under the install dir.
        // Start/Stop buttons drive this; errors surface in the GUI log
        // instead of a silent black console window.
        static readonly string MariaDir     = InstallDir + @"\mariadb";
        static readonly string MariaBin      = MariaDir + @"\bin";
        static readonly string MariaDbd      = MariaBin + @"\mariadbd.exe";
        static readonly string MariaAdmin    = MariaBin + @"\mariadb-admin.exe";
        static readonly string MariaIni      = MariaDir + @"\my.ini";
        static readonly string MariaDataDir  = MariaDir + @"\data";

        // ResolveOllamaExe: bundled-first, then system, else null.
        static string ResolveOllamaExe()
        {
            if (File.Exists(OllamaPortable)) return OllamaPortable;
            if (File.Exists(OllamaSystem)) return OllamaSystem;
            return null;
        }

        // Self-update source - adjust if the repo moves
        const string RawBase = "https://gitea.com/Eldesan/wotlk-windows-launcher/raw/branch/main/";

        // -- Theme --------------------------------------------------------
        static readonly Color BgDark   = Color.FromArgb(24, 24, 28);
        static readonly Color BgPanel  = Color.FromArgb(33, 33, 40);
        static readonly Color BgCtl    = Color.FromArgb(46, 46, 54);
        static readonly Color FgMain   = Color.Gainsboro;
        static readonly Color AccRed   = Color.FromArgb(225, 85, 85);
        static readonly Color AccCyan  = Color.FromArgb(90, 205, 225);
        static readonly Color AccGreen = Color.FromArgb(100, 205, 130);
        static readonly Color AccGray  = Color.FromArgb(135, 135, 145);

        // -- State --------------------------------------------------------
        readonly bool installLLM;
        readonly string mysqlExe;   // full path or null
        volatile int ollamaState;   // 0 unknown, 1 ready, 2 down
        DateTime ollamaChecked = DateTime.MinValue;
        volatile bool ollamaChecking;
        volatile bool aiInstalling; // guard so Install AI Chat can't double-run

        // -- Controls we update -------------------------------------------
        Label lblWorld, lblAuth, lblOllama, lblBridge, lblMaria;
        TextBox txtOut;
        Label lblBotCur;
        NumericUpDown numBots;
        TextBox txtChar, txtIp, txtGmUser, txtGmPass, txtAhGuid;
        ListBox lstBackups;
        Button btnInstallAi;   // state-aware Install AI Chat button

        public MainForm()
        {
            installLLM = File.Exists(LlmConf);
            mysqlExe = FindMySql();

            Text = "WOTLK Server Manager \u2620 Pirate Fleet Edition";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(920, 660);
            MinimumSize = new Size(820, 560);
            BackColor = BgDark;
            ForeColor = FgMain;
            Font = new Font("Segoe UI", 9F);

            BuildUi();

            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 3000;
            t.Tick += delegate { RefreshStatus(); };
            t.Start();

            Shown += delegate
            {
                Log("[INFO] Ahoy captain! GUI edition reporting for duty.");
                if (mysqlExe == null) Log("[WARN] mysql.exe not found (PATH or C:\\Program Files\\MySQL) - DB features disabled");
                if (!File.Exists(MyCnfFile)) Log("[WARN] " + MyCnfFile + " missing - run 04-setup-database.ps1 for DB features");
                RefreshStatus();
                RefreshBotLabels();
                RefreshBackupList();
                RefreshAiButton();
            };
        }

        // ============================ UI BUILD ========================
        void BuildUi()
        {
            // Output box (bottom)
            txtOut = new TextBox();
            txtOut.Multiline = true;
            txtOut.ReadOnly = true;
            txtOut.ScrollBars = ScrollBars.Vertical;
            txtOut.Dock = DockStyle.Bottom;
            txtOut.Height = 170;
            txtOut.BackColor = Color.FromArgb(16, 16, 20);
            txtOut.ForeColor = AccCyan;
            txtOut.Font = new Font("Consolas", 9F);
            txtOut.BorderStyle = BorderStyle.FixedSingle;

            // Status strip (top)
            FlowLayoutPanel status = new FlowLayoutPanel();
            status.Dock = DockStyle.Top;
            status.Height = 46;
            status.Padding = new Padding(10, 12, 10, 0);
            status.BackColor = BgPanel;

            Label banner = HeadLabel("\u2620 WOTLK", AccRed);
            banner.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
            banner.Margin = new Padding(0, 0, 24, 0);
            status.Controls.Add(banner);

            status.Controls.Add(StatusCaption("World:"));
            lblWorld = StatusValue();
            status.Controls.Add(lblWorld);
            status.Controls.Add(StatusCaption("Auth:"));
            lblAuth = StatusValue();
            status.Controls.Add(lblAuth);

            lblMaria = StatusValue();
            if (File.Exists(MariaDbd))
            {
                status.Controls.Add(StatusCaption("DB:"));
                status.Controls.Add(lblMaria);
            }

            lblOllama = StatusValue();
            lblBridge = StatusValue();
            if (installLLM)
            {
                status.Controls.Add(StatusCaption("Ollama:"));
                status.Controls.Add(lblOllama);
                status.Controls.Add(StatusCaption("Bridge:"));
                status.Controls.Add(lblBridge);
            }

            // Tabs (middle)
            TabControl tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
            tabs.ItemSize = new Size(120, 26);
            tabs.SizeMode = TabSizeMode.Fixed;
            tabs.DrawItem += DrawTabHeader;

            tabs.TabPages.Add(BuildServerTab());
            if (installLLM) tabs.TabPages.Add(BuildLlmTab());
            tabs.TabPages.Add(BuildBotsTab());
            tabs.TabPages.Add(BuildAdminTab());
            tabs.TabPages.Add(BuildBackupTab());

            Controls.Add(tabs);
            Controls.Add(txtOut);
            Controls.Add(status);
        }

        void DrawTabHeader(object sender, DrawItemEventArgs e)
        {
            TabControl tc = (TabControl)sender;
            TabPage page = tc.TabPages[e.Index];
            bool sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using (SolidBrush b = new SolidBrush(sel ? BgCtl : BgPanel))
                e.Graphics.FillRectangle(b, e.Bounds);
            TextRenderer.DrawText(e.Graphics, page.Text, tc.Font, e.Bounds,
                sel ? AccRed : FgMain,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        TabPage NewTab(string title, out FlowLayoutPanel flow)
        {
            TabPage p = new TabPage(title);
            p.BackColor = BgPanel;
            flow = new FlowLayoutPanel();
            flow.Dock = DockStyle.Fill;
            flow.FlowDirection = FlowDirection.TopDown;
            flow.WrapContents = false;
            flow.AutoScroll = true;
            flow.Padding = new Padding(14, 10, 14, 10);
            flow.BackColor = BgPanel;
            p.Controls.Add(flow);
            return p;
        }

        TabPage BuildServerTab()
        {
            FlowLayoutPanel f;
            TabPage p = NewTab("Server", out f);

            // Portable MariaDB controls only appear when the repack bundles it.
            if (File.Exists(MariaDbd))
            {
                f.Controls.Add(HeadLabel("DATABASE (portable MariaDB)", AccCyan));
                f.Controls.Add(Row(
                    Btn("Start MariaDB", AccGreen, delegate { StartMaria(); }),
                    Btn("Stop MariaDB", AccRed, delegate { StopMaria(); })));
            }

            f.Controls.Add(HeadLabel("SERVER", AccGreen));
            f.Controls.Add(Row(
                Btn("Start World server", AccGreen, delegate { StartServer(WorldExe, "worldserver", "World server"); Log("[INFO] Wait for AC> prompt, then start Auth"); }),
                Btn("Start Auth server", AccGreen, delegate { StartServer(AuthExe, "authserver", "Auth server"); }),
                Btn("Stop World server", AccRed, delegate { StopByName("worldserver", "World server"); }),
                Btn("Stop Auth server", AccRed, delegate { StopByName("authserver", "Auth server"); })));

            f.Controls.Add(HeadLabel("MONITORING", AccCyan));
            f.Controls.Add(Row(
                Btn("Open latest log", AccCyan, delegate { OpenLatestLog(); }),
                Btn("Watch GPU", AccCyan, delegate { WatchGpu(); }),
                Btn("System uptime", AccCyan, delegate { ShowUptime(); })));

            f.Controls.Add(HeadLabel("MAINTENANCE", AccGray));
            f.Controls.Add(Row(
                Btn("Update from Gitea", AccRed, delegate { UpdateFromGitea(); }),
                Btn("Recompile info", AccGray, delegate { Log("[INFO] Recompile server: run 03-build.ps1 again from your install scripts folder"); })));
            return p;
        }

        TabPage BuildLlmTab()
        {
            FlowLayoutPanel f;
            TabPage p = NewTab("LLM Bridge", out f);

            // -- AI CHAT (portable, manual install) ------------------------
            // The repack ships lean (no Ollama / no 7GB model). This section
            // lets the player opt in: downloads a portable ollama.exe into the
            // install folder and pulls the model once. State-aware label.
            f.Controls.Add(HeadLabel("AI CHAT (optional)", AccGreen));
            btnInstallAi = Btn("Install AI Chat (Ollama + model)", AccGreen, delegate { InstallAiChat(); });
            f.Controls.Add(Row(btnInstallAi,
                Btn("Check AI Chat status", AccCyan, delegate { RefreshAiButton(); ReportAiStatus(); })));

            f.Controls.Add(HeadLabel("OLLAMA", AccCyan));
            f.Controls.Add(Row(
                Btn("Start Ollama", AccGreen, delegate { StartOllama(); }),
                Btn("Stop Ollama", AccRed, delegate { StopOllama(); }),
                Btn("List models", AccCyan, delegate { ListModels(); })));

            f.Controls.Add(HeadLabel("BRIDGE", AccCyan));
            f.Controls.Add(Row(
                Btn("Start LLM bridge", AccGreen, delegate { StartBridge(); }),
                Btn("Stop LLM bridge", AccRed, delegate { StopBridge(); }),
                Btn("Restart LLM bridge", AccCyan, delegate { StopBridge(); Thread.Sleep(800); StartBridge(); }),
                Btn("Open LLM config", AccGray, delegate { OpenInNotepad(LlmConf); })));
            return p;
        }

        TabPage BuildBotsTab()
        {
            FlowLayoutPanel f;
            TabPage p = NewTab("Playerbots", out f);

            f.Controls.Add(HeadLabel("PLAYERBOT SETTINGS", AccGreen));
            lblBotCur = HeadLabel("Current: ...", FgMain);
            lblBotCur.Font = new Font("Segoe UI", 9F);
            f.Controls.Add(lblBotCur);

            numBots = new NumericUpDown();
            numBots.Minimum = 1;
            numBots.Maximum = 5000;
            numBots.Value = 500;
            numBots.Width = 90;
            numBots.BackColor = BgCtl;
            numBots.ForeColor = FgMain;
            numBots.Margin = new Padding(0, 8, 8, 0);

            Label hint = HeadLabel("Hint: 8GB RAM -> 50-100 | 16GB -> 200+ | beefy rig -> go wild", AccGray);
            hint.Font = new Font("Segoe UI", 8.25F);

            f.Controls.Add(Row(numBots,
                Btn("Set bot count", AccGreen, delegate { SetBotCount(); })));
            f.Controls.Add(hint);
            f.Controls.Add(Row(
                Btn("Toggle bots-only-with-players", AccCyan, delegate { ToggleBotIdle(); }),
                Btn("Show current settings", AccCyan, delegate { ShowBotSettings(); })));
            f.Controls.Add(Row(
                Btn("Edit playerbots.conf", AccGray, delegate { if (EnsurePlayerbotsConf()) OpenInNotepad(PlayerbotsConf); }),
                Btn("Edit worldserver.conf", AccGray, delegate { OpenInNotepad(WorldConf); })));
            return p;
        }

        TabPage BuildAdminTab()
        {
            FlowLayoutPanel f;
            TabPage p = NewTab("Admin", out f);

            f.Controls.Add(HeadLabel("ACCOUNT MENU", AccGreen));
            txtGmUser = Txt(130, "username");
            txtGmPass = Txt(130, "password");
            f.Controls.Add(Row(txtGmUser, txtGmPass,
                Btn("GM account", AccGreen, delegate { GmCommands(true); }),
                Btn("Normal account", AccCyan, delegate { GmCommands(false); }),
                Btn("AH bot account", AccCyan, delegate { AhBotCommands(); })));

            f.Controls.Add(HeadLabel("DATABASE", AccCyan));
            txtChar = Txt(130, "character name");
            f.Controls.Add(Row(txtChar,
                Btn("Get char GUID", AccCyan, delegate { CharGuid(); })));
            txtIp = Txt(130, "IP address");
            f.Controls.Add(Row(txtIp,
                Btn("Update realmlist IP", AccCyan, delegate { UpdateRealmlist(); })));
            txtAhGuid = Txt(130, "Alibaba GUID");
            f.Controls.Add(Row(txtAhGuid,
                Btn("Set AH bot GUID", AccCyan, delegate { SetAhGuid(); })));
            f.Controls.Add(Row(
                Btn("Server info", AccGreen, delegate { ServerInfo(); }),
                Btn("Reagent bank SQL", AccGray, delegate { ReagentBankSql(); })));
            return p;
        }

        TabPage BuildBackupTab()
        {
            FlowLayoutPanel f;
            TabPage p = NewTab("Backup", out f);

            f.Controls.Add(HeadLabel("BACKUP && RESTORE  (" + BackupDir + ")", AccRed));
            f.Controls.Add(Row(
                Btn("Backup all DBs", AccGreen, delegate { BackupAll(); }),
                Btn("Backup accounts", AccGreen, delegate { BackupOne("acore_auth", "auth"); }),
                Btn("Refresh list", AccCyan, delegate { RefreshBackupList(); })));

            lstBackups = new ListBox();
            lstBackups.Width = 520;
            lstBackups.Height = 190;
            lstBackups.BackColor = BgCtl;
            lstBackups.ForeColor = FgMain;
            lstBackups.BorderStyle = BorderStyle.FixedSingle;
            lstBackups.Margin = new Padding(0, 8, 0, 8);
            f.Controls.Add(lstBackups);

            f.Controls.Add(Row(
                Btn("Restore selected", AccCyan, delegate { RestoreSelected(); }),
                Btn("Delete selected", AccRed, delegate { DeleteSelected(); }),
                Btn("Delete ALL", AccRed, delegate { DeleteAllBackups(); })));
            return p;
        }

        // -- Small control factories --------------------------------------
        Button Btn(string text, Color accent, EventHandler onClick)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.MinimumSize = new Size(170, 34);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 82);
            b.BackColor = BgCtl;
            b.ForeColor = accent;
            b.Margin = new Padding(0, 3, 8, 3);
            b.Click += onClick;
            return b;
        }

        TextBox Txt(int width, string placeholder)
        {
            TextBox t = new TextBox();
            t.Width = width;
            t.BackColor = BgCtl;
            t.ForeColor = FgMain;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Margin = new Padding(0, 8, 8, 3);
            return t;
        }

        // -- Console input injection (Windows tmux send-keys equivalent) --
        // Attaches to worldserver's console and writes keystrokes directly
        // into its input buffer. Works with conhost AND Windows Terminal,
        // no window focus needed, works even minimized.
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AttachConsole(uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlags, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool WriteConsoleInputW(IntPtr hConsoleInput, INPUT_RECORD[] lpBuffer,
            uint nLength, out uint lpNumberOfEventsWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct KEY_EVENT_RECORD
        {
            public int bKeyDown;
            public ushort wRepeatCount;
            public ushort wVirtualKeyCode;
            public ushort wVirtualScanCode;
            public char UnicodeChar;
            public uint dwControlKeyState;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct INPUT_RECORD
        {
            [FieldOffset(0)] public ushort EventType;   // 1 = KEY_EVENT
            [FieldOffset(4)] public KEY_EVENT_RECORD KeyEvent;
        }

        static bool InjectConsoleCommand(int pid, string command)
        {
            FreeConsole(); // detach from any console we might hold
            if (!AttachConsole((uint)pid)) return false;
            try
            {
                IntPtr hIn = CreateFile("CONIN$",
                    0x40000000 | unchecked((uint)0x80000000), // GENERIC_WRITE | GENERIC_READ
                    3,          // FILE_SHARE_READ | FILE_SHARE_WRITE
                    IntPtr.Zero,
                    3,          // OPEN_EXISTING
                    0, IntPtr.Zero);
                if (hIn == new IntPtr(-1)) return false;
                try
                {
                    string line = command + "\r";
                    INPUT_RECORD[] recs = new INPUT_RECORD[line.Length * 2];
                    int idx = 0;
                    foreach (char c in line)
                    {
                        INPUT_RECORD down = new INPUT_RECORD();
                        down.EventType = 1; // KEY_EVENT
                        down.KeyEvent.bKeyDown = 1;
                        down.KeyEvent.wRepeatCount = 1;
                        down.KeyEvent.wVirtualKeyCode = c == '\r' ? (ushort)0x0D : (ushort)0;
                        down.KeyEvent.UnicodeChar = c;
                        recs[idx++] = down;
                        INPUT_RECORD up = down;
                        up.KeyEvent.bKeyDown = 0;
                        recs[idx++] = up;
                    }
                    uint written;
                    return WriteConsoleInputW(hIn, recs, (uint)recs.Length, out written) && written > 0;
                }
                finally { CloseHandle(hIn); }
            }
            finally { FreeConsole(); }
        }

        Label HeadLabel(string text, Color c)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.ForeColor = c;
            l.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            l.Margin = new Padding(0, 12, 0, 2);
            return l;
        }

        Label StatusCaption(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.ForeColor = AccGray;
            l.Margin = new Padding(6, 4, 2, 0);
            return l;
        }

        Label StatusValue()
        {
            Label l = new Label();
            l.Text = "...";
            l.AutoSize = true;
            l.ForeColor = AccGray;
            l.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            l.Margin = new Padding(0, 4, 10, 0);
            return l;
        }

        FlowLayoutPanel Row(params Control[] cs)
        {
            FlowLayoutPanel r = new FlowLayoutPanel();
            r.FlowDirection = FlowDirection.LeftToRight;
            r.AutoSize = true;
            r.WrapContents = true;
            r.Margin = new Padding(0, 2, 0, 2);
            foreach (Control c in cs) r.Controls.Add(c);
            return r;
        }

        // ============================ STATUS ==========================
        void RefreshStatus()
        {
            SetStatus(lblWorld, IsRunning("worldserver"));
            SetStatus(lblAuth, IsRunning("authserver"));
            if (File.Exists(MariaDbd))
                SetStatus(lblMaria, IsRunning("mariadbd"));
            if (installLLM)
            {
                KickOllamaCheck(false);
                if (ollamaState == 1) { lblOllama.Text = "READY"; lblOllama.ForeColor = AccGreen; }
                else if (ollamaState == 2) { lblOllama.Text = "stopped"; lblOllama.ForeColor = AccGray; }
                Process bp = GetBridgeProcess();
                if (bp != null)
                {
                    lblBridge.Text = "RUNNING (PID " + bp.Id + ")";
                    lblBridge.ForeColor = AccGreen;
                    bp.Dispose();
                }
                else { lblBridge.Text = "stopped"; lblBridge.ForeColor = AccGray; }
            }
        }

        void SetStatus(Label l, bool running)
        {
            l.Text = running ? "RUNNING" : "stopped";
            l.ForeColor = running ? AccGreen : AccGray;
        }

        static bool IsRunning(string name)
        {
            Process[] ps = Process.GetProcessesByName(name);
            foreach (Process p in ps) p.Dispose();
            return ps.Length > 0;
        }

        void KickOllamaCheck(bool force)
        {
            if (ollamaChecking) return;
            if (!force && (DateTime.Now - ollamaChecked).TotalSeconds < 10) return;
            ollamaChecking = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:11434/api/tags");
                    req.Timeout = 1500;
                    using (WebResponse resp = req.GetResponse()) { ok = true; }
                }
                catch { ok = false; }
                ollamaState = ok ? 1 : 2;
                ollamaChecked = DateTime.Now;
                ollamaChecking = false;
                SafeInvoke(delegate { RefreshStatus(); });
            });
        }

        void SafeInvoke(MethodInvoker m)
        {
            try { if (IsHandleCreated) BeginInvoke(m); }
            catch { }
        }

        // ============================ DATABASE ========================
        // Start/Stop the portable MariaDB bundled in the repack. Unlike a
        // detached .bat (which vanishes into a silent black window), this
        // launches mariadbd with output captured, checks the data dir is
        // initialized, watches for the port to come up, and reports the
        // real error in the GUI log if anything goes wrong.
        static bool IsPortOpen(int port)
        {
            try
            {
                using (System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                    bool ok = ar.AsyncWaitHandle.WaitOne(800);
                    if (ok) { try { c.EndConnect(ar); } catch { return false; } return c.Connected; }
                    return false;
                }
            }
            catch { return false; }
        }

        void StartMaria()
        {
            if (!File.Exists(MariaDbd)) { Log("[FAIL] Portable MariaDB not found at " + MariaDbd); return; }
            if (IsRunning("mariadbd") || IsPortOpen(3306))
            {
                Log("[WARN] A database is already running on port 3306");
                Log("[INFO] If that's the system MySQL, stop its service first to avoid a clash");
                RefreshStatus();
                return;
            }
            // Data dir must be initialized (has a 'mysql' system schema folder).
            if (!Directory.Exists(Path.Combine(MariaDataDir, "mysql")))
            {
                Log("[FAIL] MariaDB data dir not initialized: " + MariaDataDir);
                Log("[INFO] Expected a 'mysql' folder inside data\\ - the repack build didn't finish DB init");
                return;
            }

            Log("[INFO] Starting portable MariaDB...");
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(MariaDbd);
                // --console makes startup errors visible on the process's own
                // stream; we redirect + drain them into the GUI log so a bad
                // start shows a reason instead of a black window.
                string iniArg = File.Exists(MariaIni) ? "--defaults-file=\"" + MariaIni + "\" " : "";
                psi.Arguments = iniArg + "--datadir=\"" + MariaDataDir + "\" --console";
                psi.WorkingDirectory = MariaBin;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;
                Process p = Process.Start(psi);

                // Drain both streams so mariadbd can't block, echoing early
                // lines (errors/warnings) into the log.
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        string ln;
                        while ((ln = p.StandardError.ReadLine()) != null)
                        {
                            string cap = ln;
                            if (cap.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0
                                || cap.IndexOf("[Warning]", StringComparison.OrdinalIgnoreCase) >= 0
                                || cap.IndexOf("ready for connections", StringComparison.OrdinalIgnoreCase) >= 0)
                                SafeInvoke(delegate { Log("  " + cap); });
                        }
                    }
                    catch { }
                });
                ThreadPool.QueueUserWorkItem(delegate { try { while (p.StandardOutput.ReadLine() != null) { } } catch { } });

                // Watch for the port to accept connections (up to ~15s).
                ThreadPool.QueueUserWorkItem(delegate
                {
                    for (int i = 0; i < 15; i++)
                    {
                        Thread.Sleep(1000);
                        if (IsPortOpen(3306))
                        {
                            SafeInvoke(delegate { Log("[OK] MariaDB is up on 127.0.0.1:3306"); RefreshStatus(); });
                            return;
                        }
                        if (p.HasExited)
                        {
                            SafeInvoke(delegate { Log("[FAIL] MariaDB exited during startup (code " + p.ExitCode + ") - see lines above"); RefreshStatus(); });
                            return;
                        }
                    }
                    SafeInvoke(delegate { Log("[WARN] MariaDB started but port 3306 not open yet - check the lines above"); RefreshStatus(); });
                });
            }
            catch (Exception ex)
            {
                Log("[FAIL] Could not start MariaDB: " + ex.Message);
            }
        }

        void StopMaria()
        {
            if (!IsRunning("mariadbd") && !IsPortOpen(3306)) { Log("[WARN] MariaDB not running"); return; }
            Log("[INFO] Stopping MariaDB...");
            // Prefer a clean shutdown via mariadb-admin so InnoDB flushes.
            bool clean = false;
            if (File.Exists(MariaAdmin))
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(MariaAdmin);
                    string iniArg = File.Exists(MariaIni) ? "--defaults-file=\"" + MariaIni + "\" " : "";
                    psi.Arguments = iniArg + "-u root shutdown";
                    psi.WorkingDirectory = MariaBin;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardError = true;
                    psi.RedirectStandardOutput = true;
                    using (Process p = Process.Start(psi))
                    {
                        p.StandardError.ReadToEnd();
                        p.StandardOutput.ReadToEnd();
                        p.WaitForExit(8000);
                        clean = p.HasExited && p.ExitCode == 0;
                    }
                }
                catch { clean = false; }
            }
            // Give it a moment; if still up, hard-kill as a fallback.
            for (int i = 0; i < 5 && (IsRunning("mariadbd") || IsPortOpen(3306)); i++) Thread.Sleep(600);
            if (IsRunning("mariadbd"))
            {
                Process[] ps = Process.GetProcessesByName("mariadbd");
                foreach (Process p in ps) { try { p.Kill(); } catch { } p.Dispose(); }
                Log(clean ? "[OK] MariaDB stopped" : "[OK] MariaDB force-stopped");
            }
            else
            {
                Log("[OK] MariaDB stopped");
            }
            RefreshStatus();
        }

        // ============================ SERVER ==========================
        void StartServer(string exe, string procName, string label)
        {
            if (IsRunning(procName)) { Log("[WARN] " + label + " already running"); return; }
            if (!File.Exists(exe)) { Log("[FAIL] Not found: " + exe); return; }
            ProcessStartInfo psi = new ProcessStartInfo(exe);
            psi.WorkingDirectory = InstallDir;
            psi.UseShellExecute = true;
            Process.Start(psi);
            Log("[OK] " + label + " starting in its own window!");
        }

        void StopByName(string procName, string label)
        {
            Process[] ps = Process.GetProcessesByName(procName);
            if (ps.Length == 0) { Log("[WARN] " + label + " not running"); return; }
            foreach (Process p in ps) { try { p.Kill(); } catch { } p.Dispose(); }
            Log("[OK] " + label + " stopped");
        }

        void OpenLatestLog()
        {
            if (!Directory.Exists(LogsDir)) { Log("[FAIL] No logs dir: " + LogsDir); return; }
            string newest = null;
            DateTime newestTime = DateTime.MinValue;
            foreach (string fpath in Directory.GetFiles(LogsDir, "*.log"))
            {
                DateTime w = File.GetLastWriteTime(fpath);
                if (w > newestTime) { newestTime = w; newest = fpath; }
            }
            if (newest == null) { Log("[FAIL] No logs found in " + LogsDir); return; }
            Process.Start("powershell", "-NoExit -Command Get-Content '" + newest + "' -Wait -Tail 50");
            Log("[OK] Log window opened: " + Path.GetFileName(newest));
        }

        void WatchGpu()
        {
            if (FindOnPath("nvidia-smi.exe") != null || FindOnPath("nvidia-smi") != null)
            {
                Process.Start("cmd", "/k nvidia-smi -l 2");
                Log("[OK] GPU watch window opened (refresh 2s)");
            }
            else Log("[WARN] nvidia-smi not found - CPU only rig?");
        }

        // -- Uptime / memory via kernel32 ---------------------------------
        [DllImport("kernel32")]
        static extern ulong GetTickCount64();

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
            public MEMORYSTATUSEX() { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); }
        }

        [DllImport("kernel32", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX buf);

        void ShowUptime()
        {
            TimeSpan up = TimeSpan.FromMilliseconds(GetTickCount64());
            string line = "Uptime: " + up.Days + "d " + up.Hours + "h " + up.Minutes + "m";
            MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(mem))
                line += "   Memory: " + (mem.ullAvailPhys / 1024.0 / 1024.0 / 1024.0).ToString("0.0")
                      + " GB free of " + (mem.ullTotalPhys / 1024.0 / 1024.0 / 1024.0).ToString("0.0") + " GB";
            Log("[INFO] " + line);
        }

        // ============================ LLM =============================
        bool IsOllamaReadyNow()
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:11434/api/tags");
                req.Timeout = 1000;
                using (WebResponse resp = req.GetResponse()) { return true; }
            }
            catch { return false; }
        }

        // -- Install AI Chat (portable Ollama + model pull) ---------------
        // Manual, on-demand. Downloads the standalone ollama.exe into the
        // install folder's ollama\ dir, points OLLAMA_MODELS at a bundled
        // models dir, starts the server, and pulls the model. All background
        // so the UI stays responsive; button reflects install state.
        bool IsAiInstalled()
        {
            // Considered installed when the portable binary exists AND at least
            // one blob is present in the bundled models dir (model pulled).
            if (!File.Exists(OllamaPortable)) return false;
            string blobs = Path.Combine(OllamaModelsDir, "blobs");
            if (Directory.Exists(blobs))
            {
                string[] files = Directory.GetFiles(blobs);
                if (files.Length > 0) return true;
            }
            return false;
        }

        void RefreshAiButton()
        {
            if (btnInstallAi == null) return;
            bool installed = IsAiInstalled();
            if (aiInstalling)
            {
                btnInstallAi.Text = "Installing AI Chat...";
                btnInstallAi.ForeColor = AccGray;
                btnInstallAi.Enabled = false;
            }
            else if (installed)
            {
                btnInstallAi.Text = "AI Chat: Ready (reinstall)";
                btnInstallAi.ForeColor = AccCyan;
                btnInstallAi.Enabled = true;
            }
            else
            {
                btnInstallAi.Text = "Install AI Chat (Ollama + model)";
                btnInstallAi.ForeColor = AccGreen;
                btnInstallAi.Enabled = true;
            }
        }

        void ReportAiStatus()
        {
            if (IsAiInstalled())
                Log("[OK] AI Chat installed - portable Ollama at " + OllamaPortable + ", model " + LlmModel);
            else if (File.Exists(OllamaPortable))
                Log("[WARN] Portable Ollama present but model not pulled yet - press Install to finish");
            else
                Log("[INFO] AI Chat not installed - press Install AI Chat to download Ollama + model");
        }

        void InstallAiChat()
        {
            if (aiInstalling) { Log("[WARN] AI Chat install already running"); return; }
            aiInstalling = true;
            RefreshAiButton();
            Log("[INFO] Installing AI Chat (portable Ollama + model). This downloads ~a few hundred MB");
            Log("[INFO] for Ollama, then the " + LlmModel + " model (several GB). Needs internet once.");

            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    Directory.CreateDirectory(OllamaDir);
                    Directory.CreateDirectory(OllamaModelsDir);

                    // 1) Portable ollama.exe - only if not already there.
                    if (!File.Exists(OllamaPortable))
                    {
                        SafeInvoke(delegate { Log("[INFO] Downloading portable Ollama..."); });
                        // Official standalone Windows zip (CPU+GPU runners bundled).
                        string zipUrl = "https://github.com/ollama/ollama/releases/latest/download/ollama-windows-amd64.zip";
                        string zipPath = Path.Combine(OllamaDir, "ollama-windows-amd64.zip");
                        if (!DownloadWithRetry(zipUrl, zipPath, 5))
                        {
                            SafeInvoke(delegate { Log("[FAIL] Could not download Ollama zip"); });
                            return;
                        }
                        SafeInvoke(delegate { Log("[INFO] Extracting Ollama..."); });
                        // Use PowerShell Expand-Archive (avoids adding a zip lib here).
                        string ex = RunCapture("powershell",
                            "-NoProfile -ExecutionPolicy Bypass -Command \"Expand-Archive -LiteralPath '"
                            + zipPath + "' -DestinationPath '" + OllamaDir + "' -Force\"", null);
                        if (ex.Length > 0) SafeInvoke(delegate { Log(ex); });
                        try { File.Delete(zipPath); } catch { }

                        if (!File.Exists(OllamaPortable))
                        {
                            // Some zips nest the exe one level down - hunt for it.
                            string[] hits = Directory.GetFiles(OllamaDir, "ollama.exe", SearchOption.AllDirectories);
                            if (hits.Length > 0 && hits[0] != OllamaPortable)
                            {
                                try { File.Copy(hits[0], OllamaPortable, true); } catch { }
                            }
                        }
                        if (!File.Exists(OllamaPortable))
                        {
                            SafeInvoke(delegate { Log("[FAIL] ollama.exe not found after extract"); });
                            return;
                        }
                        SafeInvoke(delegate { Log("[OK] Portable Ollama ready at " + OllamaPortable); });
                    }
                    else
                    {
                        SafeInvoke(delegate { Log("[OK] Portable Ollama already present"); });
                    }

                    // 2) Start the portable server (models dir pinned to bundle).
                    if (!IsOllamaReadyNow())
                    {
                        SafeInvoke(delegate { Log("[INFO] Starting portable Ollama server..."); });
                        StartPortableOllama();
                        // Wait up to 30s for API.
                        bool up = false;
                        for (int i = 0; i < 30; i++)
                        {
                            Thread.Sleep(1000);
                            if (IsOllamaReadyNow()) { up = true; break; }
                        }
                        if (!up)
                        {
                            SafeInvoke(delegate { Log("[FAIL] Ollama server did not come up - check for a stray window"); });
                            return;
                        }
                        ollamaState = 1;
                    }
                    SafeInvoke(delegate { Log("[OK] Ollama API is up - pulling model " + LlmModel + " (this can take a while)..."); });

                    // 3) Pull the model with the portable binary + pinned models dir.
                    int code = RunOllamaPull(LlmModel);
                    if (code != 0)
                    {
                        SafeInvoke(delegate { Log("[FAIL] Model pull returned exit code " + code); });
                        return;
                    }

                    ok = true;
                    SafeInvoke(delegate
                    {
                        Log("[OK] AI Chat installed! Model " + LlmModel + " pulled.");
                        Log("[INFO] Use Start Ollama + Start LLM bridge to enable bot chat.");
                    });
                }
                catch (Exception ex)
                {
                    SafeInvoke(delegate { Log("[FAIL] AI Chat install failed: " + ex.Message); });
                }
                finally
                {
                    aiInstalling = false;
                    SafeInvoke(delegate { RefreshAiButton(); RefreshStatus(); });
                }
            });
        }

        // Download helper with escalating-backoff retry (fleet standard).
        static bool DownloadWithRetry(string url, string outFile, int retries)
        {
            for (int i = 1; i <= retries; i++)
            {
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.UserAgent = "Mozilla/5.0";
                    req.Timeout = 60000;
                    req.ReadWriteTimeout = 600000;
                    req.AllowAutoRedirect = true;
                    using (WebResponse resp = req.GetResponse())
                    using (Stream inS = resp.GetResponseStream())
                    using (FileStream outS = File.Create(outFile))
                    {
                        byte[] buf = new byte[1024 * 256];
                        int r;
                        while ((r = inS.Read(buf, 0, buf.Length)) > 0)
                            outS.Write(buf, 0, r);
                    }
                    return true;
                }
                catch
                {
                    if (i == retries) return false;
                    Thread.Sleep(i * 5000);
                }
            }
            return false;
        }

        // Launch the portable ollama.exe serve with OLLAMA_MODELS pinned to
        // the bundled models dir so the model lives inside the repack folder.
        void StartPortableOllama()
        {
            string exe = ResolveOllamaExe();
            if (exe == null || !File.Exists(OllamaPortable)) exe = OllamaPortable;
            ProcessStartInfo psi = new ProcessStartInfo(exe, "serve");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.EnvironmentVariables["OLLAMA_MODELS"] = OllamaModelsDir;
            try { Process.Start(psi); } catch (Exception ex) { Log("[FAIL] Could not start Ollama: " + ex.Message); }
        }

        // Run 'ollama pull <model>' with the portable binary + pinned models
        // dir, returning the process exit code. Output is streamed to the log.
        int RunOllamaPull(string model)
        {
            string exe = ResolveOllamaExe();
            if (exe == null) { Log("[FAIL] No Ollama binary to pull with"); return -1; }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, "pull " + model);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.EnvironmentVariables["OLLAMA_MODELS"] = OllamaModelsDir;
                using (Process p = Process.Start(psi))
                {
                    // Drain stderr on a worker (pull progress goes to stderr).
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            string lineE;
                            while ((lineE = p.StandardError.ReadLine()) != null)
                            {
                                string captured = lineE;
                                SafeInvoke(delegate { Log("  " + captured); });
                            }
                        }
                        catch { }
                    });
                    string lineO;
                    while ((lineO = p.StandardOutput.ReadLine()) != null)
                    {
                        string captured = lineO;
                        SafeInvoke(delegate { Log("  " + captured); });
                    }
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { Log("[FAIL] pull error: " + ex.Message); return -1; }
        }

        void StartOllama()
        {
            if (IsOllamaReadyNow()) { Log("[OK] Ollama already running"); ollamaState = 1; return; }
            string exe = ResolveOllamaExe();
            if (exe == null) { Log("[FAIL] Ollama not found (portable or system) - use Install AI Chat first"); return; }
            // If it's the portable copy, pin the bundled models dir so it sees
            // the model we pulled into the repack.
            if (exe == OllamaPortable)
            {
                StartPortableOllama();
            }
            else
            {
                // Plain server binary (ollama.exe serve), NOT the tray UI wrapper -
                // the wrapper needs WebView2 and fails silently on VMs without it.
                ProcessStartInfo psi = new ProcessStartInfo(exe, "serve");
                psi.UseShellExecute = true;
                psi.WindowStyle = ProcessWindowStyle.Minimized;
                Process.Start(psi);
            }
            Log("[INFO] Starting Ollama, waiting for API...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                for (int i = 0; i < 20; i++)
                {
                    Thread.Sleep(1000);
                    if (IsOllamaReadyNow())
                    {
                        ollamaState = 1;
                        SafeInvoke(delegate { Log("[OK] Ollama ready!"); RefreshStatus(); });
                        return;
                    }
                }
                SafeInvoke(delegate { Log("[WARN] Ollama started but API not responding yet"); });
            });
        }

        void StopOllama()
        {
            Process[] ps = Process.GetProcessesByName("ollama");
            if (ps.Length == 0) { Log("[WARN] Ollama not running"); return; }
            foreach (Process p in ps) { try { p.Kill(); } catch { } p.Dispose(); }
            ollamaState = 2;
            Log("[OK] Ollama stopped");
        }

        void ListModels()
        {
            string exe = ResolveOllamaExe();
            if (exe == null) { Log("[FAIL] Ollama not found - use Install AI Chat first"); return; }
            // Pin models dir when using the portable copy so the list matches
            // what's actually bundled.
            if (exe == OllamaPortable)
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(exe, "list");
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.CreateNoWindow = true;
                    psi.EnvironmentVariables["OLLAMA_MODELS"] = OllamaModelsDir;
                    using (Process p = Process.Start(psi))
                    {
                        string outp = p.StandardOutput.ReadToEnd();
                        string err = p.StandardError.ReadToEnd();
                        p.WaitForExit();
                        if (err.Trim().Length > 0) outp += (outp.Length > 0 ? Environment.NewLine : "") + err.Trim();
                        Log(outp.TrimEnd());
                    }
                }
                catch (Exception ex) { Log("[FAIL] " + ex.Message); }
            }
            else
            {
                Log(RunCapture(exe, "list", null));
            }
        }

        Process GetBridgeProcess()
        {
            try
            {
                if (!File.Exists(BridgePid)) return null;
                string s = File.ReadAllText(BridgePid).Trim();
                int pid;
                if (!int.TryParse(s, out pid)) return null;
                return Process.GetProcessById(pid);
            }
            catch { return null; }
        }

        void StartBridge()
        {
            Process running = GetBridgeProcess();
            if (running != null) { running.Dispose(); Log("[WARN] LLM bridge already running"); return; }
            if (!File.Exists(BridgePy)) { Log("[FAIL] Bridge venv not found - run 06-llm-bridge-setup.ps1 first"); return; }
            if (!IsOllamaReadyNow()) { Log("[WARN] Ollama isn't responding - starting it first..."); StartOllama(); }
            ProcessStartInfo psi = new ProcessStartInfo(BridgePy,
                "\"" + BridgeScript + "\" --config \"" + LlmConf + "\"");
            psi.WorkingDirectory = BridgeDir;
            psi.UseShellExecute = true;
            Process p = Process.Start(psi);
            File.WriteAllText(BridgePid, p.Id.ToString());
            Log("[OK] LLM bridge started (PID " + p.Id + ") in its own window");
        }

        void StopBridge()
        {
            Process p = GetBridgeProcess();
            if (p == null) { Log("[WARN] LLM bridge not running"); return; }
            try { p.Kill(); } catch { }
            p.Dispose();
            try { File.Delete(BridgePid); } catch { }
            Log("[OK] LLM bridge stopped");
        }

        // ============================ BOTS ============================
        bool EnsurePlayerbotsConf()
        {
            if (File.Exists(PlayerbotsConf)) return true;
            if (File.Exists(PlayerbotsDist))
            {
                File.Copy(PlayerbotsDist, PlayerbotsConf);
                Log("[OK] Created playerbots.conf from .dist");
                return true;
            }
            Log("[FAIL] playerbots.conf.dist not found at " + PlayerbotsDist);
            return false;
        }

        void RefreshBotLabels()
        {
            if (!File.Exists(PlayerbotsConf))
            {
                lblBotCur.Text = "playerbots.conf missing - will be created from .dist on first change";
                lblBotCur.ForeColor = Color.Khaki;
                return;
            }
            string max = GetConfValue(PlayerbotsConf, "AiPlayerbot.MaxRandomBots");
            string idle = GetConfValue(PlayerbotsConf, "AiPlayerbot.DisabledWithoutRealPlayer");
            bool idleOn = idle == "1";
            lblBotCur.Text = "Current: " + (max != null ? max : "500") + " bots - "
                + (idleOn ? "only with players" : "always online");
            lblBotCur.ForeColor = idleOn ? AccGreen : Color.Khaki;
            int v;
            if (max != null && int.TryParse(max, out v) && v >= (int)numBots.Minimum && v <= (int)numBots.Maximum)
                numBots.Value = v;
        }

        void SetBotCount()
        {
            if (!EnsurePlayerbotsConf()) return;
            string count = ((int)numBots.Value).ToString();
            SetConfValue(PlayerbotsConf, "AiPlayerbot.MinRandomBots", count);
            SetConfValue(PlayerbotsConf, "AiPlayerbot.MaxRandomBots", count);
            Log("[OK] Bot count set to " + count);
            Log("[INFO] Restart World server to apply");
            RefreshBotLabels();
        }

        void ToggleBotIdle()
        {
            if (!EnsurePlayerbotsConf()) return;
            string cur = GetConfValue(PlayerbotsConf, "AiPlayerbot.DisabledWithoutRealPlayer");
            if (cur == "1")
            {
                SetConfValue(PlayerbotsConf, "AiPlayerbot.DisabledWithoutRealPlayer", "0");
                Log("[OK] Bots now ALWAYS online");
            }
            else
            {
                SetConfValue(PlayerbotsConf, "AiPlayerbot.DisabledWithoutRealPlayer", "1");
                Log("[OK] Bots now only spawn when real players are online");
            }
            Log("[INFO] Restart World server to apply");
            RefreshBotLabels();
        }

        void ShowBotSettings()
        {
            if (!File.Exists(PlayerbotsConf)) { Log("[FAIL] playerbots.conf not found"); return; }
            Regex rx = new Regex(@"^AiPlayerbot\.(MinRandomBots|MaxRandomBots|DisabledWithoutRealPlayer|DisabledWithoutRealPlayerLoginDelay|DisabledWithoutRealPlayerLogoutDelay)\s*=");
            foreach (string line in File.ReadAllLines(PlayerbotsConf))
                if (rx.IsMatch(line)) Log("  " + line);
        }

        void CreateAccount(string mode)  // "gm", "normal", "ahbot"
        {
            string u = txtGmUser.Text.Trim();
            string pw = txtGmPass.Text.Trim();
            if (u.Length == 0 || pw.Length == 0) { Log("[WARN] Fill username + password first"); return; }

            string cmd = "account create " + u + " " + pw;
            string cmd2 = mode == "gm" ? "account set gmlevel " + u + " 3 -1" : "";

            // Inject straight into worldserver's console input buffer -
            // the Windows equivalent of tmux send-keys. No focus needed.
            Process[] procs = Process.GetProcessesByName("worldserver");
            if (procs.Length == 0) { Log("[FAIL] World server not running - start it first"); return; }
            int pid = procs[0].Id;
            foreach (Process p in procs) p.Dispose();

            bool ok = InjectConsoleCommand(pid, cmd);
            if (ok)
            {
                Log("[OK] Injected: " + cmd);
                if (cmd2.Length > 0)
                {
                    Thread.Sleep(400);
                    if (InjectConsoleCommand(pid, cmd2))
                        Log("[OK] Injected: " + cmd2);
                    else
                        Log("[WARN] Second command failed to inject - type it manually: " + cmd2);
                }
                Log("[INFO] Check the World console for the server's confirmation");
                if (mode == "ahbot")
                    Log("[INFO] Log in with this account, create character 'Alibaba', then use Get char GUID + Set AH bot GUID");
                txtGmUser.Clear();
                txtGmPass.Clear();
            }
            else
            {
                // Fallback: clipboard method
                try { Clipboard.SetText(cmd + (cmd2.Length > 0 ? "\r\n" + cmd2 : "")); }
                catch { Log("[FAIL] Could not inject nor copy to clipboard"); return; }
                Log("[WARN] Console injection failed - command copied to clipboard instead.");
                Log("[INFO] Click World console, then Ctrl+V to paste:");
                Log(cmd);
                if (cmd2.Length > 0) Log(cmd2);
            }
        }

        void GmCommands(bool gm)
        {
            CreateAccount(gm ? "gm" : "normal");
        }

        void AhBotCommands()
        {
            CreateAccount("ahbot");
        }

        void CharGuid()
        {
            string name = txtChar.Text.Trim();
            if (name.Length == 0) { Log("[WARN] Enter a character name"); return; }
            if (mysqlExe == null) { Log("[FAIL] mysql.exe not found - DB features unavailable"); return; }
            if (!File.Exists(MyCnfFile)) { Log("[FAIL] Credentials file not found - run 04-setup-database.ps1 first"); return; }

            Log("[INFO] Querying database...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string safe = name.Replace("'", "''");
                string query = "SELECT guid,name,race,class,level FROM characters WHERE name='" + safe + "';";
                string result = RunCapture(mysqlExe,
                    "--defaults-extra-file=\"" + MyCnfFile + "\" acore_characters -e \"" + query.Replace("\"", "\\\"") + "\"", null);

                SafeInvoke(delegate
                {
                    if (result.Length == 0 || result.Contains("[FAIL]")) { Log("[FAIL] Character '" + name + "' not found (or DB query failed)"); return; }
                    Log(result);
                    Log("[INFO] Copy the GUID value above and use it in the Set AH bot GUID field");
                    txtChar.Clear();
                });
            });
        }

        void UpdateRealmlist()
        {
            string ip = txtIp.Text.Trim();
            if (ip.Length == 0) { Log("[WARN] Enter an IP address"); return; }
            MySql("acore_auth", "UPDATE realmlist SET address='" + ip + "',localAddress='" + ip + "' WHERE id=1;");
            Log("[OK] Realmlist -> " + ip);
        }

        void SetAhGuid()
        {
            string guid = txtAhGuid.Text.Trim();
            if (guid.Length == 0) { Log("[WARN] Enter the Alibaba character's GUID"); return; }
            uint g;
            if (!uint.TryParse(guid, out g)) { Log("[FAIL] GUID must be a number (use Get char GUID tab first)"); return; }

            if (!File.Exists(AhbotConf))
            {
                // Try to find it in the modules dir or create it
                Log("[WARN] mod_ahbot.conf not found at " + AhbotConf);
                // Check if modules dir exists
                if (!Directory.Exists(ModulesDir))
                {
                    Log("[FAIL] Modules directory doesn't exist: " + ModulesDir);
                    Log("[INFO] Is the AzerothCore server folder correctly installed at " + InstallDir + "?");
                    return;
                }
                Log("[INFO] Creating default mod_ahbot.conf...");
                File.WriteAllText(AhbotConf, "# mod_ahbot config\r\n");
            }

            try
            {
                SetConfValue(AhbotConf, "AuctionHouseBot.GUIDs", guid);
                SetConfValue(AhbotConf, "AuctionHouseBot.EnableSeller", "true");
                Log("[OK] AH bot GUID set to " + guid);
                Log("[INFO] Restart World server to apply");
                txtAhGuid.Clear();
            }
            catch (Exception ex)
            {
                Log("[FAIL] Could not write config: " + ex.Message);
            }
        }

        void ServerInfo()
        {
            Log("Realmlist:");
            Log(MySql("acore_auth", "SELECT address,port FROM realmlist;"));
            Log("Online:");
            Log(MySql("acore_characters", "SELECT COUNT(*) AS online FROM characters WHERE online=1;"));
            Log("Accounts:");
            Log(MySql("acore_auth", "SELECT COUNT(*) AS accounts FROM account;"));
        }

        void ReagentBankSql()
        {
            string worldSql = AcoreSrcDir + @"\modules\mod-reagent-bank\data\sql\db-world\base\reagent_bank_NPC.sql";
            string charSql = AcoreSrcDir + @"\modules\mod-reagent-bank\data\sql\db-characters\base\create_table.sql";
            if (mysqlExe == null || !File.Exists(worldSql)) { Log("[FAIL] SQL files or mysql.exe not found - check module path"); return; }
            Log(RunCapture(mysqlExe, "--defaults-extra-file=\"" + MyCnfFile + "\" acore_world", File.ReadAllText(worldSql)));
            if (File.Exists(charSql))
                Log(RunCapture(mysqlExe, "--defaults-extra-file=\"" + MyCnfFile + "\" acore_characters", File.ReadAllText(charSql)));
            Log("[OK] Reagent bank SQL applied!");
        }

        // ============================ BACKUP ==========================
        static readonly string[] AllDbs = { "acore_auth", "acore_characters", "acore_playerbots" };

        string FindMySqlDump()
        {
            if (mysqlExe != null)
            {
                string near = Path.Combine(Path.GetDirectoryName(mysqlExe), "mysqldump.exe");
                if (File.Exists(near)) return near;
            }
            return FindOnPath("mysqldump.exe");
        }

        bool DbReady()
        {
            if (mysqlExe == null) { Log("[FAIL] mysql.exe not found"); return false; }
            if (!File.Exists(MyCnfFile)) { Log("[FAIL] Credentials file not found at " + MyCnfFile + " - run 04-setup-database.ps1 first"); return false; }
            return true;
        }

        void BackupAll()
        {
            if (!DbReady()) return;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (string db in AllDbs)
                {
                    string shortName = db.Replace("acore_", "");
                    bool ok = DumpDb(db, Path.Combine(BackupDir, shortName + "_" + stamp + ".sql"));
                    string msg = (ok ? "[OK] " : "[FAIL] ") + shortName;
                    SafeInvoke(delegate { Log(msg); });
                }
                SafeInvoke(delegate { Log("[OK] Done - " + stamp); RefreshBackupList(); });
            });
        }

        void BackupOne(string db, string shortName)
        {
            if (!DbReady()) return;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = DumpDb(db, Path.Combine(BackupDir, shortName + "_" + stamp + ".sql"));
                string msg = (ok ? "[OK] " : "[FAIL] ") + shortName + "_" + stamp + ".sql";
                SafeInvoke(delegate { Log(msg); RefreshBackupList(); });
            });
        }

        bool DumpDb(string db, string outFile)
        {
            string dump = FindMySqlDump();
            if (dump == null) return false;
            try
            {
                Directory.CreateDirectory(BackupDir);
                ProcessStartInfo psi = new ProcessStartInfo(dump,
                    "--defaults-extra-file=\"" + MyCnfFile + "\" " + db);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    // Drain stderr on a worker so big dumps can't deadlock
                    string err = "";
                    ThreadPool.QueueUserWorkItem(delegate { try { err = p.StandardError.ReadToEnd(); } catch { } });
                    using (FileStream fs = File.Create(outFile))
                        p.StandardOutput.BaseStream.CopyTo(fs);
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        void RefreshBackupList()
        {
            lstBackups.Items.Clear();
            if (!Directory.Exists(BackupDir)) return;
            List<string> names = new List<string>();
            foreach (string fpath in Directory.GetFiles(BackupDir, "*.sql")) names.Add(Path.GetFileName(fpath));
            names.Sort();
            names.Reverse();
            foreach (string n in names) lstBackups.Items.Add(n);
        }

        void RestoreSelected()
        {
            if (!DbReady()) return;
            if (lstBackups.SelectedItem == null) { Log("[WARN] Select a backup first"); return; }
            string fname = lstBackups.SelectedItem.ToString();
            string prefix = fname.Split('_')[0];
            string db;
            if (prefix == "auth") db = "acore_auth";
            else if (prefix == "characters") db = "acore_characters";
            else if (prefix == "playerbots") db = "acore_playerbots";
            else { Log("[FAIL] Unknown DB prefix: " + prefix); return; }
            if (MessageBox.Show("Restore " + fname + " into " + db + "?\nThis overwrites current data.",
                "Restore backup", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            string full = Path.Combine(BackupDir, fname);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string res = RunCapture(mysqlExe, "--defaults-extra-file=\"" + MyCnfFile + "\" " + db, File.ReadAllText(full));
                SafeInvoke(delegate
                {
                    if (res.Length > 0) Log(res);
                    Log("[OK] Restored " + fname + " -> " + db);
                });
            });
        }

        void DeleteSelected()
        {
            if (lstBackups.SelectedItem == null) { Log("[WARN] Select a backup first"); return; }
            string fname = lstBackups.SelectedItem.ToString();
            try { File.Delete(Path.Combine(BackupDir, fname)); Log("[OK] Deleted " + fname); }
            catch (Exception ex) { Log("[FAIL] " + ex.Message); }
            RefreshBackupList();
        }

        void DeleteAllBackups()
        {
            if (MessageBox.Show("Delete ALL backups in " + BackupDir + "?", "Delete all",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            if (Directory.Exists(BackupDir))
                foreach (string fpath in Directory.GetFiles(BackupDir, "*.sql"))
                    try { File.Delete(fpath); } catch { }
            Log("[OK] All backups deleted");
            RefreshBackupList();
        }

        // ============================ SELF-UPDATE =====================
        void UpdateFromGitea()
        {
            Log("[INFO] Fetching latest from the fleet...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    string tmp = Path.Combine(Path.GetTempPath(), "wotlk-menu-update-" + DateTime.Now.Ticks);
                    Directory.CreateDirectory(tmp);
                    using (WebClient wc = new WebClient())
                    {
                        wc.DownloadFile(RawBase + "wotlk-menu.cs", Path.Combine(tmp, "wotlk-menu.cs"));
                        wc.DownloadFile(RawBase + "build-wotlk-menu.ps1", Path.Combine(tmp, "build-wotlk-menu.ps1"));
                    }
                    SafeInvoke(delegate { Log("[OK] Downloaded - building new version..."); });
                    string buildOut = RunCapture("powershell",
                        "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(tmp, "build-wotlk-menu.ps1") + "\"", null);
                    string newExe = Path.Combine(tmp, "WOTLK-Menu.exe");
                    if (!File.Exists(newExe))
                    {
                        SafeInvoke(delegate { Log("[FAIL] Build of new version failed - keeping current"); Log(buildOut); });
                        return;
                    }
                    string curExe = Application.ExecutablePath;
                    string appDir = Path.GetDirectoryName(curExe);
                    string backupExe = curExe + ".backup";
                    
                    // Backup current exe and swap in the new one
                    try { File.Copy(curExe, backupExe, true); } catch { }
                    try { File.Copy(newExe, curExe, true); } catch { }
                    try { File.Copy(Path.Combine(tmp, "wotlk-menu.cs"), Path.Combine(appDir, "wotlk-menu.cs"), true); } catch { }
                    try { File.Copy(Path.Combine(tmp, "build-wotlk-menu.ps1"), Path.Combine(appDir, "build-wotlk-menu.ps1"), true); } catch { }
                    
                    SafeInvoke(delegate
                    {
                        Log("[OK] Updated! Please restart the application to use the new version.");
                        Log("[INFO] Close this window and run WOTLK-Menu.exe again");
                    });
                }
                catch (Exception ex)
                {
                    SafeInvoke(delegate { Log("[FAIL] Update failed - keeping current version: " + ex.Message); });
                }
            });
        }

        // ============================ HELPERS =========================
        void Log(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return;
            txtOut.AppendText(msg.TrimEnd() + Environment.NewLine);
        }

        void OpenInNotepad(string file)
        {
            if (!File.Exists(file)) { Log("[FAIL] Not found: " + file); return; }
            Process.Start("notepad", "\"" + file + "\"");
        }

        string MySql(string db, string query)
        {
            if (mysqlExe == null) return "[FAIL] mysql.exe not found in PATH";
            if (!File.Exists(MyCnfFile)) return "[FAIL] Credentials file not found at " + MyCnfFile + " - run 04-setup-database.ps1 first";
            return RunCapture(mysqlExe,
                "--defaults-extra-file=\"" + MyCnfFile + "\" -t " + db + " -e \"" + query.Replace("\"", "\\\"") + "\"", null);
        }

        static string RunCapture(string exe, string args, string stdin)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                if (stdin != null) psi.RedirectStandardInput = true;
                using (Process p = Process.Start(psi))
                {
                    if (stdin != null)
                    {
                        p.StandardInput.Write(stdin);
                        p.StandardInput.Close();
                    }
                    string outp = p.StandardOutput.ReadToEnd();
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    if (err.Trim().Length > 0)
                        outp += (outp.Length > 0 ? Environment.NewLine : "") + err.Trim();
                    return outp.TrimEnd();
                }
            }
            catch (Exception ex) { return "[FAIL] " + exe + ": " + ex.Message; }
        }

        static string FindMySql()
        {
            string p = FindOnPath("mysql.exe");
            if (p != null) return p;
            string baseDir = @"C:\Program Files\MySQL";
            if (Directory.Exists(baseDir))
                foreach (string d in Directory.GetDirectories(baseDir, "MySQL Server *"))
                {
                    string c = Path.Combine(d, @"bin\mysql.exe");
                    if (File.Exists(c)) return c;
                }
            return null;
        }

        static string FindOnPath(string exeName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (pathEnv == null) return null;
            foreach (string dir in pathEnv.Split(';'))
            {
                if (dir.Trim().Length == 0) continue;
                try
                {
                    string c = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(c)) return c;
                }
                catch { }
            }
            return null;
        }

        // Anchored pattern - avoids clobbering longer keys like
        // DisabledWithoutRealPlayerLoginDelay / MinRandomBotsPriceChangeInterval
        static string GetConfValue(string file, string key)
        {
            if (!File.Exists(file)) return null;
            Regex rx = new Regex("^" + Regex.Escape(key) + @"\s*=\s*(.+)$");
            foreach (string line in File.ReadAllLines(file))
            {
                Match m = rx.Match(line);
                if (m.Success) return m.Groups[1].Value.Trim();
            }
            return null;
        }

        static void SetConfValue(string file, string key, string value)
        {
            Regex rx = new Regex("^" + Regex.Escape(key) + @"\s*=");
            List<string> outLines = new List<string>();
            bool found = false;
            if (File.Exists(file))
                foreach (string line in File.ReadAllLines(file))
                {
                    if (!found && rx.IsMatch(line)) { outLines.Add(key + " = " + value); found = true; }
                    else outLines.Add(line);
                }
            if (!found) outLines.Add(key + " = " + value);
            File.WriteAllLines(file, outLines.ToArray());
        }
    }
}
