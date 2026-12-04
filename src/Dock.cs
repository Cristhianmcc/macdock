using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    enum Kind { App, Start, Clock, Downloads, Trash, Separator, Stack }

    class DockItem
    {
        public Kind Kind; public string Name = ""; public string Lnk; public string Target = ""; public string Args = "";
        public Bitmap Icon; public bool Pinned; public bool IsExplorer;
        // Copias pre-escaladas del icono (tamano normal y tamano lupa) para no reescalar 256px en cada frame
        public Bitmap ScaledSrc, Small, Large;
        public void DisposeScaled()
        {
            if (Small != null) { Small.Dispose(); Small = null; }
            if (Large != null) { Large.Dispose(); Large = null; }
            ScaledSrc = null;
        }
        public List<IntPtr> Windows = new List<IntPtr>();
        public DateTime LaunchAt = DateTime.MinValue;
        public int Badge;
        public float X, W, Scale = 1f, Cx;
        public bool Running { get { return Windows.Count > 0; } }
    }

    static class Program
    {
        public static string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDock");

        static string lastLogMsg; static DateTime lastLogAt = DateTime.MinValue; static int logRepeats;
        static readonly object logLock = new object();
        public static void Log(object o)
        {
            lock (logLock)
            try
            {
                string msg = Convert.ToString(o);
                // No repetir el mismo error en bucle (ej. un error que ocurre en cada tick): maximo 1 vez cada 60 s
                if (msg == lastLogMsg && (DateTime.Now - lastLogAt).TotalSeconds < 60) { logRepeats++; return; }
                Directory.CreateDirectory(DataDir);
                string f = Path.Combine(DataDir, "error.log");
                // Rotacion: el log nunca pasa de ~1 MB (se conserva el anterior como error.old.log)
                var fi = new FileInfo(f);
                if (fi.Exists && fi.Length > 1024 * 1024)
                {
                    string old = Path.Combine(DataDir, "error.old.log");
                    try { if (File.Exists(old)) File.Delete(old); File.Move(f, old); } catch { }
                }
                string rep = logRepeats > 0 ? "  (el error anterior se repitio " + logRepeats + " veces)\r\n" : "";
                File.AppendAllText(f, rep + DateTime.Now + "  " + msg + "\r\n\r\n");
                lastLogMsg = msg; lastLogAt = DateTime.Now; logRepeats = 0;
            }
            catch { }
        }

        public static string TaskbarStateFile { get { return Path.Combine(DataDir, "taskbar-state.txt"); } }

        // Guardian minimo (0% CPU: solo espera a que termine el proceso del dock). Si MacDock se cierra a la fuerza o se cae,
        // vuelve a mostrar la barra de tareas de Windows y restaura su ocultar-automatico original.
        static void RunWatchdog(int pid)
        {
            try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.Idle; } catch { }
            try { N.SetProcessWorkingSetSize(N.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); } catch { }
            try { using (var p = System.Diagnostics.Process.GetProcessById(pid)) p.WaitForExit(); } catch { }
            Thread.Sleep(400);
            if (N.FindWindow(null, "MacDockWindow") != IntPtr.Zero) return; // se reinicio: el nuevo dock se encarga
            RestoreTaskbarStandalone();
        }

        public static void RestoreTaskbarStandalone()
        {
            try
            {
                IntPtr main = N.FindWindow("Shell_TrayWnd", null);
                if (main == IntPtr.Zero) return;
                string st = null;
                try { if (File.Exists(TaskbarStateFile)) st = File.ReadAllText(TaskbarStateFile).Trim(); } catch { }
                if (st == "0")
                {
                    var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA)); abd.hWnd = main;
                    int state = (int)N.SHAppBarMessage(4, ref abd);
                    abd.lParam = new IntPtr(state & ~1); N.SHAppBarMessage(10, ref abd);
                }
                var trays = new List<IntPtr> { main };
                N.EnumWindows((h, l) => { if (N.ClassOf(h) == "Shell_SecondaryTrayWnd") trays.Add(h); return true; }, IntPtr.Zero);
                foreach (var t in trays)
                {
                    if ((N.GetWindowLong(t, -20) & 0x80000) != 0) N.SetLayeredWindowAttributes(t, 0, 255, 2);
                    N.ShowWindow(t, 5);
                }
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && (args[0] == "--finder" || args[0] == "--spotlight"))
            {
                IntPtr h = N.FindWindow(null, "MacDockWindow");
                if (h != IntPtr.Zero) N.PostMessage(h, N.RegisterWindowMessage(args[0] == "--finder" ? "MacDockOpenFinder" : "MacDockOpenSpotlight"), IntPtr.Zero, IntPtr.Zero);
                else if (args[0] == "--finder") System.Diagnostics.Process.Start("explorer.exe");
                return;
            }
            if (args.Length > 1 && args[0] == "--watchdog")
            {
                int wpid; if (int.TryParse(args[1], out wpid)) RunWatchdog(wpid);
                return;
            }
            if (args.Length > 0 && args[0] == "--restore-taskbar") { RestoreTaskbarStandalone(); return; }
            bool openPrefs = args.Length > 0 && args[0] == "--preferencias";
            if (openPrefs)
            {
                IntPtr h = N.FindWindow(null, "MacDockWindow");
                if (h != IntPtr.Zero) { N.PostMessage(h, N.RegisterWindowMessage("MacDockOpenPreferences"), IntPtr.Zero, IntPtr.Zero); return; }
            }
            if (args.Length > 0 && args[0] == "--exit")
            {
                IntPtr h = N.FindWindow(null, "MacDockWindow");
                if (h != IntPtr.Zero) N.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            string exeName = Path.GetFileNameWithoutExtension(Application.ExecutablePath).ToLowerInvariant();
            // Solo por argumento o por el nombre exacto con que se distribuye (renombrar MacDock.exe ya no lo convierte en instalador)
            bool uninstall = (args.Length > 0 && args[0] == "--uninstall") || exeName.StartsWith("desinstalar") || exeName.StartsWith("uninstall");
            bool install = !uninstall && ((args.Length > 0 && args[0] == "--install") || exeName.StartsWith("instalar") || exeName.StartsWith("install") || exeName == "setup");
            if (uninstall || install)
            {
                try { N.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
                Application.EnableVisualStyles();
                if (uninstall) Setup.Uninstall(); else Setup.Install();
                return;
            }
            bool created;
            using (var mutex = new Mutex(true, "MacDock_Singleton_v1", out created))
            {
                if (!created) return;
                try { N.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.EnableVisualStyles();
                var form = new DockForm();
                if (openPrefs) form.Shown += (o, e) => form.BeginInvoke(new Action(() => form.OpenPreferences()));
                Application.ThreadException += (s, e) => { Log(e.Exception); form.SafeRestore(); Application.Exit(); };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => { Log(e.ExceptionObject); if (e.IsTerminating) form.SafeRestore(); };
                Application.Run(form);
                form.SafeRestore();
            }
        }
    }

    class Config
    {
        public int IconSize = 48;
        public float Magnification = 1.8f;
        public bool ReserveSpace = false;
        public bool AutoHide = true;
        public bool AutoRefresh = false;
        public bool AppNap = false;
        public bool HotCorners = false;
        public bool MenuBar = true;
        public bool AutoTheme = false;
        public bool DynWall = false;
        public bool UseFinder = true;
        public bool SpotlightKey = true;
        public bool MacStartMenu = true;
        public bool QuickLookExplorer = true;
        public bool MacButtons = true;
        public bool DesktopMenu = true;
        public bool WindowPreviews = true;
        public bool MultiMonitor = true;
        public int DeviceMode = 0; // 0 = Auto, 1 = PC de Escritorio, 2 = Laptop
        public bool GamingMode = true;
        public bool PeripheralBattery = true;
        public bool AutoHideInMeetings = true;
        public TimeSpan LightFrom = new TimeSpan(7, 0, 0);
        public TimeSpan DarkFrom = new TimeSpan(18, 30, 0);
        public bool HideTaskbar = true;
        public bool Magnify = true;
        // 4.0
        public bool HideFromCapture = false;   // ocultar MacDock en OBS / TikTok Live / capturas
        public bool SystemStats = false;       // CPU y GPU en la barra superior
        public bool WindowShortcuts = true;    // Ctrl+Alt+flechas, Mission Control, Launchpad
        public bool MacAltTab = false;         // Alt+Tab estilo Mac (gancho de teclado: opcional)
        public bool AutoUpdate = true;         // buscar actualizaciones una vez al dia
        string path;

        public Config(string p)
        {
            path = p;
            if (!File.Exists(p)) { Save(); return; }
            foreach (var line in File.ReadAllLines(p))
            {
                var kv = line.Split(new[] { '=' }, 2); if (kv.Length < 2) continue;
                string k = kv[0].Trim().ToLowerInvariant(), v = kv[1].Trim();
                float f; int i;
                if (k == "iconsize" && int.TryParse(v, out i)) IconSize = Math.Max(24, Math.Min(96, i));
                else if (k == "magnification" && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f)) Magnification = Math.Max(1f, Math.Min(2.5f, f));
                else if (k == "reservespace") ReserveSpace = v == "1";
                else if (k == "hidetaskbar") HideTaskbar = v == "1";
                else if (k == "magnify") Magnify = v == "1";
                else if (k == "autohide") AutoHide = v == "1";
                else if (k == "autorefresh") AutoRefresh = v == "1";
                else if (k == "appnap") AppNap = v == "1";
                else if (k == "hotcorners") HotCorners = v == "1";
                else if (k == "menubar") MenuBar = v == "1";
                else if (k == "autotheme") AutoTheme = v == "1";
                else if (k == "dynwall") DynWall = v == "1";
                else if (k == "usefinder") UseFinder = v == "1";
                else if (k == "spotlight") SpotlightKey = v == "1";
                else if (k == "macstartmenu") MacStartMenu = v == "1";
                else if (k == "quicklookexplorer") QuickLookExplorer = v == "1";
                else if (k == "macbuttons") MacButtons = v == "1";
                else if (k == "desktopmenu") DesktopMenu = v == "1";
                else if (k == "windowpreviews") WindowPreviews = v == "1";
                else if (k == "multimonitor") MultiMonitor = v == "1";
                else if (k == "devicemode" && int.TryParse(v, out i)) DeviceMode = Math.Max(0, Math.Min(2, i));
                else if (k == "gamingmode") GamingMode = v == "1";
                else if (k == "peripheralbattery") PeripheralBattery = v == "1";
                else if (k == "autohideinmeetings") AutoHideInMeetings = v == "1";
                else if (k == "hidefromcapture") HideFromCapture = v == "1";
                else if (k == "systemstats") SystemStats = v == "1";
                else if (k == "windowshortcuts") WindowShortcuts = v == "1";
                else if (k == "macalttab") MacAltTab = v == "1";
                else if (k == "autoupdate") AutoUpdate = v == "1";
                else if (k == "lightfrom") { TimeSpan t; if (TimeSpan.TryParse(v, out t)) LightFrom = t; }
                else if (k == "darkfrom") { TimeSpan t; if (TimeSpan.TryParse(v, out t)) DarkFrom = t; }
            }
            DeviceProfile.Mode = DeviceMode;
            DeviceProfile.GamingMode = GamingMode;
        }

        public void Save()
        {
            DeviceProfile.Mode = DeviceMode;
            DeviceProfile.GamingMode = GamingMode;
            try
            {
                File.WriteAllText(path,
                    "# Configuracion del dock. Cambia un valor, guarda y reinicia el dock.\r\n" +
                    "IconSize=" + IconSize + "\r\n" +
                    "Magnification=" + Magnification.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\r\n" +
                    "Magnify=" + (Magnify ? 1 : 0) + "\r\n" +
                    "AutoHide=" + (AutoHide ? 1 : 0) + "\r\n" +
                    "AutoRefresh=" + (AutoRefresh ? 1 : 0) + "\r\n" +
                    "AppNap=" + (AppNap ? 1 : 0) + "\r\n" +
                    "HotCorners=" + (HotCorners ? 1 : 0) + "\r\n" +
                    "MenuBar=" + (MenuBar ? 1 : 0) + "\r\n" +
                    "AutoTheme=" + (AutoTheme ? 1 : 0) + "\r\n" +
                    "LightFrom=" + LightFrom.ToString(@"hh\:mm") + "\r\n" +
                    "DarkFrom=" + DarkFrom.ToString(@"hh\:mm") + "\r\n" +
                    "DynWall=" + (DynWall ? 1 : 0) + "\r\n" +
                    "UseFinder=" + (UseFinder ? 1 : 0) + "\r\n" +
                    "Spotlight=" + (SpotlightKey ? 1 : 0) + "\r\n" +
                    "MacStartMenu=" + (MacStartMenu ? 1 : 0) + "\r\n" +
                    "QuickLookExplorer=" + (QuickLookExplorer ? 1 : 0) + "\r\n" +
                    "MacButtons=" + (MacButtons ? 1 : 0) + "\r\n" +
                    "DesktopMenu=" + (DesktopMenu ? 1 : 0) + "\r\n" +
                    "WindowPreviews=" + (WindowPreviews ? 1 : 0) + "\r\n" +
                    "MultiMonitor=" + (MultiMonitor ? 1 : 0) + "\r\n" +
                    "DeviceMode=" + DeviceMode + "\r\n" +
                    "GamingMode=" + (GamingMode ? 1 : 0) + "\r\n" +
                    "PeripheralBattery=" + (PeripheralBattery ? 1 : 0) + "\r\n" +
                    "AutoHideInMeetings=" + (AutoHideInMeetings ? 1 : 0) + "\r\n" +
                    "ReserveSpace=" + (ReserveSpace ? 1 : 0) + "\r\n" +
                    "HideTaskbar=" + (HideTaskbar ? 1 : 0) + "\r\n" +
                    "HideFromCapture=" + (HideFromCapture ? 1 : 0) + "\r\n" +
                    "SystemStats=" + (SystemStats ? 1 : 0) + "\r\n" +
                    "WindowShortcuts=" + (WindowShortcuts ? 1 : 0) + "\r\n" +
                    "MacAltTab=" + (MacAltTab ? 1 : 0) + "\r\n" +
                    "AutoUpdate=" + (AutoUpdate ? 1 : 0) + "\r\n");
            }
            catch { }
        }
    }

    class DarkColors : ProfessionalColorTable
    {
        static Color bg = Color.FromArgb(44, 44, 48), sel = Color.FromArgb(10, 100, 220), bd = Color.FromArgb(70, 70, 76);
        public override Color ToolStripDropDownBackground { get { return bg; } }
        public override Color ImageMarginGradientBegin { get { return bg; } }
        public override Color ImageMarginGradientMiddle { get { return bg; } }
        public override Color ImageMarginGradientEnd { get { return bg; } }
        public override Color MenuBorder { get { return bd; } }
        public override Color MenuItemBorder { get { return sel; } }
        public override Color MenuItemSelected { get { return sel; } }
        public override Color SeparatorDark { get { return bd; } }
        public override Color SeparatorLight { get { return bg; } }
    }

    class DockForm : Form, IPrefsHost
    {
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); CaptureGuard.Apply(Handle); }
        Config cfg;
        string appsDir, orderFile;
        float s = 1f;
        DockItem startItem, clockItem, downloadsItem, trashItem, sepItem, stackItem;
        StackPopup stackPopup; DateTime stackClosedAt = DateTime.MinValue; Kind stackKind, closedKind;
        List<DockItem> pinned = new List<DockItem>();
        List<DockItem> transient = new List<DockItem>();
        List<DockItem> all = new List<DockItem>();
        Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

        VSyncTicker fast; // animaciones al ritmo del monitor (antes: Timer de 15 ms = ~64 fps maximo)
        DateTime lastFrameAt = DateTime.MinValue; double stillMs;
        System.Windows.Forms.Timer slow = new System.Windows.Forms.Timer();
        FileSystemWatcher watcher;

        Bitmap canvas;
        Font dockLabelFont;
        int winX, winY, W, H;
        float mag = 0f, lastMx = -1;
        int hoverIdx = -1;
        bool hiddenFull = false, light = false, restored = false, appBarOn = false, trashFull = false;
        bool savedAutoHide = false, haveSavedState = false;
        string lastClock = "";
        DateTime idleSince = DateTime.MaxValue;
        int appBarMsg, taskbarCreatedMsg;

        DockItem pressItem; Point pressPt; bool dragging;
        Point lastCursor; float lastMag = -1; int stillFrames;
        System.Windows.Forms.Timer edge = new System.Windows.Forms.Timer();
        bool fullApp, gamingPaused, peeking, menuOpen, dockManualHidden;
        DateTime leaveSince = DateTime.MaxValue, edgeSince = DateTime.MaxValue;
        List<IntPtr> minimizedPrimaryWins = new List<IntPtr>();
        float slide = 0f, slideTarget = 0f;
        static readonly uint myPid = (uint)Process.GetCurrentProcess().Id;
        PowerLineStatus lastPower = (PowerLineStatus)(-1);
        DateTime refreshCheckAt = DateTime.MinValue;
        bool loweredRefresh; int savedRate;
        // Modo claro/oscuro automatico y fondo dinamico (se revisa cada 30 s; no hace nada si no toca cambiar)
        DateTime lookAt = DateTime.MinValue;
        void UpdateLook()
        {
            try
            {
                var now = DateTime.Now.TimeOfDay;
                if (cfg.AutoTheme)
                {
                    bool wantLight = cfg.LightFrom <= cfg.DarkFrom ? (now >= cfg.LightFrom && now < cfg.DarkFrom) : !(now >= cfg.DarkFrom && now < cfg.LightFrom);
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", true))
                    {
                        if (k != null && Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) != (wantLight ? 1 : 0))
                        {
                            k.SetValue("SystemUsesLightTheme", wantLight ? 1 : 0, RegistryValueKind.DWord);
                            k.SetValue("AppsUseLightTheme", wantLight ? 1 : 0, RegistryValueKind.DWord);
                            N.BroadcastSetting("ImmersiveColorSet");
                        }
                    }
                }
                if (cfg.DynWall)
                {
                    string period = now < new TimeSpan(6, 0, 0) ? "noche" : now < new TimeSpan(9, 0, 0) ? "amanecer" :
                                    now < new TimeSpan(17, 0, 0) ? "dia" : now < new TimeSpan(19, 30, 0) ? "atardecer" : "noche";
                    string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MacDock", period + ".png");
                    if (File.Exists(file))
                    {
                        string cur = "";
                        using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop")) if (k != null) cur = Convert.ToString(k.GetValue("WallPaper", ""));
                        if (!string.Equals(cur, file, StringComparison.OrdinalIgnoreCase)) N.SpiStr(0x14, 0, file, 3);
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // =====================  funciones tipo Mac: Spotlight, Quick Look, soltar en el dock, aviso de descargas  =====================
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO { public int cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public N.RECT rcCaret; }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);

        int msgFinder = N.RegisterWindowMessage("MacDockOpenFinder"), msgSpot = N.RegisterWindowMessage("MacDockOpenSpotlight");
        FileSystemWatcher dlWatcher;
        System.Windows.Forms.Timer inputTimer = new System.Windows.Forms.Timer { Interval = 40 };
        System.Windows.Forms.Timer winRefreshTimer;
        bool spaceHotKeyOn = false, deskIconsCached = true, rmbWasDown = false;
        bool fgIsExplorer = false, fgIsMeeting = false, startupTrimDone = false;
        int slowTickCount = 0, edgeTickCount = 0;
        bool winWasDown = false, winComboUsed = false;
        DateTime winDownAt = DateTime.MinValue, winRecentUntil = DateTime.MinValue;
        Point rmbDownPt;
        DateTime allowNativeStartUntil = DateTime.MinValue, lastStartInterceptAt = DateTime.MinValue;
        delegate void StartWinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, StartWinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr h);
        StartWinEventProc startHookProc, trayGuardProc;
        IntPtr startHook, trayGuardHook, cachedMainTray;
        uint explorerTrayPid;

        void InstallTaskbarGuard()
        {
            try
            {
                if (trayGuardHook != IntPtr.Zero) { UnhookWinEvent(trayGuardHook); trayGuardHook = IntPtr.Zero; }
                if (!cfg.HideTaskbar) return;
                IntPtr mainTray = N.FindWindow("Shell_TrayWnd", null);
                cachedMainTray = mainTray;
                if (mainTray == IntPtr.Zero) return;
                uint ep; N.GetWindowThreadProcessId(mainTray, out ep);
                if (ep == 0) return;
                explorerTrayPid = ep;
                if (trayGuardProc == null)
                {
                    trayGuardProc = (hk, ev, hwnd, obj, child, th, tm) =>
                    {
                        if (restored || !cfg.HideTaskbar || trayCloaked || DateTime.Now < trayUntil) return;
                        if (obj != 0 || child != 0 || hwnd == IntPtr.Zero) return;
                        try
                        {
                            string cls = N.ClassOf(hwnd);
                            if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" || cls == "TaskListThumbnailWnd")
                            {
                                N.ShowWindow(hwnd, 0);
                            }
                        }
                        catch { }
                    };
                }
                // Hook liviano EXCLUSIVO al PID de explorer.exe solo para EVENT_OBJECT_SHOW (0x8002): 0% CPU, oculta la barra de Windows en <1ms si intenta reaparecer
                trayGuardHook = SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, trayGuardProc, explorerTrayPid, 0, 0);
            }
            catch { }
        }

        void ScheduleRunningRefresh()
        {
            if (restored || gamingPaused || IsDisposed) return;
            if (winRefreshTimer == null)
            {
                winRefreshTimer = new System.Windows.Forms.Timer { Interval = 350 };
                winRefreshTimer.Tick += (o, e) => { winRefreshTimer.Stop(); if (!restored && !gamingPaused) RefreshRunning(); };
            }
            if (!winRefreshTimer.Enabled) winRefreshTimer.Start();
        }

        void UpdateFgCache(IntPtr fg)
        {
            if (fg == IntPtr.Zero || fg == Handle) return;
            string cls = N.ClassOf(fg);
            fgIsExplorer = cls == "CabinetWClass";
            fgIsMeeting = IsVideoCallWindow(fg, cls);
        }

        static bool IsVideoCallWindow(IntPtr h, string cls = null)
        {
            if (h == IntPtr.Zero) return false;
            try
            {
                string title = N.TitleOf(h);
                if (string.IsNullOrEmpty(title)) return false;
                if (title.IndexOf("Meet -", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Meet –", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Google Meet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Zoom Meeting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Reunión de Zoom", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Microsoft Teams", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Jitsi Meet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Cisco Webex", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("Whereby", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            catch { }
            return false;
        }

        void ToggleManualDockHidden()
        {
            dockManualHidden = !dockManualHidden;
            if (dockManualHidden) HideDock();
            else ShowDock();
        }

        void InitMacFeatures()
        {
            if (cfg.SpotlightKey) RegisterHotKey(Handle, 7, 0x0001 | 0x4000, 0x20);   // Alt + Espacio
            RegisterHotKey(Handle, 9, 0x0001 | 0x0004 | 0x4000, 0x44);                // Alt + Shift + D (Ocultar/Mostrar Dock - Modo Reunion)
            Spotlight.SetPinCallback(f => PinApps(new[] { f }, pinned.Count));
            startHookProc = (hk, ev, hwnd, obj, child, th, tm) =>
            {
                if (obj != 0) return;
                UpdateFgCache(hwnd);
                if (cfg.HideTaskbar && !trayCloaked && DateTime.Now >= trayUntil)
                {
                    string fcls = N.ClassOf(hwnd);
                    if (fcls == "Shell_TrayWnd" || fcls == "Shell_SecondaryTrayWnd" || fcls == "TaskListThumbnailWnd")
                        HideTaskbarIfShown();
                }
                CheckFullscreen();
                if (!gamingPaused)
                {
                    CheckInterceptStartMenu(hwnd);
                    ScheduleRunningRefresh();
                }
            };
            startHook = SetWinEventHook(3, 3, IntPtr.Zero, startHookProc, 0, 0, 0);   // EVENT_SYSTEM_FOREGROUND
            InstallTaskbarGuard();
            UpdateFgCache(N.GetForegroundWindow());
            deskIconsCached = DesktopIcons.Visible;
            inputTimer.Tick += InputTick;
            inputTimer.Start();
            AllowDrop = true;
            SetMacButtons(cfg.MacButtons);
            SetDesktopMenu(cfg.DesktopMenu);
            WatchDownloads();
            WatchTaskbarPins();
            HotCorners.OnWindows = () => MissionControl.Toggle(s, light);
            ApplyNewFeatures();
            ScheduleUpdateCheck();
        }

        // ---------- 4.0: funciones nuevas ----------
        MacAltTab altTab;
        System.Windows.Forms.Timer updateTimer;
        bool shortcutsOn;
        int msgPrefs = N.RegisterWindowMessage("MacDockOpenPreferences");

        void ApplyNewFeatures()
        {
            CaptureGuard.Enabled = cfg.HideFromCapture;
            CaptureGuard.ApplyAll();
            SetWindowShortcuts(cfg.WindowShortcuts);
            SetAltTab(cfg.MacAltTab && !gamingPaused);
            if (bar != null) bar.SetShowSystemStats(cfg.SystemStats);
        }

        // Ctrl+Alt: flechas izquierda/derecha = mitad de pantalla, Enter = maximizar, abajo = centrar,
        // arriba = Mission Control, L = Launchpad
        static readonly int[] ShortcutKeys = { 0x25, 0x27, 0x0D, 0x28, 0x26, 0x4C };
        void SetWindowShortcuts(bool on)
        {
            if (on == shortcutsOn) return;
            shortcutsOn = on;
            for (int i = 0; i < ShortcutKeys.Length; i++)
            {
                if (on) RegisterHotKey(Handle, 20 + i, 0x0001 | 0x0002 | 0x4000, ShortcutKeys[i]);
                else UnregisterHotKey(Handle, 20 + i);
            }
        }

        void OnShortcut(int id)
        {
            switch (id)
            {
                case 20: WindowTiler.Tile(0); break;
                case 21: WindowTiler.Tile(1); break;
                case 22: WindowTiler.Tile(2); break;
                case 23: WindowTiler.Tile(3); break;
                case 24: MissionControl.Toggle(s, light); break;
                case 25: Launchpad.Toggle(s, light); break;
            }
        }

        void SetAltTab(bool on)
        {
            if (on)
            {
                if (altTab == null) altTab = new MacAltTab(this, s, light);
                altTab.SetTheme(light);
                altTab.Start();
            }
            else if (altTab != null) altTab.Stop();
        }

        void ScheduleUpdateCheck()
        {
            // Primera revision 90 s despues de arrancar (no compite con el inicio de Windows), luego cada 6 h si toca
            updateTimer = new System.Windows.Forms.Timer { Interval = 90000 };
            updateTimer.Tick += (o, e) =>
            {
                updateTimer.Interval = 6 * 3600 * 1000;
                if (cfg.AutoUpdate && !gamingPaused && !fullApp && Updater.DueForAutoCheck()) CheckForUpdates(false);
            };
            updateTimer.Start();
        }

        public void CheckForUpdates(bool manual)
        {
            Updater.CheckAsync((newer, err) =>
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        PrefsForm.RefreshUpdatesPage();
                        if (newer)
                            Toast.Show(s, light, "Actualizacion de MacDock", "Hay una nueva version (" + Updater.Available.ToString(3) + "). Tienes la " + Updater.Current.ToString(3) + ".", "Actualizar", InstallUpdate);
                        else if (manual)
                            MessageBox.Show(err ?? ("Ya tienes la version mas reciente (" + Updater.Current.ToString(3) + ")."), "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }));
                }
                catch { }
            });
        }

        public void InstallUpdate()
        {
            if (Updater.Available == null) return;
            if (MessageBox.Show("Se descargara MacDock " + Updater.Available.ToString(3) + " desde GitHub, se verificara su firma SHA-256 y se abrira el instalador.\n\nEl dock se cerrara mientras se actualiza. ¿Continuar?",
                "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Updater.DownloadAndInstallAsync(err =>
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (err != null) MessageBox.Show("No se pudo actualizar: " + err, "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        else Close(); // el instalador espera a que el dock se cierre para reemplazarlo
                    }));
                }
                catch { }
            });
        }

        // ---------- IPrefsHost (ventana de Preferencias) ----------
        public bool LightTheme { get { return light; } }
        float IPrefsHost.Scale { get { return s; } }
        public int IconSize
        {
            get { return cfg.IconSize; }
            set
            {
                int v = Math.Max(24, Math.Min(96, value));
                if (v == cfg.IconSize) return;
                cfg.IconSize = v; cfg.Save();
                BuildItems(); RefreshRunning(); Relayout();
                if (appBarOn) SetAppBarPos();
            }
        }
        public float Magnification
        {
            get { return cfg.Magnification; }
            set
            {
                float v = Math.Max(1f, Math.Min(2.5f, value));
                if (Math.Abs(v - cfg.Magnification) < 0.001f) return;
                cfg.Magnification = v; cfg.Save(); Relayout();
            }
        }
        public int DeviceMode
        {
            get { return cfg.DeviceMode; }
            set { cfg.DeviceMode = Math.Max(0, Math.Min(2, value)); cfg.Save(); ApplyRefresh(); UpdateNap(); if (bar != null) bar.Redraw(true); Render(); }
        }

        public void OpenPreferences(string page = null) { PrefsForm.Open(this, page); }

        // Tras aplicar ajustes de Windows que tocan config.ini (sin reiniciar el dock)
        public void ReloadConfigFromDisk()
        {
            cfg = new Config(Path.Combine(Program.DataDir, "config.ini"));
            SetMenuBar(cfg.MenuBar);
            if (bar != null) bar.SetShowPeripheralBattery(cfg.PeripheralBattery);
            SetMacButtons(cfg.MacButtons);
            SetDesktopMenu(cfg.DesktopMenu);
            UnregisterHotKey(Handle, 7);
            if (cfg.SpotlightKey) RegisterHotKey(Handle, 7, 0x0001 | 0x4000, 0x20);
            if (cfg.ReserveSpace) RegisterAppBar(); else UnregisterAppBar();
            lookAt = DateTime.MinValue;
            lastPower = (PowerLineStatus)(-1);
            ApplyRefresh(); UpdateNap(); CheckFullscreen();
            ApplyNewFeatures();
            Relayout();
        }

        // Todas las opciones del dock (las usan el menu de clic derecho y la ventana de Preferencias)
        public List<DockOption> BuildOptions()
        {
            var L = new List<DockOption>();
            Action<string, string, Func<bool>, Action, string> add = (sec, text, get, toggle, hint) =>
                L.Add(new DockOption { Section = sec, Text = text, Get = get, Toggle = toggle, Hint = hint });

            add("Dock", "Efecto lupa", () => cfg.Magnify, () => { cfg.Magnify = !cfg.Magnify; cfg.Save(); Relayout(); }, null);
            add("Dock", "Vista previa de ventanas al pasar el mouse", () => cfg.WindowPreviews, () => { cfg.WindowPreviews = !cfg.WindowPreviews; cfg.Save(); if (!cfg.WindowPreviews) ClosePreview(); }, null);
            add("Dock", "Ocultar cuando una ventana lo tape", () => cfg.AutoHide && !cfg.ReserveSpace, () =>
            {
                cfg.AutoHide = !(cfg.AutoHide && !cfg.ReserveSpace);
                if (cfg.AutoHide && cfg.ReserveSpace) { cfg.ReserveSpace = false; UnregisterAppBar(); }
                cfg.Save();
            }, null);
            add("Dock", "Reservar espacio (las ventanas no lo tapan)", () => cfg.ReserveSpace, () =>
            {
                cfg.ReserveSpace = !cfg.ReserveSpace; cfg.Save();
                if (cfg.ReserveSpace) RegisterAppBar(); else UnregisterAppBar();
            }, null);
            add("Dock", "Ocultar automaticamente en videollamadas (Meet, Zoom, Teams)", () => cfg.AutoHideInMeetings, () => { cfg.AutoHideInMeetings = !cfg.AutoHideInMeetings; cfg.Save(); }, null);
            add("Dock", "Ocultar Dock temporalmente · Modo Reunion (Alt + Shift + D)", () => dockManualHidden, ToggleManualDockHidden, null);
            add("Dock", "Soporte multi-monitor (dock y barra superior)", () => cfg.MultiMonitor, () =>
            {
                cfg.MultiMonitor = !cfg.MultiMonitor; cfg.Save();
                if (!cfg.MultiMonitor) curScreen = Screen.PrimaryScreen;
                Relayout();
                if (appBarOn) SetAppBarPos();
                if (bar != null) bar.SetMultiMonitor(cfg.MultiMonitor);
            }, null);
            add("Dock", "Escritorio limpio (ocultar iconos)", () => !DesktopIcons.Visible, () => { DesktopIcons.Toggle(); deskIconsCached = DesktopIcons.Visible; }, null);

            add("Barra y ventanas", "Barra superior estilo Mac", () => cfg.MenuBar, () => { cfg.MenuBar = !cfg.MenuBar; cfg.Save(); SetMenuBar(cfg.MenuBar); }, null);
            add("Barra y ventanas", "CPU y GPU en la barra superior", () => cfg.SystemStats, () => { cfg.SystemStats = !cfg.SystemStats; cfg.Save(); if (bar != null) bar.SetShowSystemStats(cfg.SystemStats); },
                "Uso de CPU y GPU y temperatura de la GPU NVIDIA. Se pausa solo con juegos en pantalla completa. (La temperatura del CPU Ryzen no se puede leer sin un driver de kernel, por eso no se muestra.)");
            add("Barra y ventanas", "Bateria de perifericos inalambricos en la barra superior", () => cfg.PeripheralBattery, () =>
            {
                cfg.PeripheralBattery = !cfg.PeripheralBattery; cfg.Save();
                if (bar != null) bar.SetShowPeripheralBattery(cfg.PeripheralBattery);
            }, null);
            add("Barra y ventanas", "Botones de Mac en todas las ventanas", () => cfg.MacButtons, () => { cfg.MacButtons = !cfg.MacButtons; cfg.Save(); SetMacButtons(cfg.MacButtons); }, null);
            add("Barra y ventanas", "Menu de Mac al hacer clic derecho en el escritorio", () => cfg.DesktopMenu, () => { cfg.DesktopMenu = !cfg.DesktopMenu; cfg.Save(); SetDesktopMenu(cfg.DesktopMenu); }, null);
            add("Barra y ventanas", "Abrir Finder en vez del Explorador", () => cfg.UseFinder, () => { cfg.UseFinder = !cfg.UseFinder; cfg.Save(); }, null);
            add("Barra y ventanas", "Esquinas activas (arriba: Mission Control, abajo-izq: escritorio)", () => cfg.HotCorners, () => { cfg.HotCorners = !cfg.HotCorners; cfg.Save(); }, null);
            add("Barra y ventanas", "Modo claro de dia, oscuro de noche", () => cfg.AutoTheme, () => { cfg.AutoTheme = !cfg.AutoTheme; cfg.Save(); lookAt = DateTime.MinValue; }, null);
            add("Barra y ventanas", "Fondo dinamico segun la hora", () => cfg.DynWall, () => { cfg.DynWall = !cfg.DynWall; cfg.Save(); lookAt = DateTime.MinValue; }, null);

            add("Teclado y atajos", "Menu Inicio y busqueda estilo macOS (tecla Windows)", () => cfg.MacStartMenu, () => { cfg.MacStartMenu = !cfg.MacStartMenu; cfg.Save(); }, null);
            add("Teclado y atajos", "Spotlight con Alt + Espacio", () => cfg.SpotlightKey, () =>
            {
                cfg.SpotlightKey = !cfg.SpotlightKey; cfg.Save();
                if (cfg.SpotlightKey) RegisterHotKey(Handle, 7, 0x0001 | 0x4000, 0x20); else UnregisterHotKey(Handle, 7);
            }, null);
            add("Teclado y atajos", "Vista rapida con Espacio en el Explorador", () => cfg.QuickLookExplorer, () =>
            {
                cfg.QuickLookExplorer = !cfg.QuickLookExplorer; cfg.Save();
                SetKeyHook(cfg.QuickLookExplorer);
            }, null);
            add("Teclado y atajos", "Atajos de ventanas, Mission Control y Launchpad", () => cfg.WindowShortcuts, () => { cfg.WindowShortcuts = !cfg.WindowShortcuts; cfg.Save(); SetWindowShortcuts(cfg.WindowShortcuts); },
                "Ctrl+Alt+← / → mitad de pantalla · Ctrl+Alt+Enter maximizar · Ctrl+Alt+↓ centrar · Ctrl+Alt+↑ Mission Control · Ctrl+Alt+L Launchpad");
            add("Teclado y atajos", "Alt + Tab estilo Mac (una entrada por app)", () => cfg.MacAltTab, () => { cfg.MacAltTab = !cfg.MacAltTab; cfg.Save(); SetAltTab(cfg.MacAltTab && !gamingPaused); },
                "Opcional. Usa un gancho de teclado en su propio hilo; se quita por completo mientras juegas en pantalla completa. Si algun anti-cheat lo reporta, dejalo apagado.");

            add("Gaming y stream", "Modo Gaming / Render 0 % CPU (pantalla completa y sin bordes)", () => cfg.GamingMode, () => { cfg.GamingMode = !cfg.GamingMode; cfg.Save(); CheckFullscreen(); }, null);
            add("Gaming y stream", "Ocultar MacDock en OBS, TikTok Live y capturas", () => cfg.HideFromCapture, () => { cfg.HideFromCapture = !cfg.HideFromCapture; cfg.Save(); CaptureGuard.Enabled = cfg.HideFromCapture; CaptureGuard.ApplyAll(); },
                "Tu lo ves normal, pero el dock, la barra, los botones y los menus no salen en el stream ni en grabaciones. Ojo: tampoco salen en capturas de pantalla (Recortes / Win+Shift+S).");

            if (!DeviceProfile.IsDesktop)
            {
                add("Laptop", "Pantalla a 60 Hz con bateria", () => cfg.AutoRefresh, () => { cfg.AutoRefresh = !cfg.AutoRefresh; cfg.Save(); lastPower = (PowerLineStatus)(-1); ApplyRefresh(); }, null);
                add("Laptop", "App Nap: apps sin usar en modo eficiencia (con bateria)", () => cfg.AppNap, () => { cfg.AppNap = !cfg.AppNap; cfg.Save(); UpdateNap(); }, null);
            }

            add("Actualizaciones", "Buscar actualizaciones automaticamente (una vez al dia)", () => cfg.AutoUpdate, () => { cfg.AutoUpdate = !cfg.AutoUpdate; cfg.Save(); }, null);
            return L;
        }

        static bool IsOtherKeyPressed()
        {
            if ((GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0) return true;
            int[] ranges = { 0x08, 0x09, 0x0D, 0x0D, 0x10, 0x12, 0x1B, 0x1B, 0x20, 0x2E, 0x30, 0x5A, 0x60, 0x87, 0xBA, 0xC0, 0xDB, 0xDF };
            for (int r = 0; r < ranges.Length; r += 2)
                for (int vk = ranges[r]; vk <= ranges[r + 1]; vk++)
                    if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
            return false;
        }

        bool IsWindowsStartUncloaked()
        {
            string[] titles = { "Inicio", "Start", "Búsqueda", "Search" };
            foreach (var t in titles)
            {
                IntPtr h = N.FindWindow("Windows.UI.Core.CoreWindow", t);
                if (h != IntPtr.Zero && N.IsWindowVisible(h))
                {
                    int cloaked;
                    if (N.DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked == 0) return true;
                }
            }
            IntPtr cw = IntPtr.Zero;
            while ((cw = FindWindowEx(IntPtr.Zero, cw, "Windows.UI.Core.CoreWindow", null)) != IntPtr.Zero)
            {
                if (!N.IsWindowVisible(cw)) continue;
                int cloaked;
                if (N.DwmGetWindowAttribute(cw, 14, out cloaked, 4) != 0 || cloaked != 0) continue;
                uint pid; N.GetWindowThreadProcessId(cw, out pid);
                string p = N.ProcessPath(pid);
                if (!string.IsNullOrEmpty(p))
                {
                    string exe = Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
                    if (exe == "startmenuexperiencehost" || exe == "searchhost" || exe == "searchapp") return true;
                }
            }
            return false;
        }

        bool IsWindowsStartOrSearch(IntPtr h)
        {
            if (IsWindowsStartUncloaked()) return true;
            if (h == IntPtr.Zero || h == Handle) return false;
            string cls = N.ClassOf(h);
            if (cls != "Windows.UI.Core.CoreWindow" && cls != "XamlExplorerHostIslandWindow") return false;
            uint pid; N.GetWindowThreadProcessId(h, out pid);
            if (pid == 0 || pid == myPid) return false;
            string path = N.ProcessPath(pid);
            if (!string.IsNullOrEmpty(path))
            {
                string exe = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
                if (exe == "startmenuexperiencehost" || exe == "searchhost" || exe == "searchapp") return true;
            }
            string title = N.TitleOf(h);
            return title == "Inicio" || title == "Start" || title == "Búsqueda" || title == "Search";
        }

        void CheckInterceptStartMenu(IntPtr fg)
        {
            try
            {
                if (!cfg.MacStartMenu || (fullApp && cfg.GamingMode) || DateTime.Now <= allowNativeStartUntil) return;
                if (!IsWindowsStartOrSearch(fg)) return;
                // Enviar Escape real para cerrar el menu XAML de Windows 11
                N.PressKeys(0x1B);
                if ((DateTime.Now - lastStartInterceptAt).TotalMilliseconds < 320)
                {
                    if (Spotlight.Current != null && !Spotlight.Current.IsDisposed) Spotlight.Current.ForceForeground();
                    return;
                }
                lastStartInterceptAt = DateTime.Now;
                var delay = new System.Windows.Forms.Timer { Interval = 25 };
                delay.Tick += (s2, a2) =>
                {
                    delay.Stop(); delay.Dispose();
                    Spotlight.OpenFromWinKey(light, s, cfg.MultiMonitor ? Screen.FromPoint(Cursor.Position) : Screen.PrimaryScreen);
                };
                delay.Start();
            }
            catch { }
        }

        global::MacDock.MacButtons macBtns;
        void SetMacButtons(bool on)
        {
            if (on && macBtns == null) { macBtns = new global::MacDock.MacButtons(light); macBtns.Show(); }
            else if (!on && macBtns != null) { macBtns.Close(); macBtns.Dispose(); macBtns = null; }
        }

        // ---- clic derecho en el escritorio y Espacio en el Explorador (sin SetWindowsHookEx para evitar falsos positivos de antivirus) ----
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(N.POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, int flags);
        DateTime nativeUntil = DateTime.MinValue;

        void SetDesktopMenu(bool on) { }
        void SetKeyHook(bool on)
        {
            if (!on && spaceHotKeyOn) { try { UnregisterHotKey(Handle, 8); } catch { } spaceHotKeyOn = false; }
        }

        static bool IsDesktopAt(N.POINT p)
        {
            IntPtr h = WindowFromPoint(p);
            if (h == IntPtr.Zero) return false;
            IntPtr root = GetAncestor(h, 2);
            string rc = N.ClassOf(root), hc = N.ClassOf(h);
            return (rc == "Progman" || rc == "WorkerW") && (hc == "SHELLDLL_DefView" || hc == "SysListView32" || hc == "WorkerW" || hc == "Progman");
        }

        bool ShouldInterceptExplorerSpace()
        {
            if (!cfg.QuickLookExplorer) return false;
            if (QuickLook.IsOpenAndFocused()) return true;
            if (!fgIsExplorer) return false; // Cacheado desde EVENT_SYSTEM_FOREGROUND (evita GetForegroundWindow/GetClassName en cada tick)
            IntPtr fg = N.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            uint pid; uint tid = N.GetWindowThreadProcessId(fg, out pid);
            var gi = new GUITHREADINFO { cbSize = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            if (!GetGUIThreadInfo(tid, ref gi) || gi.hwndCaret != IntPtr.Zero) return false;
            string fc = gi.hwndFocus == IntPtr.Zero ? "" : N.ClassOf(gi.hwndFocus);
            return fc == "DirectUIHWND" || fc == "SysListView32";
        }

        void InputTick(object sender, EventArgs e)
        {
            try
            {
                if (fullApp && cfg.GamingMode)
                {
                    if (spaceHotKeyOn) { UnregisterHotKey(Handle, 8); spaceHotKeyOn = false; }
                    rmbWasDown = false; winWasDown = false;
                    return;
                }
                bool fastPollNeeded = false;
                if (cfg.MacStartMenu && DateTime.Now > allowNativeStartUntil)
                {
                    bool winDown = ((GetAsyncKeyState(0x5B) & 0x8000) != 0) || ((GetAsyncKeyState(0x5C) & 0x8000) != 0);
                    if (winDown || winWasDown || DateTime.Now <= winRecentUntil) fastPollNeeded = true;
                    if (winDown && !winWasDown)
                    {
                        winWasDown = true;
                        winComboUsed = IsOtherKeyPressed();
                        winDownAt = DateTime.Now;
                        winRecentUntil = DateTime.Now.AddMilliseconds(700);
                        N.keybd_event(0xFF, 0, 2, IntPtr.Zero); // Desarma SC_TASKLIST en win32k sin afectar Win+Tecla
                    }
                    else if (winDown && winWasDown)
                    {
                        if (!winComboUsed && IsOtherKeyPressed()) winComboUsed = true;
                        winRecentUntil = DateTime.Now.AddMilliseconds(700);
                    }
                    else if (!winDown && winWasDown)
                    {
                        winWasDown = false;
                        winRecentUntil = DateTime.Now.AddMilliseconds(700);
                        if (!winComboUsed && (DateTime.Now - winDownAt).TotalMilliseconds < 1200)
                        {
                            lastStartInterceptAt = DateTime.Now;
                            Spotlight.OpenFromWinKey(light, s, cfg.MultiMonitor ? Screen.FromPoint(Cursor.Position) : Screen.PrimaryScreen);
                        }
                    }
                    if (DateTime.Now <= winRecentUntil)
                        CheckInterceptStartMenu(N.GetForegroundWindow());
                }
                else winWasDown = false;
                bool wantSpace = ShouldInterceptExplorerSpace();
                if (wantSpace && !spaceHotKeyOn) { if (RegisterHotKey(Handle, 8, 0x4000, 0x20)) spaceHotKeyOn = true; }
                else if (!wantSpace && spaceHotKeyOn) { UnregisterHotKey(Handle, 8); spaceHotKeyOn = false; }

                if (cfg.DesktopMenu && !deskIconsCached && !menuOpen && DateTime.Now > nativeUntil)
                {
                    bool rmb = (GetAsyncKeyState(0x02) & 0x8000) != 0;
                    if (rmb || rmbWasDown) fastPollNeeded = true;
                    if (rmb && !rmbWasDown) { rmbWasDown = true; rmbDownPt = Cursor.Position; }
                    else if (!rmb && rmbWasDown)
                    {
                        rmbWasDown = false;
                        var pt = Cursor.Position;
                        bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                        if (!shift && Math.Abs(pt.X - rmbDownPt.X) < 8 && Math.Abs(pt.Y - rmbDownPt.Y) < 8 && IsDesktopAt(new N.POINT { x = pt.X, y = pt.Y }))
                            DesktopMenuAt(pt);
                    }
                }
                else rmbWasDown = false;

                // 40ms en reposo (-63% wakeups), 15ms solo mientras se presiona tecla Win o clic derecho
                int wantMs = fastPollNeeded ? 15 : 40;
                if (inputTimer.Interval != wantMs) inputTimer.Interval = wantMs;
            }
            catch { }
        }

        ShellMenu lastShellMenu;
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        static IntPtr DesktopView()
        {
            IntPtr dv = IntPtr.Zero, w = IntPtr.Zero;
            IntPtr pm = N.FindWindow("Progman", null);
            dv = FindWindowEx(pm, IntPtr.Zero, "SHELLDLL_DefView", null);
            while (dv == IntPtr.Zero && (w = FindWindowEx(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero) dv = FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null);
            return dv;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr p, IntPtr after, string cls, string title);

        void DesktopMenuAt(Point pt)
        {
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var m = NewMenu();
            // estilo Mac
            Add(m, "Nueva carpeta", () => { FileOps.NewFolder(desk); Finder.OpenOrFocus(light, s, desk); });
            Add(m, "Abrir el escritorio en Finder", () => Finder.OpenOrFocus(light, s, desk));
            Add(m, "Ver lo que hay en el escritorio (pila)", () => { if (stackItem != null) ToggleStack(stackItem); });
            Add(m, DesktopIcons.Visible ? "Ocultar iconos del escritorio" : "Mostrar iconos del escritorio", () => { DesktopIcons.Toggle(); deskIconsCached = DesktopIcons.Visible; });
            Add(m, "Cambiar fondo de pantalla...", () => Process.Start("ms-settings:personalization-background"));
            m.Items.Add(new ToolStripSeparator());
            // Ordenar por / Actualizar (los mismos comandos que usa el escritorio de Windows)
            var sort = new ToolStripMenuItem("Ordenar por");
            string[] names = { "Nombre", "Tamaño", "Tipo de elemento", "Fecha de modificación" };
            for (int i = 0; i < names.Length; i++) { int cmd = 0x7602 + i; var si = new ToolStripMenuItem(names[i]); si.Click += (o, e) => { IntPtr dv = DesktopView(); if (dv != IntPtr.Zero) SendMessage(dv, 0x111, new IntPtr(cmd), IntPtr.Zero); }; sort.DropDownItems.Add(si); }
            m.Items.Add(sort);
            Add(m, "Actualizar", () => { IntPtr dv = DesktopView(); if (dv != IntPtr.Zero) SendMessage(dv, 0x111, new IntPtr(0x7103), IntPtr.Zero); });
            m.Items.Add(new ToolStripSeparator());
            // todas las opciones reales de Windows (Pegar, Nuevo, Git, NVIDIA, Configuracion de pantalla, Personalizar...)
            if (lastShellMenu != null) { lastShellMenu.Dispose(); lastShellMenu = null; }
            var sm = new ShellMenu();
            if (sm.AppendTo(m.Items, Handle)) lastShellMenu = sm; else sm.Dispose();
            while (m.Items.Count > 0 && m.Items[m.Items.Count - 1] is ToolStripSeparator) m.Items.RemoveAt(m.Items.Count - 1);
            menuOpen = true;
            m.Closed += (o, e) => { menuOpen = false; };
            N.SetForegroundWindow(Handle);
            m.Show(pt);
        }

        void StopMacFeatures()
        {
            try { inputTimer.Stop(); } catch { }
            try { if (winRefreshTimer != null) { winRefreshTimer.Stop(); winRefreshTimer.Dispose(); winRefreshTimer = null; } } catch { }
            try { if (startHook != IntPtr.Zero) { UnhookWinEvent(startHook); startHook = IntPtr.Zero; } } catch { }
            try { if (trayGuardHook != IntPtr.Zero) { UnhookWinEvent(trayGuardHook); trayGuardHook = IntPtr.Zero; } } catch { }
            try { UnregisterHotKey(Handle, 7); } catch { }
            try { UnregisterHotKey(Handle, 9); } catch { }
            try { if (spaceHotKeyOn) UnregisterHotKey(Handle, 8); spaceHotKeyOn = false; } catch { }
            try { if (dlWatcher != null) dlWatcher.Dispose(); } catch { }
            try { SetMacButtons(false); } catch { }
            try { ClosePreview(); } catch { }
            try { if (dockLabelFont != null) { dockLabelFont.Dispose(); dockLabelFont = null; } } catch { }
        }

        void QuickLookExplorer(IntPtr explorerWnd)
        {
            try
            {
                var t = Type.GetTypeFromProgID("Shell.Application");
                dynamic sh = Activator.CreateInstance(t);
                foreach (dynamic w in sh.Windows())
                {
                    try
                    {
                        if (new IntPtr((long)w.HWND) != explorerWnd) continue;
                        dynamic items = w.Document.SelectedItems();
                        if (items.Count > 0) { string p = items.Item(0).Path; QuickLook.Toggle(p, light); }
                        break;
                    }
                    catch { }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // ---- aviso de descargas: rebote + numerito ----
        void WatchDownloads()
        {
            try
            {
                if (downloadsItem == null || !Directory.Exists(downloadsItem.Target)) return;
                dlWatcher = new FileSystemWatcher(downloadsItem.Target) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName };
                FileSystemEventHandler onNew = (o, e) => NewDownload(e.FullPath);
                dlWatcher.Created += onNew;
                dlWatcher.Renamed += (o, e) => NewDownload(e.FullPath);
                dlWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static bool IsTempDownload(string p)
        {
            string n = Path.GetFileName(p).ToLowerInvariant();
            return n.StartsWith("~") || n.StartsWith(".") || n.EndsWith(".crdownload") || n.EndsWith(".part") || n.EndsWith(".tmp") || n.EndsWith(".download") || n.EndsWith(".partial") || n == "desktop.ini";
        }

        void NewDownload(string path)
        {
            if (IsTempDownload(path)) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (downloadsItem == null) return;
                    downloadsItem.Badge++;
                    downloadsItem.LaunchAt = DateTime.Now;
                    StartAnim(); Render();
                }));
            }
            catch { }
        }

        void DrawBadge(Graphics g, RectangleF icon, int n)
        {
            string t = n > 99 ? "99+" : n.ToString();
            using (var f = new Font(UiFont.Semi, Math.Max(9f, icon.Width * 0.2f), FontStyle.Regular, GraphicsUnit.Pixel))
            {
                var sz = g.MeasureString(t, f);
                float h = sz.Height * 1.05f, w = Math.Max(h, sz.Width + h * 0.5f);
                var r = new RectangleF(icon.Right - w * 0.75f, icon.Top - h * 0.2f, w, h);
                using (var p = Round(r, h / 2)) using (var b = new SolidBrush(Color.FromArgb(255, 59, 48))) g.FillPath(b, p);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(t, f, Brushes.White, new RectangleF(r.X, r.Y + 0.5f, r.Width, r.Height), sf);
            }
        }

        static bool AllApps(string[] files)
        {
            return files.Length > 0 && files.All(f => { string x = Path.GetExtension(f).ToLowerInvariant(); return x == ".lnk" || x == ".exe" || x == ".url" || x == ".appref-ms"; });
        }

        // fija apps en el dock (copia el acceso directo a la carpeta del dock) en la posicion indicada
        void PinApps(string[] files, int at)
        {
            try
            {
                var order = pinned.Select(p => Path.GetFileName(p.Lnk)).ToList();
                foreach (var f in files)
                {
                    string dst;
                    if (f.StartsWith("shell:AppsFolder", StringComparison.OrdinalIgnoreCase))
                    {
                        string appName = f.Substring(f.LastIndexOf('\\') + 1);
                        string cleanName = string.Join("_", appName.Split(Path.GetInvalidFileNameChars()));
                        dst = Path.Combine(appsDir, cleanName + ".lnk");
                        Shell.CreateLnkArgs(dst, Path.Combine(Environment.SystemDirectory, "explorer.exe"), f);
                        order.Remove(Path.GetFileName(dst));
                        order.Insert(Math.Min(at, order.Count), Path.GetFileName(dst));
                        at++;
                        continue;
                    }
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (ext == ".exe") { try { var vi = FileVersionInfo.GetVersionInfo(f); if (!string.IsNullOrEmpty(vi.FileDescription) && vi.FileDescription.Length < 40) name = vi.FileDescription; } catch { } }
                    name = string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
                    dst = Path.Combine(appsDir, name + (ext == ".exe" ? ".lnk" : ext == ".lnk" ? ".lnk" : ext));
                    if (File.Exists(dst)) { order.Remove(Path.GetFileName(dst)); }
                    else if (ext == ".exe") Shell.CreateLnk(dst, f);
                    else File.Copy(f, dst, true);
                    order.Insert(Math.Min(at, order.Count), Path.GetFileName(dst)); at++;
                }
                File.WriteAllLines(orderFile, order);
                ScheduleReload();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // lo que fijes en la barra de tareas de Windows aparece solo en el dock
        FileSystemWatcher pinWatcher;
        void WatchTaskbarPins()
        {
            try
            {
                string tb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                if (!Directory.Exists(tb)) return;
                pinWatcher = new FileSystemWatcher(tb, "*.lnk") { IncludeSubdirectories = false };
                FileSystemEventHandler h = (o, e) =>
                {
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            string t, a; Shell.ReadLnk(e.FullPath, out t, out a);
                            bool exists = pinned.Any(p => string.Equals(Path.GetFileName(p.Lnk), Path.GetFileName(e.FullPath), StringComparison.OrdinalIgnoreCase)
                                                       || (t != "" && string.Equals(p.Target, t, StringComparison.OrdinalIgnoreCase) && p.Args == a));
                            if (!exists) PinApps(new[] { e.FullPath }, pinned.Count);
                        }));
                    }
                    catch { }
                };
                pinWatcher.Created += h;
                pinWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // ---- soltar archivos en el dock: Papelera = borrar, app = abrir con ella, carpeta = mover/copiar ----
        DockItem dropItem;

        static string[] DraggedFiles(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
            return e.Data.GetData(DataFormats.FileDrop) as string[];
        }

        DragDropEffects DropEffectFor(DockItem it, DragEventArgs e, string[] files)
        {
            if (files == null || files.Length == 0) return DragDropEffects.None;
            if (AllApps(files)) return DragDropEffects.Link;   // fijar apps en el dock
            if (it == null) return DragDropEffects.None;
            switch (it.Kind)
            {
                case Kind.Trash: return DragDropEffects.Move;
                case Kind.Downloads:
                case Kind.Stack:
                    if ((e.KeyState & 8) != 0) return DragDropEffects.Copy;
                    return string.Equals(Path.GetPathRoot(files[0]), Path.GetPathRoot(it.Target), StringComparison.OrdinalIgnoreCase) ? DragDropEffects.Move : DragDropEffects.Copy;
                case Kind.App: return (it.IsExplorer || (it.Target != "" && File.Exists(it.Target))) ? DragDropEffects.Link : DragDropEffects.None;
            }
            return DragDropEffects.None;
        }

        protected override void OnDragEnter(DragEventArgs e) { base.OnDragEnter(e); StartAnim(); OnDragOver(e); }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            var pt = PointToClient(new Point(e.X, e.Y));
            int i = HitIndex(pt.X);
            dropItem = i >= 0 ? all[i] : null;
            e.Effect = DropEffectFor(dropItem, e, DraggedFiles(e));
            StartAnim();
        }

        protected override void OnDragLeave(EventArgs e) { base.OnDragLeave(e); dropItem = null; }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            var files = DraggedFiles(e);
            var it = dropItem; dropItem = null;
            if (files != null && AllApps(files))
            {
                var pt0 = PointToClient(new Point(e.X, e.Y));
                int at = pinned.Count;
                for (int i = 0; i < pinned.Count; i++) if (pt0.X < pinned[i].X + pinned[i].W / 2) { at = i; break; }
                BeginInvoke(new Action(() => PinApps(files, at)));
                return;
            }
            if (files == null || it == null) return;
            Keys mods = (e.KeyState & 8) != 0 ? Keys.Control : Keys.None;
            BeginInvoke(new Action(() =>
            {
                try
                {
                    switch (it.Kind)
                    {
                        case Kind.Trash: FileOps.Recycle(Handle, files); SetTrashFull(N.RecycleBinFull(), true); break;
                        case Kind.Downloads:
                        case Kind.Stack: FileOps.Drop(Handle, files, it.Target, mods); break;
                        case Kind.App:
                            if (it.IsExplorer) { Finder.OpenOrFocus(light, s, Directory.Exists(files[0]) ? files[0] : Path.GetDirectoryName(files[0])); break; }
                            string args = string.Join(" ", files.Select(f => "\"" + f + "\"").ToArray());
                            if (!string.IsNullOrEmpty(it.Args)) args = it.Args + " " + args;
                            Process.Start(new ProcessStartInfo(it.Target, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(it.Target) });
                            it.LaunchAt = DateTime.Now; StartAnim();
                            break;
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
            }));
        }

        // Algunas apps (navegadores basados en Chromium) se maximizan a su manera y quedan debajo de la barra superior.
        // Si la ventana activa ocupa todo el ancho y empieza encima del area de trabajo, se ajusta al espacio correcto.
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out N.RECT r, int size);
        HashSet<string> fixedOnce = new HashSet<string>();
        void FixUnderMenuBar()
        {
            try
            {
                CheckFullscreen();   // nunca mover un juego o video a pantalla completa
                if (bar == null || fullApp) return;
                IntPtr h = N.GetForegroundWindow();
                if (h == IntPtr.Zero || N.IsIconic(h)) return;
                uint pid; N.GetWindowThreadProcessId(h, out pid);
                if (pid == myPid || FullscreenApp.IsIgnoredOverlayProcess(pid)) return;
                string cls = N.ClassOf(h);
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
                    cls == "Windows.UI.Core.CoreWindow" || cls == "XamlExplorerHostIslandWindow" || cls == "ScreenClippingWindow" ||
                    cls == "Xaml_WindowedPopupClass") return;
                int style = N.GetWindowLong(h, -16);
                // Exigir ventana normal con barra de titulo (WS_CAPTION) y borde redimensionable; nunca tocar overlays de captura ni ventanas sin bordes
                if ((style & 0x00C00000) != 0x00C00000 || (style & 0x00040000) == 0) return;
                N.RECT r; if (DwmGetWindowAttribute(h, 9, out r, 16) != 0) N.GetWindowRect(h, out r);   // borde visible real
                var scr = Screen.FromHandle(h); var wa = scr.WorkingArea; var b = scr.Bounds;
                if (N.IsZoomed(h)) return;   // las ventanas maximizadas por Windows ya respetan la barra
                // Solo ajustar si la ventana pertenece exclusivamente a este monitor (nunca cortar ventanas multi-monitor como capturas de pantalla)
                if (r.top >= wa.Top - 2 || Math.Abs(r.left - b.Left) > 12 || Math.Abs(r.right - b.Right) > 12) return;
                if ((r.bottom - r.top) > b.Height + 16) return;
                string key = h + "|" + r.top + "|" + r.bottom; if (fixedOnce.Contains(key)) return; fixedOnce.Add(key);
                N.SetWindowPos(h, IntPtr.Zero, wa.Left, wa.Top, wa.Width, wa.Height, 0x0004 | 0x0010);
            }
            catch { }
        }

        // Docker / WSL: su maquina virtual sigue gastando RAM y bateria aunque cierres la ventana de Docker.
        static bool DockerRunning()
        {
            foreach (var n in new[] { "vmmem", "vmmemWSL", "Docker Desktop", "com.docker.backend", "wslservice", "wsl" })
                if (Process.GetProcessesByName(n).Length > 0) return true;
            return false;
        }

        void StopDocker()
        {
            if (MessageBox.Show("Se cerrara Docker Desktop y se apagara WSL (sus contenedores se detienen).\n\nGuarda lo que tengas corriendo ahi. Continuar?",
                "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            var th = new Thread(() =>
            {
                try
                {
                    string docker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Docker\Docker\resources\bin\docker.exe");
                    if (File.Exists(docker))
                    {
                        var pd = Process.Start(new ProcessStartInfo(docker, "desktop stop") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized });
                        if (pd != null) pd.WaitForExit(35000);
                    }
                    string wsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
                    if (File.Exists(wsl))
                    {
                        var pw = Process.Start(new ProcessStartInfo(wsl, "--shutdown") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized });
                        if (pw != null) pw.WaitForExit(25000);
                    }
                    BeginInvoke(new Action(() => MessageBox.Show("Listo: Docker y WSL estan apagados. La RAM y la bateria que usaban ya quedaron libres.", "MacDock", MessageBoxButtons.OK, MessageBoxIcon.Information)));
                }
                catch (Exception ex) { Program.Log(ex); }
            });
            th.IsBackground = true; th.Start();
        }

        // Bandeja del sistema: abre los iconos en segundo plano justo debajo de la barra superior (cero parpadeo abajo y sin mostrar la barra de Windows).
        DateTime trayUntil = DateTime.MinValue;
        IntPtr trayOverflowHwnd = IntPtr.Zero;
        IntPtr cloakedTrayHwnd = IntPtr.Zero;
        IntPtr trayEventHook = IntPtr.Zero;
        StartWinEventProc trayEventProc;
        int savedTrayExStyle = 0;
        bool trayCloaked = false, trayOverflowSeen = false, trayOverflowClipped = false, trayFallbackSent = false;
        Point trayAnchorPt;
        Rectangle trayScreenRect;
        DateTime trayWatchStart = DateTime.MinValue, traySeenAt = DateTime.MinValue;
        System.Windows.Forms.Timer trayWatchTimer;

        static IntPtr FindTrayOverflow()
        {
            IntPtr h = N.FindWindow("TopLevelWindowForOverflowXamlIsland", null);
            if (h != IntPtr.Zero) return h;
            return N.FindWindow("NotifyIconOverflowWindow", null);
        }

        static bool IsOverflowVisible(IntPtr h)
        {
            if (h == IntPtr.Zero || !N.IsWindowVisible(h)) return false;
            int cloaked;
            if (N.DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
            N.RECT rc;
            if (!N.GetWindowRect(h, out rc)) return false;
            return (rc.right - rc.left) > 20 && (rc.bottom - rc.top) > 20;
        }

        void ClipOverflow(IntPtr ov, bool hide)
        {
            if (ov == IntPtr.Zero) return;
            try
            {
                if (hide)
                {
                    IntPtr rgn = N.CreateRectRgn(0, 0, 0, 0);
                    if (rgn != IntPtr.Zero)
                    {
                        if (N.SetWindowRgn(ov, rgn, false) == 0) N.DeleteObject(rgn);
                        else trayOverflowClipped = true;
                    }
                }
                else if (trayOverflowClipped)
                {
                    N.SetWindowRgn(ov, IntPtr.Zero, true);
                    trayOverflowClipped = false;
                }
            }
            catch { }
        }

        void CloakTaskbar(IntPtr tray)
        {
            if (tray == IntPtr.Zero) return;
            if (!trayCloaked)
            {
                savedTrayExStyle = N.GetWindowLong(tray, -20);
                N.SetWindowLong(tray, -20, savedTrayExStyle | 0x80000); // WS_EX_LAYERED
                cloakedTrayHwnd = tray;
                trayCloaked = true;
            }
            N.SetLayeredWindowAttributes(tray, 0, 0, 2); // LWA_ALPHA = 0 (100% invisible)
            foreach (var t in Trays()) if (t != tray && N.IsWindowVisible(t)) N.ShowWindow(t, 0);
        }

        void UnhookTrayEvent()
        {
            if (trayEventHook != IntPtr.Zero)
            {
                try { UnhookWinEvent(trayEventHook); } catch { }
                trayEventHook = IntPtr.Zero;
            }
        }

        void UncloakTaskbar(bool keepVisibleForRestore)
        {
            if (trayWatchTimer != null) trayWatchTimer.Stop();
            UnhookTrayEvent();
            if (trayOverflowClipped)
            {
                IntPtr ov = trayOverflowHwnd != IntPtr.Zero ? trayOverflowHwnd : FindTrayOverflow();
                ClipOverflow(ov, false);
            }
            trayOverflowHwnd = IntPtr.Zero;
            trayOverflowSeen = false;
            if (trayCloaked && cloakedTrayHwnd != IntPtr.Zero)
            {
                try
                {
                    if (!keepVisibleForRestore) N.ShowWindow(cloakedTrayHwnd, 0); // ocultar ANTES de restaurar opacidad (cero parpadeo)
                    N.SetLayeredWindowAttributes(cloakedTrayHwnd, 0, 255, 2);
                    N.SetWindowLong(cloakedTrayHwnd, -20, savedTrayExStyle);
                }
                catch { }
                trayCloaked = false;
                cloakedTrayHwnd = IntPtr.Zero;
            }
            if (!keepVisibleForRestore) trayUntil = DateTime.MinValue;
        }

        static bool TryInvokeChevronUia(IntPtr tray)
        {
            try
            {
                var root = System.Windows.Automation.AutomationElement.FromHandle(tray);
                if (root == null) return false;
                var cond = new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.ControlTypeProperty,
                    System.Windows.Automation.ControlType.Button);
                var btns = root.FindAll(System.Windows.Automation.TreeScope.Descendants, cond);
                if (btns == null) return false;
                foreach (System.Windows.Automation.AutomationElement btn in btns)
                {
                    string cls = "", aid = "", name = "";
                    try { cls = btn.Current.ClassName ?? ""; } catch { }
                    try { aid = btn.Current.AutomationId ?? ""; } catch { }
                    try { name = btn.Current.Name ?? ""; } catch { }
                    string low = (cls + " " + aid + " " + name).ToLowerInvariant();
                    if (cls.IndexOf("Chevron", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        low.Contains("iconos ocultos") || low.Contains("hidden icons") ||
                        low.Contains("desbordamiento") || low.Contains("overflow") || low.Contains("chevron"))
                    {
                        object pat;
                        if (btn.TryGetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern, out pat) && pat != null)
                        {
                            ((System.Windows.Automation.InvokePattern)pat).Invoke();
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        bool PositionOverflowAtTop(IntPtr ov, Point anchor, Rectangle scr)
        {
            N.RECT rc, ext;
            if (!N.GetWindowRect(ov, out rc)) return false;
            int w = rc.right - rc.left, h = rc.bottom - rc.top;
            if (w < 20 || h < 20) return false;
            int dT = 0;
            if (DwmGetWindowAttribute(ov, 9, out ext, 16) == 0 && ext.top >= rc.top && (ext.top - rc.top) < 32)
                dT = ext.top - rc.top;
            int x = Math.Max(scr.Left + 8, Math.Min(scr.Right - w - 8, anchor.X - w / 2));
            int y = Math.Max(scr.Top + 2, anchor.Y - dT);
            if (Math.Abs(rc.left - x) > 2 || Math.Abs(rc.top - y) > 2)
                N.SetWindowPos(ov, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0010); // SWP_NOSIZE | SWP_NOACTIVATE
            return true;
        }

        void OnTrayWinEvent(IntPtr hk, uint ev, IntPtr hwnd, int obj, int child, uint th, uint tm)
        {
            if (obj != 0 || hwnd == IntPtr.Zero || !trayCloaked) return;
            try
            {
                string cls = N.ClassOf(hwnd);
                if (cls != "TopLevelWindowForOverflowXamlIsland" && cls != "NotifyIconOverflowWindow") return;
                trayOverflowHwnd = hwnd;
                if (ev == 0x8003 || ev == 0x8001) { UncloakTaskbar(false); return; } // HIDE / DESTROY
                if (!trayOverflowSeen)
                {
                    // Ocultar con region 0x0 en el mismo microsegundo en que se crea/muestra y moverlo arriba ANTES de pintarlo
                    ClipOverflow(hwnd, true);
                    if (IsOverflowVisible(hwnd))
                    {
                        trayOverflowSeen = true;
                        traySeenAt = DateTime.Now;
                        PositionOverflowAtTop(hwnd, trayAnchorPt, trayScreenRect);
                    }
                }
                else
                {
                    PositionOverflowAtTop(hwnd, trayAnchorPt, trayScreenRect);
                }
            }
            catch { }
        }

        void ShowTray(Point anchor, Rectangle scr)
        {
            try
            {
                IntPtr existing = FindTrayOverflow();
                if (IsOverflowVisible(existing))
                {
                    N.PressKeys(0x1B); // Escape cierra limpiamente el popup de Windows
                    UncloakTaskbar(false);
                    return;
                }

                IntPtr tray = N.FindWindow("Shell_TrayWnd", null);
                if (tray == IntPtr.Zero) return;

                trayAnchorPt = anchor;
                trayScreenRect = scr;
                trayOverflowSeen = false;
                trayFallbackSent = false;
                trayOverflowHwnd = existing;
                trayWatchStart = DateTime.Now;
                traySeenAt = DateTime.MinValue;
                trayUntil = DateTime.Now.AddSeconds(15);

                // 1) Si el popup ya existe en memoria (99% de las veces), recortarlo a 0x0 ANTES de abrirlo para cero parpadeo abajo
                if (existing != IntPtr.Zero)
                    ClipOverflow(existing, true);

                // 2) Hook instantaneo (0 ms) para interceptar CREATE/SHOW/LOCATIONCHANGE del popup antes del primer frame
                UnhookTrayEvent();
                if (trayEventProc == null) trayEventProc = OnTrayWinEvent;
                trayEventHook = SetWinEventHook(0x8000, 0x800B, IntPtr.Zero, trayEventProc, 0, 0, 0);

                // 3) Mantener la barra de Windows 100% invisible (alpha=0) mientras Explorer abre el popup de iconos
                CloakTaskbar(tray);
                N.ShowWindow(tray, 4); // SW_SHOWNOACTIVATE (invisible porque alpha=0)

                // 4) Invocar el boton chevron directamente via UIAutomation (sin teclas ni robo de foco)
                IntPtr trayCopy = tray;
                ThreadPool.QueueUserWorkItem(_ => { TryInvokeChevronUia(trayCopy); });

                if (trayWatchTimer == null)
                {
                    trayWatchTimer = new System.Windows.Forms.Timer { Interval = 15 };
                    trayWatchTimer.Tick += (o, e) => TrayWatchTick();
                }
                trayWatchTimer.Start();
            }
            catch (Exception ex) { Program.Log(ex); UncloakTaskbar(false); }
        }

        void TrayWatchTick()
        {
            try
            {
                if (restored) { UncloakTaskbar(true); return; }
                if (trayCloaked && cloakedTrayHwnd != IntPtr.Zero)
                    N.SetLayeredWindowAttributes(cloakedTrayHwnd, 0, 0, 2);

                IntPtr ov = trayOverflowHwnd != IntPtr.Zero ? trayOverflowHwnd : FindTrayOverflow();
                bool vis = IsOverflowVisible(ov);

                if (!trayOverflowSeen)
                {
                    if (vis)
                    {
                        trayOverflowSeen = true;
                        trayOverflowHwnd = ov;
                        traySeenAt = DateTime.Now;
                        ClipOverflow(ov, true);
                        PositionOverflowAtTop(ov, trayAnchorPt, trayScreenRect);
                        trayUntil = DateTime.Now.AddSeconds(2);
                        return;
                    }
                    double elapsed = (DateTime.Now - trayWatchStart).TotalMilliseconds;
                    if (!trayFallbackSent && elapsed > 180)
                    {
                        trayFallbackSent = true;
                        IntPtr tray = N.FindWindow("Shell_TrayWnd", null);
                        if (tray != IntPtr.Zero)
                        {
                            CloakTaskbar(tray);
                            N.ShowWindow(tray, 4);
                            N.SetForegroundWindow(tray);
                            N.PressKeys(0x5B, 0x42); // Win + B (con la barra totalmente invisible)
                            var kt = new System.Windows.Forms.Timer { Interval = 130 };
                            kt.Tick += (s2, a2) => { kt.Stop(); kt.Dispose(); if (!trayOverflowSeen && trayCloaked) N.PressKeys(0x0D); };
                            kt.Start();
                        }
                    }
                    else if (elapsed > 1600)
                    {
                        UncloakTaskbar(false);
                    }
                }
                else
                {
                    if (!IsOverflowVisible(trayOverflowHwnd))
                    {
                        UncloakTaskbar(false);
                        return;
                    }
                    trayUntil = DateTime.Now.AddSeconds(2);
                    PositionOverflowAtTop(trayOverflowHwnd, trayAnchorPt, trayScreenRect);
                    // Revelar el popup una vez asentado arriba (~45ms) para que JAMAS parpadee abajo
                    if (trayOverflowClipped && (DateTime.Now - traySeenAt).TotalMilliseconds >= 45)
                    {
                        PositionOverflowAtTop(trayOverflowHwnd, trayAnchorPt, trayScreenRect);
                        ClipOverflow(trayOverflowHwnd, false);
                    }
                }
            }
            catch { UncloakTaskbar(false); }
        }

        // Boton sol/luna: cambia claro <-> oscuro al instante. Si estaba el modo automatico, se apaga (manda tu eleccion).
        void ToggleTheme()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", true))
                {
                    if (k == null) return;
                    int next = Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) == 1 ? 0 : 1;
                    k.SetValue("SystemUsesLightTheme", next, RegistryValueKind.DWord);
                    k.SetValue("AppsUseLightTheme", next, RegistryValueKind.DWord);
                }
                if (cfg.AutoTheme) { cfg.AutoTheme = false; cfg.Save(); }
                N.BroadcastSetting("ImmersiveColorSet");
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        MenuBar bar;
        Screen curScreen = Screen.PrimaryScreen;
        DockPreview previewPopup;
        DockItem previewItem;
        DateTime hoverSince = DateTime.MaxValue;
        int prevHoverIdx = -1;

        void SetMenuBar(bool on)
        {
            if (on && bar == null)
            {
                bar = new MenuBar(s, light, Screen.PrimaryScreen, false, cfg.MultiMonitor);
                bar.ShowPeripheralBattery = cfg.PeripheralBattery;
                bar.OpenPreferences = () => OpenPreferences();
                bar.ToggleTheme = ToggleTheme;
                bar.ShowTray = ShowTray;
                bar.ToggleDockHidden = ToggleManualDockHidden;
                bar.IsDockHidden = () => dockManualHidden;
                bar.TogglePeripheralBattery = () =>
                {
                    cfg.PeripheralBattery = !cfg.PeripheralBattery;
                    cfg.Save();
                    if (bar != null) bar.SetShowPeripheralBattery(cfg.PeripheralBattery);
                };
                bar.Show();
                bar.SetShowSystemStats(cfg.SystemStats);
            }
            else if (!on && bar != null)
            {
                bar.Close(); bar.Dispose(); bar = null;
            }
        }

        void ClosePreview()
        {
            previewItem = null;
            if (previewPopup != null && !previewPopup.IsDisposed) { try { previewPopup.Close(); previewPopup.Dispose(); } catch { } }
            previewPopup = null;
        }

        void UpdatePreview()
        {
            if (!cfg.WindowPreviews || dragging || menuOpen || stackPopup != null || hiddenFull)
            {
                ClosePreview();
                return;
            }
            DockItem hov = hoverIdx >= 0 && hoverIdx < all.Count ? all[hoverIdx] : null;
            if (hov != null && hov.Kind == Kind.App && hov.Running && hov.Windows.Count > 0)
            {
                if (previewItem == hov && previewPopup != null && !previewPopup.IsDisposed) return;
                if ((DateTime.Now - hoverSince).TotalMilliseconds >= 360)
                {
                    ClosePreview();
                    previewItem = hov;
                    var anchor = new Point(winX + (int)(hov.X + hov.W / 2), winY + (int)(SlidePx + BarTop - (cfg.Magnify ? Ic * (MaxMag - 1f) : 0) - 28 * s));
                    previewPopup = new DockPreview(s, light, hov, anchor, curScreen.Bounds, Focus, () => { RefreshRunning(); Render(); });
                    previewPopup.Show();
                }
            }
            else if (previewPopup != null && !previewPopup.IsDisposed)
            {
                if (!previewPopup.IsMouseInsideOrBridge(Cursor.Position)) ClosePreview();
            }
        }
        AppNap nap = new AppNap();
        HotCorners corners = new HotCorners();
        HashSet<string> windowExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime napAt = DateTime.MinValue;

        void UpdateNap()
        {
            try
            {
                if (DeviceProfile.IsDesktop) { if (nap.Count > 0) nap.WakeAll(); return; }
                bool battery = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
                if (!cfg.AppNap || !battery) { if (nap.Count > 0) nap.WakeAll(); return; }
                string fgExe = "";
                IntPtr fg = N.GetForegroundWindow();
                if (fg != IntPtr.Zero) { uint pid; N.GetWindowThreadProcessId(fg, out pid); fgExe = N.ProcessPath(pid); }
                nap.Update(windowExes, fgExe);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // Con bateria: pantalla a 60 Hz (ahorra mucha energia). Enchufado: la maxima (ej. 144 Hz).
        void ApplyRefresh()
        {
            try
            {
                if (DeviceProfile.IsDesktop) { if (loweredRefresh) RestoreRefresh(); return; }
                var pw = SystemInformation.PowerStatus.PowerLineStatus;
                if (pw == lastPower && Display.Current(Screen.PrimaryScreen.DeviceName) != 0) return;
                lastPower = pw;
                if (!cfg.AutoRefresh) { if (loweredRefresh) RestoreRefresh(); return; }
                string dev = Screen.PrimaryScreen.DeviceName;
                var rates = Display.Rates(dev);
                if (rates.Count < 2) return;
                int cur = Display.Current(dev);
                int target;
                if (pw == PowerLineStatus.Offline)
                {
                    target = rates.Contains(60) ? 60 : rates.Where(r => r >= 48).DefaultIfEmpty(rates[0]).Min();
                    if (!loweredRefresh) savedRate = cur;
                    if (cur != target && Display.Set(dev, target)) loweredRefresh = true;
                }
                else
                {
                    // Enchufado: volver a la frecuencia que TU tenias (antes se forzaba siempre la maxima, ignorando tu eleccion)
                    if (loweredRefresh) RestoreRefresh();
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void RestoreRefresh()
        {
            try
            {
                string dev = Screen.PrimaryScreen.DeviceName;
                var rates = Display.Rates(dev);
                int target = savedRate > 0 && rates.Contains(savedRate) ? savedRate : (rates.Count > 0 ? rates.Max() : 0);
                if (target > 0) Display.Set(dev, target);
                loweredRefresh = false;
            }
            catch { }
        }

        public DockForm()
        {
            Text = "MacDockWindow";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(0, 0, 1, 1);
            Directory.CreateDirectory(Program.DataDir);
            appsDir = Path.Combine(Program.DataDir, "Apps");
            orderFile = Path.Combine(Program.DataDir, "order.txt");
            cfg = new Config(Path.Combine(Program.DataDir, "config.ini"));
            appBarMsg = N.RegisterWindowMessage("MacDockAppBarMsg");
            taskbarCreatedMsg = N.RegisterWindowMessage("TaskbarCreated");
            fast = new VSyncTicker(this);
            fast.Tick += FastTick;
            slow.Interval = 1000; slow.Tick += SlowTick;
            edge.Interval = 120; edge.Tick += EdgeTick;
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x8000000 | 0x8; return cp; }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        // ---------- metrics ----------
        float Ic { get { return cfg.IconSize * s; } }
        float Gap { get { return 7 * s; } }
        float SepW { get { return 17 * s; } }
        float PadX { get { return 5 * s; } }
        float PadY { get { return 5 * s; } }
        float BarH { get { return Ic + PadY * 2 + 3 * s; } }
        float BottomM { get { return 5 * s; } }
        float MaxMag { get { return cfg.Magnify ? cfg.Magnification : 1f; } }
        float BarTop { get { return H - BottomM - BarH; } }
        float Slot(DockItem it) { return it.Kind == Kind.Separator ? SepW : Ic + Gap; }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try { s = N.GetDpiForWindow(Handle) / 96f; } catch { s = DeviceDpi / 96f; }
            if (s <= 0) s = 1f;
            ReadTheme();
            SystemEvents.UserPreferenceChanged += (o, a) => { ReadTheme(); Render(); if (bar != null) bar.SetTheme(light); };
            SystemEvents.DisplaySettingsChanged += (o, a) => BeginInvoke(new Action(() => { Relayout(); if (appBarOn) SetAppBarPos(); if (bar != null) bar.OnDisplayChanged(); }));
            BuildItems();
            SetupTaskbar();
            if (cfg.ReserveSpace) RegisterAppBar();
            RefreshRunning();
            Relayout();
            SetupWatcher();
            SetupTrashNotify();
            SystemEvents.PowerModeChanged += (o, a) => BeginInvoke(new Action(() => { lastPower = (PowerLineStatus)(-1); refreshCheckAt = DateTime.Now.AddSeconds(2); }));
            ApplyRefresh();
            if (cfg.MenuBar) SetMenuBar(true);
            InitMacFeatures();
            slow.Start();
            edge.Start();
            idleSince = DateTime.Now;
        }

        void ReadTheme()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    light = k != null && Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) == 1;
            }
            catch { light = false; }
        }

        // ---------- items ----------
        int IconPx { get { int need = (int)Math.Ceiling(Ic * Math.Max(1f, MaxMag)); return need <= 128 ? 128 : 256; } }

        Bitmap IconFor(string parsingName)
        {
            Bitmap b;
            if (iconCache.TryGetValue(parsingName, out b)) return b;
            b = Shell.GetIcon(parsingName, IconPx);
            iconCache[parsingName] = b;
            return b;
        }

        void BuildItems()
        {
            Directory.CreateDirectory(appsDir);
            bool first = !File.Exists(orderFile);
            if (first) ImportTaskbarPins();

            var order = File.Exists(orderFile) ? File.ReadAllLines(orderFile).ToList() : new List<string>();
            var files = Directory.GetFiles(appsDir, "*.lnk").ToList();
            files = files.OrderBy(f => { int i = order.IndexOf(Path.GetFileName(f)); return i < 0 ? 10000 : i; })
                         .ThenBy(f => Path.GetFileName(f)).ToList();

            // Liberar los iconos anteriores (antes solo se quitaban del diccionario: fuga de memoria en cada recarga)
            if (pinned.Count > 0) ClosePreview();
            foreach (var p in pinned)
            {
                p.DisposeScaled();
                Bitmap old;
                if (p.Lnk != null && iconCache.TryGetValue(p.Lnk, out old)) { iconCache.Remove(p.Lnk); if (old != null) old.Dispose(); }
            }
            pinned.Clear();
            foreach (var f in files)
            {
                var it = new DockItem { Kind = Kind.App, Lnk = f, Pinned = true, Name = Path.GetFileNameWithoutExtension(f) };
                Shell.ReadLnk(f, out it.Target, out it.Args);
                string n = it.Name.ToLowerInvariant();
                it.IsExplorer = it.Target.ToLowerInvariant().EndsWith("\\explorer.exe") ||
                                (it.Target == "" && (n.Contains("explorer") || n.Contains("explorador")));
                if (it.IsExplorer) it.Name = "Explorador de archivos";
                it.Icon = IconFor(f);
                pinned.Add(it);
            }
            if (first) SaveOrder();

            if (startItem == null)
            {
                startItem = new DockItem { Kind = Kind.Start, Name = "Inicio" };
                clockItem = new DockItem { Kind = Kind.Clock, Name = "Centro de control" };
                string dl = N.Downloads();
                downloadsItem = new DockItem { Kind = Kind.Downloads, Name = "Descargas", Target = dl, Icon = Shell.GetIcon(dl, IconPx) };
                trashFull = N.RecycleBinFull();
                trashItem = new DockItem { Kind = Kind.Trash, Name = "Papelera", Icon = TrashIcon() };
                sepItem = new DockItem { Kind = Kind.Separator };
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                stackItem = new DockItem { Kind = Kind.Stack, Name = "Escritorio", Target = desk, Icon = Shell.GetIcon(desk, IconPx) };
            }
            Compose();
        }

        Bitmap TrashIcon() { return Shell.GetIcon("::{645FF040-5081-101B-9F08-00AA002F954E}", IconPx); }

        // ---------- papelera por notificacion (sin sondeo de discos) ----------
        // Antes: SHQueryRecycleBin de TODOS los discos cada 3 s en el hilo de la interfaz (despertaba HDDs y se trababa con unidades de red).
        [StructLayout(LayoutKind.Sequential)] struct SHChangeNotifyEntry { public IntPtr pidl; [MarshalAs(UnmanagedType.Bool)] public bool fRecursive; }
        [DllImport("shell32.dll")] static extern uint SHChangeNotifyRegister(IntPtr hwnd, int fSources, int fEvents, int wMsg, int cEntries, ref SHChangeNotifyEntry e);
        [DllImport("shell32.dll")] static extern bool SHChangeNotifyDeregister(uint id);
        [DllImport("shell32.dll")] static extern int SHGetSpecialFolderLocation(IntPtr hwnd, int csidl, out IntPtr pidl);
        const int WM_TRASHCHANGED = 0x0400 + 0x2B7;
        uint rbNotifyId;
        System.Windows.Forms.Timer rbTimer;
        int trashChecking;

        void SetupTrashNotify()
        {
            try
            {
                IntPtr pidl;
                if (SHGetSpecialFolderLocation(IntPtr.Zero, 0x000A, out pidl) != 0 || pidl == IntPtr.Zero) return; // CSIDL_BITBUCKET
                var e = new SHChangeNotifyEntry { pidl = pidl, fRecursive = true };
                // SHCNRF_InterruptLevel | SHCNRF_ShellLevel, SHCNE_ALLEVENTS
                rbNotifyId = SHChangeNotifyRegister(Handle, 0x0001 | 0x0002, 0x7FFFFFFF, WM_TRASHCHANGED, 1, ref e);
                Marshal.FreeCoTaskMem(pidl);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void OnTrashChanged()
        {
            // Agrupar rafagas (borrar 500 archivos genera cientos de avisos): una sola revision 400 ms despues
            if (rbTimer == null)
            {
                rbTimer = new System.Windows.Forms.Timer { Interval = 400 };
                rbTimer.Tick += (o, e) => { rbTimer.Stop(); CheckTrashAsync(); };
            }
            rbTimer.Stop(); rbTimer.Start();
        }

        void CheckTrashAsync()
        {
            if (restored || gamingPaused) return;
            if (Interlocked.CompareExchange(ref trashChecking, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    bool tf = N.RecycleBinFull();
                    if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => SetTrashFull(tf, false)));
                }
                catch { }
                finally { Interlocked.Exchange(ref trashChecking, 0); }
            });
        }

        void SetTrashFull(bool tf, bool force)
        {
            if (tf == trashFull && !force) return;
            trashFull = tf;
            var nb = TrashIcon();
            if (nb != null)
            {
                var old = trashItem.Icon;
                trashItem.Icon = nb;
                trashItem.DisposeScaled();
                if (old != null && old != nb) old.Dispose(); // antes el icono anterior nunca se liberaba
            }
            Render();
        }

        void ImportTaskbarPins()
        {
            string src = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new List<string>();
            if (Directory.Exists(src))
            {
                var lnks = Directory.GetFiles(src, "*.lnk")
                    .OrderBy(f => { var n = Path.GetFileName(f).ToLowerInvariant(); return (n.Contains("explorer") || n.Contains("explorador")) ? 0 : 1; })
                    .ThenBy(f => f).ToList();
                foreach (var f in lnks)
                {
                    string t, a; Shell.ReadLnk(f, out t, out a);
                    string key = (t + "|" + a).ToLowerInvariant();
                    if (t != "" && !seen.Add(key)) continue;
                    try { File.Copy(f, Path.Combine(appsDir, Path.GetFileName(f)), true); names.Add(Path.GetFileName(f)); } catch { }
                }
            }
            try { File.WriteAllLines(orderFile, names); } catch { }
        }

        void SaveOrder()
        {
            try { File.WriteAllLines(orderFile, pinned.Select(p => Path.GetFileName(p.Lnk)).ToArray()); } catch { }
        }

        void Compose()
        {
            all = new List<DockItem>();
            all.Add(startItem);
            all.AddRange(pinned);
            all.AddRange(transient);
            all.Add(sepItem);
            all.Add(clockItem);
            all.Add(stackItem);
            all.Add(downloadsItem);
            all.Add(trashItem);
        }

        void SetupWatcher()
        {
            try
            {
                watcher = new FileSystemWatcher(appsDir, "*.lnk");
                watcher.IncludeSubdirectories = false;
                FileSystemEventHandler h = (o, e) => BeginInvoke(new Action(ScheduleReload));
                watcher.Created += h; watcher.Deleted += h; watcher.Changed += h;
                watcher.Renamed += (o, e) => BeginInvoke(new Action(ScheduleReload));
                watcher.EnableRaisingEvents = true;
            }
            catch { }
        }

        System.Windows.Forms.Timer reloadTimer;
        void ScheduleReload()
        {
            if (reloadTimer == null)
            {
                reloadTimer = new System.Windows.Forms.Timer { Interval = 600 };
                reloadTimer.Tick += (o, e) => { reloadTimer.Stop(); BuildItems(); RefreshRunning(); Relayout(); };
            }
            reloadTimer.Stop(); reloadTimer.Start();
        }

        // ---------- running windows ----------
        void RefreshRunning()
        {
            var wins = new List<KeyValuePair<IntPtr, string>>();
            var pidPath = new Dictionary<uint, string>();
            IntPtr me = Handle;
            N.EnumWindows((h, l) =>
            {
                if (h == me || !N.IsWindowVisible(h)) return true;
                uint wpid; N.GetWindowThreadProcessId(h, out wpid); if (wpid == myPid) return true;
                if (N.GetWindow(h, 4) != IntPtr.Zero) return true;
                int ex = N.GetWindowLong(h, -20);
                if ((ex & 0x80) != 0) return true;
                if (N.GetWindowTextLength(h) == 0) return true;
                int cloaked; N.DwmGetWindowAttribute(h, 14, out cloaked, 4);
                if (cloaked != 0) return true;
                uint pid; N.GetWindowThreadProcessId(h, out pid);
                string path;
                if (!pidPath.TryGetValue(pid, out path)) { path = N.ProcessPath(pid); pidPath[pid] = path; }
                string cls = N.ClassOf(h);
                if (path.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase) && cls != "CabinetWClass") return true;
                wins.Add(new KeyValuePair<IntPtr, string>(h, path));
                return true;
            }, IntPtr.Zero);

            windowExes = new HashSet<string>(wins.Select(w => w.Value).Where(v => v != ""), StringComparer.OrdinalIgnoreCase);
            var before = all.Select(i => i.Windows.Count).ToList();
            int beforeCount = all.Count;
            foreach (var p in pinned) p.Windows.Clear();
            foreach (var t in transient) t.Windows.Clear();
            var explorerItem = pinned.FirstOrDefault(p => p.IsExplorer); if (explorerItem != null && Finder.Current != null && !Finder.Current.IsDisposed && Finder.Current.Visible) explorerItem.Windows.Add(Finder.Current.Handle);

            foreach (var kv in wins)
            {
                string path = kv.Value;
                if (path == "") continue;
                if (path.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (explorerItem != null) explorerItem.Windows.Add(kv.Key);
                    continue;
                }
                if (path.EndsWith("\\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) continue;
                var it = pinned.FirstOrDefault(p => !p.IsExplorer && string.Equals(p.Target, path, StringComparison.OrdinalIgnoreCase));
                if (it == null)
                {
                    string fn = Path.GetFileName(path);
                    it = pinned.FirstOrDefault(p => !p.IsExplorer && p.Target != "" && string.Equals(Path.GetFileName(p.Target), fn, StringComparison.OrdinalIgnoreCase));
                }
                if (it == null)
                {
                    it = transient.FirstOrDefault(t => string.Equals(t.Target, path, StringComparison.OrdinalIgnoreCase));
                    if (it == null)
                    {
                        string name = Path.GetFileNameWithoutExtension(path);
                        try { var vi = FileVersionInfo.GetVersionInfo(path); if (!string.IsNullOrEmpty(vi.FileDescription)) name = vi.FileDescription; } catch { }
                        it = new DockItem { Kind = Kind.App, Target = path, Name = name, Icon = IconFor(path) };
                        transient.Add(it);
                    }
                }
                it.Windows.Add(kv.Key);
            }
            // Apps no fijadas que se cerraron: liberar su icono (antes quedaban en cache para siempre, ~256 KB por app)
            foreach (var t in transient)
            {
                if (t.Windows.Count != 0) continue;
                ClosePreview();
                t.DisposeScaled();
                Bitmap old;
                if (iconCache.TryGetValue(t.Target, out old)) { iconCache.Remove(t.Target); if (old != null) old.Dispose(); }
                t.Icon = null;
            }
            transient.RemoveAll(t => t.Windows.Count == 0);
            Compose();

            bool changed = all.Count != beforeCount;
            if (!changed) for (int i = 0; i < all.Count; i++) if ((all[i].Windows.Count > 0) != (before[i] > 0)) { changed = true; break; }
            if (changed) { if (all.Count != beforeCount) Relayout(); else Render(); }
        }

        // ---------- timers ----------
        void SlowTick(object sender, EventArgs e)
        {
            try
            {
                CheckFullscreen();
                // Modo Gaming / Render (0% CPU): cuando hay un juego o app en pantalla completa / sin bordes,
                // se suspende todo el escaneo de ventanas, iconos y procesos en segundo plano.
                if (fullApp && cfg.GamingMode)
                {
                    ClosePreview();
                    if (fast.Enabled) fast.Stop();
                    if (cfg.HideTaskbar && !trayCloaked && DateTime.Now >= trayUntil && cachedMainTray != IntPtr.Zero && N.IsWindowVisible(cachedMainTray))
                        HideTaskbarIfShown();
                    return;
                }
                slowTickCount++;
                deskIconsCached = DesktopIcons.Visible;
                HideTaskbarIfShown();
                if (DateTime.Now >= refreshCheckAt) { refreshCheckAt = DateTime.Now.AddSeconds(5); ApplyRefresh(); }
                if (DateTime.Now >= napAt) { napAt = DateTime.Now.AddSeconds(3); UpdateNap(); }
                if (DateTime.Now >= lookAt) { lookAt = DateTime.Now.AddSeconds(30); UpdateLook(); }
                FixUnderMenuBar();
                if (!hiddenFull && !fast.Enabled && mag > 0f && Cursor.Position != lastCursor) StartAnim();
                // RefreshRunning ya corre al instante por cambio de foco (SetWinEventHook); barrido de respaldo cada 3s
                if ((slowTickCount % 3) == 0) RefreshRunning();
                // Papelera: se actualiza por notificacion del Shell (SHChangeNotifyRegister). Respaldo cada 60 s en segundo plano.
                if ((slowTickCount % 60) == 0) CheckTrashAsync();
                string clk = DateTime.Now.ToString("HH:mm") + (DeviceProfile.IsDesktop ? "D" : SystemInformation.PowerStatus.BatteryLifePercent.ToString());
                if (clk != lastClock) { lastClock = clk; clockTileKey = null; if (!fast.Enabled) Render(); }
                // Un unico recorte de memoria tras el arranque (libera lo usado solo al iniciar).
                // Ya NO se recorta cada 5 min: eso forzaba fallos de pagina y un tiron al volver a pasar el mouse por el dock.
                if (!fast.Enabled && !startupTrimDone && slowTickCount >= 25)
                {
                    startupTrimDone = true;
                    N.SetProcessWorkingSetSize(N.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void StartAnim() { if (!fast.Enabled) { lastFrameAt = DateTime.MinValue; fast.Start(); } idleSince = DateTime.MaxValue; }

        // Suavizado independiente de los Hz: misma velocidad de animacion a 60, 144 o 240 Hz
        static float Ease(float perFrameAt60, double dtMs) { return (float)(1 - Math.Pow(1 - perFrameAt60, dtMs / 16.667)); }

        bool AnyBouncing()
        {
            foreach (var it in all) if (it.LaunchAt != DateTime.MinValue)
                {
                    if ((DateTime.Now - it.LaunchAt).TotalSeconds > 3 || it.Running) it.LaunchAt = DateTime.MinValue;
                    else return true;
                }
            return false;
        }

        void FastTick(object sender, EventArgs e)
        {
            if (hiddenFull) { ClosePreview(); fast.Stop(); return; }
            var nowT = DateTime.UtcNow;
            double dt = lastFrameAt == DateTime.MinValue ? 16.667 : (nowT - lastFrameAt).TotalMilliseconds;
            lastFrameAt = nowT;
            dt = Math.Max(2, Math.Min(50, dt));
            bool sliding = slide != slideTarget;
            if (sliding)
            {
                slide += (slideTarget - slide) * Ease(0.28f, dt);
                if (Math.Abs(slideTarget - slide) < 0.02f) slide = slideTarget;
                if (slide >= 1f && slideTarget >= 1f)
                {
                    hiddenFull = true; mag = 0f; hoverIdx = -1; ClosePreview(); fast.Stop();
                    N.ShowWindow(Handle, 0); idleSince = DateTime.Now; return;
                }
            }
            Point c = Cursor.Position;
            float mx = c.X - winX, my = c.Y - (winY + SlidePx);
            float left = all[0].X - PadX, right = all[all.Count - 1].X + all[all.Count - 1].W + PadX;
            float topZone = BarTop - (mag > 0.05f ? Ic * (MaxMag - 1f) : 0f);
            bool inside = mx >= left - 2 && mx <= right + 2 && my >= topZone && my <= H + 2;
            if (dragging) inside = true;
            float target = inside ? 1f : 0f;
            mag += (target - mag) * Ease(0.22f, dt);
            if (Math.Abs(target - mag) < 0.01f) mag = target;
            if (inside) lastMx = mx;
            hoverIdx = inside ? HitIndex(mx) : -1;
            if (hoverIdx != prevHoverIdx)
            {
                prevHoverIdx = hoverIdx;
                hoverSince = hoverIdx >= 0 ? DateTime.Now : DateTime.MaxValue;
                if (hoverIdx < 0 && previewPopup != null && !previewPopup.IsMouseInsideOrBridge(c)) ClosePreview();
            }
            UpdatePreview();
            bool bouncing = AnyBouncing();
            bool same = c == lastCursor && mag == lastMag && !bouncing && !dragging && !sliding;
            lastCursor = c; lastMag = mag;
            if (same)
            {
                stillMs += dt;
                if (stillMs > 650) { fast.Stop(); stillMs = 0; idleSince = DateTime.Now; }
                return;
            }
            stillMs = 0;
            DoLayout(lastMx, mag);
            Render();
            if (!inside && mag == 0f && !bouncing && !dragging && slide == slideTarget)
            {
                fast.Stop(); hoverIdx = -1; Render(); idleSince = DateTime.Now;
            }
        }

        // ---------- layout ----------
        void Relayout()
        {
            if (curScreen == null || !Screen.AllScreens.Any(sc => sc.DeviceName == curScreen.DeviceName)) curScreen = Screen.PrimaryScreen;
            Screen scr = cfg.MultiMonitor ? curScreen : Screen.PrimaryScreen;
            float restTotal = all.Sum(i => Slot(i));
            W = (int)Math.Min(scr.Bounds.Width, restTotal + PadX * 2 + Ic * (MaxMag - 1f) * 3f + 240 * s);
            H = (int)(BottomM + BarH + Ic * Math.Max(MaxMag - 1f, 0.6f) + 50 * s);
            winX = scr.Bounds.X + (scr.Bounds.Width - W) / 2;
            winY = scr.Bounds.Bottom - H;
            if (canvas != null && (canvas.Width != W || canvas.Height != H)) ReleaseDib();
            DoLayout(lastMx, mag);
            Render();
        }

        void DoLayout(float mx, float m)
        {
            float restTotal = 0; foreach (var it in all) restTotal += Slot(it);
            float restStart = (W - restTotal) / 2f;
            float cx = restStart;
            foreach (var it in all) { float sl = Slot(it); it.Cx = cx + sl / 2f; cx += sl; }
            float total = 0;
            float spread = Ic * 2.7f;
            foreach (var it in all)
            {
                it.Scale = 1f;
                if (m > 0 && it.Kind != Kind.Separator && MaxMag > 1f)
                {
                    float d = Math.Abs(mx - it.Cx) / spread;
                    if (d < 1f) it.Scale = 1f + (MaxMag - 1f) * m * (float)((Math.Cos(Math.PI * d) + 1) / 2);
                }
                it.W = Slot(it) + (it.Kind == Kind.Separator ? 0 : Ic * (it.Scale - 1f));
                total += it.W;
            }
            float t = restTotal > 0 ? Math.Max(0f, Math.Min(1f, (mx - restStart) / restTotal)) : 0.5f;
            float start = restStart - (total - restTotal) * t;
            float x = start;
            foreach (var it in all) { it.X = x; x += it.W; }
        }

        int HitIndex(float mx)
        {
            for (int i = 0; i < all.Count; i++)
                if (mx >= all[i].X && mx < all[i].X + all[i].W) return all[i].Kind == Kind.Separator ? -1 : i;
            return -1;
        }

        // ---------- rendering ----------
        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        float Bounce(DockItem it)
        {
            if (it.LaunchAt == DateTime.MinValue) return 0;
            double t = (DateTime.Now - it.LaunchAt).TotalSeconds;
            if (t > 3 || (it.Kind == Kind.Downloads && t > 0.6)) return 0;
            return (float)(Ic * 0.42 * Math.Abs(Math.Sin(t * Math.PI / 0.6)));
        }

        void Render()
        {
            if (W <= 0 || H <= 0 || all.Count == 0 || hiddenFull) return;
            if (canvas == null && !CreateDib()) return;
            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                // Los iconos ya llegan pre-escalados (Small/Large), asi que bilineal de alta calidad basta y cuesta mucho menos
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.CompositingQuality = CompositingQuality.HighQuality;

                float left = all[0].X - PadX, right = all[all.Count - 1].X + all[all.Count - 1].W + PadX;
                float top = BarTop, bottom = H - BottomM;
                using (var hit = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                    g.FillRectangle(hit, left, bottom - 1, right - left, H - bottom + 1);

                var bar = new RectangleF(left, top, right - left, bottom - top);
                using (var p = Round(bar, Ic * 0.36f))
                {
                    using (var b = new SolidBrush(light ? Color.FromArgb(178, 246, 246, 248) : Color.FromArgb(168, 28, 28, 32))) g.FillPath(b, p);
                    using (var pen = new Pen(light ? Color.FromArgb(46, 0, 0, 0) : Color.FromArgb(64, 255, 255, 255), Math.Max(1f, s * 0.8f))) g.DrawPath(pen, p);
                }

                DockItem hover = hoverIdx >= 0 && hoverIdx < all.Count ? all[hoverIdx] : null;
                float hoverTop = 0;
                foreach (var it in all)
                {
                    if (it.Kind == Kind.Separator)
                    {
                        using (var pen = new Pen(light ? Color.FromArgb(60, 0, 0, 0) : Color.FromArgb(70, 255, 255, 255), Math.Max(1f, s)))
                            g.DrawLine(pen, it.X + it.W / 2, top + PadY + 6 * s, it.X + it.W / 2, bottom - PadY - 4 * s);
                        continue;
                    }
                    float size = Ic * it.Scale;
                    float ix = it.X + (it.W - size) / 2f;
                    float iy = top + PadY + Ic - size - Bounce(it);
                    var r = new RectangleF(ix, iy, size, size);
                    Bitmap src = it.Kind == Kind.Start ? StartTile() : it.Kind == Kind.Clock ? ClockTile() : it.Icon;
                    if (src != null) DrawIcon(g, it, src, r);
                    else DrawPlaceholder(g, r, it.Name);
                    if (it == hover) hoverTop = iy; if (it.Badge > 0) DrawBadge(g, r, it.Badge);

                    if (it.Running)
                    {
                        float dr = 2f * s;
                        using (var b = new SolidBrush(light ? Color.FromArgb(200, 30, 30, 30) : Color.FromArgb(220, 255, 255, 255)))
                            g.FillEllipse(b, it.X + it.W / 2 - dr, bottom - PadY / 2f - dr - 0.5f * s, dr * 2, dr * 2);
                    }
                }

                if (hover != null && mag > 0.35f && !dragging)
                {
                    string label = hover.Name;
                    if (hover.Kind == Kind.Clock) label = DateTime.Now.ToString("dddd d 'de' MMMM, HH:mm");
                    if (dockLabelFont == null) dockLabelFont = new Font(UiFont.Reg, 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                    var font = dockLabelFont;
                    {
                        var ts = g.MeasureString(label, font);
                        float lw = ts.Width + 18 * s, lh = ts.Height + 8 * s;
                        float lx = hover.X + hover.W / 2 - lw / 2, ly = hoverTop - lh - 9 * s;
                        lx = Math.Max(2, Math.Min(W - lw - 2, lx)); ly = Math.Max(1, ly);
                        int a = (int)(255 * Math.Min(1f, (mag - 0.35f) / 0.4f));
                        using (var p = Round(new RectangleF(lx, ly, lw, lh), 6 * s))
                        {
                            using (var b = new SolidBrush(light ? Color.FromArgb(a * 235 / 255, 250, 250, 252) : Color.FromArgb(a * 235 / 255, 40, 40, 44))) g.FillPath(b, p);
                            using (var pen = new Pen(light ? Color.FromArgb(a / 5, 0, 0, 0) : Color.FromArgb(a / 4, 255, 255, 255), Math.Max(1f, s * 0.8f))) g.DrawPath(pen, p);
                        }
                        using (var b = new SolidBrush(light ? Color.FromArgb(a, 20, 20, 20) : Color.FromArgb(a, 240, 240, 242)))
                            g.DrawString(label, font, b, lx + 9 * s, ly + 4 * s);
                    }
                }
            }
            Push();
        }

        void DrawStart(Graphics g, RectangleF r)
        {
            using (var p = Round(r, r.Width * 0.225f))
            {
                using (var b = new LinearGradientBrush(r, Color.FromArgb(46, 52, 74), Color.FromArgb(24, 28, 42), 90f))
                    g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(75, 255, 255, 255), Math.Max(1f, s * 0.6f)))
                    g.DrawPath(pen, p);
            }
            // Icono estilo Launchpad de macOS (cuadricula 3x3 de mini-iconos redondeados coloridos)
            Color[] cols = {
                Color.FromArgb(10, 132, 255), Color.FromArgb(48, 209, 88), Color.FromArgb(255, 159, 10),
                Color.FromArgb(255, 55, 95),  Color.FromArgb(94, 92, 230), Color.FromArgb(100, 210, 255),
                Color.FromArgb(255, 214, 10), Color.FromArgb(255, 69, 58), Color.FromArgb(191, 90, 242)
            };
            float cell = r.Width * 0.165f, gap = r.Width * 0.055f;
            float total = cell * 3 + gap * 2;
            float ox = r.X + (r.Width - total) / 2f, oy = r.Y + (r.Height - total) / 2f;
            for (int i = 0; i < 9; i++)
            {
                float cx = ox + (i % 3) * (cell + gap), cy = oy + (i / 3) * (cell + gap);
                using (var cp = Round(new RectangleF(cx, cy, cell, cell), cell * 0.28f))
                using (var cb = new SolidBrush(cols[i]))
                    g.FillPath(cb, cp);
            }
        }

        void DrawClock(Graphics g, RectangleF r)
        {
            using (var p = Round(r, r.Width * 0.225f))
            {
                using (var b = new SolidBrush(Color.FromArgb(252, 252, 252))) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(40, 0, 0, 0), Math.Max(1f, s * 0.6f))) g.DrawPath(pen, p);
            }
            var now = DateTime.Now;
            var sf = CenterFormat;
            string[] dias = { "DOM", "LUN", "MAR", "MIÉ", "JUE", "VIE", "SÁB" };
            string day = dias[(int)now.DayOfWeek] + " " + now.Day;
            using (var f1 = new Font(UiFont.Semi, r.Width * 0.155f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var b1 = new SolidBrush(Color.FromArgb(255, 59, 48)))
                g.DrawString(day, f1, b1, new RectangleF(r.X, r.Y + r.Height * 0.08f, r.Width, r.Height * 0.22f), sf);
            using (var f2 = new Font(UiFont.Semi, r.Width * 0.27f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var b2 = new SolidBrush(Color.FromArgb(28, 28, 30)))
                g.DrawString(now.ToString("HH:mm"), f2, b2, new RectangleF(r.X, r.Y + r.Height * 0.3f, r.Width, r.Height * 0.36f), sf);

            var ps = SystemInformation.PowerStatus;
            float pct = ps.BatteryLifePercent;
            if (!DeviceProfile.IsDesktop && pct >= 0 && pct <= 1 && ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery)
            {
                float bw = r.Width * 0.24f, bh = r.Height * 0.11f;
                float bx = r.X + r.Width * 0.2f, by = r.Y + r.Height * 0.73f;
                using (var pen = new Pen(Color.FromArgb(140, 0, 0, 0), Math.Max(1f, r.Width * 0.018f)))
                using (var bp = Round(new RectangleF(bx, by, bw, bh), bh * 0.25f)) g.DrawPath(pen, bp);
                Color fill = pct <= 0.2f ? Color.FromArgb(255, 59, 48) : (ps.PowerLineStatus == PowerLineStatus.Online ? Color.FromArgb(52, 199, 89) : Color.FromArgb(60, 60, 64));
                using (var fb = new SolidBrush(fill)) g.FillRectangle(fb, bx + bw * 0.1f, by + bh * 0.22f, (bw * 0.8f) * pct, bh * 0.56f);
                using (var tb = new SolidBrush(Color.FromArgb(140, 0, 0, 0))) g.FillRectangle(tb, bx + bw, by + bh * 0.3f, bw * 0.07f, bh * 0.4f);
                using (var f3 = new Font(UiFont.Reg, r.Width * 0.13f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var b3 = new SolidBrush(Color.FromArgb(90, 90, 96)))
                    g.DrawString((int)Math.Round(pct * 100) + "%", f3, b3, bx + bw * 1.15f, by - r.Height * 0.035f);
            }
            else
            {
                using (var f3 = new Font(UiFont.Semi, r.Width * 0.125f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var b3 = new SolidBrush(Color.FromArgb(10, 122, 255)))
                    g.DrawString("CONTROL", f3, b3, new RectangleF(r.X, r.Y + r.Height * 0.69f, r.Width, r.Height * 0.22f), sf);
            }
        }

        static readonly StringFormat CenterFormat = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        void DrawPlaceholder(Graphics g, RectangleF r, string name)
        {
            using (var p = Round(r, r.Width * 0.225f))
            using (var b = new SolidBrush(Color.FromArgb(120, 120, 128))) g.FillPath(b, p);
            var sf = CenterFormat;
            using (var f = new Font(UiFont.Semi, r.Width * 0.42f, FontStyle.Regular, GraphicsUnit.Pixel))
                g.DrawString(name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?", f, Brushes.White, r, sf);
        }

        // ---------- superficie de dibujo persistente ----------
        // Antes: canvas.GetHbitmap() en cada frame creaba y copiaba un bitmap de 1-2 MB (~66 veces por segundo al pasar el mouse).
        // Ahora: una DIB de 32 bits premultiplicada se crea una sola vez (al cambiar de tamano) y GDI+ dibuja directo sobre sus bits.
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
        IntPtr dibMemDc, dibHbmp, dibOld;

        bool CreateDib()
        {
            ReleaseDib();
            var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)), biWidth = W, biHeight = -H, biPlanes = 1, biBitCount = 32 };
            IntPtr screenDc = N.GetDC(IntPtr.Zero);
            try
            {
                IntPtr bits;
                dibHbmp = CreateDIBSection(screenDc, ref bi, 0, out bits, IntPtr.Zero, 0);
                if (dibHbmp == IntPtr.Zero || bits == IntPtr.Zero) { dibHbmp = IntPtr.Zero; return false; }
                dibMemDc = N.CreateCompatibleDC(screenDc);
                dibOld = N.SelectObject(dibMemDc, dibHbmp);
                canvas = new Bitmap(W, H, W * 4, PixelFormat.Format32bppPArgb, bits);
                return true;
            }
            finally { N.ReleaseDC(IntPtr.Zero, screenDc); }
        }

        void ReleaseDib()
        {
            if (canvas != null) { canvas.Dispose(); canvas = null; }
            if (dibMemDc != IntPtr.Zero) { N.SelectObject(dibMemDc, dibOld); N.DeleteDC(dibMemDc); dibMemDc = IntPtr.Zero; }
            if (dibHbmp != IntPtr.Zero) { N.DeleteObject(dibHbmp); dibHbmp = IntPtr.Zero; }
        }

        void Push()
        {
            if (dibMemDc == IntPtr.Zero) return;
            IntPtr screenDc = N.GetDC(IntPtr.Zero);
            try
            {
                var size = new N.SIZE { cx = W, cy = H };
                var src = new N.POINT();
                var dst = new N.POINT { x = winX, y = winY + (int)SlidePx };
                var blend = new N.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                N.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, dibMemDc, ref src, 0, ref blend, 2);
            }
            finally { N.ReleaseDC(IntPtr.Zero, screenDc); }
        }

        // ---------- iconos pre-escalados ----------
        int SmallPx { get { return Math.Max(8, (int)Math.Round(Ic)); } }
        int LargePx { get { return Math.Max(SmallPx, (int)Math.Ceiling(Ic * Math.Max(1f, MaxMag))); } }

        static Bitmap ScaleBitmap(Bitmap src, int px)
        {
            var b = new Bitmap(px, px, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                using (var ia = new ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY); // sin bordes grises al escalar
                    g.DrawImage(src, new Rectangle(0, 0, px, px), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                }
            }
            return b;
        }

        void DrawIcon(Graphics g, DockItem it, Bitmap src, RectangleF r)
        {
            int sp = SmallPx, lp = LargePx;
            if (it.ScaledSrc != src || it.Small == null || it.Small.Width != sp || it.Large == null || it.Large.Width != lp)
            {
                it.DisposeScaled();
                it.Small = ScaleBitmap(src, sp);
                it.Large = lp == sp ? null : ScaleBitmap(src, lp);
                it.ScaledSrc = src;
            }
            if (Math.Abs(r.Width - sp) < 0.6f)
                g.DrawImage(it.Small, (int)Math.Round(r.X), (int)Math.Round(r.Y), sp, sp); // tamano exacto: copia directa
            else
                g.DrawImage(it.Large ?? it.Small, r);
        }

        // Inicio y Reloj se dibujan como un icono mas (una vez; el reloj solo cuando cambia la hora/bateria)
        Bitmap startTile, clockTile; string clockTileKey;
        Bitmap StartTile()
        {
            int px = LargePx;
            if (startTile == null || startTile.Width != px)
            {
                if (startTile != null) startTile.Dispose();
                startTile = new Bitmap(px, px, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(startTile)) { PrepTile(g); DrawStart(g, new RectangleF(0, 0, px, px)); }
            }
            return startTile;
        }

        Bitmap ClockTile()
        {
            int px = LargePx;
            string key = lastClock + "|" + px;
            if (clockTile == null || clockTileKey != key)
            {
                if (clockTile != null) clockTile.Dispose();
                clockTile = new Bitmap(px, px, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(clockTile)) { PrepTile(g); DrawClock(g, new RectangleF(0, 0, px, px)); }
                clockTileKey = key;
            }
            return clockTile;
        }

        static void PrepTile(Graphics g)
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.CompositingQuality = CompositingQuality.HighQuality;
        }

        // ---------- mouse ----------
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            StartAnim();
            if (pressItem != null && e.Button == MouseButtons.Left && pressItem.Pinned)
            {
                if (!dragging && (Math.Abs(e.X - pressPt.X) > 8 * s || Math.Abs(e.Y - pressPt.Y) > 8 * s)) dragging = true;
                if (dragging)
                {
                    int cur = pinned.IndexOf(pressItem);
                    int target = cur;
                    for (int i = 0; i < pinned.Count; i++)
                        if (e.X >= pinned[i].X && e.X < pinned[i].X + pinned[i].W) { target = i; break; }
                    if (target != cur && cur >= 0) { pinned.RemoveAt(cur); pinned.Insert(target, pressItem); Compose(); }
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            ClosePreview();
            int i = HitIndex(e.X);
            pressItem = i >= 0 ? all[i] : null;
            pressPt = e.Location;
            dragging = false;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            var item = pressItem; pressItem = null;
            if (dragging) { dragging = false; SaveOrder(); return; }
            int i = HitIndex(e.X);
            var it = i >= 0 ? all[i] : null;
            try
            {
                if (e.Button == MouseButtons.Left && it != null && it == item) Activate(it);
                else if (e.Button == MouseButtons.Right) ShowMenu(it);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void Launch(DockItem it)
        {
            if (it.IsExplorer && cfg.UseFinder && (Finder.Current == null || Finder.Current.IsDisposed))
            {
                Finder.OpenOrFocus(light, s);
                return;
            }
            try { N.keybd_event(0x12, 0, 2, IntPtr.Zero); N.SetForegroundWindow(Handle); } catch { }
            var psi = new ProcessStartInfo(it.Lnk ?? it.Target) { UseShellExecute = true };
            if (it.Lnk == null && it.Target != "") psi.WorkingDirectory = Path.GetDirectoryName(it.Target);
            Process.Start(psi);
            if (!it.IsExplorer) { it.LaunchAt = DateTime.Now; StartAnim(); }
        }

        void Activate(DockItem it)
        {
            ClosePreview();
            switch (it.Kind)
            {
                case Kind.Start:
                    if (cfg.MacStartMenu) Spotlight.Toggle(light, s, cfg.MultiMonitor ? curScreen : Screen.PrimaryScreen);
                    else { allowNativeStartUntil = DateTime.Now.AddSeconds(5); N.PressKeys(0x5B); }
                    return;
                case Kind.Clock:
                    var ccAnchor = new Point(winX + (int)(it.X + it.W / 2), winY + (int)(SlidePx + BarTop - 6 * s));
                    ControlCenter.Toggle(s, light, ccAnchor, curScreen.Bounds, false, ToggleTheme);
                    return;
                case Kind.Downloads: it.Badge = 0; Render(); ToggleStack(it); return;
                case Kind.Stack: ShowPrimaryDesktop(); return;
                case Kind.Trash: Process.Start("explorer.exe", "shell:RecycleBinFolder"); return;
            }
            RefreshRunning();
            var ws = it.Windows;
            if (ws.Count == 0) { if (it.IsExplorer && cfg.UseFinder) { Finder.OpenOrFocus(light, s); return; } Launch(it); return; }
            IntPtr fg = N.GetForegroundWindow();
            int idx = ws.IndexOf(fg);
            if (idx < 0) Focus(ws[0]);
            else if (ws.Count > 1) Focus(ws[(idx + 1) % ws.Count]);
            else N.ShowWindow(fg, 6);
        }

        // Muestra inmediatamente el Escritorio SOLO en el monitor principal (minimizando sus ventanas sin tocar los monitores secundarios).
        // Si se vuelve a hacer clic con el escritorio ya limpio, restaura esas mismas ventanas en su orden original.
        void ShowPrimaryDesktop()
        {
            try
            {
                if (stackPopup != null && !stackPopup.IsDisposed) { stackPopup.Close(); stackPopup = null; }
                string primaryDev = Screen.PrimaryScreen.DeviceName;
                var toMin = new List<IntPtr>();
                IntPtr me = Handle;

                N.EnumWindows((h, l) =>
                {
                    if (h == me || !N.IsWindowVisible(h) || N.IsIconic(h)) return true;
                    uint wpid; N.GetWindowThreadProcessId(h, out wpid);
                    if (wpid == myPid) return true;
                    if (N.GetWindow(h, 4) != IntPtr.Zero) return true; // ventana hija/owned
                    int ex = N.GetWindowLong(h, -20);
                    if ((ex & 0x80) != 0) return true; // ToolWindow
                    int cloaked;
                    if (N.DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                    string cls = N.ClassOf(h);
                    if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
                        cls == "Windows.UI.Core.CoreWindow" || cls == "XamlExplorerHostIslandWindow" ||
                        cls == "TopLevelWindowForOverflowXamlIsland" || cls == "#32768" || cls == "SysShadow" || cls == "ToolTips_class32")
                        return true;
                    if (N.GetWindowTextLength(h) == 0 && (N.GetWindowLong(h, -16) & 0x00C00000) == 0) return true;
                    var scr = Screen.FromHandle(h);
                    if (scr.DeviceName != primaryDev) return true;
                    toMin.Add(h);
                    return true;
                }, IntPtr.Zero);

                if (toMin.Count > 0)
                {
                    minimizedPrimaryWins = toMin;
                    for (int i = 0; i < toMin.Count; i++)
                        N.ShowWindowAsync(toMin[i], 6); // SW_MINIMIZE (asincrono: nunca se traba)
                    IntPtr desk = N.FindWindow("Progman", null);
                    if (desk != IntPtr.Zero) N.SetForegroundWindow(desk);
                }
                else if (minimizedPrimaryWins.Count > 0)
                {
                    IntPtr topWin = IntPtr.Zero;
                    for (int i = minimizedPrimaryWins.Count - 1; i >= 0; i--)
                    {
                        IntPtr h = minimizedPrimaryWins[i];
                        if (N.IsWindowVisible(h) && N.IsIconic(h))
                        {
                            N.ShowWindowAsync(h, 9); // SW_RESTORE
                            topWin = h;
                        }
                    }
                    minimizedPrimaryWins.Clear();
                    if (topWin != IntPtr.Zero) N.SetForegroundWindow(topWin);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void ToggleStack(DockItem it)
        {
            if (stackPopup != null && !stackPopup.IsDisposed)
            {
                bool same = stackKind == it.Kind;
                stackPopup.Close();
                if (same) return;
                stackClosedAt = DateTime.MinValue;
            }
            stackKind = it.Kind;
            // el clic que cierra el panel (al perder foco) no debe volver a abrirlo
            if ((DateTime.Now - stackClosedAt).TotalMilliseconds < 300 && closedKind == it.Kind) return;
            var anchor = new Point(winX + (int)(it.X + it.W / 2), winY + (int)(SlidePx + BarTop - 8 * s));
            stackPopup = it.Kind == Kind.Downloads
                ? new StackPopup(s, light, anchor, curScreen.Bounds, "Descargas", new[] { it.Target }, true)
                : new StackPopup(s, light, anchor, curScreen.Bounds);
            stackPopup.FormClosed += (o, e) => { stackClosedAt = DateTime.Now; closedKind = stackKind; stackPopup = null; };
            stackPopup.Show();
            N.SetForegroundWindow(stackPopup.Handle);
        }

        void Focus(IntPtr h)
        {
            try
            {
                if (Finder.Current != null && !Finder.Current.IsDisposed && Finder.Current.Handle == h)
                {
                    Finder.Current.ForceForeground();
                    return;
                }
                N.keybd_event(0x12, 0, 2, IntPtr.Zero);
                IntPtr fgWnd = N.GetForegroundWindow();
                uint myTid = N.GetCurrentThreadId();
                uint fgPid;
                uint fgTid = fgWnd != IntPtr.Zero ? N.GetWindowThreadProcessId(fgWnd, out fgPid) : 0;
                bool attached = false;
                if (fgTid != 0 && fgTid != myTid) attached = N.AttachThreadInput(fgTid, myTid, true);
                if (N.IsIconic(h)) N.ShowWindow(h, 9);
                N.BringWindowToTop(h);
                N.SetForegroundWindow(h);
                if (attached) N.AttachThreadInput(fgTid, myTid, false);
            }
            catch { }
        }

        // ---------- context menu ----------
        ContextMenuStrip NewMenu()
        {
            return MenuStyle.New(light);
        }

        void Add(ContextMenuStrip m, string text, Action a, bool bold = false)
        {
            var mi = new ToolStripMenuItem(text);
            if (bold) mi.Font = MenuStyle.MenuFontBold;
            mi.Click += (o, e) => { try { a(); } catch (Exception ex) { Program.Log(ex); } };
            m.Items.Add(mi);
        }

        void ShowMenu(DockItem it)
        {
            ClosePreview();
            var m = NewMenu();
            if (it != null && it.Kind == Kind.App)
            {
                foreach (var h in it.Windows.Take(10))
                {
                    var hh = h; string t = N.TitleOf(h); if (t.Length > 60) t = t.Substring(0, 57) + "...";
                    Add(m, t, () => Focus(hh));
                }
                if (it.Windows.Count > 0) m.Items.Add(new ToolStripSeparator());
                if ((it.Target + it.Name).IndexOf("docker", StringComparison.OrdinalIgnoreCase) >= 0 && DockerRunning())
                {
                    Add(m, "Apagar Docker y WSL (libera RAM y bateria)", () => StopDocker(), true);
                    m.Items.Add(new ToolStripSeparator());
                }
                Add(m, it.Running ? "Nueva ventana" : "Abrir", () => Launch(it), !it.Running);
                if (it.Pinned)
                    Add(m, "Quitar del dock", () => { try { File.Delete(it.Lnk); } catch { } });
                else if (it.Target != "")
                    Add(m, "Mantener en el dock", () =>
                    {
                        string name = string.Join("_", it.Name.Split(Path.GetInvalidFileNameChars()));
                        string lnk = Path.Combine(appsDir, name + ".lnk");
                        Shell.CreateLnk(lnk, it.Target);
                        var order = pinned.Select(p => Path.GetFileName(p.Lnk)).ToList(); order.Add(Path.GetFileName(lnk));
                        try { File.WriteAllLines(orderFile, order); } catch { }
                    });
                if (it.Running)
                {
                    m.Items.Add(new ToolStripSeparator());
                    Add(m, it.Windows.Count > 1 ? "Cerrar todas las ventanas" : "Cerrar", () => { foreach (var h in it.Windows) N.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero); });
                }
                m.Items.Add(new ToolStripSeparator());
            }
            else if (it != null && it.Kind == Kind.Trash)
            {
                Add(m, "Abrir", () => Activate(it), true);
                Add(m, "Vaciar papelera...", () => { N.SHEmptyRecycleBin(Handle, null, 0); });
                m.Items.Add(new ToolStripSeparator());
            }
            else if (it != null && it.Kind == Kind.Start)
            {
                Add(m, "Abrir Inicio y Búsqueda (estilo macOS)", () => Spotlight.Toggle(light, s, cfg.MultiMonitor ? curScreen : Screen.PrimaryScreen), true);
                Add(m, "Abrir Menú Inicio clásico de Windows", () => { allowNativeStartUntil = DateTime.Now.AddSeconds(5); N.PressKeys(0x5B); });
                Add(m, "Configuración de Windows", () => Process.Start("ms-settings:"));
                Add(m, "Administrador de tareas", () => Process.Start("taskmgr.exe"));
                m.Items.Add(new ToolStripSeparator());
            }
            else if (it != null && it.Kind == Kind.Clock)
            {
                Add(m, "Abrir Centro de Control (estilo macOS)", () => Activate(it), true);
                Add(m, "Panel rápido de Windows (Win + A)", () => N.PressKeys(0x5B, 0x41));
                Add(m, "Notificaciones y calendario", () => N.PressKeys(0x5B, 0x4E));
                Add(m, "Configuracion de Windows", () => Process.Start("ms-settings:"));
                m.Items.Add(new ToolStripSeparator());
            }
            else if (it != null && it.Kind == Kind.Stack)
            {
                Add(m, "Mostrar escritorio (solo monitor principal)", () => ShowPrimaryDesktop(), true);
                Add(m, "Mostrar escritorio (todos los monitores · Win + D)", () => N.PressKeys(0x5B, 0x44));
                Add(m, "Ver accesos del escritorio (pila)", () => ToggleStack(it));
                Add(m, DesktopIcons.Visible ? "Ocultar iconos del escritorio" : "Mostrar iconos del escritorio", () => { DesktopIcons.Toggle(); deskIconsCached = DesktopIcons.Visible; });
                Add(m, "Abrir en el Explorador", () => Process.Start("explorer.exe", "\"" + it.Target + "\""));
                m.Items.Add(new ToolStripSeparator());
            }
            else if (it != null && it.Kind == Kind.Downloads)
            {
                Add(m, "Ver descargas", () => ToggleStack(it), true);
                Add(m, "Abrir en el Explorador", () => Process.Start("explorer.exe", "\"" + it.Target + "\""));
                m.Items.Add(new ToolStripSeparator());
            }

            var opts = new ToolStripMenuItem("Opciones del dock");
            Action<string, bool, Action> addOpt = (text, chk, act) =>
            {
                var mi = new ToolStripMenuItem(text) { Checked = chk };
                mi.Click += (o, e) => { try { act(); } catch (Exception ex) { Program.Log(ex); } };
                opts.DropDownItems.Add(mi);
            };

            // Selector de modo PC de Escritorio vs Laptop
            var modeMenu = new ToolStripMenuItem("Modo de equipo (" + (DeviceProfile.IsDesktop ? "PC de Escritorio" : "Laptop") + ")");
            Action<string, int> addMode = (txt, md) =>
            {
                var mi = new ToolStripMenuItem(txt) { Checked = cfg.DeviceMode == md };
                mi.Click += (o, e) =>
                {
                    cfg.DeviceMode = md; cfg.Save();
                    ApplyRefresh(); UpdateNap();
                    if (bar != null) bar.Redraw(true);
                    Render();
                };
                modeMenu.DropDownItems.Add(mi);
            };
            addMode("Automático (Detecta si tiene batería)", 0);
            addMode("Forzar modo PC de Escritorio (Alto Rendimiento)", 1);
            addMode("Forzar modo Laptop (Batería y Eficiencia)", 2);
            opts.DropDownItems.Add(modeMenu);

            string lastSec = null;
            foreach (var o in BuildOptions())
            {
                if (lastSec != null && o.Section != lastSec) opts.DropDownItems.Add(new ToolStripSeparator());
                lastSec = o.Section;
                addOpt(o.Text, o.Get(), o.Toggle);
            }
            opts.DropDownItems.Add(new ToolStripSeparator());
            addOpt("Editar apps del dock (carpeta)", false, () => Process.Start("explorer.exe", "\"" + appsDir + "\""));
            addOpt("Importar de nuevo apps de la barra", false, () => { ImportTaskbarPins(); ScheduleReload(); });
            Add(m, "Abrir Finder", () => Finder.OpenOrFocus(light, s));
            Add(m, "Buscar con Spotlight (Alt + Espacio)", () => Spotlight.Toggle(light, s));
            Add(m, "Launchpad (Ctrl + Alt + L)", () => Launchpad.Toggle(s, light));
            Add(m, "Mission Control (Ctrl + Alt + ↑)", () => MissionControl.Toggle(s, light));
            if (DockerRunning()) Add(m, "Apagar Docker y WSL (libera RAM y bateria)", () => StopDocker());
            m.Items.Add(opts);
            Add(m, "Preferencias de MacDock…", () => OpenPreferences());
            if (Updater.Available != null) Add(m, "Actualizar a MacDock " + Updater.Available.ToString(3), InstallUpdate);
            Add(m, "Cerrar dock y volver a la barra de Windows", () => Close());

            menuOpen = true;
            m.Closed += (o, e) => { menuOpen = false; };
            N.SetForegroundWindow(Handle);
            m.Show(Cursor.Position);
        }

        // ---------- taskbar / appbar ----------
        IEnumerable<IntPtr> Trays()
        {
            var list = new List<IntPtr>();
            IntPtr main = N.FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) list.Add(main);
            N.EnumWindows((h, l) => { if (N.ClassOf(h) == "Shell_SecondaryTrayWnd") list.Add(h); return true; }, IntPtr.Zero);
            return list;
        }

        void SetupTaskbar()
        {
            if (!cfg.HideTaskbar) return;
            IntPtr mainTray = N.FindWindow("Shell_TrayWnd", null);
            if (mainTray != IntPtr.Zero)
            {
                var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
                abd.hWnd = mainTray;
                int state = (int)N.SHAppBarMessage(4, ref abd);
                if (!haveSavedState)
                {
                    // Si quedo guardado el estado original de una sesion anterior (cierre forzado), usar ese y no el actual
                    string st = null;
                    try { if (File.Exists(Program.TaskbarStateFile)) st = File.ReadAllText(Program.TaskbarStateFile).Trim(); } catch { }
                    if (st == "0" || st == "1") savedAutoHide = st == "1";
                    else
                    {
                        savedAutoHide = (state & 1) != 0;
                        try { File.WriteAllText(Program.TaskbarStateFile, savedAutoHide ? "1" : "0"); } catch { }
                    }
                    haveSavedState = true;
                }
                if ((state & 1) == 0) { abd.lParam = new IntPtr(state | 1); N.SHAppBarMessage(10, ref abd); }
            }
            StartWatchdog();
            HideTaskbarIfShown();
            EnsureFullWorkingArea();
        }

        bool watchdogStarted;
        void StartWatchdog()
        {
            if (watchdogStarted) return;
            watchdogStarted = true;
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--watchdog " + myPid) { UseShellExecute = false, CreateNoWindow = true });
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void HideTaskbarIfShown()
        {
            if (!cfg.HideTaskbar || trayCloaked) return;
            if (DateTime.Now < trayUntil) return;
            IntPtr fg = N.GetForegroundWindow();
            string fc = fg != IntPtr.Zero ? N.ClassOf(fg) : "";
            if (fc == "TopLevelWindowForOverflowXamlIsland" || fc == "NotifyIconOverflowWindow")
                return;
            bool anyHidden = false;
            IntPtr mainTray = N.FindWindow("Shell_TrayWnd", null);
            cachedMainTray = mainTray;
            if (mainTray != IntPtr.Zero)
            {
                uint ep; N.GetWindowThreadProcessId(mainTray, out ep);
                if (ep != 0 && ep != explorerTrayPid) InstallTaskbarGuard();
            }
            if (mainTray != IntPtr.Zero && N.IsWindowVisible(mainTray))
            {
                var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
                abd.hWnd = mainTray;
                int state = (int)N.SHAppBarMessage(4, ref abd);
                if ((state & 1) == 0) { abd.lParam = new IntPtr(state | 1); N.SHAppBarMessage(10, ref abd); }
            }
            foreach (var t in Trays())
            {
                if (N.IsWindowVisible(t))
                {
                    N.ShowWindow(t, 0);
                    anyHidden = true;
                }
            }
            IntPtr thumb = N.FindWindow("TaskListThumbnailWnd", null);
            if (thumb != IntPtr.Zero && N.IsWindowVisible(thumb)) N.ShowWindow(thumb, 0);
            if (anyHidden || NeedsWorkingAreaFix())
                EnsureFullWorkingArea();
        }

        bool NeedsWorkingAreaFix()
        {
            if (!cfg.HideTaskbar || cfg.ReserveSpace) return false;
            foreach (var scr in Screen.AllScreens)
            {
                if (scr.WorkingArea.Bottom < scr.Bounds.Bottom - 2) return true;
            }
            return false;
        }

        // Si al reiniciar explorer.exe Windows dejo reservados los 48px inferiores de la barra de tareas
        // (mostrando una franja del fondo de pantalla abajo), libera ese espacio en todos los monitores y reajusta las ventanas maximizadas.
        void EnsureFullWorkingArea()
        {
            if (!cfg.HideTaskbar || cfg.ReserveSpace) return;
            try
            {
                bool changed = false;
                foreach (var scr in Screen.AllScreens)
                {
                    var b = scr.Bounds;
                    var wa = scr.WorkingArea;
                    int wantTop = b.Top + (bar != null && (scr.Primary || cfg.MultiMonitor) ? bar.BarHeight : 0);
                    if (wa.Bottom < b.Bottom - 2 || Math.Abs(wa.Top - wantTop) > 4)
                    {
                        var rc = new N.RECT { left = b.Left, top = wantTop, right = b.Right, bottom = b.Bottom };
                        N.SpiRect(0x002F, 0, ref rc, 0); // SPI_SETWORKAREA
                        changed = true;
                    }
                }
                if (changed)
                {
                    if (bar != null) bar.ReRegister();
                    N.EnumWindows((h, l) =>
                    {
                        if (N.IsWindowVisible(h) && N.IsZoomed(h))
                        {
                            var scr = Screen.FromHandle(h);
                            var wa = scr.WorkingArea;
                            N.RECT wr;
                            if (N.GetWindowRect(h, out wr) && wr.bottom < scr.Bounds.Bottom - 16)
                            {
                                N.ShowWindow(h, 9); // SW_RESTORE
                                N.ShowWindow(h, 3); // SW_MAXIMIZE
                            }
                        }
                        return true;
                    }, IntPtr.Zero);
                }
            }
            catch { }
        }

        void RegisterAppBar()
        {
            if (appBarOn) return;
            var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
            abd.hWnd = Handle; abd.uCallbackMessage = appBarMsg;
            N.SHAppBarMessage(0, ref abd);
            appBarOn = true;
            SetAppBarPos();
        }

        void SetAppBarPos()
        {
            if (!appBarOn) return;
            var b = (cfg.MultiMonitor ? curScreen : Screen.PrimaryScreen).Bounds;
            var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
            abd.hWnd = Handle; abd.uEdge = 3;
            abd.rc.left = b.Left; abd.rc.right = b.Right; abd.rc.bottom = b.Bottom;
            abd.rc.top = b.Bottom - (int)Math.Ceiling(BottomM + BarH + 2 * s);
            N.SHAppBarMessage(2, ref abd);
            abd.rc.top = abd.rc.bottom - (int)Math.Ceiling(BottomM + BarH + 2 * s);
            N.SHAppBarMessage(3, ref abd);
        }

        void UnregisterAppBar()
        {
            if (!appBarOn) return;
            var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA)); abd.hWnd = Handle;
            N.SHAppBarMessage(1, ref abd);
            appBarOn = false;
        }

        void CheckFullscreen()
        {
            bool anyFull = FullscreenApp.AnyActive(Handle);
            if (bar != null) bar.CheckFullscreenState();
            fullApp = anyFull;

            bool wantGamingPause = anyFull && cfg.GamingMode;
            if (wantGamingPause == gamingPaused) return;
            gamingPaused = wantGamingPause;

            if (gamingPaused)
            {
                // Suspension total para videojuegos (0% CPU, 0 wakeups/seg, 0 interferencia DWM/MPO)
                peeking = false;
                ClosePreview();
                if (fast.Enabled) fast.Stop();
                if (inputTimer.Enabled) inputTimer.Stop();
                if (edge.Enabled) edge.Stop();
                if (spaceHotKeyOn) { try { UnregisterHotKey(Handle, 8); } catch { } spaceHotKeyOn = false; }
                rmbWasDown = false; winWasDown = false;
                slide = 1f; slideTarget = 1f; mag = 0f; hoverIdx = -1;
                if (!hiddenFull) { hiddenFull = true; N.ShowWindow(Handle, 0); }
                if (macBtns != null) macBtns.SetPaused(true);
                if (altTab != null) altTab.Stop(); // sin gancho de teclado mientras juegas
                slow.Interval = 2000;
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            }
            else
            {
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal; } catch { }
                slow.Interval = 1000;
                if (!restored)
                {
                    if (!inputTimer.Enabled) inputTimer.Start();
                    if (!edge.Enabled) edge.Start();
                    if (macBtns != null) macBtns.SetPaused(false);
                    if (bar != null && cfg.PeripheralBattery) bar.RefreshPeripherals(false);
                    CheckTrashAsync();
                    if (cfg.MacAltTab) SetAltTab(true);
                }
            }
        }

        float SlidePx { get { return slide * (BottomM + BarH + 8 * s); } }
        bool DockShown { get { return !hiddenFull && slideTarget == 0f; } }

        // Esconde el dock deslizandolo hacia abajo (como el "ocultar automaticamente" de Mac).
        void HideDock()
        {
            peeking = false;
            ClosePreview();
            if (hiddenFull || slideTarget == 1f) return;
            slideTarget = 1f; StartAnim();
        }

        void ShowDock()
        {
            if (cfg.HideTaskbar && !trayCloaked && DateTime.Now >= trayUntil)
                HideTaskbarIfShown();
            if (hiddenFull)
            {
                hiddenFull = false; slide = 1f;
                N.ShowWindow(Handle, 8);
            }
            // Asegurar siempre que el Dock quede en el plano superior (HWND_TOPMOST) sobre cualquier ventana o barra
            N.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            slideTarget = 0f;
            DoLayout(lastMx, mag);
            StartAnim();
        }

        // Una ventana (que no es el escritorio) toca la zona del dock.
        bool Covered()
        {
            IntPtr fg = N.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle || N.IsIconic(fg) || !N.IsWindowVisible(fg)) return false;
            string c = N.ClassOf(fg);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" ||
                c == "Windows.UI.Core.CoreWindow" || c == "XamlExplorerHostIslandWindow" || c == "#32768" ||
                c == "TopLevelWindowForOverflowXamlIsland" || c == "TaskListThumbnailWnd" || c == "TaskListOverlayWnd" ||
                c.StartsWith("WindowsForms10")) return false;
            uint pid; N.GetWindowThreadProcessId(fg, out pid);
            if (pid == myPid) return false;
            N.RECT r; N.GetWindowRect(fg, out r);
            float left = winX + all[0].X - PadX, right = winX + all[all.Count - 1].X + all[all.Count - 1].W + PadX;
            float top = winY + BarTop;
            return r.bottom > top && r.top < winY + H && r.right > left && r.left < right;
        }

        // Cada 120 ms: decide si el dock se ve, se esconde, cambia de monitor o se asoma al llevar el mouse al borde inferior.
        void EdgeTick(object sender, EventArgs e)
        {
            if (restored || gamingPaused || all.Count == 0) return;
            if (menuOpen || dragging || stackPopup != null) return;
            if (previewPopup != null && !previewPopup.IsDisposed)
            {
                if (previewPopup.IsMouseInsideOrBridge(Cursor.Position)) return;
                if (hoverIdx < 0) ClosePreview();
            }
            if (dockManualHidden) { edgeSince = DateTime.MaxValue; HideDock(); return; }

            // Guardia rapida: si Windows re-mostro su barra de tareas (ej. por notificacion o borde inferior), ocultarla al instante
            if (cfg.HideTaskbar && !trayCloaked && DateTime.Now >= trayUntil && cachedMainTray != IntPtr.Zero && N.IsWindowVisible(cachedMainTray))
                HideTaskbarIfShown();

            // Re-verificar si cambio el titulo de pestana a Google Meet / Zoom / Teams cada ~1s (en vez de cada 120ms)
            edgeTickCount++;
            if ((edgeTickCount % 8) == 0)
            {
                IntPtr fgNow = N.GetForegroundWindow();
                if (fgNow != IntPtr.Zero && fgNow != Handle)
                    fgIsMeeting = IsVideoCallWindow(fgNow);
            }

            Point c = Cursor.Position;
            var mouseScr = Screen.FromPoint(c);
            if (cfg.MultiMonitor && Screen.AllScreens.Length > 1 && mouseScr.DeviceName != curScreen.DeviceName)
            {
                var mb = mouseScr.Bounds;
                if (c.Y >= mb.Bottom - 2 && c.X >= mb.Left + mb.Width * 0.15f && c.X <= mb.Right - mb.Width * 0.15f &&
                    !(cfg.AutoHideInMeetings && fgIsMeeting) && !FullscreenApp.Active(Handle, mouseScr))
                {
                    curScreen = mouseScr;
                    Relayout();
                    if (appBarOn) SetAppBarPos();
                    peeking = true; leaveSince = DateTime.MaxValue;
                    ShowDock();
                    return;
                }
            }

            if (cfg.HotCorners && !fullApp) corners.Tick(cfg.MultiMonitor ? mouseScr : Screen.PrimaryScreen, bar != null);
            bool curFull = FullscreenApp.Active(Handle, cfg.MultiMonitor ? curScreen : Screen.PrimaryScreen);
            if (curFull != fullApp && bar != null) bar.CheckFullscreenState();
            if (curFull) { edgeSince = DateTime.MaxValue; HideDock(); return; }

            bool inMeeting = cfg.AutoHideInMeetings && fgIsMeeting && !cfg.ReserveSpace;
            bool hide = inMeeting || (cfg.AutoHide && !cfg.ReserveSpace && Covered());
            var b = (cfg.MultiMonitor ? curScreen : Screen.PrimaryScreen).Bounds;
            bool inX = c.X >= winX && c.X <= winX + W;
            float zoneTop = winY + BarTop - (mag > 0.05f ? Ic * (MaxMag - 1f) : 0f) - 10 * s;
            bool overZone = inX && c.Y >= zoneTop && c.Y <= b.Bottom + 4;

            if (!hide)
            {
                peeking = false;
                edgeSince = DateTime.MaxValue;
                if (!DockShown) ShowDock();
                return;
            }
            if (!DockShown)
            {
                // Retardo inteligente estilo macOS al tocar el ultimo pixel inferior (90ms normal, 450ms en Google Meet/Zoom/Teams)
                // para que bajar el mouse a dar clic en Silenciar/Camara/Colgar no levante el Dock por accidente, pero responda agil en uso normal.
                if (inX && c.Y >= b.Bottom - 2)
                {
                    if (edgeSince == DateTime.MaxValue) edgeSince = DateTime.Now;
                    int dwellMs = inMeeting ? 450 : 90;
                    if ((DateTime.Now - edgeSince).TotalMilliseconds >= dwellMs)
                    {
                        edgeSince = DateTime.MaxValue;
                        peeking = true;
                        leaveSince = DateTime.MaxValue;
                        ShowDock();
                    }
                }
                else
                {
                    edgeSince = DateTime.MaxValue;
                }
                return;
            }
            edgeSince = DateTime.MaxValue;
            if (overZone) { peeking = true; leaveSince = DateTime.MaxValue; return; }
            if (leaveSince == DateTime.MaxValue) { leaveSince = DateTime.Now; return; }
            int hideDelay = inMeeting ? 150 : (peeking ? 420 : 0);
            if ((DateTime.Now - leaveSince).TotalMilliseconds > hideDelay) { leaveSince = DateTime.MaxValue; HideDock(); }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 7) { Spotlight.Toggle(light, s); return; }
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 9) { ToggleManualDockHidden(); return; }
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 8)
            {
                if (QuickLook.IsOpenAndFocused()) QuickLook.Toggle(null, light);
                else QuickLookExplorer(N.GetForegroundWindow());
                return;
            }
            if (m.Msg == WM_TRASHCHANGED) { OnTrashChanged(); return; }
            if (m.Msg == 0x0312 && m.WParam.ToInt32() >= 20 && m.WParam.ToInt32() <= 25) { OnShortcut(m.WParam.ToInt32()); return; }
            if (msgPrefs != 0 && m.Msg == msgPrefs) { OpenPreferences(); return; }
            if (msgFinder != 0 && m.Msg == msgFinder) { Finder.OpenOrFocus(light, s); return; }
            if (msgSpot != 0 && m.Msg == msgSpot) { Spotlight.Toggle(light, s); return; }
            if (m.Msg == appBarMsg && appBarMsg != 0)
            {
                if (m.WParam.ToInt32() == 1) SetAppBarPos();
            }
            else if (m.Msg == taskbarCreatedMsg && taskbarCreatedMsg != 0)
            {
                BeginInvoke(new Action(() =>
                {
                    SetupTaskbar();
                    InstallTaskbarGuard();
                    if (appBarOn) { appBarOn = false; RegisterAppBar(); }
                    if (bar != null) bar.ReRegister();
                    foreach (int delay in new[] { 700, 1800, 3200 })
                    {
                        var t = new System.Windows.Forms.Timer { Interval = delay };
                        t.Tick += (s2, a2) => { t.Stop(); t.Dispose(); if (!restored) { SetupTaskbar(); if (bar != null) bar.ReRegister(); } };
                        t.Start();
                    }
                }));
            }
            else if (m.Msg == 0x0011 || m.Msg == 0x0016)
            {
                SafeRestore();
            }
            base.WndProc(ref m);
        }

        public void SafeRestore()
        {
            if (restored) return;
            restored = true;
            try { slow.Stop(); fast.Stop(); fast.Dispose(); edge.Stop(); } catch { }
            try { if (altTab != null) altTab.Stop(); } catch { }
            try { if (updateTimer != null) updateTimer.Stop(); } catch { }
            try { UncloakTaskbar(true); } catch { }
            if (loweredRefresh) RestoreRefresh();
            try { nap.WakeAll(); } catch { }
            try { StopMacFeatures(); } catch { }
            try { if (bar != null) { bar.Close(); bar = null; } } catch { }
            try { UnregisterAppBar(); } catch { }
            try
            {
                if (haveSavedState && !savedAutoHide)
                {
                    var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
                    abd.hWnd = N.FindWindow("Shell_TrayWnd", null);
                    int state = (int)N.SHAppBarMessage(4, ref abd);
                    abd.lParam = new IntPtr(state & ~1); N.SHAppBarMessage(10, ref abd);
                }
            }
            catch { }
            try { foreach (var t in Trays()) N.ShowWindow(t, 5); } catch { }
            try { if (File.Exists(Program.TaskbarStateFile)) File.Delete(Program.TaskbarStateFile); } catch { }
            try { if (rbNotifyId != 0) { SHChangeNotifyDeregister(rbNotifyId); rbNotifyId = 0; } } catch { }
            try { if (rbTimer != null) rbTimer.Stop(); } catch { }
            try { ReleaseDib(); } catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SafeRestore();
            base.OnFormClosing(e);
        }
    }

    // Vista previa en miniatura en vivo (DWM) al pasar el mouse por una app abierta en el Dock.
    class DockPreview : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        struct DWM_THUMBNAIL_PROPERTIES
        {
            public int dwFlags;
            public N.RECT rcDestination;
            public N.RECT rcSource;
            public byte opacity;
            [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
            [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
        }

        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out N.SIZE size);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES props);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

        class WinSlot
        {
            public IntPtr Hwnd;
            public IntPtr Thumb;
            public string Title;
            public Rectangle CardRect;
            public Rectangle CloseRect;
            public bool FallbackIcon;
        }

        float s; bool light;
        DockItem item;
        List<WinSlot> slots = new List<WinSlot>();
        int hoverIdx = -1; bool hoverClose = false;
        Action<IntPtr> onFocus;
        Action onChanged;

        public DockPreview(float scale, bool lightTheme, DockItem dockItem, Point anchorBottomCenter, Rectangle screen, Action<IntPtr> focusAction, Action changedAction)
        {
            s = scale; light = lightTheme; item = dockItem; onFocus = focusAction; onChanged = changedAction;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.Manual; DoubleBuffered = true;
            BackColor = light ? Color.FromArgb(244, 244, 248) : Color.FromArgb(34, 34, 40);

            var wins = item.Windows.Where(win => N.IsWindowVisible(win)).Take(4).ToList();
            if (wins.Count == 0) wins = item.Windows.Take(4).ToList();
            int cardW = (int)(192 * s), cardH = (int)(136 * s), pad = (int)(10 * s), gap = (int)(8 * s);
            int n = Math.Max(1, wins.Count);
            int w = pad * 2 + n * cardW + (n - 1) * gap;
            int h = pad * 2 + cardH;

            for (int i = 0; i < wins.Count; i++)
            {
                int cx = pad + i * (cardW + gap);
                var cr = new Rectangle(cx, pad, cardW, cardH);
                string t = N.TitleOf(wins[i]);
                if (string.IsNullOrEmpty(t)) t = item.Name;
                slots.Add(new WinSlot
                {
                    Hwnd = wins[i],
                    Title = t,
                    CardRect = cr,
                    CloseRect = new Rectangle(cr.Right - (int)(24 * s), cr.Top + (int)(5 * s), (int)(18 * s), (int)(18 * s))
                });
            }

            int x = Math.Max(screen.Left + 8, Math.Min(screen.Right - w - 8, anchorBottomCenter.X - w / 2));
            int y = Math.Max(screen.Top + 8, anchorBottomCenter.Y - h);
            Bounds = new Rectangle(x, y, w, h);
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x8000000; cp.ClassStyle |= 0x20000; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        public bool IsMouseInsideOrBridge(Point screenPt)
        {
            if (IsDisposed) return false;
            var r = Bounds;
            r.Inflate((int)(12 * s), (int)(36 * s));
            return r.Contains(screenPt);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            CaptureGuard.Apply(Handle); // ocultar en OBS/TikTok Live si esta activado
            try
            {
                int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4);
                int dark = light ? 0 : 1; DwmSetWindowAttribute(Handle, 20, ref dark, 4);
                int border = light ? 0x00CFCFD6 : 0x00484852; DwmSetWindowAttribute(Handle, 34, ref border, 4);
            }
            catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RegisterThumbnails();
        }

        void RegisterThumbnails()
        {
            foreach (var sl in slots)
            {
                IntPtr th;
                if (DwmRegisterThumbnail(Handle, sl.Hwnd, out th) == 0 && th != IntPtr.Zero)
                {
                    sl.Thumb = th;
                    N.SIZE srcSz;
                    if (DwmQueryThumbnailSourceSize(th, out srcSz) == 0 && srcSz.cx > 20 && srcSz.cy > 20)
                    {
                        var box = new Rectangle(sl.CardRect.X + (int)(8 * s), sl.CardRect.Y + (int)(26 * s), sl.CardRect.Width - (int)(16 * s), sl.CardRect.Height - (int)(34 * s));
                        float k = Math.Min((float)box.Width / srcSz.cx, (float)box.Height / srcSz.cy);
                        int tw = Math.Max(1, (int)(srcSz.cx * k)), thH = Math.Max(1, (int)(srcSz.cy * k));
                        int tx = box.X + (box.Width - tw) / 2, ty = box.Y + (box.Height - thH) / 2;
                        var pr = new DWM_THUMBNAIL_PROPERTIES
                        {
                            dwFlags = 0x1 | 0x4 | 0x8, // DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY | DWM_TNP_VISIBLE
                            rcDestination = new N.RECT { left = tx, top = ty, right = tx + tw, bottom = ty + thH },
                            opacity = 255,
                            fVisible = true,
                            fSourceClientAreaOnly = false
                        };
                        DwmUpdateThumbnailProperties(th, ref pr);
                    }
                    else sl.FallbackIcon = true;
                }
                else sl.FallbackIcon = true;
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            Color fg = light ? Color.FromArgb(24, 24, 28) : Color.FromArgb(238, 238, 244);
            Color hovBg = light ? Color.FromArgb(224, 224, 232) : Color.FromArgb(54, 54, 64);
            Color cardBg = light ? Color.FromArgb(234, 234, 240) : Color.FromArgb(42, 42, 50);

            using (var f = new Font(UiFont.Semi, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fgB = new SolidBrush(fg))
            {
                var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center };
                for (int i = 0; i < slots.Count; i++)
                {
                    var sl = slots[i];
                    bool on = i == hoverIdx;
                    using (var p = Round(sl.CardRect, 8 * s))
                    using (var b = new SolidBrush(on ? hovBg : cardBg))
                        g.FillPath(b, p);

                    var tr = new RectangleF(sl.CardRect.X + 8 * s, sl.CardRect.Y + 4 * s, sl.CardRect.Width - (on ? 32 * s : 16 * s), 20 * s);
                    g.DrawString(sl.Title, f, fgB, tr, sf);

                    if (on)
                    {
                        using (var cb = new SolidBrush(hoverClose ? Color.FromArgb(255, 69, 58) : Color.FromArgb(120, 120, 130)))
                            g.FillEllipse(cb, sl.CloseRect);
                        using (var pen = new Pen(Color.White, 1.5f * s))
                        {
                            float cx = sl.CloseRect.X + sl.CloseRect.Width / 2f, cy = sl.CloseRect.Y + sl.CloseRect.Height / 2f, d = 3.2f * s;
                            g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                            g.DrawLine(pen, cx - d, cy + d, cx + d, cy - d);
                        }
                    }

                    if (sl.FallbackIcon && item.Icon != null)
                    {
                        float isz = 54 * s;
                        g.DrawImage(item.Icon, sl.CardRect.X + (sl.CardRect.Width - isz) / 2f, sl.CardRect.Y + 26 * s + (sl.CardRect.Height - 26 * s - isz) / 2f, isz, isz);
                    }
                }
            }
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hi = -1; bool hc = false;
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i].CardRect.Contains(e.Location))
                {
                    hi = i;
                    hc = slots[i].CloseRect.Contains(e.Location);
                    break;
                }
            }
            if (hi != hoverIdx || hc != hoverClose) { hoverIdx = hi; hoverClose = hc; Invalidate(); }
            Cursor = hi >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIdx != -1) { hoverIdx = -1; hoverClose = false; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i].CardRect.Contains(e.Location))
                {
                    IntPtr h = slots[i].Hwnd;
                    if (slots[i].CloseRect.Contains(e.Location))
                    {
                        N.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
                        Close();
                        if (onChanged != null) onChanged();
                    }
                    else
                    {
                        Close();
                        if (onFocus != null) onFocus(h);
                    }
                    return;
                }
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            foreach (var sl in slots)
                if (sl.Thumb != IntPtr.Zero) { try { DwmUnregisterThumbnail(sl.Thumb); } catch { } sl.Thumb = IntPtr.Zero; }
            base.OnFormClosed(e);
        }
    }
}
