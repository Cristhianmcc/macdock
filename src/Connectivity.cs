using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    // Conectividad 100% nativa y bajo demanda (0% CPU / 0% impacto en FPS cuando el Centro de Control esta cerrado):
    // - Radios Wi-Fi y Bluetooth reales (Encender / Apagar via WinRT Windows.Devices.Radios.Radio sin abrir Windows Settings).
    // - Lista de redes Wi-Fi cercanas, senal, conexion a redes guardadas y conexion con contrasena integrada (wlanapi.dll).
    // - Lista de dispositivos Bluetooth emparejados y Conectar / Desconectar en 1 clic (bthprops.cpl + IKsControl BtAudio).
    // - Compartir en proximidad (Nearby Share) y topologia de pantallas (SetDisplayConfig).

    static class RadioControl
    {
        public const int KindWiFi = 1;
        public const int KindBluetooth = 3;

        [DllImport("combase.dll", PreserveSig = true)] static extern int RoInitialize(int initType);
        [DllImport("combase.dll", PreserveSig = true)] static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string src, uint len, out IntPtr hstr);
        [DllImport("combase.dll", PreserveSig = true)] static extern int WindowsDeleteString(IntPtr hstr);
        [DllImport("combase.dll", PreserveSig = true)] static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

        [ComImport, Guid("5FB6A12E-67CB-46AE-AAE9-65919F86EFF4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IRadioStatics
        {
            [PreserveSig] int GetIids(out uint count, out IntPtr iids);
            [PreserveSig] int GetRuntimeClassName(out IntPtr name);
            [PreserveSig] int GetTrustLevel(out int level);
            [PreserveSig] int GetRadiosAsync(out IntPtr asyncOp);
            [PreserveSig] int GetDeviceSelector(out IntPtr sel);
            [PreserveSig] int FromIdAsync(IntPtr id, out IntPtr asyncOp);
            [PreserveSig] int RequestAccessAsync(out IntPtr asyncOp);
        }

        [ComImport, Guid("00000036-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAsyncInfo
        {
            [PreserveSig] int GetIids(out uint count, out IntPtr iids);
            [PreserveSig] int GetRuntimeClassName(out IntPtr name);
            [PreserveSig] int GetTrustLevel(out int level);
            [PreserveSig] int get_Id(out uint id);
            [PreserveSig] int get_Status(out int status);
            [PreserveSig] int get_ErrorCode(out int hr);
            [PreserveSig] int Cancel();
            [PreserveSig] int Close();
        }

        [ComImport, Guid("252118DF-B33E-416A-875F-1CF38AE2D83E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IRadio
        {
            [PreserveSig] int GetIids(out uint count, out IntPtr iids);
            [PreserveSig] int GetRuntimeClassName(out IntPtr name);
            [PreserveSig] int GetTrustLevel(out int level);
            [PreserveSig] int SetStateAsync(int value, out IntPtr asyncOp);
            [PreserveSig] int add_StateChanged(IntPtr handler, out long token);
            [PreserveSig] int remove_StateChanged(long token);
            [PreserveSig] int get_State(out int value); // 0=Unknown, 1=On, 2=Off, 3=Disabled
            [PreserveSig] int get_Name(out IntPtr name);
            [PreserveSig] int get_Kind(out int kind);   // 1=WiFi, 3=Bluetooth
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetResultsPtrFn(IntPtr self, out IntPtr res);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetAtPtrFn(IntPtr self, uint idx, out IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetSizeFn(IntPtr self, out uint size);

        static int WaitAsync(IntPtr pOp, int maxMs)
        {
            if (pOp == IntPtr.Zero) return 3;
            object obj = Marshal.GetObjectForIUnknown(pOp);
            try
            {
                var info = obj as IAsyncInfo;
                if (info == null) return 3;
                int st = 0;
                int loops = Math.Max(1, maxMs / 15);
                for (int i = 0; i < loops; i++)
                {
                    if (info.get_Status(out st) != 0) return 3;
                    if (st != 0) return st;
                    Thread.Sleep(15);
                }
                return st;
            }
            finally { try { Marshal.ReleaseComObject(obj); } catch { } }
        }

        static IntPtr GetStaticsPtr()
        {
            RoInitialize(1);
            string cls = "Windows.Devices.Radios.Radio";
            IntPtr hCls;
            if (WindowsCreateString(cls, (uint)cls.Length, out hCls) != 0) return IntPtr.Zero;
            Guid iid = new Guid("5FB6A12E-67CB-46AE-AAE9-65919F86EFF4");
            IntPtr pStatics;
            int hr = RoGetActivationFactory(hCls, ref iid, out pStatics);
            WindowsDeleteString(hCls);
            return hr == 0 ? pStatics : IntPtr.Zero;
        }

        public static void GetStates(out bool hasWifi, out bool wifiOn, out bool hasBt, out bool btOn)
        {
            hasWifi = false; wifiOn = false; hasBt = false; btOn = false;
            IntPtr pStatics = IntPtr.Zero, pOp = IntPtr.Zero, pVec = IntPtr.Zero;
            object staticsObj = null;
            try
            {
                pStatics = GetStaticsPtr();
                if (pStatics == IntPtr.Zero) return;
                staticsObj = Marshal.GetObjectForIUnknown(pStatics);
                var statics = (IRadioStatics)staticsObj;
                if (statics.GetRadiosAsync(out pOp) != 0 || pOp == IntPtr.Zero) return;
                if (WaitAsync(pOp, 2000) != 1) return;

                IntPtr vt = Marshal.ReadIntPtr(pOp);
                var getRes = (GetResultsPtrFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vt, 8 * IntPtr.Size), typeof(GetResultsPtrFn));
                if (getRes(pOp, out pVec) != 0 || pVec == IntPtr.Zero) return;

                IntPtr vvt = Marshal.ReadIntPtr(pVec);
                var getSize = (GetSizeFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vvt, 7 * IntPtr.Size), typeof(GetSizeFn));
                var getAt = (GetAtPtrFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vvt, 6 * IntPtr.Size), typeof(GetAtPtrFn));
                uint cnt;
                if (getSize(pVec, out cnt) != 0) return;

                for (uint i = 0; i < cnt; i++)
                {
                    IntPtr pRad;
                    if (getAt(pVec, i, out pRad) == 0 && pRad != IntPtr.Zero)
                    {
                        object radObj = Marshal.GetObjectForIUnknown(pRad);
                        try
                        {
                            var rad = (IRadio)radObj;
                            int kind, state;
                            rad.get_Kind(out kind);
                            rad.get_State(out state);
                            if (kind == KindWiFi) { hasWifi = true; if (state == 1) wifiOn = true; }
                            else if (kind == KindBluetooth) { hasBt = true; if (state == 1) btOn = true; }
                        }
                        finally
                        {
                            try { Marshal.ReleaseComObject(radObj); } catch { }
                            Marshal.Release(pRad);
                        }
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            finally
            {
                if (pVec != IntPtr.Zero) Marshal.Release(pVec);
                if (pOp != IntPtr.Zero) Marshal.Release(pOp);
                if (staticsObj != null) try { Marshal.ReleaseComObject(staticsObj); } catch { }
                if (pStatics != IntPtr.Zero) Marshal.Release(pStatics);
            }
        }

        public static bool SetState(int targetKind, bool turnOn)
        {
            IntPtr pStatics = IntPtr.Zero, pAccOp = IntPtr.Zero, pOp = IntPtr.Zero, pVec = IntPtr.Zero;
            object staticsObj = null;
            bool changed = false;
            try
            {
                pStatics = GetStaticsPtr();
                if (pStatics == IntPtr.Zero) return false;
                staticsObj = Marshal.GetObjectForIUnknown(pStatics);
                var statics = (IRadioStatics)staticsObj;

                // Solicitar acceso a radios (instantaneo en apps Win32 de escritorio)
                if (statics.RequestAccessAsync(out pAccOp) == 0 && pAccOp != IntPtr.Zero)
                    WaitAsync(pAccOp, 1500);

                if (statics.GetRadiosAsync(out pOp) != 0 || pOp == IntPtr.Zero) return false;
                if (WaitAsync(pOp, 2000) != 1) return false;

                IntPtr vt = Marshal.ReadIntPtr(pOp);
                var getRes = (GetResultsPtrFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vt, 8 * IntPtr.Size), typeof(GetResultsPtrFn));
                if (getRes(pOp, out pVec) != 0 || pVec == IntPtr.Zero) return false;

                IntPtr vvt = Marshal.ReadIntPtr(pVec);
                var getSize = (GetSizeFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vvt, 7 * IntPtr.Size), typeof(GetSizeFn));
                var getAt = (GetAtPtrFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vvt, 6 * IntPtr.Size), typeof(GetAtPtrFn));
                uint cnt;
                if (getSize(pVec, out cnt) != 0) return false;

                for (uint i = 0; i < cnt; i++)
                {
                    IntPtr pRad;
                    if (getAt(pVec, i, out pRad) == 0 && pRad != IntPtr.Zero)
                    {
                        object radObj = Marshal.GetObjectForIUnknown(pRad);
                        try
                        {
                            var rad = (IRadio)radObj;
                            int kind;
                            if (rad.get_Kind(out kind) == 0 && kind == targetKind)
                            {
                                IntPtr pSetOp;
                                if (rad.SetStateAsync(turnOn ? 1 : 2, out pSetOp) == 0 && pSetOp != IntPtr.Zero)
                                {
                                    int st = WaitAsync(pSetOp, 3000);
                                    Marshal.Release(pSetOp);
                                    if (st == 1) changed = true;
                                }
                            }
                        }
                        finally
                        {
                            try { Marshal.ReleaseComObject(radObj); } catch { }
                            Marshal.Release(pRad);
                        }
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            finally
            {
                if (pVec != IntPtr.Zero) Marshal.Release(pVec);
                if (pOp != IntPtr.Zero) Marshal.Release(pOp);
                if (pAccOp != IntPtr.Zero) Marshal.Release(pAccOp);
                if (staticsObj != null) try { Marshal.ReleaseComObject(staticsObj); } catch { }
                if (pStatics != IntPtr.Zero) Marshal.Release(pStatics);
            }
            return changed;
        }
    }

    class WifiNetworkInfo
    {
        public string Ssid;
        public string ProfileName;
        public int Signal; // 0..100
        public bool Secured;
        public bool Connected;
        public bool HasProfile;
        public uint AuthAlgo;
        public uint CipherAlgo;
    }

    // Gestor Wi-Fi 100% nativo via wlanapi.dll (sin PowerShell, sin netsh, sin abrir ventanas de Windows)
    static class WifiManager
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WLAN_INTERFACE_INFO
        {
            public Guid InterfaceGuid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strInterfaceDescription;
            public int isState;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DOT11_SSID
        {
            public uint uSSIDLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] ucSSID;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WLAN_AVAILABLE_NETWORK
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strProfileName;
            public DOT11_SSID dot11Ssid;
            public uint dot11BssType;
            public uint uNumberOfBssids;
            [MarshalAs(UnmanagedType.Bool)] public bool bNetworkConnectable;
            public uint wlanNotConnectableReason;
            public uint uNumberOfPhyTypes;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] dot11PhyTypes;
            [MarshalAs(UnmanagedType.Bool)] public bool bMorePhyTypes;
            public uint wlanSignalQuality;
            [MarshalAs(UnmanagedType.Bool)] public bool bSecurityEnabled;
            public uint dot11DefaultAuthAlgorithm;
            public uint dot11DefaultCipherAlgorithm;
            public uint dwFlags;
            public uint dwReserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WLAN_CONNECTION_PARAMETERS
        {
            public int wlanConnectionMode;
            [MarshalAs(UnmanagedType.LPWStr)] public string strProfile;
            public IntPtr pDot11Ssid;
            public IntPtr pDesiredBssidList;
            public int dot11BssType;
            public uint dwFlags;
        }

        [DllImport("wlanapi.dll")] static extern uint WlanOpenHandle(uint clientVer, IntPtr reserved, out uint negVer, out IntPtr handle);
        [DllImport("wlanapi.dll")] static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
        [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr mem);
        [DllImport("wlanapi.dll")] static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
        [DllImport("wlanapi.dll")] static extern uint WlanScan(IntPtr handle, ref Guid ifaceGuid, IntPtr ssid, IntPtr ie, IntPtr reserved);
        [DllImport("wlanapi.dll")] static extern uint WlanGetAvailableNetworkList(IntPtr handle, ref Guid ifaceGuid, uint flags, IntPtr reserved, out IntPtr list);
        [DllImport("wlanapi.dll")] static extern uint WlanConnect(IntPtr handle, ref Guid ifaceGuid, ref WLAN_CONNECTION_PARAMETERS cp, IntPtr reserved);
        [DllImport("wlanapi.dll")] static extern uint WlanDisconnect(IntPtr handle, ref Guid ifaceGuid, IntPtr reserved);
        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        static extern uint WlanSetProfile(IntPtr handle, ref Guid ifaceGuid, uint flags, string xml, string sec, [MarshalAs(UnmanagedType.Bool)] bool overwrite, IntPtr reserved, out uint reason);

        static bool TryOpenFirstInterface(out IntPtr handle, out Guid guid, out int ifaceState)
        {
            handle = IntPtr.Zero; guid = Guid.Empty; ifaceState = 0;
            uint neg;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0 || handle == IntPtr.Zero) return false;
            IntPtr list = IntPtr.Zero;
            try
            {
                if (WlanEnumInterfaces(handle, IntPtr.Zero, out list) != 0 || list == IntPtr.Zero) { WlanCloseHandle(handle, IntPtr.Zero); handle = IntPtr.Zero; return false; }
                uint count = (uint)Marshal.ReadInt32(list, 0);
                if (count == 0) { WlanCloseHandle(handle, IntPtr.Zero); handle = IntPtr.Zero; return false; }
                var info = (WLAN_INTERFACE_INFO)Marshal.PtrToStructure(new IntPtr(list.ToInt64() + 8), typeof(WLAN_INTERFACE_INFO));
                guid = info.InterfaceGuid;
                ifaceState = info.isState;
                return true;
            }
            catch
            {
                if (handle != IntPtr.Zero) { WlanCloseHandle(handle, IntPtr.Zero); handle = IntPtr.Zero; }
                return false;
            }
            finally { if (list != IntPtr.Zero) WlanFreeMemory(list); }
        }

        public static List<WifiNetworkInfo> ListNetworks(bool triggerScan, out string connectedSsid)
        {
            connectedSsid = "";
            var map = new Dictionary<string, WifiNetworkInfo>(StringComparer.OrdinalIgnoreCase);
            IntPtr h; Guid guid; int st;
            if (!TryOpenFirstInterface(out h, out guid, out st)) return new List<WifiNetworkInfo>();
            IntPtr netList = IntPtr.Zero;
            try
            {
                if (triggerScan)
                {
                    try { WlanScan(h, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); } catch { }
                }
                if (WlanGetAvailableNetworkList(h, ref guid, 2, IntPtr.Zero, out netList) == 0 && netList != IntPtr.Zero)
                {
                    uint count = (uint)Marshal.ReadInt32(netList, 0);
                    int elemSize = Marshal.SizeOf(typeof(WLAN_AVAILABLE_NETWORK));
                    long basePtr = netList.ToInt64() + 8;
                    for (uint i = 0; i < count; i++)
                    {
                        var wn = (WLAN_AVAILABLE_NETWORK)Marshal.PtrToStructure(new IntPtr(basePtr + i * elemSize), typeof(WLAN_AVAILABLE_NETWORK));
                        if (wn.dot11Ssid.uSSIDLength == 0 || wn.dot11Ssid.uSSIDLength > 32) continue;
                        string ssid = Encoding.UTF8.GetString(wn.dot11Ssid.ucSSID, 0, (int)wn.dot11Ssid.uSSIDLength).Trim();
                        if (string.IsNullOrEmpty(ssid)) continue;

                        bool conn = (wn.dwFlags & 1) != 0;
                        bool hasProf = (wn.dwFlags & 2) != 0 || !string.IsNullOrEmpty(wn.strProfileName);
                        if (conn) connectedSsid = ssid;

                        WifiNetworkInfo existing;
                        if (map.TryGetValue(ssid, out existing))
                        {
                            if (conn) existing.Connected = true;
                            if (hasProf && !existing.HasProfile) { existing.HasProfile = true; existing.ProfileName = wn.strProfileName; }
                            if ((int)wn.wlanSignalQuality > existing.Signal) existing.Signal = (int)wn.wlanSignalQuality;
                        }
                        else
                        {
                            map[ssid] = new WifiNetworkInfo
                            {
                                Ssid = ssid,
                                ProfileName = string.IsNullOrEmpty(wn.strProfileName) ? ssid : wn.strProfileName,
                                Signal = (int)Math.Min(100, wn.wlanSignalQuality),
                                Secured = wn.bSecurityEnabled,
                                Connected = conn,
                                HasProfile = hasProf,
                                AuthAlgo = wn.dot11DefaultAuthAlgorithm,
                                CipherAlgo = wn.dot11DefaultCipherAlgorithm
                            };
                        }
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            finally
            {
                if (netList != IntPtr.Zero) WlanFreeMemory(netList);
                WlanCloseHandle(h, IntPtr.Zero);
            }

            var list = new List<WifiNetworkInfo>(map.Values);
            list.Sort((a, b) =>
            {
                if (a.Connected != b.Connected) return a.Connected ? -1 : 1;
                if (a.HasProfile != b.HasProfile) return a.HasProfile ? -1 : 1;
                int sc = b.Signal.CompareTo(a.Signal);
                return sc != 0 ? sc : string.Compare(a.Ssid, b.Ssid, StringComparison.CurrentCultureIgnoreCase);
            });
            return list;
        }

        public static bool ConnectSaved(string profileName)
        {
            if (string.IsNullOrEmpty(profileName)) return false;
            IntPtr h; Guid guid; int st;
            if (!TryOpenFirstInterface(out h, out guid, out st)) return false;
            try
            {
                var cp = new WLAN_CONNECTION_PARAMETERS
                {
                    wlanConnectionMode = 0, // wlan_connection_mode_profile
                    strProfile = profileName,
                    pDot11Ssid = IntPtr.Zero,
                    pDesiredBssidList = IntPtr.Zero,
                    dot11BssType = 1, // infrastructure
                    dwFlags = 0
                };
                return WlanConnect(h, ref guid, ref cp, IntPtr.Zero) == 0;
            }
            catch { return false; }
            finally { WlanCloseHandle(h, IntPtr.Zero); }
        }

        public static bool ConnectWithPassword(WifiNetworkInfo net, string password, out string errMsg)
        {
            errMsg = "";
            if (net == null || string.IsNullOrEmpty(net.Ssid)) { errMsg = "Red inválida"; return false; }
            IntPtr h; Guid guid; int st;
            if (!TryOpenFirstInterface(out h, out guid, out st)) { errMsg = "Sin adaptador Wi-Fi"; return false; }
            try
            {
                string ssidEsc = SecurityElement.Escape(net.Ssid);
                string hex = BitConverter.ToString(Encoding.UTF8.GetBytes(net.Ssid)).Replace("-", "");
                string xml;
                if (!net.Secured)
                {
                    xml = "<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">" +
                          "<name>" + ssidEsc + "</name><SSIDConfig><SSID><hex>" + hex + "</hex><name>" + ssidEsc + "</name></SSID></SSIDConfig>" +
                          "<connectionType>ESS</connectionType><connectionMode>auto</connectionMode><MSM><security><authEncryption>" +
                          "<authentication>open</authentication><encryption>none</encryption><useOneX>false</useOneX></authEncryption></security></MSM></WLANProfile>";
                }
                else
                {
                    string passEsc = SecurityElement.Escape(password ?? "");
                    // AuthAlgo: 9 = WPA3SAE, 7 = WPA2PSK (mas compatible en routers modernos mixtos WPA2/WPA3)
                    string auth = (net.AuthAlgo == 9) ? "WPA3SAE" : "WPA2PSK";
                    string enc = (net.CipherAlgo == 2) ? "TKIP" : "AES";
                    xml = BuildPersonalProfileXml(ssidEsc, hex, auth, enc, passEsc);
                }

                uint reason;
                uint res = WlanSetProfile(h, ref guid, 0, xml, null, true, IntPtr.Zero, out reason);
                if (res != 0 && net.Secured && net.AuthAlgo == 9)
                {
                    // Reintento con WPA2PSK si el adaptador rechaza WPA3SAE puro
                    xml = BuildPersonalProfileXml(ssidEsc, hex, "WPA2PSK", "AES", SecurityElement.Escape(password ?? ""));
                    res = WlanSetProfile(h, ref guid, 0, xml, null, true, IntPtr.Zero, out reason);
                }
                if (res != 0) { errMsg = "No se pudo guardar el perfil (código " + res + ")"; return false; }

                var cp = new WLAN_CONNECTION_PARAMETERS
                {
                    wlanConnectionMode = 0,
                    strProfile = net.Ssid,
                    pDot11Ssid = IntPtr.Zero,
                    pDesiredBssidList = IntPtr.Zero,
                    dot11BssType = 1,
                    dwFlags = 0
                };
                uint cr = WlanConnect(h, ref guid, ref cp, IntPtr.Zero);
                if (cr != 0) { errMsg = "Error al conectar (código " + cr + ")"; return false; }
                return true;
            }
            catch (Exception ex) { errMsg = ex.Message; return false; }
            finally { WlanCloseHandle(h, IntPtr.Zero); }
        }

        static string BuildPersonalProfileXml(string ssidEsc, string hex, string auth, string enc, string passEsc)
        {
            return "<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">" +
                   "<name>" + ssidEsc + "</name><SSIDConfig><SSID><hex>" + hex + "</hex><name>" + ssidEsc + "</name></SSID></SSIDConfig>" +
                   "<connectionType>ESS</connectionType><connectionMode>auto</connectionMode><MSM><security><authEncryption>" +
                   "<authentication>" + auth + "</authentication><encryption>" + enc + "</encryption><useOneX>false</useOneX></authEncryption>" +
                   "<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>" + passEsc + "</keyMaterial></sharedKey>" +
                   "</security></MSM></WLANProfile>";
        }

        public static bool Disconnect()
        {
            IntPtr h; Guid guid; int st;
            if (!TryOpenFirstInterface(out h, out guid, out st)) return false;
            try { return WlanDisconnect(h, ref guid, IntPtr.Zero) == 0; }
            catch { return false; }
            finally { WlanCloseHandle(h, IntPtr.Zero); }
        }

        public static void GetEthernetSummary(out bool connected, out string label)
        {
            connected = false; label = "Desconectado";
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT)
                    {
                        connected = true;
                        double mbps = ni.Speed / 1000000.0;
                        string spd = mbps >= 1000 ? (string.Format("{0:0.#} Gbps", mbps / 1000.0)) : (string.Format("{0:0} Mbps", mbps));
                        label = "Cable LAN · " + spd;
                        return;
                    }
                }
            }
            catch { }
        }
    }

    class BtDeviceInfo
    {
        public string Name;
        public ulong Address;
        public string MacHex;
        public uint ClassOfDevice;
        public bool Connected;
        public bool Remembered;
        public string Glyph;
        public string KindLabel;
    }

    // Gestor Bluetooth 100% nativo: lista dispositivos emparejados (bthprops.cpl) y conecta/desconecta
    // audio Bluetooth al instante usando la misma propiedad KSPROPSETID_BtAudio (IKsControl) que usa Windows 11.
    static class BluetoothManager
    {
        [StructLayout(LayoutKind.Sequential)] struct SYSTEMTIME { public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct BLUETOOTH_DEVICE_INFO
        {
            public uint dwSize;
            public ulong Address;
            public uint ulClassofDevice;
            [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
            public SYSTEMTIME stLastSeen;
            public SYSTEMTIME stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public uint dwSize;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
            public byte cTimeoutMultiplier;
            public IntPtr hRadio;
        }

        [DllImport("bthprops.cpl", SetLastError = true)] static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS sp, ref BLUETOOTH_DEVICE_INFO di);
        [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO di);
        [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindDeviceClose(IntPtr hFind);
        [DllImport("bthprops.cpl", SetLastError = true)] static extern uint BluetoothSetServiceState(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO di, ref Guid svc, uint flags);

        // --- CoreAudio Topology + IKsControl para conectar/desconectar audio Bluetooth (A2DP/HFP) en 1 clic ---
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice dev);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice dev);
        }
        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out IMMDevice dev);
        }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore props);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out int state);
        }
        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT val);
        }
        [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDeviceTopology
        {
            [PreserveSig] int GetConnectorCount(out uint count);
            [PreserveSig] int GetConnector(uint index, out IConnector conn);
            [PreserveSig] int GetSubunitCount(out uint count);
            [PreserveSig] int GetSubunit(uint index, out IntPtr subunit);
            [PreserveSig] int GetPartById(uint id, out IPart part);
            [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }
        [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IConnector
        {
            [PreserveSig] int GetType(out int type);
            [PreserveSig] int GetDataFlow(out int flow);
            [PreserveSig] int ConnectTo(IConnector other);
            [PreserveSig] int Disconnect();
            [PreserveSig] int IsConnected(out bool connected);
            [PreserveSig] int GetConnectedTo(out IConnector other);
            [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }
        [ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPart
        {
            [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int GetLocalId(out uint id);
            [PreserveSig] int GetGlobalId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetPartType(out int type);
            [PreserveSig] int GetSubType(out Guid subType);
            [PreserveSig] int GetControlInterfaceCount(out uint count);
            [PreserveSig] int GetControlInterface(uint index, out IntPtr iface);
            [PreserveSig] int EnumPartsIncoming(out IntPtr list);
            [PreserveSig] int EnumPartsOutgoing(out IntPtr list);
            [PreserveSig] int GetTopologyObject(out IDeviceTopology topo);
        }
        [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IKsControl
        {
            [PreserveSig] int KsProperty(ref KSIDENTIFIER property, uint propLen, IntPtr propData, uint dataLen, out uint bytesReturned);
        }
        [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public short vt, r1, r2, r3; public IntPtr v1, v2; }
        [StructLayout(LayoutKind.Sequential)] struct KSIDENTIFIER { public Guid Set; public uint Id; public uint Flags; }
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);

        public static List<BtDeviceInfo> ListDevices()
        {
            var list = new List<BtDeviceInfo>();
            try
            {
                var sp = new BLUETOOTH_DEVICE_SEARCH_PARAMS
                {
                    dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_SEARCH_PARAMS)),
                    fReturnAuthenticated = true,
                    fReturnRemembered = true,
                    fReturnConnected = true,
                    fReturnUnknown = false,
                    fIssueInquiry = false,
                    cTimeoutMultiplier = 1,
                    hRadio = IntPtr.Zero
                };
                var di = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO)) };
                IntPtr h = BluetoothFindFirstDevice(ref sp, ref di);
                if (h == IntPtr.Zero) return list;
                try
                {
                    do
                    {
                        string name = (di.szName ?? "").Trim();
                        if (string.IsNullOrEmpty(name)) name = "Dispositivo Bluetooth";
                        string glyph, kindLbl;
                        ClassifyDevice(di.ulClassofDevice, name, out glyph, out kindLbl);
                        list.Add(new BtDeviceInfo
                        {
                            Name = name,
                            Address = di.Address,
                            MacHex = di.Address.ToString("X12"),
                            ClassOfDevice = di.ulClassofDevice,
                            Connected = di.fConnected,
                            Remembered = di.fRemembered,
                            Glyph = glyph,
                            KindLabel = kindLbl
                        });
                    } while (BluetoothFindNextDevice(h, ref di));
                }
                finally { BluetoothFindDeviceClose(h); }
            }
            catch (Exception ex) { Program.Log(ex); }

            list.Sort((a, b) =>
            {
                if (a.Connected != b.Connected) return a.Connected ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return list;
        }

        static void ClassifyDevice(uint cod, string name, out string glyph, out string label)
        {
            uint major = (cod >> 8) & 0x1F;
            uint minor = (cod >> 2) & 0x3F;
            string low = name.ToLowerInvariant();
            if (major == 0x04 || low.Contains("soundbar") || low.Contains("speaker") || low.Contains("jbl") || low.Contains("airpod") || low.Contains("buds") || low.Contains("head") || low.Contains("hs80"))
            {
                bool isSpeaker = minor == 0x05 || minor == 0x08 || low.Contains("soundbar") || low.Contains("speaker") || low.Contains("jbl") || low.Contains("bose");
                glyph = isSpeaker ? "\uE7F5" : "\uE7F6";
                label = isSpeaker ? "Altavoz / Audio" : "Auriculares";
                return;
            }
            if (major == 0x05)
            {
                uint sub = (cod >> 6) & 0x03;
                if (sub == 1) { glyph = "\uE765"; label = "Teclado"; return; }
                if (sub == 2) { glyph = "\uE962"; label = "Mouse"; return; }
                glyph = "\uE7FC"; label = "Control / Periférico"; return;
            }
            if (major == 0x02) { glyph = "\uE8EA"; label = "Teléfono"; return; }
            glyph = "\uE702"; label = "Bluetooth";
        }

        public static bool ToggleConnection(BtDeviceInfo dev)
        {
            if (dev == null) return false;
            bool wantConnect = !dev.Connected;
            // 1) Intentar primero conexion/desconexion rapida via KSPROPSETID_BtAudio (la misma API de Windows 11 Quick Settings)
            if (TryBtAudioOneShot(dev, wantConnect)) return true;

            // 2) Respaldo via BluetoothSetServiceState (A2DP AudioSink + Handsfree + AVRC)
            try
            {
                var di = new BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO)),
                    Address = dev.Address,
                    ulClassofDevice = dev.ClassOfDevice,
                    fConnected = dev.Connected,
                    fRemembered = dev.Remembered,
                    fAuthenticated = true,
                    szName = dev.Name
                };
                uint flags = wantConnect ? 1u : 0u;
                Guid[] svcs = {
                    new Guid("0000110B-0000-1000-8000-00805F9B34FB"), // AudioSink (A2DP)
                    new Guid("0000111E-0000-1000-8000-00805F9B34FB"), // Handsfree (HFP)
                    new Guid("0000110E-0000-1000-8000-00805F9B34FB")  // AVRemoteControl
                };
                bool anyOk = false;
                for (int i = 0; i < svcs.Length; i++)
                {
                    Guid g = svcs[i];
                    if (BluetoothSetServiceState(IntPtr.Zero, ref di, ref g, flags) == 0) anyOk = true;
                }
                return anyOk;
            }
            catch { return false; }
        }

        static string GetPropStr(IPropertyStore st, Guid fmtid, uint pid)
        {
            try
            {
                var pk = new PROPERTYKEY { fmtid = fmtid, pid = pid };
                PROPVARIANT pv;
                if (st.GetValue(ref pk, out pv) == 0)
                {
                    string s = (pv.vt == 31 && pv.v1 != IntPtr.Zero) ? (Marshal.PtrToStringUni(pv.v1) ?? "") : "";
                    PropVariantClear(ref pv);
                    return s;
                }
            }
            catch { }
            return "";
        }

        static bool TryBtAudioOneShot(BtDeviceInfo dev, bool reconnect)
        {
            IMMDeviceEnumerator en = null; IMMDeviceCollection col = null;
            bool ok = false;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                // DEVICE_STATE_ACTIVE (1) | DEVICE_STATE_UNPLUGGED (8) = 9
                if (en.EnumAudioEndpoints(0, 9, out col) != 0 || col == null) return false;
                uint count; col.GetCount(out count);
                Guid pkeyFriendlyFmt = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0");
                Guid pkeyInstFmt = new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57");
                Guid iidTopo = typeof(IDeviceTopology).GUID;
                Guid iidKs = typeof(IKsControl).GUID;
                Guid ksBtAudio = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D"); // KSPROPSETID_BtAudio
                string mac = dev.MacHex ?? "";
                string cleanName = dev.Name.Trim();

                for (uint i = 0; i < count; i++)
                {
                    IMMDevice ep = null; IPropertyStore st = null;
                    IDeviceTopology topo = null; IConnector conn = null, peer = null; IMMDevice btFilter = null;
                    try
                    {
                        if (col.Item(i, out ep) != 0 || ep == null) continue;
                        string friendly = "", ifaceName = "", instId = "";
                        if (ep.OpenPropertyStore(0, out st) == 0 && st != null)
                        {
                            friendly = GetPropStr(st, pkeyFriendlyFmt, 14);
                            ifaceName = GetPropStr(st, new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), 2);
                            instId = GetPropStr(st, pkeyInstFmt, 256);
                        }
                        bool match = (!string.IsNullOrEmpty(mac) && instId.IndexOf(mac, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                     (!string.IsNullOrEmpty(cleanName) && (friendly.IndexOf(cleanName, StringComparison.OrdinalIgnoreCase) >= 0 || ifaceName.IndexOf(cleanName, StringComparison.OrdinalIgnoreCase) >= 0));
                        if (!match) continue;

                        object oTopo;
                        if (ep.Activate(ref iidTopo, 23, IntPtr.Zero, out oTopo) != 0 || oTopo == null) continue;
                        topo = (IDeviceTopology)oTopo;
                        if (topo.GetConnector(0, out conn) != 0 || conn == null) continue;
                        string peerDevId;
                        if (conn.GetDeviceIdConnectedTo(out peerDevId) != 0 || string.IsNullOrEmpty(peerDevId)) continue;
                        if (en.GetDevice(peerDevId, out btFilter) != 0 || btFilter == null) continue;
                        object oKs;
                        if (btFilter.Activate(ref iidKs, 23, IntPtr.Zero, out oKs) != 0 || oKs == null) continue;
                        var ks = (IKsControl)oKs;
                        try
                        {
                            var prop = new KSIDENTIFIER
                            {
                                Set = ksBtAudio,
                                Id = reconnect ? 0u : 1u, // 0 = KSPROPERTY_ONESHOT_RECONNECT, 1 = KSPROPERTY_ONESHOT_DISCONNECT
                                Flags = 1u                // KSPROPERTY_TYPE_GET
                            };
                            uint ret;
                            if (ks.KsProperty(ref prop, (uint)Marshal.SizeOf(typeof(KSIDENTIFIER)), IntPtr.Zero, 0, out ret) == 0)
                                ok = true;
                        }
                        finally { try { Marshal.ReleaseComObject(ks); } catch { } }
                    }
                    catch { }
                    finally
                    {
                        if (btFilter != null) try { Marshal.ReleaseComObject(btFilter); } catch { }
                        if (peer != null) try { Marshal.ReleaseComObject(peer); } catch { }
                        if (conn != null) try { Marshal.ReleaseComObject(conn); } catch { }
                        if (topo != null) try { Marshal.ReleaseComObject(topo); } catch { }
                        if (st != null) try { Marshal.ReleaseComObject(st); } catch { }
                        if (ep != null) try { Marshal.ReleaseComObject(ep); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                if (col != null) try { Marshal.ReleaseComObject(col); } catch { }
                if (en != null) try { Marshal.ReleaseComObject(en); } catch { }
            }
            return ok;
        }
    }

    // Compartir en proximidad (Nearby Share de Windows 11) 100% nativo sin abrir Configuracion
    static class NearbyShareManager
    {
        const string CdpKey = @"Software\Microsoft\Windows\CurrentVersion\CDP";

        public static int GetMode()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(CdpKey, false))
                {
                    if (k == null) return 0;
                    int v = Convert.ToInt32(k.GetValue("NearShareChannelUserAuthzPolicy", 0));
                    if (v < 0 || v > 2) return 0;
                    return v;
                }
            }
            catch { return 0; }
        }

        public static string ModeLabel(int mode)
        {
            if (mode == 1) return "Solo mis dispositivos";
            if (mode == 2) return "Todos cerca";
            return "Desactivado";
        }

        public static void SetMode(int mode)
        {
            mode = Math.Max(0, Math.Min(2, mode));
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(CdpKey))
                {
                    if (k != null)
                    {
                        k.SetValue("NearShareChannelUserAuthzPolicy", mode, RegistryValueKind.DWord);
                        k.SetValue("CdpSessionUserAuthzPolicy", mode == 0 ? 0 : 2, RegistryValueKind.DWord);
                        if (mode > 0) k.SetValue("RomeSdkChannelUserAuthzPolicy", 1, RegistryValueKind.DWord);
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }

    class DisplayMonitorInfo
    {
        public string Label;
        public string Spec;
        public bool Primary;
    }

    // Control nativo de monitores y topologia (Extender / Duplicar / Solo pantalla 1 / Solo pantalla 2) via SetDisplayConfig
    static class DisplayTopologyManager
    {
        public const uint TopoInternal = 0x00000001;
        public const uint TopoClone    = 0x00000002;
        public const uint TopoExtend   = 0x00000004;
        public const uint TopoExternal = 0x00000008;

        [DllImport("user32.dll")]
        static extern int SetDisplayConfig(uint numPath, IntPtr paths, uint numMode, IntPtr modes, uint flags);

        [DllImport("user32.dll")]
        static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPath, out uint numMode);

        [DllImport("user32.dll")]
        static extern int QueryDisplayConfig(uint flags, ref uint numPath, IntPtr paths, ref uint numMode, IntPtr modes, out uint currentTopologyId);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplaySettings(string devName, int modeNum, ref DEVMODE dm);

        public static List<DisplayMonitorInfo> GetMonitors()
        {
            var list = new List<DisplayMonitorInfo>();
            try
            {
                var screens = Screen.AllScreens;
                for (int i = 0; i < screens.Length; i++)
                {
                    var scr = screens[i];
                    int hz = 60;
                    int w = scr.Bounds.Width, h = scr.Bounds.Height;
                    var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)) };
                    if (EnumDisplaySettings(scr.DeviceName, -1, ref dm))
                    {
                        if (dm.dmDisplayFrequency > 0) hz = dm.dmDisplayFrequency;
                        if (dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0) { w = dm.dmPelsWidth; h = dm.dmPelsHeight; }
                    }
                    list.Add(new DisplayMonitorInfo
                    {
                        Primary = scr.Primary,
                        Label = scr.Primary ? "Monitor principal" : ("Monitor " + (i + 1)),
                        Spec = w + "×" + h + " · " + hz + " Hz"
                    });
                }
                list.Sort((a, b) => b.Primary.CompareTo(a.Primary));
            }
            catch { }
            return list;
        }

        public static uint GetCurrentTopology()
        {
            try
            {
                uint np, nm;
                // QDC_DATABASE_CURRENT = 4
                if (GetDisplayConfigBufferSizes(4, out np, out nm) == 0 && np > 0 && nm > 0)
                {
                    IntPtr pPaths = Marshal.AllocHGlobal((int)(np * 72));
                    IntPtr pModes = Marshal.AllocHGlobal((int)(nm * 64));
                    try
                    {
                        uint topo;
                        if (QueryDisplayConfig(4, ref np, pPaths, ref nm, pModes, out topo) == 0 && topo != 0)
                            return topo;
                    }
                    finally { Marshal.FreeHGlobal(pPaths); Marshal.FreeHGlobal(pModes); }
                }
            }
            catch { }
            return Screen.AllScreens.Length > 1 ? TopoExtend : TopoInternal;
        }

        public static bool SetTopology(uint topoFlag)
        {
            try
            {
                // SDC_APPLY = 0x00000080
                return SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, 0x00000080u | topoFlag) == 0;
            }
            catch { return false; }
        }
    }
}
