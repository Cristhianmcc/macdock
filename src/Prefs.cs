using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    // Opcion del dock que se puede mostrar tanto en el menu de clic derecho como en Preferencias
    class DockOption
    {
        public string Section, Text, Hint;
        public Func<bool> Get;
        public Action Toggle;
    }

    // Lo que Preferencias necesita del dock
    interface IPrefsHost
    {
        bool LightTheme { get; }
        float Scale { get; }
        List<DockOption> BuildOptions();
        int IconSize { get; set; }
        float Magnification { get; set; }
        int DeviceMode { get; set; }
        void ReloadConfigFromDisk();
        void CheckForUpdates(bool manual);
        void InstallUpdate();
    }

    // Ventana de Preferencias nativa (reemplaza al menu de PowerShell de ajustes.ps1).
    // Las opciones del dock se aplican al instante. Los ajustes de Windows siguen usando la logica probada de
    // ajustes.ps1 (con su respaldo y "Revertir todo"), pero sin consola: se ejecuta oculto en segundo plano.
    class PrefsForm : Form
    {
        static PrefsForm current;
        public static void Open(IPrefsHost host, string page = null)
        {
            if (current != null && !current.IsDisposed) { current.Activate(); if (page != null) current.SelectPage(page); return; }
            current = new PrefsForm(host);
            current.FormClosed += (o, e) => current = null;
            current.Show();
            if (page != null) current.SelectPage(page);
            current.Activate();
        }

        // Numero de opcion de ajustes.ps1, titulo, pagina
        static readonly object[][] WinOpts = {
            new object[] { 35, "Plan de energia para rendimiento (Balanceado en AMD Ryzen, Maximo en Intel)", "Windows: Gaming" },
            new object[] { 36, "MacDock en modo PC de escritorio + modo Gaming 0 % CPU", "Windows: Gaming" },
            new object[] { 37, "Optimizar Windows 11 para juegos (Game Mode, sin DVR, VRR, juegos en ventana)", "Windows: Gaming" },
            new object[] { 5,  "Elegir que programas arrancan al prender la PC", "Windows: Gaming" },
            new object[] { 12, "Apps de la tienda sin correr en segundo plano", "Windows: Gaming" },
            new object[] { 13, "Xbox Game Bar sin grabar en segundo plano", "Windows: Gaming" },
            new object[] { 1,  "Pantalla a 60 Hz con bateria (maxima enchufado)", "Windows: Laptop" },
            new object[] { 2,  "Sin Turbo Boost con bateria (menos calor, mas bateria)", "Windows: Laptop" },
            new object[] { 3,  "Hibernar al cerrar la tapa con bateria", "Windows: Laptop" },
            new object[] { 4,  "Apps del dia a dia con la grafica integrada (solo laptops)", "Windows: Laptop" },
            new object[] { 11, "App Nap: apps que no usas en modo eficiencia", "Windows: Laptop" },
            new object[] { 30, "Ahorro de energia automatico desde el 40 %", "Windows: Laptop" },
            new object[] { 31, "Con bateria: la pantalla se apaga a los 3 min y duerme a los 15", "Windows: Laptop" },
            new object[] { 14, "Arranque sin espera para los programas de inicio", "Windows: Velocidad" },
            new object[] { 15, "Menus que se abren al instante", "Windows: Velocidad" },
            new object[] { 9,  "Sin animaciones (todo se siente mas rapido)", "Windows: Velocidad" },
            new object[] { 6,  "Menu de clic derecho completo (sin 'Mostrar mas opciones')", "Windows: Apariencia" },
            new object[] { 7,  "Ver extensiones de archivo (.ps1, .py, .mp4)", "Windows: Apariencia" },
            new object[] { 8,  "Historial del portapapeles (Win + V)", "Windows: Apariencia" },
            new object[] { 16, "Esquinas activas (ventanas / escritorio)", "Windows: Apariencia" },
            new object[] { 32, "Explorador: vista 'Detalles' en todas las carpetas, sin grupos", "Windows: Apariencia" },
            new object[] { 17, "Color de acento azul de Mac", "Windows: Aspecto Mac" },
            new object[] { 18, "Cursor negro estilo Mac", "Windows: Aspecto Mac" },
            new object[] { 19, "Silencio: sin sonidos del sistema", "Windows: Aspecto Mac" },
            new object[] { 20, "Fondo de pantalla estilo Mac (aurora)", "Windows: Aspecto Mac" },
            new object[] { 21, "Barra superior estilo Mac", "Windows: Aspecto Mac" },
            new object[] { 22, "Letras suavizadas como en Mac", "Windows: Aspecto Mac" },
            new object[] { 23, "Pantalla de bloqueo con la aurora", "Windows: Aspecto Mac" },
            new object[] { 24, "Cursor un poco mas grande", "Windows: Aspecto Mac" },
            new object[] { 25, "Menu Inicio limpio (mas apps fijadas, sin Recomendado)", "Windows: Aspecto Mac" },
            new object[] { 26, "Explorador tipo Finder (favoritos en la barra lateral)", "Windows: Aspecto Mac" },
            new object[] { 27, "Modo claro de dia y oscuro de noche", "Windows: Aspecto Mac" },
            new object[] { 28, "Fondo dinamico segun la hora del dia", "Windows: Aspecto Mac" },
            new object[] { 29, "Notificaciones tranquilas (sin sonido ni sugerencias)", "Windows: Aspecto Mac" },
            new object[] { 33, "Carpetas azules estilo Mac (pide administrador una vez)", "Windows: Aspecto Mac" },
            new object[] { 10, "Sin publicidad personalizada ni sugerencias de Microsoft", "Windows: Privacidad" },
        };

        readonly IPrefsHost host;
        readonly float s; readonly bool light;
        readonly Color bg, side, fg, sub, card, line, accent = Color.FromArgb(10, 122, 255);
        readonly ListBox nav;
        readonly Panel content;
        readonly Label status;
        readonly List<string> pages = new List<string>();
        Dictionary<int, int> winState = new Dictionary<int, int>();
        bool winStateLoaded, busy;
        string currentPage;

        static string ScriptPath { get { return Path.Combine(Program.DataDir, "ajustes.ps1"); } }

        PrefsForm(IPrefsHost host)
        {
            this.host = host; s = host.Scale; light = host.LightTheme;
            bg = light ? Color.FromArgb(246, 246, 248) : Color.FromArgb(30, 30, 34);
            side = light ? Color.FromArgb(232, 232, 236) : Color.FromArgb(38, 38, 44);
            card = light ? Color.White : Color.FromArgb(44, 44, 50);
            fg = light ? Color.FromArgb(20, 20, 22) : Color.FromArgb(240, 240, 244);
            sub = light ? Color.FromArgb(110, 110, 118) : Color.FromArgb(160, 160, 168);
            line = light ? Color.FromArgb(220, 220, 226) : Color.FromArgb(58, 58, 66);

            Text = "Preferencias de MacDock";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size((int)(880 * s), (int)(600 * s));
            MinimumSize = new Size((int)(700 * s), (int)(460 * s));
            BackColor = bg; ForeColor = fg;
            Font = new Font(UiFont.Reg, 13f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            foreach (var o in host.BuildOptions()) if (!pages.Contains(o.Section)) pages.Add(o.Section);
            foreach (var w in WinOpts) if (!pages.Contains((string)w[2])) pages.Add((string)w[2]);
            pages.Add("Perfiles y restaurar");
            pages.Add("Actualizaciones");

            nav = new ListBox
            {
                Dock = DockStyle.Left, Width = (int)(220 * s), BorderStyle = BorderStyle.None, BackColor = side, ForeColor = fg,
                DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = (int)(32 * s), IntegralHeight = false
            };
            nav.Items.AddRange(pages.ToArray());
            nav.DrawItem += (o, e) =>
            {
                if (e.Index < 0) return;
                bool sel = (e.State & DrawItemState.Selected) != 0;
                using (var b = new SolidBrush(sel ? accent : side)) e.Graphics.FillRectangle(b, e.Bounds);
                bool isWin = pages[e.Index].StartsWith("Windows:");
                TextRenderer.DrawText(e.Graphics, pages[e.Index], Font, new Rectangle(e.Bounds.X + (int)(14 * s), e.Bounds.Y, e.Bounds.Width - (int)(20 * s), e.Bounds.Height),
                    sel ? Color.White : (isWin ? sub : fg), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            };
            nav.SelectedIndexChanged += (o, e) => { if (nav.SelectedIndex >= 0) ShowPage(pages[nav.SelectedIndex]); };

            content = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = bg, Padding = new Padding((int)(24 * s), (int)(16 * s), (int)(24 * s), (int)(16 * s)) };
            status = new Label { Dock = DockStyle.Bottom, Height = (int)(28 * s), ForeColor = sub, BackColor = bg, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding((int)(16 * s), 0, 0, 0) };

            Controls.Add(content);
            Controls.Add(status);
            Controls.Add(nav);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (nav.SelectedIndex < 0) nav.SelectedIndex = 0;
            LoadWinState();
        }

        public void SelectPage(string p) { int i = pages.IndexOf(p); if (i >= 0) nav.SelectedIndex = i; }

        // ---------------- construccion de paginas ----------------
        int y;
        void ShowPage(string page)
        {
            currentPage = page;
            content.SuspendLayout();
            foreach (Control c in content.Controls.Cast<Control>().ToList()) { content.Controls.Remove(c); c.Dispose(); }
            content.AutoScrollPosition = new Point(0, 0);
            y = (int)(8 * s);
            AddTitle(page);

            if (page.StartsWith("Windows:")) BuildWindowsPage(page);
            else if (page == "Perfiles y restaurar") BuildProfilesPage();
            else if (page == "Actualizaciones") BuildUpdatesPage();
            else BuildDockPage(page);

            content.ResumeLayout();
        }

        int RowWidth { get { return content.ClientSize.Width - content.Padding.Horizontal - (int)(4 * s); } }

        void AddTitle(string t)
        {
            var l = new Label { Text = t.Replace("Windows: ", "Ajustes de Windows · "), AutoSize = true, ForeColor = fg, Font = new Font(UiFont.Semi, 20f * s, FontStyle.Regular, GraphicsUnit.Pixel), Location = new Point(content.Padding.Left, y) };
            content.Controls.Add(l);
            y += (int)(44 * s);
        }

        Label AddNote(string t)
        {
            var l = new Label { Text = t, AutoSize = false, ForeColor = sub, Location = new Point(content.Padding.Left, y), Width = RowWidth };
            using (var g = CreateGraphics()) l.Height = (int)Math.Ceiling(g.MeasureString(t, Font, RowWidth).Height) + (int)(4 * s);
            content.Controls.Add(l);
            y += l.Height + (int)(10 * s);
            return l;
        }

        void AddCheck(DockOption o)
        {
            var cb = new CheckBox { Text = o.Text, Checked = o.Get(), AutoSize = false, Width = RowWidth, Height = (int)(30 * s), Location = new Point(content.Padding.Left, y), ForeColor = fg, FlatStyle = FlatStyle.Standard, BackColor = bg };
            cb.CheckedChanged += (sender, e) =>
            {
                try { if (o.Get() != cb.Checked) o.Toggle(); } catch (Exception ex) { Program.Log(ex); }
                bool now = o.Get(); if (now != cb.Checked) cb.Checked = now; // el dock puede rechazar el cambio
            };
            content.Controls.Add(cb);
            y += cb.Height;
            if (!string.IsNullOrEmpty(o.Hint))
            {
                var l = new Label { Text = o.Hint, AutoSize = false, ForeColor = sub, Location = new Point(content.Padding.Left + (int)(22 * s), y), Width = RowWidth - (int)(22 * s) };
                using (var g = CreateGraphics()) l.Height = (int)Math.Ceiling(g.MeasureString(o.Hint, Font, l.Width).Height);
                content.Controls.Add(l);
                y += l.Height + (int)(6 * s);
            }
        }

        void AddSlider(string label, int min, int max, int val, Func<int, string> fmt, Action<int> onChange)
        {
            var l = new Label { Text = label + ": " + fmt(val), AutoSize = true, ForeColor = fg, Location = new Point(content.Padding.Left, y) };
            content.Controls.Add(l);
            y += (int)(24 * s);
            var tb = new TrackBar { Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, val)), TickStyle = TickStyle.None, Width = Math.Min(RowWidth, (int)(420 * s)), Location = new Point(content.Padding.Left, y), BackColor = bg };
            var debounce = new System.Windows.Forms.Timer { Interval = 120 };
            debounce.Tick += (o, e) => { debounce.Stop(); try { onChange(tb.Value); } catch (Exception ex) { Program.Log(ex); } };
            tb.ValueChanged += (o, e) => { l.Text = label + ": " + fmt(tb.Value); debounce.Stop(); debounce.Start(); };
            tb.Disposed += (o, e) => debounce.Dispose();
            content.Controls.Add(tb);
            y += tb.Height + (int)(8 * s);
        }

        Button AddButton(string text, bool primary, Action click, int x = -1)
        {
            var b = Toast.MakeBtn(text, s, primary, light);
            b.Location = new Point(x >= 0 ? x : content.Padding.Left, y);
            b.Click += (o, e) => { try { click(); } catch (Exception ex) { Program.Log(ex); MessageBox.Show(this, ex.Message, Text); } };
            content.Controls.Add(b);
            return b;
        }

        void BuildDockPage(string page)
        {
            if (page == "Dock")
            {
                AddSlider("Tamano de los iconos", 32, 80, host.IconSize, v => v + " px", v => host.IconSize = v);
                AddSlider("Efecto lupa", 10, 25, (int)Math.Round(host.Magnification * 10), v => (v / 10f).ToString("0.0") + "x", v => host.Magnification = v / 10f);
                var l = new Label { Text = "Tipo de equipo", AutoSize = true, ForeColor = fg, Location = new Point(content.Padding.Left, y) };
                content.Controls.Add(l); y += (int)(24 * s);
                var cmb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = (int)(360 * s), Location = new Point(content.Padding.Left, y) };
                cmb.Items.AddRange(new object[] { "Automatico (detecta si tiene bateria)", "PC de escritorio (alto rendimiento)", "Laptop (bateria y eficiencia)" });
                cmb.SelectedIndex = Math.Max(0, Math.Min(2, host.DeviceMode));
                cmb.SelectedIndexChanged += (o, e) => { host.DeviceMode = cmb.SelectedIndex; };
                content.Controls.Add(cmb); y += cmb.Height + (int)(16 * s);
            }
            foreach (var o in host.BuildOptions().Where(x => x.Section == page)) AddCheck(o);
        }

        // ---------------- ajustes de Windows (ajustes.ps1 en segundo plano) ----------------
        void BuildWindowsPage(string page)
        {
            if (!File.Exists(ScriptPath)) { AddNote("No se encontro ajustes.ps1 en " + Program.DataDir + ". Reinstala MacDock para usar esta seccion."); return; }
            AddNote("Cada ajuste se guarda en un respaldo y se puede deshacer en 'Perfiles y restaurar'." + (winStateLoaded ? "" : "\nLeyendo el estado actual…"));
            foreach (var w in WinOpts.Where(x => (string)x[2] == page))
            {
                int n = (int)w[0]; string title = (string)w[1];
                bool interactive = n == 4 || n == 5;
                int st; winState.TryGetValue(n, out st);
                var lbl = new Label { Text = title, AutoSize = false, ForeColor = fg, Location = new Point(content.Padding.Left, y + (int)(4 * s)), Width = RowWidth - (int)(190 * s), Height = (int)(24 * s), AutoEllipsis = true };
                content.Controls.Add(lbl);
                if (st == 1 && !interactive)
                {
                    var ok = new Label { Text = "✓ Activo", AutoSize = true, ForeColor = Color.FromArgb(48, 179, 88), Location = new Point(content.Padding.Left + RowWidth - (int)(170 * s), y + (int)(4 * s)) };
                    content.Controls.Add(ok);
                }
                string btnText = interactive ? "Abrir…" : (st == 1 ? "Aplicar de nuevo" : "Aplicar");
                var b = Toast.MakeBtn(btnText, s, !interactive && st != 1, light);
                b.Location = new Point(content.Padding.Left + RowWidth - b.Width, y);
                b.Enabled = !busy;
                int num = n;
                b.Click += (o, e) => { if (interactive) OpenInteractive(num); else RunScript("-Aplicar " + num, "Aplicando: " + title); };
                content.Controls.Add(b);
                y += Math.Max(b.Height, lbl.Height) + (int)(12 * s);
            }
        }

        void BuildProfilesPage()
        {
            AddNote("Aplica varios ajustes de una vez. Todo queda en el respaldo y se puede deshacer con 'Revertir todo'.");
            AddButton("Perfil PC de escritorio (rendimiento y gaming)", true, () => RunScript("-Aplicar P", "Aplicando perfil PC de escritorio")); y += (int)(40 * s);
            AddButton("Perfil laptop (bateria)", false, () => RunScript("-Aplicar L", "Aplicando perfil laptop")); y += (int)(40 * s);
            AddButton("Todo el aspecto Mac", false, () => RunScript("-Aplicar M", "Aplicando aspecto Mac")); y += (int)(56 * s);
            AddNote("Devuelve Windows a como estaba antes de usar estos ajustes (solo lo que se aplico desde aqui o desde el menu anterior).");
            AddButton("Revertir todo", false, () =>
            {
                if (MessageBox.Show(this, "Se revertiran todos los ajustes de Windows aplicados con MacDock. ¿Continuar?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    RunScript("-Revertir", "Revirtiendo ajustes");
            });
            y += (int)(40 * s);
        }

        void BuildUpdatesPage()
        {
            AddNote("Version instalada: " + Updater.Current.ToString(3) + (Updater.Available != null ? "\nNueva version disponible: " + Updater.Available.ToString(3) : ""));
            foreach (var o in host.BuildOptions().Where(x => x.Section == "Actualizaciones")) AddCheck(o);
            y += (int)(8 * s);
            if (Updater.Available != null) { AddButton("Descargar e instalar " + Updater.Available.ToString(3), true, () => host.InstallUpdate()); y += (int)(40 * s); }
            AddButton("Buscar actualizaciones ahora", Updater.Available == null, () => { status.Text = "Buscando actualizaciones…"; host.CheckForUpdates(true); });
            y += (int)(48 * s);
            AddNote("Las versiones se descargan de github.com/iFrancoPantoja/macdock (Releases) y se verifica su firma SHA-256 antes de abrir el instalador. Nunca se instala nada sin que lo confirmes.");
        }

        public static void RefreshUpdatesPage()
        {
            if (current != null && !current.IsDisposed && current.currentPage == "Actualizaciones") { current.status.Text = ""; current.ShowPage("Actualizaciones"); }
        }

        void OpenInteractive(int n)
        {
            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            Process.Start(new ProcessStartInfo(psExe, "-NoProfile -ExecutionPolicy Bypass -File \"" + ScriptPath + "\" -Opcion " + n) { UseShellExecute = true });
        }

        void LoadWinState()
        {
            if (!File.Exists(ScriptPath)) return;
            RunScriptRaw("-Estado", output =>
            {
                var d = new Dictionary<int, int>();
                foreach (var ln in output.Split('\n'))
                {
                    string t = ln.Trim();
                    if (!t.StartsWith("@@ESTADO ")) continue;
                    foreach (var kv in t.Substring(9).Split(';'))
                    {
                        var p = kv.Split('='); int k, v;
                        if (p.Length == 2 && int.TryParse(p[0], out k) && int.TryParse(p[1], out v)) d[k] = v;
                    }
                }
                winState = d; winStateLoaded = true;
                if (currentPage != null && currentPage.StartsWith("Windows:")) ShowPage(currentPage);
            });
        }

        void RunScript(string args, string label)
        {
            if (busy) return;
            busy = true; status.Text = label + "…"; UseWaitCursor = true;
            if (currentPage != null) ShowPage(currentPage);
            RunScriptRaw(args + " -SinReiniciarDock", output =>
            {
                busy = false; UseWaitCursor = false; status.Text = "";
                var errors = output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("@@ERROR ")).Select(l => l.Substring(8)).ToList();
                bool explorer = output.Contains("@@EXPLORER=1"), dock = output.Contains("@@DOCK=1");
                if (dock) { try { host.ReloadConfigFromDisk(); } catch (Exception ex) { Program.Log(ex); } }
                if (errors.Count > 0) MessageBox.Show(this, "Algunos ajustes no se aplicaron:\n\n" + string.Join("\n", errors), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else status.Text = "Listo.";
                if (explorer && MessageBox.Show(this, "Algunos cambios se ven al reiniciar el Explorador de Windows (se cierran las carpetas abiertas). ¿Reiniciarlo ahora?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    RestartExplorer();
                LoadWinState();
            });
        }

        // Ejecuta ajustes.ps1 oculto y devuelve su salida en el hilo de la interfaz
        void RunScriptRaw(string args, Action<string> done)
        {
            var th = new Thread(() =>
            {
                string output = "";
                try
                {
                    string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    var psi = new ProcessStartInfo(psExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + ScriptPath + "\" " + args)
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };
                    using (var p = Process.Start(psi))
                    {
                        var err = p.StandardError.ReadToEndAsync();
                        output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(120000);
                        try { if (!string.IsNullOrWhiteSpace(err.Result)) Program.Log("ajustes.ps1 " + args + ": " + err.Result); } catch { }
                    }
                }
                catch (Exception ex) { Program.Log(ex); output = "@@ERROR " + ex.Message; }
                try { if (!IsDisposed) BeginInvoke(new Action(() => { if (!IsDisposed) done(output); })); } catch { }
            });
            th.IsBackground = true; th.Start();
        }

        static void RestartExplorer()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("explorer")) { try { p.Kill(); p.WaitForExit(3000); } catch { } finally { p.Dispose(); } }
                Thread.Sleep(1500);
                if (Process.GetProcessesByName("explorer").Length == 0) Process.Start("explorer.exe");
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }
}
