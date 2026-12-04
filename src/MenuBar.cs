using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    // Barra superior estilo Mac: logo (menu del sistema), app activa, y a la derecha Wi-Fi, volumen, bateria, Centro de Control y fecha/hora.
    // Soporta multiples monitores y se dibuja solo cuando algo cambia (casi cero CPU).
    class MenuBar : Form
    {
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); CaptureGuard.Apply(Handle); }

        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr h);

        float s; bool light;
        Screen targetScreen;
        bool isSecondary;
        List<MenuBar> secondaryBars = new List<MenuBar>();
        bool multiMonitor;
        int W, H, X, Y;
        bool full, appBarOn;
        int appBarMsg;
        WinEventProc proc; IntPtr hook;
        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer devChangeTimer;
        string appName = "Escritorio", title = "", lastKey = "", hoverId = "";
        IntPtr fgWnd = IntPtr.Zero;
        RectangleF rLogo, rApp, rWinMenu, rWifi, rVol, rBat, rCc, rSpot, rClock, rTheme, rTray, rStats;
        public Action OpenPreferences;

        // ---- CPU / GPU (opcional) ----
        public bool ShowSystemStats;
        System.Windows.Forms.Timer statsTimer;
        public void SetShowSystemStats(bool on)
        {
            ShowSystemStats = on && !isSecondary;
            if (ShowSystemStats)
            {
                if (statsTimer == null)
                {
                    statsTimer = new System.Windows.Forms.Timer { Interval = 2000 };
                    statsTimer.Tick += (o, e) =>
                    {
                        if (full || IsDisposed) return; // juego en pantalla completa: no se muestrea nada
                        HwStats.SampleAsync(() => { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => Redraw(false))); } catch { } });
                    };
                }
                statsTimer.Start();
                HwStats.SampleAsync(null);
            }
            else if (statsTimer != null) statsTimer.Stop();
            Redraw(true);
        }
        List<KeyValuePair<RectangleF, PeripheralBattery>> rPeriphs = new List<KeyValuePair<RectangleF, PeripheralBattery>>();
        public bool ShowPeripheralBattery = true;
        public Action ToggleTheme;   // lo conecta el dock: cambia claro/oscuro
        public Action<Point, Rectangle> ShowTray; // lo conecta el dock: abre iconos de la bandeja justo debajo de la barra superior
        public Action TogglePeripheralBattery; // lo conecta el dock: activa/desactiva bateria de perifericos
        public Action ToggleDockHidden; // lo conecta el dock: oculta/muestra temporalmente el dock (Modo Reunion)
        public Func<bool> IsDockHidden;
        Bitmap barCanvas;
        Font fBarBold, fBarReg, fBarIcon;
        PeripheralBattery pendingLowAlert;
        Dictionary<string, string> nameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly uint myPid = (uint)Process.GetCurrentProcess().Id;

        public MenuBar(float scale, bool lightTheme, Screen scr = null, bool secondary = false, bool multiMon = true)
        {
            s = scale; light = lightTheme;
            targetScreen = scr ?? Screen.PrimaryScreen;
            isSecondary = secondary;
            multiMonitor = multiMon;
            Text = secondary ? "MacDockMenuBarSec" : "MacDockMenuBar";
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(0, 0, 1, 1);
            appBarMsg = N.RegisterWindowMessage("MacDockMenuBarMsg_" + targetScreen.DeviceName.GetHashCode());
            timer.Interval = 10000;
            timer.Tick += (o, e) =>
            {
                if (!isSecondary && ShowPeripheralBattery && !full) RefreshPeripherals(false);
                Redraw(false);
            };
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x8000000 | 0x8; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        public int BarHeight { get { return (int)Math.Round(26 * s); } }
        public Screen CurrentScreen { get { return targetScreen; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            var b = targetScreen.Bounds;
            W = b.Width; H = BarHeight; X = b.Left; Y = b.Top;
            RegisterAppBar();
            if (!isSecondary)
            {
                proc = OnWinEvent;
                hook = SetWinEventHook(3, 3, IntPtr.Zero, proc, 0, 0, 0);      // EVENT_SYSTEM_FOREGROUND
                NetworkChange.NetworkAvailabilityChanged += (o, a) => { try { SystemStats.InvalidateNetworkCache(); BeginInvoke(new Action(() => { Redraw(true); foreach (var sb in secondaryBars) sb.Redraw(true); })); } catch { } };
                NetworkChange.NetworkAddressChanged += (o, a) => { try { SystemStats.InvalidateNetworkCache(); BeginInvoke(new Action(() => { Redraw(true); foreach (var sb in secondaryBars) sb.Redraw(true); })); } catch { } };
                SyncSecondaryBars();
                PeripheralMonitor.OnChargeComplete = pb =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new Action(() =>
                            {
                                if (!full && !FullscreenApp.AnyActive(Handle))
                                    PeripheralChargePopup.ShowPopup(pb, s, light, targetScreen);
                                else if (pb != null && pb.IsLowBatteryAlert)
                                    pendingLowAlert = pb; // Mostrar apenas termine la partida si sigue en bateria baja
                            }));
                    }
                    catch { }
                };
                if (ShowPeripheralBattery) RefreshPeripherals(true);
            }
            UpdateActive(Win32Fg());
            timer.Start();
        }

        public void SetShowPeripheralBattery(bool on)
        {
            ShowPeripheralBattery = on;
            if (!isSecondary && on) RefreshPeripherals(true);
            Redraw(true);
            foreach (var sb in secondaryBars) { sb.ShowPeripheralBattery = on; sb.Redraw(true); }
        }

        public void RefreshPeripherals(bool force)
        {
            if (isSecondary || !ShowPeripheralBattery || IsDisposed) return;
            PeripheralMonitor.RequestRefreshAsync(force, () =>
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                        BeginInvoke(new Action(() =>
                        {
                            Redraw(true);
                            foreach (var sb in secondaryBars) sb.Redraw(true);
                        }));
                }
                catch { }
            });
        }

        public void SetMultiMonitor(bool on)
        {
            if (isSecondary) return;
            multiMonitor = on;
            SyncSecondaryBars();
        }

        void SyncSecondaryBars()
        {
            if (isSecondary) return;
            foreach (var sb in secondaryBars) { try { sb.Close(); sb.Dispose(); } catch { } }
            secondaryBars.Clear();
            if (!multiMonitor) return;
            foreach (var scr in Screen.AllScreens)
            {
                if (scr.Primary) continue;
                float sc = s;
                var sb = new MenuBar(sc, light, scr, true, false);
                sb.ToggleTheme = ToggleTheme;
                sb.ShowTray = ShowTray;
                sb.TogglePeripheralBattery = TogglePeripheralBattery;
                sb.ToggleDockHidden = ToggleDockHidden;
                sb.IsDockHidden = IsDockHidden;
                sb.ShowPeripheralBattery = ShowPeripheralBattery;
                sb.Show();
                secondaryBars.Add(sb);
            }
        }

        static IntPtr Win32Fg() { return N.GetForegroundWindow(); }

        void OnWinEvent(IntPtr hk, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
        {
            if (obj != 0) return;
            UpdateActive(hwnd);
            foreach (var sb in secondaryBars) sb.UpdateActive(hwnd);
        }

        public void UpdateActive(IntPtr h)
        {
            try
            {
                if (h == IntPtr.Zero || h == Handle) return;
                uint pid; N.GetWindowThreadProcessId(h, out pid);
                if (pid == myPid) return;
                string cls = N.ClassOf(h);
                if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" || cls == "Windows.UI.Core.CoreWindow" || cls == "XamlExplorerHostIslandWindow" || cls == "#32768") return;
                fgWnd = h;
                string path = N.ProcessPath(pid);
                if (cls == "Progman" || cls == "WorkerW") { appName = "Escritorio"; title = ""; }
                else if (path.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase)) { appName = "Explorador"; title = N.TitleOf(h); }
                else { appName = NiceName(path); title = N.TitleOf(h); }
                Redraw(false);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        string NiceName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "App";
            string n;
            if (nameCache.TryGetValue(path, out n)) return n;
            n = Path.GetFileNameWithoutExtension(path);
            try { var vi = FileVersionInfo.GetVersionInfo(path); if (!string.IsNullOrEmpty(vi.FileDescription) && vi.FileDescription.Length < 40) n = vi.FileDescription; } catch { }
            nameCache[path] = n;
            return n;
        }

        public void CheckFullscreenState()
        {
            SetFullOne(FullscreenApp.Active(Handle, targetScreen));
            foreach (var sb in secondaryBars) sb.SetFullOne(FullscreenApp.Active(sb.Handle, sb.targetScreen));
        }

        void SetFullOne(bool f)
        {
            if (f == full) return;
            full = f;
            if (full)
            {
                hoverId = "";
                timer.Stop();
                N.ShowWindow(Handle, 0);
            }
            else
            {
                N.ShowWindow(Handle, 8);
                N.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
                if (!IsDisposed) timer.Start();
                if (!isSecondary && ShowPeripheralBattery) RefreshPeripherals(false);
                if (!isSecondary && pendingLowAlert != null)
                {
                    var pa = pendingLowAlert;
                    pendingLowAlert = null;
                    PeripheralChargePopup.ShowPopup(pa, s, light, targetScreen);
                }
                Redraw(true);
            }
        }

        public void SetFull(bool f)
        {
            CheckFullscreenState();
        }

        public void SetTheme(bool lightTheme)
        {
            light = lightTheme;
            Redraw(true);
            foreach (var sb in secondaryBars) sb.SetTheme(lightTheme);
        }

        // ---------- dibujo ----------
        public void Redraw(bool force)
        {
            if (full || W <= 0 || IsDisposed) return;
            var ps = SystemInformation.PowerStatus;
            bool net = false, isEth = false; string netLbl;
            SystemStats.GetNetworkInfo(out net, out isEth, out netLbl);
            bool isDesk = DeviceProfile.IsDesktop;
            string clock = ClockText();
            bool volMuted; float volLvl = AudioSessions.GetMasterVolume(out volMuted);
            int volBucket = (volMuted || volLvl <= 0.01f) ? 0 : (volLvl < 0.45f ? 1 : 2);
            var periphs = ShowPeripheralBattery ? PeripheralMonitor.GetSnapshot() : null;
            string pKey = ShowPeripheralBattery ? PeripheralMonitor.SnapshotKey(periphs) : "";
            string stats = ShowSystemStats ? HwStats.Text : "";
            string key = stats + "|" + appName + "|" + title + "|" + clock + "|" + (isDesk ? -1 : (int)(ps.BatteryLifePercent * 100)) + ps.PowerLineStatus + "|" + net + "|" + isEth + "|" + light + "|" + volBucket + "|" + pKey + "|" + hoverId;
            if (!force && key == lastKey) return;
            lastKey = key;
            rPeriphs.Clear();

            if (barCanvas == null || barCanvas.Width != W || barCanvas.Height != H)
            {
                if (barCanvas != null) barCanvas.Dispose();
                barCanvas = new Bitmap(W, H, PixelFormat.Format32bppArgb);
            }
            if (fBarBold == null)
            {
                fBarBold = new Font(UiFont.Semi, 13f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                fBarReg = new Font(UiFont.Reg, 13f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                fBarIcon = new Font("Segoe MDL2 Assets", 13f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            }
            var bmp = barCanvas;
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    Color bg = light ? Color.FromArgb(190, 246, 246, 248) : Color.FromArgb(150, 18, 18, 22);
                    Color fg = light ? Color.FromArgb(255, 20, 20, 22) : Color.FromArgb(255, 245, 245, 247);
                    Color dim = light ? Color.FromArgb(150, 20, 20, 22) : Color.FromArgb(160, 245, 245, 247);
                    using (var b = new SolidBrush(bg)) g.FillRectangle(b, 0, 0, W, H);
                    using (var p = new Pen(light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255))) g.DrawLine(p, 0, H - 1, W, H - 1);

                    float cy = H / 2f;
                    var fBold = fBarBold; var fReg = fBarReg; var fIcon = fBarIcon;
                    using (var fgB = new SolidBrush(fg)) using (var dimB = new SolidBrush(dim))
                    {
                        // izquierda: logo + app activa + menu Ventana (macOS Sequoia) + titulo
                        float x = 14 * s;
                        float lq = 5.5f * s, lg = 1.4f * s, ly = cy - lq - lg / 2;
                        rLogo = new RectangleF(x - 8 * s, 0, lq * 2 + lg + 16 * s, H);
                        DrawHoverPill(g, rLogo, "logo");
                        g.FillRectangle(fgB, x, ly, lq, lq); g.FillRectangle(fgB, x + lq + lg, ly, lq, lq);
                        g.FillRectangle(fgB, x, ly + lq + lg, lq, lq); g.FillRectangle(fgB, x + lq + lg, ly + lq + lg, lq, lq);
                        x += lq * 2 + lg + 20 * s;

                        var an = g.MeasureString(appName, fBold);
                        rApp = new RectangleF(x - 7 * s, 0, an.Width + 14 * s, H);
                        DrawHoverPill(g, rApp, "app");
                        g.DrawString(appName, fBold, fgB, x, cy - an.Height / 2);
                        x += an.Width + 14 * s;

                        if (appName != "Escritorio")
                        {
                            var wn = g.MeasureString("Ventana", fReg);
                            rWinMenu = new RectangleF(x - 6 * s, 0, wn.Width + 12 * s, H);
                            DrawHoverPill(g, rWinMenu, "win");
                            g.DrawString("Ventana", fReg, fgB, x, cy - wn.Height / 2);
                            x += wn.Width + 16 * s;
                        }
                        else rWinMenu = RectangleF.Empty;

                        // derecha: reloj, Centro de Control, Spotlight, bateria (solo laptop), volumen, perifericos, red, tema, bandeja
                        float rx = W - 14 * s;
                        var cs = g.MeasureString(clock, fReg);
                        rx -= cs.Width;
                        rClock = new RectangleF(rx - 8 * s, 0, cs.Width + 16 * s, H);
                        DrawHoverPill(g, rClock, "clock");
                        g.DrawString(clock, fReg, fgB, rx, cy - cs.Height / 2);
                        rx -= 16 * s;

                        // Icono Centro de Control estilo macOS (dos interruptores tipo pildora)
                        float ccW = 15 * s, ccH = 12 * s;
                        rx -= ccW;
                        rCc = new RectangleF(rx - 6 * s, 0, ccW + 12 * s, H);
                        DrawHoverPill(g, rCc, "cc");
                        DrawControlCenterIcon(g, rx, cy - ccH / 2, ccW, ccH, fg, s);
                        rx -= 16 * s;

                        // Icono Lupa Spotlight / Inicio estilo macOS
                        string spGlyph = "\uE721";
                        var sps = g.MeasureString(spGlyph, fIcon); rx -= sps.Width;
                        rSpot = new RectangleF(rx - 6 * s, 0, sps.Width + 12 * s, H);
                        DrawHoverPill(g, rSpot, "spot");
                        g.DrawString(spGlyph, fIcon, fgB, rx, cy - sps.Height / 2);
                        rx -= 16 * s;

                        float pct = ps.BatteryLifePercent;
                        if (!isDesk && pct >= 0 && pct <= 1 && ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery)
                        {
                            string pt = (int)Math.Round(pct * 100) + "%";
                            var pts = g.MeasureString(pt, fReg);
                            float bw = 22 * s, bh = 11 * s;
                            float batRight = rx;
                            rx -= bw + 2 * s;
                            float bx = rx;
                            rx -= pts.Width + 3 * s;
                            rBat = new RectangleF(rx - 6 * s, 0, (batRight - rx) + 12 * s, H);
                            DrawHoverPill(g, rBat, "bat");

                            float by = cy - bh / 2;
                            using (var pen = new Pen(dim, Math.Max(1f, 1.1f * s)))
                            using (var path = Round(new RectangleF(bx, by, bw, bh), 3 * s)) g.DrawPath(pen, path);
                            g.FillRectangle(dimB, bx + bw + 0.8f * s, cy - 2.2f * s, 1.6f * s, 4.4f * s);
                            Color fill = pct <= 0.2f ? Color.FromArgb(255, 69, 58) : (ps.PowerLineStatus == PowerLineStatus.Online ? Color.FromArgb(52, 199, 89) : fg);
                            using (var fb = new SolidBrush(fill))
                            using (var path = Round(new RectangleF(bx + 2 * s, by + 2 * s, Math.Max(1.5f * s, (bw - 4 * s) * pct), bh - 4 * s), 1.5f * s)) g.FillPath(fb, path);
                            g.DrawString(pt, fReg, fgB, rx, cy - pts.Height / 2);
                            rx -= 18 * s;
                        }
                        else rBat = RectangleF.Empty;

                        string vol = volBucket == 0 ? "\uE74F" : (volBucket == 1 ? "\uE993" : "\uE767");
                        var vs = g.MeasureString(vol, fIcon); rx -= vs.Width;
                        rVol = new RectangleF(rx - 6 * s, 0, vs.Width + 12 * s, H);
                        DrawHoverPill(g, rVol, "vol");
                        g.DrawString(vol, fIcon, volBucket == 0 ? dimB : fgB, rx, cy - vs.Height / 2);
                        rx -= 16 * s;

                        // Bateria de perifericos inalambricos activos (ej. Corsair HS80 MAX, Glorious Model O 2 PRO, Bluetooth)
                        if (periphs != null && periphs.Count > 0)
                        {
                            for (int pi = periphs.Count - 1; pi >= 0; pi--)
                            {
                                var pb = periphs[pi];
                                string pt = pb.Percent + "%";
                                var pts = g.MeasureString(pt, fReg);
                                float icW = pb.Kind == PeripheralKind.Headset ? 13f * s : 9.5f * s;
                                float boltW = pb.Charging ? 7.5f * s : 0f;
                                float totalW = icW + (pb.Charging ? boltW + 1.5f * s : 0f) + 3.5f * s + pts.Width;
                                rx -= totalW;

                                var pr = new RectangleF(rx - 5 * s, 0, totalW + 10 * s, H);
                                DrawHoverPill(g, pr, "periph:" + pi);

                                Color txtCol = pb.Charging ? Color.FromArgb(52, 199, 89)
                                             : (pb.Percent <= 20 ? Color.FromArgb(255, 69, 58)
                                             : (pb.Percent <= 30 ? Color.FromArgb(255, 159, 10) : fg));
                                Color icCol = pb.Percent <= 20 && !pb.Charging ? Color.FromArgb(255, 69, 58) : fg;

                                float ix = rx;
                                if (pb.Kind == PeripheralKind.Headset)
                                    DrawHeadsetIcon(g, ix, cy - 6f * s, icW, 12f * s, icCol, s);
                                else
                                    DrawMouseIcon(g, ix, cy - 6f * s, icW, 12f * s, icCol, s);
                                ix += icW + 2.5f * s;

                                if (pb.Charging)
                                {
                                    DrawBoltIcon(g, ix, cy - 5.2f * s, boltW, 10.4f * s, Color.FromArgb(52, 199, 89));
                                    ix += boltW + 1f * s;
                                }

                                using (var tb = new SolidBrush(txtCol))
                                    g.DrawString(pt, fReg, tb, ix, cy - pts.Height / 2f);

                                rPeriphs.Add(new KeyValuePair<RectangleF, PeripheralBattery>(pr, pb));
                                rx -= 14 * s;
                            }
                        }

                        string netGlyph = (net && isEth) ? "\uE839" : "\uE701"; // \uE839 = Ethernet LAN, \uE701 = Wi-Fi
                        var ws = g.MeasureString(netGlyph, fIcon); rx -= ws.Width;
                        rWifi = new RectangleF(rx - 6 * s, 0, ws.Width + 12 * s, H);
                        DrawHoverPill(g, rWifi, "wifi");
                        g.DrawString(netGlyph, fIcon, net ? fgB : dimB, rx, cy - ws.Height / 2);
                        if (!net) using (var pen = new Pen(dim, 1.4f * s)) g.DrawLine(pen, rx, cy + ws.Height / 3, rx + ws.Width, cy - ws.Height / 3);
                        rx -= 16 * s;

                        // CPU / GPU (opcional): clic = Administrador de tareas
                        rStats = RectangleF.Empty;
                        if (stats != "")
                        {
                            var sts = g.MeasureString(stats, fReg); rx -= sts.Width;
                            rStats = new RectangleF(rx - 6 * s, 0, sts.Width + 12 * s, H);
                            DrawHoverPill(g, rStats, "stats");
                            g.DrawString(stats, fReg, dimB, rx, cy - sts.Height / 2);
                            rx -= 16 * s;
                        }

                        // sol / luna: en oscuro muestra la luna, en claro el sol. Un clic cambia el modo.
                        string th = light ? "\uE706" : "\uE708";
                        var ts = g.MeasureString(th, fIcon); rx -= ts.Width;
                        rTheme = new RectangleF(rx - 6 * s, 0, ts.Width + 12 * s, H);
                        DrawHoverPill(g, rTheme, "theme");
                        g.DrawString(th, fIcon, fgB, rx, cy - ts.Height / 2);
                        rx -= 16 * s;

                        // v : iconos de la bandeja del sistema (apps en segundo plano, se abren arriba debajo de la barra)
                        string tr = "\uE70D";
                        var trs = g.MeasureString(tr, fIcon); rx -= trs.Width;
                        rTray = new RectangleF(rx - 6 * s, 0, trs.Width + 12 * s, H);
                        DrawHoverPill(g, rTray, "tray");
                        g.DrawString(tr, fIcon, fgB, rx, cy - trs.Height / 2);
                        rx -= 24 * s;

                        // titulo de la ventana, atenuado, en el espacio que sobra
                        if (title != "" && title != appName && rx - x > 80 * s)
                        {
                            string t = title;
                            float maxW = Math.Min(rx - x, W * 0.45f);
                            var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                            g.DrawString(t, fReg, dimB, new RectangleF(x, cy - fReg.Height / 2f - 1, maxW, fReg.Height + 2), sf);
                        }
                    }
                }
                Push(bmp);
            }
        }

        static void DrawControlCenterIcon(Graphics g, float x, float y, float w, float h, Color fg, float s)
        {
            float ph = h * 0.42f;
            using (var pen = new Pen(fg, Math.Max(1f, 1.15f * s)))
            using (var b = new SolidBrush(fg))
            {
                var r1 = new RectangleF(x, y, w, ph);
                var r2 = new RectangleF(x, y + h - ph, w, ph);
                using (var p1 = Round(r1, ph / 2)) g.DrawPath(pen, p1);
                using (var p2 = Round(r2, ph / 2)) g.DrawPath(pen, p2);
                float d = ph - 1.6f * s;
                g.FillEllipse(b, x + w - d - 0.8f * s, y + 0.8f * s, d, d);
                g.FillEllipse(b, x + 0.8f * s, y + h - ph + 0.8f * s, d, d);
            }
        }

        static void DrawHeadsetIcon(Graphics g, float x, float y, float w, float h, Color fg, float s)
        {
            using (var pen = new Pen(fg, Math.Max(1.1f, 1.25f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var b = new SolidBrush(fg))
            {
                // Diadema superior
                g.DrawArc(pen, x + 1.2f * s, y + 0.8f * s, w - 2.4f * s, h * 0.92f, 180, 180);
                // Copas izquierda y derecha
                float cupW = 2.8f * s, cupH = 5.2f * s, cupY = y + h * 0.44f;
                using (var pL = Round(new RectangleF(x + 0.4f * s, cupY, cupW, cupH), 1.2f * s)) g.FillPath(b, pL);
                using (var pR = Round(new RectangleF(x + w - cupW - 0.4f * s, cupY, cupW, cupH), 1.2f * s)) g.FillPath(b, pR);
            }
        }

        static void DrawMouseIcon(Graphics g, float x, float y, float w, float h, Color fg, float s)
        {
            using (var pen = new Pen(fg, Math.Max(1.05f, 1.15f * s)))
            using (var b = new SolidBrush(fg))
            {
                var body = new RectangleF(x + 0.5f * s, y + 0.4f * s, w - 1f * s, h - 0.8f * s);
                using (var p = Round(body, body.Width * 0.46f)) g.DrawPath(pen, p);
                // Rueda central del mouse
                float rw = Math.Max(1.3f, 1.4f * s), rh = 3.0f * s;
                g.FillRectangle(b, x + w / 2f - rw / 2f, y + 2.6f * s, rw, rh);
            }
        }

        static void DrawBoltIcon(Graphics g, float x, float y, float w, float h, Color col)
        {
            PointF[] pts = {
                new PointF(x + w * 0.62f, y),
                new PointF(x + w * 0.12f, y + h * 0.54f),
                new PointF(x + w * 0.48f, y + h * 0.54f),
                new PointF(x + w * 0.36f, y + h),
                new PointF(x + w * 0.88f, y + h * 0.44f),
                new PointF(x + w * 0.52f, y + h * 0.44f)
            };
            using (var b = new SolidBrush(col)) g.FillPolygon(b, pts);
        }

        static string ClockText()
        {
            var n = DateTime.Now;
            string[] d = { "dom", "lun", "mar", "mié", "jue", "vie", "sáb" };
            string[] m = { "ene", "feb", "mar", "abr", "may", "jun", "jul", "ago", "sept", "oct", "nov", "dic" };
            return d[(int)n.DayOfWeek] + " " + n.Day + " " + m[n.Month - 1] + "   " + n.ToString("HH:mm");
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float dd = rad * 2;
            if (dd <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, dd, dd, 180, 90); p.AddArc(r.Right - dd, r.Y, dd, dd, 270, 90);
            p.AddArc(r.Right - dd, r.Bottom - dd, dd, dd, 0, 90); p.AddArc(r.X, r.Bottom - dd, dd, dd, 90, 90);
            p.CloseFigure(); return p;
        }

        void Push(Bitmap bmp)
        {
            IntPtr screenDc = N.GetDC(IntPtr.Zero), memDc = N.CreateCompatibleDC(screenDc), hb = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hb = bmp.GetHbitmap(Color.FromArgb(0)); old = N.SelectObject(memDc, hb);
                var size = new N.SIZE { cx = W, cy = H }; var src = new N.POINT(); var dst = new N.POINT { x = X, y = Y };
                var bl = new N.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                N.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref bl, 2);
            }
            finally
            {
                N.ReleaseDC(IntPtr.Zero, screenDc);
                if (hb != IntPtr.Zero) { N.SelectObject(memDc, old); N.DeleteObject(hb); }
                N.DeleteDC(memDc);
            }
        }

        void DrawHoverPill(Graphics g, RectangleF r, string id)
        {
            if (hoverId != id || r.IsEmpty) return;
            var pill = new RectangleF(r.X + 1f * s, 2.5f * s, Math.Max(4f, r.Width - 2f * s), Math.Max(6f, H - 5.5f * s));
            Color fill = light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(46, 255, 255, 255);
            using (var path = Round(pill, 5f * s))
            using (var b = new SolidBrush(fill))
                g.FillPath(b, path);
        }

        string HitZoneId(Point pt)
        {
            if (rLogo.Contains(pt)) return "logo";
            if (rApp.Contains(pt)) return "app";
            if (!rWinMenu.IsEmpty && rWinMenu.Contains(pt)) return "win";
            if (rClock.Contains(pt)) return "clock";
            if (rCc.Contains(pt)) return "cc";
            if (rSpot.Contains(pt)) return "spot";
            if (!rBat.IsEmpty && rBat.Contains(pt)) return "bat";
            if (rVol.Contains(pt)) return "vol";
            if (rWifi.Contains(pt)) return "wifi";
            if (rTheme.Contains(pt)) return "theme";
            if (!rStats.IsEmpty && rStats.Contains(pt)) return "stats";
            if (rTray.Contains(pt)) return "tray";
            // Nota: rPeriphs se agrega en orden inverso (pi = Count - 1 .. 0)
            int cnt = rPeriphs.Count;
            for (int i = 0; i < cnt; i++)
                if (rPeriphs[i].Key.Contains(pt)) return "periph:" + (cnt - 1 - i);
            return "";
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string id = HitZoneId(e.Location);
            if (id != hoverId)
            {
                hoverId = id;
                Redraw(false);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverId != "")
            {
                hoverId = "";
                Redraw(false);
            }
        }

        // ---------- clics ----------
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (hoverId != "") { hoverId = ""; Redraw(false); }
            try
            {
                if (rTheme.Contains(e.Location)) { if (ToggleTheme != null) ToggleTheme(); }
                else if (!rStats.IsEmpty && rStats.Contains(e.Location)) Process.Start("taskmgr.exe");
                else if (rTray.Contains(e.Location))
                {
                    if (ShowTray != null)
                        ShowTray(new Point(X + (int)(rTray.X + rTray.Width / 2f), Y + H + (int)(6 * s)), targetScreen.Bounds);
                }
                else if (rLogo.Contains(e.Location)) SystemMenu();
                else if (rApp.Contains(e.Location)) AppMenu();
                else if (!rWinMenu.IsEmpty && rWinMenu.Contains(e.Location)) WindowTilingMenu(rWinMenu);
                else if (rSpot.Contains(e.Location)) Spotlight.Toggle(light, s, targetScreen);
                else if (rVol.Contains(e.Location))
                {
                    var anchor = new Point(X + (int)(rVol.X + rVol.Width / 2f), Y + H + (int)(6 * s));
                    AudioOutputPopup.Toggle(s, light, anchor, targetScreen.Bounds, () =>
                    {
                        Redraw(true);
                        foreach (var sb in secondaryBars) sb.Redraw(true);
                    });
                }
                else if (rWifi.Contains(e.Location))
                {
                    var anchor = new Point(X + (int)(rWifi.X + rWifi.Width / 2f) + (int)(166 * s), Y + H + (int)(6 * s));
                    ControlCenter.Toggle(s, light, anchor, targetScreen.Bounds, true, ToggleTheme, 1, () =>
                    {
                        SystemStats.InvalidateNetworkCache();
                        Redraw(true);
                        foreach (var sb in secondaryBars) sb.Redraw(true);
                    });
                }
                else if (rCc.Contains(e.Location) || rBat.Contains(e.Location))
                {
                    var anchor = new Point(X + W - (int)(12 * s), Y + H + (int)(6 * s));
                    ControlCenter.Toggle(s, light, anchor, targetScreen.Bounds, true, ToggleTheme, 0, () =>
                    {
                        SystemStats.InvalidateNetworkCache();
                        Redraw(true);
                        foreach (var sb in secondaryBars) sb.Redraw(true);
                    });
                }
                else if (rClock.Contains(e.Location)) N.PressKeys(0x5B, 0x4E);
                else
                {
                    for (int i = 0; i < rPeriphs.Count; i++)
                    {
                        if (rPeriphs[i].Key.Contains(e.Location))
                        {
                            PeripheralMenu(rPeriphs[i].Value, rPeriphs[i].Key);
                            return;
                        }
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void PeripheralMenu(PeripheralBattery pb, RectangleF rect)
        {
            var m = NewMenu();
            string estado = pb.Charging ? ("Cargando (" + pb.Connection + ")") : ("Conectado · " + pb.Connection);
            var hdr = new ToolStripMenuItem(pb.Name + "  —  " + pb.Percent + "%") { Enabled = false };
            m.Items.Add(hdr);
            var sub = new ToolStripMenuItem(estado) { Enabled = false };
            m.Items.Add(sub);
            m.Items.Add(new ToolStripSeparator());
            Item(m, "Ver tarjeta 3D de estado (" + pb.Name + ")", () =>
            {
                PeripheralChargePopup.ShowPopup(pb, s, light, targetScreen);
            });
            Item(m, "Actualizar batería ahora", () => PeripheralMonitor.RequestRefreshAsync(true, () => { try { BeginInvoke(new Action(() => { Redraw(true); foreach (var sb in secondaryBars) sb.Redraw(true); })); } catch { } }));
            Item(m, "Probar pop-up 3D de carga al 100% (HS80 MAX)", () =>
            {
                var demo = new PeripheralBattery { Kind = PeripheralKind.Headset, Name = "CORSAIR HS80 MAX", Percent = 100, Charging = true, Connection = "USB" };
                PeripheralChargePopup.ShowPopup(demo, s, light, targetScreen);
            });
            Item(m, "Probar alerta 3D de batería baja (15% · HS80 MAX)", () =>
            {
                var demoLow = new PeripheralBattery { Kind = PeripheralKind.Headset, Name = "CORSAIR HS80 MAX", Percent = 15, Charging = false, Connection = "2.4 GHz", IsLowBatteryAlert = true };
                PeripheralChargePopup.ShowPopup(demoLow, s, light, targetScreen);
            });
            if (TogglePeripheralBattery != null)
                Item(m, "Ocultar batería de periféricos", () => TogglePeripheralBattery());
            Show(m, rect);
        }

        ContextMenuStrip NewMenu()
        {
            return MenuStyle.New(light);
        }

        static void Item(ContextMenuStrip m, string text, Action a)
        {
            var mi = new ToolStripMenuItem(text);
            mi.Click += (o, e) => { try { a(); } catch (Exception ex) { Program.Log(ex); } };
            m.Items.Add(mi);
        }

        static bool Confirm(string what)
        {
            return MessageBox.Show("¿Seguro que quieres " + what + "? Guarda tu trabajo antes.", "MacDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        void SystemMenu()
        {
            var m = NewMenu();
            Item(m, "Menú Inicio y Búsqueda (macOS)", () => Spotlight.Toggle(light, s, targetScreen));
            if (ToggleDockHidden != null)
            {
                bool hid = IsDockHidden != null && IsDockHidden();
                Item(m, hid ? "Mostrar Dock (Alt + Shift + D)" : "Ocultar Dock · Modo Reunión (Alt + Shift + D)", () => ToggleDockHidden());
            }
            Item(m, "Acerca de este equipo", () => Process.Start("ms-settings:about"));
            m.Items.Add(new ToolStripSeparator());
            Item(m, "Centro de Control...", () => ControlCenter.Toggle(s, light, new Point(X + (int)(200 * s), Y + H + (int)(6 * s)), targetScreen.Bounds, true, ToggleTheme));
            Item(m, "Configuración", () => Process.Start("ms-settings:"));
            Item(m, "Administrador de tareas", () => Process.Start("taskmgr.exe"));
            Item(m, "Preferencias de MacDock…", () => { if (OpenPreferences != null) OpenPreferences(); });
            m.Items.Add(new ToolStripSeparator());
            Item(m, "Suspender", () => Application.SetSuspendState(PowerState.Suspend, false, false));
            Item(m, "Reiniciar...", () => { if (Confirm("reiniciar")) Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false }); });
            Item(m, "Apagar...", () => { if (Confirm("apagar")) Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false }); });
            m.Items.Add(new ToolStripSeparator());
            Item(m, "Bloquear pantalla", () => N.PressKeys(0x5B, 0x4C));
            Item(m, "Cerrar sesión...", () => { if (Confirm("cerrar sesión")) Process.Start(new ProcessStartInfo("shutdown.exe", "/l") { CreateNoWindow = true, UseShellExecute = false }); });
            Show(m, rLogo);
        }

        void AppMenu()
        {
            IntPtr h = fgWnd;
            if (h == IntPtr.Zero || appName == "Escritorio") return;
            var m = NewMenu();
            AddTilingItems(m, h);
            m.Items.Add(new ToolStripSeparator());
            Item(m, "Minimizar", () => N.ShowWindow(h, 6));
            Item(m, N.IsZoomed(h) ? "Restaurar tamaño" : "Maximizar", () => N.ShowWindow(h, N.IsZoomed(h) ? 9 : 3));
            m.Items.Add(new ToolStripSeparator());
            Item(m, "Cerrar ventana", () => N.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero));
            Show(m, rApp);
        }

        void WindowTilingMenu(RectangleF anchorRect)
        {
            IntPtr h = fgWnd;
            if (h == IntPtr.Zero || appName == "Escritorio") return;
            var m = NewMenu();
            AddTilingItems(m, h);
            m.Items.Add(new ToolStripSeparator());
            Item(m, "Minimizar", () => N.ShowWindow(h, 6));
            Item(m, N.IsZoomed(h) ? "Restaurar tamaño" : "Maximizar", () => N.ShowWindow(h, N.IsZoomed(h) ? 9 : 3));
            Show(m, anchorRect);
        }

        // Acomodo de Ventanas estilo macOS Sequoia (Window Tiling con compensacion de bordes invisibles DWM de Windows 11)
        void AddTilingItems(ContextMenuStrip m, IntPtr h)
        {
            Item(m, "Mitad izquierda", () => TileWindow(h, 1));
            Item(m, "Mitad derecha", () => TileWindow(h, 2));
            Item(m, "Mitad superior", () => TileWindow(h, 3));
            Item(m, "Mitad inferior", () => TileWindow(h, 4));

            var quarters = new ToolStripMenuItem("Cuadrantes (Esquinas)");
            Action<string, int> addQ = (txt, mode) =>
            {
                var qi = new ToolStripMenuItem(txt);
                qi.Click += (o, e) => TileWindow(h, mode);
                quarters.DropDownItems.Add(qi);
            };
            addQ("Superior izquierda", 5);
            addQ("Superior derecha", 6);
            addQ("Inferior izquierda", 7);
            addQ("Inferior derecha", 8);
            m.Items.Add(quarters);

            m.Items.Add(new ToolStripSeparator());
            Item(m, "Centrar ventana (75%)", () => TileWindow(h, 9));
            Item(m, "Ocupar espacio de trabajo (Zoom Mac)", () => TileWindow(h, 10));
            if (Screen.AllScreens.Length > 1)
                Item(m, "Mover al siguiente monitor", () => MoveWindowNextScreen(h));
        }

        static void TileWindow(IntPtr h, int mode)
        {
            try
            {
                if (h == IntPtr.Zero) return;
                if (N.IsIconic(h) || N.IsZoomed(h)) N.ShowWindow(h, 9); // SW_RESTORE
                var scr = Screen.FromHandle(h);
                var wa = scr.WorkingArea;
                int x = wa.Left, y = wa.Top, w = wa.Width, hh = wa.Height;
                int hw = w / 2, hh2 = hh / 2;
                switch (mode)
                {
                    case 1: w = hw; break;                              // Mitad izquierda
                    case 2: x += hw; w = w - hw; break;                 // Mitad derecha
                    case 3: hh = hh2; break;                            // Mitad superior
                    case 4: y += hh2; hh = hh - hh2; break;             // Mitad inferior
                    case 5: w = hw; hh = hh2; break;                    // Superior izquierda
                    case 6: x += hw; w = w - hw; hh = hh2; break;       // Superior derecha
                    case 7: w = hw; y += hh2; hh = hh - hh2; break;     // Inferior izquierda
                    case 8: x += hw; w = w - hw; y += hh2; hh = hh - hh2; break; // Inferior derecha
                    case 9:                                             // Centrar 75%
                        w = (int)(wa.Width * 0.76f);
                        hh = (int)(wa.Height * 0.80f);
                        x = wa.Left + (wa.Width - w) / 2;
                        y = wa.Top + (wa.Height - hh) / 2;
                        break;
                    case 10: break;                                     // Todo el WorkingArea
                }
                SetWindowBoundsCompensated(h, x, y, w, hh);
                N.SetForegroundWindow(h);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void MoveWindowNextScreen(IntPtr h)
        {
            try
            {
                var screens = Screen.AllScreens;
                if (screens.Length < 2) return;
                var cur = Screen.FromHandle(h);
                int idx = 0;
                for (int i = 0; i < screens.Length; i++) if (screens[i].DeviceName == cur.DeviceName) { idx = i; break; }
                var next = screens[(idx + 1) % screens.Length];
                bool wasMax = N.IsZoomed(h);
                if (wasMax || N.IsIconic(h)) N.ShowWindow(h, 9);
                var wa = next.WorkingArea;
                int w = (int)(wa.Width * 0.82f), hh = (int)(wa.Height * 0.82f);
                SetWindowBoundsCompensated(h, wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - hh) / 2, w, hh);
                if (wasMax) N.ShowWindow(h, 3);
                N.SetForegroundWindow(h);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void SetWindowBoundsCompensated(IntPtr h, int x, int y, int w, int hh)
        {
            N.RECT win, ext;
            if (N.GetWindowRect(h, out win) && N.DwmGetWindowAttribute(h, 9, out ext, 16) == 0)
            {
                int dL = ext.left - win.left;
                int dT = ext.top - win.top;
                int dR = win.right - ext.right;
                int dB = win.bottom - ext.bottom;
                if (dL >= 0 && dL < 32 && dR >= 0 && dR < 32 && dB >= 0 && dB < 32)
                {
                    x -= dL; y -= dT; w += dL + dR; hh += dT + dB;
                }
            }
            N.SetWindowPos(h, IntPtr.Zero, x, y, w, hh, 0x0004 | 0x0020);
        }

        void Show(ContextMenuStrip m, RectangleF r)
        {
            N.SetForegroundWindow(Handle);
            m.Show(new Point(X + (int)r.X, Y + H));
        }

        // ---------- reservar el espacio arriba (como Mac) ----------
        void RegisterAppBar()
        {
            var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
            abd.hWnd = Handle; abd.uCallbackMessage = appBarMsg;
            N.SHAppBarMessage(0, ref abd);
            appBarOn = true;
            SetPos();
        }

        void SetPos()
        {
            if (!appBarOn) return;
            var b = targetScreen.Bounds;
            var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
            abd.hWnd = Handle; abd.uEdge = 1;
            abd.rc.left = b.Left; abd.rc.right = b.Right; abd.rc.top = b.Top; abd.rc.bottom = b.Top + BarHeight;
            N.SHAppBarMessage(2, ref abd);
            abd.rc.bottom = abd.rc.top + BarHeight;
            N.SHAppBarMessage(3, ref abd);
        }

        public void ReRegister()
        {
            if (appBarOn) { Unregister(); }
            RegisterAppBar(); Redraw(true);
            foreach (var sb in secondaryBars) sb.ReRegister();
        }

        void Unregister()
        {
            if (!appBarOn) return;
            var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA)); abd.hWnd = Handle;
            N.SHAppBarMessage(1, ref abd);
            appBarOn = false;
        }

        public void OnDisplayChanged()
        {
            if (isSecondary) return;
            targetScreen = Screen.PrimaryScreen;
            var b = targetScreen.Bounds;
            W = b.Width; H = BarHeight; X = b.Left; Y = b.Top;
            SetPos(); Redraw(true);
            SyncSecondaryBars();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == appBarMsg && appBarMsg != 0 && m.WParam.ToInt32() == 1) SetPos();
            else if (m.Msg == 0x0219 && !isSecondary && ShowPeripheralBattery && !full) // WM_DEVICECHANGE (USB conectado/desconectado)
            {
                if (devChangeTimer == null)
                {
                    devChangeTimer = new System.Windows.Forms.Timer { Interval = 900 };
                    devChangeTimer.Tick += (o, e) =>
                    {
                        devChangeTimer.Stop();
                        if (!full) RefreshPeripherals(true);
                        // Segunda lectura de respaldo a los 1.8 s por si Windows tardo en montar las 4 colecciones HID del HS80 MAX
                        var followUp = new System.Windows.Forms.Timer { Interval = 1800 };
                        followUp.Tick += (o2, e2) => { followUp.Stop(); followUp.Dispose(); if (!IsDisposed && !full) RefreshPeripherals(true); };
                        followUp.Start();
                    };
                }
                devChangeTimer.Stop();
                devChangeTimer.Start();
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try
            {
                timer.Stop();
                if (devChangeTimer != null) { devChangeTimer.Stop(); devChangeTimer.Dispose(); devChangeTimer = null; }
                if (hook != IntPtr.Zero) UnhookWinEvent(hook);
                hook = IntPtr.Zero;
                Unregister();
                if (barCanvas != null) { barCanvas.Dispose(); barCanvas = null; }
                if (fBarBold != null) { fBarBold.Dispose(); fBarBold = null; }
                if (fBarReg != null) { fBarReg.Dispose(); fBarReg = null; }
                if (fBarIcon != null) { fBarIcon.Dispose(); fBarIcon = null; }
                foreach (var sb in secondaryBars) { try { sb.Close(); sb.Dispose(); } catch { } }
                secondaryBars.Clear();
            }
            catch { }
            base.OnFormClosing(e);
        }
    }

    // Centro de Control 100% funcional estilo macOS Sonoma / Sequoia (bajo demanda: 0% CPU y 0% impacto en FPS al cerrarse):
    // - Encendido/apagado nativo de Wi-Fi y Bluetooth (WinRT Radio) con estado real.
    // - Subvistas integradas sin abrir ventanas de Windows:
    //   1) Red y Wi-Fi (Ethernet + interruptor Wi-Fi + redes cercanas + conexion y clave integrada)
    //   2) Bluetooth (interruptor real + dispositivos emparejados + conectar/desconectar en 1 clic)
    //   3) Compartir en proximidad (Desactivado / Solo mis dispositivos / Todos cerca)
    //   4) Pantallas (monitores activos, Hz y modos Extender / Duplicar / Solo 1 / Solo 2)
    //   5) Sonido (volumen + selector de salida de audio en 1 clic)
    class ControlCenter : Form
    {
        public static ControlCenter Current;
        static DateTime closedAt = DateTime.MinValue;

        // 0 = Main, 1 = Wifi, 2 = Bluetooth, 3 = Share, 4 = Display, 5 = Audio
        public static void Toggle(float scale, bool light, Point anchor, Rectangle screenBounds, bool fromTop, Action toggleThemeAction, int initialView = 0, Action onStateChanged = null)
        {
            if (Current != null && !Current.IsDisposed)
            {
                bool sameView = Current.viewMode == initialView;
                if (sameView) { Current.Close(); return; }
                Current.SwitchView(initialView);
                Current.Activate();
                return;
            }
            if ((DateTime.Now - closedAt).TotalMilliseconds < 220) return;
            Current = new ControlCenter(scale, light, anchor, screenBounds, fromTop, toggleThemeAction, initialView, onStateChanged);
            Current.FormClosed += (o, e) => { closedAt = DateTime.Now; Current = null; };
            Current.Show();
            Current.Activate();
            N.SetForegroundWindow(Current.Handle);
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

        float s; bool light;
        Action onToggleTheme, onStateChanged;
        int viewMode = 0; // 0=Main, 1=Wifi, 2=Bluetooth, 3=Share, 4=Display, 5=Audio
        int listScroll = 0;
        string statusBanner = "";

        // Estado real del sistema (actualizado asincronamente bajo demanda)
        float volume = 0.5f, brightness = 0.8f;
        bool muted = false, dndOn = false, isDesktop = true, highPerfPlan = false;
        bool hasWifiRadio = false, wifiOn = false, hasBtRadio = false, btOn = false;
        bool ethOn = false, wifiBusy = false, btBusy = false, btActionBusy = false;
        string ethLabel = "Desconectado", wifiConnectedSsid = "";
        int shareMode = 0; // 0=Off, 1=MyDevices, 2=Everyone
        uint dispTopo = DisplayTopologyManager.TopoExtend;
        string mediaTitle = "Reproductor multimedia", mediaApp = "Ahora suena";
        bool mediaPlaying = false;
        int cpuPct = 8, ramPct = 35;
        float ramUsedGb = 6f, ramTotalGb = 16f;

        List<WifiNetworkInfo> wifiNets = new List<WifiNetworkInfo>();
        List<BtDeviceInfo> btDevs = new List<BtDeviceInfo>();
        List<DisplayMonitorInfo> monitors = new List<DisplayMonitorInfo>();
        List<AudioEndpoint> audioDevs = new List<AudioEndpoint>();

        // Entrada de clave Wi-Fi integrada (sin abrir Configuracion de Windows)
        WifiNetworkInfo pwdTargetNet;
        TextBox pwdBox;
        RectangleF rPwdCard, rPwdConnect, rPwdCancel;

        int dragSlider = 0; // 1 = brillo, 2 = volumen
        int hoverPart = 0;  // Main view hover id
        int subHover = -1;  // Subview item hover index (-2=back, -3=toggle, -4=refresh, -5=footer, 0..N=rows)

        // Rectangulos vista principal
        RectangleF rConnCard, rWifiRow, rWifiCircle, rBtRow, rBtCircle, rShareRow, rShareCircle;
        RectangleF rDarkCard, rDndCard, rDispCard;
        RectangleF rBrightCard, rBrightTrack;
        RectangleF rSoundCard, rSoundTrack, rMuteBtn, rAudioOutBtn;
        RectangleF rMediaCard, rPrevBtn, rPlayBtn, rNextBtn;
        RectangleF rFootPower, rFootSnip;

        // Rectangulos subvistas
        RectangleF rSubBack, rSubToggle, rSubRefresh, rSubFooter, rSubSlider, rSubMute;
        List<RectangleF> subRowRects = new List<RectangleF>();

        ControlCenter(float scale, bool lightTheme, Point anchor, Rectangle screen, bool fromTop, Action toggleTheme, int initialView, Action stateChanged)
        {
            s = scale; light = lightTheme; onToggleTheme = toggleTheme; onStateChanged = stateChanged;
            viewMode = initialView;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; KeyPreview = true;
            StartPosition = FormStartPosition.Manual; DoubleBuffered = true;
            BackColor = light ? Color.FromArgb(236, 236, 242) : Color.FromArgb(30, 30, 36);

            int w = (int)(336 * s), h = (int)(436 * s);
            int x = fromTop ? Math.Min(screen.Right - w - (int)(10 * s), Math.Max(screen.Left + (int)(10 * s), anchor.X - w))
                            : Math.Min(screen.Right - w - (int)(10 * s), Math.Max(screen.Left + (int)(10 * s), anchor.X - w / 2));
            int y = fromTop ? anchor.Y : Math.Max(screen.Top + (int)(10 * s), anchor.Y - h - (int)(8 * s));
            Bounds = new Rectangle(x, y, w, h);

            RefreshFastLocalState();
            LayoutMainCards();
            StartAsyncConnectivityRefresh(viewMode == 1, viewMode == 2);
            if (viewMode == 4) RefreshDisplays();
            if (viewMode == 5) RefreshAudioDevices();
        }

        void RefreshFastLocalState()
        {
            isDesktop = DeviceProfile.IsDesktop;
            WifiManager.GetEthernetSummary(out ethOn, out ethLabel);
            shareMode = NearbyShareManager.GetMode();
            volume = AudioSessions.GetMasterVolume(out muted, true);
            brightness = DisplayBrightness.Get();
            MediaControl.GetNowPlaying(out mediaTitle, out mediaApp, out mediaPlaying);
            if (isDesktop)
            {
                SystemStats.SampleCpuAndRam(out cpuPct, out ramPct, out ramUsedGb, out ramTotalGb);
                highPerfPlan = SystemStats.IsHighPerformancePlan();
            }
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings"))
                {
                    if (k != null)
                    {
                        int snd = Convert.ToInt32(k.GetValue("NOC_GLOBAL_SETTING_ALLOW_NOTIFICATION_SOUND", 1));
                        int tst = Convert.ToInt32(k.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", 1));
                        dndOn = (snd == 0 || tst == 0);
                    }
                    else dndOn = false;
                }
            }
            catch { dndOn = false; }
        }

        void StartAsyncConnectivityRefresh(bool scanWifi, bool loadBtDevs)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                bool hw, wo, hb, bo;
                RadioControl.GetStates(out hw, out wo, out hb, out bo);
                bool eth; string elbl;
                WifiManager.GetEthernetSummary(out eth, out elbl);
                string ssid = "";
                List<WifiNetworkInfo> nets = null;
                if (wo && (scanWifi || viewMode == 1 || viewMode == 0))
                    nets = WifiManager.ListNetworks(scanWifi, out ssid);
                List<BtDeviceInfo> bts = null;
                if (bo && (loadBtDevs || viewMode == 2 || viewMode == 0))
                    bts = BluetoothManager.ListDevices();

                SafeUi(() =>
                {
                    hasWifiRadio = hw; wifiOn = wo; hasBtRadio = hb; btOn = bo;
                    ethOn = eth; ethLabel = elbl;
                    wifiConnectedSsid = ssid ?? "";
                    if (nets != null) wifiNets = nets;
                    else if (!wo) { wifiNets = new List<WifiNetworkInfo>(); wifiConnectedSsid = ""; }
                    if (bts != null) btDevs = bts;
                    else if (!bo) btDevs = new List<BtDeviceInfo>();
                    wifiBusy = false; btBusy = false;
                    Invalidate();
                    if (onStateChanged != null) onStateChanged();
                });
            });
        }

        void RefreshDisplays()
        {
            monitors = DisplayTopologyManager.GetMonitors();
            dispTopo = DisplayTopologyManager.GetCurrentTopology();
        }

        void RefreshAudioDevices()
        {
            audioDevs = AudioSessions.GetOutputDevices();
            volume = AudioSessions.GetMasterVolume(out muted, true);
        }

        void SafeUi(Action a)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated) BeginInvoke(a);
            }
            catch { }
        }

        void SwitchView(int next)
        {
            HidePasswordPrompt();
            viewMode = next;
            listScroll = 0;
            subHover = -1;
            hoverPart = 0;
            statusBanner = "";
            if (next == 1)
            {
                if (wifiOn) statusBanner = "Actualizando redes...";
                StartAsyncConnectivityRefresh(true, false);
            }
            else if (next == 2)
            {
                StartAsyncConnectivityRefresh(false, true);
            }
            else if (next == 3)
            {
                shareMode = NearbyShareManager.GetMode();
            }
            else if (next == 4)
            {
                RefreshDisplays();
            }
            else if (next == 5)
            {
                RefreshAudioDevices();
            }
            Invalidate();
        }

        void ShowPasswordPrompt(WifiNetworkInfo net)
        {
            HidePasswordPrompt();
            pwdTargetNet = net;
            statusBanner = "";
            pwdBox = new TextBox
            {
                BorderStyle = BorderStyle.FixedSingle,
                UseSystemPasswordChar = true,
                Font = new Font(UiFont.Reg, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel),
                BackColor = light ? Color.White : Color.FromArgb(52, 52, 62),
                ForeColor = light ? Color.FromArgb(20, 20, 24) : Color.FromArgb(244, 244, 248)
            };
            pwdBox.KeyDown += (o, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SubmitWifiPassword(); }
                else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; HidePasswordPrompt(); Invalidate(); }
            };
            Controls.Add(pwdBox);
            PositionPasswordBox();
            pwdBox.Focus();
            Invalidate();
        }

        void PositionPasswordBox()
        {
            if (pwdBox == null) return;
            float p = 14 * s;
            rPwdCard = new RectangleF(p, 56 * s, Width - p * 2, 128 * s);
            pwdBox.SetBounds((int)(rPwdCard.X + 12 * s), (int)(rPwdCard.Y + 46 * s), (int)(rPwdCard.Width - 24 * s), (int)(24 * s));
            float bw = (rPwdCard.Width - 34 * s) / 2f;
            rPwdCancel = new RectangleF(rPwdCard.X + 12 * s, rPwdCard.Bottom - 38 * s, bw, 28 * s);
            rPwdConnect = new RectangleF(rPwdCancel.Right + 10 * s, rPwdCard.Bottom - 38 * s, bw, 28 * s);
        }

        void HidePasswordPrompt()
        {
            pwdTargetNet = null;
            if (pwdBox != null)
            {
                try { Controls.Remove(pwdBox); pwdBox.Dispose(); } catch { }
                pwdBox = null;
            }
        }

        void SubmitWifiPassword()
        {
            if (pwdTargetNet == null || pwdBox == null) return;
            var target = pwdTargetNet;
            string pass = pwdBox.Text ?? "";
            if (target.Secured && pass.Length < 8)
            {
                statusBanner = "La clave debe tener al menos 8 caracteres";
                Invalidate();
                return;
            }
            HidePasswordPrompt();
            statusBanner = "Conectando a " + target.Ssid + "...";
            Invalidate();
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string err;
                bool ok = WifiManager.ConnectWithPassword(target, pass, out err);
                System.Threading.Thread.Sleep(1600);
                SafeUi(() =>
                {
                    statusBanner = ok ? ("Conectando a " + target.Ssid + "...") : (string.IsNullOrEmpty(err) ? "No se pudo conectar" : err);
                    StartAsyncConnectivityRefresh(false, false);
                });
            });
        }

        void ToggleWifiRadio()
        {
            if (wifiBusy) return;
            wifiBusy = true;
            bool target = !wifiOn;
            statusBanner = target ? "Activando Wi-Fi..." : "Desactivando Wi-Fi...";
            Invalidate();
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                RadioControl.SetState(RadioControl.KindWiFi, target);
                System.Threading.Thread.Sleep(target ? 900 : 350);
                SafeUi(() =>
                {
                    statusBanner = "";
                    StartAsyncConnectivityRefresh(target, false);
                });
            });
        }

        void ToggleBtRadio()
        {
            if (btBusy) return;
            btBusy = true;
            bool target = !btOn;
            statusBanner = target ? "Activando Bluetooth..." : "Desactivando Bluetooth...";
            Invalidate();
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                RadioControl.SetState(RadioControl.KindBluetooth, target);
                System.Threading.Thread.Sleep(target ? 700 : 350);
                SafeUi(() =>
                {
                    statusBanner = "";
                    StartAsyncConnectivityRefresh(false, target);
                });
            });
        }

        void ToggleBtDevice(BtDeviceInfo dev)
        {
            if (btActionBusy || dev == null) return;
            btActionBusy = true;
            bool wantConn = !dev.Connected;
            statusBanner = (wantConn ? "Conectando " : "Desconectando ") + dev.Name + "...";
            Invalidate();
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                BluetoothManager.ToggleConnection(dev);
                System.Threading.Thread.Sleep(1400);
                var updated = BluetoothManager.ListDevices();
                SafeUi(() =>
                {
                    btDevs = updated;
                    btActionBusy = false;
                    statusBanner = "";
                    Invalidate();
                });
            });
        }

        void LayoutMainCards()
        {
            float p = 12 * s, gap = 9 * s;
            float colW = (Width - p * 2 - gap) / 2f;
            float topH = 136 * s;

            rConnCard = new RectangleF(p, p, colW, topH);
            float rh = topH / 3f;
            rWifiRow = new RectangleF(rConnCard.X, rConnCard.Y, colW, rh);
            rBtRow = new RectangleF(rConnCard.X, rConnCard.Y + rh, colW, rh);
            rShareRow = new RectangleF(rConnCard.X, rConnCard.Y + rh * 2, colW, rh);

            float d = 28 * s;
            rWifiCircle = new RectangleF(rWifiRow.X + 8 * s, rWifiRow.Y + (rh - d) / 2f - 2 * s, d + 4 * s, d + 4 * s);
            rBtCircle = new RectangleF(rBtRow.X + 8 * s, rBtRow.Y + (rh - d) / 2f - 2 * s, d + 4 * s, d + 4 * s);
            rShareCircle = new RectangleF(rShareRow.X + 8 * s, rShareRow.Y + (rh - d) / 2f - 2 * s, d + 4 * s, d + 4 * s);

            float rx = p + colW + gap;
            float halfH = (topH - gap) / 2f;
            rDarkCard = new RectangleF(rx, p, colW, halfH);
            float miniW = (colW - gap) / 2f;
            rDndCard = new RectangleF(rx, p + halfH + gap, miniW, halfH);
            rDispCard = new RectangleF(rx + miniW + gap, p + halfH + gap, miniW, halfH);

            float y = p + topH + gap;
            float slCardH = 66 * s;
            rBrightCard = new RectangleF(p, y, Width - p * 2, slCardH);
            rBrightTrack = new RectangleF(rBrightCard.X + 12 * s, rBrightCard.Y + 31 * s, rBrightCard.Width - 24 * s, 24 * s);

            y += slCardH + gap;
            rSoundCard = new RectangleF(p, y, Width - p * 2, slCardH);
            rSoundTrack = new RectangleF(rSoundCard.X + 12 * s, rSoundCard.Y + 31 * s, rSoundCard.Width - 54 * s, 24 * s);
            rMuteBtn = new RectangleF(rSoundTrack.X, rSoundTrack.Y, 28 * s, rSoundTrack.Height);
            rAudioOutBtn = new RectangleF(rSoundCard.Right - 34 * s, rSoundTrack.Y, 24 * s, 24 * s);

            y += slCardH + gap;
            float mediaH = 58 * s;
            rMediaCard = new RectangleF(p, y, Width - p * 2, mediaH);
            float btnSz = 28 * s, btnY = rMediaCard.Y + (mediaH - btnSz) / 2f;
            rNextBtn = new RectangleF(rMediaCard.Right - 10 * s - btnSz, btnY, btnSz, btnSz);
            rPlayBtn = new RectangleF(rNextBtn.X - 4 * s - btnSz, btnY, btnSz, btnSz);
            rPrevBtn = new RectangleF(rPlayBtn.X - 4 * s - btnSz, btnY, btnSz, btnSz);

            y += mediaH + gap;
            rFootPower = new RectangleF(Width - p - 154 * s, y + 1 * s, 88 * s, 25 * s);
            rFootSnip = new RectangleF(Width - p - 60 * s, y + 1 * s, 60 * s, 25 * s);
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80; cp.ClassStyle |= 0x20000; return cp; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            CaptureGuard.Apply(Handle); // ocultar en OBS/TikTok Live si esta activado
            ApplyDwmTheme();
        }

        void ApplyDwmTheme()
        {
            try
            {
                int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4);
                int dark = light ? 0 : 1; DwmSetWindowAttribute(Handle, 20, ref dark, 4);
                int border = light ? 0x00CFCFD6 : 0x00484852; DwmSetWindowAttribute(Handle, 34, ref border, 4);
            }
            catch { }
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Close(); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                if (pwdTargetNet != null) { HidePasswordPrompt(); Invalidate(); }
                else if (viewMode != 0) SwitchView(0);
                else Close();
            }
            base.OnKeyDown(e);
        }

        string BtSummaryLabel()
        {
            if (!hasBtRadio) return "No disponible";
            if (btBusy) return "Cambiando...";
            if (!btOn) return "Desactivado";
            int connCount = 0;
            string firstConn = "";
            for (int i = 0; i < btDevs.Count; i++)
            {
                if (btDevs[i].Connected) { if (connCount == 0) firstConn = btDevs[i].Name; connCount++; }
            }
            if (connCount == 1) return firstConn;
            if (connCount > 1) return connCount + " conectados";
            return "Activado";
        }

        string WifiSummaryLabel()
        {
            if (wifiBusy) return "Cambiando...";
            if (wifiOn && !string.IsNullOrEmpty(wifiConnectedSsid)) return wifiConnectedSsid;
            if (wifiOn && ethOn) return "Activado · LAN";
            if (wifiOn) return "Activado";
            if (ethOn) return ethLabel;
            return "Desactivado";
        }

        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color cardBg = light ? Color.FromArgb(250, 250, 253) : Color.FromArgb(44, 44, 52);
            Color cardBorder = light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255);
            Color fg = light ? Color.FromArgb(24, 24, 28) : Color.FromArgb(242, 242, 246);
            Color sub = light ? Color.FromArgb(118, 118, 128) : Color.FromArgb(156, 156, 168);
            Color blue = Color.FromArgb(10, 132, 255);
            Color green = Color.FromArgb(48, 209, 88);
            Color purple = Color.FromArgb(94, 92, 230);
            Color orange = Color.FromArgb(255, 159, 10);
            Color offCircle = light ? Color.FromArgb(220, 220, 228) : Color.FromArgb(68, 68, 78);

            using (var fTitle = new Font(UiFont.Semi, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fHeader = new Font(UiFont.Semi, 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fSub = new Font(UiFont.Reg, 10.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fMini = new Font(UiFont.Semi, 10.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fIcon = new Font("Segoe MDL2 Assets", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fgB = new SolidBrush(fg)) using (var subB = new SolidBrush(sub))
            {
                if (viewMode != 0)
                {
                    PaintSubview(g, cardBg, cardBorder, fg, sub, blue, green, offCircle, fHeader, fTitle, fSub, fIcon, fgB, subB);
                    return;
                }

                // 1) Tarjeta Conectividad (Wi-Fi / Red, Bluetooth, Compartir) — 100% estado real + toggle en circulo + subvista al hacer clic
                DrawCard(g, rConnCard, cardBg, cardBorder);
                bool wifiActiveUi = wifiOn || ethOn;
                string connTitle = (!wifiOn && ethOn) ? "Ethernet" : "Wi-Fi";
                string connGlyph = (!wifiOn && ethOn) ? "\uE839" : "\uE701";
                Color wifiColor = wifiOn ? blue : (ethOn ? green : offCircle);
                DrawConnRow(g, rWifiRow, connGlyph, connTitle, WifiSummaryLabel(), wifiActiveUi, wifiColor, offCircle, fg, fTitle, fSub, fIcon, hoverPart == 1);
                DrawConnRow(g, rBtRow, "\uE702", "Bluetooth", BtSummaryLabel(), btOn, blue, offCircle, fg, fTitle, fSub, fIcon, hoverPart == 2);
                DrawConnRow(g, rShareRow, "\uE72D", "Compartir", NearbyShareManager.ModeLabel(shareMode), shareMode > 0, blue, offCircle, fg, fTitle, fSub, fIcon, hoverPart == 3);

                // 2) Tarjeta Modo Oscuro / Claro
                DrawCard(g, rDarkCard, cardBg, cardBorder);
                {
                    float d = 30 * s, cx = rDarkCard.X + 12 * s, cy = rDarkCard.Y + (rDarkCard.Height - d) / 2f;
                    using (var cb = new SolidBrush(!light ? blue : orange)) g.FillEllipse(cb, cx, cy, d, d);
                    var sfI = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString(light ? "\uE706" : "\uE708", fIcon, Brushes.White, new RectangleF(cx, cy, d, d), sfI);
                    g.DrawString(light ? "Modo claro" : "Modo oscuro", fTitle, fgB, cx + d + 10 * s, cy + 1 * s);
                    g.DrawString("Cambiar tema", fSub, subB, cx + d + 10 * s, cy + 16 * s);
                }

                // 3) Mini tarjetas: Enfoque (No molestar) y Pantallas
                DrawMiniCard(g, rDndCard, "\uE708", "Enfoque", dndOn, purple, cardBg, cardBorder, fg, fMini, fIcon);
                DrawMiniCard(g, rDispCard, "\uE7F4", "Pantallas", false, blue, cardBg, cardBorder, fg, fMini, fIcon);

                // 4) Tarjeta Pantalla (Brillo)
                DrawCard(g, rBrightCard, cardBg, cardBorder);
                g.DrawString(isDesktop ? "Pantalla (Monitor)" : "Pantalla", fTitle, fgB, rBrightCard.X + 12 * s, rBrightCard.Y + 8 * s);
                g.DrawString((int)Math.Round(brightness * 100) + "%", fSub, subB, rBrightCard.Right - 42 * s, rBrightCard.Y + 9 * s);
                DrawPillSlider(g, rBrightTrack, brightness, "\uE706", fIcon, light);

                // 5) Tarjeta Sonido (Volumen + Selector de Salida integrado)
                DrawCard(g, rSoundCard, cardBg, cardBorder);
                g.DrawString("Sonido", fTitle, fgB, rSoundCard.X + 12 * s, rSoundCard.Y + 8 * s);
                g.DrawString(muted ? "Silenciado" : ((int)Math.Round(volume * 100) + "%"), fSub, subB, rSoundCard.Right - (muted ? 68 * s : 42 * s), rSoundCard.Y + 9 * s);
                string vGlyph = (muted || volume <= 0.01f) ? "\uE74F" : (volume < 0.45f ? "\uE993" : "\uE767");
                DrawPillSlider(g, rSoundTrack, muted ? 0f : volume, vGlyph, fIcon, light);
                using (var ob = new SolidBrush(hoverPart == 7 ? blue : offCircle)) g.FillEllipse(ob, rAudioOutBtn);
                var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using (var ab = new SolidBrush(hoverPart == 7 ? Color.White : fg)) g.DrawString("\uE7F5", fIcon, ab, rAudioOutBtn, sfC);

                // 6) Tarjeta "Ahora suena" (Controles Multimedia)
                DrawCard(g, rMediaCard, cardBg, cardBorder);
                {
                    float d = 36 * s, cx = rMediaCard.X + 11 * s, cy = rMediaCard.Y + (rMediaCard.Height - d) / 2f;
                    using (var mb = new SolidBrush(mediaPlaying ? Color.FromArgb(255, 55, 95) : offCircle))
                        using (var mp = Round(new RectangleF(cx, cy, d, d), 8 * s)) g.FillPath(mb, mp);
                    g.DrawString("\uEC4F", fIcon, mediaPlaying ? Brushes.White : fgB, new RectangleF(cx, cy, d, d), sfC);

                    float tx = cx + d + 10 * s, maxTw = Math.Max(40 * s, rPrevBtn.X - tx - 6 * s);
                    var sfEll = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                    g.DrawString(mediaTitle, fTitle, fgB, new RectangleF(tx, cy + 2 * s, maxTw, 18 * s), sfEll);
                    g.DrawString(mediaApp, fSub, subB, new RectangleF(tx, cy + 19 * s, maxTw, 16 * s), sfEll);

                    DrawCircleIconBtn(g, rPrevBtn, "\uE892", hoverPart == 4, offCircle, fgB, fIcon);
                    DrawCircleIconBtn(g, rPlayBtn, mediaPlaying ? "\uE769" : "\uE768", hoverPart == 5, offCircle, fgB, fIcon);
                    DrawCircleIconBtn(g, rNextBtn, "\uE893", hoverPart == 6, offCircle, fgB, fIcon);
                }

                // 7) Pie Adaptativo: PC de Escritorio vs Laptop
                if (isDesktop)
                {
                    string statTxt = string.Format("CPU {0}% · RAM {1:0.0}/{2:0} GB", cpuPct, ramUsedGb, ramTotalGb);
                    g.DrawString(statTxt, fSub, subB, 14 * s, rFootSnip.Y + 5 * s);
                    DrawPillButton(g, rFootPower, highPerfPlan ? "⚡ Turbo ON" : "Equilibrado", highPerfPlan ? green : cardBg, cardBorder, highPerfPlan ? Brushes.White : fgB, fSub);
                }
                else
                {
                    var ps = SystemInformation.PowerStatus;
                    float pct = ps.BatteryLifePercent;
                    string batTxt = (pct >= 0 && pct <= 1 && ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery)
                        ? ("Batería " + (int)Math.Round(pct * 100) + "% · " + (ps.PowerLineStatus == PowerLineStatus.Online ? "Cargando" : "Batería"))
                        : "Modo Laptop";
                    g.DrawString(batTxt, fSub, subB, 14 * s, rFootSnip.Y + 5 * s);
                    DrawPillButton(g, rFootPower, "Win + A", cardBg, cardBorder, fgB, fSub);
                }
                DrawPillButton(g, rFootSnip, "Captura", cardBg, cardBorder, fgB, fSub);
            }
        }

        void PaintSubview(Graphics g, Color cardBg, Color cardBorder, Color fg, Color sub, Color blue, Color green, Color offCircle,
            Font fHeader, Font fTitle, Font fSub, Font fIcon, Brush fgB, Brush subB)
        {
            subRowRects.Clear();
            rSubToggle = RectangleF.Empty;
            rSubRefresh = RectangleF.Empty;
            rSubFooter = RectangleF.Empty;
            rSubSlider = RectangleF.Empty;
            rSubMute = RectangleF.Empty;

            float p = 12 * s;
            var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            var sfEll = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            Color hovFill = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
            Color sepCol = light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255);

            // Cabecera de subvista estilo macOS: [<] Titulo      [↻] [Switch]
            rSubBack = new RectangleF(p, p, 28 * s, 28 * s);
            if (subHover == -2) using (var hb = new SolidBrush(hovFill)) g.FillEllipse(hb, rSubBack);
            g.DrawString("\uE76B", fIcon, fgB, rSubBack, sfC);

            string hdr = viewMode == 1 ? "Red y Wi-Fi"
                       : viewMode == 2 ? "Bluetooth"
                       : viewMode == 3 ? "Compartir en proximidad"
                       : viewMode == 4 ? "Pantallas"
                       : "Salida de audio";
            g.DrawString(hdr, fHeader, fgB, rSubBack.Right + 6 * s, p + 5 * s);

            if (viewMode == 1 || viewMode == 2)
            {
                bool swOn = viewMode == 1 ? wifiOn : btOn;
                bool hasRad = viewMode == 1 ? hasWifiRadio : hasBtRadio;
                if (hasRad)
                {
                    rSubToggle = new RectangleF(Width - p - 42 * s, p + 3 * s, 42 * s, 22 * s);
                    DrawMacSwitch(g, rSubToggle, swOn, blue, offCircle);
                }
                rSubRefresh = new RectangleF((rSubToggle.IsEmpty ? Width - p : rSubToggle.X - 6 * s) - 26 * s, p + 1 * s, 26 * s, 26 * s);
                if (subHover == -4) using (var hb = new SolidBrush(hovFill)) g.FillEllipse(hb, rSubRefresh);
                g.DrawString("\uE72C", fIcon, subB, rSubRefresh, sfC);
            }

            float y = p + 34 * s;
            using (var pen = new Pen(sepCol, 1f)) g.DrawLine(pen, p, y, Width - p, y);
            y += 8 * s;

            using (var blueB = new SolidBrush(blue))
            {
                if (!string.IsNullOrEmpty(statusBanner))
                {
                    g.DrawString(statusBanner, fSub, blueB, new RectangleF(p + 2 * s, y, Width - p * 2, 16 * s), sfEll);
                    y += 18 * s;
                }

            if (viewMode == 1) // ---- SUBVISTA RED Y WI-FI ----
            {
                if (pwdTargetNet != null)
                {
                    PositionPasswordBox();
                    DrawCard(g, rPwdCard, cardBg, cardBorder);
                    g.DrawString("Contraseña para \"" + pwdTargetNet.Ssid + "\"", fTitle, fgB, new RectangleF(rPwdCard.X + 12 * s, rPwdCard.Y + 12 * s, rPwdCard.Width - 24 * s, 20 * s), sfEll);
                    g.DrawString("Se guardará el perfil de red en Windows", fSub, subB, rPwdCard.X + 12 * s, rPwdCard.Y + 29 * s);
                    DrawPillButton(g, rPwdCancel, "Cancelar", offCircle, cardBorder, fgB, fTitle);
                    DrawPillButton(g, rPwdConnect, "Conectar", blue, blue, Brushes.White, fTitle);
                    return;
                }

                if (ethOn)
                {
                    var rEth = new RectangleF(p, y, Width - p * 2, 38 * s);
                    DrawCard(g, rEth, cardBg, cardBorder);
                    float d = 24 * s;
                    using (var cb = new SolidBrush(green)) g.FillEllipse(cb, rEth.X + 10 * s, rEth.Y + (rEth.Height - d) / 2f, d, d);
                    g.DrawString("\uE839", fIcon, Brushes.White, new RectangleF(rEth.X + 10 * s, rEth.Y + (rEth.Height - d) / 2f, d, d), sfC);
                    g.DrawString("Ethernet conectado", fTitle, fgB, rEth.X + 42 * s, rEth.Y + 5 * s);
                    g.DrawString(ethLabel, fSub, subB, rEth.X + 42 * s, rEth.Y + 20 * s);
                    y += 44 * s;
                }

                if (!hasWifiRadio)
                {
                    g.DrawString("No se detectó adaptador Wi-Fi activo.", fSub, subB, p + 4 * s, y + 12 * s);
                }
                else if (!wifiOn)
                {
                    var rEmpty = new RectangleF(p, y + 8 * s, Width - p * 2, 74 * s);
                    DrawCard(g, rEmpty, cardBg, cardBorder);
                    g.DrawString("Wi-Fi desactivado", fTitle, fgB, rEmpty.X + 14 * s, rEmpty.Y + 16 * s);
                    g.DrawString("Activa el interruptor superior para buscar y\nconectarte a redes Wi-Fi cercanas aquí mismo.", fSub, subB, rEmpty.X + 14 * s, rEmpty.Y + 35 * s);
                }
                else
                {
                    g.DrawString("Redes Wi-Fi cercanas", fSub, subB, p + 4 * s, y);
                    y += 18 * s;
                    float rowH = 40 * s;
                    int maxVisible = Math.Max(1, (int)((Height - y - 12 * s) / (rowH + 3 * s)));
                    int maxScroll = Math.Max(0, wifiNets.Count - maxVisible);
                    if (listScroll > maxScroll) listScroll = maxScroll;

                    if (wifiNets.Count == 0)
                    {
                        g.DrawString("Escaneando redes disponibles...", fSub, subB, p + 6 * s, y + 10 * s);
                    }
                    else
                    {
                        for (int idx = listScroll; idx < wifiNets.Count && (idx - listScroll) < maxVisible; idx++)
                        {
                            var net = wifiNets[idx];
                            var rr = new RectangleF(p, y, Width - p * 2, rowH);
                            subRowRects.Add(rr);
                            DrawCard(g, rr, subHover == idx ? (light ? Color.FromArgb(238, 240, 248) : Color.FromArgb(56, 56, 66)) : cardBg, cardBorder);

                            float d = 26 * s, cx = rr.X + 9 * s, cy = rr.Y + (rowH - d) / 2f;
                            using (var cb = new SolidBrush(net.Connected ? blue : offCircle)) g.FillEllipse(cb, cx, cy, d, d);
                            using (var ib = new SolidBrush(net.Connected ? Color.White : fg))
                                g.DrawString(WifiSignalGlyph(net.Signal), fIcon, ib, new RectangleF(cx, cy, d, d), sfC);

                            float tx = cx + d + 9 * s;
                            float maxTw = rr.Right - tx - 44 * s;
                            g.DrawString(net.Ssid, fTitle, fgB, new RectangleF(tx, rr.Y + 5 * s, maxTw, 17 * s), sfEll);
                            string meta = net.Connected ? ("Conectada · " + net.Signal + "% · Clic para desconectar")
                                        : (net.HasProfile ? ("Guardada · " + net.Signal + "%") : ((net.Secured ? "Protegida · " : "Abierta · ") + net.Signal + "%"));
                            g.DrawString(meta, fSub, net.Connected ? blueB : subB, new RectangleF(tx, rr.Y + 21 * s, maxTw + 20 * s, 15 * s), sfEll);

                            if (net.Connected) DrawCheckmark(g, rr.Right - 20 * s, rr.Y + rowH / 2f, blue);
                            else if (net.Secured) g.DrawString("\uE72E", fIcon, subB, new RectangleF(rr.Right - 26 * s, rr.Y, 20 * s, rowH), sfC);

                            y += rowH + 3 * s;
                        }
                    }
                }
            }
            else if (viewMode == 2) // ---- SUBVISTA BLUETOOTH ----
            {
                if (!hasBtRadio)
                {
                    g.DrawString("No se detectó adaptador Bluetooth.", fSub, subB, p + 4 * s, y + 12 * s);
                }
                else if (!btOn)
                {
                    var rEmpty = new RectangleF(p, y + 8 * s, Width - p * 2, 74 * s);
                    DrawCard(g, rEmpty, cardBg, cardBorder);
                    g.DrawString("Bluetooth desactivado", fTitle, fgB, rEmpty.X + 14 * s, rEmpty.Y + 16 * s);
                    g.DrawString("Activa el interruptor superior para encender\nel radio y conectar tus dispositivos aquí mismo.", fSub, subB, rEmpty.X + 14 * s, rEmpty.Y + 35 * s);
                }
                else
                {
                    g.DrawString("Dispositivos emparejados (clic para conectar/desconectar)", fSub, subB, p + 4 * s, y);
                    y += 18 * s;
                    float rowH = 44 * s;
                    float footSpace = 38 * s;
                    int maxVisible = Math.Max(1, (int)((Height - y - footSpace) / (rowH + 4 * s)));
                    int maxScroll = Math.Max(0, btDevs.Count - maxVisible);
                    if (listScroll > maxScroll) listScroll = maxScroll;

                    if (btDevs.Count == 0)
                    {
                        g.DrawString("No hay dispositivos emparejados aún.", fSub, subB, p + 6 * s, y + 12 * s);
                    }
                    else
                    {
                        for (int idx = listScroll; idx < btDevs.Count && (idx - listScroll) < maxVisible; idx++)
                        {
                            var d = btDevs[idx];
                            var rr = new RectangleF(p, y, Width - p * 2, rowH);
                            subRowRects.Add(rr);
                            DrawCard(g, rr, subHover == idx ? (light ? Color.FromArgb(238, 240, 248) : Color.FromArgb(56, 56, 66)) : cardBg, cardBorder);

                            float cd = 28 * s, cx = rr.X + 10 * s, cy = rr.Y + (rowH - cd) / 2f;
                            using (var cb = new SolidBrush(d.Connected ? blue : offCircle)) g.FillEllipse(cb, cx, cy, cd, cd);
                            using (var ib = new SolidBrush(d.Connected ? Color.White : fg))
                                g.DrawString(d.Glyph, fIcon, ib, new RectangleF(cx, cy, cd, cd), sfC);

                            float tx = cx + cd + 10 * s;
                            float maxTw = rr.Right - tx - 28 * s;
                            g.DrawString(d.Name, fTitle, fgB, new RectangleF(tx, rr.Y + 6 * s, maxTw, 18 * s), sfEll);
                            string stTxt = d.Connected ? ("Conectado · " + d.KindLabel) : ("No conectado · " + d.KindLabel);
                            g.DrawString(stTxt, fSub, d.Connected ? blueB : subB, new RectangleF(tx, rr.Y + 23 * s, maxTw, 15 * s), sfEll);

                            if (d.Connected) DrawCheckmark(g, rr.Right - 20 * s, rr.Y + rowH / 2f, blue);
                            y += rowH + 4 * s;
                        }
                    }

                    rSubFooter = new RectangleF(p, Height - 36 * s, Width - p * 2, 26 * s);
                    if (subHover == -5)
                        using (var fp = Round(rSubFooter, 8 * s)) using (var hb = new SolidBrush(hovFill)) g.FillPath(hb, fp);
                    g.DrawString("+ Emparejar dispositivo nuevo...", fSub, subB, rSubFooter, sfC);
                }
            }
            else if (viewMode == 3) // ---- SUBVISTA COMPARTIR EN PROXIMIDAD (ESTILO AIRDROP) ----
            {
                g.DrawString("Quién puede compartir archivos contigo cerca:", fSub, subB, p + 4 * s, y);
                y += 22 * s;
                string[] titles = { "Desactivado", "Solo mis dispositivos", "Todos cerca" };
                string[] descs = { "Nadie puede enviarte archivos", "Solo equipos con tu cuenta Microsoft", "Cualquier PC cercano con Windows" };
                string[] glyphs = { "\uE711", "\uE77B", "\uE72D" };
                float rowH = 54 * s;
                for (int i = 0; i < 3; i++)
                {
                    var rr = new RectangleF(p, y, Width - p * 2, rowH);
                    subRowRects.Add(rr);
                    bool sel = shareMode == i;
                    DrawCard(g, rr, subHover == i ? (light ? Color.FromArgb(238, 240, 248) : Color.FromArgb(56, 56, 66)) : cardBg, cardBorder);
                    float cd = 30 * s, cx = rr.X + 11 * s, cy = rr.Y + (rowH - cd) / 2f;
                    using (var cb = new SolidBrush(sel ? (i == 0 ? offCircle : blue) : offCircle)) g.FillEllipse(cb, cx, cy, cd, cd);
                    using (var ib = new SolidBrush(sel && i > 0 ? Color.White : fg)) g.DrawString(glyphs[i], fIcon, ib, new RectangleF(cx, cy, cd, cd), sfC);
                    g.DrawString(titles[i], fTitle, fgB, cx + cd + 10 * s, rr.Y + 10 * s);
                    g.DrawString(descs[i], fSub, subB, cx + cd + 10 * s, rr.Y + 28 * s);
                    if (sel) DrawCheckmark(g, rr.Right - 22 * s, rr.Y + rowH / 2f, blue);
                    y += rowH + 8 * s;
                }
            }
            else if (viewMode == 4) // ---- SUBVISTA PANTALLAS Y MONITORES ----
            {
                g.DrawString("Monitores activos", fSub, subB, p + 4 * s, y);
                y += 18 * s;
                for (int i = 0; i < monitors.Count; i++)
                {
                    var m = monitors[i];
                    var rm = new RectangleF(p, y, Width - p * 2, 38 * s);
                    DrawCard(g, rm, cardBg, cardBorder);
                    g.DrawString("\uE7F4", fIcon, m.Primary ? blueB : subB, new RectangleF(rm.X + 8 * s, rm.Y, 24 * s, rm.Height), sfC);
                    g.DrawString(m.Label, fTitle, fgB, rm.X + 36 * s, rm.Y + 5 * s);
                    g.DrawString(m.Spec, fSub, subB, rm.X + 36 * s, rm.Y + 20 * s);
                    y += 42 * s;
                }

                y += 4 * s;
                g.DrawString("Brillo (" + (int)Math.Round(brightness * 100) + "%)", fSub, subB, p + 4 * s, y);
                y += 17 * s;
                rSubSlider = new RectangleF(p, y, Width - p * 2, 24 * s);
                DrawPillSlider(g, rSubSlider, brightness, "\uE706", fIcon, light);
                y += 34 * s;

                g.DrawString("Modo de proyección", fSub, subB, p + 4 * s, y);
                y += 18 * s;
                uint[] topos = { DisplayTopologyManager.TopoExtend, DisplayTopologyManager.TopoClone, DisplayTopologyManager.TopoInternal, DisplayTopologyManager.TopoExternal };
                string[] tLabels = { "Extender pantallas", "Duplicar pantallas", "Solo pantalla principal", "Solo segunda pantalla" };
                float rowH = 34 * s;
                for (int i = 0; i < 4; i++)
                {
                    var rr = new RectangleF(p, y, Width - p * 2, rowH);
                    subRowRects.Add(rr);
                    bool sel = dispTopo == topos[i];
                    DrawCard(g, rr, subHover == i ? (light ? Color.FromArgb(238, 240, 248) : Color.FromArgb(56, 56, 66)) : cardBg, cardBorder);
                    g.DrawString(tLabels[i], fTitle, fgB, rr.X + 12 * s, rr.Y + 9 * s);
                    if (sel) DrawCheckmark(g, rr.Right - 20 * s, rr.Y + rowH / 2f, blue);
                    y += rowH + 4 * s;
                }
            }
            else if (viewMode == 5) // ---- SUBVISTA SALIDA DE AUDIO INTEGRADA ----
            {
                g.DrawString("Volumen (" + (muted ? "Silenciado" : ((int)Math.Round(volume * 100) + "%")) + ")", fSub, subB, p + 4 * s, y);
                y += 18 * s;
                rSubSlider = new RectangleF(p, y, Width - p * 2, 24 * s);
                rSubMute = new RectangleF(rSubSlider.X, rSubSlider.Y, 28 * s, rSubSlider.Height);
                string vGlyph = (muted || volume <= 0.01f) ? "\uE74F" : (volume < 0.45f ? "\uE993" : "\uE767");
                DrawPillSlider(g, rSubSlider, muted ? 0f : volume, vGlyph, fIcon, light);
                y += 34 * s;

                g.DrawString("Dispositivo de salida (clic para cambiar)", fSub, subB, p + 4 * s, y);
                y += 18 * s;
                float rowH = 42 * s;
                int maxVisible = Math.Max(1, (int)((Height - y - 10 * s) / (rowH + 4 * s)));
                int maxScroll = Math.Max(0, audioDevs.Count - maxVisible);
                if (listScroll > maxScroll) listScroll = maxScroll;
                for (int idx = listScroll; idx < audioDevs.Count && (idx - listScroll) < maxVisible; idx++)
                {
                    var d = audioDevs[idx];
                    var rr = new RectangleF(p, y, Width - p * 2, rowH);
                    subRowRects.Add(rr);
                    DrawCard(g, rr, subHover == idx ? (light ? Color.FromArgb(238, 240, 248) : Color.FromArgb(56, 56, 66)) : cardBg, cardBorder);
                    float cd = 26 * s, cx = rr.X + 9 * s, cy = rr.Y + (rowH - cd) / 2f;
                    using (var cb = new SolidBrush(d.IsDefault ? blue : offCircle)) g.FillEllipse(cb, cx, cy, cd, cd);
                    string dg = d.IsHeadset ? "\uE7F6" : (d.IsVirtual ? "\uE93E" : "\uE7F5");
                    using (var ib = new SolidBrush(d.IsDefault ? Color.White : fg)) g.DrawString(dg, fIcon, ib, new RectangleF(cx, cy, cd, cd), sfC);
                    float tx = cx + cd + 9 * s, maxTw = rr.Right - tx - 26 * s;
                    g.DrawString(d.DisplayName, fTitle, fgB, new RectangleF(tx, rr.Y + 5 * s, maxTw, 17 * s), sfEll);
                    if (!string.IsNullOrEmpty(d.Subtitle))
                        g.DrawString(d.Subtitle, fSub, subB, new RectangleF(tx, rr.Y + 22 * s, maxTw, 15 * s), sfEll);
                    if (d.IsDefault) DrawCheckmark(g, rr.Right - 20 * s, rr.Y + rowH / 2f, blue);
                    y += rowH + 4 * s;
                }
            }
            }
        }

        static string WifiSignalGlyph(int sig)
        {
            if (sig >= 75) return "\uE701";
            if (sig >= 50) return "\uE874";
            if (sig >= 25) return "\uE873";
            return "\uE872";
        }

        void DrawMacSwitch(Graphics g, RectangleF r, bool on, Color onCol, Color offCol)
        {
            using (var p = Round(r, r.Height / 2f))
            using (var b = new SolidBrush(on ? onCol : offCol))
                g.FillPath(b, p);
            float pad = 2.2f * s, kd = r.Height - pad * 2f;
            float kx = on ? (r.Right - kd - pad) : (r.X + pad);
            g.FillEllipse(Brushes.White, kx, r.Y + pad, kd, kd);
        }

        void DrawCheckmark(Graphics g, float x, float y, Color col)
        {
            using (var pen = new Pen(col, Math.Max(1.7f, 1.9f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLines(pen, new[] { new PointF(x, y), new PointF(x + 3.5f * s, y + 3.5f * s), new PointF(x + 9.5f * s, y - 4f * s) });
        }

        void DrawCircleIconBtn(Graphics g, RectangleF r, string glyph, bool hov, Color hoverBg, Brush fgB, Font fIcon)
        {
            if (hov) using (var b = new SolidBrush(hoverBg)) g.FillEllipse(b, r);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(glyph, fIcon, fgB, r, sf);
        }

        void DrawCard(Graphics g, RectangleF r, Color bg, Color border)
        {
            using (var p = Round(r, 12 * s))
            {
                using (var b = new SolidBrush(bg)) g.FillPath(b, p);
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
            }
        }

        void DrawConnRow(Graphics g, RectangleF r, string glyph, string title, string status, bool on, Color onCol, Color offCol, Color fg, Font fTitle, Font fSub, Font fIcon, bool hov)
        {
            if (hov)
            {
                using (var p = Round(RectangleF.Inflate(r, -4 * s, -2 * s), 8 * s))
                using (var b = new SolidBrush(light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255)))
                    g.FillPath(b, p);
            }
            float d = 28 * s, cx = r.X + 10 * s, cy = r.Y + (r.Height - d) / 2f;
            using (var b = new SolidBrush(on ? onCol : offCol)) g.FillEllipse(b, cx, cy, d, d);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            var sfEll = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using (var ib = new SolidBrush(on ? Color.White : fg)) g.DrawString(glyph, fIcon, ib, new RectangleF(cx, cy, d, d), sf);
            float tx = cx + d + 8 * s, maxTw = r.Right - tx - 16 * s;
            using (var fb = new SolidBrush(fg)) g.DrawString(title, fTitle, fb, new RectangleF(tx, cy - 1 * s, maxTw, 16 * s), sfEll);
            using (var sb = new SolidBrush(light ? Color.FromArgb(115, 115, 125) : Color.FromArgb(150, 150, 162)))
                g.DrawString(status, fSub, sb, new RectangleF(tx, cy + 14 * s, maxTw, 15 * s), sfEll);
            // Chevron sutil estilo macOS (indica que abre subvista integrada)
            using (var cb = new SolidBrush(light ? Color.FromArgb(120, 0, 0, 0) : Color.FromArgb(110, 255, 255, 255)))
            using (var fChev = new Font("Segoe MDL2 Assets", 9f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                g.DrawString("\uE76C", fChev, cb, new RectangleF(r.Right - 16 * s, r.Y, 12 * s, r.Height), sf);
        }

        void DrawMiniCard(Graphics g, RectangleF r, string glyph, string label, bool on, Color activeCol, Color cardBg, Color border, Color fg, Font fMini, Font fIcon)
        {
            DrawCard(g, r, on ? activeCol : cardBg, border);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using (var b = new SolidBrush(on ? Color.White : fg))
            {
                g.DrawString(glyph, fIcon, b, new RectangleF(r.X, r.Y + 6 * s, r.Width, 24 * s), sf);
                g.DrawString(label, fMini, b, new RectangleF(r.X, r.Bottom - 22 * s, r.Width, 18 * s), sf);
            }
        }

        void DrawPillSlider(Graphics g, RectangleF r, float val, string glyph, Font fIcon, bool isLight)
        {
            float rad = r.Height / 2f;
            Color trackBg = isLight ? Color.FromArgb(222, 222, 230) : Color.FromArgb(64, 64, 74);
            Color fillCol = isLight ? Color.FromArgb(255, 255, 255) : Color.FromArgb(240, 240, 245);
            using (var p = Round(r, rad))
            {
                using (var b = new SolidBrush(trackBg)) g.FillPath(b, p);
                float fw = Math.Max(r.Height, r.Width * Math.Max(0f, Math.Min(1f, val)));
                var oldClip = g.Clip;
                g.SetClip(p);
                using (var fp = Round(new RectangleF(r.X, r.Y, fw, r.Height), rad))
                using (var fb = new SolidBrush(fillCol)) g.FillPath(fb, fp);
                g.Clip = oldClip;
                using (var pen = new Pen(isLight ? Color.FromArgb(35, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255), 1f)) g.DrawPath(pen, p);
            }
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using (var ib = new SolidBrush(Color.FromArgb(95, 95, 105)))
                g.DrawString(glyph, fIcon, ib, new RectangleF(r.X + 4 * s, r.Y, 24 * s, r.Height), sf);
        }

        void DrawPillButton(Graphics g, RectangleF r, string text, Color bg, Color border, Brush fgB, Font f)
        {
            using (var p = Round(r, r.Height / 2f))
            {
                using (var b = new SolidBrush(bg)) g.FillPath(b, p);
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
            }
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, f, fgB, r, sf);
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        void SetSliderFromMouse(int which, int mx)
        {
            var tr = (viewMode == 4 || viewMode == 5) ? rSubSlider : (which == 1 ? rBrightTrack : rSoundTrack);
            if (tr.Width <= 1f) return;
            float v = Math.Max(0f, Math.Min(1f, (mx - tr.X) / tr.Width));
            if (which == 1)
            {
                brightness = Math.Max(0.10f, v);
                DisplayBrightness.Set(brightness);
            }
            else
            {
                volume = v;
                muted = v <= 0.005f;
                AudioSessions.SetMasterVolume(volume, muted);
                if (onStateChanged != null) onStateChanged();
            }
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (viewMode == 0)
            {
                if (rMuteBtn.Contains(e.Location))
                {
                    muted = !muted;
                    AudioSessions.SetMasterVolume(volume, muted);
                    if (onStateChanged != null) onStateChanged();
                    Invalidate();
                    return;
                }
                if (rBrightTrack.Contains(e.Location)) { dragSlider = 1; Capture = true; SetSliderFromMouse(1, e.X); return; }
                if (rSoundTrack.Contains(e.Location)) { dragSlider = 2; Capture = true; SetSliderFromMouse(2, e.X); return; }
            }
            else if (viewMode == 4 && !rSubSlider.IsEmpty && rSubSlider.Contains(e.Location))
            {
                dragSlider = 1; Capture = true; SetSliderFromMouse(1, e.X); return;
            }
            else if (viewMode == 5)
            {
                if (!rSubMute.IsEmpty && rSubMute.Contains(e.Location))
                {
                    muted = !muted;
                    AudioSessions.SetMasterVolume(volume, muted);
                    if (onStateChanged != null) onStateChanged();
                    Invalidate();
                    return;
                }
                if (!rSubSlider.IsEmpty && rSubSlider.Contains(e.Location)) { dragSlider = 2; Capture = true; SetSliderFromMouse(2, e.X); return; }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragSlider != 0) { SetSliderFromMouse(dragSlider, e.X); return; }
            if (viewMode != 0)
            {
                int sh = -1;
                if (rSubBack.Contains(e.Location)) sh = -2;
                else if (!rSubToggle.IsEmpty && rSubToggle.Contains(e.Location)) sh = -3;
                else if (!rSubRefresh.IsEmpty && rSubRefresh.Contains(e.Location)) sh = -4;
                else if (!rSubFooter.IsEmpty && rSubFooter.Contains(e.Location)) sh = -5;
                else
                {
                    for (int i = 0; i < subRowRects.Count; i++)
                        if (subRowRects[i].Contains(e.Location)) { sh = listScroll + i; break; }
                }
                if (sh != subHover) { subHover = sh; Invalidate(); }
                bool handSub = sh != -1 || (!rSubSlider.IsEmpty && rSubSlider.Contains(e.Location)) ||
                               (pwdTargetNet != null && (rPwdConnect.Contains(e.Location) || rPwdCancel.Contains(e.Location)));
                Cursor = handSub ? Cursors.Hand : Cursors.Default;
                return;
            }

            int hp = rWifiRow.Contains(e.Location) ? 1 : rBtRow.Contains(e.Location) ? 2 : rShareRow.Contains(e.Location) ? 3
                   : rPrevBtn.Contains(e.Location) ? 4 : rPlayBtn.Contains(e.Location) ? 5 : rNextBtn.Contains(e.Location) ? 6
                   : rAudioOutBtn.Contains(e.Location) ? 7 : 0;
            if (hp != hoverPart) { hoverPart = hp; Invalidate(); }
            bool hand = hp > 0 || rDarkCard.Contains(e.Location) || rDndCard.Contains(e.Location) || rDispCard.Contains(e.Location)
                     || rBrightTrack.Contains(e.Location) || rSoundTrack.Contains(e.Location)
                     || rFootPower.Contains(e.Location) || rFootSnip.Contains(e.Location);
            Cursor = hand ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragSlider != 0) { dragSlider = 0; Capture = false; return; }
            if (e.Button != MouseButtons.Left) return;
            try
            {
                if (viewMode != 0)
                {
                    HandleSubviewClick(e.Location);
                    return;
                }

                // En la tarjeta de conectividad: clic en el circulo = Encender/Apagar al instante; clic en el resto = abrir subvista integrada
                if (rWifiRow.Contains(e.Location))
                {
                    if (rWifiCircle.Contains(e.Location) && hasWifiRadio) ToggleWifiRadio();
                    else SwitchView(1);
                }
                else if (rBtRow.Contains(e.Location))
                {
                    if (rBtCircle.Contains(e.Location) && hasBtRadio) ToggleBtRadio();
                    else SwitchView(2);
                }
                else if (rShareRow.Contains(e.Location))
                {
                    if (rShareCircle.Contains(e.Location))
                    {
                        shareMode = shareMode > 0 ? 0 : 1;
                        NearbyShareManager.SetMode(shareMode);
                        Invalidate();
                    }
                    else SwitchView(3);
                }
                else if (rDarkCard.Contains(e.Location))
                {
                    if (onToggleTheme != null) onToggleTheme();
                    light = !light;
                    BackColor = light ? Color.FromArgb(236, 236, 242) : Color.FromArgb(30, 30, 36);
                    ApplyDwmTheme();
                    Invalidate();
                }
                else if (rDndCard.Contains(e.Location))
                {
                    dndOn = !dndOn;
                    using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings"))
                    {
                        if (k != null)
                        {
                            k.SetValue("NOC_GLOBAL_SETTING_ALLOW_NOTIFICATION_SOUND", dndOn ? 0 : 1, RegistryValueKind.DWord);
                            k.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", dndOn ? 0 : 1, RegistryValueKind.DWord);
                        }
                    }
                    Invalidate();
                }
                else if (rDispCard.Contains(e.Location))
                {
                    SwitchView(4);
                }
                else if (rAudioOutBtn.Contains(e.Location))
                {
                    SwitchView(5);
                }
                else if (rPrevBtn.Contains(e.Location)) { MediaControl.PrevTrack(); RefreshMediaSoon(); }
                else if (rPlayBtn.Contains(e.Location)) { MediaControl.PlayPause(); mediaPlaying = !mediaPlaying; Invalidate(); RefreshMediaSoon(); }
                else if (rNextBtn.Contains(e.Location)) { MediaControl.NextTrack(); RefreshMediaSoon(); }
                else if (rFootPower.Contains(e.Location))
                {
                    if (isDesktop)
                    {
                        highPerfPlan = SystemStats.ToggleHighPerformancePlan();
                        Invalidate();
                    }
                    else
                    {
                        Close();
                        N.PressKeys(0x5B, 0x41);
                    }
                }
                else if (rFootSnip.Contains(e.Location))
                {
                    Hide();
                    var snipTimer = new System.Windows.Forms.Timer { Interval = 180 };
                    snipTimer.Tick += (s2, a2) => { snipTimer.Stop(); snipTimer.Dispose(); Close(); N.PressKeys(0x5B, 0x10, 0x53); };
                    snipTimer.Start();
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void HandleSubviewClick(Point pt)
        {
            if (rSubBack.Contains(pt))
            {
                if (pwdTargetNet != null) { HidePasswordPrompt(); Invalidate(); }
                else SwitchView(0);
                return;
            }
            if (pwdTargetNet != null)
            {
                if (rPwdCancel.Contains(pt)) { HidePasswordPrompt(); Invalidate(); return; }
                if (rPwdConnect.Contains(pt)) { SubmitWifiPassword(); return; }
                return;
            }
            if (!rSubToggle.IsEmpty && rSubToggle.Contains(pt))
            {
                if (viewMode == 1) ToggleWifiRadio();
                else if (viewMode == 2) ToggleBtRadio();
                return;
            }
            if (!rSubRefresh.IsEmpty && rSubRefresh.Contains(pt))
            {
                statusBanner = viewMode == 1 ? "Escaneando redes..." : "Actualizando dispositivos...";
                Invalidate();
                StartAsyncConnectivityRefresh(viewMode == 1, viewMode == 2);
                return;
            }
            if (viewMode == 2 && !rSubFooter.IsEmpty && rSubFooter.Contains(pt))
            {
                Close();
                Process.Start("ms-settings:bluetooth");
                return;
            }

            for (int i = 0; i < subRowRects.Count; i++)
            {
                if (!subRowRects[i].Contains(pt)) continue;
                int idx = listScroll + i;
                if (viewMode == 1 && idx < wifiNets.Count)
                {
                    var net = wifiNets[idx];
                    if (net.Connected)
                    {
                        statusBanner = "Desconectando " + net.Ssid + "...";
                        Invalidate();
                        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                        {
                            WifiManager.Disconnect();
                            System.Threading.Thread.Sleep(700);
                            SafeUi(() => { statusBanner = ""; StartAsyncConnectivityRefresh(false, false); });
                        });
                    }
                    else if (net.HasProfile)
                    {
                        statusBanner = "Conectando a " + net.Ssid + "...";
                        Invalidate();
                        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                        {
                            WifiManager.ConnectSaved(net.ProfileName);
                            System.Threading.Thread.Sleep(1500);
                            SafeUi(() => { statusBanner = ""; StartAsyncConnectivityRefresh(false, false); });
                        });
                    }
                    else if (!net.Secured)
                    {
                        statusBanner = "Conectando a " + net.Ssid + "...";
                        Invalidate();
                        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                        {
                            string err;
                            WifiManager.ConnectWithPassword(net, "", out err);
                            System.Threading.Thread.Sleep(1500);
                            SafeUi(() => { statusBanner = ""; StartAsyncConnectivityRefresh(false, false); });
                        });
                    }
                    else
                    {
                        ShowPasswordPrompt(net);
                    }
                    return;
                }
                else if (viewMode == 2 && idx < btDevs.Count)
                {
                    ToggleBtDevice(btDevs[idx]);
                    return;
                }
                else if (viewMode == 3 && idx >= 0 && idx <= 2)
                {
                    shareMode = idx;
                    NearbyShareManager.SetMode(shareMode);
                    Invalidate();
                    return;
                }
                else if (viewMode == 4 && idx >= 0 && idx < 4)
                {
                    uint[] topos = { DisplayTopologyManager.TopoExtend, DisplayTopologyManager.TopoClone, DisplayTopologyManager.TopoInternal, DisplayTopologyManager.TopoExternal };
                    DisplayTopologyManager.SetTopology(topos[idx]);
                    dispTopo = topos[idx];
                    statusBanner = "Aplicando modo de pantalla...";
                    Invalidate();
                    var t = new System.Windows.Forms.Timer { Interval = 900 };
                    t.Tick += (o, a) => { t.Stop(); t.Dispose(); if (!IsDisposed) { RefreshDisplays(); statusBanner = ""; Invalidate(); } };
                    t.Start();
                    return;
                }
                else if (viewMode == 5 && idx < audioDevs.Count)
                {
                    var d = audioDevs[idx];
                    if (!d.IsDefault)
                    {
                        AudioSessions.SetDefaultOutput(d.Id);
                        RefreshAudioDevices();
                        if (onStateChanged != null) onStateChanged();
                        Invalidate();
                    }
                    return;
                }
            }
        }

        void RefreshMediaSoon()
        {
            var t = new System.Windows.Forms.Timer { Interval = 250 };
            t.Tick += (o, a) => { t.Stop(); t.Dispose(); if (!IsDisposed) { MediaControl.GetNowPlaying(out mediaTitle, out mediaApp, out mediaPlaying); Invalidate(); } };
            t.Start();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (viewMode == 1 || viewMode == 2 || viewMode == 5)
            {
                if (viewMode == 5 && !rSubSlider.IsEmpty && rSubSlider.Contains(e.Location))
                {
                    float stp = e.Delta > 0 ? 0.05f : -0.05f;
                    volume = Math.Max(0f, Math.Min(1f, volume + stp));
                    muted = volume <= 0.005f;
                    AudioSessions.SetMasterVolume(volume, muted);
                    if (onStateChanged != null) onStateChanged();
                    Invalidate();
                    return;
                }
                listScroll = Math.Max(0, listScroll + (e.Delta > 0 ? -1 : 1));
                Invalidate();
                return;
            }
            if (viewMode == 4 && !rSubSlider.IsEmpty && rSubSlider.Contains(e.Location))
            {
                float stp = e.Delta > 0 ? 0.05f : -0.05f;
                brightness = Math.Max(0.10f, Math.Min(1f, brightness + stp));
                DisplayBrightness.Set(brightness);
                Invalidate();
                return;
            }
            float step = (e.Delta > 0 ? 0.05f : -0.05f);
            if (rBrightCard.Contains(e.Location))
            {
                brightness = Math.Max(0.10f, Math.Min(1f, brightness + step));
                DisplayBrightness.Set(brightness);
                Invalidate();
            }
            else if (rSoundCard.Contains(e.Location))
            {
                volume = Math.Max(0f, Math.Min(1f, volume + step));
                muted = volume <= 0.005f;
                AudioSessions.SetMasterVolume(volume, muted);
                if (onStateChanged != null) onStateChanged();
                Invalidate();
            }
        }
    }

    // Selector rapido de salida de audio estilo macOS (1 clic):
    // Cambia entre Corsair HS80 MAX, monitor/parlantes y demas salidas al instante via Core Audio (IPolicyConfig),
    // sin abrir configuracion ni paneles XAML de Windows que interfieran con videojuegos.
    class AudioOutputPopup : Form
    {
        public static AudioOutputPopup Current;
        static DateTime closedAt = DateTime.MinValue;

        public static void Toggle(float scale, bool light, Point anchorCenterTop, Rectangle screenBounds, Action onChanged)
        {
            if (Current != null && !Current.IsDisposed) { Current.Close(); return; }
            if ((DateTime.Now - closedAt).TotalMilliseconds < 250) return;
            Current = new AudioOutputPopup(scale, light, anchorCenterTop, screenBounds, onChanged);
            Current.FormClosed += (o, e) => { closedAt = DateTime.Now; Current = null; };
            Current.Show();
            Current.Activate();
            N.SetForegroundWindow(Current.Handle);
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

        float s; bool light;
        Action onAudioChanged;
        List<AudioEndpoint> devices = new List<AudioEndpoint>();
        List<RectangleF> rowRects = new List<RectangleF>();
        RectangleF rSlider, rMuteBtn, rSettings;
        float volume = 0.5f;
        bool muted = false, dragVol = false;
        int hoverIdx = -1; // -2 = settings, 0..N-1 = device row

        AudioOutputPopup(float scale, bool lightTheme, Point anchorCenterTop, Rectangle screen, Action onChanged)
        {
            s = scale; light = lightTheme; onAudioChanged = onChanged;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; KeyPreview = true;
            StartPosition = FormStartPosition.Manual; DoubleBuffered = true;
            BackColor = light ? Color.FromArgb(242, 242, 246) : Color.FromArgb(32, 32, 38);

            ReloadData();
            int w = (int)(296 * s);
            int h = LayoutAll(w);
            int x = Math.Max(screen.Left + (int)(8 * s), Math.Min(screen.Right - w - (int)(8 * s), anchorCenterTop.X - w / 2));
            int y = Math.Max(screen.Top + (int)(6 * s), Math.Min(screen.Bottom - h - (int)(8 * s), anchorCenterTop.Y));
            Bounds = new Rectangle(x, y, w, h);
        }

        void ReloadData()
        {
            devices = AudioSessions.GetOutputDevices();
            volume = AudioSessions.GetMasterVolume(out muted);
        }

        int LayoutAll(int w)
        {
            rowRects.Clear();
            float p = 12 * s;
            float y = p + 22 * s; // Titulo "Sonido"
            rSlider = new RectangleF(p, y, w - p * 2, 24 * s);
            rMuteBtn = new RectangleF(rSlider.X, rSlider.Y, 28 * s, rSlider.Height);
            y += 24 * s + 12 * s;

            y += 22 * s; // Separador + encabezado "Salida de audio"
            float rowH = 40 * s;
            for (int i = 0; i < devices.Count; i++)
            {
                rowRects.Add(new RectangleF(p - 4 * s, y, w - (p - 4 * s) * 2, rowH));
                y += rowH + 2 * s;
            }
            if (devices.Count == 0) y += 28 * s;

            y += 6 * s;
            rSettings = new RectangleF(p - 4 * s, y, w - (p - 4 * s) * 2, 28 * s);
            y += 28 * s + 8 * s;
            return (int)Math.Ceiling(y);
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

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Close(); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); base.OnKeyDown(e); }

        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color fg = light ? Color.FromArgb(22, 22, 26) : Color.FromArgb(242, 242, 248);
            Color sub = light ? Color.FromArgb(116, 116, 126) : Color.FromArgb(152, 152, 166);
            Color sep = light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255);
            Color hov = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
            Color blue = Color.FromArgb(10, 132, 255);
            Color offCircle = light ? Color.FromArgb(218, 218, 226) : Color.FromArgb(62, 62, 72);

            using (var fSec = new Font(UiFont.Semi, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fName = new Font(UiFont.Semi, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fSub = new Font(UiFont.Reg, 10.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fIcon = new Font("Segoe MDL2 Assets", 13f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fgB = new SolidBrush(fg)) using (var subB = new SolidBrush(sub))
            {
                float p = 12 * s;
                // 1) Encabezado y slider de volumen
                g.DrawString("Sonido", fSec, fgB, p, p);
                string pctTxt = muted ? "Silenciado" : ((int)Math.Round(volume * 100) + "%");
                var pctSz = g.MeasureString(pctTxt, fSub);
                g.DrawString(pctTxt, fSub, subB, Width - p - pctSz.Width, p + 1 * s);

                string vGlyph = (muted || volume <= 0.01f) ? "\uE74F" : (volume < 0.45f ? "\uE993" : "\uE767");
                DrawPillSlider(g, rSlider, muted ? 0f : volume, vGlyph, fIcon, light);

                float sepY = rSlider.Bottom + 10 * s;
                using (var pen = new Pen(sep, 1f)) g.DrawLine(pen, p, sepY, Width - p, sepY);

                g.DrawString("Salida de audio", fSec, subB, p, sepY + 6 * s);

                var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                var sfEll = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

                // 2) Lista de salidas de audio
                for (int i = 0; i < devices.Count; i++)
                {
                    var d = devices[i];
                    var rr = rowRects[i];
                    if (hoverIdx == i)
                    {
                        using (var path = Round(rr, 8 * s))
                        using (var hb = new SolidBrush(hov)) g.FillPath(hb, path);
                    }
                    float circ = 26 * s;
                    float cx = rr.X + 8 * s, cy = rr.Y + (rr.Height - circ) / 2f;
                    using (var cb = new SolidBrush(d.IsDefault ? blue : offCircle))
                        g.FillEllipse(cb, cx, cy, circ, circ);
                    string devGlyph = d.IsHeadset ? "\uE7F6" : (d.IsVirtual ? "\uE93E" : "\uE7F5");
                    using (var ib = new SolidBrush(d.IsDefault ? Color.White : fg))
                        g.DrawString(devGlyph, fIcon, ib, new RectangleF(cx, cy, circ, circ), sfCenter);

                    float tx = cx + circ + 9 * s;
                    float maxTw = rr.Right - tx - (d.IsDefault ? 24 * s : 8 * s);
                    if (string.IsNullOrEmpty(d.Subtitle))
                    {
                        g.DrawString(d.DisplayName, fName, fgB, new RectangleF(tx, rr.Y + (rr.Height - 16 * s) / 2f, maxTw, 18 * s), sfEll);
                    }
                    else
                    {
                        g.DrawString(d.DisplayName, fName, fgB, new RectangleF(tx, rr.Y + 5 * s, maxTw, 17 * s), sfEll);
                        g.DrawString(d.Subtitle, fSub, subB, new RectangleF(tx, rr.Y + 21 * s, maxTw, 15 * s), sfEll);
                    }

                    if (d.IsDefault)
                    {
                        using (var pen = new Pen(blue, Math.Max(1.6f, 1.8f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        {
                            float kx = rr.Right - 18 * s, ky = rr.Y + rr.Height / 2f;
                            g.DrawLines(pen, new[] { new PointF(kx, ky), new PointF(kx + 3.5f * s, ky + 3.5f * s), new PointF(kx + 9.5f * s, ky - 4f * s) });
                        }
                    }
                }

                if (devices.Count == 0)
                    g.DrawString("No se encontraron salidas de audio activas", fSub, subB, p, sepY + 26 * s);

                // 3) Pie: Ajustes de sonido
                float sep2Y = rSettings.Top - 4 * s;
                using (var pen = new Pen(sep, 1f)) g.DrawLine(pen, p, sep2Y, Width - p, sep2Y);
                if (hoverIdx == -2)
                {
                    using (var path = Round(rSettings, 7 * s))
                    using (var hb = new SolidBrush(hov)) g.FillPath(hb, path);
                }
                g.DrawString("Ajustes de sonido de Windows...", fSub, fgB, new RectangleF(rSettings.X + 8 * s, rSettings.Y + 6 * s, rSettings.Width - 16 * s, 18 * s), sfEll);
            }
        }

        void DrawPillSlider(Graphics g, RectangleF r, float val, string glyph, Font fIcon, bool isLight)
        {
            float rad = r.Height / 2f;
            Color trackBg = isLight ? Color.FromArgb(218, 218, 226) : Color.FromArgb(62, 62, 72);
            Color fillCol = isLight ? Color.FromArgb(255, 255, 255) : Color.FromArgb(240, 240, 245);
            using (var p = Round(r, rad))
            {
                using (var b = new SolidBrush(trackBg)) g.FillPath(b, p);
                float fw = Math.Max(r.Height, r.Width * Math.Max(0f, Math.Min(1f, val)));
                var oldClip = g.Clip;
                g.SetClip(p);
                using (var fp = Round(new RectangleF(r.X, r.Y, fw, r.Height), rad))
                using (var fb = new SolidBrush(fillCol)) g.FillPath(fb, fp);
                g.Clip = oldClip;
                using (var pen = new Pen(isLight ? Color.FromArgb(35, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255), 1f)) g.DrawPath(pen, p);
            }
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using (var ib = new SolidBrush(Color.FromArgb(95, 95, 105)))
                g.DrawString(glyph, fIcon, ib, new RectangleF(r.X + 4 * s, r.Y, 24 * s, r.Height), sf);
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        void SetVolumeFromMouse(int mx)
        {
            float v = Math.Max(0f, Math.Min(1f, (mx - rSlider.X) / rSlider.Width));
            volume = v;
            muted = v <= 0.005f;
            AudioSessions.SetMasterVolume(volume, muted);
            if (onAudioChanged != null) onAudioChanged();
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (rMuteBtn.Contains(e.Location))
            {
                muted = !muted;
                AudioSessions.SetMasterVolume(volume, muted);
                if (onAudioChanged != null) onAudioChanged();
                Invalidate();
                return;
            }
            if (rSlider.Contains(e.Location)) { dragVol = true; Capture = true; SetVolumeFromMouse(e.X); return; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragVol) { SetVolumeFromMouse(e.X); return; }
            int hi = -1;
            for (int i = 0; i < rowRects.Count; i++)
                if (rowRects[i].Contains(e.Location)) { hi = i; break; }
            if (hi == -1 && rSettings.Contains(e.Location)) hi = -2;
            if (hi != hoverIdx) { hoverIdx = hi; Invalidate(); }
            Cursor = (hi != -1 || rSlider.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIdx != -1) { hoverIdx = -1; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragVol) { dragVol = false; Capture = false; return; }
            if (e.Button != MouseButtons.Left) return;
            try
            {
                for (int i = 0; i < rowRects.Count; i++)
                {
                    if (rowRects[i].Contains(e.Location))
                    {
                        var d = devices[i];
                        if (!d.IsDefault)
                        {
                            AudioSessions.SetDefaultOutput(d.Id);
                            ReloadData();
                            if (onAudioChanged != null) onAudioChanged();
                            Invalidate();
                        }
                        return;
                    }
                }
                if (rSettings.Contains(e.Location))
                {
                    Close();
                    Process.Start("ms-settings:sound");
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            float step = e.Delta > 0 ? 0.05f : -0.05f;
            volume = Math.Max(0f, Math.Min(1f, volume + step));
            muted = volume <= 0.005f;
            AudioSessions.SetMasterVolume(volume, muted);
            if (onAudioChanged != null) onAudioChanged();
            Invalidate();
        }
    }
}
