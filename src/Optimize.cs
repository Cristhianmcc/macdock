using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    // Apps que arrancan solas al prender la compu (las mismas que muestra el Administrador de tareas).
    // Apagarlas no las desinstala: solo ya no se abren solas. Se guarda igual que lo hace Windows (StartupApproved),
    // asi que tambien se ve en el Administrador de tareas y se puede volver a prender desde ahi.
    class StartupApp
    {
        public string Name, Command, ValueName, Path;
        public RegistryKey Root; public string ApprovedKey;   // donde guarda Windows si esta prendida o apagada
        public bool Enabled, CanToggle;

        const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

        public static List<StartupApp> ReadAll()
        {
            var list = new List<StartupApp>();
            ReadRun(list, Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run", true);
            ReadRun(list, Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run", false);
            ReadRun(list, Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Run32", false);
            ReadFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.Startup), Registry.CurrentUser, true);
            ReadFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), Registry.LocalMachine, false);
            return list.Where(a => !a.Name.ToLowerInvariant().Contains("macdock") && !a.Command.ToLowerInvariant().Contains("macdock"))
                       .OrderByDescending(a => a.Enabled).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        static void ReadRun(List<StartupApp> list, RegistryKey root, string key, string approved, bool canToggle)
        {
            try
            {
                using (var k = root.OpenSubKey(key))
                {
                    if (k == null) return;
                    foreach (var n in k.GetValueNames())
                    {
                        string cmd = Convert.ToString(k.GetValue(n) ?? "");
                        if (cmd.Trim() == "") continue;
                        string exe = ExeOf(cmd);
                        list.Add(new StartupApp { ValueName = n, Command = cmd, Path = exe, Name = Nice(n, exe), Root = root, ApprovedKey = Approved + approved,
                                                  Enabled = IsEnabled(root, Approved + approved, n), CanToggle = canToggle });
                    }
                }
            }
            catch { }
        }

        static void ReadFolder(List<StartupApp> list, string dir, RegistryKey root, bool canToggle)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir))
                {
                    string fn = System.IO.Path.GetFileName(f);
                    if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    string exe = f;
                    if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) { string t, a; Shell.ReadLnk(f, out t, out a); if (t != "") exe = t; }
                    list.Add(new StartupApp { ValueName = fn, Command = f, Path = exe, Name = Nice(System.IO.Path.GetFileNameWithoutExtension(fn), exe), Root = root,
                                              ApprovedKey = Approved + "StartupFolder", Enabled = IsEnabled(root, Approved + "StartupFolder", fn), CanToggle = canToggle });
                }
            }
            catch { }
        }

        // Windows guarda 12 bytes: si el primero es impar, esta apagada
        static bool IsEnabled(RegistryKey root, string key, string name)
        {
            try { using (var k = root.OpenSubKey(key)) { var b = k == null ? null : k.GetValue(name) as byte[]; return b == null || b.Length == 0 || (b[0] & 1) == 0; } }
            catch { return true; }
        }

        public bool Set(bool on)
        {
            if (!CanToggle) return false;
            try
            {
                using (var k = Root.CreateSubKey(ApprovedKey))
                {
                    var b = new byte[12];
                    b[0] = (byte)(on ? 0x02 : 0x03);
                    if (!on) BitConverter.GetBytes(DateTime.Now.ToFileTimeUtc()).CopyTo(b, 4);   // cuando se apago (igual que el Administrador de tareas)
                    k.SetValue(ValueName, b, RegistryValueKind.Binary);
                }
                Enabled = on;
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }

        static string ExeOf(string cmd)
        {
            cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
            if (cmd.StartsWith("\"")) { int e = cmd.IndexOf('"', 1); return e > 1 ? cmd.Substring(1, e - 1) : cmd.Trim('"'); }
            int i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return i > 0 ? cmd.Substring(0, i + 4) : cmd.Split(' ')[0];
        }

        static string Nice(string fallback, string exe)
        {
            try { if (File.Exists(exe)) { var d = FileVersionInfo.GetVersionInfo(exe).FileDescription; if (!string.IsNullOrEmpty(d) && d.Trim().Length > 1) return d.Trim(); } } catch { }
            return fallback;
        }
    }

    // Limpieza de archivos temporales (los usa "Optimizar" y la limpieza semanal automatica)
    static class Cleaner
    {
        public static IEnumerable<string> TempDirs()
        {
            yield return System.IO.Path.GetTempPath();
            yield return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        }

        public static long DirSize(string dir, int depth)
        {
            long t = 0;
            if (depth > 6) return 0;
            try { foreach (var f in Directory.GetFiles(dir)) try { t += new FileInfo(f).Length; } catch { } } catch { }
            try { foreach (var d in Directory.GetDirectories(dir)) t += DirSize(d, depth + 1); } catch { }
            return t;
        }

        // borra lo que tenga mas de cierto tiempo; lo que este en uso se salta solo
        public static long CleanDir(string dir, DateTime olderThan)
        {
            long freed = 0;
            try
            {
                foreach (var f in Directory.GetFiles(dir))
                    try { var fi = new FileInfo(f); if (fi.LastWriteTime < olderThan) { long l = fi.Length; fi.Attributes = FileAttributes.Normal; fi.Delete(); freed += l; } } catch { }
                foreach (var d in Directory.GetDirectories(dir))
                {
                    freed += CleanDir(d, olderThan);
                    try { if (!Directory.EnumerateFileSystemEntries(d).Any() && Directory.GetLastWriteTime(d) < olderThan) Directory.Delete(d); } catch { }
                }
            }
            catch { }
            return freed;
        }

        public static string Size(long b)
        {
            if (b >= 1L << 30) return (b / (double)(1L << 30)).ToString("0.0") + " GB";
            if (b >= 1L << 20) return (b >> 20) + " MB";
            return Math.Max(0, b >> 10) + " KB";
        }
    }

    // Vigilante: cada 30 s mira el procesador. Si una app de fondo se queda gastando mucho por varios minutos
    // (como WhatsApp atorado), te avisa; con un clic se abre "Optimizar" para cerrarla. Una vez por app cada hora.
    // Y una vez por semana limpia solo los archivos temporales viejos.
    static class Watchdog
    {
        static readonly Dictionary<string, int> strikes = new Dictionary<string, int>();
        static readonly Dictionary<string, DateTime> warned = new Dictionary<string, DateTime>();
        static DateTime nextHog = DateTime.MinValue, nextClean = DateTime.MinValue;
        static bool busy;
        const double Hot = 0.20;      // 20% del procesador
        const int Samples = 4;        // 4 revisiones seguidas (unos 2 minutos)

        static string CleanFile { get { return System.IO.Path.Combine(Program.DataDir, "ultima-limpieza.txt"); } }

        public static void Tick(bool hogAlerts, bool weeklyClean, Action openOptimize)
        {
            var now = DateTime.Now;
            if (hogAlerts && now >= nextHog && !busy && !GameState.Quiet)
            {
                nextHog = now.AddSeconds(30); busy = true;
                IntPtr fg = N.GetForegroundWindow(); uint fgPid = 0; N.GetWindowThreadProcessId(fg, out fgPid);
                var ui = SynchronizationContext.Current;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string alert = null; int pct = 0;
                    try
                    {
                        var snap = MemReader.Read();
                        var seen = new HashSet<string>();
                        foreach (var a in snap.Apps)
                        {
                            if (a.IsSystem || a.Procs.Any(p => p.Pid == fgPid) || a.Procs.Any(p => GameDetect.IsGamePid((uint)p.Pid))) continue;   // la que estas usando o un juego: no
                            seen.Add(a.Key);
                            int n; strikes.TryGetValue(a.Key, out n);
                            n = a.Cpu >= Hot ? n + 1 : 0; strikes[a.Key] = n;
                            DateTime w;
                            if (n >= Samples && (!warned.TryGetValue(a.Key, out w) || now - w > TimeSpan.FromHours(1)) && alert == null)
                            { alert = a.Name; pct = (int)(a.Cpu * 100); warned[a.Key] = now; strikes[a.Key] = 0; }
                        }
                        foreach (var k in strikes.Keys.Where(k => !seen.Contains(k)).ToList()) strikes.Remove(k);
                    }
                    catch { }
                    busy = false;
                    if (alert != null && ui != null)
                        ui.Post(o => Banner.Show(alert + " está gastando mucho", "Lleva rato usando " + pct + "% del procesador sin que la uses. Clic para revisarla.", openOptimize), null);
                });
            }
            if (weeklyClean && now >= nextClean)
            {
                nextClean = now.AddHours(6);
                DateTime last = DateTime.MinValue;
                try { if (File.Exists(CleanFile)) last = new DateTime(long.Parse(File.ReadAllText(CleanFile).Trim())); } catch { }
                if (now - last > TimeSpan.FromDays(7))
                {
                    try { Directory.CreateDirectory(Program.DataDir); File.WriteAllText(CleanFile, now.Ticks.ToString()); } catch { }
                    var ui = SynchronizationContext.Current;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        long freed = 0; var limit = DateTime.Now.AddDays(-3);   // solo lo de mas de 3 dias
                        foreach (var d in Cleaner.TempDirs()) freed += Cleaner.CleanDir(d, limit);
                        if (freed > 50L * (1L << 20) && ui != null)
                            ui.Post(o => Banner.Show("Limpieza semanal", "Se borraron " + Cleaner.Size(freed) + " de archivos temporales viejos."), null);
                    });
                }
            }
        }
    }

    // Ventana "Optimizar": revisa de un vistazo lo que mas pesa en la compu y lo arregla con un clic.
    class OptimizeWindow : MacWindow
    {
        class Check { public string Title, Detail, Button; public int Level; public Action Fix; }   // Level: 0 bien, 1 revisar, 2 info

        [StructLayout(LayoutKind.Sequential)] struct SYSTEM_POWER_STATUS { public byte AC, BatteryFlag, Percent, SaverOn; public int LifeTime, FullLifeTime; }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
        [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);

        static OptimizeWindow current;
        readonly Func<bool> lightOn; readonly Action<bool> setLight; readonly bool laptop;
        List<Check> checks = new List<Check>();
        List<StartupApp> startup = new List<StartupApp>();
        long tempBytes = -1; bool cleaning; string note = "";
        RectangleF listArea; float contentH;
        readonly System.Windows.Forms.Timer cpuTimer = new System.Windows.Forms.Timer { Interval = 2500 };

        public static void Open(Func<bool> lightMode, Action<bool> setLightMode)
        {
            try
            {
                if (current != null && !current.IsDisposed) { current.Activate(); return; }
                current = new OptimizeWindow(lightMode, setLightMode);
                current.FormClosed += (o, e) => { current = null; };
                current.Show();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        OptimizeWindow(Func<bool> lightMode, Action<bool> setLightMode) : base("Optimizar", 660, 720)
        {
            lightOn = lightMode; setLight = setLightMode; laptop = !DeviceProfile.IsDesktop;
            KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape) Close(); };
            try { MemReader.Read(); } catch { }   // primera medida del procesador; la buena llega en un momento
            cpuTimer.Tick += (o, e) => { cpuTimer.Stop(); Analyze(); };
            Analyze(); cpuTimer.Start();
            MeasureTemp();
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { cpuTimer.Stop(); cpuTimer.Dispose(); base.OnFormClosed(e); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int max = (int)Math.Max(0, contentH - listArea.Height);
            scroll = Math.Max(0, Math.Min(max, scroll - Math.Sign(e.Delta) * (int)(48 * s)));
            Invalidate();
        }

        static string Size(long b)
        {
            if (b >= 1L << 30) return (b / (double)(1L << 30)).ToString("0.0") + " GB";
            if (b >= 1L << 20) return (b >> 20) + " MB";
            return Math.Max(0, b >> 10) + " KB";
        }

        // ---------- revisar ----------
        void Analyze()
        {
            var list = new List<Check>();
            try
            {
                // 1) energia
                SYSTEM_POWER_STATUS ps; GetSystemPowerStatus(out ps);
                bool plugged = ps.AC == 1;
                Guid scheme = Guid.Empty;
                try { IntPtr p; if (PowerGetActiveScheme(IntPtr.Zero, out p) == 0) { scheme = (Guid)Marshal.PtrToStructure(p, typeof(Guid)); LocalFree(p); } } catch { }
                bool saverPlan = scheme == new Guid("a1841308-3541-4fab-bc81-f71556f20b4a");
                string overlay = "";
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes"))
                        if (k != null) overlay = Convert.ToString(k.GetValue(plugged ? "ActiveOverlayAcPowerScheme" : "ActiveOverlayDcPowerScheme") ?? "").ToLowerInvariant();
                }
                catch { }
                bool efficiencyMode = overlay == "961cc777-2547-4f9d-8174-7d86181b8a7a";
                if (ps.SaverOn == 1)
                    list.Add(new Check { Level = 1, Title = "Ahorro de batería prendido", Detail = "Windows baja la velocidad para durar más. Si la sientes lenta, apágalo.", Button = "Abrir", Fix = () => Process.Start("ms-settings:batterysaver") });
                else if (plugged && (saverPlan || efficiencyMode))
                    list.Add(new Check { Level = 1, Title = "Modo de energía en ahorro", Detail = "Con el cargador puesto conviene \"Mejor rendimiento\".", Button = "Cambiar", Fix = () => Process.Start("ms-settings:powersleep") });
                else if (laptop && !plugged)
                    list.Add(new Check { Level = 2, Title = "Estás sin cargador", Detail = "Sin cargador Windows va más lento para ahorrar batería. Es normal.", Button = "Energía", Fix = () => Process.Start("ms-settings:powersleep") });
                else
                    list.Add(new Check { Level = 0, Title = "Energía bien", Detail = plugged ? "Con cargador y sin modo de ahorro." : "Modo de energía normal.", Button = "Energía", Fix = () => Process.Start("ms-settings:powersleep") });

                // 2) apps que arrancan solas
                startup = StartupApp.ReadAll();
                int on = startup.Count(a => a.Enabled);
                list.Add(new Check { Level = on > 6 ? 1 : 0, Title = on + (on == 1 ? " app arranca sola" : " apps arrancan solas"),
                    Detail = on > 6 ? "Muchas hacen que la compu tarde en prender. Apaga abajo las que no necesitas." : "Pocas: la compu prende rápido.",
                    Button = "Ver abajo", Fix = () => { scroll = (int)(checks.Count * 72 * s); } });

                // 3) disco
                var c = new DriveInfo(System.IO.Path.GetPathRoot(Environment.SystemDirectory));
                double freePct = c.TotalSize > 0 ? c.AvailableFreeSpace * 100.0 / c.TotalSize : 100;
                bool low = freePct < 10 || c.AvailableFreeSpace < 15L * (1L << 30);
                list.Add(new Check { Level = low ? 1 : 0, Title = (low ? "Poco espacio: " : "Espacio libre: ") + Size(c.AvailableFreeSpace) + " de " + Size(c.TotalSize),
                    Detail = low ? "Con el disco casi lleno Windows se vuelve lento. Libera espacio." : "Tienes espacio de sobra.",
                    Button = "Liberar", Fix = () => Process.Start("ms-settings:storagesense") });

                // 4) memoria y procesador ahora mismo
                var snap = MemReader.Read();
                var apps = snap.Apps.Where(a => !a.IsSystem).ToList();
                var hot = apps.OrderByDescending(a => a.Cpu).FirstOrDefault();
                if (hot != null && hot.Cpu > 0.15)
                {
                    var target = hot;
                    list.Add(new Check { Level = 1, Title = target.Name + " usa " + (int)(target.Cpu * 100) + "% del procesador",
                        Detail = "Sin hacer nada no debería gastar tanto. Cerrarla y abrirla de nuevo suele arreglarlo.", Button = "Cerrar app",
                        Fix = () => CloseApp(target) });
                }
                else list.Add(new Check { Level = 0, Title = "Procesador tranquilo", Detail = "Ninguna app está gastando de más.", Button = "Monitor", Fix = () => ActivityMonitor.Open(light, s) });
                double freeMem = snap.Total > 0 ? snap.Available * 100.0 / snap.Total : 100;
                if (freeMem < 15)
                {
                    var big = apps.OrderByDescending(a => a.Mem).FirstOrDefault();
                    list.Add(new Check { Level = 1, Title = "Memoria casi llena", Detail = big != null ? big.Name + " es la que más usa (" + Size(big.Mem) + "). Cierra lo que no uses." : "Cierra apps que no uses.",
                        Button = "Monitor", Fix = () => ActivityMonitor.Open(light, s) });
                }
                else list.Add(new Check { Level = 0, Title = "Memoria bien", Detail = "Te quedan " + Size(snap.Available) + " libres.", Button = "Monitor", Fix = () => ActivityMonitor.Open(light, s) });

                // 5) archivos temporales
                list.Add(new Check { Level = tempBytes > 2L * (1L << 30) ? 1 : 2,
                    Title = tempBytes < 0 ? "Archivos temporales: midiendo…" : "Archivos temporales: " + Size(tempBytes),
                    Detail = "Basura que dejan los programas al instalar o actualizar. Se puede borrar sin riesgo.",
                    Button = cleaning ? "Limpiando…" : "Limpiar", Fix = CleanTemp });

                // 6) tiempo prendida
                double days = GetTickCount64() / 86400000.0;
                list.Add(new Check { Level = days >= 7 ? 1 : 0, Title = days >= 1 ? "Prendida desde hace " + (int)days + (days >= 2 ? " días" : " día") : "Reiniciada hoy",
                    Detail = days >= 7 ? "Reiniciar de vez en cuando limpia lo que se va acumulando y aplica actualizaciones." : "Todo fresco.",
                    Button = null, Fix = null });

                // 7) MacDock
                bool lm = lightOn();
                list.Add(new Check { Level = 2, Title = lm ? "MacDock en modo ligero" : "MacDock completo",
                    Detail = lm ? "Sin lupa, saltos, vistas previas, widgets ni botones de Mac." : "Si la compu es lenta, el modo ligero apaga lo que más pesa de MacDock.",
                    Button = lm ? "Volver a completo" : "Modo ligero", Fix = () => setLight(!lightOn()) });
            }
            catch (Exception ex) { Program.Log(ex); }
            checks = list;
            Invalidate();
        }

        void CloseApp(AppMem a)
        {
            if (MessageBox.Show(this, "¿Cerrar " + a.Name + "? Si tienes algo sin guardar en esa app, guárdalo antes.", "Optimizar",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var p in a.Procs)
                try { using (var pr = Process.GetProcessById(p.Pid)) if (pr.MainWindowHandle != IntPtr.Zero) pr.CloseMainWindow(); } catch { }
            note = a.Name + " se está cerrando.";
            cpuTimer.Start();
        }

        // ---------- temporales ----------
        void MeasureTemp()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                long total = 0;
                foreach (var d in Cleaner.TempDirs()) total += Cleaner.DirSize(d, 0);
                try { BeginInvoke(new Action(() => { tempBytes = total; Analyze(); })); } catch { }
            });
        }

        void CleanTemp()
        {
            if (cleaning) return;
            if (MessageBox.Show(this, "Se borran los archivos temporales de más de un día. Lo que esté en uso se salta.\n¿Limpiar ahora?", "Optimizar",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            cleaning = true; Analyze();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                long freed = 0; var limit = DateTime.Now.AddDays(-1);
                foreach (var d in Cleaner.TempDirs()) freed += Cleaner.CleanDir(d, limit);
                try { BeginInvoke(new Action(() => { cleaning = false; note = "Listo: se liberaron " + Size(freed) + "."; MeasureTemp(); })); } catch { }
            });
        }

        // ---------- dibujo ----------
        protected override void DrawTitleBar(Graphics g, RectangleF bar)
        {
            Button(g, new RectangleF(bar.Right - 16 * s - 120 * s, bar.Y + (bar.Height - 26 * s) / 2, 120 * s, 26 * s), "Revisar otra vez", () => { note = ""; Analyze(); MeasureTemp(); });
        }

        protected override void Draw(Graphics g)
        {
            float pad = 16 * s;
            var r = new RectangleF(pad, TitleH + 12 * s, ClientSize.Width - pad * 2, ClientSize.Height - TitleH - 12 * s - pad);
            int todo = checks.Count(c => c.Level == 1);
            using (var f = F(20f, true)) Txt(g, todo == 0 ? "Tu compu está en buena forma" : todo == 1 ? "1 cosa por revisar" : todo + " cosas por revisar", f, Fg, new RectangleF(r.X, r.Y, r.Width, 28 * s));
            using (var f = F(12f)) Txt(g, note != "" ? note : "Revisa lo que más pesa y arréglalo con un clic. Nada se borra ni se cambia sin preguntarte.", f, note.StartsWith("Listo") ? Green : Sub, new RectangleF(r.X, r.Y + 30 * s, r.Width, 18 * s));

            listArea = new RectangleF(r.X, r.Y + 58 * s, r.Width, r.Bottom - r.Y - 58 * s);
            var st = g.Save(); g.SetClip(listArea);
            float y = listArea.Y - scroll, rowH = 64 * s;
            foreach (var c in checks)
            {
                var ck = c;
                var cr = new RectangleF(listArea.X, y, listArea.Width, rowH); y += rowH + 8 * s;
                if (cr.Bottom < listArea.Y || cr.Y > listArea.Bottom) continue;
                Card(g, cr, 12);
                var dot = new RectangleF(cr.X + 16 * s, cr.Y + (rowH - 22 * s) / 2, 22 * s, 22 * s);
                Color col = c.Level == 0 ? Green : c.Level == 1 ? Orange : Accent;
                using (var b = new SolidBrush(col)) g.FillEllipse(b, dot);
                Glyph(g, c.Level == 0 ? "check" : c.Level == 1 ? "!" : "i", dot, Color.White, 1.8f);
                float bw = c.Button == null ? 0 : Math.Max(84 * s, TextW(g, c.Button) + 28 * s);
                var tr = new RectangleF(dot.Right + 14 * s, cr.Y, cr.Width - (dot.Right - cr.X) - 30 * s - bw, rowH);
                using (var f = F(13.5f, true)) Txt(g, c.Title, f, Fg, new RectangleF(tr.X, tr.Y + 12 * s, tr.Width, 20 * s));
                using (var f = F(11.5f)) Txt(g, c.Detail, f, Sub, new RectangleF(tr.X, tr.Y + 33 * s, tr.Width, 18 * s));
                if (c.Button != null && c.Fix != null && cr.Y >= listArea.Y - 1 && cr.Bottom <= listArea.Bottom + 1)
                    Button(g, new RectangleF(cr.Right - 14 * s - bw, cr.Y + (rowH - 28 * s) / 2, bw, 28 * s), c.Button, () => { try { ck.Fix(); } catch (Exception ex) { Program.Log(ex); } }, c.Level == 1);
            }

            // apps que arrancan solas
            y += 8 * s;
            using (var f = F(15f, true)) Txt(g, "Apps que arrancan solas", f, Fg, new RectangleF(listArea.X + 4 * s, y, listArea.Width, 22 * s));
            y += 24 * s;
            using (var f = F(11.5f)) Txt(g, "Apagarlas no las desinstala: solo ya no se abren al prender la compu. Las que dicen \"del sistema\" se cambian en el Administrador de tareas.", f, Sub, new RectangleF(listArea.X + 4 * s, y, listArea.Width - 8 * s, 18 * s));
            y += 26 * s;
            float sh = Math.Max(1, startup.Count) * 46 * s + 8 * s;
            var sc = new RectangleF(listArea.X, y, listArea.Width, sh);
            if (sc.Bottom > listArea.Y && sc.Y < listArea.Bottom) Card(g, sc, 12);
            float sy = y + 4 * s;
            if (startup.Count == 0) using (var f = F(12.5f)) Txt(g, "Ninguna.", f, Sub, new RectangleF(sc.X + 16 * s, sy, sc.Width, 40 * s));
            using (var f = F(13f)) using (var fs = F(11f))
                foreach (var a in startup)
                {
                    var app = a;
                    var rr = new RectangleF(sc.X + 16 * s, sy, sc.Width - 32 * s, 46 * s); sy += 46 * s;
                    if (rr.Bottom < listArea.Y || rr.Y > listArea.Bottom) continue;
                    Txt(g, app.Name, f, app.Enabled ? Fg : Sub, new RectangleF(rr.X, rr.Y + 5 * s, rr.Width - 120 * s, 20 * s));
                    Txt(g, app.CanToggle ? System.IO.Path.GetFileName(app.Path) : System.IO.Path.GetFileName(app.Path) + "  ·  del sistema", fs, Sub, new RectangleF(rr.X, rr.Y + 24 * s, rr.Width - 120 * s, 16 * s));
                    if (rr.Y >= listArea.Y - 1 && rr.Bottom <= listArea.Bottom + 1)
                    {
                        if (app.CanToggle)
                            Switch(g, new RectangleF(rr.Right - 40 * s, rr.Y + (rr.Height - 22 * s) / 2, 40 * s, 22 * s), app.Enabled, () => { app.Set(!app.Enabled); Analyze(); });
                        else
                            Button(g, new RectangleF(rr.Right - 100 * s, rr.Y + (rr.Height - 26 * s) / 2, 100 * s, 26 * s), "Administrar", () => { try { Process.Start("taskmgr.exe", "/0 /startup"); } catch { } });
                    }
                    if (sy < sc.Bottom - 6 * s) using (var pen = new Pen(CardBorder)) g.DrawLine(pen, rr.X, rr.Bottom, rr.Right, rr.Bottom);
                }
            g.Restore(st);
            contentH = (sc.Bottom + scroll) - listArea.Y + 8 * s;
        }

        float TextW(Graphics g, string t) { using (var f = F(12.5f, true)) return g.MeasureString(t, f).Width; }
    }
}
