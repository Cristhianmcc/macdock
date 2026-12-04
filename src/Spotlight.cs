using System;
using System.Collections.Generic;
using System.Data;
using System.Data.OleDb;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    // Menu de Inicio (Launchpad) + Busqueda Spotlight unificados al estilo macOS Sonoma / Sequoia.
    // Se abre con la tecla Windows, con el icono de Inicio del Dock o con Alt + Espacio.
    class Spotlight : Form
    {
        public static Spotlight Current;
        public static DateTime LastClosedAt = DateTime.MinValue;
        static Action<string> DockPinCallback;

        public static void SetPinCallback(Action<string> cb) { DockPinCallback = cb; }

        // ---- API para Launchpad ----
        public class AppEntry { public string Title, Path; }
        public static void WarmAppIndex() { EnsureAppIndexAsync(); }
        public static List<AppEntry> AppsSnapshot()
        {
            lock (Lock)
            {
                if (appIndex == null) return null;
                return appIndex.Where(r => r.Kind == 0 && !string.IsNullOrEmpty(r.Path))
                               .Select(r => new AppEntry { Title = r.Title, Path = r.Path })
                               .OrderBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }
        public static void LaunchApp(string path)
        {
            try
            {
                if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) { Process.Start("explorer.exe", "\"" + path + "\""); return; }
                FileOps.Open(path);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void Toggle(bool light, float s, Screen scr = null)
        {
            if (Current != null && !Current.IsDisposed) { Current.Close(); return; }
            OpenNew(light, s, scr);
        }

        public static void OpenFromWinKey(bool light, float s, Screen scr = null)
        {
            if (Current != null && !Current.IsDisposed)
            {
                if ((DateTime.Now - Current.openedAt).TotalMilliseconds < 400)
                {
                    Current.ForceForeground();
                    return;
                }
                Current.Close();
                return;
            }
            if ((DateTime.Now - LastClosedAt).TotalMilliseconds < 480) return;
            OpenNew(light, s, scr);
        }

        static void OpenNew(bool light, float s, Screen scr)
        {
            Current = new Spotlight(light, s, scr ?? Screen.FromPoint(Cursor.Position));
            Current.FormClosed += (o, e) => { LastClosedAt = DateTime.Now; Current = null; GC.Collect(); };
            Current.Show();
            Current.ForceForeground();
        }

        // Kind: 0 app, 1 archivo, 2 carpeta, 3 calculo, 4 ajuste, 5 web
        class Result
        {
            public string Title, Sub, Path, Args = null;
            public Bitmap Icon;
            public int Kind;
            public int Category; // 1 Fav, 2 Juegos, 3 Desarrollo, 4 Internet, 5 Multimedia, 6 Sistema
            public bool IsPinned;
        }

        static List<Result> appIndex;
        static DateTime appIndexAt;
        static readonly object Lock = new object();
        static string cachedUserName;
        static string cachedUserInitials;

        static readonly string[] CatNames = { "Todo", "Favoritos", "Juegos", "Desarrollo", "Internet", "Multimedia", "Sistema" };

        static readonly string[][] SettingsList = {
            new[] { "Configuración de Windows", "ms-settings:" },
            new[] { "Wi-Fi y redes inalámbricas", "ms-settings:network-wifi" },
            new[] { "Ethernet y red por cable", "ms-settings:network-ethernet" },
            new[] { "Bluetooth y dispositivos", "ms-settings:bluetooth" },
            new[] { "Pantalla, resolución y brillo", "ms-settings:display" },
            new[] { "Sonido, volumen y micrófono", "ms-settings:sound" },
            new[] { "Batería y energía", "ms-settings:batterysaver" },
            new[] { "Notificaciones y No molestar", "ms-settings:notifications" },
            new[] { "Fondo de pantalla (Personalización)", "ms-settings:personalization-background" },
            new[] { "Colores y tema oscuro/claro", "ms-settings:colors" },
            new[] { "Pantalla de bloqueo", "ms-settings:lockscreen" },
            new[] { "Aplicaciones instaladas (Desinstalar programas)", "ms-settings:appsfeatures" },
            new[] { "Aplicaciones de inicio (Arranque)", "ms-settings:startupapps" },
            new[] { "Actualizaciones de Windows (Windows Update)", "ms-settings:windowsupdate" },
            new[] { "Seguridad de Windows y Antivirus", "windowsdefender:" },
            new[] { "Impresoras y escáneres", "ms-settings:printers" },
            new[] { "Almacenamiento y espacio en disco", "ms-settings:storagesense" },
            new[] { "Mouse y cursor", "ms-settings:mousetouchpad" },
            new[] { "Teclado e idioma", "ms-settings:keyboard" },
            new[] { "Fecha, hora y región", "ms-settings:dateandtime" },
            new[] { "Cuentas de usuario y contraseña", "ms-settings:yourinfo" },
            new[] { "Juegos y Modo Juego (Gaming)", "ms-settings:gaming-gamemode" },
            new[] { "Xbox Game Bar (Configuración)", "ms-settings:gaming-gamebar" },
            new[] { "Capturas de juegos (Xbox DVR)", "ms-settings:gaming-gamedvr" },
            new[] { "Multitarea y ventanas", "ms-settings:multitasking" },
            new[] { "Acerca de este PC (Especificaciones)", "ms-settings:about" },
            new[] { "Administrador de tareas", "taskmgr.exe" },
            new[] { "Panel de control clásico", "control.exe" },
            new[] { "Administrador de dispositivos", "devmgmt.msc" },
            new[] { "Administración de discos", "diskmgmt.msc" },
            new[] { "Servicios de Windows", "services.msc" },
            new[] { "Editor del Registro (Regedit)", "regedit.exe" },
            new[] { "Papelera de reciclaje", "shell:RecycleBinFolder" },
        };

        float s; bool light;
        TextBox box;
        List<Result> results = new List<Result>();
        List<Result> filteredApps = new List<Result>();
        int activeCat = 0;
        int gridSel = 0, gridRowOffset = 0;
        int hoverGrid = -1, hoverCat = -1, hoverRow = -1, hoverFoot = 0, hoverTopBtn = 0;
        int sel = 0, top = 0;
        DateTime openedAt = DateTime.Now;
        DateTime openGraceUntil = DateTime.Now.AddMilliseconds(360);
        bool childMenuOpen = false;

        System.Windows.Forms.Timer debounce = new System.Windows.Forms.Timer { Interval = 110 };
        System.Windows.Forms.Timer focusGuard = new System.Windows.Forms.Timer { Interval = 35 };
        int focusTicks = 0;
        int searchSeq = 0;

        Color bg, cardBg, cardBorder, hovBg, fg, sub, selBg;
        RectangleF rSearchCard, rClearBtn, rTopHit, rTopOpenBtn, rTopSecBtn;
        RectangleF[] rCatPills;
        RectangleF rFootUser, rFootFinder, rFootSettings, rFootTaskMgr, rFootPower;

        const int GridCols = 6;
        const int GridRows = 4;
        const int PageSize = GridCols * GridRows;
        const int MaxSearchRows = 7;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

        Spotlight(bool lightTheme, float scale, Screen scr)
        {
            light = lightTheme; s = scale;
            ApplyPalette();

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            BackColor = bg;

            var b = (scr ?? Screen.PrimaryScreen).Bounds;
            int w = (int)(660 * s);
            int h = (int)(540 * s);
            int x = b.Left + (b.Width - w) / 2;
            int y = b.Top + (b.Height - h) / 2;
            Bounds = new Rectangle(x, y, w, h);

            BuildLayoutRects(w, h);

            box = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = cardBg,
                ForeColor = fg,
                Font = new Font(UiFont.Reg, 15.5f * s, FontStyle.Regular, GraphicsUnit.Pixel)
            };
            int bh = box.PreferredHeight;
            box.SetBounds((int)(rSearchCard.X + 38 * s), (int)(rSearchCard.Y + (rSearchCard.Height - bh) / 2f), (int)(rSearchCard.Width - 78 * s), bh);
            box.TextChanged += (o, e) =>
            {
                debounce.Stop();
                if (box.Text.Trim() == "") { searchSeq++; results.Clear(); Invalidate(); }
                else debounce.Start();
            };
            box.KeyDown += BoxKeyDown;
            Controls.Add(box);

            debounce.Tick += (o, e) => { debounce.Stop(); Search(box.Text); };
            focusGuard.Tick += (o, e) =>
            {
                focusTicks++;
                if (IsDisposed || focusTicks > 8) { focusGuard.Stop(); return; }
                if (N.GetForegroundWindow() != Handle && !childMenuOpen) ForceForeground();
                else if (!box.Focused) box.Focus();
            };

            EnsureUserName();
            EnsureAppIndexAsync();
            RebuildGridList();
        }

        void ApplyPalette()
        {
            bg = light ? Color.FromArgb(236, 236, 242) : Color.FromArgb(28, 28, 34);
            cardBg = light ? Color.FromArgb(250, 250, 253) : Color.FromArgb(42, 42, 50);
            cardBorder = light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255);
            hovBg = light ? Color.FromArgb(220, 222, 232) : Color.FromArgb(56, 56, 66);
            fg = light ? Color.FromArgb(22, 22, 26) : Color.FromArgb(242, 242, 246);
            sub = light ? Color.FromArgb(116, 116, 126) : Color.FromArgb(154, 154, 166);
            selBg = Color.FromArgb(10, 132, 255);
        }

        void BuildLayoutRects(int w, int h)
        {
            float pad = 16 * s;
            rSearchCard = new RectangleF(pad, 14 * s, w - pad * 2, 42 * s);
            rClearBtn = new RectangleF(rSearchCard.Right - 32 * s, rSearchCard.Y + 9 * s, 24 * s, 24 * s);

            rTopHit = new RectangleF(pad, 66 * s, w - pad * 2, 68 * s);
            rTopSecBtn = new RectangleF(rTopHit.Right - 96 * s, rTopHit.Y + 19 * s, 84 * s, 30 * s);
            rTopOpenBtn = new RectangleF(rTopSecBtn.X - 86 * s, rTopHit.Y + 19 * s, 78 * s, 30 * s);

            rCatPills = new RectangleF[CatNames.Length];
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            using (var f = new Font(UiFont.Semi, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                float cx = pad;
                for (int i = 0; i < CatNames.Length; i++)
                {
                    float pw = g.MeasureString(CatNames[i], f).Width + 20 * s;
                    rCatPills[i] = new RectangleF(cx, 66 * s, pw, 26 * s);
                    cx += pw + 6 * s;
                }
            }

            float fy = h - 46 * s;
            rFootUser = new RectangleF(pad, fy, 220 * s, 34 * s);
            rFootPower = new RectangleF(w - pad - 34 * s, fy, 34 * s, 34 * s);
            rFootTaskMgr = new RectangleF(rFootPower.X - 80 * s, fy + 3 * s, 72 * s, 28 * s);
            rFootSettings = new RectangleF(rFootTaskMgr.X - 102 * s, fy + 3 * s, 96 * s, 28 * s);
            rFootFinder = new RectangleF(rFootSettings.X - 76 * s, fy + 3 * s, 70 * s, 28 * s);
        }

        public void ForceForeground()
        {
            if (IsDisposed) return;
            try
            {
                N.keybd_event(0x12, 0, 2, IntPtr.Zero); // Desbloquea SetForegroundWindow en Windows 11
                IntPtr fgWnd = N.GetForegroundWindow();
                uint myTid = GetCurrentThreadId();
                uint fgPid;
                uint fgTid = fgWnd != IntPtr.Zero ? N.GetWindowThreadProcessId(fgWnd, out fgPid) : 0;
                bool attached = false;
                if (fgTid != 0 && fgTid != myTid) attached = AttachThreadInput(fgTid, myTid, true);
                BringWindowToTop(Handle);
                N.SetForegroundWindow(Handle);
                Activate();
                if (attached) AttachThreadInput(fgTid, myTid, false);
                if (box != null && !box.IsDisposed) box.Focus();
            }
            catch { }
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80; cp.ClassStyle |= 0x20000; return cp; }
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
            try
            {
                if (box.IsHandleCreated)
                    SendMessage(box.Handle, 0x1501, new IntPtr(1), "Buscar aplicaciones, archivos, ajustes o calcular...");
            }
            catch { }
            ForceForeground();
            focusGuard.Start();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (childMenuOpen) return;
            if (DateTime.Now < openGraceUntil)
            {
                try { BeginInvoke(new Action(ForceForeground)); } catch { }
                return;
            }
            Close();
        }

        static void EnsureUserName()
        {
            if (cachedUserName != null) return;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI"))
                {
                    if (k != null)
                    {
                        string dn = Convert.ToString(k.GetValue("LastLoggedOnDisplayName", "")).Trim();
                        if (!string.IsNullOrEmpty(dn)) cachedUserName = dn;
                    }
                }
            }
            catch { }
            if (string.IsNullOrEmpty(cachedUserName)) cachedUserName = Environment.UserName;
            var parts = cachedUserName.Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) cachedUserInitials = (parts[0][0].ToString() + parts[parts.Length - 1][0].ToString()).ToUpperInvariant();
            else if (cachedUserName.Length >= 2) cachedUserInitials = cachedUserName.Substring(0, 2).ToUpperInvariant();
            else cachedUserInitials = "M";
        }

        // ---------- Indice de Aplicaciones + Categorizacion Inteligente ----------
        static int CategorizeApp(string title, string target, bool pinned)
        {
            string s = (title + " " + target).ToLowerInvariant();
            if (s.Contains("call of duty") || s.Contains("fortnite") || s.Contains("steam") || s.Contains("epic games") ||
                s.Contains("xbox") || s.Contains("ea ") || s.StartsWith("ea") || s.Contains("electronic arts") ||
                s.Contains("solitaire") || s.Contains("minecraft") || s.Contains("riot") || s.Contains("valorant") ||
                s.Contains("league of legends") || s.Contains("ubisoft") || s.Contains("battle.net") || s.Contains("roblox") ||
                s.Contains("gog ") || s.Contains("game"))
                return 2; // Juegos

            if (s.Contains("visual studio") || s.Contains("code") || s.Contains("git") || s.Contains("powershell") ||
                s.Contains("terminal") || s.Contains("filezilla") || s.Contains("docker") || s.Contains("node") ||
                s.Contains("python") || s.Contains("postman") || s.Contains("cursor") || s.Contains("android studio") ||
                s.Contains("putty") || s.Contains("winscp") || s.Contains("dbeaver") || s.Contains("mysql") ||
                s.Contains("sql") || s.Contains(" notepad++") || s.Contains("notepad++") || s.Contains("sublime") || s.Contains("jetbrains"))
                return 3; // Desarrollo

            if (s.Contains("chrome") || s.Contains("edge") || s.Contains("brave") || s.Contains("firefox") ||
                s.Contains("opera") || s.Contains("whatsapp") || s.Contains("discord") || s.Contains("telegram") ||
                s.Contains("zoom") || s.Contains("teams") || s.Contains("slack") || s.Contains("linkedin") ||
                s.Contains("outlook") || s.Contains("thunderbird") || s.Contains("anydesk") || s.Contains("teamviewer"))
                return 4; // Internet y Social

            if (s.Contains("photo") || s.Contains("fotos") || s.Contains("paint") || s.Contains("apple tv") ||
                s.Contains("spotify") || s.Contains("vlc") || s.Contains("obs") || s.Contains("dolby") ||
                s.Contains("camera") || s.Contains("cámara") || s.Contains("clipchamp") || s.Contains("canva") ||
                s.Contains("capcut") || s.Contains("audacity") || s.Contains("blender") || s.Contains("media") ||
                s.Contains("video") || s.Contains("music") || s.Contains("música") || s.Contains("amd ") || s.Contains("nvidia"))
                return 5; // Multimedia y Creatividad

            return 6; // Sistema y Productividad
        }

        static void EnsureAppIndexAsync()
        {
            lock (Lock) { if (appIndex != null && (DateTime.Now - appIndexAt).TotalMinutes < 8) return; }
            var th = new Thread(() =>
            {
                var list = new List<Result>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string dockAppsDir = Path.Combine(Program.DataDir, "Apps");
                var dirs = new[] {
                    dockAppsDir,
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                };
                foreach (var d in dirs)
                {
                    if (!Directory.Exists(d)) continue;
                    var files = new List<string>();
                    bool isDockDir = string.Equals(d, dockAppsDir, StringComparison.OrdinalIgnoreCase);
                    bool deep = d.IndexOf("Start Menu", StringComparison.OrdinalIgnoreCase) >= 0;
                    SafeFind(d, files, deep ? 0 : 99);
                    foreach (var f in files)
                    {
                        string name = Path.GetFileNameWithoutExtension(f);
                        string low = name.ToLowerInvariant();
                        if (low.Contains("uninstall") || low.Contains("desinstal") || low.Contains("readme") ||
                            low.Contains("léame") || low.Contains("help") || low.Contains("ayuda") ||
                            low.Contains("website") || low.Contains("sitio web")) continue;
                        if (!seen.Add(name)) continue;
                        string target = "", args = "";
                        try { if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) Shell.ReadLnk(f, out target, out args); } catch { }
                        int cat = CategorizeApp(name, target, isDockDir);
                        list.Add(new Result
                        {
                            Title = name,
                            Sub = isDockDir ? "Aplicación · En el Dock" : "Aplicación",
                            Path = f,
                            Args = target,
                            Kind = 0,
                            Category = cat,
                            IsPinned = isDockDir
                        });
                    }
                }

                // Indexar todas las aplicaciones modernas (Store, UWP, MSIX, Xbox, Spotify, etc.) desde shell:AppsFolder
                IndexShellAppsFolder(list, seen);

                // Asegurar apps esenciales de Windows 11 en la cuadricula aunque no tengan .lnk directo
                var coreApps = new[] {
                    new[] { "Configuración", "ms-settings:", "6", "1" },
                    new[] { "Explorador de archivos", "explorer.exe", "6", "1" },
                    new[] { "Calculadora", "calc.exe", "6", "1" },
                    new[] { "Bloc de notas", "notepad.exe", "6", "1" },
                    new[] { "Administrador de tareas", "taskmgr.exe", "6", "0" },
                    new[] { "Microsoft Store", "ms-windows-store:", "4", "1" },
                };
                foreach (var ca in coreApps)
                {
                    if (seen.Add(ca[0]))
                    {
                        list.Add(new Result
                        {
                            Title = ca[0],
                            Sub = "Aplicación del sistema",
                            Path = ca[1],
                            Kind = 0,
                            Category = int.Parse(ca[2]),
                            IsPinned = ca[3] == "1"
                        });
                    }
                }

                list = list.OrderByDescending(a => a.IsPinned).ThenBy(a => a.Title).ToList();
                lock (Lock) { appIndex = list; appIndexAt = DateTime.Now; }

                // Precargar iconos en STA para que el Launchpad se vea instantaneo
                foreach (var app in list)
                {
                    if (app.Icon != null) continue;
                    try
                    {
                        string p = app.Path;
                        if (p.StartsWith("ms-settings", StringComparison.OrdinalIgnoreCase)) p = Path.Combine(Environment.SystemDirectory, "control.exe");
                        else if (p.StartsWith("ms-windows-store", StringComparison.OrdinalIgnoreCase)) p = Path.Combine(Environment.SystemDirectory, "WinStore.App.exe");
                        else if (!File.Exists(p) && !p.Contains("\\")) p = Path.Combine(Environment.SystemDirectory, p);
                        app.Icon = Shell.GetIcon(p, 64, 4);
                    }
                    catch { }
                    var c = Current;
                    if (c != null && !c.IsDisposed) { try { c.BeginInvoke(new Action(() => { if (!c.IsDisposed) { c.RebuildGridList(); c.Invalidate(); } })); } catch { } }
                }
            });
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }

        static void SafeFind(string dir, List<string> outList, int depth)
        {
            if (depth > 6 && depth < 99) return;
            try
            {
                foreach (var f in Directory.GetFiles(dir))
                {
                    string e = Path.GetExtension(f).ToLowerInvariant();
                    if (e == ".lnk" || e == ".url" || e == ".appref-ms") outList.Add(f);
                }
                if (depth >= 99) return;
                foreach (var d in Directory.GetDirectories(dir))
                {
                    try { if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                    SafeFind(d, outList, depth + 1);
                }
            }
            catch { }
        }

        static readonly object ShellAppLock = new object();

        static void IndexShellAppsFolder(List<Result> list, HashSet<string> seen)
        {
            lock (ShellAppLock)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        var t = Type.GetTypeFromProgID("Shell.Application");
                        if (t == null) return;
                        dynamic sh = Activator.CreateInstance(t);
                        dynamic folder = sh.NameSpace("shell:AppsFolder");
                        if (folder == null) return;
                        foreach (dynamic it in folder.Items())
                        {
                            try
                            {
                                string name = it.Name;
                                if (string.IsNullOrEmpty(name)) continue;
                                string low = name.ToLowerInvariant();
                                if (low.Contains("uninstall") || low.Contains("desinstal") || low.Contains("readme") ||
                                    low.Contains("léame") || low.Contains("help") || low.Contains("ayuda") ||
                                    low.Contains("website") || low.Contains("sitio web") || low.StartsWith("http:") || low.StartsWith("https:"))
                                    continue;

                                string path = it.Path;
                                if (string.IsNullOrEmpty(path)) continue;
                                if (path.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
                                    continue;

                                // Si ya fue indexada desde un acceso directo (.lnk), conservamos la versión previa con ruta directa
                                if (!seen.Add(name)) continue;

                                string shellPath = (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || path.Contains(":\\"))
                                    ? path
                                    : (@"shell:AppsFolder\" + path);

                                int cat = CategorizeApp(name, path, false);
                                list.Add(new Result
                                {
                                    Title = name,
                                    Sub = "Aplicación",
                                    Path = shellPath,
                                    Args = null,
                                    Kind = 0,
                                    Category = cat,
                                    IsPinned = false
                                });
                            }
                            catch { }
                        }
                        return;
                    }
                    catch (InvalidComObjectException)
                    {
                        if (attempt == 1) return;
                        Thread.Sleep(150);
                    }
                    catch (Exception ex)
                    {
                        Program.Log(ex);
                        return;
                    }
                }
            }
        }

        void RebuildGridList()
        {
            List<Result> all;
            lock (Lock) all = appIndex != null ? new List<Result>(appIndex) : new List<Result>();
            if (activeCat == 0) filteredApps = all;
            else if (activeCat == 1) filteredApps = all.Where(a => a.IsPinned).ToList();
            else filteredApps = all.Where(a => a.Category == activeCat).ToList();

            if (gridSel >= filteredApps.Count) gridSel = Math.Max(0, filteredApps.Count - 1);
            int maxRowOffset = Math.Max(0, (int)Math.Ceiling(filteredApps.Count / (double)GridCols) - GridRows);
            if (gridRowOffset > maxRowOffset) gridRowOffset = maxRowOffset;
        }

        // ---------- Busqueda Spotlight ----------
        void Search(string q)
        {
            q = q.Trim();
            int seq = ++searchSeq;
            var quick = new List<Result>();
            if (q == "") { SetResults(quick); return; }

            string calc = TryCalc(q);
            if (calc != null) quick.Add(new Result { Title = "= " + calc, Sub = "Calculadora · Presiona Enter para copiar al portapapeles", Path = calc, Kind = 3 });

            List<Result> apps; lock (Lock) apps = appIndex ?? new List<Result>();
            quick.AddRange(apps.Select(a => new { a, sc = Score(a, q) })
                               .Where(x => x.sc > 0)
                               .OrderByDescending(x => x.sc)
                               .ThenByDescending(x => x.a.IsPinned)
                               .ThenBy(x => x.a.Title.Length)
                               .Take(8)
                               .Select(x => x.a));

            foreach (var st in SettingsList)
                if (ScoreText(st[0], q) > 0)
                    quick.Add(new Result { Title = st[0], Sub = "Ajuste y herramienta de Windows", Path = st[1], Kind = 4 });

            var webItem = new Result
            {
                Title = "Buscar «" + q + "» en Internet",
                Sub = "Búsqueda web en tu navegador predeterminado",
                Path = "https://www.google.com/search?q=" + Uri.EscapeDataString(q),
                Kind = 5
            };

            var initialList = new List<Result>(quick);
            initialList.Add(webItem);
            SetResults(initialList);

            if (q.Length < 2) return;
            var th = new Thread(() =>
            {
                var files = SearchIndex(q);
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (seq == searchSeq && !IsDisposed)
                        {
                            var merged = new List<Result>(quick);
                            merged.AddRange(files);
                            merged.Add(webItem);
                            SetResults(merged);
                        }
                    }));
                }
                catch { }
            });
            th.IsBackground = true; th.Start();
        }

        static int Score(Result a, string q)
        {
            if (a == null) return 0;
            int sc = ScoreText(a.Title, q);
            if (sc > 0) return sc;
            if (!string.IsNullOrEmpty(a.Args) && ScoreText(Path.GetFileNameWithoutExtension(a.Args), q) > 0)
                return 45;
            if (!string.IsNullOrEmpty(a.Path))
            {
                string p = a.Path.ToLowerInvariant();
                string qLow = q.ToLowerInvariant();
                if (p.Contains("." + qLow + ".") || p.Contains("!" + qLow) || p.Contains("_" + qLow) || p.Contains(qLow))
                    return 40;
            }
            return 0;
        }

        static int ScoreText(string title, string q)
        {
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(q)) return 0;
            string t = RemoveAccents(title.ToLowerInvariant()), k = RemoveAccents(q.ToLowerInvariant());
            if (t == k) return 100;
            if (t.StartsWith(k)) return 85;
            if (t.Split(' ', '-', '_', '.', '(', ')').Any(w => w.StartsWith(k))) return 65;
            string ini = new string(t.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w[0]).ToArray());
            if (k.Length >= 2 && ini.StartsWith(k)) return 55;
            if (t.Contains(k)) return 35;
            return 0;
        }

        static string RemoveAccents(string s)
        {
            return s.Replace('á', 'a').Replace('é', 'e').Replace('í', 'i').Replace('ó', 'o').Replace('ú', 'u');
        }

        static string TryCalc(string q)
        {
            string e = q.Replace(",", ".").Replace("x", "*").Replace("X", "*").Replace("÷", "/").Replace("^", "**");
            if (!e.Any(char.IsDigit) || !e.Any(c => "+-*/%".Contains(c))) return null;
            if (e.Any(c => !("0123456789.+-*/%() ".Contains(c)))) return null;
            try
            {
                if (e.Contains("**")) return null;
                var v = new DataTable().Compute(e, null);
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsInfinity(d) || double.IsNaN(d)) return null;
                return Math.Round(d, 10).ToString("0.##########", CultureInfo.InvariantCulture);
            }
            catch { return null; }
        }

        static List<Result> SearchIndex(string q)
        {
            var list = new List<Result>();
            try
            {
                if (string.IsNullOrWhiteSpace(q)) return list;
                var sb = new System.Text.StringBuilder(q.Length);
                for (int i = 0; i < q.Length; i++)
                {
                    char c = q[i];
                    if (char.IsLetterOrDigit(c) || c == ' ' || c == '_' || c == '-' || c == '.') sb.Append(c);
                }
                string safe = sb.ToString().Trim();
                while (safe.Contains("  ")) safe = safe.Replace("  ", " ");
                if (safe.Length < 2) return list;
                string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/').Replace("'", "''");
                using (var cn = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';"))
                {
                    cn.Open();
                    var cmd = cn.CreateCommand();
                    cmd.CommandText = "SELECT TOP 12 System.ItemUrl, System.ItemNameDisplay, System.ItemType FROM SYSTEMINDEX " +
                        "WHERE CONTAINS(System.FileName, '\"" + safe + "*\"') AND SCOPE='file:" + user + "' " +
                        "AND NOT System.ItemUrl LIKE '%/node_modules/%' AND NOT System.ItemUrl LIKE '%/.git/%' AND NOT System.ItemUrl LIKE '%/AppData/%' " +
                        "ORDER BY System.DateModified DESC";
                    using (var r = cmd.ExecuteReader())
                        while (r.Read())
                        {
                            string url = Convert.ToString(r[0]);
                            if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
                            string path = Uri.UnescapeDataString(url.Substring(5)).Replace('/', '\\');
                            bool dir = Directory.Exists(path);
                            string folder = Path.GetDirectoryName(path) ?? "";
                            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                            if (folder.StartsWith(home, StringComparison.OrdinalIgnoreCase)) folder = "~" + folder.Substring(home.Length);
                            list.Add(new Result { Title = Path.GetFileName(path), Sub = (dir ? "Carpeta · " : "Archivo · ") + folder, Path = path, Kind = dir ? 2 : 1 });
                        }
                }
            }
            catch (OleDbException) { } // Consultas con operadores especiales de Windows Search: ignorar sin llenar error.log
            catch (Exception ex) { Program.Log(ex); }
            return list;
        }

        void SetResults(List<Result> list)
        {
            results = list; sel = 0; top = 0;
            LoadIconsAsync(results.Take(MaxSearchRows + 6).ToList());
            Invalidate();
        }

        void LoadIconsAsync(List<Result> list)
        {
            var th = new Thread(() =>
            {
                foreach (var r in list)
                {
                    if (IsDisposed) return;
                    if (r.Icon != null || r.Kind == 3 || r.Kind == 5) continue;
                    string p = r.Path;
                    if (r.Kind == 4)
                    {
                        if (p.StartsWith("ms-settings", StringComparison.OrdinalIgnoreCase) || p.StartsWith("windowsdefender", StringComparison.OrdinalIgnoreCase))
                            p = Path.Combine(Environment.SystemDirectory, "control.exe");
                        else if (!File.Exists(p))
                            p = Path.Combine(Environment.SystemDirectory, p);
                    }
                    r.Icon = Shell.GetIcon(p, 64, r.Kind == 1 ? 0 : 4);
                    try { BeginInvoke(new Action(Invalidate)); } catch { }
                }
            });
            th.IsBackground = true; th.SetApartmentState(ApartmentState.STA); th.Start();
        }

        // ---------- Geometria de Cuadricula y Lista ----------
        bool IsSearchMode { get { return box != null && box.Text.Trim().Length > 0; } }

        RectangleF GridCellRect(int visibleIdx)
        {
            int col = visibleIdx % GridCols;
            int row = visibleIdx / GridCols;
            float pad = 16 * s;
            float gridW = Width - pad * 2;
            float cw = gridW / GridCols;
            float rh = 90 * s;
            return new RectangleF(pad + col * cw, 104 * s + row * rh, cw, rh);
        }

        int GridIndexAt(Point pt)
        {
            float pad = 16 * s;
            if (pt.X < pad || pt.X > Width - pad || pt.Y < 104 * s || pt.Y >= 104 * s + GridRows * 90 * s) return -1;
            int col = Math.Min(GridCols - 1, (int)((pt.X - pad) / ((Width - pad * 2) / GridCols)));
            int row = (int)((pt.Y - 104 * s) / (90 * s));
            if (row < 0 || row >= GridRows) return -1;
            int idx = (gridRowOffset + row) * GridCols + col;
            return idx >= 0 && idx < filteredApps.Count ? idx : -1;
        }

        int SearchRowH { get { return (int)(46 * s); } }
        int SearchListTop { get { return (int)(144 * s); } }

        int SearchIndexAt(Point pt)
        {
            if (results.Count == 0) return -1;
            if (rTopHit.Contains(pt)) return 0;
            if (pt.Y < SearchListTop || pt.Y >= 474 * s || pt.X < 16 * s || pt.X > Width - 16 * s) return -1;
            int row = (pt.Y - SearchListTop) / SearchRowH;
            int idx = 1 + top + row;
            return (row >= 0 && row < MaxSearchRows && idx >= 1 && idx < results.Count) ? idx : -1;
        }

        // ---------- Teclado ----------
        void BoxKeyDown(object o, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                if (box.Text != "") { box.Text = ""; results.Clear(); Invalidate(); }
                else Close();
                return;
            }

            if (IsSearchMode)
            {
                if (e.KeyCode == Keys.Down) { e.SuppressKeyPress = true; MoveSearchSel(1); }
                else if (e.KeyCode == Keys.Up) { e.SuppressKeyPress = true; MoveSearchSel(-1); }
                else if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    if (results.Count == 0) { debounce.Stop(); Search(box.Text); if (results.Count == 0) return; }
                    Run(results[sel], e.Control, e.Control && e.Shift);
                }
                else if (e.KeyCode == Keys.Space && e.Shift && results.Count > 0 && (results[sel].Kind == 1 || results[sel].Kind == 2))
                {
                    e.SuppressKeyPress = true; var p = results[sel].Path; Close(); QuickLook.Toggle(p, light);
                }
            }
            else
            {
                if (e.KeyCode == Keys.Right) { e.SuppressKeyPress = true; MoveGridSel(1); }
                else if (e.KeyCode == Keys.Left) { e.SuppressKeyPress = true; MoveGridSel(-1); }
                else if (e.KeyCode == Keys.Down) { e.SuppressKeyPress = true; MoveGridSel(GridCols); }
                else if (e.KeyCode == Keys.Up) { e.SuppressKeyPress = true; MoveGridSel(-GridCols); }
                else if (e.KeyCode == Keys.Tab)
                {
                    e.SuppressKeyPress = true;
                    activeCat = (activeCat + (e.Shift ? CatNames.Length - 1 : 1)) % CatNames.Length;
                    gridRowOffset = 0; gridSel = 0;
                    RebuildGridList(); Invalidate();
                }
                else if (e.KeyCode == Keys.Enter && filteredApps.Count > 0 && gridSel >= 0 && gridSel < filteredApps.Count)
                {
                    e.SuppressKeyPress = true;
                    Run(filteredApps[gridSel], e.Control, e.Control && e.Shift);
                }
            }
        }

        void MoveSearchSel(int d)
        {
            if (results.Count == 0) return;
            sel = Math.Max(0, Math.Min(results.Count - 1, sel + d));
            if (sel >= 1)
            {
                int listIdx = sel - 1;
                if (listIdx < top) top = listIdx;
                if (listIdx >= top + MaxSearchRows) top = listIdx - MaxSearchRows + 1;
            }
            Invalidate();
        }

        void MoveGridSel(int d)
        {
            if (filteredApps.Count == 0) return;
            gridSel = Math.Max(0, Math.Min(filteredApps.Count - 1, gridSel + d));
            int row = gridSel / GridCols;
            if (row < gridRowOffset) gridRowOffset = row;
            if (row >= gridRowOffset + GridRows) gridRowOffset = row - GridRows + 1;
            Invalidate();
        }

        void Run(Result r, bool reveal, bool asAdmin = false)
        {
            if (r == null) return;
            Close();
            try
            {
                if (r.Kind == 3) { Clipboard.SetText(r.Path); return; }
                if (r.Kind == 5) { Process.Start(new ProcessStartInfo(r.Path) { UseShellExecute = true }); return; }
                if (reveal && (r.Kind == 0 || r.Kind == 1 || r.Kind == 2))
                {
                    string target = !string.IsNullOrEmpty(r.Args) && File.Exists(r.Args) ? r.Args : r.Path;
                    if (File.Exists(target) || Directory.Exists(target))
                        FileOps.ShowInExplorer(target);
                    return;
                }
                if (asAdmin && r.Kind == 0)
                {
                    string target = !string.IsNullOrEmpty(r.Args) && File.Exists(r.Args) ? r.Args : r.Path;
                    if (File.Exists(target))
                    {
                        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Verb = "runas" });
                        return;
                    }
                }
                if (r.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                {
                    Process.Start("explorer.exe", "\"" + r.Path + "\"");
                    return;
                }
                FileOps.Open(r.Path);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // ---------- Menus Contextuales (Clic derecho en App y Boton Energia) ----------
        void ShowAppContextMenu(Result app, Point pt)
        {
            childMenuOpen = true;
            var m = MenuStyle.New(light);
            Action<string, Action, bool> add = (txt, act, bold) =>
            {
                var mi = new ToolStripMenuItem(txt);
                if (bold) mi.Font = MenuStyle.MenuFontBold;
                mi.Click += (o, e) => { childMenuOpen = false; act(); };
                m.Items.Add(mi);
            };
            add("Abrir " + app.Title, () => Run(app, false, false), true);
            if (!app.Path.StartsWith("shell:AppsFolder", StringComparison.OrdinalIgnoreCase))
                add("Ejecutar como administrador", () => Run(app, false, true), false);
            if (!app.IsPinned && DockPinCallback != null)
            {
                add("Mantener en el Dock", () =>
                {
                    try { DockPinCallback(app.Path); app.IsPinned = true; app.Sub = "Aplicación · En el Dock"; } catch { }
                    Close();
                }, false);
            }
            if (File.Exists(app.Path) || (!string.IsNullOrEmpty(app.Args) && File.Exists(app.Args)))
            {
                m.Items.Add(new ToolStripSeparator());
                add("Abrir ubicación del archivo", () => Run(app, true, false), false);
            }
            m.Closed += (o, e) => { childMenuOpen = false; if (!IsDisposed) ForceForeground(); };
            m.Show( this, pt);
        }

        void ShowPowerMenu()
        {
            childMenuOpen = true;
            var m = MenuStyle.New(light);
            Action<string, Action> add = (txt, act) =>
            {
                var mi = new ToolStripMenuItem(txt);
                mi.Click += (o, e) => { childMenuOpen = false; Close(); try { act(); } catch { } };
                m.Items.Add(mi);
            };
            add("Bloquear pantalla (Win + L)", () => N.PressKeys(0x5B, 0x4C));
            add("Suspender equipo", () => Application.SetSuspendState(PowerState.Suspend, false, false));
            m.Items.Add(new ToolStripSeparator());
            add("Reiniciar...", () =>
            {
                if (MessageBox.Show("¿Seguro que quieres reiniciar el equipo?", "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false });
            });
            add("Apagar...", () =>
            {
                if (MessageBox.Show("¿Seguro que quieres apagar el equipo?", "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
            });
            m.Items.Add(new ToolStripSeparator());
            add("Cerrar sesión...", () =>
            {
                if (MessageBox.Show("¿Seguro que quieres cerrar sesión?", "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/l") { CreateNoWindow = true, UseShellExecute = false });
            });
            m.Closed += (o, e) => { childMenuOpen = false; if (!IsDisposed) ForceForeground(); };
            m.Show(this, new Point((int)rFootPower.X - (int)(110 * s), (int)rFootPower.Y - (int)(145 * s)));
        }

        // ---------- Mouse ----------
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hc = -1, hg = -1, hr = -1, hf = 0, htb = 0;

            if (rFootFinder.Contains(e.Location)) hf = 1;
            else if (rFootSettings.Contains(e.Location)) hf = 2;
            else if (rFootTaskMgr.Contains(e.Location)) hf = 3;
            else if (rFootPower.Contains(e.Location)) hf = 4;
            else if (rFootUser.Contains(e.Location)) hf = 5;

            if (IsSearchMode)
            {
                if (results.Count > 0 && rTopOpenBtn.Contains(e.Location)) htb = 1;
                else if (results.Count > 0 && rTopSecBtn.Contains(e.Location)) htb = 2;
                hr = SearchIndexAt(e.Location);
                if (hr >= 0 && hr != sel) sel = hr;
            }
            else
            {
                for (int i = 0; i < rCatPills.Length; i++)
                    if (rCatPills[i].Contains(e.Location)) { hc = i; break; }
                hg = GridIndexAt(e.Location);
            }

            if (hc != hoverCat || hg != hoverGrid || hr != hoverRow || hf != hoverFoot || htb != hoverTopBtn)
            {
                hoverCat = hc; hoverGrid = hg; hoverRow = hr; hoverFoot = hf; hoverTopBtn = htb;
                Invalidate();
            }

            bool hand = hc >= 0 || hg >= 0 || hr >= 0 || hf > 0 || htb > 0 || (IsSearchMode && rClearBtn.Contains(e.Location));
            Cursor = hand ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right && !IsSearchMode)
            {
                int gi = GridIndexAt(e.Location);
                if (gi >= 0 && gi < filteredApps.Count) ShowAppContextMenu(filteredApps[gi], e.Location);
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            if (IsSearchMode && rClearBtn.Contains(e.Location))
            {
                box.Text = ""; box.Focus(); return;
            }

            if (rFootFinder.Contains(e.Location)) { Close(); Finder.OpenOrFocus(light, s); return; }
            if (rFootSettings.Contains(e.Location)) { Close(); Process.Start("ms-settings:"); return; }
            if (rFootTaskMgr.Contains(e.Location)) { Close(); Process.Start("taskmgr.exe"); return; }
            if (rFootPower.Contains(e.Location)) { ShowPowerMenu(); return; }
            if (rFootUser.Contains(e.Location)) { Close(); Process.Start("ms-settings:yourinfo"); return; }

            if (IsSearchMode)
            {
                if (results.Count > 0)
                {
                    if (rTopOpenBtn.Contains(e.Location)) { Run(results[0], false, false); return; }
                    if (rTopSecBtn.Contains(e.Location)) { Run(results[0], results[0].Kind != 0, results[0].Kind == 0); return; }
                }
                int si = SearchIndexAt(e.Location);
                if (si >= 0 && si < results.Count) Run(results[si], false, false);
            }
            else
            {
                for (int i = 0; i < rCatPills.Length; i++)
                {
                    if (rCatPills[i].Contains(e.Location))
                    {
                        activeCat = i; gridRowOffset = 0; gridSel = 0;
                        RebuildGridList(); Invalidate(); box.Focus();
                        return;
                    }
                }
                int gi = GridIndexAt(e.Location);
                if (gi >= 0 && gi < filteredApps.Count) Run(filteredApps[gi], false, false);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (IsSearchMode)
            {
                MoveSearchSel(e.Delta > 0 ? -1 : 1);
            }
            else
            {
                int totalRows = (int)Math.Ceiling(filteredApps.Count / (double)GridCols);
                int maxOff = Math.Max(0, totalRows - GridRows);
                gridRowOffset = Math.Max(0, Math.Min(maxOff, gridRowOffset + (e.Delta > 0 ? -1 : 1)));
                Invalidate();
            }
        }

        // ---------- Dibujo estilo macOS Sonoma / Centro de Control ----------
        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            // 1) Barra de Busqueda Spotlight (Arriba)
            DrawCard(g, rSearchCard, cardBg, cardBorder, 12 * s);
            using (var pen = new Pen(IsSearchMode ? selBg : sub, 2.0f * s))
            {
                float cx = rSearchCard.X + 18 * s, cy = rSearchCard.Y + rSearchCard.Height / 2f - 1 * s, r = 6.5f * s;
                g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
                g.DrawLine(pen, cx + r * 0.7f, cy + r * 0.7f, cx + r * 1.55f, cy + r * 1.55f);
            }
            if (IsSearchMode)
            {
                using (var cb = new SolidBrush(hovBg)) g.FillEllipse(cb, rClearBtn);
                using (var pen = new Pen(sub, 1.6f * s))
                {
                    float cx = rClearBtn.X + rClearBtn.Width / 2f, cy = rClearBtn.Y + rClearBtn.Height / 2f, d = 3.8f * s;
                    g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                    g.DrawLine(pen, cx - d, cy + d, cx + d, cy - d);
                }
            }

            // 2) Contenido Central: Busqueda Spotlight vs Cuadricula Launchpad
            if (IsSearchMode)
                DrawSearchResults(g);
            else
                DrawLaunchpadGrid(g);

            // 3) Pie de Panel (Usuario + Accesos + Energia)
            DrawFooter(g);
        }

        void DrawLaunchpadGrid(Graphics g)
        {
            var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using (var fPill = new Font(UiFont.Semi, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fApp = new Font(UiFont.Reg, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fgB = new SolidBrush(fg))
            using (var subB = new SolidBrush(sub))
            {
                // Pildoras de Categorias
                for (int i = 0; i < CatNames.Length; i++)
                {
                    bool on = i == activeCat;
                    bool hov = i == hoverCat;
                    Color pBg = on ? selBg : (hov ? hovBg : cardBg);
                    using (var p = Round(rCatPills[i], rCatPills[i].Height / 2f))
                    {
                        using (var b = new SolidBrush(pBg)) g.FillPath(b, p);
                        if (!on) using (var pen = new Pen(cardBorder, 1f)) g.DrawPath(pen, p);
                    }
                    g.DrawString(CatNames[i], fPill, on ? Brushes.White : fgB, rCatPills[i], sfC);
                }

                // Cuadricula 6x4 de Aplicaciones
                int startIdx = gridRowOffset * GridCols;
                var sfApp = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
                for (int v = 0; v < PageSize; v++)
                {
                    int idx = startIdx + v;
                    if (idx >= filteredApps.Count) break;
                    var app = filteredApps[idx];
                    var cell = GridCellRect(v);
                    bool hov = idx == hoverGrid;
                    bool selCell = idx == gridSel && hoverGrid < 0;

                    if (hov || selCell)
                    {
                        var hr = RectangleF.Inflate(cell, -4 * s, -3 * s);
                        using (var p = Round(hr, 10 * s))
                        using (var b = new SolidBrush(hov ? hovBg : cardBg))
                        {
                            g.FillPath(b, p);
                            using (var pen = new Pen(cardBorder, 1f)) g.DrawPath(pen, p);
                        }
                    }

                    float isz = 46 * s;
                    float ix = cell.X + (cell.Width - isz) / 2f;
                    float iy = cell.Y + 8 * s;
                    if (app.Icon != null)
                    {
                        g.DrawImage(app.Icon, ix, iy, isz, isz);
                    }
                    else
                    {
                        var ir = new RectangleF(ix, iy, isz, isz);
                        using (var p = Round(ir, 10 * s))
                        using (var b = new SolidBrush(selBg)) g.FillPath(b, p);
                        g.DrawString(app.Title.Substring(0, 1).ToUpperInvariant(), fPill, Brushes.White, ir, sfC);
                    }

                    var tr = new RectangleF(cell.X + 4 * s, iy + isz + 5 * s, cell.Width - 8 * s, 30 * s);
                    g.DrawString(app.Title, fApp, fgB, tr, sfApp);
                }

                // Scrollbar minimalista estilo macOS
                int totalRows = (int)Math.Ceiling(filteredApps.Count / (double)GridCols);
                if (totalRows > GridRows)
                {
                    float trackY = 108 * s, trackH = GridRows * 90 * s - 12 * s;
                    float thumbH = Math.Max(28 * s, trackH * GridRows / totalRows);
                    float thumbY = trackY + (trackH - thumbH) * gridRowOffset / Math.Max(1, totalRows - GridRows);
                    using (var p = Round(new RectangleF(Width - 9 * s, thumbY, 4 * s, thumbH), 2 * s))
                    using (var b = new SolidBrush(Color.FromArgb(110, sub.R, sub.G, sub.B)))
                        g.FillPath(b, p);
                }
            }
        }

        void DrawSearchResults(Graphics g)
        {
            if (results.Count == 0)
            {
                using (var f = new Font(UiFont.Reg, 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(sub))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString("Buscando resultados...", f, b, new RectangleF(0, 180 * s, Width, 40 * s), sf);
                }
                return;
            }

            var sfEll = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            // 1) Tarjeta Top Hit (Mejor coincidencia)
            var topRes = results[0];
            bool topSelected = sel == 0;
            bool isWebTop = topRes.Kind == 5;
            DrawCard(g, rTopHit, cardBg, topSelected ? selBg : cardBorder, 12 * s);
            if (topSelected)
            {
                using (var p = Round(rTopHit, 12 * s))
                using (var pen = new Pen(selBg, 1.6f * s)) g.DrawPath(pen, p);
            }

            float tIx = rTopHit.X + 14 * s, tIsz = 42 * s, tIy = rTopHit.Y + (rTopHit.Height - tIsz) / 2f;
            DrawResultIcon(g, topRes, new RectangleF(tIx, tIy, tIsz, tIsz), false);

            using (var fTopTitle = new Font(UiFont.Semi, 15f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fTopSub = new Font(UiFont.Reg, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fBtn = new Font(UiFont.Semi, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fgB = new SolidBrush(fg))
            using (var subB = new SolidBrush(sub))
            {
                float tx = tIx + tIsz + 12 * s;
                float maxW = rTopOpenBtn.X - tx - 10 * s;
                g.DrawString(topRes.Title, fTopTitle, fgB, new RectangleF(tx, rTopHit.Y + 13 * s, maxW, 22 * s), sfEll);
                string subHeader = isWebTop ? topRes.Sub : ("Mejor coincidencia · " + topRes.Sub);
                g.DrawString(subHeader, fTopSub, subB, new RectangleF(tx, rTopHit.Y + 36 * s, maxW, 18 * s), sfEll);

                // Botones de accion rapida en Top Hit
                string openLbl = topRes.Kind == 3 ? "Copiar ↵" : (isWebTop ? "Buscar ↵" : "Abrir ↵");
                DrawPillBtn(g, rTopOpenBtn, openLbl, selBg, selBg, Brushes.White, fBtn);

                string secLbl = topRes.Kind == 0 ? "Como Admin" : (topRes.Kind == 1 || topRes.Kind == 2 ? "Ubicación" : (isWebTop ? "Google" : "Ejecutar"));
                DrawPillBtn(g, rTopSecBtn, secLbl, hoverTopBtn == 2 ? hovBg : bg, cardBorder, fgB, fBtn);
            }

            // 2) Lista de resultados adicionales
            using (var fTitle = new Font(UiFont.Reg, 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fSub = new Font(UiFont.Reg, 11f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fgB = new SolidBrush(fg))
            using (var subB = new SolidBrush(sub))
            {
                int count = Math.Min(results.Count - 1, top + MaxSearchRows);
                for (int listIdx = top; listIdx < count; listIdx++)
                {
                    int rIdx = listIdx + 1;
                    var r = results[rIdx];
                    float ry = SearchListTop + (listIdx - top) * SearchRowH;
                    var rowRect = new RectangleF(16 * s, ry, Width - 32 * s, SearchRowH - 2 * s);
                    bool on = rIdx == sel;

                    if (on)
                    {
                        using (var p = Round(rowRect, 8 * s))
                        using (var b = new SolidBrush(selBg)) g.FillPath(b, p);
                    }

                    float ix = rowRect.X + 10 * s, isz = 28 * s, iy = rowRect.Y + (rowRect.Height - isz) / 2f;
                    DrawResultIcon(g, r, new RectangleF(ix, iy, isz, isz), on);

                    float tx = ix + isz + 11 * s;
                    float maxW = rowRect.Right - tx - 14 * s;
                    g.DrawString(r.Title, fTitle, on ? Brushes.White : fgB, new RectangleF(tx, rowRect.Y + 4 * s, maxW, 20 * s), sfEll);
                    using (var sb = new SolidBrush(on ? Color.FromArgb(220, 255, 255, 255) : sub))
                        g.DrawString(r.Sub, fSub, sb, new RectangleF(tx, rowRect.Y + 23 * s, maxW, 17 * s), sfEll);
                }
            }
        }

        void DrawResultIcon(Graphics g, Result r, RectangleF rc, bool inverted)
        {
            var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            if (r.Kind == 3)
            {
                using (var p = Round(rc, 8 * s))
                using (var b = new SolidBrush(inverted ? Color.White : selBg)) g.FillPath(b, p);
                using (var f = new Font(UiFont.Semi, rc.Height * 0.55f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var tb = new SolidBrush(inverted ? selBg : Color.White))
                    g.DrawString("=", f, tb, rc, sfC);
            }
            else if (r.Kind == 5)
            {
                using (var p = Round(rc, 8 * s))
                using (var b = new SolidBrush(inverted ? Color.White : Color.FromArgb(48, 209, 88))) g.FillPath(b, p);
                using (var f = new Font("Segoe MDL2 Assets", rc.Height * 0.48f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var tb = new SolidBrush(inverted ? Color.FromArgb(48, 209, 88) : Color.White))
                    g.DrawString("\uE774", f, tb, rc, sfC);
            }
            else if (r.Icon != null)
            {
                g.DrawImage(r.Icon, rc);
            }
            else
            {
                using (var p = Round(rc, 8 * s))
                using (var b = new SolidBrush(selBg)) g.FillPath(b, p);
                using (var f = new Font(UiFont.Semi, rc.Height * 0.45f, FontStyle.Regular, GraphicsUnit.Pixel))
                    g.DrawString(r.Title.Substring(0, 1).ToUpperInvariant(), f, Brushes.White, rc, sfC);
            }
        }

        void DrawFooter(Graphics g)
        {
            float lineY = Height - 56 * s;
            using (var pen = new Pen(cardBorder, 1f)) g.DrawLine(pen, 16 * s, lineY, Width - 16 * s, lineY);

            var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using (var fUser = new Font(UiFont.Semi, 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fBtn = new Font(UiFont.Semi, 11f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fInit = new Font(UiFont.Semi, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fIcon = new Font("Segoe MDL2 Assets", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fgB = new SolidBrush(fg))
            {
                // Avatar + Nombre de usuario
                var avRect = new RectangleF(rFootUser.X, rFootUser.Y + 1 * s, 32 * s, 32 * s);
                using (var br = new LinearGradientBrush(avRect, Color.FromArgb(10, 132, 255), Color.FromArgb(94, 92, 230), 45f))
                    g.FillEllipse(br, avRect);
                g.DrawString(cachedUserInitials, fInit, Brushes.White, avRect, sfC);
                g.DrawString(cachedUserName, fUser, fgB, avRect.Right + 10 * s, avRect.Y + 7 * s);

                // Botones de acceso rapido
                DrawPillBtn(g, rFootFinder, "Finder", hoverFoot == 1 ? hovBg : cardBg, cardBorder, fgB, fBtn);
                DrawPillBtn(g, rFootSettings, "Configuración", hoverFoot == 2 ? hovBg : cardBg, cardBorder, fgB, fBtn);
                DrawPillBtn(g, rFootTaskMgr, "Tareas", hoverFoot == 3 ? hovBg : cardBg, cardBorder, fgB, fBtn);

                // Boton Energia
                using (var b = new SolidBrush(hoverFoot == 4 ? Color.FromArgb(255, 69, 58) : cardBg))
                    g.FillEllipse(b, rFootPower);
                using (var pen = new Pen(cardBorder, 1f)) g.DrawEllipse(pen, rFootPower);
                g.DrawString("\uE7E8", fIcon, hoverFoot == 4 ? Brushes.White : fgB, rFootPower, sfC);
            }
        }

        void DrawCard(Graphics g, RectangleF r, Color cBg, Color border, float rad)
        {
            using (var p = Round(r, rad))
            {
                using (var b = new SolidBrush(cBg)) g.FillPath(b, p);
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
            }
        }

        void DrawPillBtn(Graphics g, RectangleF r, string text, Color cBg, Color border, Brush textBrush, Font f)
        {
            using (var p = Round(r, r.Height / 2f))
            {
                using (var b = new SolidBrush(cBg)) g.FillPath(b, p);
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
            }
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, f, textBrush, r, sf);
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            debounce.Stop();
            focusGuard.Stop();
            foreach (var r in results) if (r.Icon != null && r.Kind != 0) { try { r.Icon.Dispose(); } catch { } r.Icon = null; }
            base.OnFormClosed(e);
        }
    }
}
