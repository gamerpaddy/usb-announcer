// UsbAnnouncer - tiny tray app that shows a 3 second, non-activating toast
// next to the taskbar whenever a USB device (optionally other removable
// hardware) is connected or disconnected. Shows name, VID and PID.
//
// Design notes
//  * Trigger: WM_DEVICECHANGE (broadcast + registered USB interface class).
//    It is only a hint; the truth comes from diffing snapshots of the present
//    device nodes (CfgMgr32), so removals still know the device name and
//    composite devices / extra interfaces never cause duplicate toasts.
//  * Toast: borderless, topmost, WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW |
//    WS_EX_TRANSPARENT (click-through), shown without activation -> never steals
//    focus, never appears in the taskbar / Alt-Tab.
//  * Fullscreen/presentation/D3D-fullscreen/locked sessions are detected with
//    SHQueryUserNotificationState and the toast is skipped (logged instead).
//  * Everything runs on one idle UI thread; no polling, no busy loops.
//
// Written in C# 5 so it builds with the compiler that ships with Windows.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsbAnnouncer
{
    enum Kind { Connected, Disconnected }

    sealed class Dev
    {
        public string Id;
        public string Name;
        public string Vid;   // null => not a USB device
        public string Pid;
        public string Speed; // e.g. "USB 3.0 · 5 Gbps"; null if unknown
        public string Diag;  // debug info about the speed query
        public string Port;  // "COM3" / "COM3, COM4" when the device (or one of its interfaces) is a serial port
        public DriveHealth Health;   // SMART-derived health of a drive behind this USB device; null if unavailable
        public string HealthDiag;    // debug info about the SMART query
        public List<string> Volumes; // "E:  exFAT  ·  120 GB of 954 GB used" per mounted volume of a drive behind this device
        public List<int> DiskNumbers; // \\.\PhysicalDriveN numbers of the disks behind this device
        public Entry ConnectEntry;    // history entry of the "connected" event (updated when the volume mounts late)
        public string Label;         // user-given name for this VID/PID (see Settings.GetLabel)
        public bool IsNew;           // first time this VID/PID is seen
        public string StorageShort { get { return Volumes == null || Volumes.Count == 0 ? null : string.Join(" | ", Volumes.ToArray()); } }
        public bool EnrichStarted;   // port / health lookup already started (UI thread only)
        public bool Usb { get { return Vid != null; } }
        public string HealthShort { get { return Health == null ? null : Health.Percent + " % (" + Health.Text + ")"; } }
    }

    // Health of a drive in percent, derived from SMART (there is no official "health %" in SMART;
    // see Cfg.FromAtaSmart / Cfg.FromNvme for how it is estimated).
    sealed class DriveHealth
    {
        public int Percent;    // 0..100
        public int Level;      // 0 good, 1 caution, 2 bad
        public string Text;    // Good / Caution / Bad
        public string Kind;    // "NVMe", "SSD" or null when unknown

        public static DriveHealth Make(int percent, int minLevel, string kind)
        {
            percent = Math.Max(0, Math.Min(100, percent));
            int level = percent >= 70 ? 0 : (percent >= 30 ? 1 : 2);
            if (level < minLevel) level = minLevel;
            DriveHealth h = new DriveHealth();
            h.Percent = percent; h.Level = level; h.Kind = kind;
            h.Text = level == 0 ? "Good" : (level == 1 ? "Caution" : "Bad");
            return h;
        }
    }

    sealed class Notice
    {
        public Kind Kind;
        public Dev Dev;
    }

    // ------------------------------------------------------------------
    // Device enumeration (CfgMgr32)
    // ------------------------------------------------------------------
    static class Cfg
    {
        const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;
        const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
        const int CR_SUCCESS = 0;
        const int CR_BUFFER_SMALL = 0x1A;
        const uint CM_DRP_CAPABILITIES = 0x0F;
        const uint CM_DEVCAP_REMOVABLE = 0x00000004;
        const uint DEVPROP_TYPE_STRING = 0x12;

        [StructLayout(LayoutKind.Sequential)]
        struct DEVPROPKEY { public Guid fmtid; public uint pid; }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint len, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Locate_DevNodeW(out uint devInst, string id, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type,
            byte[] buf, ref uint size, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint prop, out uint regType,
            byte[] buf, ref uint len, uint flags);

        static readonly Guid GuidBus = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"); // BusReportedDeviceDesc (pid 4)
        static readonly Guid GuidDev = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"); // DeviceDesc (2), FriendlyName (14)

        // Top-level USB devices only: USB\VID_xxxx&PID_xxxx\<instance>.
        // Interfaces of composite devices look like ...PID_xxxx&MI_00\... and do not match.
        static readonly Regex UsbRx = new Regex(@"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Enumerators that are children of a USB device or purely software; never reported as "other".
        static readonly string[] SkipPrefixes = {
            "USB\\", "USBSTOR\\", "USBPRINT\\", "HID\\", "ROOT\\", "SWD\\", "HTREE\\", "STORAGE\\",
            "SCSI\\", "WPDBUSENUM\\", "UMB\\", "DISPLAY\\", "MONITOR\\", "ACPI\\", "SW\\", "TERMINPUT_BUS\\"
        };

        // Returns null on any failure so the caller can skip the tick instead of
        // treating "enumeration failed" as "everything was unplugged".
        static List<string> IdList(string enumerator)
        {
            uint flags = CM_GETIDLIST_FILTER_PRESENT | (enumerator != null ? CM_GETIDLIST_FILTER_ENUMERATOR : 0u);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint len;
                if (CM_Get_Device_ID_List_SizeW(out len, enumerator, flags) != CR_SUCCESS) return null;
                if (len < 2) return new List<string>();
                char[] buf = new char[len];
                int cr = CM_Get_Device_ID_ListW(enumerator, buf, len, flags);
                if (cr == CR_BUFFER_SMALL) continue; // list grew between the two calls
                if (cr != CR_SUCCESS) return null;
                var res = new List<string>();
                foreach (string s in new string(buf).Split('\0'))
                    if (s.Length > 0) res.Add(s);
                return res;
            }
            return null;
        }

        static string GetStr(uint inst, Guid fmt, uint pid)
        {
            DEVPROPKEY key = new DEVPROPKEY();
            key.fmtid = fmt; key.pid = pid;
            uint type, size = 512;
            byte[] buf = new byte[size];
            int cr = CM_Get_DevNode_PropertyW(inst, ref key, out type, buf, ref size, 0);
            if (cr == CR_BUFFER_SMALL)
            {
                buf = new byte[size];
                cr = CM_Get_DevNode_PropertyW(inst, ref key, out type, buf, ref size, 0);
            }
            if (cr != CR_SUCCESS || type != DEVPROP_TYPE_STRING || size < 2) return null;
            string s = Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0').Trim();
            return s.Length == 0 ? null : s;
        }

        // ---- USB link speed, read from the parent hub's port ------------------
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Parent(out uint parent, uint dev, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_IDW(uint dev, StringBuilder buf, uint len, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid g, string devId, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_ListW(ref Guid g, string devId, [Out] char[] buf, uint len, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize,
            out uint ret, IntPtr ov);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        static readonly Guid GuidUsbHub = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");
        const uint IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX = 0x00220448;
        const uint IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX_V2 = 0x0022045C;   // CTL_CODE(0x22, 279, BUFFERED, ANY)
        const uint DEVPROP_TYPE_UINT32 = 0x7;

        public static string Diag = "";   // last QuerySpeed details, for --list

        static uint? GetUInt(uint inst, Guid fmt, uint pid)
        {
            DEVPROPKEY key = new DEVPROPKEY();
            key.fmtid = fmt; key.pid = pid;
            uint type, size = 4;
            byte[] buf = new byte[4];
            if (CM_Get_DevNode_PropertyW(inst, ref key, out type, buf, ref size, 0) != CR_SUCCESS
                || type != DEVPROP_TYPE_UINT32) return null;
            return BitConverter.ToUInt32(buf, 0);
        }

        static string HubInterfacePath(uint hubInst)
        {
            StringBuilder id = new StringBuilder(512);
            if (CM_Get_Device_IDW(hubInst, id, 512, 0) != CR_SUCCESS) return null;
            Guid g = GuidUsbHub;
            uint len;
            if (CM_Get_Device_Interface_List_SizeW(out len, ref g, id.ToString(), 0) != CR_SUCCESS || len < 2) return null;
            char[] buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref g, id.ToString(), buf, len, 0) != CR_SUCCESS) return null;
            string path = new string(buf).Split('\0')[0];
            return path.Length == 0 ? null : path;
        }

        // The hub knows the *negotiated* speed of every port (what the cable/port really gives you).
        // Windows cannot tell USB 3.2 Gen 2x2 (20 Gbps) or USB4 apart from 10 Gbps SuperSpeed+.
        static string QuerySpeed(uint inst)
        {
            IntPtr hub = (IntPtr)(-1);
            IntPtr buf = IntPtr.Zero;
            try
            {
                uint parent;
                if (CM_Get_Parent(out parent, inst, 0) != CR_SUCCESS) return null;
                uint? port = GetUInt(inst, GuidDev, 30);                 // DEVPKEY_Device_Address = hub port number
                string path = HubInterfacePath(parent);
                if (port == null || path == null) return null;

                hub = CreateFileW(path, 0x40000000 /*GENERIC_WRITE*/, 3, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
                if (hub == (IntPtr)(-1)) return null;

                buf = Marshal.AllocHGlobal(512);
                for (int i = 0; i < 512; i += 4) Marshal.WriteInt32(buf, i, 0);
                Marshal.WriteInt32(buf, 0, (int)port.Value);
                uint ret;
                // USB_NODE_CONNECTION_INFORMATION_EX (packed): Speed @23, ConnectionStatus @31
                if (!DeviceIoControl(hub, IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX, buf, 512, buf, 512, out ret, IntPtr.Zero))
                    return null;
                byte speed = Marshal.ReadByte(buf, 23);
                int status = Marshal.ReadInt32(buf, 31);
                if (status != 1 /*DeviceConnected*/) return null;

                // V2 adds SuperSpeed / SuperSpeed+ operating + capability flags.
                bool haveFlags = false;
                uint flags = 0;
                for (int i = 0; i < 16; i += 4) Marshal.WriteInt32(buf, i, 0);
                Marshal.WriteInt32(buf, 0, (int)port.Value);
                Marshal.WriteInt32(buf, 4, 16);   // Length
                Marshal.WriteInt32(buf, 8, 4);    // SupportedUsbProtocols: Usb300
                bool okV2 = DeviceIoControl(hub, IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX_V2, buf, 16, buf, 16, out ret, IntPtr.Zero);
                int errV2 = okV2 ? 0 : Marshal.GetLastWin32Error();
                if (okV2)
                {
                    haveFlags = true;
                    flags = (uint)Marshal.ReadInt32(buf, 12);
                }
                Diag = "port=" + port.Value + " speedByte=" + speed + " v2ok=" + okV2 + " v2err=" + errV2
                    + " flags=0x" + flags.ToString("X") + " hub=" + path;
                return FormatSpeed(speed, haveFlags, flags);
            }
            catch { return null; }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (hub != (IntPtr)(-1)) CloseHandle(hub);
            }
        }

        static string FormatSpeed(byte speed, bool haveFlags, uint f)
        {
            bool ss = speed == 3 || (haveFlags && (f & 1) != 0);          // operating at SuperSpeed or higher
            bool ssCapable = haveFlags && (f & 2) != 0;
            bool ssp = haveFlags && (f & 4) != 0;                        // operating at SuperSpeed+ (10 Gbps)
            bool sspCapable = haveFlags && (f & 8) != 0;

            string s;
            if (ss) s = ssp ? "USB 3.1 (3.2 Gen 2) · 10 Gbps" : "USB 3.0 (3.2 Gen 1) · 5 Gbps";
            else if (speed == 2) s = "USB 2.0 · 480 Mbps";
            else if (speed == 1) s = "USB 1.1 · 12 Mbps";
            else if (speed == 0) s = "USB 1.1 · 1.5 Mbps (low speed)";
            else return null;

            if (!ss && ssCapable) s += "  (supports USB 3.0)";
            else if (ss && !ssp && sspCapable) s += "  (supports 10 Gbps)";
            return s;
        }

        // ---- Device subtree: COM port + drive health --------------------------
        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Child(out uint child, uint dev, uint flags);

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Sibling(out uint sibling, uint dev, uint flags);

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint dev, uint flags);

        const uint DN_STARTED = 0x00000008;
        const uint DN_HAS_PROBLEM = 0x00000400;
        static readonly Guid GuidDisk = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        static readonly Regex ComRx = new Regex(@"^COM\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static string DevId(uint inst)
        {
            StringBuilder sb = new StringBuilder(512);
            return CM_Get_Device_IDW(inst, sb, 512, 0) == CR_SUCCESS ? sb.ToString() : null;
        }

        // The device node plus everything below it that belongs to the same physical device
        // (COM port child of an FTDI chip, USBSTOR disk of a drive, ...). Other USB devices
        // behind a hub are separate devices and are not entered.
        static List<uint> Subtree(uint root)
        {
            List<uint> res = new List<uint>();
            res.Add(root);
            Walk(root, res, 0);
            return res;
        }

        static void Walk(uint parent, List<uint> res, int depth)
        {
            if (depth > 8 || res.Count > 64) return;
            uint c;
            if (CM_Get_Child(out c, parent, 0) != CR_SUCCESS) return;
            while (res.Count <= 64)
            {
                string id = DevId(c);
                if (id == null || !UsbRx.IsMatch(id)) { res.Add(c); Walk(c, res, depth + 1); }
                uint sib;
                if (CM_Get_Sibling(out sib, c, 0) != CR_SUCCESS) break;
                c = sib;
            }
        }

        // True when every node of the device's subtree has loaded its driver (or failed to), i.e. the COM port /
        // disk of a freshly plugged device exists. count = number of nodes, so callers can see the tree still growing.
        public static bool Settled(string id, out int count)
        {
            count = 0;
            uint inst;
            if (CM_Locate_DevNodeW(out inst, id, 0) != CR_SUCCESS) return true;   // already gone: nothing to wait for
            List<uint> nodes = Subtree(inst);
            count = nodes.Count;
            foreach (uint n in nodes)
            {
                uint st, pr;
                if (CM_Get_DevNode_Status(out st, out pr, n, 0) != CR_SUCCESS) continue;
                if ((st & DN_STARTED) == 0 && (st & DN_HAS_PROBLEM) == 0) return false;
            }
            return true;
        }

        static string RegPortName(string instanceId)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Enum\" + instanceId + @"\Device Parameters"))
                {
                    string p = k == null ? null : k.GetValue("PortName") as string;
                    return p != null && ComRx.IsMatch(p) ? p.ToUpperInvariant() : null;
                }
            }
            catch { return null; }
        }

        static List<string> InterfacePaths(string devId, Guid g)
        {
            List<string> res = new List<string>();
            uint len;
            if (CM_Get_Device_Interface_List_SizeW(out len, ref g, devId, 0) != CR_SUCCESS || len < 2) return res;
            char[] buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref g, devId, buf, len, 0) != CR_SUCCESS) return res;
            foreach (string s in new string(buf).Split('\0'))
                if (s.Length > 0) res.Add(s);
            return res;
        }

        const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;

        // Disk number (\\.\PhysicalDriveN) behind a disk interface or volume path; -1 if unknown.
        static int DiskNumber(string path)
        {
            IntPtr h = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == (IntPtr)(-1)) return -1;
            IntPtr buf = Marshal.AllocHGlobal(16);
            try
            {
                Zero(buf, 16);
                uint ret;
                if (!DeviceIoControl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0, buf, 16, out ret, IntPtr.Zero)) return -1;
                return Marshal.ReadInt32(buf, 0) == 7 /*FILE_DEVICE_DISK*/ ? Marshal.ReadInt32(buf, 4) : -1;
            }
            finally { Marshal.FreeHGlobal(buf); CloseHandle(h); }
        }

        static string FmtSize(long b)
        {
            double gb = b / 1073741824.0;
            if (gb >= 1024) return (gb / 1024).ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + " TB";
            if (gb >= 10) return gb.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
            return gb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        }

        // "E:  exFAT  ·  120 GB of 954 GB used" for every mounted volume that lives on one of the given disks.
        public static List<string> VolumesOfDisks(List<int> diskNumbers)
        {
            List<string> res = new List<string>();
            if (diskNumbers.Count == 0) return res;
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Removable && di.DriveType != DriveType.Fixed) continue;
                    string letter = di.Name.Substring(0, 2);
                    if (!diskNumbers.Contains(DiskNumber(@"\\.\" + letter))) continue;
                    if (!di.IsReady) continue;   // still mounting (FAT32 sticks can take a while): counts as "no volume yet"
                    long total = di.TotalSize, used = total - di.TotalFreeSpace;
                    res.Add(letter + "  " + di.DriveFormat + "  ·  " + FmtSize(used) + " of " + FmtSize(total) + " used");
                }
                catch { }   // e.g. locked BitLocker volume
                if (res.Count >= 3) break;
            }
            return res;
        }

        // True while the device node is still present.
        public static bool Exists(string id)
        {
            uint inst;
            return CM_Locate_DevNodeW(out inst, id, 0) == CR_SUCCESS;
        }

        // Fills d.Port, d.Volumes and d.Health from the device's subtree. Slow-ish (disk I/O): call off the UI thread.
        // waitForVolumes: the drive letter shows up a moment after the disk, so poll briefly for it.
        public static void Enrich(Dev d, bool waitForVolumes)
        {
            try
            {
                uint inst;
                if (CM_Locate_DevNodeW(out inst, d.Id, 0) != CR_SUCCESS) return;
                List<string> ports = new List<string>();
                List<string> disks = new List<string>();
                foreach (uint n in Subtree(inst))
                {
                    string id = DevId(n);
                    if (id == null) continue;
                    string p = RegPortName(id);
                    if (p != null && !ports.Contains(p)) ports.Add(p);
                    disks.AddRange(InterfacePaths(id, GuidDisk));
                }
                if (ports.Count > 0) d.Port = string.Join(", ", ports.ToArray());

                List<int> nums = new List<int>();
                foreach (string path in disks)
                {
                    int num = DiskNumber(path);
                    if (num >= 0 && !nums.Contains(num)) nums.Add(num);
                }
                d.DiskNumbers = nums;
                for (int tries = 0; ; tries++)
                {
                    List<string> vols = VolumesOfDisks(nums);
                    if (vols.Count > 0) { d.Volumes = vols; break; }
                    if (!waitForVolumes || nums.Count == 0 || tries >= 5) break;
                    Thread.Sleep(300);
                }

                string diag = "";
                foreach (string path in disks)
                {
                    DriveHealth h = ReadHealth(path, ref diag);
                    if (h != null) { d.Health = h; break; }
                }
                d.HealthDiag = disks.Count == 0 ? "no disk interface" : diag;
            }
            catch { }
        }

        // ---- SMART ------------------------------------------------------------
        const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        const uint IOCTL_SCSI_PASS_THROUGH = 0x0004D004;

        static void Zero(IntPtr p, int len) { for (int i = 0; i < len; i++) Marshal.WriteByte(p, i, 0); }

        public static DriveHealth ReadHealth(string path, ref string diag)
        {
            // NVMe log pages can be read without any access rights.
            IntPtr h = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h != (IntPtr)(-1))
            {
                try
                {
                    DriveHealth r = QueryNvme(h, ref diag);
                    if (r != null) return r;
                }
                finally { CloseHandle(h); }
            }
            else diag += "open(0) err=" + Marshal.GetLastWin32Error() + "; ";

            // ATA SMART through SCSI/ATA translation (works for SATA behind most USB bridges); needs read+write access.
            h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == (IntPtr)(-1)) { diag += "open(rw) err=" + Marshal.GetLastWin32Error() + " (run as administrator?); "; return null; }
            try
            {
                byte[] data = AtaSmart(h, 0xD0, ref diag);
                if (data == null) return null;
                byte[] thr = AtaSmart(h, 0xD1, ref diag);   // optional
                return FromAtaSmart(data, thr);
            }
            finally { CloseHandle(h); }
        }

        static DriveHealth QueryNvme(IntPtr h, ref string diag)
        {
            IntPtr buf = Marshal.AllocHGlobal(4096);
            try
            {
                // STORAGE_PROTOCOL_SPECIFIC_DATA is 40 bytes (Win10 1903+ layout; the 28-byte form is rejected with err 87).
                foreach (int ps in new int[] { 40 })
                foreach (int nsid in new int[] { -1, 0 })   // 0xFFFFFFFF (all namespaces), then 0
                {
                    int total = 8 + ps + 512;
                    Zero(buf, 4096);
                    Marshal.WriteInt32(buf, 0, 50);       // StorageDeviceProtocolSpecificProperty
                    Marshal.WriteInt32(buf, 4, 0);        // PropertyStandardQuery
                    Marshal.WriteInt32(buf, 8, 3);        // ProtocolTypeNvme
                    Marshal.WriteInt32(buf, 12, 2);       // NVMeDataTypeLogPage
                    Marshal.WriteInt32(buf, 16, 2);       // log page 2 = SMART / Health information
                    Marshal.WriteInt32(buf, 20, nsid);
                    Marshal.WriteInt32(buf, 24, ps);      // ProtocolDataOffset (sizeof STORAGE_PROTOCOL_SPECIFIC_DATA)
                    Marshal.WriteInt32(buf, 28, 512);     // ProtocolDataLength
                    uint ret;
                    if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, buf, (uint)total, buf, (uint)total, out ret, IntPtr.Zero))
                    {
                        diag += "nvme(" + ps + "," + nsid + ") err=" + Marshal.GetLastWin32Error() + "; ";
                        continue;
                    }
                    int off = Marshal.ReadInt32(buf, 24), len = Marshal.ReadInt32(buf, 28);
                    if (off < 28 || len < 6 || 8 + off + len > 4096) { diag += "nvme bad reply; "; continue; }
                    byte[] log = new byte[len];
                    Marshal.Copy(new IntPtr(buf.ToInt64() + 8 + off), log, 0, len);
                    return FromNvme(log);
                }
                return null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // NVMe SMART log: byte 0 critical warning, 3 available spare %, 4 spare threshold, 5 percentage used.
        // Health = 100 - percentage used (the same figure Windows / CrystalDiskInfo show as "life").
        static DriveHealth FromNvme(byte[] log)
        {
            int crit = log[0], spare = log[3], spareThr = log[4], used = log[5];
            int pct = 100 - Math.Min(100, used);
            int minLevel = 0;
            if ((crit & (1 | 4 | 8)) != 0 || (spareThr > 0 && spare < spareThr)) { minLevel = 2; pct = Math.Min(pct, 10); }
            else if ((crit & 2) != 0) minLevel = 1;     // over-temperature warning
            return DriveHealth.Make(pct, minLevel, "NVMe");
        }

        // SMART READ DATA (0xD0) / READ THRESHOLDS (0xD1) via ATA PASS-THROUGH(16) inside IOCTL_SCSI_PASS_THROUGH.
        static byte[] AtaSmart(IntPtr h, byte feature, ref string diag)
        {
            const int senseOff = 64, dataOff = 128, total = 128 + 512;
            int sptSize = IntPtr.Size == 8 ? 56 : 44;
            IntPtr buf = Marshal.AllocHGlobal(total);
            try
            {
                Zero(buf, total);
                Marshal.WriteInt16(buf, 0, (short)sptSize);   // Length
                Marshal.WriteByte(buf, 6, 16);                // CdbLength
                Marshal.WriteByte(buf, 7, 32);                // SenseInfoLength
                Marshal.WriteByte(buf, 8, 1);                 // SCSI_IOCTL_DATA_IN
                Marshal.WriteInt32(buf, 12, 512);             // DataTransferLength
                Marshal.WriteInt32(buf, 16, 5);               // TimeOutValue (s)
                int cdb;
                if (IntPtr.Size == 8)
                {
                    Marshal.WriteInt64(buf, 24, dataOff); Marshal.WriteInt32(buf, 32, senseOff); cdb = 36;
                }
                else
                {
                    Marshal.WriteInt32(buf, 20, dataOff); Marshal.WriteInt32(buf, 24, senseOff); cdb = 28;
                }
                Marshal.WriteByte(buf, cdb + 0, 0x85);        // ATA PASS-THROUGH (16)
                Marshal.WriteByte(buf, cdb + 1, 4 << 1);      // protocol: PIO data-in
                Marshal.WriteByte(buf, cdb + 2, 0x0E);        // t_dir = from device, byt_blok = blocks, t_length = sector count
                Marshal.WriteByte(buf, cdb + 4, feature);     // FEATURES
                Marshal.WriteByte(buf, cdb + 6, 1);           // sector count
                Marshal.WriteByte(buf, cdb + 10, 0x4F);       // LBA mid  (SMART signature)
                Marshal.WriteByte(buf, cdb + 12, 0xC2);       // LBA high (SMART signature)
                Marshal.WriteByte(buf, cdb + 14, 0xB0);       // command: SMART
                uint ret;
                if (!DeviceIoControl(h, IOCTL_SCSI_PASS_THROUGH, buf, total, buf, total, out ret, IntPtr.Zero))
                {
                    diag += "sat 0x" + feature.ToString("X2") + " err=" + Marshal.GetLastWin32Error() + "; ";
                    return null;
                }
                byte scsi = Marshal.ReadByte(buf, 2);
                if (scsi != 0) { diag += "sat 0x" + feature.ToString("X2") + " scsi status=" + scsi + "; "; return null; }
                byte[] data = new byte[512];
                Marshal.Copy(new IntPtr(buf.ToInt64() + dataOff), data, 0, 512);
                int sum = 0;
                foreach (byte b in data) sum += b;
                if (feature == 0xD0 && (sum & 0xFF) != 0) { diag += "smart data checksum bad; "; return null; }
                return data;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // There is no standard "health %" in ATA SMART, so it is estimated:
        //  * SSD: the normalized value of the wear / life-left attribute (231, 233, 177, 202, 169), which vendors
        //    scale so that 100 = new.
        //  * HDD (or SSD without such attribute): normalized value of reallocation / spin-retry attributes scaled
        //    so that its failure threshold means 0 %.
        //  * Any pre-fail attribute at/below its threshold: Bad (max 10 %). Pending / uncorrectable / reallocated
        //    sectors cap the result (those mean real media damage even when the normalized value still says 100).
        static DriveHealth FromAtaSmart(byte[] data, byte[] thr)
        {
            Dictionary<int, int[]> a = new Dictionary<int, int[]>();   // id -> {value, worst, threshold, prefail}
            Dictionary<int, long> raw = new Dictionary<int, long>();
            for (int i = 0; i < 30; i++)
            {
                int o = 2 + i * 12, id = data[o];
                if (id == 0) continue;
                int t = 0;
                if (thr != null)
                    for (int j = 0; j < 30; j++)
                        if (thr[2 + j * 12] == id) { t = thr[2 + j * 12 + 1]; break; }
                long r = 0;
                for (int k = 5; k >= 0; k--) r = (r << 8) | data[o + 5 + k];
                a[id] = new int[] { data[o + 3], data[o + 4], t, data[o + 1] & 1 };
                raw[id] = r;
            }
            if (a.Count == 0) return null;

            int pct = 100;
            string kind = null;
            foreach (int id in new int[] { 231, 233, 177, 202, 169 })
            {
                int[] v;
                if (a.TryGetValue(id, out v) && v[0] >= 1 && v[0] <= 253) { pct = Math.Min(100, v[0]); kind = "SSD"; break; }
            }
            if (kind == null)
            {
                foreach (int id in new int[] { 5, 10, 196, 197, 198 })
                {
                    int[] v;
                    if (!a.TryGetValue(id, out v) || v[0] < 1 || v[0] > 253 || v[2] == 0) continue;
                    int s = (v[0] - v[2]) * 100 / Math.Max(1, 100 - v[2]);
                    pct = Math.Min(pct, Math.Max(0, Math.Min(100, s)));
                }
            }

            int minLevel = 0;
            foreach (KeyValuePair<int, int[]> kv in a)
            {
                int[] v = kv.Value;
                if (v[3] == 1 && v[2] > 0 && v[0] >= 1 && v[0] <= 253 && v[0] <= v[2]) { pct = Math.Min(pct, 10); minLevel = 2; }
            }
            long r5 = raw.ContainsKey(5) ? raw[5] : 0, r196 = raw.ContainsKey(196) ? raw[196] : 0;
            long r197 = raw.ContainsKey(197) ? raw[197] : 0, r198 = raw.ContainsKey(198) ? raw[198] : 0;
            long realloc = Math.Max(r5, r196);
            if (realloc > 0) pct = Math.Min(pct, realloc > 500 ? 30 : (realloc > 50 ? 60 : 85));
            long bad = Math.Max(r197, r198);
            if (bad > 0) pct = Math.Min(pct, bad > 10 ? 40 : 60);
            if (pct < 100 && (realloc > 0 || bad > 0) && minLevel < 1) minLevel = 1;
            return DriveHealth.Make(pct, minLevel, kind);
        }

        static bool IsRemovable(uint inst)
        {
            uint type, len = 4;
            byte[] buf = new byte[4];
            if (CM_Get_DevNode_Registry_PropertyW(inst, CM_DRP_CAPABILITIES, out type, buf, ref len, 0) != CR_SUCCESS)
                return false;
            return (BitConverter.ToUInt32(buf, 0) & CM_DEVCAP_REMOVABLE) != 0;
        }

        static Dev MakeUsb(string id, Match m)
        {
            uint inst;
            if (CM_Locate_DevNodeW(out inst, id, 0) != CR_SUCCESS) return null;
            // Prefer the product string the device itself reports; fall back to driver names.
            string name = GetStr(inst, GuidBus, 4) ?? GetStr(inst, GuidDev, 14) ?? GetStr(inst, GuidDev, 2);
            Dev d = new Dev();
            d.Id = id;
            d.Name = name ?? "Unknown USB device";
            d.Vid = m.Groups[1].Value.ToUpperInvariant();
            d.Pid = m.Groups[2].Value.ToUpperInvariant();
            d.Speed = QuerySpeed(inst);
            d.Diag = Diag;
            return d;
        }

        static Dev MakeOther(string id)
        {
            uint inst;
            if (CM_Locate_DevNodeW(out inst, id, 0) != CR_SUCCESS) return null;
            if (!IsRemovable(inst)) return null;
            string name = GetStr(inst, GuidDev, 14) ?? GetStr(inst, GuidDev, 2) ?? GetStr(inst, GuidBus, 4);
            if (name == null) return null;
            Dev d = new Dev();
            d.Id = id; d.Name = name;
            return d;
        }

        // Present devices keyed by instance id; null if enumeration failed.
        // prev: last snapshot; devices whose speed is already known are reused instead of re-queried.
        public static Dictionary<string, Dev> Snapshot(bool includeOther, Dictionary<string, Dev> prev = null)
        {
            var map = new Dictionary<string, Dev>(StringComparer.OrdinalIgnoreCase);

            List<string> usb = IdList("USB");
            if (usb == null) return null;
            foreach (string id in usb)
            {
                Match m = UsbRx.Match(id);
                if (!m.Success) continue;
                Dev old;
                if (prev != null && prev.TryGetValue(id, out old))
                {
                    // Keep the same object (port / health are attached to it); only retry the speed if it was unknown.
                    if (old.Speed == null)
                    {
                        uint oi;
                        if (CM_Locate_DevNodeW(out oi, id, 0) == CR_SUCCESS) { old.Speed = QuerySpeed(oi); old.Diag = Diag; }
                    }
                    map[id] = old;
                    continue;
                }
                Dev d = MakeUsb(id, m);
                if (d != null) map[id] = d;
            }

            if (includeOther)
            {
                List<string> all = IdList(null);
                if (all == null) return null;
                foreach (string id in all)
                {
                    bool skip = false;
                    foreach (string p in SkipPrefixes)
                        if (id.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { skip = true; break; }
                    if (skip) continue;
                    Dev d = MakeOther(id);
                    if (d != null) map[id] = d;
                }
            }
            return map;
        }
    }

    // ------------------------------------------------------------------
    // Settings / logging
    // ------------------------------------------------------------------
    static class Settings
    {
        const string Key = @"Software\UsbAnnouncer";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "UsbAnnouncer";

        static bool Get(string name, bool def)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key))
                {
                    if (k == null) return def;
                    object v = k.GetValue(name);
                    return v == null ? def : Convert.ToInt32(v) != 0;
                }
            }
            catch { return def; }
        }

        static void Set(string name, bool val)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
                    k.SetValue(name, val ? 1 : 0, RegistryValueKind.DWord);
            }
            catch { }
        }

        public static bool SuppressFullscreen
        {
            get { return Get("SuppressFullscreen", true); }
            set { Set("SuppressFullscreen", value); }
        }

        // How long each toast stays visible; 0 = never show toasts.
        public static int ToastSeconds
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key))
                    {
                        object v = k == null ? null : k.GetValue("ToastSeconds");
                        int s = v == null ? 3 : Convert.ToInt32(v);
                        return s < 0 ? 0 : (s > 60 ? 60 : s);
                    }
                }
                catch { return 3; }
            }
            set
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
                        k.SetValue("ToastSeconds", Math.Max(0, Math.Min(60, value)), RegistryValueKind.DWord);
                }
                catch { }
            }
        }

        // Relaunch elevated at start (for SATA SMART). Default: only where that is silent (UAC "elevate without prompting").
        public static bool ElevateForSmart
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key))
                    {
                        object v = k == null ? null : k.GetValue("ElevateForSmart");
                        if (v != null) return Convert.ToInt32(v) != 0;
                    }
                }
                catch { }
                return Elevation.CanElevateSilently();
            }
            set { Set("ElevateForSmart", value); }
        }

        public static bool IncludeOther
        {
            get { return Get("IncludeOther", false); }
            set { Set("IncludeOther", value); }
        }

        // ---- Known-device labels (per VID/PID) and "seen before" list -------------
        static string DevKey(string vid, string pid) { return "VID_" + vid + "_PID_" + pid; }

        public static string GetLabel(string vid, string pid)
        {
            if (string.IsNullOrEmpty(vid)) return null;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key + @"\Labels"))
                {
                    string s = k == null ? null : k.GetValue(DevKey(vid, pid)) as string;
                    return string.IsNullOrEmpty(s) ? null : s;
                }
            }
            catch { return null; }
        }

        // Empty text removes the label.
        public static void SetLabel(string vid, string pid, string text)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key + @"\Labels"))
                {
                    text = (text ?? "").Trim();
                    if (text.Length == 0) k.DeleteValue(DevKey(vid, pid), false);
                    else k.SetValue(DevKey(vid, pid), text, RegistryValueKind.String);
                }
            }
            catch { }
        }

        public static bool IsSeen(string vid, string pid)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key + @"\Seen"))
                    return k != null && k.GetValue(DevKey(vid, pid)) != null;
            }
            catch { return true; }   // on error do not nag with "new device"
        }

        public static void MarkSeen(string vid, string pid)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key + @"\Seen"))
                    k.SetValue(DevKey(vid, pid), 1, RegistryValueKind.DWord);
            }
            catch { }
        }

        public static bool AutoStart
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                        return k != null && k.GetValue(RunName) != null;
                }
                catch { return false; }
            }
            set
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                    {
                        if (value) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                        else k.DeleteValue(RunName, false);
                    }
                }
                catch { }
            }
        }
    }

    static class Elevation
    {
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr token, int infoClass, out int value, int len, out int ret);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        public static bool IsElevated
        {
            get
            {
                try
                {
                    using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                        return new System.Security.Principal.WindowsPrincipal(id)
                            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
                catch { return false; }
            }
        }

        // True for an administrator account whose UAC is set to "elevate without prompting": relaunching elevated is
        // then invisible. Used as the default of the setting so nobody gets a UAC prompt at every login unasked.
        public static bool CanElevateSilently()
        {
            try
            {
                IntPtr tok;
                if (!OpenProcessToken(GetCurrentProcess(), 0x8 /*TOKEN_QUERY*/, out tok)) return false;
                try
                {
                    int type, ret;   // TokenElevationType: 1 default, 2 full, 3 limited (admin account, not elevated)
                    if (!GetTokenInformation(tok, 18, out type, 4, out ret) || (type != 2 && type != 3)) return false;
                }
                finally { CloseHandle(tok); }
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"))
                {
                    if (k == null) return false;
                    object lua = k.GetValue("EnableLUA"), consent = k.GetValue("ConsentPromptBehaviorAdmin");
                    return lua != null && Convert.ToInt32(lua) == 1 && consent != null && Convert.ToInt32(consent) == 0;
                }
            }
            catch { return false; }
        }

        // Starts an elevated copy of this exe. False if that was refused (UAC declined, no rights, ...).
        public static bool Relaunch()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "--restarted");
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
                return true;
            }
            catch { return false; }
        }
    }

    static class Log
    {
        static readonly object Gate = new object();
        public static readonly string Path = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsbAnnouncer", "events.log");

        public static void Write(string line)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                    FileInfo fi = new FileInfo(Path);
                    if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                    File.AppendAllText(Path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch { }
        }

        // Drops every log line older than cutoff (continuation lines follow their timestamped line).
        public static void Prune(DateTime cutoff)
        {
            try
            {
                lock (Gate)
                {
                    if (!File.Exists(Path)) return;
                    string[] lines = File.ReadAllLines(Path, Encoding.UTF8);
                    List<string> keep = new List<string>(lines.Length);
                    bool keeping = true;
                    foreach (string l in lines)
                    {
                        DateTime t;
                        if (l.Length >= 19 && DateTime.TryParseExact(l.Substring(0, 19), "yyyy-MM-dd HH:mm:ss",
                            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t))
                            keeping = t >= cutoff;
                        if (keeping) keep.Add(l);
                    }
                    if (keep.Count != lines.Length) File.WriteAllLines(Path, keep.ToArray(), Encoding.UTF8);
                }
            }
            catch { }
        }

        public static void Clear()
        {
            try { lock (Gate) { if (File.Exists(Path)) File.Delete(Path); } }
            catch { }
        }

        // Adds "~storage~  " to the newest CONNECTED line of this device (volume mounted after the line was written).
        public static void AddStorage(Dev d)
        {
            try
            {
                lock (Gate)
                {
                    if (!File.Exists(Path) || d.StorageShort == null) return;
                    string[] lines = File.ReadAllLines(Path, Encoding.UTF8);
                    string tail = d.Name + "  [" + d.Id + "]";
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        if (lines[i].IndexOf("  CONNECTED ", StringComparison.Ordinal) < 0 || lines[i].IndexOf('~') >= 0) continue;
                        int p = lines[i].IndexOf("  " + tail, StringComparison.Ordinal);
                        if (p < 0) continue;
                        lines[i] = lines[i].Substring(0, p) + "  ~" + d.StorageShort + "~  " + lines[i].Substring(p + 2);
                        File.WriteAllLines(Path, lines, Encoding.UTF8);
                        return;
                    }
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // The toast
    // ------------------------------------------------------------------
    sealed class Toast : Form
    {
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        const int FadeInMs = 150, FadeOutMs = 200;
        const double MaxOpacity = 0.97;
        readonly int totalMs;

        readonly Notice notice;
        readonly float scale;
        readonly Color accent;
        readonly Stopwatch clock = new Stopwatch();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        double lastOpacity = -1;

        public Toast(Notice n, float scale, int seconds)
        {
            notice = n;
            this.scale = scale;
            totalMs = Math.Max(1, seconds) * 1000;
            accent = n.Kind == Kind.Connected ? Color.FromArgb(76, 194, 107) : Color.FromArgb(240, 98, 98);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(32, 33, 38);
            Size = new Size((int)(370 * scale), (int)((78 + 20 * InfoLines(n.Dev).Count) * scale));
            Opacity = 0;

            timer.Interval = 15;
            timer.Tick += delegate { Step(); };
        }

        // Extra detail lines under the VID/PID line: link speed, COM port, drive health.
        static List<KeyValuePair<string, Color>> InfoLines(Dev d)
        {
            List<KeyValuePair<string, Color>> l = new List<KeyValuePair<string, Color>>();
            if (d.Label != null) l.Add(new KeyValuePair<string, Color>("★ " + d.Label, Color.FromArgb(255, 214, 102)));
            if (d.IsNew) l.Add(new KeyValuePair<string, Color>("New device · first time seen", Color.FromArgb(240, 180, 60)));
            if (d.Volumes != null)
                foreach (string v in d.Volumes) l.Add(new KeyValuePair<string, Color>(v, Color.FromArgb(190, 196, 210)));
            if (d.Usb && d.Speed != null) l.Add(new KeyValuePair<string, Color>(d.Speed, Color.FromArgb(206, 209, 218)));
            if (d.Port != null)
                l.Add(new KeyValuePair<string, Color>("COM port  " + d.Port, Color.FromArgb(120, 190, 255)));
            if (d.Health != null)
            {
                Color c = d.Health.Level == 0 ? Color.FromArgb(76, 194, 107)
                    : (d.Health.Level == 1 ? Color.FromArgb(240, 180, 60) : Color.FromArgb(240, 98, 98));
                l.Add(new KeyValuePair<string, Color>("Drive health  " + d.Health.Percent + " %  ·  " + d.Health.Text
                    + (d.Health.Kind != null ? "  (" + d.Health.Kind + ")" : ""), c));
            }
            return l;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        public Dev Device { get { return notice.Dev; } }

        // The device got more info while the toast is up (e.g. a FAT32 volume mounted late): grow and repaint.
        public void Relayout()
        {
            Size = new Size((int)(370 * scale), (int)((78 + 20 * InfoLines(notice.Dev).Count) * scale));
            Invalidate();
        }

        public void Begin()
        {
            Show();
            // Make sure we are topmost without activating or moving anything.
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            clock.Restart();
            timer.Start();
        }

        public void Dismiss()
        {
            timer.Stop();
            if (!IsDisposed) Close();
        }

        void Step()
        {
            long ms = clock.ElapsedMilliseconds;
            double o;
            if (ms < FadeInMs) o = ms / (double)FadeInMs;
            else if (ms < totalMs - FadeOutMs) o = 1;
            else if (ms < totalMs) o = (totalMs - ms) / (double)FadeOutMs;
            else { Dismiss(); return; }

            o *= MaxOpacity;
            if (Math.Abs(o - lastOpacity) > 0.004) { lastOpacity = o; Opacity = o; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Rectangle r = ClientRectangle;
            Dev d = notice.Dev;
            bool on = notice.Kind == Kind.Connected;

            using (Pen border = new Pen(Color.FromArgb(72, 74, 82)))
                g.DrawRectangle(border, 0, 0, r.Width - 1, r.Height - 1);
            using (SolidBrush bar = new SolidBrush(accent))
                g.FillRectangle(bar, 0, 0, (int)(4 * scale), r.Height);

            // Round badge with + / - glyph
            int dia = (int)(36 * scale), ix = (int)(18 * scale), iy = (r.Height - dia) / 2;
            using (SolidBrush halo = new SolidBrush(Color.FromArgb(46, accent)))
                g.FillEllipse(halo, ix, iy, dia, dia);
            using (Pen glyph = new Pen(accent, 2.4f * scale))
            {
                glyph.StartCap = LineCap.Round; glyph.EndCap = LineCap.Round;
                float cx = ix + dia / 2f, cy = iy + dia / 2f, k = 7f * scale;
                g.DrawLine(glyph, cx - k, cy, cx + k, cy);
                if (on) g.DrawLine(glyph, cx, cy - k, cx, cy + k);
            }

            float tx = ix + dia + 14 * scale;
            float tw = r.Width - tx - 12 * scale;
            using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.Trimming = StringTrimming.EllipsisCharacter;

                string head = (d.Usb ? "USB device " : "Device ") + (on ? "connected" : "disconnected");
                using (Font f = new Font("Segoe UI", 8.25f, FontStyle.Bold))
                using (SolidBrush b = new SolidBrush(accent))
                    g.DrawString(head.ToUpperInvariant(), f, b, new RectangleF(tx, 9 * scale, tw, 16 * scale), sf);

                using (Font f = new Font("Segoe UI Semibold", 10.5f))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(244, 244, 246)))
                    g.DrawString(d.Name, f, b, new RectangleF(tx, 26 * scale, tw, 22 * scale), sf);

                string detail = d.Usb ? "VID " + d.Vid + "   PID " + d.Pid : d.Id;
                using (Font f = new Font("Consolas", 9f))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(160, 163, 172)))
                    g.DrawString(detail, f, b, new RectangleF(tx, 50 * scale, tw, 18 * scale), sf);

                List<KeyValuePair<string, Color>> info = InfoLines(d);
                using (Font f = new Font("Segoe UI", 9f))
                    for (int i = 0; i < info.Count; i++)
                        using (SolidBrush b = new SolidBrush(info[i].Value))
                            g.DrawString(info[i].Key, f, b, new RectangleF(tx, (70 + 20 * i) * scale, tw, 20 * scale), sf);
            }
        }
    }

    // Stacks live toasts next to the taskbar (newest closest to the anchor corner).
    sealed class ToastManager
    {
        const int MaxVisible = 4;
        readonly List<Toast> list = new List<Toast>();

        public static float Scale()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
        }

        public void Show(Notice n, int seconds)
        {
            if (seconds <= 0) return;   // 0 = popups disabled
            float s = Scale();
            while (list.Count >= MaxVisible)
            {
                Toast old = list[0];
                list.RemoveAt(0);
                old.Dismiss();
            }
            Toast t = new Toast(n, s, seconds);
            t.FormClosed += delegate { list.Remove(t); Arrange(); };
            list.Add(t);
            Arrange();
            t.Begin();
        }

        public void Update(Dev d)
        {
            bool any = false;
            foreach (Toast t in list)
                if (!t.IsDisposed && object.ReferenceEquals(t.Device, d)) { t.Relayout(); any = true; }
            if (any) Arrange();
        }

        void Arrange()
        {
            if (list.Count == 0) return;
            float s = Scale();
            Screen scr = Screen.PrimaryScreen;      // the screen that carries the taskbar in the usual setup
            Rectangle wa = scr.WorkingArea, b = scr.Bounds;
            bool taskbarLeft = wa.Left > b.Left;
            bool taskbarTop = wa.Top > b.Top;
            int margin = (int)(12 * s), gap = (int)(8 * s);

            int y = taskbarTop ? wa.Top + margin : wa.Bottom - margin;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                Toast t = list[i];
                int x = taskbarLeft ? wa.Left + margin : wa.Right - margin - t.Width;
                t.Location = new Point(x, taskbarTop ? y : y - t.Height);
                y = taskbarTop ? y + t.Height + gap : y - t.Height - gap;
            }
        }
    }

    // ------------------------------------------------------------------
    // Hidden top-level window that receives WM_DEVICECHANGE
    // ------------------------------------------------------------------
    sealed class Listener : Form
    {
        const int WM_DEVICECHANGE = 0x0219;
        static readonly Guid GuidUsbDevice = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, IntPtr filter, uint flags);

        [DllImport("user32.dll")]
        static extern bool UnregisterDeviceNotification(IntPtr handle);

        public event Action Changed;
        IntPtr reg = IntPtr.Zero;

        public Listener()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            Size = new Size(1, 1);
            IntPtr force = Handle;   // create the (never shown) top-level window now
        }

        protected override void SetVisibleCore(bool value) { base.SetVisibleCore(false); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Extra, explicit subscription for USB device interfaces. The generic
            // DBT_DEVNODES_CHANGED broadcast already reaches us; this is belt and braces.
            IntPtr buf = Marshal.AllocHGlobal(32);
            try
            {
                for (int i = 0; i < 32; i++) Marshal.WriteByte(buf, i, 0);
                Marshal.WriteInt32(buf, 0, 32);   // dbcc_size
                Marshal.WriteInt32(buf, 4, 5);    // DBT_DEVTYP_DEVICEINTERFACE
                Marshal.Copy(GuidUsbDevice.ToByteArray(), 0, new IntPtr(buf.ToInt64() + 12), 16);
                reg = RegisterDeviceNotificationW(Handle, buf, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (reg != IntPtr.Zero) { UnregisterDeviceNotification(reg); reg = IntPtr.Zero; }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DEVICECHANGE)
            {
                Action h = Changed;
                if (h != null) h();
            }
            base.WndProc(ref m);
        }
    }

    // ------------------------------------------------------------------
    // History window (double-click the tray icon)
    // ------------------------------------------------------------------
    sealed class Entry
    {
        public DateTime Time;
        public Kind Kind;
        public string Name, Vid, Pid, Speed, Port, Health, Storage;

        // Lines look like: "2026-11-24 13:55:18  CONNECTED     VID_0781 PID_5583  [USB 3.0 ...]  {COM3}  <97 % (Good)>  ~E:  exFAT  ·  1 GB of 8 GB used~  Name  [instance id]"
        // ({port}, <health> and ~storage~ are optional, as is the whole VID/PID part).
        static readonly Regex LineRx = new Regex(
            @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})  (CONNECTED|DISCONNECTED)\s+" +
            @"(?:VID_([0-9A-F]{4}) PID_([0-9A-F]{4})  (?:\[([^\]]*)\]  )?(?:\{([^}]*)\}  )?(?:<([^>]*)>  )?(?:~([^~]*)~  )?)?" +
            @"(.*?)  \[([^\]]*)\](?:  \(toast suppressed[^)]*\))?\s*$",
            RegexOptions.CultureInvariant);

        public static Entry Parse(string line)
        {
            Match m = LineRx.Match(line);
            if (!m.Success) return null;
            DateTime t;
            if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t)) return null;
            Entry e = new Entry();
            e.Time = t;
            e.Kind = m.Groups[2].Value == "CONNECTED" ? Kind.Connected : Kind.Disconnected;
            e.Vid = m.Groups[3].Success ? m.Groups[3].Value : "";
            e.Pid = m.Groups[4].Success ? m.Groups[4].Value : "";
            e.Speed = m.Groups[5].Success ? m.Groups[5].Value : "";
            e.Port = m.Groups[6].Success ? m.Groups[6].Value : "";
            e.Health = m.Groups[7].Success ? m.Groups[7].Value : "";
            e.Storage = m.Groups[8].Success ? m.Groups[8].Value : "";
            e.Name = m.Groups[9].Value;
            return e;
        }

        // Newest first, at most max entries, read from the event log.
        public static List<Entry> LoadFromLog(int max)
        {
            List<Entry> res = new List<Entry>();
            try
            {
                if (!File.Exists(Log.Path)) return res;
                string[] lines = File.ReadAllLines(Log.Path, Encoding.UTF8);   // UI thread only, same as Log.Write
                for (int i = lines.Length - 1; i >= 0 && res.Count < max; i--)
                {
                    Entry e = Parse(lines[i]);
                    if (e != null) res.Add(e);
                }
            }
            catch { }
            return res;
        }
    }

    sealed class HistoryForm : Form
    {
        public const int MaxEntries = 500;
        public event Action ClearRequested;

        readonly ListView lv = new ListView();
        readonly NumericUpDown secs = new NumericUpDown();
        readonly CheckBox autoStart = new CheckBox();
        readonly List<Entry> entries;
        readonly int fixedColumnsWidth;
        bool allowClose;

        public HistoryForm(List<Entry> entries, Icon icon, float s)
        {
            this.entries = entries;
            Text = "USB Announcer – History";
            if (icon != null) Icon = icon;
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(Math.Min((int)(1400 * s), Screen.PrimaryScreen.WorkingArea.Width - 60), (int)(470 * s));
            MinimumSize = new Size((int)(1000 * s), (int)(300 * s));

            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HideSelection = false;
            lv.MultiSelect = true;
            lv.Columns.Add("Time", (int)(140 * s));
            lv.Columns.Add("Event", (int)(95 * s));
            lv.Columns.Add("Device", (int)(300 * s));
            lv.Columns.Add("VID", (int)(55 * s));
            lv.Columns.Add("PID", (int)(55 * s));
            lv.Columns.Add("USB speed", (int)(200 * s));
            lv.Columns.Add("COM port", (int)(70 * s));
            lv.Columns.Add("Drive health", (int)(105 * s));
            lv.Columns.Add("Storage (used)", (int)(250 * s));
            lv.Columns.Add("Label", (int)(110 * s));
            fixedColumnsWidth = lv.Columns[0].Width + lv.Columns[1].Width + lv.Columns[3].Width
                + lv.Columns[4].Width + lv.Columns[5].Width + lv.Columns[6].Width + lv.Columns[7].Width
                + lv.Columns[8].Width + lv.Columns[9].Width;
            lv.Resize += delegate { FitDeviceColumn(); };

            FlowLayoutPanel bar = new FlowLayoutPanel();
            bar.Dock = DockStyle.Bottom;
            bar.AutoSize = true;
            bar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            bar.WrapContents = false;
            bar.FlowDirection = FlowDirection.LeftToRight;
            bar.Padding = new Padding((int)(10 * s), (int)(8 * s), (int)(10 * s), (int)(8 * s));

            Label l1 = new Label();
            l1.Text = "Show each notification for";
            l1.AutoSize = true;
            l1.Margin = new Padding(0, (int)(5 * s), (int)(6 * s), 0);

            secs.Minimum = 0;
            secs.Maximum = 60;
            secs.Width = (int)(56 * s);
            secs.Value = Settings.ToastSeconds;
            secs.Margin = new Padding(0, (int)(2 * s), (int)(6 * s), 0);
            secs.ValueChanged += delegate { Settings.ToastSeconds = (int)secs.Value; };

            Label l2 = new Label();
            l2.Text = "seconds   (0 = no popups)";
            l2.AutoSize = true;
            l2.Margin = new Padding(0, (int)(5 * s), (int)(30 * s), 0);

            autoStart.Text = "Start with Windows";
            autoStart.AutoSize = true;
            autoStart.Checked = Settings.AutoStart;
            autoStart.Margin = new Padding(0, (int)(3 * s), (int)(30 * s), 0);
            autoStart.CheckedChanged += delegate { Settings.AutoStart = autoStart.Checked; };

            Button clear = new Button();
            clear.Text = "Clear history";
            clear.AutoSize = true;
            clear.Margin = new Padding(0, 0, 0, 0);
            clear.Click += delegate
            {
                if (MessageBox.Show(this, "Delete the whole connect/disconnect history (and the event log file)?",
                    "Clear history", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                Action h = ClearRequested;
                if (h != null) h();
            };

            Button name = new Button();
            name.Text = "Name selected device…";
            name.AutoSize = true;
            name.Enabled = false;
            name.Margin = new Padding(0, 0, (int)(12 * s), 0);
            lv.SelectedIndexChanged += delegate
            {
                Entry sel = lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as Entry : null;
                name.Enabled = sel != null && sel.Vid.Length > 0;
            };
            name.Click += delegate
            {
                Entry sel = lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as Entry : null;
                if (sel == null || sel.Vid.Length == 0) return;
                string cur = Settings.GetLabel(sel.Vid, sel.Pid) ?? "";
                string txt = Prompt(this, "Name device",
                    "Name for VID " + sel.Vid + " / PID " + sel.Pid + "  (" + sel.Name + ")\r\nApplies to every device with this VID/PID. Leave empty to remove the name.", cur);
                if (txt == null) return;
                Settings.SetLabel(sel.Vid, sel.Pid, txt);
                Reload();
            };

            bar.Controls.Add(l1);
            bar.Controls.Add(secs);
            bar.Controls.Add(l2);
            bar.Controls.Add(autoStart);
            bar.Controls.Add(name);
            bar.Controls.Add(clear);

            Controls.Add(lv);
            Controls.Add(bar);
            Reload();
        }

        // Minimal input box; returns null when cancelled.
        static string Prompt(IWin32Window owner, string title, string message, string initial)
        {
            using (Form f = new Form())
            {
                f.Text = title;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.Font = new Font("Segoe UI", 9f);
                f.ClientSize = new Size(440, 130);
                Label l = new Label(); l.Text = message; l.SetBounds(12, 10, 416, 46);
                TextBox t = new TextBox(); t.Text = initial; t.MaxLength = 60; t.SetBounds(12, 62, 416, 24);
                Button ok = new Button(); ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.SetBounds(268, 96, 75, 26);
                Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(353, 96, 75, 26);
                f.Controls.Add(l); f.Controls.Add(t); f.Controls.Add(ok); f.Controls.Add(cancel);
                f.AcceptButton = ok; f.CancelButton = cancel;
                return f.ShowDialog(owner) == DialogResult.OK ? t.Text : null;
            }
        }

        void FitDeviceColumn()
        {
            int w = lv.ClientSize.Width - fixedColumnsWidth;
            if (w > 120) lv.Columns[2].Width = w;
        }

        static ListViewItem MakeItem(Entry e)
        {
            ListViewItem it = new ListViewItem(new string[] {
                e.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                e.Kind == Kind.Connected ? "Connected" : "Disconnected",
                e.Name, e.Vid, e.Pid, e.Speed, e.Port, e.Health, e.Storage,
                Settings.GetLabel(e.Vid, e.Pid) ?? "" });
            it.Tag = e;
            it.ForeColor = e.Kind == Kind.Connected ? Color.FromArgb(0, 130, 60) : Color.FromArgb(190, 45, 45);
            return it;
        }

        public void Reload()
        {
            lv.BeginUpdate();
            lv.Items.Clear();
            foreach (Entry e in entries) lv.Items.Add(MakeItem(e));
            lv.EndUpdate();
            FitDeviceColumn();
        }

        public void AddTop(Entry e)
        {
            lv.Items.Insert(0, MakeItem(e));
            while (lv.Items.Count > MaxEntries) lv.Items.RemoveAt(lv.Items.Count - 1);
        }

        public void RefreshSeconds()
        {
            secs.Value = Settings.ToastSeconds;
            autoStart.Checked = Settings.AutoStart;
        }

        // The X button only hides the window; the app really closes it on exit.
        public void CloseForReal() { allowClose = true; Close(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }
    }

    // ------------------------------------------------------------------
    // Application context (tray icon + logic)
    // ------------------------------------------------------------------
    sealed class App : ApplicationContext
    {
        [DllImport("shell32.dll")]
        static extern int SHQueryUserNotificationState(out int state);

        readonly NotifyIcon tray;
        readonly Listener listener;
        readonly System.Windows.Forms.Timer debounce;
        readonly ToastManager toasts = new ToastManager();
        const int HistoryHours = 24;           // entries older than this are removed automatically
        readonly System.Windows.Forms.Timer prune;
        readonly Icon icon;
        readonly List<Entry> history;          // newest first
        HistoryForm historyForm;
        Dictionary<string, Dev> known;
        long quietUntilTicks;   // UTC ticks; resume-from-sleep re-enumeration is not announced

        public App()
        {
            known = Cfg.Snapshot(Settings.IncludeOther);
            if (known != null) EnrichSilently(known.Values);
            Log.Prune(DateTime.Now.AddHours(-HistoryHours));
            history = Entry.LoadFromLog(HistoryForm.MaxEntries);
            icon = MakeIcon();

            prune = new System.Windows.Forms.Timer();
            prune.Interval = 5 * 60 * 1000;
            prune.Tick += delegate { PruneOld(); };
            prune.Start();

            debounce = new System.Windows.Forms.Timer();
            debounce.Interval = 500;
            debounce.Tick += delegate { OnTick(); };

            listener = new Listener();
            listener.Changed += delegate { if (!debounce.Enabled) debounce.Start(); };

            tray = new NotifyIcon();
            tray.Icon = icon;
            tray.Text = "USB Announcer";
            tray.ContextMenuStrip = BuildMenu();
            tray.DoubleClick += delegate { ShowHistory(); };
            tray.Visible = true;

            SystemEvents.PowerModeChanged += OnPower;
            Log.Write("started (" + (known == null ? "?" : known.Count.ToString()) + " devices tracked)");
        }

        // -- change detection ------------------------------------------------
        void OnTick()
        {
            debounce.Stop();
            Dictionary<string, Dev> cur = Cfg.Snapshot(Settings.IncludeOther, known);
            if (cur == null) return;                 // transient failure: keep old baseline

            long q = Interlocked.Read(ref quietUntilTicks);
            long now = DateTime.UtcNow.Ticks;
            if (known == null) { known = cur; EnrichSilently(cur.Values); return; }
            if (now < q)
            {
                // Just resumed from sleep: adopt state silently, re-check right after the quiet window.
                known = cur;
                EnrichSilently(cur.Values);
                debounce.Interval = Math.Max(100, (int)((q - now) / TimeSpan.TicksPerMillisecond) + 300);
                debounce.Start();
                return;
            }
            debounce.Interval = 500;

            List<Dev> removed = new List<Dev>(), added = new List<Dev>();
            foreach (KeyValuePair<string, Dev> kv in known)
                if (!cur.ContainsKey(kv.Key)) removed.Add(kv.Value);
            foreach (KeyValuePair<string, Dev> kv in cur)
                if (!known.ContainsKey(kv.Key)) added.Add(kv.Value);
            known = cur;

            foreach (Dev d in removed)
            {
                if (pending.Remove(d.Id)) Emit(Kind.Connected, d);   // unplugged before it was announced: keep the order
                Emit(Kind.Disconnected, d);
            }
            foreach (Dev d in added)
            {
                if (d.Usb) AnnounceWhenReady(d);
                else Emit(Kind.Connected, d);
            }
        }

        // A freshly plugged USB device gets its COM port / disk a moment after the device node appears. Wait (max
        // SettleMaxMs) until its driver stack has settled, look up port + drive health on a worker thread, then announce.
        const int SettleMaxMs = 4000;
        readonly Dictionary<string, Dev> pending = new Dictionary<string, Dev>(StringComparer.OrdinalIgnoreCase);

        void AnnounceWhenReady(Dev d)
        {
            d.EnrichStarted = true;
            pending[d.Id] = d;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    int waited = 0, last = -1;
                    while (waited < SettleMaxMs)
                    {
                        int count;
                        bool ok = Cfg.Settled(d.Id, out count);
                        if (ok && count == last) break;          // settled twice in a row with an unchanged tree
                        last = ok ? count : -1;
                        Thread.Sleep(250); waited += 250;
                    }
                    Cfg.Enrich(d, true);
                }
                catch { }
                try { listener.BeginInvoke(new Action(delegate { Announce(d); })); }
                catch { }
            });
        }

        void Announce(Dev d)
        {
            Dev cur;
            if (!pending.TryGetValue(d.Id, out cur) || !object.ReferenceEquals(cur, d)) return;   // gone / replugged meanwhile
            pending.Remove(d.Id);
            if (d.Usb && !Settings.IsSeen(d.Vid, d.Pid)) { d.IsNew = true; Settings.MarkSeen(d.Vid, d.Pid); }
            Emit(Kind.Connected, d);
            WatchForVolumes(d);
        }

        // A disk without a mounted volume yet (FAT32 sticks can mount many seconds later): keep looking for up to
        // 30 s, then fill in the size on the live toast, the history entry and the log line.
        void WatchForVolumes(Dev d)
        {
            if (d.Volumes != null || d.DiskNumbers == null || d.DiskNumbers.Count == 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> vols = null;
                try
                {
                    for (int i = 0; i < 60 && vols == null; i++)
                    {
                        Thread.Sleep(500);
                        if (!Cfg.Exists(d.Id)) return;
                        List<string> v = Cfg.VolumesOfDisks(d.DiskNumbers);
                        if (v.Count > 0) vols = v;
                    }
                }
                catch { }
                if (vols == null) return;
                try { listener.BeginInvoke(new Action(delegate { VolumesArrived(d, vols); })); }
                catch { }
            });
        }

        void VolumesArrived(Dev d, List<string> vols)
        {
            d.Volumes = vols;
            toasts.Update(d);
            if (d.ConnectEntry != null)
            {
                d.ConnectEntry.Storage = d.StorageShort ?? "";
                if (historyForm != null && !historyForm.IsDisposed) historyForm.Reload();
            }
            Log.AddStorage(d);
        }

        // Devices that are already present (startup, resume from sleep): fill in port / health without announcing,
        // so their later disconnect toast has the details too.
        void EnrichSilently(IEnumerable<Dev> devs)
        {
            List<Dev> todo = new List<Dev>();
            foreach (Dev d in devs)
                if (d.Usb && !d.EnrichStarted)
                {
                    d.EnrichStarted = true;
                    todo.Add(d);
                    if (!Settings.IsSeen(d.Vid, d.Pid)) Settings.MarkSeen(d.Vid, d.Pid);   // already present: not "new"
                }
            if (todo.Count == 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (Dev d in todo) { try { Cfg.Enrich(d, false); } catch { } }
            });
        }

        void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
                Interlocked.Exchange(ref quietUntilTicks, DateTime.UtcNow.AddSeconds(8).Ticks);
        }

        static bool FullscreenOrLocked()
        {
            int st;
            if (SHQueryUserNotificationState(out st) != 0) return false;
            // 1 not present (locked/screensaver), 2 busy (fullscreen app), 3 D3D fullscreen, 4 presentation mode
            return st >= 1 && st <= 4;
        }

        void Emit(Kind kind, Dev d)
        {
            if (d.Usb) d.Label = Settings.GetLabel(d.Vid, d.Pid);
            string line = (kind == Kind.Connected ? "CONNECTED     " : "DISCONNECTED  ")
                + (d.Usb ? "VID_" + d.Vid + " PID_" + d.Pid + "  " + (d.Speed != null ? "[" + d.Speed + "]  " : "")
                    + (d.Port != null ? "{" + d.Port + "}  " : "") + (d.Health != null ? "<" + d.HealthShort + ">  " : "")
                    + (d.StorageShort != null ? "~" + d.StorageShort + "~  " : "") : "")
                + d.Name + "  [" + d.Id + "]";

            bool suppressed = Settings.SuppressFullscreen && FullscreenOrLocked();
            Log.Write(line + (suppressed ? "  (toast suppressed: fullscreen/locked)" : ""));

            Entry e = new Entry();
            e.Time = DateTime.Now; e.Kind = kind; e.Name = d.Name;
            e.Vid = d.Vid ?? ""; e.Pid = d.Pid ?? ""; e.Speed = d.Speed ?? "";
            e.Port = d.Port ?? ""; e.Health = d.HealthShort ?? ""; e.Storage = d.StorageShort ?? "";
            if (kind == Kind.Connected) d.ConnectEntry = e;
            history.Insert(0, e);
            while (history.Count > HistoryForm.MaxEntries) history.RemoveAt(history.Count - 1);
            if (historyForm != null && !historyForm.IsDisposed) historyForm.AddTop(e);

            int secs = Settings.ToastSeconds;
            if (suppressed || secs <= 0) return;   // history/log still record it
            Notice n = new Notice();
            n.Kind = kind; n.Dev = d;
            toasts.Show(n, secs);
        }

        // Removes history/log entries older than HistoryHours (runs every 5 minutes and when the window opens).
        void PruneOld()
        {
            DateTime cutoff = DateTime.Now.AddHours(-HistoryHours);
            int removed = 0;
            while (history.Count > 0 && history[history.Count - 1].Time < cutoff)
            {
                history.RemoveAt(history.Count - 1);
                removed++;
            }
            Log.Prune(cutoff);
            if (removed > 0 && historyForm != null && !historyForm.IsDisposed) historyForm.Reload();
        }

        void ShowHistory()
        {
            PruneOld();
            if (historyForm == null || historyForm.IsDisposed)
            {
                historyForm = new HistoryForm(history, icon, ToastManager.Scale());
                historyForm.ClearRequested += delegate
                {
                    history.Clear();
                    Log.Clear();
                    historyForm.Reload();
                };
            }
            else historyForm.RefreshSeconds();

            if (!historyForm.Visible) historyForm.Show();
            if (historyForm.WindowState == FormWindowState.Minimized) historyForm.WindowState = FormWindowState.Normal;
            historyForm.Activate();
        }

        // -- tray ------------------------------------------------------------
        ContextMenuStrip BuildMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();

            ToolStripMenuItem hist = new ToolStripMenuItem("History and settings…");
            hist.Font = new Font(hist.Font, FontStyle.Bold);   // the double-click default
            hist.Click += delegate { ShowHistory(); };
            menu.Items.Add(hist);
            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem fs = new ToolStripMenuItem("Hide during fullscreen apps");
            fs.CheckOnClick = true; fs.Checked = Settings.SuppressFullscreen;
            fs.Click += delegate { Settings.SuppressFullscreen = fs.Checked; };
            menu.Items.Add(fs);

            ToolStripMenuItem other = new ToolStripMenuItem("Also non-USB removable devices");
            other.CheckOnClick = true; other.Checked = Settings.IncludeOther;
            other.Click += delegate
            {
                Settings.IncludeOther = other.Checked;
                known = Cfg.Snapshot(other.Checked, known);   // re-baseline silently
            };
            menu.Items.Add(other);

            ToolStripMenuItem auto = new ToolStripMenuItem("Start with Windows");
            auto.CheckOnClick = true; auto.Checked = Settings.AutoStart;
            auto.Click += delegate { Settings.AutoStart = auto.Checked; };
            menu.Items.Add(auto);
            menu.Opening += delegate { auto.Checked = Settings.AutoStart; };   // may have been changed in the settings window

            // SATA SSD/HDD health (SMART) needs administrator rights; NVMe health, volumes and everything else do not.
            // Opt-in: on start the app tries to relaunch itself elevated; if that fails or is declined it just keeps
            // running unelevated (no SATA health).
            ToolStripMenuItem elev = new ToolStripMenuItem("Run as administrator (SATA drive health)");
            elev.CheckOnClick = true; elev.Checked = Settings.ElevateForSmart;
            elev.ToolTipText = "Needed to read SMART of SATA SSDs/HDDs. Applies at the next start; if administrator rights "
                + "are refused the app keeps running without SATA health.";
            elev.Click += delegate
            {
                Settings.ElevateForSmart = elev.Checked;
                if (elev.Checked && !Elevation.IsElevated)
                {
                    if (Elevation.Relaunch()) ExitThread();
                    else { Settings.ElevateForSmart = false; elev.Checked = false; }   // declined / not possible: fall back
                }
            };
            menu.Items.Add(elev);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open event log", null, delegate
            {
                try
                {
                    if (!File.Exists(Log.Path)) Log.Write("log opened");
                    Process.Start(new ProcessStartInfo(Log.Path) { UseShellExecute = true });
                }
                catch { }
            });
            menu.Items.Add("Exit", null, delegate { ExitThread(); });
            return menu;
        }

        static Icon MakeIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (SolidBrush bg = new SolidBrush(Color.FromArgb(0, 120, 215))) g.FillEllipse(bg, 0, 0, 31, 31);
                    using (SolidBrush w = new SolidBrush(Color.White))
                    {
                        g.FillRectangle(w, 9, 6, 14, 11);
                        g.FillRectangle(w, 14, 17, 4, 9);
                    }
                    using (SolidBrush dark = new SolidBrush(Color.FromArgb(0, 90, 170)))
                    {
                        g.FillRectangle(dark, 12, 8, 2, 4);
                        g.FillRectangle(dark, 18, 8, 2, 4);
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        protected override void ExitThreadCore()
        {
            SystemEvents.PowerModeChanged -= OnPower;
            tray.Visible = false;
            tray.Dispose();
            debounce.Dispose();
            prune.Dispose();
            listener.Close();
            if (historyForm != null && !historyForm.IsDisposed) historyForm.CloseForReal();
            Log.Write("stopped");
            base.ExitThreadCore();
        }
    }

    // ------------------------------------------------------------------
    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int pid);

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--list") return List();
            if (args.Length > 1 && args[0] == "--render") return Render(args[1]);
            if (args.Length > 0 && args[0] == "--demo") return Demo();
            if (args.Length > 0 && args[0] == "--smart") return Smart(args.Length > 1 ? args[1] : null);

            // "--restarted": launched by the previous instance (elevation switch); wait until it has released the mutex.
            bool restarted = args.Length > 0 && args[0] == "--restarted";
            bool created = false;
            System.Threading.Mutex mutex = null;
            for (int i = 0; i < 25; i++)
            {
                mutex = new System.Threading.Mutex(true, @"Local\UsbAnnouncer.Singleton", out created);
                if (created || !restarted) break;
                mutex.Dispose();
                Thread.Sleep(200);
            }
            using (mutex)
            {
                if (!created) return 0;

                // Optional elevation for SATA SMART. The mutex stays held until we exit; the elevated copy waits for it.
                // Any failure (UAC declined, no admin rights, ...) simply means we carry on unelevated.
                if (!restarted && Settings.ElevateForSmart && !Elevation.IsElevated && Elevation.Relaunch()) return 0;

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log.Write("ERROR " + e.Exception); };
                Application.Run(new App());
            }
            return 0;
        }

        // Debug helper: print what the enumerator sees.
        static int List()
        {
            AttachConsole(-1);
            Dictionary<string, Dev> snap = Cfg.Snapshot(true);
            if (snap == null) { Console.WriteLine("enumeration failed"); return 1; }
            foreach (Dev d in snap.Values)
            {
                if (d.Usb) Cfg.Enrich(d, false);
                Console.WriteLine((d.Usb ? "USB   VID " + d.Vid + " PID " + d.Pid : "OTHER              ") + "  " + (d.Speed ?? "speed ?") + "  |  " + d.Name + "   " + d.Id
                    + (d.Diag != null && d.Diag.Length > 0 ? "\r\n        " + d.Diag : "")
                    + (d.Port != null ? "\r\n        COM port: " + d.Port : "")
                    + (d.StorageShort != null ? "\r\n        Storage: " + d.StorageShort : "")
                    + (d.Health != null ? "\r\n        Health: " + d.HealthShort + (d.Health.Kind != null ? " " + d.Health.Kind : "") : "")
                    + (d.HealthDiag != null && d.HealthDiag.Length > 0 ? "\r\n        smart: " + d.HealthDiag : ""));
            }
            return 0;
        }

        // Debug helper: SMART health of every physical drive (\\.\PhysicalDriveN).
        // Optional 2nd argument: write the report to that file (needed when started elevated, no console to attach to).
        static int Smart(string outFile)
        {
            AttachConsole(-1);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("admin=" + System.Security.Principal.WindowsIdentity.GetCurrent().Owner);
            for (int i = 0; i < 16; i++)
            {
                string path = @"\\.\PhysicalDrive" + i, diag = "";
                DriveHealth h = Cfg.ReadHealth(path, ref diag);
                sb.AppendLine(path + "  " + (h == null ? "no SMART health" : h.Percent + " % " + h.Text + " " + h.Kind) + "   " + diag);
                List<string> vols = Cfg.VolumesOfDisks(new List<int>(new int[] { i }));
                if (vols.Count > 0) sb.AppendLine("      volumes: " + string.Join(" | ", vols.ToArray()));
            }
            Console.Write(sb.ToString());
            if (outFile != null) File.WriteAllText(outFile, sb.ToString());
            return 0;
        }

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

        static string Describe(IntPtr h)
        {
            StringBuilder t = new StringBuilder(128), c = new StringBuilder(128);
            GetWindowText(h, t, 128); GetClassName(h, c, 128);
            string isToast = "";
            foreach (Form f in Application.OpenForms) if (f.Handle == h) isToast = " <== THE TOAST";
            return h + " class=" + c + " title='" + t + "'" + isToast;
        }

        // Self-test: shows real toasts and reports whether the foreground window changed.
        static int Demo()
        {
            AttachConsole(-1);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            ToastManager tm = new ToastManager();
            IntPtr before = IntPtr.Zero;
            System.Windows.Forms.Timer t1 = new System.Windows.Forms.Timer();
            t1.Interval = 1000;
            t1.Tick += delegate
            {
                t1.Stop();
                before = GetForegroundWindow();
                Dev d = new Dev();
                d.Id = @"USB\VID_1234&PID_ABCD\DEMO"; d.Name = "Demo USB Device"; d.Vid = "1234"; d.Pid = "ABCD";
                Notice a = new Notice(); a.Kind = Kind.Connected; a.Dev = d;
                tm.Show(a, 3);
                Console.WriteLine("toast shown; foreground before: " + Describe(before));
            };
            System.Windows.Forms.Timer t2 = new System.Windows.Forms.Timer();
            t2.Interval = 2000;
            t2.Tick += delegate
            {
                t2.Stop();
                IntPtr now = GetForegroundWindow();
                int open = Application.OpenForms.Count;
                Console.WriteLine("1s after show: foreground " + Describe(now) + "  unchanged=" + (now == before) + " openToastForms=" + open);
            };
            System.Windows.Forms.Timer t3 = new System.Windows.Forms.Timer();
            t3.Interval = 4600;
            t3.Tick += delegate
            {
                t3.Stop();
                IntPtr now = GetForegroundWindow();
                Console.WriteLine("after expiry: foreground " + Describe(now) + "  unchanged=" + (now == before) + " openToastForms=" + Application.OpenForms.Count);
                Application.ExitThread();
            };
            t1.Start(); t2.Start(); t3.Start();
            Application.Run();
            return 0;
        }

        // Debug helper: render sample toasts to a PNG (no window is ever shown).
        static int Render(string path)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            float s = ToastManager.Scale();
            Dev d = new Dev();
            d.Id = @"USB\VID_046D&PID_C52B\X"; d.Name = "USB Receiver (Logitech Unifying)"; d.Vid = "046D"; d.Pid = "C52B";
            d.Speed = "USB 3.0 (3.2 Gen 1) · 5 Gbps  (supports 10 Gbps)";
            d.Port = "COM5";
            d.Label = "Radio dongle";
            d.Volumes = new List<string>(new string[] { "E:  exFAT  ·  120 GB of 954 GB used" });
            d.Health = DriveHealth.Make(92, 0, "SSD");
            Notice a = new Notice(); a.Kind = Kind.Connected; a.Dev = d;
            Notice b = new Notice(); b.Kind = Kind.Disconnected; b.Dev = d;
            using (Toast ta = new Toast(a, s, 3))
            using (Toast tb = new Toast(b, s, 3))
            {
                IntPtr h1 = ta.Handle, h2 = tb.Handle;
                int w = ta.Width, h = ta.Height, pad = 16;
                using (Bitmap canvas = new Bitmap(w + pad * 2, h * 2 + pad * 3))
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    g.Clear(Color.FromArgb(70, 100, 150));
                    using (Bitmap x = new Bitmap(w, h)) { ta.DrawToBitmap(x, new Rectangle(0, 0, w, h)); g.DrawImage(x, pad, pad); }
                    using (Bitmap y = new Bitmap(w, h)) { tb.DrawToBitmap(y, new Rectangle(0, 0, w, h)); g.DrawImage(y, pad, h + pad * 2); }
                    canvas.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
            }

            // History window with real entries from the log
            List<Entry> sample = Entry.LoadFromLog(30);
            using (HistoryForm hf = new HistoryForm(sample, null, s))
            {
                hf.Show();
                for (int i = 0; i < 20; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(30); }
                using (Bitmap bmp = new Bitmap(hf.Width, hf.Height))
                {
                    hf.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    bmp.Save(path.Replace(".png", ".history.png"), System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            return 0;
        }
    }
}
