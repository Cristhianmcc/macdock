using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MacDock
{
    // ¿Es un juego? Se reconoce por la carpeta donde esta instalado (Steam, Epic, Riot, Xbox, GOG, EA, Ubisoft...)
    // o porque esta en tu lista (juegos.txt). Asi MacDock no se mete con el juego aunque no este en pantalla completa:
    // no le pone botones de Mac, no lo mueve, no lo pone en modo eficiencia.
    static class GameDetect
    {
        static readonly string[] Folders = {
            @"\steamapps\common\", @"\epic games\", @"\riot games\", @"\xboxgames\", @"\modifiablewindowsapps\",
            @"\gog galaxy\games\", @"\gog games\", @"\ea games\", @"\origin games\", @"\ubisoft game launcher\games\",
            @"\rockstar games\", @"\roblox\versions\", @"\amazon games\library\", @"\itch\apps\", @"\battle.net\games\" };
        // lanzadores y tiendas: no son el juego (en ellos si se vale todo lo de MacDock)
        static readonly string[] NotGames = {
            @"\epic games\launcher\", @"\riot games\riot client\", @"\rockstar games\launcher\", @"\ea desktop\", @"\gog galaxy\galaxyclient" };
        static readonly HashSet<string> KnownExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "robloxplayerbeta.exe", "minecraft.windows.exe", "league of legends.exe", "valorant-win64-shipping.exe",
            "fortniteclient-win64-shipping.exe", "cs2.exe", "dota2.exe", "r5apex.exe", "overwatch.exe", "gta5.exe",
            "rocketleague.exe", "eldenring.exe", "fifa23.exe", "fc24.exe", "fc25.exe", "cod.exe", "destiny2.exe" };
        static readonly HashSet<string> Mine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<uint, bool> byPid = new Dictionary<uint, bool>();
        static bool loaded;

        static string ListFile { get { return Path.Combine(Program.DataDir, "juegos.txt"); } }

        static void Load()
        {
            if (loaded) return; loaded = true;
            try
            {
                if (File.Exists(ListFile))
                    foreach (var l in File.ReadAllLines(ListFile)) { var t = l.Trim(); if (t != "" && !t.StartsWith("#")) Mine.Add(Path.GetFileName(t)); }
                else
                    File.WriteAllText(ListFile, "# Tus juegos que MacDock no reconozca solo: un nombre de programa por linea (ej. MiJuego.exe)\r\n");
            }
            catch { }
        }

        public static bool IsGamePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            Load();
            string p = path.ToLowerInvariant(), exe = Path.GetFileName(p);
            if (Mine.Contains(exe) || KnownExes.Contains(exe)) return true;
            foreach (var n in NotGames) if (p.Contains(n)) return false;
            foreach (var f in Folders) if (p.Contains(f)) return true;
            return false;
        }

        public static bool IsGameWindow(IntPtr h)
        {
            if (h == IntPtr.Zero) return false;
            uint pid; N.GetWindowThreadProcessId(h, out pid);
            return IsGamePid(pid);
        }

        public static bool IsGamePid(uint pid)
        {
            lock (byPid)
            {
                bool g;
                if (byPid.TryGetValue(pid, out g)) return g;
                string path = ""; try { path = N.ProcessPath(pid); } catch { }
                g = IsGamePath(path);
                if (byPid.Count > 300) byPid.Clear();
                byPid[pid] = g;
                return g;
            }
        }
    }

    // Lo que pasa mientras juegas (o ves algo a pantalla completa), como el "Modo de juego" de macOS:
    //  - nada de MacDock se pone encima del juego (avisos, botones, dock, barra): los avisos esperan a que termines
    //  - atajos de MacDock apagados (Alt+Espacio, Alt+Tab...) para que el juego reciba sus teclas
    //  - si es un juego: el juego va primero (prioridad mas alta) y las apps de fondo bajan a modo eficiencia
    static class GameState
    {
        public static bool Quiet;          // pantalla completa o juego: no molestar
        public static bool Boosted;        // le dimos prioridad a un juego
        static readonly List<string[]> pending = new List<string[]>();

        // los avisos (concentracion, alarmas) que llegan durante el juego se muestran al salir
        public static bool Defer(string title, string text)
        {
            if (!Quiet) return false;
            lock (pending) { if (pending.Count < 5) pending.Add(new[] { title, text }); }
            return true;
        }

        public static void SetQuiet(bool q)
        {
            if (q == Quiet) return;
            Quiet = q;
            if (!q)
            {
                List<string[]> list;
                lock (pending) { list = new List<string[]>(pending); pending.Clear(); }
                foreach (var b in list) Banner.Show(b[0], b[1]);
            }
        }

        // ---------- dar prioridad al juego ----------
        [DllImport("kernel32.dll")] static extern uint GetPriorityClass(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool SetPriorityClass(IntPtr h, uint c);
        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);
        static readonly Guid HighPerformance = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        static uint boostedPid; static bool raisedPriority; static Guid? prevScheme;
        static string PlanFile { get { return Path.Combine(Program.DataDir, "plan-energia-antes-del-juego.txt"); } }

        // si MacDock se cerro a media partida, al abrirse regresa tu plan de energia (si no, se quedaba en alto rendimiento gastando bateria)
        public static void FixLeftoverPlan()
        {
            try
            {
                if (!File.Exists(PlanFile)) return;
                var g = new Guid(File.ReadAllText(PlanFile).Trim());
                PowerSetActiveScheme(IntPtr.Zero, ref g);
                File.Delete(PlanFile);
            }
            catch { }
        }

        public static void Boost(uint gamePid, AppNap nap, ICollection<string> backgroundApps, string gameExe)
        {
            if (Boosted) return;
            Boosted = true;
            // 1) el juego primero (un poco arriba de lo normal; "alta" puede trabar el resto de Windows)
            try
            {
                IntPtr h = N.OpenProcess(0x0200 | 0x1000, false, gamePid);
                if (h != IntPtr.Zero)
                    try { if (GetPriorityClass(h) == 0x20 && SetPriorityClass(h, 0x8000)) { boostedPid = gamePid; raisedPriority = true; } }
                    finally { N.CloseHandle(h); }
            }
            catch { }
            // 2) con cargador: plan de energia de alto rendimiento (si la compu lo tiene); se regresa al terminar
            try
            {
                if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online)
                {
                    IntPtr cur;
                    if (PowerGetActiveScheme(IntPtr.Zero, out cur) == 0)
                    {
                        var g = (Guid)Marshal.PtrToStructure(cur, typeof(Guid)); LocalFree(cur);
                        var hp = HighPerformance;
                        if (g != hp && PowerSetActiveScheme(IntPtr.Zero, ref hp) == 0)
                        {
                            prevScheme = g;
                            try { Directory.CreateDirectory(Program.DataDir); File.WriteAllText(PlanFile, g.ToString()); } catch { }
                        }
                    }
                }
            }
            catch { }
            // 3) apps de fondo con ventana (navegadores, WhatsApp...) en modo eficiencia; las que suenan (musica, llamadas) no
            try { if (nap != null && backgroundApps != null) nap.Update(backgroundApps, gameExe); } catch (Exception ex) { Program.Log(ex); }
        }

        public static void Unboost(AppNap nap)
        {
            if (!Boosted) return;
            Boosted = false;
            try
            {
                if (raisedPriority)
                {
                    IntPtr h = N.OpenProcess(0x0200 | 0x1000, false, boostedPid);
                    if (h != IntPtr.Zero) try { if (GetPriorityClass(h) == 0x8000) SetPriorityClass(h, 0x20); } finally { N.CloseHandle(h); }
                }
            }
            catch { }
            raisedPriority = false;
            try { if (prevScheme.HasValue) { var g = prevScheme.Value; PowerSetActiveScheme(IntPtr.Zero, ref g); } } catch { }
            prevScheme = null;
            try { File.Delete(PlanFile); } catch { }
            try { if (nap != null) nap.WakeAll(); } catch { }
        }
    }
}
