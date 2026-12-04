using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    // Actualizaciones desde GitHub Releases (iFrancoPantoja/macdock).
    // - Revisa como maximo una vez al dia, en segundo plano y nunca con un juego en pantalla completa.
    // - Nunca instala solo: muestra un aviso y tu decides.
    // - Verifica el SHA-256 publicado por GitHub Actions antes de ejecutar el instalador.
    static class Updater
    {
        const string Repo = "iFrancoPantoja/macdock";
        const string ZipName = "MacDock-Instalador.zip";
        static int busy;

        public static Version Current { get { return Assembly.GetExecutingAssembly().GetName().Version; } }
        public static Version Available; static string zipUrl, shaUrl;
        static string StampFile { get { return Path.Combine(Program.DataDir, "update-check.txt"); } }

        public static bool DueForAutoCheck()
        {
            try
            {
                if (!File.Exists(StampFile)) return true;
                return (DateTime.UtcNow - File.GetLastWriteTimeUtc(StampFile)).TotalHours >= 24;
            }
            catch { return true; }
        }

        // onResult se llama en un hilo en segundo plano: (hay version nueva?, mensaje de error o null)
        public static void CheckAsync(Action<bool, string> onResult)
        {
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool newer = false; string err = null;
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    string json;
                    using (var wc = NewClient()) json = wc.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest");
                    var tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?([0-9.]+)\"");
                    if (!tag.Success) throw new Exception("No se encontro ninguna version publicada.");
                    var v = new Version(tag.Groups[1].Value);
                    zipUrl = FindAsset(json, ZipName);
                    shaUrl = FindAsset(json, ZipName + ".sha256");
                    try { File.WriteAllText(StampFile, DateTime.UtcNow.ToString("o")); } catch { }
                    if (Normalize(v) > Normalize(Current) && zipUrl != null && shaUrl != null) { Available = v; newer = true; }
                }
                catch (WebException wex)
                {
                    var hr = wex.Response as HttpWebResponse;
                    err = hr != null && hr.StatusCode == HttpStatusCode.NotFound ? "Todavia no hay versiones publicadas en GitHub Releases." : "No se pudo conectar con GitHub.";
                }
                catch (Exception ex) { err = ex.Message; }
                finally { Interlocked.Exchange(ref busy, 0); }
                if (onResult != null) try { onResult(newer, err); } catch { }
            });
        }

        static Version Normalize(Version v) { return new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision)); }

        static string FindAsset(string json, string name)
        {
            var m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(https://github\\.com/[^\"]*/" + Regex.Escape(name) + ")\"");
            return m.Success ? m.Groups[1].Value : null;
        }

        static WebClient NewClient()
        {
            var wc = new WebClient();
            wc.Headers[HttpRequestHeader.UserAgent] = "MacDock/" + Current;
            return wc;
        }

        // Descarga, verifica el SHA-256 y abre el instalador. onDone(error o null) en segundo plano.
        public static void DownloadAndInstallAsync(Action<string> onDone)
        {
            if (Available == null || zipUrl == null || shaUrl == null) { if (onDone != null) onDone("No hay ninguna actualizacion lista."); return; }
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err = null;
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    string dir = Path.Combine(Path.GetTempPath(), "MacDock-update-" + Available);
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.CreateDirectory(dir);
                    string zip = Path.Combine(dir, ZipName);
                    string expected;
                    using (var wc = NewClient())
                    {
                        wc.DownloadFile(zipUrl, zip);
                        expected = wc.DownloadString(shaUrl).Trim().Split(' ', '\t')[0].ToLowerInvariant();
                    }
                    string actual;
                    using (var sha = SHA256.Create()) using (var fs = File.OpenRead(zip))
                        actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                    if (expected.Length != 64 || actual != expected) throw new Exception("La descarga no coincide con la firma SHA-256 publicada. No se instalo nada.");
                    string outDir = Path.Combine(dir, "instalador");
                    ZipFile.ExtractToDirectory(zip, outDir);
                    string setup = Path.Combine(outDir, "Instalar MacDock.exe");
                    if (!File.Exists(setup)) throw new Exception("El paquete no trae 'Instalar MacDock.exe'.");
                    Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true, WorkingDirectory = outDir });
                }
                catch (Exception ex) { err = ex.Message; Program.Log(ex); }
                finally { Interlocked.Exchange(ref busy, 0); }
                if (onDone != null) try { onDone(err); } catch { }
            });
        }
    }
}
