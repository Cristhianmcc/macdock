using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    // Instalador / desinstalador completo: respalda y restaura absolutamente toda la configuracion de Windows
    static class Setup
    {
        const string Title = "MacDock";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string UninstKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDock";

        static string Dir { get { return Program.DataDir; } }
        static string Exe { get { return Path.Combine(Dir, "MacDock.exe"); } }
        static string BackupDir { get { return Path.Combine(Dir, "respaldo"); } }
        static string BackupIni { get { return Path.Combine(BackupDir, "original.ini"); } }
        static string AjustesPs1 { get { return Path.Combine(Dir, "ajustes.ps1"); } }
        static string StartupLnk { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "MacDock.lnk"); } }

        static readonly string[][] RegTweaks = {
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", "1", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", "1", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", "0", "1" },
            new[] { @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", "0", "1" },
        };

        static readonly string[] CursorNames = {
            "Arrow", "Help", "AppStarting", "Wait", "Crosshair", "IBeam", "NWPen", "No",
            "SizeNS", "SizeWE", "SizeNWSE", "SizeNESW", "SizeAll", "UpArrow", "Hand", "Pin", "Person"
        };

        // ---- fuente Inter (licencia libre SIL OFL), instalada solo para este usuario ----
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern int AddFontResource(string f);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool RemoveFontResource(string f);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, int m, IntPtr w, IntPtr l, int f, int t, out IntPtr r);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] static extern bool SpiPtr(int a, int u, IntPtr p, int f);

        static readonly string[][] Fonts = {
            new[] { "Inter-Regular.ttf", "Inter (TrueType)" },
            new[] { "Inter-Medium.ttf", "Inter Medium (TrueType)" },
            new[] { "Inter-SemiBold.ttf", "Inter SemiBold (TrueType)" },
        };
        const string FontsKey = @"Software\Microsoft\Windows NT\CurrentVersion\Fonts";
        static string UserFontsDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Fonts"); } }

        static void FontsChanged() { IntPtr r; SendMessageTimeout(new IntPtr(0xffff), 0x1D, IntPtr.Zero, IntPtr.Zero, 2, 2000, out r); }

        static void InstallFonts()
        {
            try
            {
                Directory.CreateDirectory(UserFontsDir);
                var asm = typeof(Setup).Assembly;
                foreach (var f in Fonts)
                {
                    string dst = Path.Combine(UserFontsDir, f[0]);
                    using (var s = asm.GetManifestResourceStream(f[0]))
                    {
                        if (s == null) continue;
                        if (!File.Exists(dst)) using (var o = File.Create(dst)) s.CopyTo(o);
                    }
                    using (var k = Registry.CurrentUser.CreateSubKey(FontsKey)) k.SetValue(f[1], dst);
                    AddFontResource(dst);
                }
                using (var s = asm.GetManifestResourceStream("OFL.txt"))
                    if (s != null) using (var o = File.Create(Path.Combine(Dir, "Inter-licencia-OFL.txt"))) s.CopyTo(o);
                FontsChanged();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void UninstallFonts()
        {
            try
            {
                foreach (var f in Fonts)
                {
                    string dst = Path.Combine(UserFontsDir, f[0]);
                    RemoveFontResource(dst);
                    try { using (var k = Registry.CurrentUser.OpenSubKey(FontsKey, true)) if (k != null) k.DeleteValue(f[1], false); } catch { }
                    try { File.Delete(dst); } catch { }
                }
                FontsChanged();
            }
            catch { }
        }

        static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) try { File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true); } catch { }
            foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
        }

        static void SaveAndApplyTweaks()
        {
            try
            {
                if (!File.Exists(BackupIni))
                {
                    var lines = new List<string>();
                    foreach (var t in RegTweaks)
                    {
                        object val = null;
                        try { using (var k = Registry.CurrentUser.OpenSubKey(t[0], false)) if (k != null) val = k.GetValue(t[1]); } catch { }
                        lines.Add(t[0] + "|" + t[1] + "=" + (val == null ? "NULL" : Convert.ToInt32(val).ToString()));
                    }
                    File.WriteAllLines(BackupIni, lines.ToArray());
                }
                foreach (var t in RegTweaks)
                {
                    try { using (var k = Registry.CurrentUser.CreateSubKey(t[0])) k.SetValue(t[1], int.Parse(t[2]), RegistryValueKind.DWord); } catch { }
                }
            }
            catch { }
        }

        static void RestoreTweaksAndDefaults()
        {
            // 1) Si existe original.ini, restaurar valores exactos respaldados
            try
            {
                if (File.Exists(BackupIni))
                {
                    foreach (var line in File.ReadAllLines(BackupIni))
                    {
                        var kv = line.Split(new[] { '=' }, 2); if (kv.Length < 2) continue;
                        var kp = kv[0].Split(new[] { '|' }, 2); if (kp.Length < 2) continue;
                        try
                        {
                            using (var k = Registry.CurrentUser.OpenSubKey(kp[0], true))
                            {
                                if (k == null) continue;
                                if (kv[1] == "NULL") k.DeleteValue(kp[1], false);
                                else k.SetValue(kp[1], int.Parse(kv[1]), RegistryValueKind.DWord);
                            }
                        }
                        catch { }
                    }
                }
                else
                {
                    // Si no existia original.ini, restaurar los valores estandar de Windows 11
                    foreach (var t in RegTweaks)
                    {
                        try { using (var k = Registry.CurrentUser.CreateSubKey(t[0])) k.SetValue(t[1], int.Parse(t[3]), RegistryValueKind.DWord); } catch { }
                    }
                }
            }
            catch { }

            // 2) Restaurar cursores originales de Windows Aero (por si tenia el cursor negro de Mac o tamano 40)
            try
            {
                using (var curKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors", true))
                {
                    if (curKey != null)
                    {
                        string arrow = Convert.ToString(curKey.GetValue("Arrow", ""));
                        string def = Convert.ToString(curKey.GetValue("", ""));
                        int baseSz = Convert.ToInt32(curKey.GetValue("CursorBaseSize", 32));
                        if (def == "MacDock" || arrow.IndexOf("mac-flecha", StringComparison.OrdinalIgnoreCase) >= 0 || baseSz == 40)
                        {
                            using (var sch = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Control Panel\Cursors\Schemes", false))
                            {
                                if (sch != null)
                                {
                                    string aero = Convert.ToString(sch.GetValue("Windows Aero", ""));
                                    var parts = aero.Split(',');
                                    for (int i = 0; i < CursorNames.Length && i < parts.Length; i++)
                                    {
                                        string p = parts[i].Trim();
                                        if (!string.IsNullOrEmpty(p)) curKey.SetValue(CursorNames[i], p, RegistryValueKind.ExpandString);
                                    }
                                }
                            }
                            curKey.SetValue("", "Windows Default", RegistryValueKind.String);
                            curKey.SetValue("CursorBaseSize", 32, RegistryValueKind.DWord);
                            SpiPtr(0x0057, 0, IntPtr.Zero, 3); // SPI_SETCURSORS
                        }
                    }
                }
            }
            catch { }

            // 3) Restaurar fondo de pantalla oficial de Windows si apuntaba a la carpeta de MacDock
            try
            {
                using (var dsk = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", true))
                {
                    if (dsk != null)
                    {
                        string wp = Convert.ToString(dsk.GetValue("WallPaper", ""));
                        if (wp.IndexOf(@"\MacDock\", StringComparison.OrdinalIgnoreCase) >= 0 || (!string.IsNullOrEmpty(wp) && !File.Exists(wp)))
                        {
                            string defWall = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Web\Wallpaper\Windows\img0.jpg");
                            if (File.Exists(defWall))
                            {
                                dsk.SetValue("WallPaper", defWall, RegistryValueKind.String);
                                N.SpiStr(0x0014, 0, defWall, 3); // SPI_SETDESKWALLPAPER
                            }
                        }
                        dsk.SetValue("FontSmoothing", "2", RegistryValueKind.String);
                        dsk.SetValue("FontSmoothingType", 2, RegistryValueKind.DWord); // ClearType estandar
                        dsk.SetValue("MenuShowDelay", "400", RegistryValueKind.String);
                        SpiPtr(0x200B, 0, new IntPtr(2), 3);
                        SpiPtr(0x006B, 400, IntPtr.Zero, 3);
                    }
                }
            }
            catch { }

            // 4) Restaurar menu de clic derecho de Windows 11, Inicio, Galeria y vistas del Explorador
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}", false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\CLSID\{f874310e-b6b7-47dc-bc84-b9e6b38f5903}", false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}", false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\AllFolders\Shell", false); } catch { }
            try
            {
                using (var adv = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", true))
                {
                    if (adv != null)
                    {
                        adv.SetValue("Start_Layout", 0, RegistryValueKind.DWord);
                        adv.SetValue("Start_TrackDocs", 1, RegistryValueKind.DWord);
                        adv.SetValue("Start_TrackProgs", 1, RegistryValueKind.DWord);
                        adv.SetValue("Start_IrisRecommendations", 1, RegistryValueKind.DWord);
                        adv.SetValue("Start_AccountNotifications", 1, RegistryValueKind.DWord);
                    }
                }
                using (var pol = Registry.CurrentUser.OpenSubKey(@"Software\Policies\Microsoft\Windows\Explorer", true))
                    if (pol != null) pol.DeleteValue("HideRecommendedSection", false);
            }
            catch { }

            // 5) Restaurar sonidos de Windows si estaban en silencio (.None)
            try
            {
                using (var sch = Registry.CurrentUser.OpenSubKey(@"AppEvents\Schemes", true))
                {
                    if (sch != null && Convert.ToString(sch.GetValue("", "")) == ".None")
                        sch.SetValue("", ".Default", RegistryValueKind.String);
                }
            }
            catch { }
        }

        static void StopRunningDock()
        {
            int myPid = Process.GetCurrentProcess().Id;
            for (int a = 0; a < 3; a++)
            {
                IntPtr h = N.FindWindow(null, "MacDockWindow");
                if (h == IntPtr.Zero) break;
                N.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
                for (int i = 0; i < 20; i++)
                {
                    if (N.FindWindow(null, "MacDockWindow") == IntPtr.Zero) break;
                    Thread.Sleep(100);
                }
            }
            // Esperar a que cualquier proceso MacDock.exe previo termine y libere el ejecutable (o cerrarlo si quedo en otro escritorio o bloqueado)
            try
            {
                foreach (var p in Process.GetProcessesByName("MacDock"))
                {
                    try
                    {
                        if (p.Id == myPid) continue;
                        if (!p.WaitForExit(2500))
                        {
                            p.Kill();
                            p.WaitForExit(2500);
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            // Confirmar que Windows libero el bloqueo de archivo antes de sobreescribir MacDock.exe
            if (!string.Equals(Path.GetFullPath(Application.ExecutablePath), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase))
            {
                for (int w = 0; w < 15 && File.Exists(Exe); w++)
                {
                    try { using (var fs = new FileStream(Exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) break; }
                    catch { Thread.Sleep(150); }
                }
            }
        }

        static string FindAjustesScript()
        {
            if (File.Exists(AjustesPs1)) return AjustesPs1;
            try
            {
                string srcDir = Path.GetDirectoryName(Application.ExecutablePath);
                string c1 = Path.Combine(srcDir, "ajustes.ps1");
                if (File.Exists(c1)) return c1;
                string c2 = Path.Combine(srcDir, "..", "src", "ajustes.ps1");
                if (File.Exists(c2)) return Path.GetFullPath(c2);
            }
            catch { }
            return null;
        }

        static void CopyAjustesIfPresent()
        {
            try
            {
                string found = FindAjustesScript();
                if (found != null && !string.Equals(Path.GetFullPath(found), Path.GetFullPath(AjustesPs1), StringComparison.OrdinalIgnoreCase))
                    File.Copy(found, AjustesPs1, true);
            }
            catch { }
        }

        static void RestoreTaskbarAndMonitors()
        {
            try
            {
                IntPtr tray = N.FindWindow("Shell_TrayWnd", null);
                if (tray != IntPtr.Zero)
                {
                    var abd = new N.APPBARDATA(); abd.cbSize = Marshal.SizeOf(typeof(N.APPBARDATA));
                    abd.hWnd = tray;
                    int state = (int)N.SHAppBarMessage(4, ref abd);
                    if ((state & 1) != 0)
                    {
                        abd.lParam = new IntPtr(state & ~1);
                        N.SHAppBarMessage(10, ref abd); // Desactivar auto-ocultar de la barra de Windows
                    }
                    N.ShowWindow(tray, 5);
                }
                N.EnumWindows((h, l) =>
                {
                    if (N.ClassOf(h) == "Shell_SecondaryTrayWnd") N.ShowWindow(h, 5);
                    return true;
                }, IntPtr.Zero);

                foreach (var scr in Screen.AllScreens)
                {
                    var b = scr.Bounds;
                    var rc = new N.RECT { left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom - (scr.Primary ? 48 : 0) };
                    N.SpiRect(0x002F, 0, ref rc, 0);
                }
            }
            catch { }
        }

        public static void Install()
        {
            if (MessageBox.Show(
                "Se instalara el dock estilo Mac:\n\n" +
                "  - Dock con tus apps fijadas (iconos reales y efecto lupa)\n" +
                "  - Barra superior con Centro de Control, vista previa y Multi-Monitor\n" +
                "  - Modo oscuro y menos sugerencias/anuncios de Windows\n" +
                "  - Fuente Inter (estilo Mac, licencia libre) solo para tu usuario\n" +
                "  - Se inicia solo con Windows\n\n" +
                "Antes se hace un respaldo de tu configuracion. Puedes desinstalarlo\n" +
                "cuando quieras desde Configuracion > Aplicaciones o con \"Desinstalar MacDock\".\n\n" +
                "Continuar?", Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            try
            {
                StopRunningDock();
                Directory.CreateDirectory(Dir);
                Directory.CreateDirectory(BackupDir);
                string mig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MacDock", "migrar");
                if (Directory.Exists(mig)) { CopyDir(mig, Dir); try { Directory.Delete(mig, true); } catch { } }

                string self = Application.ExecutablePath;
                if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase))
                    File.Copy(self, Exe, true);
                File.WriteAllText(Exe + ".config",
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<configuration>\r\n" +
                    "  <startup><supportedRuntime version=\"v4.0\" sku=\".NETFramework,Version=v4.8\"/></startup>\r\n" +
                    "  <runtime><gcConcurrent enabled=\"true\"/><legacyUnhandledExceptionPolicy enabled=\"1\"/></runtime>\r\n</configuration>\r\n");

                SaveAndApplyTweaks();

                try { Shell.CreateLnkArgs(StartupLnk, Exe, ""); } catch { }

                using (var k = Registry.CurrentUser.CreateSubKey(UninstKey))
                {
                    k.SetValue("DisplayName", "MacDock (dock estilo Mac)");
                    k.SetValue("DisplayVersion", "3.9");
                    k.SetValue("Publisher", "MacDock Open Source Project");
                    k.SetValue("DisplayIcon", Exe);
                    k.SetValue("InstallLocation", Dir);
                    k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", 160, RegistryValueKind.DWord);
                }

                var cfg = new Config(Path.Combine(Dir, "config.ini"));
                cfg.MenuBar = true;
                cfg.Save();

                InstallFonts();
                CopyAjustesIfPresent();
                try
                {
                    string startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                    Shell.CreateLnkArgs(Path.Combine(startMenu, "Desinstalar MacDock.lnk"), Exe, "--uninstall");
                    Shell.CreateLnkArgs(Path.Combine(startMenu, "MacDock.lnk"), Exe, "");
                    Shell.CreateLnkArgs(Path.Combine(startMenu, "Finder.lnk"), Exe, "--finder");
                    if (File.Exists(AjustesPs1))
                    {
                        string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                        Shell.CreateLnkArgs(Path.Combine(startMenu, "Ajustes de Windows (bateria y mas).lnk"), psExe, "-NoProfile -File \"" + AjustesPs1 + "\"");
                    }
                }
                catch { }

                Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = true, WorkingDirectory = Dir });
                if (File.Exists(AjustesPs1) && MessageBox.Show("Listo, el dock ya esta funcionando.\n\nTip: clic derecho sobre el dock para ver las opciones.\n\n" +
                    "Quieres abrir ahora los Ajustes de Windows (rendimiento PC, bateria Laptop, aspecto Mac)?\n" +
                    "Tambien los encuentras despues en el menu Inicio.", Title, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    Process.Start(new ProcessStartInfo(psExe, "-NoProfile -ExecutionPolicy Bypass -File \"" + AjustesPs1 + "\"") { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                MessageBox.Show("No se pudo completar la instalacion:\n" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public static void Uninstall()
        {
            if (MessageBox.Show(
                "Se quitara el dock y Windows volvera por completo a como estaba antes\n" +
                "(barra de tareas, cursor, fondo, menu de clic derecho, iconos y ajustes).\n\n" +
                "Continuar?", Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            try
            {
                StopRunningDock();

                // 1) Revertir todos los cambios aplicados desde ajustes.ps1 (tanto respaldados en JSON como valores por defecto)
                string psScript = FindAjustesScript();
                if (psScript != null)
                {
                    try
                    {
                        string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                        var p = Process.Start(new ProcessStartInfo(psExe, "-NoProfile -ExecutionPolicy Bypass -File \"" + psScript + "\" -Revertir")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (p != null) p.WaitForExit(45000);
                    }
                    catch { }
                    StopRunningDock();
                }

                // 2) Quitar inicios automaticos (tanto acceso directo en Startup como clave Run antigua si existia)
                try { if (File.Exists(StartupLnk)) File.Delete(StartupLnk); } catch { }
                try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) if (k != null) k.DeleteValue("MacDock", false); } catch { }
                try { Registry.CurrentUser.DeleteSubKeyTree(UninstKey, false); } catch { }
                try
                {
                    string startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                    File.Delete(Path.Combine(startMenu, "Desinstalar MacDock.lnk"));
                    File.Delete(Path.Combine(startMenu, "MacDock.lnk"));
                    File.Delete(Path.Combine(startMenu, "Finder.lnk"));
                    File.Delete(Path.Combine(startMenu, "Ajustes de Windows (bateria y mas).lnk"));
                }
                catch { }

                // 3) Restaurar registro, cursores, fondo, ClearType, menu contextual y barra lateral del Explorador
                RestoreTweaksAndDefaults();

                // 4) Mostrar iconos del escritorio si estaban ocultos y restaurar la barra de tareas en todos los monitores
                try { if (!DesktopIcons.Visible) DesktopIcons.Toggle(); } catch { }
                RestoreTaskbarAndMonitors();
                N.BroadcastSetting("ImmersiveColorSet");

                UninstallFonts();
                try { Directory.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MacDock"), true); } catch { }

                try
                {
                    if (Directory.Exists(Dir))
                    {
                        foreach (var f in Directory.GetFiles(Dir)) { try { File.Delete(f); } catch { } }
                        foreach (var d in Directory.GetDirectories(Dir)) { try { Directory.Delete(d, true); } catch { } }
                    }
                }
                catch { }

                // 5) Reiniciar el Explorador de Windows limpiamente para que el menu de clic derecho, iconos y barra de tareas se refresquen al instante
                try
                {
                    foreach (var ep in Process.GetProcessesByName("explorer"))
                    {
                        try { ep.CloseMainWindow(); } catch { }
                    }
                    Thread.Sleep(800);
                    if (Process.GetProcessesByName("explorer").Length == 0) Process.Start("explorer.exe");
                }
                catch { }

                MessageBox.Show("MacDock se desinstalo por completo y todos los ajustes de Windows volvieron a la normalidad.", Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                MessageBox.Show("Hubo un problema al desinstalar:\n" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
