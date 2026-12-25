// CasePower - shows the real power draw (Shelly plug) on the display of the DeepCool CH690 Digital case.
//   CasePower key          for the Stream Deck: running -> stop, plug known -> start, plug unknown -> test value for 20 s
//   CasePower run          start (stays running without a window)      CasePower stop   stop it
//   CasePower find         search the home network for the plug and remember it in CasePower.ini
//   CasePower test 432 20  show 432 W for 20 seconds
//   CasePower status FILE  write the current state to FILE
// It only READS from the plug (Switch.GetStatus). It never switches it: the PC hangs on it.
// Display fields: power = plug (the whole PC); temperature, usage and fan speed = graphics card, from the NVIDIA driver.
// In Quiet mode (the power plan made by "DeckTool mode") the display stays dark and the plug is not asked.
// The DeepCool app writes to the same display (also "off", once a second), which makes it flicker. So this program opens
// the display for itself alone. That works only while the app does not have it open: start this first, or restart the app.
// Byte layout: public table for the CH series (2nd gen) of the deepcool-digital-linux project.
// Build: C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /out:CasePower.exe CasePower.cs
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

static class CasePower {
    [StructLayout(LayoutKind.Sequential)] struct Iface { public int Size; public Guid G; public int Flags; public IntPtr R; }
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, string e, IntPtr h, int flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref Iface o);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref Iface i, IntPtr o, int n, out int need, IntPtr z);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateFile(string p, uint access, uint share, IntPtr sec, uint mode, uint flags, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(IntPtr h, byte[] b, int n, out int written, IntPtr o);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr h, string text, string title, uint type);

    static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string Ini = Path.Combine(Dir, "CasePower.ini");
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const string StopName = "CasePower.Stop", RunName = "CasePower.Running";
    static IntPtr display = IntPtr.Zero; static bool alone;

    // ---- Quiet mode: the active Windows power plan decides; the number is also in DeckTool.cs and CoolDeck.cs
    static readonly Guid QuietPlan = new Guid("6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b01");
    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr plan);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
    static bool Quiet() { IntPtr p; if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return false; Guid g = (Guid)Marshal.PtrToStructure(p, typeof(Guid)); LocalFree(p); return g == QuietPlan; }

    // ---- settings
    static string Get(string key, string fallback) {
        if (File.Exists(Ini)) foreach (string l in File.ReadAllLines(Ini)) { string[] p = l.Split(new[] { '=' }, 2); if (p.Length == 2 && p[0].Trim() == key && p[1].Trim() != "") return p[1].Trim(); }
        return fallback;
    }
    static void Remember(string ip) { File.WriteAllText(Ini, "plug=" + ip + "\r\npsu_watts=" + Get("psu_watts", "850") + "\r\n"); }

    // ---- display
    static string DisplayPath() {
        Guid g; HidD_GetHidGuid(out g); IntPtr s = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, 0x12);
        try {
            for (int i = 0; ; i++) {
                Iface d = new Iface(); d.Size = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInterfaces(s, IntPtr.Zero, ref g, i, ref d)) return null;
                int n; SetupDiGetDeviceInterfaceDetail(s, ref d, IntPtr.Zero, 0, out n, IntPtr.Zero);
                IntPtr b = Marshal.AllocHGlobal(n); Marshal.WriteInt32(b, 8);
                bool ok = SetupDiGetDeviceInterfaceDetail(s, ref d, b, n, out n, IntPtr.Zero); string p = ok ? Marshal.PtrToStringUni(IntPtr.Add(b, 4)) : ""; Marshal.FreeHGlobal(b);
                if (p.IndexOf("vid_3633&pid_001b", StringComparison.OrdinalIgnoreCase) >= 0) return p;
            }
        } finally { SetupDiDestroyDeviceInfoList(s); }
    }
    static void Put(byte[] b, int at, double v) { int n = (int)Math.Round(Math.Max(0, Math.Min(65535, v))); b[at] = (byte)(n >> 8); b[at + 1] = (byte)n; }
    // Alone if possible, otherwise shared with the app; while shared it tries again before every write.
    static bool Open() {
        if (display != IntPtr.Zero) { if (alone) return true; CloseHandle(display); display = IntPtr.Zero; }
        string p = DisplayPath(); if (p == null) return false;
        IntPtr h = CreateFile(p, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero); alone = h != (IntPtr)(-1);
        if (!alone) h = CreateFile(p, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == (IntPtr)(-1)) return false;
        display = h; return true;
    }
    static string Access() {
        string p = DisplayPath(); if (p == null) return "no display";
        IntPtr h = CreateFile(p, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); if (h == (IntPtr)(-1)) return "one program has it for itself (error " + Marshal.GetLastWin32Error() + ")";
        CloseHandle(h); return "shared or free";
    }
    // ---- graphics card
    [StructLayout(LayoutKind.Sequential)] struct Use { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] struct FanRpm { public uint Version, Fan, Speed; }
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr d);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr d, int sensor, out uint c);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr d, out Use u);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetNumFans(IntPtr d, out uint n);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeedRPM(IntPtr d, ref FanRpm r);
    static IntPtr card = IntPtr.Zero;
    // Zeros if the driver does not answer (for example while it is being updated); asked anew every time until it does.
    static void Card(out double temp, out double load, out double rpm) {
        temp = load = rpm = 0;
        try {
            if (card == IntPtr.Zero && (nvmlInit_v2() != 0 || nvmlDeviceGetHandleByIndex_v2(0, out card) != 0)) { card = IntPtr.Zero; return; }
            uint c, n; Use u; if (nvmlDeviceGetTemperature(card, 0, out c) != 0) { card = IntPtr.Zero; return; } temp = c;
            if (nvmlDeviceGetUtilizationRates(card, out u) == 0) load = u.Gpu;
            if (nvmlDeviceGetNumFans(card, out n) == 0) for (uint i = 0; i < n; i++) { FanRpm r = new FanRpm(); r.Version = 12 | 1 << 24; r.Fan = i; if (nvmlDeviceGetFanSpeedRPM(card, ref r) == 0) rpm = Math.Max(rpm, r.Speed); }
        } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
    }
    static bool Show(double watts) {
        double temp, load, rpm; Card(out temp, out load, out rpm);
        if (!Open()) return false;
        byte[] b = new byte[64];
        b[0] = 16; b[1] = 104; b[2] = 1; b[3] = 6; b[4] = 35; b[5] = 1; b[6] = 5;   // 5 = PSU: temperature, power, load, fan
        Put(b, 28, watts); Put(b, 35, watts); Put(b, 37, rpm);
        byte[] t = BitConverter.GetBytes((float)temp); Array.Reverse(t); Array.Copy(t, 0, b, 30, 4);
        b[34] = (byte)Math.Max(0, Math.Min(100, load));
        return Write(b);
    }
    // No page chosen and no values: nothing is lit.
    static bool Dark() { if (!Open()) return false; byte[] b = new byte[64]; b[0] = 16; b[1] = 104; b[2] = 1; b[3] = 6; b[4] = 35; b[5] = 1; return Write(b); }
    static bool Write(byte[] b) {
        int sum = 0; for (int i = 1; i <= 39; i++) sum += b[i]; b[40] = (byte)sum; b[41] = 22;
        int w; if (WriteFile(display, b, b.Length, out w, IntPtr.Zero)) return true;
        CloseHandle(display); display = IntPtr.Zero; return false;   // unplugged or asleep: opened again next time
    }

    // ---- plug (read only)
    static string Http(string url, int ms) {
        HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url); r.Timeout = ms; r.ReadWriteTimeout = ms; r.Proxy = null;
        using (WebResponse a = r.GetResponse()) using (StreamReader s = new StreamReader(a.GetResponseStream())) return s.ReadToEnd();
    }
    static bool Read(string ip, out double watts, out double temp) {
        watts = temp = 0;
        try {
            string j = Http("http://" + ip + "/rpc/Switch.GetStatus?id=0", 2500);
            Match w = Regex.Match(j, "\"apower\"\\s*:\\s*(-?[0-9.]+)"), t = Regex.Match(j, "\"tC\"\\s*:\\s*(-?[0-9.]+)");
            if (!w.Success) return false;
            watts = Math.Abs(double.Parse(w.Groups[1].Value, Inv)); if (t.Success) temp = double.Parse(t.Groups[1].Value, Inv); return true;
        } catch { return false; }
    }
    static string Find() {
        var hits = new List<string>(); var jobs = new List<Task>();
        foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces()) {
            IPInterfaceProperties p = n.GetIPProperties(); if (n.OperationalStatus != OperationalStatus.Up || p.GatewayAddresses.Count == 0) continue;
            foreach (UnicastIPAddressInformation u in p.UnicastAddresses) {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                string net = Regex.Replace(u.Address.ToString(), "[0-9]+$", "");
                for (int i = 1; i < 255; i++) { string ip = net + i; jobs.Add(Task.Factory.StartNew(delegate {
                    try { using (TcpClient c = new TcpClient()) { if (!c.ConnectAsync(ip, 80).Wait(1500)) return; }
                        if (Regex.IsMatch(Http("http://" + ip + "/shelly", 2500), "\"gen\"\\s*:\\s*[2-9]")) { double w, t; if (Read(ip, out w, out t)) lock (hits) hits.Add(ip); }
                    } catch { } }, TaskCreationOptions.LongRunning)); }
            }
        }
        Task.WaitAll(jobs.ToArray(), 20000);
        lock (hits) return hits.Count == 1 ? hits[0] : null;   // several plugs: write the right address into CasePower.ini by hand
    }
    static bool Running() { EventWaitHandle e; if (!EventWaitHandle.TryOpenExisting(RunName, out e)) return false; e.Close(); return true; }

    static void Loop() {
        bool first, own;
        using (EventWaitHandle run = new EventWaitHandle(false, EventResetMode.ManualReset, RunName, out first))
        using (EventWaitHandle stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName, out own)) {
            if (!first) return; stop.Reset(); Open();   // first of all, before the DeepCool app gets there
            string ip = Get("plug", null); int missed = 0; DateTime search = DateTime.MinValue; double watts = 0;
            do {
                double w, t;
                if (Quiet()) { Dark(); missed = 0; continue; }
                if (ip != null && Read(ip, out w, out t)) { missed = 0; watts = w; } else missed++;
                if (missed >= 10) watts = 0;
                Show(watts);
                if (missed >= 10) {
                    if (DateTime.Now - search > TimeSpan.FromMinutes(5)) { search = DateTime.Now; string f = Find(); if (f != null) { ip = f; Remember(f); } }
                }
            } while (!stop.WaitOne(1000));
        }
    }
    static void Test(double watts, double seconds) { DateTime end = DateTime.Now.AddSeconds(seconds); bool ok = false; while (DateTime.Now < end) { ok |= Show(watts); Thread.Sleep(200); } if (!ok) throw new Exception("The case display was not found."); }

    [STAThread]
    static int Main(string[] a) {
        ThreadPool.SetMinThreads(64, 64); string cmd = a.Length == 0 ? "" : a[0].ToLowerInvariant();
        try {
            switch (cmd) {
                case "run": Loop(); break;
                case "stop": Stop(); break;
                case "key": if (Running()) Stop(); else if (Get("plug", null) != null) Loop(); else { string k = Find(); if (k != null) { Remember(k); Loop(); } else Test(432, 20); } break;
                case "find": { string f = Find(); if (f == null) throw new Exception("No plug (or more than one) found in the home network."); Remember(f); break; }
                case "test": Test(a.Length > 1 ? double.Parse(a[1], Inv) : 432, a.Length > 2 ? double.Parse(a[2], Inv) : 20); break;
                case "status": { double w = 0, t = 0, gt, gl, gr; Card(out gt, out gl, out gr); string ip = Get("plug", null); bool ok = ip != null && Read(ip, out w, out t);
                    File.WriteAllText(a[1], "display found: " + (DisplayPath() != null) + "\r\naccess: " + Access() + "\r\nrunning: " + Running() + "\r\nplug: " + (ip ?? "not known yet") + "\r\nanswers: " + ok + (ok ? "\r\npower: " + w.ToString(Inv) + " W, plug temperature: " + t.ToString(Inv) + " C" : "") + "\r\ngraphics card: " + gt.ToString(Inv) + " C, " + gl.ToString(Inv) + " %, fan " + gr.ToString(Inv) + " rpm\r\n"); break; }
                default: throw new Exception("Unknown command. See the top of CasePower.cs.");
            }
            return 0;
        } catch (Exception e) {
            if (cmd == "status" && a.Length > 1) File.WriteAllText(a[1], "ERROR " + e.Message); else MessageBoxW(IntPtr.Zero, e.Message, "Case display", 0x40030);
            return 1;
        }
    }
    static void Stop() { EventWaitHandle e; if (EventWaitHandle.TryOpenExisting(StopName, out e)) { e.Set(); e.Close(); } }
}
