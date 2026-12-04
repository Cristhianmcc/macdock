using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MacDock
{
    // Lee el menu de clic derecho REAL de Windows (para el escritorio, archivos, carpetas o fondo de carpeta)
    // y lo integra dentro del menu con estilo macOS de MacDock y Finder.
    class ShellMenu : IDisposable
    {
        [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellFolder
        {
            [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr eaten, out IntPtr pidl, IntPtr attrs);
            [PreserveSig] int EnumObjects(IntPtr hwnd, int flags, out IntPtr e);
            [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int CompareIDs(IntPtr l, IntPtr p1, IntPtr p2);
            [PreserveSig] int CreateViewObject(IntPtr hwnd, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            [PreserveSig] int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, ref uint rgfInOut);
            [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
            [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint uFlags, out IntPtr ppidlOut);
        }

        [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFO info);
            [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr res, IntPtr name, uint cch);
        }

        [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu2
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFO info);
            [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr res, IntPtr name, uint cch);
            [PreserveSig] int HandleMenuMsg(uint msg, IntPtr w, IntPtr l);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CMINVOKECOMMANDINFO { public int cbSize, fMask; public IntPtr hwnd, lpVerb, lpParameters, lpDirectory; public int nShow, dwHotKey; public IntPtr hIcon; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MENUITEMINFO { public int cbSize; public uint fMask, fType, fState, wID; public IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData, dwTypeData; public uint cch; public IntPtr hbmpItem; }

        [DllImport("shell32.dll")] static extern int SHGetDesktopFolder([MarshalAs(UnmanagedType.Interface)] out IShellFolder f);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);
        [DllImport("shell32.dll")] static extern int SHBindToParent(IntPtr pidl, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellFolder ppv, out IntPtr ppidlLast);
        [DllImport("ole32.dll")] static extern void CoTaskMemFree(IntPtr pv);
        [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr h);
        [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMenuItemInfo(IntPtr h, uint item, bool byPos, ref MENUITEMINFO mii);

        const uint FIRST = 1, LAST = 0x7FFF;
        IContextMenu cm;
        IContextMenu2 cm2;
        IShellFolder desk;
        IShellFolder boundFolder;
        IntPtr hmenu;
        IntPtr owner;
        string workDir;
        Action afterInvoke;

        // Agrega las opciones de Windows para el fondo del Escritorio.
        public bool AppendTo(ToolStripItemCollection items, IntPtr ownerHwnd)
        {
            owner = ownerHwnd;
            try
            {
                if (SHGetDesktopFolder(out desk) != 0 || desk == null) return false;
                Guid iid = typeof(IContextMenu).GUID; object o;
                if (desk.CreateViewObject(owner, ref iid, out o) != 0 || o == null) return false;
                cm = o as IContextMenu;
                cm2 = o as IContextMenu2;
                if (cm == null) return false;
                hmenu = CreatePopupMenu();
                if (cm.QueryContextMenu(hmenu, 0, FIRST, LAST, 0) < 0) return false;
                Copy(hmenu, items, null);
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }

        // Agrega las opciones reales de Windows (7-Zip, WinRAR, Enviar a, Abrir con Code, Git, Defender, etc.)
        // para uno o varios archivos/carpetas seleccionados en Finder.
        public bool AppendForItems(IList<string> paths, ToolStripItemCollection items, IntPtr ownerHwnd, string dir, Action onAfter, HashSet<string> skipLabels)
        {
            if (paths == null || paths.Count == 0) return false;
            owner = ownerHwnd;
            workDir = dir;
            afterInvoke = onAfter;
            var fullPidls = new List<IntPtr>();
            try
            {
                var childPidls = new List<IntPtr>();
                Guid iidFolder = typeof(IShellFolder).GUID;
                for (int i = 0; i < paths.Count; i++)
                {
                    IntPtr pidl; uint attrs;
                    if (SHParseDisplayName(paths[i], IntPtr.Zero, out pidl, 0, out attrs) != 0 || pidl == IntPtr.Zero) continue;
                    fullPidls.Add(pidl);
                    IShellFolder parent; IntPtr pidlLast;
                    if (SHBindToParent(pidl, ref iidFolder, out parent, out pidlLast) == 0 && parent != null && pidlLast != IntPtr.Zero)
                    {
                        if (boundFolder == null) boundFolder = parent;
                        else Marshal.ReleaseComObject(parent);
                        childPidls.Add(pidlLast);
                    }
                }
                if (boundFolder == null || childPidls.Count == 0) return false;
                Guid iidCm = typeof(IContextMenu).GUID;
                object o;
                if (boundFolder.GetUIObjectOf(owner, (uint)childPidls.Count, childPidls.ToArray(), ref iidCm, IntPtr.Zero, out o) != 0 || o == null)
                    return false;
                cm = o as IContextMenu;
                cm2 = o as IContextMenu2;
                if (cm == null) return false;
                hmenu = CreatePopupMenu();
                // CMF_EXPLORE = 0x00000004
                if (cm.QueryContextMenu(hmenu, 0, FIRST, LAST, 0x00000004) < 0) return false;
                Copy(hmenu, items, skipLabels);
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
            finally
            {
                foreach (var p in fullPidls) if (p != IntPtr.Zero) CoTaskMemFree(p);
            }
        }

        // Agrega las opciones de Windows para el fondo de una carpeta en Finder (Git Bash Here, Abrir con Code, Terminal, etc.)
        public bool AppendForFolderBackground(string folderPath, ToolStripItemCollection items, IntPtr ownerHwnd, Action onAfter, HashSet<string> skipLabels)
        {
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)) return false;
            owner = ownerHwnd;
            workDir = folderPath;
            afterInvoke = onAfter;
            bool addedAny = false;
            var seen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            if (skipLabels != null) foreach (var s in skipLabels) seen.Add(s);

            // 1) Verbos estaticos registrados en HKCR\Directory\Background\shell (VS Code, Git Bash, PowerShell, Cursor, etc.)
            try
            {
                using (var bgKey = Registry.ClassesRoot.OpenSubKey(@"Directory\Background\shell"))
                {
                    if (bgKey != null)
                    {
                        foreach (string subName in bgKey.GetSubKeyNames())
                        {
                            try
                            {
                                using (var sk = bgKey.OpenSubKey(subName))
                                {
                                    if (sk == null) continue;
                                    if (sk.GetValue("LegacyDisable") != null || sk.GetValue("ProgrammaticAccessOnly") != null) continue;
                                    using (var ck = sk.OpenSubKey("command"))
                                    {
                                        if (ck == null) continue;
                                        string cmdRaw = Convert.ToString(ck.GetValue(null) ?? "").Trim();
                                        if (string.IsNullOrEmpty(cmdRaw)) continue;
                                        string label = Convert.ToString(sk.GetValue("MUIVerb") ?? sk.GetValue(null) ?? subName).Trim();
                                        if (string.IsNullOrEmpty(label) || label.StartsWith("@"))
                                        {
                                            if (subName.Equals("cmd", StringComparison.OrdinalIgnoreCase)) label = "Abrir Símbolo del sistema aquí";
                                            else if (subName.Equals("Powershell", StringComparison.OrdinalIgnoreCase)) label = "Abrir PowerShell aquí";
                                            else if (subName.Equals("WSL", StringComparison.OrdinalIgnoreCase)) continue;
                                            else label = subName;
                                        }
                                        label = label.Replace("&", "").Split('\t')[0].Trim();
                                        if (string.IsNullOrEmpty(label) || seen.Contains(label)) continue;
                                        seen.Add(label);
                                        string cmdToRun = cmdRaw;
                                        var mi = new ToolStripMenuItem(label);
                                        mi.Click += (s, e) => RunBackgroundCommand(cmdToRun, folderPath);
                                        items.Add(mi);
                                        addedAny = true;
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            // 2) Extensiones COM de IContextMenu de la carpeta
            IntPtr pidl = IntPtr.Zero;
            try
            {
                if (SHGetDesktopFolder(out desk) == 0 && desk != null)
                {
                    string deskPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    if (string.Equals(folderPath.TrimEnd('\\'), deskPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        boundFolder = desk;
                        desk = null;
                    }
                    else
                    {
                        uint attrs;
                        if (SHParseDisplayName(folderPath, IntPtr.Zero, out pidl, 0, out attrs) == 0 && pidl != IntPtr.Zero)
                        {
                            Guid iidFolder = typeof(IShellFolder).GUID;
                            object fo;
                            if (desk.BindToObject(pidl, IntPtr.Zero, ref iidFolder, out fo) == 0 && fo != null)
                                boundFolder = fo as IShellFolder;
                        }
                    }
                    if (boundFolder != null)
                    {
                        Guid iidCm = typeof(IContextMenu).GUID;
                        object o;
                        if (boundFolder.CreateViewObject(owner, ref iidCm, out o) == 0 && o != null)
                        {
                            cm = o as IContextMenu;
                            cm2 = o as IContextMenu2;
                            if (cm != null)
                            {
                                hmenu = CreatePopupMenu();
                                if (cm.QueryContextMenu(hmenu, 0, FIRST, LAST, 0) >= 0)
                                {
                                    Copy(hmenu, items, seen);
                                    addedAny = true;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            finally
            {
                if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
            }
            return addedAny;
        }

        static void RunBackgroundCommand(string cmdLine, string folderPath)
        {
            try
            {
                string c = cmdLine.Replace("%V", folderPath).Replace("%v", folderPath).Replace("%1", folderPath).Replace("%L", folderPath);
                string exe, args;
                if (c.StartsWith("\""))
                {
                    int end = c.IndexOf('"', 1);
                    if (end > 1)
                    {
                        exe = c.Substring(1, end - 1);
                        args = c.Substring(end + 1).Trim();
                    }
                    else { exe = c.Trim('"'); args = ""; }
                }
                else
                {
                    int sp = c.IndexOf(' ');
                    if (sp > 0) { exe = c.Substring(0, sp); args = c.Substring(sp + 1).Trim(); }
                    else { exe = c; args = ""; }
                }
                Process.Start(new ProcessStartInfo(exe, args) { WorkingDirectory = folderPath, UseShellExecute = true });
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void Copy(IntPtr menu, ToolStripItemCollection items, HashSet<string> skipLabels)
        {
            int n = GetMenuItemCount(menu);
            bool lastSep = items.Count == 0 || items[items.Count - 1] is ToolStripSeparator;
            for (int i = 0; i < n; i++)
            {
                var mii = new MENUITEMINFO { cbSize = Marshal.SizeOf(typeof(MENUITEMINFO)), fMask = 0x1 | 0x2 | 0x4 | 0x100 | 0x40 };
                if (!GetMenuItemInfo(menu, (uint)i, true, ref mii)) continue;
                if ((mii.fType & 0x800) != 0) { if (!lastSep) { items.Add(new ToolStripSeparator()); lastSep = true; } continue; }   // separador
                string text = Text(menu, i, mii.cch);
                if (string.IsNullOrEmpty(text)) continue;                                                                   // dibujadas a mano: se omiten
                string clean = text.Replace("&", "").Split('\t')[0].Trim();
                if (string.IsNullOrEmpty(clean)) continue;
                if (skipLabels != null && skipLabels.Contains(clean)) continue;
                var item = new ToolStripMenuItem(clean)
                {
                    Enabled = (mii.fState & 0x3) == 0,
                    Checked = (mii.fState & 0x8) != 0
                };
                if (mii.hSubMenu != IntPtr.Zero)
                {
                    if (cm2 != null) { try { cm2.HandleMenuMsg(0x117, mii.hSubMenu, new IntPtr(i)); } catch { } }   // WM_INITMENUPOPUP
                    Copy(mii.hSubMenu, item.DropDownItems, null);
                    if (item.DropDownItems.Count == 0) continue;
                }
                else
                {
                    uint id = mii.wID;
                    item.Click += (s, e) => Invoke(id);
                }
                items.Add(item); lastSep = false;
            }
            while (items.Count > 0 && items[items.Count - 1] is ToolStripSeparator) items.RemoveAt(items.Count - 1);
        }

        static string Text(IntPtr menu, int pos, uint cch)
        {
            if (cch == 0) return null;
            IntPtr buf = Marshal.AllocHGlobal((int)(cch + 1) * 2);
            try
            {
                var mii = new MENUITEMINFO { cbSize = Marshal.SizeOf(typeof(MENUITEMINFO)), fMask = 0x40, dwTypeData = buf, cch = cch + 1 };
                if (!GetMenuItemInfo(menu, (uint)pos, true, ref mii)) return null;
                return Marshal.PtrToStringUni(buf);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        void Invoke(uint id)
        {
            IntPtr dirPtr = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrEmpty(workDir)) dirPtr = Marshal.StringToHGlobalAnsi(workDir);
                var info = new CMINVOKECOMMANDINFO
                {
                    cbSize = Marshal.SizeOf(typeof(CMINVOKECOMMANDINFO)),
                    hwnd = owner,
                    lpVerb = new IntPtr(id - FIRST),
                    lpDirectory = dirPtr,
                    nShow = 1
                };
                cm.InvokeCommand(ref info);
                if (afterInvoke != null) afterInvoke();
            }
            catch (Exception ex) { Program.Log(ex); }
            finally
            {
                if (dirPtr != IntPtr.Zero) Marshal.FreeHGlobal(dirPtr);
            }
        }

        public void Dispose()
        {
            try { if (hmenu != IntPtr.Zero) DestroyMenu(hmenu); } catch { }
            try
            {
                if (cm != null) Marshal.ReleaseComObject(cm);
                if (boundFolder != null) Marshal.ReleaseComObject(boundFolder);
                if (desk != null) Marshal.ReleaseComObject(desk);
            }
            catch { }
            hmenu = IntPtr.Zero; cm = null; cm2 = null; boundFolder = null; desk = null;
        }
    }
}
