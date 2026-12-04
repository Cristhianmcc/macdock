using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    // =====================================================================================
    // Ocultar MacDock en capturas y streams (OBS, TikTok Live Studio, Discord, Teams...)
    // Usa WDA_EXCLUDEFROMCAPTURE (Windows 10 2004+): tu lo sigues viendo, la captura no.
    // =====================================================================================
    static class CaptureGuard
    {
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        public static bool Enabled;

        public static void Apply(IntPtr h)
        {
            if (h == IntPtr.Zero) return;
            try { SetWindowDisplayAffinity(h, Enabled ? 0x11u : 0u); } catch { }
        }

        public static void ApplyAll()
        {
            try
            {
                foreach (Form f in Application.OpenForms.Cast<Form>().ToList())
                    if (f.IsHandleCreated && !f.IsDisposed && !(f is Finder) && !(f is QuickLook) && !(f is PrefsForm)) Apply(f.Handle);
            }
            catch { }
        }
    }

    // =====================================================================================
    // Animaciones sincronizadas con la pantalla (60/144/165/240 Hz).
    // Reemplaza al Timer de 15 ms (que en Windows da ~64 fps maximo). Un hilo espera a DwmFlush()
    // (el siguiente refresco del monitor) y pide un frame al hilo de la interfaz. Cuando no hay
    // animacion el hilo queda dormido en un evento: 0 % CPU.
    // =====================================================================================
    class VSyncTicker : IDisposable
    {
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        readonly Control owner;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Thread th;
        volatile bool running, posted, alive = true;
        public event EventHandler Tick;
        public int Interval { get; set; } // compatibilidad con el Timer anterior (no se usa)

        public VSyncTicker(Control owner) { this.owner = owner; }
        public bool Enabled { get { return running; } }

        public void Start()
        {
            if (running) return;
            running = true;
            if (th == null)
            {
                th = new Thread(Loop) { IsBackground = true, Name = "MacDock VSync", Priority = ThreadPriority.AboveNormal };
                th.Start();
            }
            wake.Set();
        }

        public void Stop() { running = false; }

        void Loop()
        {
            while (alive)
            {
                if (!running) { wake.WaitOne(); continue; }
                int hr;
                try { hr = DwmFlush(); } catch { hr = -1; }
                if (hr != 0) Thread.Sleep(7); // DWM no disponible: ~144 fps aproximado
                if (!running || posted) continue;
                if (!owner.IsHandleCreated || owner.IsDisposed) { Thread.Sleep(30); continue; }
                posted = true;
                try { owner.BeginInvoke(new Action(Fire)); }
                catch { posted = false; Thread.Sleep(30); }
            }
        }

        void Fire()
        {
            posted = false;
            if (running && Tick != null) Tick(this, EventArgs.Empty);
        }

        public void Dispose() { alive = false; running = false; wake.Set(); }
    }

    // =====================================================================================
    // Uso de CPU y GPU (NVIDIA via NVML, que viene con el driver) para la barra superior.
    // Muestreo cada 2 s en segundo plano, y solo con la barra visible (nunca con un juego en pantalla completa).
    // =====================================================================================
    static class HwStats
    {
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu, memory; }
        [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] static extern int nvmlInit();
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] static extern int nvmlDeviceGetHandleByIndex(uint i, out IntPtr dev);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint temp);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvmlUtil u);

        static long lastIdle, lastTotal;
        static int nvState; // 0 = sin probar, 1 = ok, -1 = no hay NVIDIA/NVML
        static IntPtr nvDev;
        static int sampling;
        public static int Cpu = -1, Gpu = -1, GpuTemp = -1;
        public static string Text = "";

        public static void SampleAsync(Action onChanged)
        {
            if (Interlocked.CompareExchange(ref sampling, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string before = Text;
                    long idle, kernel, user;
                    if (GetSystemTimes(out idle, out kernel, out user))
                    {
                        long total = kernel + user; // kernel ya incluye idle
                        long dT = total - lastTotal, dI = idle - lastIdle;
                        if (lastTotal != 0 && dT > 0) Cpu = (int)Math.Round(100.0 * (dT - dI) / dT);
                        lastTotal = total; lastIdle = idle;
                    }
                    if (nvState == 0)
                    {
                        try { nvState = (nvmlInit() == 0 && nvmlDeviceGetHandleByIndex(0, out nvDev) == 0) ? 1 : -1; }
                        catch { nvState = -1; }
                    }
                    if (nvState == 1)
                    {
                        try
                        {
                            uint t; NvmlUtil u;
                            if (nvmlDeviceGetUtilizationRates(nvDev, out u) == 0) Gpu = (int)u.gpu;
                            if (nvmlDeviceGetTemperature(nvDev, 0, out t) == 0) GpuTemp = (int)t;
                        }
                        catch { nvState = -1; }
                    }
                    string txt = Cpu >= 0 ? "CPU " + Math.Max(0, Math.Min(100, Cpu)) + "%" : "";
                    if (nvState == 1 && Gpu >= 0) txt += "   GPU " + Gpu + "%" + (GpuTemp > 0 ? " " + GpuTemp + "°" : "");
                    Text = txt;
                    if (txt != before && onChanged != null) onChanged();
                }
                catch { }
                finally { Interlocked.Exchange(ref sampling, 0); }
            });
        }
    }

    // =====================================================================================
    // Utilidades de ventanas compartidas (Mission Control, Alt+Tab, organizar ventanas)
    // =====================================================================================
    static class Wins
    {
        [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool altTab);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out N.RECT r, int size);
        static readonly uint myPid = (uint)Process.GetCurrentProcess().Id;

        // Ventanas de apps (mismo criterio que el dock), en orden Z: la mas reciente primero
        public static List<IntPtr> AppWindows(bool includeMinimized)
        {
            var list = new List<IntPtr>();
            N.EnumWindows((h, l) =>
            {
                if (!N.IsWindowVisible(h)) return true;
                uint pid; N.GetWindowThreadProcessId(h, out pid);
                if (pid == myPid) return true;
                if (N.GetWindow(h, 4) != IntPtr.Zero) return true;            // ventanas con dueno (dialogos)
                if ((N.GetWindowLong(h, -20) & 0x80) != 0) return true;       // tool windows
                if (N.GetWindowTextLength(h) == 0) return true;
                int cloaked; N.DwmGetWindowAttribute(h, 14, out cloaked, 4);
                if (cloaked != 0) return true;
                if (!includeMinimized && N.IsIconic(h)) return true;
                string c = N.ClassOf(h);
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "Windows.UI.Core.CoreWindow") return true;
                list.Add(h);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static void Activate(IntPtr h)
        {
            try
            {
                if (N.IsIconic(h)) N.ShowWindow(h, 9);
                SwitchToThisWindow(h, true);
                N.SetForegroundWindow(h);
            }
            catch { }
        }

        // Mueve la ventana a 'target' (area visible), compensando los bordes invisibles de Windows 10/11
        public static void MoveTo(IntPtr h, Rectangle target)
        {
            if (N.IsZoomed(h)) N.ShowWindow(h, 9);
            N.RECT wr, fr;
            N.GetWindowRect(h, out wr);
            if (DwmGetWindowAttribute(h, 9, out fr, 16) != 0) fr = wr;
            int l = fr.left - wr.left, t = fr.top - wr.top, r = wr.right - fr.right, b = wr.bottom - fr.bottom;
            N.SetWindowPos(h, IntPtr.Zero, target.Left - l, target.Top - t, target.Width + l + r, target.Height + t + b, 0x0004 | 0x0010 | 0x0040);
        }
    }

    // =====================================================================================
    // Organizar ventanas estilo macOS Sequoia (Ctrl + Alt + flechas)
    // =====================================================================================
    static class WindowTiler
    {
        // 0 = mitad izquierda, 1 = mitad derecha, 2 = maximizar, 3 = centrar
        public static void Tile(int mode)
        {
            IntPtr h = N.GetForegroundWindow();
            if (h == IntPtr.Zero) return;
            uint pid; N.GetWindowThreadProcessId(h, out pid);
            if (pid == (uint)Process.GetCurrentProcess().Id) return;
            string c = N.ClassOf(h);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return;
            int st = N.GetWindowLong(h, -16);
            if ((st & 0x00040000) == 0) return; // sin WS_THICKFRAME: no se puede redimensionar
            if (FullscreenApp.IsGameWindow(h, pid)) return;
            var wa = Screen.FromHandle(h).WorkingArea;
            if (mode == 2) { N.ShowWindow(h, 3); return; }
            Rectangle r;
            if (mode == 0) r = new Rectangle(wa.Left, wa.Top, wa.Width / 2, wa.Height);
            else if (mode == 1) r = new Rectangle(wa.Left + wa.Width / 2, wa.Top, wa.Width - wa.Width / 2, wa.Height);
            else
            {
                int w = (int)(wa.Width * 0.7), hh = (int)(wa.Height * 0.8);
                r = new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - hh) / 2, w, hh);
            }
            Wins.MoveTo(h, r);
        }
    }

    // =====================================================================================
    // Base para las vistas a pantalla completa (Mission Control y Launchpad)
    // =====================================================================================
    class OverlayForm : Form
    {
        protected float s; protected bool light;
        protected Color bg, fg, sub, hov;

        public OverlayForm(Screen scr, float scale, bool lightTheme)
        {
            s = scale; light = lightTheme;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = scr.Bounds;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            bg = light ? Color.FromArgb(232, 233, 238) : Color.FromArgb(22, 22, 26);
            fg = light ? Color.FromArgb(20, 20, 22) : Color.FromArgb(242, 242, 245);
            sub = light ? Color.FromArgb(110, 110, 118) : Color.FromArgb(160, 160, 168);
            hov = light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(45, 255, 255, 255);
            BackColor = bg;
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); CaptureGuard.Apply(Handle); }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!IsDisposed) Close(); }
        protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Escape) Close(); }

        public void ShowFront()
        {
            Show();
            IntPtr fgw = N.GetForegroundWindow();
            uint fgThread = N.GetWindowThreadProcessId(fgw, out _dummy);
            uint me = N.GetCurrentThreadId();
            if (fgThread != me) N.AttachThreadInput(fgThread, me, true);
            N.SetForegroundWindow(Handle); N.BringWindowToTop(Handle); Activate();
            if (fgThread != me) N.AttachThreadInput(fgThread, me, false);
        }
        static uint _dummy;

        protected static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
    }

    // =====================================================================================
    // Mission Control: todas las ventanas abiertas en miniatura (miniaturas en vivo de DWM, sin copiar pixeles)
    // =====================================================================================
    class MissionControl : OverlayForm
    {
        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref THUMBPROPS props);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out N.SIZE size);
        [StructLayout(LayoutKind.Sequential)]
        struct THUMBPROPS { public int dwFlags; public N.RECT rcDestination, rcSource; public byte opacity; [MarshalAs(UnmanagedType.Bool)] public bool fVisible, fSourceClientAreaOnly; }

        class Tile { public IntPtr Hwnd, Thumb; public string Title; public RectangleF Cell, Img; }
        readonly List<Tile> tiles = new List<Tile>();
        int hover = -1;
        static MissionControl current;

        public static void Toggle(float s, bool light)
        {
            if (current != null && !current.IsDisposed) { current.Close(); return; }
            current = new MissionControl(Screen.FromPoint(Cursor.Position), s, light);
            current.FormClosed += (o, e) => current = null;
            current.ShowFront();
        }

        MissionControl(Screen scr, float scale, bool lightTheme) : base(scr, scale, lightTheme)
        {
            Text = "Mission Control";
            foreach (var h in Wins.AppWindows(false))
            {
                var sb = Screen.FromHandle(h);
                if (sb.DeviceName != scr.DeviceName) continue; // como en Mac: las ventanas de este monitor
                tiles.Add(new Tile { Hwnd = h, Title = N.TitleOf(h) });
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            foreach (var t in tiles)
            {
                IntPtr th;
                if (DwmRegisterThumbnail(Handle, t.Hwnd, out th) == 0) t.Thumb = th;
            }
            LayoutTiles();
            Invalidate();
        }

        void LayoutTiles()
        {
            int n = tiles.Count;
            if (n == 0) return;
            float pad = 40 * s, top = 60 * s, labelH = 26 * s;
            float areaW = ClientSize.Width - pad * 2, areaH = ClientSize.Height - top - pad;
            int bestCols = 1; float bestScore = 0;
            for (int cols = 1; cols <= n; cols++)
            {
                int rows = (int)Math.Ceiling(n / (float)cols);
                float cw = areaW / cols, ch = areaH / rows - labelH;
                float score = Math.Min(cw / 16f, ch / 10f); // celdas lo mas grandes posible (16:10)
                if (score > bestScore) { bestScore = score; bestCols = cols; }
            }
            int R = (int)Math.Ceiling(n / (float)bestCols);
            float cellW = areaW / bestCols, cellH = areaH / R;
            for (int i = 0; i < n; i++)
            {
                var t = tiles[i];
                int row = i / bestCols, col = i % bestCols;
                int inRow = Math.Min(bestCols, n - row * bestCols);
                float rowOffset = (areaW - inRow * cellW) / 2f;
                t.Cell = new RectangleF(pad + rowOffset + col * cellW, top + row * cellH, cellW, cellH);
                float maxW = cellW - 24 * s, maxH = cellH - labelH - 24 * s;
                float sw = 16, sh = 10;
                N.SIZE src;
                if (t.Thumb != IntPtr.Zero && DwmQueryThumbnailSourceSize(t.Thumb, out src) == 0 && src.cx > 0 && src.cy > 0) { sw = src.cx; sh = src.cy; }
                float k = Math.Min(maxW / sw, maxH / sh); k = Math.Min(k, 1f);
                float w = sw * k, h = sh * k;
                t.Img = new RectangleF(t.Cell.X + (t.Cell.Width - w) / 2, t.Cell.Y + 12 * s + (maxH - h) / 2, w, h);
                if (t.Thumb != IntPtr.Zero)
                {
                    var p = new THUMBPROPS
                    {
                        dwFlags = 0x1 | 0x4 | 0x8 | 0x10, // destino, opacidad, visible, solo-cliente
                        rcDestination = new N.RECT { left = (int)t.Img.Left, top = (int)t.Img.Top, right = (int)t.Img.Right, bottom = (int)t.Img.Bottom },
                        opacity = 255, fVisible = true, fSourceClientAreaOnly = false
                    };
                    DwmUpdateThumbnailProperties(t.Thumb, ref p);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var f = new Font(UiFont.Semi, 13f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fb = new SolidBrush(fg))
            using (var sb2 = new SolidBrush(sub))
            {
                if (tiles.Count == 0)
                {
                    var sf0 = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString("No hay ventanas abiertas en este monitor", f, sb2, ClientRectangle, sf0);
                    return;
                }
                var sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                for (int i = 0; i < tiles.Count; i++)
                {
                    var t = tiles[i];
                    if (i == hover)
                        using (var p = Round(RectangleF.Inflate(t.Img, 6 * s, 6 * s), 10 * s))
                        using (var pen = new Pen(Color.FromArgb(10, 122, 255), 3 * s)) g.DrawPath(pen, p);
                    g.DrawString(t.Title, f, i == hover ? fb : sb2, new RectangleF(t.Cell.X + 8 * s, t.Img.Bottom + 10 * s, t.Cell.Width - 16 * s, 20 * s), sf);
                }
            }
        }

        int HitTile(Point p) { for (int i = 0; i < tiles.Count; i++) if (RectangleF.Inflate(tiles[i].Img, 6 * s, 6 * s).Contains(p)) return i; return -1; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTile(e.Location);
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int h = HitTile(e.Location);
            IntPtr target = h >= 0 ? tiles[h].Hwnd : IntPtr.Zero;
            Close();
            if (target != IntPtr.Zero) Wins.Activate(target);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            foreach (var t in tiles) if (t.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(t.Thumb); t.Thumb = IntPtr.Zero; }
            base.OnFormClosed(e);
        }
    }

    // =====================================================================================
    // Launchpad: todas tus apps en una cuadricula a pantalla completa, con paginas y buscador
    // =====================================================================================
    class Launchpad : OverlayForm
    {
        static Launchpad current;
        static readonly Dictionary<string, Bitmap> IconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        static readonly object IconLock = new object();
        List<Spotlight.AppEntry> apps = new List<Spotlight.AppEntry>(), shown = new List<Spotlight.AppEntry>();
        readonly TextBox box;
        int page, hover = -1, cols = 7, rows = 5;
        float cellW, cellH, gridX, gridY;
        System.Windows.Forms.Timer waitTimer;
        volatile bool closing;

        public static void Toggle(float s, bool light)
        {
            if (current != null && !current.IsDisposed) { current.Close(); return; }
            current = new Launchpad(Screen.FromPoint(Cursor.Position), s, light);
            current.FormClosed += (o, e) => current = null;
            current.ShowFront();
            current.box.Focus();
        }

        Launchpad(Screen scr, float scale, bool lightTheme) : base(scr, scale, lightTheme)
        {
            Text = "Launchpad";
            box = new TextBox
            {
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = light ? Color.White : Color.FromArgb(44, 44, 50),
                ForeColor = fg,
                Font = new Font(UiFont.Reg, 15f * s, FontStyle.Regular, GraphicsUnit.Pixel),
                Width = (int)(320 * s)
            };
            box.Location = new Point((ClientSize.Width - box.Width) / 2, (int)(36 * s));
            box.TextChanged += (o, e) => { page = 0; Filter(); };
            box.KeyDown += (o, e) =>
            {
                if (e.KeyCode == Keys.Enter && shown.Count > 0) { Launch(shown[page * cols * rows < shown.Count ? page * cols * rows : 0]); e.Handled = true; }
                else if (e.KeyCode == Keys.Right && box.Text == "") { NextPage(1); e.Handled = true; }
                else if (e.KeyCode == Keys.Left && box.Text == "") { NextPage(-1); e.Handled = true; }
            };
            Controls.Add(box);
            int availH = ClientSize.Height - (int)(140 * s);
            rows = Math.Max(3, Math.Min(5, (int)(availH / (130 * s))));
            cols = Math.Max(4, Math.Min(8, (int)((ClientSize.Width - 160 * s) / (150 * s))));
            cellW = Math.Min(170 * s, (ClientSize.Width - 160 * s) / cols);
            cellH = availH / (float)rows;
            gridX = (ClientSize.Width - cellW * cols) / 2f;
            gridY = 96 * s;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Spotlight.WarmAppIndex();
            TryLoadApps();
            if (apps.Count == 0)
            {
                waitTimer = new System.Windows.Forms.Timer { Interval = 150 };
                waitTimer.Tick += (o, a) => { if (TryLoadApps()) { waitTimer.Stop(); waitTimer.Dispose(); waitTimer = null; } };
                waitTimer.Start();
            }
        }

        bool TryLoadApps()
        {
            var snap = Spotlight.AppsSnapshot();
            if (snap == null) return false;
            apps = snap;
            Filter();
            LoadIconsAsync();
            return true;
        }

        void Filter()
        {
            string q = box.Text.Trim();
            shown = q == "" ? apps : apps.Where(a => a.Title.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
            hover = -1;
            Invalidate();
        }

        int Pages { get { return Math.Max(1, (int)Math.Ceiling(shown.Count / (float)(cols * rows))); } }
        void NextPage(int d) { int p = Math.Max(0, Math.Min(Pages - 1, page + d)); if (p != page) { page = p; hover = -1; Invalidate(); } }

        void LoadIconsAsync()
        {
            var list = apps.ToList();
            int px = (int)(64 * s) <= 64 ? 64 : 96;
            var th = new Thread(() =>
            {
                int n = 0;
                foreach (var a in list)
                {
                    if (closing) return;
                    lock (IconLock) { if (IconCache.ContainsKey(a.Path)) continue; }
                    Bitmap b = null;
                    try { b = Shell.GetIcon(a.Path, px); } catch { }
                    lock (IconLock) { if (!IconCache.ContainsKey(a.Path)) IconCache[a.Path] = b; else if (b != null) b.Dispose(); }
                    if (++n % 8 == 0 && !closing) try { BeginInvoke(new Action(Invalidate)); } catch { return; }
                }
                if (!closing) try { BeginInvoke(new Action(Invalidate)); } catch { }
            });
            th.IsBackground = true; th.SetApartmentState(ApartmentState.STA); th.Start();
        }

        RectangleF CellRect(int idxInPage) { int r = idxInPage / cols, c = idxInPage % cols; return new RectangleF(gridX + c * cellW, gridY + r * cellH, cellW, cellH); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float icon = Math.Min(72 * s, cellH * 0.55f);
            using (var f = new Font(UiFont.Reg, 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fb = new SolidBrush(fg))
            using (var hb = new SolidBrush(hov))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                if (apps.Count == 0) { g.DrawString("Cargando apps…", f, fb, new RectangleF(0, ClientSize.Height / 2f, ClientSize.Width, 30 * s), sf); return; }
                int start = page * cols * rows;
                for (int i = 0; i < cols * rows && start + i < shown.Count; i++)
                {
                    var a = shown[start + i];
                    var cell = CellRect(i);
                    if (i == hover) using (var p = Round(RectangleF.Inflate(cell, -8 * s, -6 * s), 14 * s)) g.FillPath(hb, p);
                    var ir = new RectangleF(cell.X + (cell.Width - icon) / 2, cell.Y + (cell.Height - icon - 26 * s) / 2, icon, icon);
                    Bitmap b; lock (IconLock) IconCache.TryGetValue(a.Path, out b);
                    if (b != null) { try { g.DrawImage(b, ir); } catch { } }
                    else using (var p = Round(ir, icon * 0.22f)) using (var pb = new SolidBrush(Color.FromArgb(120, 120, 128))) g.FillPath(pb, p);
                    g.DrawString(a.Title, f, fb, new RectangleF(cell.X + 6 * s, ir.Bottom + 8 * s, cell.Width - 12 * s, 20 * s), sf);
                }
                int pages = Pages;
                if (pages > 1)
                {
                    float d = 8 * s, gap = 10 * s, tw = pages * d + (pages - 1) * gap, x = (ClientSize.Width - tw) / 2f, y = ClientSize.Height - 34 * s;
                    for (int p = 0; p < pages; p++)
                        using (var db = new SolidBrush(p == page ? fg : sub)) g.FillEllipse(db, x + p * (d + gap), y, d, d);
                }
            }
        }

        int Hit(Point p)
        {
            int start = page * cols * rows;
            for (int i = 0; i < cols * rows && start + i < shown.Count; i++) if (CellRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = Hit(e.Location); if (h != hover) { hover = h; Invalidate(); } }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); NextPage(e.Delta < 0 ? 1 : -1); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int h = Hit(e.Location);
            if (h >= 0) Launch(shown[page * cols * rows + h]);
            else Close(); // clic en el fondo: cerrar, como en Mac
        }

        void Launch(Spotlight.AppEntry a) { Close(); Spotlight.LaunchApp(a.Path); }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closing = true;
            if (waitTimer != null) { waitTimer.Stop(); waitTimer.Dispose(); }
            base.OnFormClosed(e);
        }
    }

    // =====================================================================================
    // Alt + Tab estilo Mac (OPCIONAL, desactivado por defecto)
    // Un gancho de teclado de bajo nivel en su propio hilo (para no meter retraso aunque la interfaz este ocupada).
    // Se quita por completo en modo gaming, asi que nunca toca la entrada de tus juegos.
    // =====================================================================================
    class MacAltTab
    {
        delegate IntPtr LLProc(int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, LLProc proc, IntPtr mod, uint tid);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
        [DllImport("user32.dll")] static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct KBD { public uint vk, scan, flags, time; public IntPtr extra; }

        readonly Control ui;
        readonly float s; bool light;
        Thread th; uint thId; IntPtr hook; LLProc proc;
        volatile bool active;
        AltTabSwitcher sw;

        public MacAltTab(Control ui, float s, bool light) { this.ui = ui; this.s = s; this.light = light; }
        public bool Running { get { return th != null; } }
        public void SetTheme(bool l) { light = l; }

        public void Start()
        {
            if (th != null) return;
            var ready = new ManualResetEvent(false);
            th = new Thread(() =>
            {
                thId = GetCurrentThreadId();
                proc = HookProc;
                hook = SetWindowsHookEx(13, proc, GetModuleHandle(null), 0); // WH_KEYBOARD_LL
                ready.Set();
                MSG m;
                while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
                if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
            });
            th.IsBackground = true; th.Name = "MacDock AltTab"; th.Priority = ThreadPriority.Highest;
            th.Start();
            ready.WaitOne(2000);
        }

        public void Stop()
        {
            if (th == null) return;
            try { PostThreadMessage(thId, 0x0012, IntPtr.Zero, IntPtr.Zero); } catch { } // WM_QUIT
            th = null;
            active = false;
            try { ui.BeginInvoke(new Action(CloseSwitcher)); } catch { }
        }

        IntPtr HookProc(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                var k = (KBD)Marshal.PtrToStructure(l, typeof(KBD));
                int msg = w.ToInt32();
                bool down = msg == 0x100 || msg == 0x104, up = msg == 0x101 || msg == 0x105;
                bool alt = (k.flags & 0x20) != 0;
                if (k.vk == 0x09 && down && alt && (k.flags & 0x10) == 0) // Tab con Alt (no inyectado)
                {
                    bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                    bool first = !active;
                    active = true;
                    try { ui.BeginInvoke(new Action(() => Step(first, shift ? -1 : 1))); } catch { }
                    return new IntPtr(1);
                }
                if (active && k.vk == 0x1B && down) { active = false; try { ui.BeginInvoke(new Action(CloseSwitcher)); } catch { } return new IntPtr(1); }
                if (active && up && (k.vk == 0x12 || k.vk == 0xA4 || k.vk == 0xA5))
                {
                    active = false;
                    try { ui.BeginInvoke(new Action(Commit)); } catch { }
                }
            }
            return CallNextHookEx(hook, code, w, l);
        }

        void Step(bool first, int dir)
        {
            if (first)
            {
                // Evita que la app active su barra de menu al soltar Alt sin otra tecla (mismo truco que usa el dock)
                N.keybd_event(0xFF, 0, 0, IntPtr.Zero); N.keybd_event(0xFF, 0, 2, IntPtr.Zero);
                CloseSwitcher();
                sw = new AltTabSwitcher(s, light);
                if (sw.Count < 1) { CloseSwitcher(); return; }
                sw.Select(sw.Count > 1 ? (dir > 0 ? 1 : sw.Count - 1) : 0);
                sw.ShowNoActivate();
                return;
            }
            if (sw != null) sw.Select(sw.Selected + dir);
        }

        void Commit()
        {
            if (sw == null) return;
            IntPtr h = sw.SelectedWindow;
            CloseSwitcher();
            if (h != IntPtr.Zero) Wins.Activate(h);
        }

        void CloseSwitcher() { if (sw != null) { try { sw.Close(); sw.Dispose(); } catch { } sw = null; } }
    }

    class AltTabSwitcher : Form
    {
        class App { public string Path, Name; public IntPtr Top; public Bitmap Icon; }
        readonly List<App> apps = new List<App>();
        static readonly Dictionary<string, Bitmap> Icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        readonly float s; readonly bool light;
        public int Selected;

        public AltTabSwitcher(float scale, bool lightTheme)
        {
            s = scale; light = lightTheme;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            TopMost = true; DoubleBuffered = true;
            BackColor = light ? Color.FromArgb(236, 236, 240) : Color.FromArgb(38, 38, 44);
            // Una entrada por app (como en Mac), en orden de uso reciente
            var seen = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in Wins.AppWindows(true))
            {
                uint pid; N.GetWindowThreadProcessId(h, out pid);
                string p = N.ProcessPath(pid);
                if (string.IsNullOrEmpty(p)) continue;
                string key = p.EndsWith("\\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase) ? p + "|" + N.TitleOf(h) : p;
                if (seen.ContainsKey(key)) continue;
                string name = Path.GetFileNameWithoutExtension(p);
                try { var vi = FileVersionInfo.GetVersionInfo(p); if (!string.IsNullOrEmpty(vi.FileDescription)) name = vi.FileDescription; } catch { }
                if (key.Contains("|")) name = N.TitleOf(h);
                var a = new App { Path = p, Name = name, Top = h };
                Bitmap b;
                if (!Icons.TryGetValue(p, out b)) { b = Shell.GetIcon(p, 64); Icons[p] = b; }
                a.Icon = b;
                seen[key] = a; apps.Add(a);
                if (apps.Count >= 14) break;
            }
            float cell = 96 * s;
            int w = (int)(Math.Max(1, apps.Count) * cell + 32 * s), h2 = (int)(cell + 46 * s);
            var scr = Screen.FromPoint(Cursor.Position).Bounds;
            Bounds = new Rectangle(scr.Left + (scr.Width - w) / 2, scr.Top + (scr.Height - h2) / 2, w, h2);
            try { Region = new Region(RoundPath(new RectangleF(0, 0, w, h2), 18 * s)); } catch { }
        }

        public int Count { get { return apps.Count; } }
        public IntPtr SelectedWindow { get { return Selected >= 0 && Selected < apps.Count ? apps[Selected].Top : IntPtr.Zero; } }
        public void Select(int i) { if (apps.Count == 0) return; Selected = ((i % apps.Count) + apps.Count) % apps.Count; Invalidate(); }

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x8000000 | 0x8; return cp; } }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); CaptureGuard.Apply(Handle); }
        public void ShowNoActivate() { Show(); }

        static GraphicsPath RoundPath(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float cell = 96 * s, x0 = 16 * s, y0 = 12 * s, ic = 64 * s;
            using (var f = new Font(UiFont.Reg, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fb = new SolidBrush(light ? Color.FromArgb(20, 20, 22) : Color.FromArgb(240, 240, 244)))
            using (var sel = new SolidBrush(light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(50, 255, 255, 255)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                for (int i = 0; i < apps.Count; i++)
                {
                    var r = new RectangleF(x0 + i * cell, y0, cell, cell);
                    if (i == Selected) using (var p = RoundPath(RectangleF.Inflate(r, -4 * s, -2 * s), 12 * s)) g.FillPath(sel, p);
                    var ir = new RectangleF(r.X + (cell - ic) / 2, r.Y + 8 * s, ic, ic);
                    if (apps[i].Icon != null) try { g.DrawImage(apps[i].Icon, ir); } catch { }
                }
                if (Selected >= 0 && Selected < apps.Count)
                    g.DrawString(apps[Selected].Name, f, fb, new RectangleF(8 * s, y0 + cell + 4 * s, Width - 16 * s, 22 * s), sf);
            }
        }
    }

    // =====================================================================================
    // Aviso pequeno (arriba a la derecha, sin robar el foco)
    // =====================================================================================
    class Toast : Form
    {
        public static void Show(float s, bool light, string title, string body, string actionText, Action action)
        {
            if (FullscreenApp.AnyActive(IntPtr.Zero)) return; // nunca encima de un juego
            var t = new Toast(s, light, title, body, actionText, action);
            t.Show();
        }

        readonly System.Windows.Forms.Timer life = new System.Windows.Forms.Timer { Interval = 15000 };

        Toast(float s, bool light, string title, string body, string actionText, Action action)
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; TopMost = true;
            BackColor = light ? Color.FromArgb(246, 246, 248) : Color.FromArgb(40, 40, 46);
            var fgc = light ? Color.FromArgb(20, 20, 22) : Color.FromArgb(240, 240, 244);
            int w = (int)(340 * s), h = (int)(108 * s);
            var wa = Screen.PrimaryScreen.WorkingArea;
            Bounds = new Rectangle(wa.Right - w - (int)(12 * s), wa.Top + (int)(12 * s), w, h);
            var lt = new Label { Text = title, ForeColor = fgc, Font = new Font(UiFont.Semi, 13f * s, FontStyle.Regular, GraphicsUnit.Pixel), AutoSize = false, Bounds = new Rectangle((int)(14 * s), (int)(10 * s), w - (int)(28 * s), (int)(20 * s)) };
            var lb = new Label { Text = body, ForeColor = fgc, Font = new Font(UiFont.Reg, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel), AutoSize = false, Bounds = new Rectangle((int)(14 * s), (int)(32 * s), w - (int)(28 * s), (int)(36 * s)) };
            Controls.Add(lt); Controls.Add(lb);
            int bx = w - (int)(14 * s);
            if (action != null)
            {
                var ba = MakeBtn(actionText, s, true, light); bx -= ba.Width; ba.Location = new Point(bx, h - ba.Height - (int)(10 * s));
                ba.Click += (o, e) => { Close(); try { action(); } catch (Exception ex) { Program.Log(ex); } };
                Controls.Add(ba); bx -= (int)(8 * s);
            }
            var bc = MakeBtn("Ahora no", s, false, light); bx -= bc.Width; bc.Location = new Point(bx, h - bc.Height - (int)(10 * s));
            bc.Click += (o, e) => Close();
            Controls.Add(bc);
            life.Tick += (o, e) => Close();
            life.Start();
        }

        public static Button MakeBtn(string text, float s, bool primary, bool light)
        {
            var b = new Button
            {
                Text = text, FlatStyle = FlatStyle.Flat, AutoSize = false,
                Font = new Font(UiFont.Reg, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel),
                BackColor = primary ? Color.FromArgb(10, 122, 255) : (light ? Color.FromArgb(225, 225, 230) : Color.FromArgb(62, 62, 70)),
                ForeColor = primary ? Color.White : (light ? Color.FromArgb(20, 20, 22) : Color.FromArgb(240, 240, 244)),
                Height = (int)(28 * s), Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 0;
            b.Width = (int)(TextRenderer.MeasureText(text, b.Font).Width + 26 * s);
            return b;
        }

        protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x8; return cp; } }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnFormClosed(FormClosedEventArgs e) { life.Stop(); life.Dispose(); base.OnFormClosed(e); }
    }
}
