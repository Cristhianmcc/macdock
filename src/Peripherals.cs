using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MacDock
{
    enum PeripheralKind { Headset, Mouse, Other }

    class PeripheralBattery
    {
        public PeripheralKind Kind;
        public string Name;
        public int Percent;
        public bool Charging;
        public string Connection; // "2.4 GHz", "USB", "Bluetooth"
        public bool IsLowBatteryAlert;
    }

    // Lectura nativa (Win32 HID + SetupAPI Bluetooth) de bateria de perifericos inalambricos:
    // - Corsair HS80 MAX Wireless / Bragi (dongle 2.4 GHz y carga USB, sin necesitar iCUE).
    // - Glorious Model O 2 PRO / Series Wireless (dongle 2.4 GHz y carga USB, sin necesitar Glorious CORE).
    // - Fallback universal Bluetooth (DEVPKEY_Bluetooth_Battery) para cualquier audifono/mouse Bluetooth conectado.
    // Disenado para 0% CPU en juegos: consulta asincrona en segundo plano, nunca bloquea la UI ni retiene handles HID abiertos.
    static class PeripheralMonitor
    {
        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, string enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(IntPtr g, string enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr dev, ref Guid g, uint idx, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, out uint req, IntPtr dev);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint idx, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA dev, ref DEVPROPKEY key, out uint propType, byte[] buf, uint bufSize, out uint reqSize, uint flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFile(string fn, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(IntPtr h, byte[] buf, uint len, out uint written, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(IntPtr h, byte[] buf, uint len, out uint read, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetOverlappedResult(IntPtr h, ref OVERLAPPED ov, out uint transferred, bool wait);
        [DllImport("kernel32.dll")] static extern IntPtr CreateEvent(IntPtr sa, bool manual, bool init, string name);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll")] static extern bool CancelIo(IntPtr h);

        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(IntPtr h, byte[] buf, uint len);
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(IntPtr h, byte[] buf, uint len);
        [DllImport("hid.dll")] static extern bool HidD_GetAttributes(IntPtr h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetProductString(IntPtr h, StringBuilder sb, uint len);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr ppd);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr ppd);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr ppd, out HIDP_CAPS caps);
        [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, [Out] HIDP_VALUE_CAPS[] caps, ref ushort len, IntPtr ppd);

        [StructLayout(LayoutKind.Sequential)]
        struct OVERLAPPED { public IntPtr Internal, InternalHigh; public uint Offset, OffsetHigh; public IntPtr hEvent; }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid InterfaceClassGuid; public uint Flags; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct DEVPROPKEY { public Guid fmtid; public uint pid; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDD_ATTRIBUTES { public uint Size; public ushort VendorID, ProductID, VersionNumber; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
            public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage; public byte ReportID; public byte IsAlias;
            public ushort BitField, LinkCollection, LinkUsage, LinkUsagePage;
            public byte IsRange, IsStringRange, IsDesignatorRange, IsAbsolute, HasNull, Reserved;
            public ushort BitSize, ReportCount;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 5)] public ushort[] Reserved2;
            public uint UnitsExp, Units;
            public int LogicalMin, LogicalMax, PhysicalMin, PhysicalMax;
            public ushort UsageMin, UsageMax, StringMin, StringMax, DesignatorMin, DesignatorMax, DataIndexMin, DataIndexMax;
        }

        static readonly object syncLock = new object();
        static List<PeripheralBattery> cached = new List<PeripheralBattery>();
        static string lastKey = "";
        static DateTime lastPoll = DateTime.MinValue;
        static int polling = 0;

        // Estado para detectar eventos estilo macOS (exclusivo para los audifonos Corsair HS80 MAX, sin repetir):
        // 1) Al conectar el cable USB de carga (muestra 1 sola vez "Cargando · XX%" o "Carga completa · 100%").
        // 2) Al llegar al 100% mientras carga (muestra 1 sola vez "¡Carga completa! · 100%").
        // 3) Al encender los audifonos en modo inalambrico (muestra 1 sola vez "Conectado · XX%").
        static bool firstPollDone = false;
        static readonly Dictionary<PeripheralKind, int> lastSeenPct = new Dictionary<PeripheralKind, int>();
        static readonly Dictionary<PeripheralKind, string> lastSeenConn = new Dictionary<PeripheralKind, string>();
        static readonly Dictionary<PeripheralKind, bool> lastSeenPresent = new Dictionary<PeripheralKind, bool>();
        static readonly Dictionary<PeripheralKind, int> missedPollCount = new Dictionary<PeripheralKind, int>();
        static readonly Dictionary<PeripheralKind, PeripheralBattery> lastValidItem = new Dictionary<PeripheralKind, PeripheralBattery>();
        static readonly Dictionary<PeripheralKind, bool> armedForFull = new Dictionary<PeripheralKind, bool>();
        static readonly Dictionary<PeripheralKind, bool> notifiedFull = new Dictionary<PeripheralKind, bool>();
        static readonly Dictionary<PeripheralKind, bool> notifiedLow = new Dictionary<PeripheralKind, bool>();
        public static Action<PeripheralBattery> OnChargeComplete;

        public static List<PeripheralBattery> GetSnapshot()
        {
            lock (syncLock)
            {
                return new List<PeripheralBattery>(cached);
            }
        }

        public static string SnapshotKey(List<PeripheralBattery> list)
        {
            if (list == null || list.Count == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                sb.Append((int)p.Kind).Append(':').Append(p.Percent).Append(':').Append(p.Charging ? '1' : '0').Append('|');
            }
            return sb.ToString();
        }

        public static void RequestRefreshAsync(bool force, Action onChanged)
        {
            if (!force && (DateTime.Now - lastPoll).TotalSeconds < 14) return;
            if (Interlocked.CompareExchange(ref polling, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var found = QueryAll();
                    bool changed = false;
                    var completed = new List<PeripheralBattery>();
                    lock (syncLock)
                    {
                        CheckChargeCompletionLocked(found, completed);
                        string k = SnapshotKey(found);
                        cached = found;
                        lastPoll = DateTime.Now;
                        if (k != lastKey) { lastKey = k; changed = true; }
                    }
                    if ((changed || force) && onChanged != null)
                        onChanged();
                    if (completed.Count > 0 && OnChargeComplete != null)
                    {
                        for (int i = 0; i < completed.Count; i++)
                            OnChargeComplete(completed[i]);
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref polling, 0);
                }
            });
        }

        static void CheckChargeCompletionLocked(List<PeripheralBattery> list, List<PeripheralBattery> completed)
        {
            var presentNow = new HashSet<PeripheralKind>();
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var p = list[i];
                    presentNow.Add(p.Kind);
                    missedPollCount[p.Kind] = 0;
                    lastValidItem[p.Kind] = p;

                    // El pop-up 3D automatico es exclusivo para los audifonos (Corsair HS80 MAX);
                    // nunca molestar con el mouse cuando se usa conectado por cable (wired).
                    if (p.Kind != PeripheralKind.Headset) continue;

                    int prevPct;
                    bool hadPrev = lastSeenPct.TryGetValue(p.Kind, out prevPct);
                    string prevConn = "";
                    lastSeenConn.TryGetValue(p.Kind, out prevConn);
                    bool wasPresent = false;
                    lastSeenPresent.TryGetValue(p.Kind, out wasPresent);

                    lastSeenPct[p.Kind] = p.Percent;
                    lastSeenConn[p.Kind] = p.Connection ?? "";
                    lastSeenPresent[p.Kind] = true;

                    bool triggerPopup = false;

                    // Caso A: Se acaba de conectar por cable USB (transicion real a USB) -> sale 1 sola vez
                    if (p.Connection == "USB" && prevConn != "USB")
                    {
                        triggerPopup = true;
                        notifiedLow[p.Kind] = false;
                        if (p.Percent >= 100)
                        {
                            notifiedFull[p.Kind] = true;
                            armedForFull[p.Kind] = false;
                        }
                        else
                        {
                            notifiedFull[p.Kind] = false;
                            armedForFull[p.Kind] = true;
                        }
                    }
                    // Caso B: Se acaba de encender en modo inalambrico (2.4 GHz / Bluetooth) tras estar apagado -> sale 1 sola vez
                    else if (firstPollDone && !wasPresent && p.Connection != "USB")
                    {
                        triggerPopup = true;
                        if (p.Percent <= 15 && p.Percent > 0 && !p.Charging)
                        {
                            p.IsLowBatteryAlert = true;
                            notifiedLow[p.Kind] = true;
                        }
                    }
                    // Caso C: Sigue conectado -> controlar 100% al cargar y Alerta 3D de bateria baja (<= 15%) al descargarse
                    else
                    {
                        if (p.Charging || p.Connection == "USB")
                        {
                            notifiedLow[p.Kind] = false;
                            if (p.Percent < 100)
                            {
                                notifiedFull[p.Kind] = false;
                                armedForFull[p.Kind] = true;
                            }
                            else if (p.Percent >= 100)
                            {
                                bool armed = false, already = false;
                                armedForFull.TryGetValue(p.Kind, out armed);
                                notifiedFull.TryGetValue(p.Kind, out already);
                                if (!already && (armed || (hadPrev && prevPct < 100)))
                                {
                                    notifiedFull[p.Kind] = true;
                                    armedForFull[p.Kind] = false;
                                    triggerPopup = true;
                                }
                            }
                        }
                        else
                        {
                            if (p.Percent < 100) notifiedFull[p.Kind] = false;
                            // Re-armar alerta de bateria baja solo si vuelve a superar 22% (evita alertas repetidas por fluctuaciones de voltaje)
                            if (p.Percent > 22)
                            {
                                notifiedLow[p.Kind] = false;
                            }
                            else if (p.Percent <= 15 && p.Percent > 0)
                            {
                                bool alreadyLow = false;
                                notifiedLow.TryGetValue(p.Kind, out alreadyLow);
                                if (!alreadyLow)
                                {
                                    notifiedLow[p.Kind] = true;
                                    p.IsLowBatteryAlert = true;
                                    triggerPopup = true;
                                }
                            }
                        }
                    }

                    if (triggerPopup)
                        completed.Add(p);
                }
            }

            // Requerir 2 lecturas seguidas ausentes antes de dar un periferico por desconectado (evita falsos reconectados si el bus USB esta ocupado)
            foreach (PeripheralKind k in new[] { PeripheralKind.Headset, PeripheralKind.Mouse })
            {
                if (!presentNow.Contains(k))
                {
                    int misses = 0;
                    missedPollCount.TryGetValue(k, out misses);
                    misses++;
                    missedPollCount[k] = misses;
                    if (misses == 1 && list != null)
                    {
                        PeripheralBattery cachedItem;
                        if (lastValidItem.TryGetValue(k, out cachedItem) && cachedItem != null)
                            list.Add(cachedItem);
                    }
                    else if (misses >= 2)
                    {
                        lastSeenPresent[k] = false;
                        lastSeenConn[k] = "";
                        lastValidItem.Remove(k);
                    }
                }
            }
            firstPollDone = true;
        }

        static List<PeripheralBattery> QueryAll()
        {
            var results = new List<PeripheralBattery>();
            PeripheralBattery bestHeadset = null;
            PeripheralBattery bestMouse = null;

            QueryHidDevices(ref bestHeadset, ref bestMouse);
            QueryBluetoothDevices(ref bestHeadset, ref bestMouse);

            if (bestHeadset != null) results.Add(bestHeadset);
            if (bestMouse != null) results.Add(bestMouse);
            return results;
        }

        static void QueryHidDevices(ref PeripheralBattery bestHeadset, ref PeripheralBattery bestMouse)
        {
            Guid g;
            HidD_GetHidGuid(out g);
            IntPtr set = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, 0x12); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return;
            try
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
                for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref data); i++)
                {
                    uint req;
                    SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    if (req == 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal((int)req);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref data, buf, req, out req, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                        if (string.IsNullOrEmpty(path)) continue;
                        string low = path.ToLowerInvariant();
                        bool isCorsair = low.Contains("vid_1b1c");
                        bool isGlorious = low.Contains("vid_258a");
                        if (!isCorsair && !isGlorious) continue;

                        if (isCorsair)
                        {
                            var b = TryQueryCorsairBragi(path);
                            if (b != null)
                            {
                                // Preferir conexion USB (cargando) si tanto el cable como el dongle responden
                                if (bestHeadset == null || (b.Charging && !bestHeadset.Charging) || (b.Connection == "USB" && bestHeadset.Connection != "USB"))
                                    bestHeadset = b;
                            }
                        }
                        else if (isGlorious)
                        {
                            var b = TryQueryGloriousMouse(path);
                            if (b != null)
                            {
                                if (bestMouse == null || (b.Charging && !bestMouse.Charging) || (b.Connection == "USB" && bestMouse.Connection != "USB"))
                                    bestMouse = b;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                }
            }
            catch { }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }

        static byte GetFirstReportId(IntPtr ppd, int reportType, ushort capCount, byte fallback)
        {
            if (capCount == 0) return fallback;
            try
            {
                ushort n = capCount;
                var vc = new HIDP_VALUE_CAPS[n];
                if (HidP_GetValueCaps(reportType, vc, ref n, ppd) == 0x00110000 && n > 0)
                    return vc[0].ReportID;
            }
            catch { }
            return fallback;
        }

        static byte[] WriteReadOverlapped(IntPtr h, byte[] outBuf, int inLen, int timeoutMs)
        {
            IntPtr evW = CreateEvent(IntPtr.Zero, true, false, null);
            if (evW == IntPtr.Zero) return null;
            try
            {
                var ovW = new OVERLAPPED { hEvent = evW };
                uint written;
                bool wok = WriteFile(h, outBuf, (uint)outBuf.Length, out written, ref ovW);
                if (!wok)
                {
                    if (Marshal.GetLastWin32Error() != 997) return null; // ERROR_IO_PENDING
                    if (WaitForSingleObject(evW, (uint)timeoutMs) != 0) { CancelIo(h); return null; }
                    if (!GetOverlappedResult(h, ref ovW, out written, false)) return null;
                }

                // Leer hasta 3 paquetes por si llega primero un evento asincrono distinto a la respuesta GET
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    var inBuf = new byte[inLen];
                    IntPtr evR = CreateEvent(IntPtr.Zero, true, false, null);
                    if (evR == IntPtr.Zero) return null;
                    try
                    {
                        var ovR = new OVERLAPPED { hEvent = evR };
                        uint read;
                        bool rok = ReadFile(h, inBuf, (uint)inBuf.Length, out read, ref ovR);
                        if (!rok)
                        {
                            if (Marshal.GetLastWin32Error() != 997) return null;
                            if (WaitForSingleObject(evR, (uint)timeoutMs) != 0) { CancelIo(h); return null; }
                            if (!GetOverlappedResult(h, ref ovR, out read, false)) return null;
                        }
                        if (read >= 6 && inBuf[2] == 0x02) return inBuf;
                    }
                    finally { CloseHandle(evR); }
                }
                return null;
            }
            finally { CloseHandle(evW); }
        }

        // Corsair Bragi (HS80 MAX Wireless 1B1C:2A0F / 1B1C:2A0E, HS80 RGB, Virtuoso, etc.)
        static PeripheralBattery TryQueryCorsairBragi(string path)
        {
            IntPtr h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero); // FILE_FLAG_OVERLAPPED
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return null;
            try
            {
                var attr = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf(typeof(HIDD_ATTRIBUTES)) };
                if (!HidD_GetAttributes(h, ref attr) || attr.VendorID != 0x1B1C) return null;

                IntPtr ppd;
                if (!HidD_GetPreparsedData(h, out ppd)) return null;
                HIDP_CAPS caps;
                byte outRepId;
                try
                {
                    HidP_GetCaps(ppd, out caps);
                    // Interfaz Bragi de comandos: UsagePage 0xFF42, Usage 0x0001, reportes de 64 bytes
                    if (caps.UsagePage != 0xFF42 || caps.Usage != 0x0001 || caps.OutputReportByteLength < 64 || caps.InputReportByteLength < 64)
                        return null;
                    outRepId = GetFirstReportId(ppd, 1, caps.NumberOutputValueCaps, 0x02);
                }
                finally { HidD_FreePreparsedData(ppd); }

                var prodSb = new StringBuilder(256);
                HidD_GetProductString(h, prodSb, 512);
                string prod = prodSb.ToString().Trim();
                string prodLow = prod.ToLowerInvariant();
                bool isReceiver = attr.ProductID == 0x2A0F || attr.ProductID == 0x0A6B || attr.ProductID == 0x0A64 ||
                                  prodLow.Contains("receiver") || prodLow.Contains("dongle");
                bool isWired = attr.ProductID == 0x2A0E || attr.ProductID == 0x0A6A || !isReceiver;

                byte targetDev = 0x08; // 0x08 = propio dispositivo (cable USB)
                if (isReceiver)
                {
                    // Consultar bitmap de subdispositivos conectados (Propiedad 0x36) al dongle (0x08):
                    // Si bitmap == 0, el audifono esta apagado/desconectado (retorna en <2ms sin timeout).
                    var qSub = new byte[caps.OutputReportByteLength];
                    qSub[0] = outRepId; qSub[1] = 0x08; qSub[2] = 0x02; qSub[3] = 0x36;
                    var rSub = WriteReadOverlapped(h, qSub, caps.InputReportByteLength, 140);
                    if (rSub == null || rSub[3] != 0x00) return null;
                    byte bitmap = rSub[4];
                    if (bitmap == 0) return null; // Apagado / desconectado -> no mostrar en la barra!

                    int childIdx = -1;
                    for (int bit = 1; bit < 8; bit++)
                    {
                        if ((bitmap & (1 << bit)) != 0) { childIdx = bit; break; }
                    }
                    if (childIdx < 0) return null;
                    targetDev = (byte)(0x08 | childIdx);
                }

                // Propiedad 0x0F: nivel de bateria en decimas de porcentaje (0..1000).
                // Nota de hardware Corsair HS80 MAX: el ADC / PMIC de proteccion de bateria satura en 0x03DE (990 decimas = 99.0%) al terminar la carga.
                var qLvl = new byte[caps.OutputReportByteLength];
                qLvl[0] = outRepId; qLvl[1] = targetDev; qLvl[2] = 0x02; qLvl[3] = 0x0F;
                var rLvl = WriteReadOverlapped(h, qLvl, caps.InputReportByteLength, 180);
                if (rLvl == null || rLvl[3] != 0x00) return null;
                int rawTenths = rLvl[4] | (rLvl[5] << 8);
                if (rawTenths < 0 || rawTenths > 1050) return null;
                int pct = rawTenths >= 990 ? 100 : Math.Max(0, Math.Min(100, (int)Math.Round(rawTenths / 10.0)));

                // Propiedad 0x10: estado de carga (1 = cargando, 2 = descargando/bateria, 3 = lleno)
                bool charging = isWired && pct < 100;
                var qSt = new byte[caps.OutputReportByteLength];
                qSt[0] = outRepId; qSt[1] = targetDev; qSt[2] = 0x02; qSt[3] = 0x10;
                var rSt = WriteReadOverlapped(h, qSt, caps.InputReportByteLength, 160);
                if (rSt != null && rSt[3] == 0x00)
                {
                    byte st = rSt[4];
                    if (st == 3) pct = 100;
                    charging = (st == 1 && pct < 100) || (isWired && pct < 100);
                }

                string cleanName = string.IsNullOrEmpty(prod) ? "CORSAIR HS80 MAX"
                    : prod.Replace("Gaming Receiver", "").Replace("Gaming Headset", "").Replace("WIRELESS", "").Replace("Wireless", "").Trim();
                if (cleanName.Length == 0) cleanName = "CORSAIR HS80 MAX";

                return new PeripheralBattery
                {
                    Kind = PeripheralKind.Headset,
                    Name = cleanName,
                    Percent = pct,
                    Charging = charging,
                    Connection = isWired ? "USB" : "2.4 GHz"
                };
            }
            catch { return null; }
            finally { CloseHandle(h); }
        }

        // Glorious Wireless Mice (Model O 2 PRO 258A:201B / 258A:2035, Model O/D Wireless, etc.)
        static PeripheralBattery TryQueryGloriousMouse(string path)
        {
            IntPtr h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return null;
            try
            {
                var attr = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf(typeof(HIDD_ATTRIBUTES)) };
                if (!HidD_GetAttributes(h, ref attr) || attr.VendorID != 0x258A) return null;

                IntPtr ppd;
                if (!HidD_GetPreparsedData(h, out ppd)) return null;
                HIDP_CAPS caps;
                try
                {
                    HidP_GetCaps(ppd, out caps);
                    // Interfaz de Feature Report de 65 bytes (UsagePage >= 0xFF00)
                    if (caps.FeatureReportByteLength < 65 || caps.UsagePage < 0xFF00) return null;
                }
                finally { HidD_FreePreparsedData(ppd); }

                var reqBuf = new byte[caps.FeatureReportByteLength];
                reqBuf[0] = 0x00; reqBuf[3] = 0x02; reqBuf[4] = 0x02; reqBuf[6] = 0x83;
                if (!HidD_SetFeature(h, reqBuf, (uint)reqBuf.Length)) return null;
                Thread.Sleep(35);

                var respBuf = new byte[caps.FeatureReportByteLength];
                respBuf[0] = 0x00;
                if (!HidD_GetFeature(h, respBuf, (uint)respBuf.Length)) return null;

                // Respuesta esperada: [00 A1 00 02 02 00 83 <status> <percent> ...]
                if (respBuf[1] != 0xA1 || respBuf[6] != 0x83) return null;
                byte status = respBuf[7];
                int pct = respBuf[8];
                // status 0x01 = apagado/desconectado, 0x03 = suspension profunda
                if (status == 0x01 || status == 0x03 || pct <= 0 || pct > 100) return null;

                var prodSb = new StringBuilder(256);
                HidD_GetProductString(h, prodSb, 512);
                string prod = prodSb.ToString().Trim();
                string prodLow = prod.ToLowerInvariant();

                // PIDs tipicos de dongle inalambrico Glorious vs modo cable USB
                bool isWirelessDongle = attr.ProductID == 0x2035 || attr.ProductID == 0x2022 || attr.ProductID == 0x2023 ||
                                        attr.ProductID == 0x2024 || attr.ProductID == 0x2025 || attr.ProductID == 0x2107 || attr.ProductID == 0x2117 ||
                                        prodLow.Contains("dongle") || prodLow.Contains("receiver") || prodLow.Contains("wireless");
                bool isWired = !isWirelessDongle && (attr.ProductID == 0x201B || attr.ProductID == 0x2011 || attr.ProductID == 0x2012 || attr.ProductID == 0x2013 || attr.ProductID == 0x2014);
                bool charging = (status == 0x02) || (isWired && pct < 100);

                string cleanName = string.IsNullOrEmpty(prod) ? "Glorious Mouse" : prod;
                return new PeripheralBattery
                {
                    Kind = PeripheralKind.Mouse,
                    Name = cleanName,
                    Percent = pct,
                    Charging = charging,
                    Connection = isWired ? "USB" : "2.4 GHz"
                };
            }
            catch { return null; }
            finally { CloseHandle(h); }
        }

        // Fallback Bluetooth nativo via SetupAPI (DEVPKEY_Bluetooth_Battery) por si el usuario conecta sus audifonos/mouse por Bluetooth
        static void QueryBluetoothDevices(ref PeripheralBattery bestHeadset, ref PeripheralBattery bestMouse)
        {
            if (bestHeadset != null && bestMouse != null) return;
            IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, "BTHENUM", IntPtr.Zero, 0x06); // DIGCF_PRESENT | DIGCF_ALLCLASSES
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return;
            try
            {
                var keyBat = new DEVPROPKEY { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
                var keyConn = new DEVPROPKEY { fmtid = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), pid = 15 }; // DEVPKEY_Bluetooth_AepIsConnected
                var keyName = new DEVPROPKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 }; // DEVPKEY_Device_FriendlyName
                var keyDesc = new DEVPROPKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 2 };  // DEVPKEY_Device_DeviceDesc

                var dev = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA)) };
                var buf = new byte[512];
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref dev); i++)
                {
                    uint pType, req;
                    if (!SetupDiGetDevicePropertyW(set, ref dev, ref keyBat, out pType, buf, (uint)buf.Length, out req, 0) || req < 1)
                        continue;
                    int pct = buf[0];
                    if (pct <= 0 || pct > 100) continue;

                    // Verificar que este realmente conectado si Windows expone la propiedad
                    if (SetupDiGetDevicePropertyW(set, ref dev, ref keyConn, out pType, buf, (uint)buf.Length, out req, 0) && req >= 1)
                    {
                        if (buf[0] == 0) continue;
                    }

                    string name = "";
                    if (SetupDiGetDevicePropertyW(set, ref dev, ref keyName, out pType, buf, (uint)buf.Length, out req, 0) && req > 2)
                        name = Encoding.Unicode.GetString(buf, 0, (int)req).TrimEnd('\0');
                    else if (SetupDiGetDevicePropertyW(set, ref dev, ref keyDesc, out pType, buf, (uint)buf.Length, out req, 0) && req > 2)
                        name = Encoding.Unicode.GetString(buf, 0, (int)req).TrimEnd('\0');

                    string low = name.ToLowerInvariant();
                    bool looksMouse = low.Contains("mouse") || low.Contains("glorious") || low.Contains("model o") || low.Contains("model d") || low.Contains("raton") || low.Contains("logitech mx") || low.Contains("viper") || low.Contains("superlight");
                    bool looksHeadset = low.Contains("hs80") || low.Contains("corsair") || low.Contains("headset") || low.Contains("headphone") || low.Contains("audio") || low.Contains("airpod") || low.Contains("buds") || low.Contains("hands-free") || low.Contains("audifono");

                    if (looksMouse && bestMouse == null)
                    {
                        bestMouse = new PeripheralBattery { Kind = PeripheralKind.Mouse, Name = string.IsNullOrEmpty(name) ? "Mouse Bluetooth" : name, Percent = pct, Charging = false, Connection = "Bluetooth" };
                    }
                    else if ((looksHeadset || !looksMouse) && bestHeadset == null)
                    {
                        bestHeadset = new PeripheralBattery { Kind = PeripheralKind.Headset, Name = string.IsNullOrEmpty(name) ? "Auriculares BT" : name, Percent = pct, Charging = false, Connection = "Bluetooth" };
                    }
                }
            }
            catch { }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
    }

    // Pop-up flotante estilo macOS (AirPods Max / Magic Mouse proximity card) con renderizado 3D vectorial procedimental
    // cuando tus Corsair HS80 MAX (o mouse inalambrico) terminan de cargarse al 100%.
    // No roba el foco (WS_EX_NOACTIVATE), animacion suave a 60 FPS y cierre automatico a los 5.5 segundos.
    class PeripheralChargePopup : Form
    {
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); CaptureGuard.Apply(Handle); }

        static PeripheralChargePopup current;

        public static void ShowPopup(PeripheralBattery pb, float scale, bool light, Screen scr = null)
        {
            if (pb == null) return;
            try
            {
                if (current != null && !current.IsDisposed) { current.Close(); current.Dispose(); current = null; }
                current = new PeripheralChargePopup(pb, scale, light, scr ?? Screen.PrimaryScreen);
                current.Show();
            }
            catch { }
        }

        readonly PeripheralBattery item;
        readonly float s;
        readonly bool light;
        readonly bool isLowAlert;
        readonly int W, H, targetX, targetY;
        int curY;
        float animT = 0f, floatPhase = 0f, ringProg = 0f;
        bool closingAnim = false;
        DateTime shownAt = DateTime.Now;
        System.Windows.Forms.Timer animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        RectangleF rClose;
        Bitmap frameBmp;

        PeripheralChargePopup(PeripheralBattery pb, float scale, bool lightTheme, Screen scr)
        {
            item = pb;
            s = scale <= 0 ? 1f : scale;
            light = lightTheme;
            isLowAlert = pb.IsLowBatteryAlert || (!pb.Charging && pb.Connection != "USB" && pb.Percent <= 15);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;

            W = (int)Math.Round(256 * s);
            H = (int)Math.Round(278 * s);
            var b = (scr ?? Screen.PrimaryScreen).Bounds;
            targetX = b.Right - W - (int)Math.Round(18 * s);
            targetY = b.Top + (int)Math.Round(36 * s);
            curY = targetY - (int)Math.Round(24 * s);
            Bounds = new Rectangle(targetX, curY, W, H);
            rClose = new RectangleF(W - 32 * s, 10 * s, 22 * s, 22 * s);

            animTimer.Tick += OnTick;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST
                cp.ExStyle |= 0x80000 | 0x80 | 0x8000000 | 0x8;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            shownAt = DateTime.Now;
            RenderFrame();
            animTimer.Start();
        }

        void OnTick(object sender, EventArgs e)
        {
            if (IsDisposed) { animTimer.Stop(); return; }
            floatPhase += 0.075f;
            if (!closingAnim)
            {
                animT = Math.Min(1f, animT + 0.085f);
                ringProg = Math.Min(1f, ringProg + 0.055f);
                float ease = 1f - (float)Math.Pow(1f - animT, 3);
                curY = targetY - (int)Math.Round((1f - ease) * 22 * s);
                if ((DateTime.Now - shownAt).TotalSeconds >= (isLowAlert ? 7.0 : 5.5))
                    closingAnim = true;
            }
            else
            {
                animT = Math.Max(0f, animT - 0.11f);
                curY = targetY - (int)Math.Round((1f - animT) * 16 * s);
                if (animT <= 0.01f)
                {
                    animTimer.Stop();
                    Close();
                    return;
                }
            }
            RenderFrame();
        }

        void RenderFrame()
        {
            if (W <= 0 || H <= 0 || IsDisposed || !IsHandleCreated) return;
            if (frameBmp == null || frameBmp.Width != W || frameBmp.Height != H)
            {
                if (frameBmp != null) frameBmp.Dispose();
                frameBmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
            }
            var bmp = frameBmp;
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);

                    var card = new RectangleF(4 * s, 4 * s, W - 8 * s, H - 8 * s);
                    Color bgTop = light ? Color.FromArgb(248, 252, 252, 255) : Color.FromArgb(244, 30, 30, 38);
                    Color bgBot = light ? Color.FromArgb(248, 236, 238, 246) : Color.FromArgb(246, 18, 18, 24);
                    Color borderCol = isLowAlert
                        ? Color.FromArgb(light ? 110 : 120, 255, 69, 58)
                        : (light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(68, 255, 255, 255));
                    Color fg = light ? Color.FromArgb(22, 22, 26) : Color.FromArgb(245, 245, 250);
                    Color sub = light ? Color.FromArgb(115, 115, 128) : Color.FromArgb(156, 158, 172);
                    Color accent = isLowAlert ? Color.FromArgb(255, 69, 58) : Color.FromArgb(48, 209, 88);

                    // Sombra exterior suave
                    for (int sh = 3; sh >= 1; sh--)
                    {
                        var sr = RectangleF.Inflate(card, sh * 1.1f * s, sh * 1.1f * s);
                        using (var sp = Round(sr, (24 + sh) * s))
                        using (var sb = new SolidBrush(Color.FromArgb(14 * (4 - sh), 0, 0, 0)))
                            g.FillPath(sb, sp);
                    }

                    // Tarjeta principal estilo AirPods Max / macOS Sonoma
                    using (var cp = Round(card, 22 * s))
                    {
                        using (var br = new LinearGradientBrush(card, bgTop, bgBot, 90f))
                            g.FillPath(br, cp);
                        using (var pen = new Pen(borderCol, Math.Max(1f, (isLowAlert ? 1.3f : 1.1f) * s)))
                            g.DrawPath(pen, cp);
                    }

                    // Resplandor ambiental detras del modelo 3D (rojo pulsante en bateria baja, verde en carga/normal)
                    float cx = W / 2f, cy = 104 * s + (float)Math.Sin(floatPhase) * 3.2f * s;
                    float glowR = 68 * s;
                    int glowAlpha = isLowAlert
                        ? (int)((light ? 44 : 62) + Math.Sin(floatPhase * 1.8f) * 14)
                        : (light ? 42 : 54);
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddEllipse(cx - glowR, cy - glowR, glowR * 2, glowR * 2);
                        using (var pgb = new PathGradientBrush(gp))
                        {
                            pgb.CenterColor = Color.FromArgb(Math.Max(16, Math.Min(90, glowAlpha)), accent.R, accent.G, accent.B);
                            pgb.SurroundColors = new[] { Color.FromArgb(0, accent.R, accent.G, accent.B) };
                            g.FillPath(pgb, gp);
                        }
                    }

                    // Boton cerrar (x) arriba a la derecha
                    using (var cb = new SolidBrush(light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255)))
                        g.FillEllipse(cb, rClose);
                    using (var xPen = new Pen(sub, Math.Max(1.3f, 1.5f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        float xcx = rClose.X + rClose.Width / 2f, xcy = rClose.Y + rClose.Height / 2f, d = 3.6f * s;
                        g.DrawLine(xPen, xcx - d, xcy - d, xcx + d, xcy + d);
                        g.DrawLine(xPen, xcx - d, xcy + d, xcx + d, xcy - d);
                    }

                    // Render 3D de los auriculares Corsair HS80 MAX (o mouse 3D si es mouse)
                    if (item.Kind == PeripheralKind.Headset)
                        Draw3DHeadsetHS80Max(g, cx, cy, s, accent);
                    else
                        Draw3DMouseGlorious(g, cx, cy, s, accent);

                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

                    // Titulo del dispositivo
                    using (var fTitle = new Font(UiFont.Semi, 14.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var fSub = new Font(UiFont.Reg, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var fPct = new Font(UiFont.Semi, 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var fgB = new SolidBrush(fg))
                    using (var subB = new SolidBrush(isLowAlert ? Color.FromArgb(255, 110, 100) : sub))
                    using (var acB = new SolidBrush(accent))
                    {
                        string title = string.IsNullOrEmpty(item.Name) ? "CORSAIR HS80 MAX" : item.Name;
                        string subText = isLowAlert
                            ? "Batería baja · Conecta el cable USB"
                            : ((item.Percent >= 100 && (item.Charging || item.Connection == "USB"))
                                ? "¡Carga completa! · Listos para usar"
                                : (item.Charging ? ("Cargando batería · " + item.Connection) : ("Conectado · " + item.Connection)));
                        g.DrawString(title, fTitle, fgB, new RectangleF(14 * s, 174 * s, W - 28 * s, 22 * s), sf);
                        g.DrawString(subText, fSub, subB, new RectangleF(14 * s, 195 * s, W - 28 * s, 18 * s), sf);

                        // Pildora inferior con anillo de bateria 3D + icono
                        float pillW = 132 * s, pillH = 34 * s;
                        var pillRect = new RectangleF((W - pillW) / 2f, 222 * s, pillW, pillH);
                        using (var pp = Round(pillRect, pillH / 2f))
                        {
                            using (var pb = new SolidBrush(Color.FromArgb(light ? 24 : 38, accent.R, accent.G, accent.B)))
                                g.FillPath(pb, pp);
                            using (var pPen = new Pen(Color.FromArgb(115, accent.R, accent.G, accent.B), Math.Max(1f, 1.1f * s)))
                                g.DrawPath(pPen, pp);
                        }

                        // Anillo circular de progreso proporcional al % real (ej. 15%, 56% o 100%)
                        float ringSz = 20 * s;
                        var ringRect = new RectangleF(pillRect.X + 12 * s, pillRect.Y + (pillH - ringSz) / 2f, ringSz, ringSz);
                        using (var trkPen = new Pen(Color.FromArgb(55, accent.R, accent.G, accent.B), 2.4f * s))
                            g.DrawEllipse(trkPen, ringRect);
                        float targetFrac = Math.Max(0.10f, Math.Min(1f, item.Percent / 100f));
                        float sweep = 360f * targetFrac * (1f - (float)Math.Pow(1f - ringProg, 2));
                        using (var arcPen = new Pen(accent, 2.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(arcPen, ringRect, -90f, sweep);

                        if (isLowAlert)
                        {
                            // Signo de exclamacion dentro del anillo rojo
                            float exCx = ringRect.X + ringSz / 2f;
                            using (var exPen = new Pen(accent, Math.Max(1.6f, 2.0f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                                g.DrawLine(exPen, exCx, ringRect.Y + ringSz * 0.25f, exCx, ringRect.Y + ringSz * 0.56f);
                            g.FillEllipse(acB, exCx - 1.2f * s, ringRect.Y + ringSz * 0.67f, 2.4f * s, 2.4f * s);
                        }
                        else
                        {
                            // Rayo dentro del anillo verde
                            PointF[] bolt = {
                                new PointF(ringRect.X + ringSz * 0.56f, ringRect.Y + ringSz * 0.20f),
                                new PointF(ringRect.X + ringSz * 0.28f, ringRect.Y + ringSz * 0.54f),
                                new PointF(ringRect.X + ringSz * 0.50f, ringRect.Y + ringSz * 0.54f),
                                new PointF(ringRect.X + ringSz * 0.42f, ringRect.Y + ringSz * 0.80f),
                                new PointF(ringRect.X + ringSz * 0.72f, ringRect.Y + ringSz * 0.46f),
                                new PointF(ringRect.X + ringSz * 0.50f, ringRect.Y + ringSz * 0.46f)
                            };
                            g.FillPolygon(acB, bolt);
                        }

                        g.DrawString(item.Percent + "%", fPct, acB, new RectangleF(ringRect.Right + 4 * s, pillRect.Y, pillRect.Right - ringRect.Right - 10 * s, pillH), sf);
                    }
                }

                byte alpha = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(animT * 255)));
                PushLayered(bmp, alpha);
            }
        }

        // Renderizado 3D procedimental de los auriculares Corsair HS80 MAX (diadema metalica/oscura, almohadillas con volumen, iluminacion especular y microfono abatible)
        static void Draw3DHeadsetHS80Max(Graphics g, float cx, float cy, float s, Color ledCol)
        {
            // Sombra proyectada debajo de los auriculares
            var flShadow = new RectangleF(cx - 46 * s, cy + 48 * s, 92 * s, 12 * s);
            using (var sp = new GraphicsPath())
            {
                sp.AddEllipse(flShadow);
                using (var pgb = new PathGradientBrush(sp))
                {
                    pgb.CenterColor = Color.FromArgb(65, 0, 0, 0);
                    pgb.SurroundColors = new[] { Color.FromArgb(0, 0, 0, 0) };
                    g.FillPath(pgb, sp);
                }
            }

            // 1) Arco de la diadema 3D (banda exterior metalizada + acolchado interior)
            var archOuter = new RectangleF(cx - 46 * s, cy - 48 * s, 92 * s, 84 * s);
            var archInner = new RectangleF(cx - 39 * s, cy - 40 * s, 78 * s, 72 * s);
            using (var penPad = new Pen(Color.FromArgb(32, 33, 40), 7.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(penPad, archInner, 192, 156);
            using (var brBand = new LinearGradientBrush(archOuter, Color.FromArgb(110, 114, 126), Color.FromArgb(38, 40, 48), 45f))
            using (var penBand = new Pen(brBand, 7.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(penBand, archOuter, 185, 170);
            // Brillo especular superior en la diadema
            using (var penSpec = new Pen(Color.FromArgb(125, 255, 255, 255), 1.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(penSpec, new RectangleF(cx - 45 * s, cy - 47 * s, 90 * s, 80 * s), 215, 110);

            // 2) Horquillas metalicas de union (yokes)
            using (var penYoke = new Pen(Color.FromArgb(130, 134, 148), 3.4f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(penYoke, cx - 45 * s, cy - 6 * s, cx - 43 * s, cy + 8 * s);
                g.DrawLine(penYoke, cx + 45 * s, cy - 6 * s, cx + 43 * s, cy + 8 * s);
            }

            // 3) Copas 3D (izquierda y derecha) con forma geometrica caracteristica del HS80 MAX
            Draw3DCup(g, cx - 50 * s, cy - 4 * s, true, s, ledCol);
            Draw3DCup(g, cx + 22 * s, cy - 4 * s, false, s, ledCol);

            // 4) Microfono boom abatible en la copa izquierda con LED de estado (verde o rojo en bateria baja)
            using (var micPen = new Pen(Color.FromArgb(52, 54, 64), 3.8f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var micHi = new Pen(Color.FromArgb(120, 130, 145), 1.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawBezier(micPen,
                    new PointF(cx - 38 * s, cy + 28 * s),
                    new PointF(cx - 36 * s, cy + 44 * s),
                    new PointF(cx - 22 * s, cy + 48 * s),
                    new PointF(cx - 10 * s, cy + 45 * s));
                g.DrawBezier(micHi,
                    new PointF(cx - 38 * s, cy + 27 * s),
                    new PointF(cx - 35 * s, cy + 43 * s),
                    new PointF(cx - 22 * s, cy + 47 * s),
                    new PointF(cx - 10 * s, cy + 44 * s));
            }
            // Punta del microfono con anillo LED
            var micTip = new RectangleF(cx - 13 * s, cy + 41.5f * s, 8.5f * s, 6.2f * s);
            using (var tp = Round(micTip, 3 * s))
            using (var tb = new SolidBrush(Color.FromArgb(42, 44, 52)))
                g.FillPath(tb, tp);
            using (var ledB = new SolidBrush(ledCol))
                g.FillEllipse(ledB, cx - 8.2f * s, cy + 43.1f * s, 3f * s, 3f * s);
        }

        static void Draw3DCup(Graphics g, float x, float y, bool isLeft, float s, Color ledCol)
        {
            float w = 28 * s, h = 44 * s;
            var outer = new RectangleF(x, y, w, h);
            var cushion = isLeft
                ? new RectangleF(x + 9 * s, y + 2 * s, w - 7 * s, h - 4 * s)
                : new RectangleF(x - 2 * s, y + 2 * s, w - 7 * s, h - 4 * s);
            var shell = isLeft
                ? new RectangleF(x, y + 3 * s, w - 6 * s, h - 6 * s)
                : new RectangleF(x + 6 * s, y + 3 * s, w - 6 * s, h - 6 * s);

            // Almohadilla interior (felpa oscura con volumen 3D)
            using (var cp = Round(cushion, 10 * s))
            using (var cb = new LinearGradientBrush(cushion, Color.FromArgb(58, 60, 70), Color.FromArgb(20, 20, 26), isLeft ? 0f : 180f))
            {
                g.FillPath(cb, cp);
                using (var cPen = new Pen(Color.FromArgb(80, 0, 0, 0), 1.2f * s))
                    g.DrawPath(cPen, cp);
            }

            // Carcasa exterior de aluminio anodizado con sombreado 3D
            using (var sp = Round(shell, 9 * s))
            using (var sb = new LinearGradientBrush(shell, Color.FromArgb(104, 108, 122), Color.FromArgb(34, 36, 44), 65f))
            {
                g.FillPath(sb, sp);
                using (var rimPen = new Pen(Color.FromArgb(115, 255, 255, 255), 1.1f * s))
                    g.DrawPath(rimPen, sp);
            }

            // Acento luminoso RGB / LED estilo Corsair en la carcasa
            float ledX = isLeft ? shell.X + 6 * s : shell.Right - 9 * s;
            var ledRect = new RectangleF(ledX, shell.Y + shell.Height / 2f - 4 * s, 3 * s, 8 * s);
            using (var lp = Round(ledRect, 1.5f * s))
            using (var lb = new SolidBrush(ledCol))
                g.FillPath(lb, lp);
        }

        // Renderizado 3D procedimental para el mouse Glorious Model O 2 PRO
        static void Draw3DMouseGlorious(Graphics g, float cx, float cy, float s, Color ledCol)
        {
            float mw = 54 * s, mh = 86 * s;
            var body = new RectangleF(cx - mw / 2f, cy - mh / 2f, mw, mh);

            // Sombra inferior
            using (var sb = new SolidBrush(Color.FromArgb(55, 0, 0, 0)))
                g.FillEllipse(sb, cx - mw * 0.45f, body.Bottom - 4 * s, mw * 0.9f, 12 * s);

            using (var bp = Round(body, mw * 0.46f))
            using (var br = new LinearGradientBrush(body, Color.FromArgb(105, 110, 124), Color.FromArgb(30, 32, 40), 55f))
            {
                g.FillPath(br, bp);
                using (var rim = new Pen(Color.FromArgb(120, 255, 255, 255), 1.2f * s))
                    g.DrawPath(rim, bp);
            }

            // Separacion de botones L/R y rueda 3D con LED
            using (var splitPen = new Pen(Color.FromArgb(120, 15, 15, 20), 1.3f * s))
            {
                g.DrawLine(splitPen, cx, body.Y + 2 * s, cx, cy - 6 * s);
                g.DrawArc(splitPen, body.X + 3 * s, cy - 16 * s, mw - 6 * s, 18 * s, 10, 160);
            }
            var wheel = new RectangleF(cx - 3.5f * s, body.Y + 12 * s, 7 * s, 16 * s);
            using (var wp = Round(wheel, 3.5f * s))
            using (var wb = new LinearGradientBrush(wheel, ledCol, Color.FromArgb(Math.Max(0, ledCol.R / 2), Math.Max(0, ledCol.G / 2), Math.Max(0, ledCol.B / 2)), 90f))
                g.FillPath(wb, wp);
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2f;
            if (d <= 0) { p.AddRectangle(r); return p; }
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void PushLayered(Bitmap bmp, byte alpha)
        {
            IntPtr screenDc = N.GetDC(IntPtr.Zero), memDc = N.CreateCompatibleDC(screenDc), hb = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hb = bmp.GetHbitmap(Color.FromArgb(0));
                old = N.SelectObject(memDc, hb);
                var size = new N.SIZE { cx = W, cy = H };
                var src = new N.POINT();
                var dst = new N.POINT { x = targetX, y = curY };
                var bl = new N.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 };
                N.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref bl, 2);
            }
            finally
            {
                N.ReleaseDC(IntPtr.Zero, screenDc);
                if (hb != IntPtr.Zero) { N.SelectObject(memDc, old); N.DeleteObject(hb); }
                N.DeleteDC(memDc);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            closingAnim = true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            animTimer.Stop();
            animTimer.Dispose();
            if (frameBmp != null) { frameBmp.Dispose(); frameBmp = null; }
            base.OnFormClosing(e);
        }
    }
}
