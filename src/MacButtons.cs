using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    // Botones estilo Mac (rojo/amarillo/verde) sobre las ventanas abiertas:
    // - A color en la ventana activa y en gris en las inactivas.
    // - Se ocultan automaticamente si otra ventana tapa la esquina superior derecha de una ventana en segundo plano.
    // - Siguen el movimiento y redimensionado en tiempo real sin lag (hilo principal + verificacion continua).
    // - Compatibles con ventanas normales, WinUI 3, Explorador de Windows 11 y ventanas de Administrador.
    class MacButtons : Form
    {
        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, int flags);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out N.RECT r, int size);

        WinEventProc proc;
        IntPtr hookSys, hookObj, hookLoc;
        readonly Dictionary<IntPtr, ButtonOverlay> overlays = new Dictionary<IntPtr, ButtonOverlay>();
        IntPtr active = IntPtr.Zero;
        Timer syncTimer = new Timer { Interval = 280 };
        int tickCount = 0;
        bool paused, closing, defaultLight, movingWindow;
        DateTime burstUntil = DateTime.MinValue;
        public static readonly uint MyPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        public MacButtons(bool lightTheme)
        {
            defaultLight = lightTheme;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-30000, -30000, 1, 1);
            syncTimer.Tick += (o, e) => SyncTick();
            ButtonOverlay.BurstRequested = () => { if (!IsDisposed) Burst(); };
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x8000000; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        public void SetTheme(bool lightTheme)
        {
            defaultLight = lightTheme;
            foreach (var kv in overlays.ToList()) kv.Value.InvalidateColor();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            N.ShowWindow(Handle, 0);
            proc = OnWinEvent;
            InstallHooks();
            ScanAllWindows();
            syncTimer.Start();
        }

        // Hooks en el hilo principal (WINEVENT_OUTOFCONTEXT = 0).
        // IMPORTANTE (rendimiento): NO se instala un hook global de EVENT_OBJECT_LOCATIONCHANGE, porque Windows lo dispara
        // en CADA movimiento del mouse/caret de cualquier app (miles por segundo con mouses de 1000-8000 Hz).
        // El hook de posicion solo existe mientras se arrastra/redimensiona una ventana y filtrado al PID de esa ventana.
        void InstallHooks()
        {
            if (hookSys == IntPtr.Zero) hookSys = SetWinEventHook(0x0003, 0x0017, IntPtr.Zero, proc, 0, 0, 0);
            if (hookObj == IntPtr.Zero) hookObj = SetWinEventHook(0x8000, 0x8003, IntPtr.Zero, proc, 0, 0, 0);
        }

        void RemoveHooks()
        {
            try
            {
                if (hookSys != IntPtr.Zero) { UnhookWinEvent(hookSys); hookSys = IntPtr.Zero; }
                if (hookObj != IntPtr.Zero) { UnhookWinEvent(hookObj); hookObj = IntPtr.Zero; }
                StopMoveHook();
            }
            catch { }
        }

        void StartMoveHook(IntPtr hwnd)
        {
            StopMoveHook();
            uint pid; N.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || pid == MyPid) return;
            hookLoc = SetWinEventHook(0x800B, 0x800B, IntPtr.Zero, proc, pid, 0, 0);
        }

        void StopMoveHook()
        {
            if (hookLoc != IntPtr.Zero) { try { UnhookWinEvent(hookLoc); } catch { } hookLoc = IntPtr.Zero; }
        }

        // Sincroniza rapido (40 ms) durante un instante tras un cambio (foco, maximizar, Win+Flecha) y luego vuelve a 280 ms.
        void Burst(int ms = 700)
        {
            burstUntil = DateTime.Now.AddMilliseconds(ms);
            if (!paused && !closing && syncTimer.Interval != 40 && !movingWindow) syncTimer.Interval = 40;
        }

        public void SetPaused(bool p)
        {
            if (paused == p) return;
            paused = p;
            if (p)
            {
                // Modo gaming: quitar TODOS los hooks (0 callbacks hacia MacDock mientras juegas)
                syncTimer.Stop();
                RemoveHooks();
                movingWindow = false;
                foreach (var kv in overlays.ToList()) kv.Value.Hide2();
            }
            else if (!closing)
            {
                InstallHooks();
                cachedZOrderRects = GetVisibleZOrderRects();
                foreach (var kv in overlays.ToList()) kv.Value.Place(kv.Key == active, cachedZOrderRects);
                syncTimer.Interval = 280;
                syncTimer.Start();
            }
        }

        void OnWinEvent(IntPtr hk, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
        {
            if (obj != 0 || child != 0 || hwnd == IntPtr.Zero || closing || paused) return;
            try
            {
                ButtonOverlay ov;
                if (ev == 0x800B) // EVENT_OBJECT_LOCATIONCHANGE (solo durante mover / redimensionar, filtrado por PID)
                {
                    if (overlays.TryGetValue(hwnd, out ov))
                        ov.Place(hwnd == active, cachedZOrderRects);
                    return;
                }
                switch (ev)
                {
                    case 0x0003: // EVENT_SYSTEM_FOREGROUND
                        UpdateForeground(hwnd);
                        break;
                    case 0x000A: // EVENT_SYSTEM_MOVESIZESTART
                        movingWindow = true;
                        StartMoveHook(hwnd);
                        if (syncTimer.Interval != 30) syncTimer.Interval = 30;
                        if (overlays.TryGetValue(hwnd, out ov)) ov.Place(hwnd == active, cachedZOrderRects);
                        break;
                    case 0x000B: // EVENT_SYSTEM_MOVESIZEEND
                        movingWindow = false;
                        StopMoveHook();
                        cachedZOrderRects = GetVisibleZOrderRects();
                        if (overlays.TryGetValue(hwnd, out ov)) { ov.InvalidateColor(); ov.Place(hwnd == active, cachedZOrderRects); }
                        Burst(400);
                        break;
                    case 0x0016: // EVENT_SYSTEM_MINIMIZESTART
                    case 0x0017: // EVENT_SYSTEM_MINIMIZEEND
                        if (overlays.TryGetValue(hwnd, out ov)) { ov.InvalidateColor(); ov.Place(hwnd == active, cachedZOrderRects); }
                        Burst();
                        break;
                    case 0x8000: // EVENT_OBJECT_CREATE
                    case 0x8002: // EVENT_OBJECT_SHOW
                        Ensure(hwnd);
                        break;
                    case 0x8001: // EVENT_OBJECT_DESTROY
                    case 0x8003: // EVENT_OBJECT_HIDE
                        Remove(hwnd);
                        break;
                }
            }
            catch { }
        }

        void UpdateForeground(IntPtr fg)
        {
            if (fg != IntPtr.Zero)
            {
                uint pid; N.GetWindowThreadProcessId(fg, out pid);
                if (pid == MyPid) return; // clic en un overlay propio o en el dock: mantener ventana activa real
            }
            if (fg == active) return;
            IntPtr old = active;
            active = fg;
            ButtonOverlay ov;
            // Orden Z fresco: la ventana que pierde el foco debe ocultar sus botones si otra la tapa (antes se saltaba esta verificacion)
            cachedZOrderRects = GetVisibleZOrderRects();
            if (old != IntPtr.Zero && overlays.TryGetValue(old, out ov)) { ov.InvalidateColor(); ov.Place(false, cachedZOrderRects); }
            if (fg != IntPtr.Zero)
            {
                if (!overlays.ContainsKey(fg)) Ensure(fg);
                if (overlays.TryGetValue(fg, out ov)) { ov.InvalidateColor(); ov.Place(true, cachedZOrderRects); }
            }
            Burst();
        }

        List<WinZRect> cachedZOrderRects = new List<WinZRect>();

        // Sincronizacion eficiente: ~280ms en reposo (30ms solo mientras se arrastra/redimensiona una ventana).
        // Evita polling de 25Hz en reposo y mantiene oclusion Z exacta incluso en ventanas de Administrador.
        void SyncTick()
        {
            if (closing || paused) return;
            try
            {
                tickCount++;
                if (!movingWindow && syncTimer.Interval != 280 && DateTime.Now > burstUntil) syncTimer.Interval = 280;
                bool fgChanged = false;
                IntPtr fg = N.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    uint fgPid; N.GetWindowThreadProcessId(fg, out fgPid);
                    if (fgPid != MyPid && fg != active)
                    {
                        UpdateForeground(fg);
                        fgChanged = true;
                    }
                }

                // Buscar ventanas nuevas de respaldo cada ~1.1s en reposo (las nuevas ya llegan al instante via SetWinEventHook)
                if (!movingWindow && syncTimer.Interval == 280 && (tickCount % 4) == 0)
                    ScanAllWindows();

                // Actualizar mapa de oclusion en orden Z solo al cambiar foco o cada ~560ms (o cada 2 ticks al mover)
                if (!fgChanged && ((tickCount % 2) == 0 || cachedZOrderRects.Count == 0))
                    cachedZOrderRects = GetVisibleZOrderRects();

                foreach (var kv in overlays.ToList())
                {
                    IntPtr h = kv.Key;
                    var ov = kv.Value;
                    if (ov.IsDisposed || !IsWindow(h) || !N.IsWindowVisible(h))
                    {
                        Remove(h);
                        continue;
                    }
                    ov.Place(h == active, cachedZOrderRects);
                }
            }
            catch { }
        }

        void ScanAllWindows()
        {
            var all = new List<IntPtr>();
            N.EnumWindows((h, l) => { if (N.IsWindowVisible(h)) all.Add(h); return true; }, IntPtr.Zero);
            foreach (var h in all)
            {
                if (!overlays.ContainsKey(h) && Eligible(h))
                    Ensure(h);
            }
        }

        public struct WinZRect { public IntPtr Hwnd; public Rectangle Rect; public bool Topmost; }

        static List<WinZRect> GetVisibleZOrderRects()
        {
            var list = new List<WinZRect>(24);
            N.EnumWindows((h, l) =>
            {
                if (!N.IsWindowVisible(h) || N.IsIconic(h)) return true;
                uint pid; N.GetWindowThreadProcessId(h, out pid);
                if (pid == MyPid) return true;
                int ex = N.GetWindowLong(h, -20);
                if ((ex & 0x00000020) != 0) return true; // WS_EX_TRANSPARENT (overlays invisibles al clic)
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                string c = N.ClassOf(h);
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" ||
                    c == "Windows.UI.Core.CoreWindow" || c == "XamlExplorerHostIslandWindow") return true;
                N.RECT r;
                if (DwmGetWindowAttribute(h, 9, out r, 16) != 0) N.GetWindowRect(h, out r);
                int w = r.right - r.left, hh = r.bottom - r.top;
                if (w > 40 && hh > 20)
                    list.Add(new WinZRect { Hwnd = h, Rect = new Rectangle(r.left, r.top, w, hh), Topmost = (ex & 0x8) != 0 });
                return true;
            }, IntPtr.Zero);
            return list;
        }

        void Ensure(IntPtr h)
        {
            if (overlays.ContainsKey(h) || GetAncestor(h, 2) != h || !Eligible(h)) return;
            var ov = new ButtonOverlay(h, defaultLight);
            overlays[h] = ov;
            ov.Show();
            ov.Place(h == active, cachedZOrderRects);
        }

        void Remove(IntPtr h)
        {
            ButtonOverlay ov;
            if (!overlays.TryGetValue(h, out ov)) return;
            overlays.Remove(h);
            try { if (!ov.IsDisposed) { ov.Close(); ov.Dispose(); } } catch { }
        }

        // checkProcess=false: version ligera para Place() (cada tick). El chequeo de juego/proceso (OpenProcess) solo se hace
        // una vez al crear el overlay, no 3-4 veces por segundo por cada ventana abierta.
        public static bool Eligible(IntPtr h, bool checkProcess = true)
        {
            if (h == IntPtr.Zero || !IsWindow(h) || !N.IsWindowVisible(h)) return false;
            if (GetAncestor(h, 2) != h) return false;
            uint pid; N.GetWindowThreadProcessId(h, out pid);
            if (pid == MyPid) return false;
            if (checkProcess && FullscreenApp.IsGameWindow(h, pid)) return false;
            int st = N.GetWindowLong(h, -16), ex = N.GetWindowLong(h, -20);
            if ((st & 0x20000) == 0 && (st & 0x10000) == 0) return false; // debe tener minimizar o maximizar
            if ((ex & 0x80) != 0) return false;                           // ignorar ToolWindows
            int cloaked;
            if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
            string c = N.ClassOf(h);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" ||
                c == "Windows.UI.Core.CoreWindow" || c == "XamlExplorerHostIslandWindow" || c == "#32770") return false;
            return true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            closing = true;
            syncTimer.Stop();
            RemoveHooks();
            foreach (var h in overlays.Keys.ToList()) Remove(h);
            base.OnFormClosing(e);
        }
    }

    // Capa de botones de una ventana individual:
    // Usa TopMost con deteccion exacta de oclusion en orden Z para que funcione incluso sobre ventanas de Administrador
    // y nunca flote encima de otra ventana que este por delante.
    class ButtonOverlay : Form
    {
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); CaptureGuard.Apply(Handle); }

        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out N.RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
        [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc, int x, int y);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out N.POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetMenu(IntPtr h);

        readonly IntPtr target;
        readonly bool isElevatedTarget;
        readonly string exeName;
        Rectangle area;
        Color bgColor;
        bool isActive, inside, colorSampled, visibleNow, fallbackLight;
        DateTime createdAt = DateTime.Now;
        float s = 1f;
        Bitmap renderBuf;
        Timer hoverTimer = new Timer { Interval = 50 };

        public ButtonOverlay(IntPtr target, bool defaultLight)
        {
            this.target = target;
            this.fallbackLight = defaultLight;
            // Verificar si la ventana destino corre como Administrador (UIPI bloquea PostMessage hacia procesos elevados)
            this.isElevatedTarget = !N.PostMessage(target, 0x0000, IntPtr.Zero, IntPtr.Zero);
            uint pid; N.GetWindowThreadProcessId(target, out pid);
            string procPath = pid != 0 ? N.ProcessPath(pid) : "";
            this.exeName = string.IsNullOrEmpty(procPath) ? "" : System.IO.Path.GetFileNameWithoutExtension(procPath).ToLowerInvariant();
            this.bgColor = GuessDefaultTitleBarColor(target, defaultLight);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-30000, -30000, 1, 1);

            hoverTimer.Tick += (o, e) =>
            {
                if (IsDisposed || !visibleNow) { inside = false; hoverTimer.Stop(); return; }
                N.POINT p; GetCursorPos(out p);
                if (!area.Contains(p.x, p.y))
                {
                    inside = false;
                    hoverTimer.Stop();
                    Render();
                }
            };
        }

        static Color GuessDefaultTitleBarColor(IntPtr h, bool defLight)
        {
            int dark = 0;
            if (DwmGetWindowAttribute(h, 20, out dark, 4) != 0)
                DwmGetWindowAttribute(h, 19, out dark, 4);
            if (dark != 0) return Color.FromArgb(31, 31, 35);
            return defLight ? Color.FromArgb(240, 240, 244) : Color.FromArgb(31, 31, 35);
        }

        public void InvalidateColor()
        {
            colorSampled = false;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // 0x80000 = WS_EX_LAYERED, 0x80 = WS_EX_TOOLWINDOW, 0x8000000 = WS_EX_NOACTIVATE, 0x8 = WS_EX_TOPMOST
                cp.ExStyle |= 0x80000 | 0x80 | 0x8000000 | 0x8;
                // Si la ventana destino es de Administrador, dejar pasar el clic (WS_EX_TRANSPARENT = 0x20) para que Windows no lo bloquee por UIPI
                if (isElevatedTarget) cp.ExStyle |= 0x20;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        public void Hide2()
        {
            if (!visibleNow) return;
            visibleNow = false;
            inside = false;
            hoverTimer.Stop();
            if (IsHandleCreated && !IsDisposed) N.ShowWindow(Handle, 0);
        }

        // Verifica si alguna ventana situada por delante de 'target' en el orden Z de Windows tapa el rectangulo 'btnRect'
        static bool IsOccludedByWindowAbove(IntPtr target, Rectangle btnRect, List<MacButtons.WinZRect> zOrderRects, bool onlyTopmost = false)
        {
            if (zOrderRects == null) return false;
            var checkRect = new Rectangle(btnRect.X - 2, btnRect.Y - 1, btnRect.Width + 4, btnRect.Height + 2);
            for (int i = 0; i < zOrderRects.Count; i++)
            {
                var item = zOrderRects[i];
                if (item.Hwnd == target) return false; // Llegamos a nuestra ventana sin que ninguna delante la tape
                // Ventana activa: solo la pueden tapar ventanas "siempre visibles" (PiP, Administrador de tareas encima, etc.)
                if (onlyTopmost && !item.Topmost) continue;
                if (item.Rect.IntersectsWith(checkRect)) return true; // Otra ventana encima tapa esta esquina
            }
            return false;
        }

        public void Place(bool activeWin, List<MacButtons.WinZRect> zOrderRects)
        {
            if (IsDisposed) return;
            try
            {
                IntPtr h = target;
                if (!MacButtons.Eligible(h, false) || N.IsIconic(h)) { Hide2(); return; }

                N.RECT fr;
                if (DwmGetWindowAttribute(h, 9, out fr, 16) != 0) N.GetWindowRect(h, out fr);
                var scr = Screen.FromHandle(h);
                if (fr.left <= scr.Bounds.Left && fr.top <= scr.Bounds.Top && fr.right >= scr.Bounds.Right && fr.bottom >= scr.Bounds.Bottom &&
                    (N.GetWindowLong(h, -16) & 0x00C00000) != 0x00C00000)
                {
                    Hide2();
                    return;
                }

                float dpi = 1f;
                try { uint d = N.GetDpiForWindow(h); if (d >= 72) dpi = d / 96f; } catch { }
                s = dpi;

                N.RECT cb, wr;
                N.GetWindowRect(h, out wr);
                DwmGetWindowAttribute(h, 5, out cb, 16);
                string wc = N.ClassOf(h);
                bool zoomed = N.IsZoomed(h);
                bool hasClassicMenuBar = GetMenu(h) != IntPtr.Zero; // Apps Win32 clasicas con barra de menu (ej. Notepad++)
                bool isBrowser = exeName == "chrome" || exeName == "msedge" || exeName == "brave" || exeName == "vivaldi" || exeName == "opera" || exeName == "firefox";
                bool isCompactElectron = exeName == "discord" || exeName == "spotify" || exeName == "steamwebhelper" || exeName == "epicgameslauncher" || exeName == "eadestkop" || exeName == "battle.net" || exeName == "riotclientux" || exeName == "ubisoftconnect";

                int rightMargin = zoomed ? 1 : Math.Max(2, (int)(3 * dpi));
                int w, hh;
                if (hasClassicMenuBar)
                {
                    // Ventana Win32 clasica con barra de menu debajo (ej. Notepad++): 22px de alto
                    w = (int)(122 * dpi);
                    hh = (int)(22 * dpi);
                }
                else if (isCompactElectron)
                {
                    // Apps con barra superior compacta e iconos propios al lado (ej. Discord con icono '?' y Bandeja):
                    // sus 3 botones (- [] X) ocupan solo ~84px de ancho y 28px de alto.
                    w = (int)(86 * dpi);
                    hh = (int)(28 * dpi);
                }
                else if (wc == "Chrome_WidgetWin_1" && !isBrowser)
                {
                    // Otras apps Electron / IDEs (VS Code, Cursor, Slack, Notion, Obsidian, WhatsApp):
                    // barra de 30px de alto y ancho ajustado para no tapar botones de diseño/busqueda a la izquierda.
                    w = (int)(106 * dpi);
                    hh = (int)(30 * dpi);
                }
                else if (wc == "Chrome_WidgetWin_1" || isBrowser)
                {
                    // Navegadores web (Chrome, Edge, Brave): barra de pestañas alta (35px) y ancho exacto de los 3 glifos (- [] X)
                    w = (int)(124 * dpi);
                    hh = (int)(35 * dpi);
                }
                else if (wc == "WinUIDesktopWin32WindowClass" || wc == "ApplicationFrameWindow" || wc == "CASCADIA_HOSTING_WINDOW_CLASS" || wc == "CabinetWClass")
                {
                    // Apps modernas de Windows 11 (Explorador, Terminal, Configuracion)
                    w = (int)(124 * dpi);
                    hh = (int)(33 * dpi);
                }
                else
                {
                    int dwmW = (cb.right > cb.left) ? (cb.right - cb.left) : 0;
                    int dwmH = (cb.bottom > cb.top) ? (cb.bottom - cb.top) : 0;
                    w = dwmW > (int)(75 * dpi) ? Math.Min((int)(130 * dpi), dwmW + (int)(2 * dpi)) : (int)(120 * dpi);
                    hh = Math.Max((int)(28 * dpi), Math.Min((int)(34 * dpi), dwmH));
                }

                int left = Math.Max(fr.left + 40, fr.right - w - rightMargin);
                Rectangle a = new Rectangle(left, fr.top + 1, Math.Max(40, fr.right - rightMargin - left), hh);

                if (a.Width < 40 || a.Height < 14 || fr.right - fr.left < 260) { Hide2(); return; }

                // Si otra ventana está delante y tapa la esquina superior derecha de esta ventana, ocultar el overlay inmediatamente
                if (IsOccludedByWindowAbove(h, a, zOrderRects, activeWin))
                {
                    Hide2();
                    return;
                }

                // Verificar si el mouse salio del boton
                if (inside)
                {
                    N.POINT mp; GetCursorPos(out mp);
                    if (!a.Contains(mp.x, mp.y)) inside = false;
                }

                // Muestrear el color de la barra de titulo SOLO al crearse o al cambiar foco/tema/tamano (evita stalls DWM por GetPixel cada 1.5s)
                bool readyToSample = (DateTime.Now - createdAt).TotalMilliseconds >= 120;
                bool needResample = (!colorSampled && readyToSample) || (activeWin != isActive) || (visibleNow && a.Size != area.Size);

                bool stateSame = visibleNow && a == area && activeWin == isActive && !needResample;
                if (stateSame) return;

                bool onlyMoved = visibleNow && a.Size == area.Size && activeWin == isActive && !needResample;
                area = a;
                isActive = activeWin;

                if (needResample && readyToSample)
                {
                    SampleTitleBarColor(a, dpi);
                }

                if (!visibleNow)
                {
                    visibleNow = true;
                    N.ShowWindow(Handle, 4); // SW_SHOWNOACTIVATE
                }
                // Un solo SetWindowPos (antes se llamaba dos veces cuando solo cambiaba la posicion)
                N.SetWindowPos(Handle, new IntPtr(-1), a.Left, a.Top, a.Width, a.Height, 0x0010 | 0x0200);
                if (!onlyMoved)
                    Render();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void SampleTitleBarColor(Rectangle a, float dpi)
        {
            IntPtr dc = N.GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return;
            try
            {
                int syTop = a.Top + Math.Max(2, (int)(3 * dpi));
                int syMid = a.Top + a.Height / 2;
                int x1 = a.Left - Math.Max(3, (int)(4 * dpi));
                int x2 = a.Left - Math.Max(6, (int)(9 * dpi));
                int x3 = a.Left - Math.Max(10, (int)(14 * dpi));
                int[,] pts = { { x1, syTop }, { x2, syTop }, { x3, syTop }, { x1, syMid }, { x2, syMid } };
                var cols = new List<Color>(5);
                for (int i = 0; i < 5; i++)
                {
                    uint px = GetPixel(dc, pts[i, 0], pts[i, 1]);
                    if (px != 0xFFFFFFFF)
                        cols.Add(Color.FromArgb(255, (int)(px & 0xFF), (int)((px >> 8) & 0xFF), (int)((px >> 16) & 0xFF)));
                }
                if (cols.Count > 0)
                {
                    cols.Sort((c1, c2) => c1.GetBrightness().CompareTo(c2.GetBrightness()));
                    bgColor = cols[cols.Count / 2]; // Mediana inmune a iconos adyacentes
                    colorSampled = true;
                }
            }
            finally { N.ReleaseDC(IntPtr.Zero, dc); }
        }

        PointF Origin()
        {
            return new PointF((area.Width - TrafficLights.Width(s)) / 2f, (area.Height - TrafficLights.D(s)) / 2f);
        }

        void Render()
        {
            if (area.Width <= 0 || area.Height <= 0 || IsDisposed || !IsHandleCreated) return;
            if (renderBuf == null || renderBuf.Width != area.Width || renderBuf.Height != area.Height)
            {
                if (renderBuf != null) renderBuf.Dispose();
                renderBuf = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
            }
            using (var g = Graphics.FromImage(renderBuf))
            {
                g.Clear(bgColor);
                var o = Origin();
                TrafficLights.Draw(g, o.X, o.Y, s, isActive, inside, bgColor.GetBrightness() > 0.55f);
            }
            IntPtr screenDc = N.GetDC(IntPtr.Zero), memDc = N.CreateCompatibleDC(screenDc), hb = renderBuf.GetHbitmap(Color.FromArgb(0)), old = N.SelectObject(memDc, hb);
            try
            {
                var size = new N.SIZE { cx = area.Width, cy = area.Height };
                var src = new N.POINT();
                var dst = new N.POINT { x = area.Left, y = area.Top };
                var bl = new N.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                N.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref bl, 2);
            }
            finally
            {
                N.ReleaseDC(IntPtr.Zero, screenDc);
                N.SelectObject(memDc, old);
                N.DeleteObject(hb);
                N.DeleteDC(memDc);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!inside)
            {
                inside = true;
                Render();
                hoverTimer.Start();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (inside)
            {
                inside = false;
                hoverTimer.Stop();
                Render();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            var o = Origin();
            int i = TrafficLights.Hit(e.Location, o.X, o.Y, s);
            if (i < 0) return;
            IntPtr h = target;
            if (i == 0) N.PostMessage(h, 0x0112, new IntPtr(0xF060), IntPtr.Zero);      // SC_CLOSE
            else if (i == 1) N.PostMessage(h, 0x0112, new IntPtr(0xF020), IntPtr.Zero); // SC_MINIMIZE
            else
            {
                N.RECT fr;
                if (DwmGetWindowAttribute(h, 9, out fr, 16) != 0) N.GetWindowRect(h, out fr);
                var wa = Screen.FromHandle(h).WorkingArea;
                bool max = N.IsZoomed(h) || (fr.left <= wa.Left + 2 && fr.top <= wa.Top + 2 && fr.right >= wa.Right - 2 && fr.bottom >= wa.Bottom - 2);
                N.PostMessage(h, 0x0112, new IntPtr(max ? 0xF120 : 0xF030), IntPtr.Zero); // SC_RESTORE / SC_MAXIMIZE
            }
            if (BurstRequested != null) BurstRequested(); // reposicionar rapido tras maximizar/restaurar
        }

        public static Action BurstRequested;

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            hoverTimer.Stop();
            if (renderBuf != null) { renderBuf.Dispose(); renderBuf = null; }
            base.OnFormClosing(e);
        }
    }
}
