// CoolDeck - our own app for the DeepCool devices in this PC, in place of the DeepCool app.
//   CoolDeck               open the window (starts the background part if needed)
//   CoolDeck run           background only, with a tray icon (this is what starts with Windows)
//   CoolDeck early         the cooling alone, without window and icon, until someone signs in (class Early). A Windows task starts it with the PC, see autostart.ps1
//   CoolDeck send COMMAND  tell the running CoolDeck: light fixed R G B | light breathing R G B | light rainbow | screen on | screen off | screen reset | alarm | alarm test | state | show | quit
//   CoolDeck selftest      checks that send nothing to any device      CoolDeck preview FILE.png   the cooler screen as a picture, alarm-preview FILE.png pump   the alarm
//
// Devices
//   Linker (USB 3633:002D): pump, radiator fans, case fans (on its outputs EXFAN_1 and EXFAN_2) and the light of the case fans, all in one 64-byte message, once a second.
//   The radiator fans follow the processor, the case fans the hotter of processor and graphics card.
//   Cooler screen (USB 3633:0027, WinUSB): 480 x 480 JPEG pictures.
//   Case display (USB 3633:001B): done by CasePower.exe, only switched on and off here.
//   Mainboard logo (ASUS ROG STRIX B850-F GAMING WIFI7 NEO, USB 0B05:1CD2): follows the light of the case fans. Messages: OpenRGB merge request 3726.
//   Mouse dock (MCHOSE MagDock, USB 3837:1012): only goes dark in Quiet mode and gets its own light back afterwards (class Dock).
//   Only the board's own light, not its fan headers. Nothing is stored in the board. ASUS Armoury Crate must not run at the same time.
// Message formats: github.com/Foresko/spartacus-control-center (MIT / GPL v3), the Linker's compared with what the DeepCool app really sends.
// Temperatures: DeepCool's own Windows service "JZFS Sensor Bridge Service" (pipe jzfs_sensor_bridge_v3). It runs without the DeepCool app, but it
// belongs to it: do not uninstall the DeepCool app. Message: "DCS2", 2, kind (1 = question), 0, 0, length, number, CRC-32, then JSON {"op":"..."}.
//
// Modes: the active Windows power plan decides (class Mode). Quiet = slower pump and fans; light, mainboard logo, mouse dock and cooler
// screen dark. Performance = pump at 100 %, the usual fan curve: a stronger one was louder and not faster (measured on 2026-12-25).
// Settings in CoolDeck.ini, all optional: quiet_fans, case_fans and quiet_case_fans (like fans: temperature:percent), quiet_pump, pump_slow, pump_shutdown.
//
// Alarm (class Alarm): pump standing still for 8 seconds, no answer from the Linker for 30, processor at 90 °C or more for 30 while it uses less than 120 W, radiator or case fans standing
// still for 20, or pump below pump_slow rpm for 60. Then there is a message from Windows, a sound every minute until the window is opened, a red cooler screen
// (also in Quiet mode or when it is switched off) and a warning on the Stream Deck, whose plugin asks for it ("send alarm"). The last three are smaller faults:
// once the window has been opened they only show there, until CoolDeck starts again. "send alarm test" shows an alarm for 10 seconds.
// With the pump standing still all fans go to 100 %. If then nobody opens the window for 5 minutes, the PC is shut down (pump_shutdown, in minutes, 0 = never).
// Fans count only once they have turned (fans_seen and case_fans_seen in CoolDeck.ini): delete the line if you take them out.
// Log (class Log): one line a minute and every change of state in %LOCALAPPDATA%\CoolDeck\log, one file a day, kept for 90 days.
//
// Safety: nothing is sent while the DeepCool app runs. The pump never goes below PumpMin. Without a fresh temperature, or from HotAt on, pump and all fans
// go to 100 %. Without a graphics card temperature the case fans run at 50 % or more. On quitting pump, radiator and case fans stay at 100, 85 and 60 %. If the program crashes, or its cooling loop
// says nothing for 30 seconds, its watcher (the "run" process) starts it again.
// Build: C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /out:CoolDeck.exe CoolDeck.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Media;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Config {
    static readonly string FileName = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CoolDeck.ini");
    static readonly Dictionary<string, string> all = new Dictionary<string, string>();
    // The file can be locked for a moment, for example by a backup or a virus scanner
    public static void Load() {
        for (int again = 0; ; again++) try {
            lock (all) { all.Clear(); if (File.Exists(FileName)) foreach (string l in File.ReadAllLines(FileName)) { int i = l.IndexOf('='); if (i > 0) all[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim(); } } return;
        } catch (IOException) { if (again == 10) throw; Thread.Sleep(200); }
    }
    public static string Get(string key, string fallback) { lock (all) { string v; return all.TryGetValue(key, out v) && v != "" ? v : fallback; } }
    public static int Int(string key, int fallback, int min, int max) { int n; return int.TryParse(Get(key, ""), out n) ? Math.Max(min, Math.Min(max, n)) : fallback; }
    public static void Set(string key, string value) {
        lock (all) { all[key] = value; var s = new StringBuilder(); foreach (var p in all) s.AppendLine(p.Key + "=" + p.Value); File.WriteAllText(FileName + ".new", s.ToString()); if (File.Exists(FileName)) File.Replace(FileName + ".new", FileName, null); else File.Move(FileName + ".new", FileName); }
    }
}

// Quiet and Performance are two Windows power plans of our own, made by "DeckTool mode". Whichever plan is active decides here as well, so nothing has to be
// told or remembered, and it is right after a restart too. The same two numbers are in DeckTool.cs and CasePower.cs.
static class Mode {
    static readonly Guid QuietPlan = new Guid("6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b01"), FastPlan = new Guid("6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b02");
    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr plan); [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
    public static volatile string Now = "normal"; public static bool Quiet { get { return Now == "quiet"; } } public static bool Fast { get { return Now == "performance"; } }
    public static void Look() {
        IntPtr p; if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return; Guid g = (Guid)Marshal.PtrToStructure(p, typeof(Guid)); LocalFree(p);
        string now = g == QuietPlan ? "quiet" : g == FastPlan ? "performance" : "normal"; if (now != Now) { Now = now; Board.News.Set(); Dock.News.Set(); }
    }
}

static class Usb {
    [StructLayout(LayoutKind.Sequential)] struct Iface { public int Size; public Guid G; public int Flags; public IntPtr R; }
    [DllImport("hid.dll")] public static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_SetOutputReport(IntPtr h, byte[] b, int n);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, string e, IntPtr h, int flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref Iface o);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref Iface i, IntPtr o, int n, out int need, IntPtr z);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr CreateFile(string p, uint access, uint share, IntPtr sec, uint mode, uint flags, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool ReadFile(IntPtr h, byte[] b, int n, out int got, IntPtr o);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool WriteFile(IntPtr h, byte[] b, int n, out int written, IntPtr o);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h); [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CancelIoEx(IntPtr h, IntPtr o);
    [DllImport("winusb.dll", SetLastError = true)] public static extern bool WinUsb_Initialize(IntPtr device, out IntPtr usb);
    [DllImport("winusb.dll")] public static extern bool WinUsb_Free(IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)] public static extern bool WinUsb_WritePipe(IntPtr usb, byte pipe, byte[] b, int n, out int written, IntPtr o);
    [DllImport("winusb.dll")] public static extern bool WinUsb_SetPipePolicy(IntPtr usb, byte pipe, int policy, int size, ref int value);
    [StructLayout(LayoutKind.Sequential)] public struct Pipe { public int Type; public byte Id; public ushort Packet; public byte Interval; }
    [DllImport("winusb.dll", SetLastError = true)] public static extern bool WinUsb_QueryPipe(IntPtr usb, byte setting, byte index, out Pipe p);
    [DllImport("winusb.dll", SetLastError = true)] public static extern bool WinUsb_ReadPipe(IntPtr usb, byte pipe, byte[] b, int n, out int got, IntPtr o);
    [DllImport("winusb.dll", SetLastError = true)] public static extern bool WinUsb_ResetPipe(IntPtr usb, byte pipe);
    public static readonly IntPtr Bad = (IntPtr)(-1);
    public static string Find(Guid g, string ids) {
        IntPtr s = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, 0x12);
        try {
            for (int i = 0; ; i++) {
                Iface d = new Iface(); d.Size = Marshal.SizeOf(d); if (!SetupDiEnumDeviceInterfaces(s, IntPtr.Zero, ref g, i, ref d)) return null;
                int n; SetupDiGetDeviceInterfaceDetail(s, ref d, IntPtr.Zero, 0, out n, IntPtr.Zero); IntPtr b = Marshal.AllocHGlobal(n); Marshal.WriteInt32(b, 8);
                string p = SetupDiGetDeviceInterfaceDetail(s, ref d, b, n, out n, IntPtr.Zero) ? Marshal.PtrToStringUni(IntPtr.Add(b, 4)) : ""; Marshal.FreeHGlobal(b);
                if (p.IndexOf(ids, StringComparison.OrdinalIgnoreCase) >= 0) return p;
            }
        } finally { SetupDiDestroyDeviceInfoList(s); }
    }
    // Goes through all running programs, which is the most expensive thing done every second. So only the cooling loop asks, and the cooler screen uses its last answer.
    public static volatile bool DeepCool;
    public static bool DeepCoolRuns() { Process[] l = Process.GetProcessesByName("DeepCool"); foreach (Process p in l) p.Dispose(); return DeepCool = l.Length > 0; }
}

static class Sensors {
    public static double Cpu, CpuLoad, CpuPower, Gpu, GpuLoad, Ram;
    static long stamp; static readonly Stopwatch age = Stopwatch.StartNew(); static volatile bool any;
    // The service goes on answering with its last values when its own reading fails, so what counts is that the time of the reading moves on.
    public static bool Fresh { get { return any && age.ElapsedMilliseconds < 6000; } }
    static uint Crc(byte[] b) { uint c = 0xFFFFFFFF; foreach (byte x in b) { c ^= x; for (int i = 0; i < 8; i++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320 : c >> 1; } return ~c; }
    static void Fill(Stream s, byte[] b) { int at = 0; while (at < b.Length) { var t = s.ReadAsync(b, at, b.Length - at); if (!t.Wait(3000)) throw new IOException("The sensor service does not answer."); if (t.Result == 0) throw new IOException("The sensor service hung up."); at += t.Result; } }
    public static string Ask(Stream s, uint number, string op) {
        byte[] p = Encoding.UTF8.GetBytes("{\"op\":\"" + op + "\"}"), m = new byte[20 + p.Length];
        Encoding.ASCII.GetBytes("DCS2").CopyTo(m, 0); m[4] = 2; m[5] = 1; BitConverter.GetBytes(p.Length).CopyTo(m, 8); BitConverter.GetBytes(number).CopyTo(m, 12); BitConverter.GetBytes(Crc(p)).CopyTo(m, 16); p.CopyTo(m, 20);
        s.Write(m, 0, m.Length); byte[] h = new byte[20]; Fill(s, h); int n = BitConverter.ToInt32(h, 8); if (Encoding.ASCII.GetString(h, 0, 4) != "DCS2" || n < 0 || n > 1 << 20) throw new IOException("unexpected answer");
        byte[] b = new byte[n]; Fill(s, b); if (Crc(b) != BitConverter.ToUInt32(h, 16)) throw new IOException("damaged answer"); return Encoding.UTF8.GetString(b);
    }
    static bool Value(string json, string name, out double v) { v = 0; Match m = Regex.Match(json, "\"" + name + "\"\\s*:\\s*[\\[{].*?\"Value\"\\s*:\\s*(-?[0-9.]+(?:[eE][-+]?[0-9]+)?)"); return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v); }
    public static bool Read(string json) {
        double c, cl, cp, g, gl, r; Match t = Regex.Match(json, "\"collectedAtMs\"\\s*:\\s*([0-9]+)"); if (!t.Success || !Value(json, "CPU Temperature", out c) || c <= 0 || c > 125) return false;
        Value(json, "CPU Usage", out cl); Value(json, "Gpu temperature", out g); Value(json, "Gpu usage", out gl); Value(json, "CPU Power", out cp); Value(json, "Memory Load", out r);
        long now = long.Parse(t.Groups[1].Value); if (now != stamp) { stamp = now; age.Restart(); any = true; }
        Cpu = c; CpuLoad = cl; Gpu = g; GpuLoad = gl; CpuPower = cp; Ram = r; Remember(c, cl, cp, r); return true;
    }
    // the last minute of processor temperature, processor load, processor power, memory in use
    static readonly List<double>[] past = { new List<double>(), new List<double>(), new List<double>(), new List<double>() };
    public static void Remember(params double[] v) { lock (past) for (int i = 0; i < 4; i++) { past[i].Add(v[i]); if (past[i].Count > 60) past[i].RemoveAt(0); } }
    public static double[] Past(int which) { lock (past) return past[which].ToArray(); }
    public static NamedPipeClientStream Connect() { var p = new NamedPipeClientStream(".", "jzfs_sensor_bridge_v3", PipeDirection.InOut, PipeOptions.Asynchronous); try { p.Connect(2000); return p; } catch { p.Dispose(); throw; } }
    public static void Loop() {
        for (;;) {
            try { using (var p = Connect()) for (uint n = 1; ; n++) { Read(Ask(p, n, "GET_SENSOR_SNAPSHOT")); Thread.Sleep(1000); } }
            catch (Exception) { Thread.Sleep(1500); }
        }
    }
}

// What is wrong with the cooling, if anything: "pump", "cooler" (the Linker does not answer), "hot", "fans" (the radiator's stand still), "slow" (the pump
// turns too slowly), "case" (the case fans stand still), "test" or nothing. The most serious one counts.
static class Alarm {
    static readonly string[] Names = { "pump", "cooler", "hot", "fans", "slow", "case" }; static readonly int[] Seconds = { 8, 30, 30, 20, 60, 20 }; const int PumpStands = 500, FanStands = 250, TooHot = 90, HeavyLoad = 120;     // rpm, rpm, °C, W
    // Hot only counts below HeavyLoad. At full load this processor may reach 95 °C, where it slows itself down: measured at 156 W with a healthy cooler and everything at 100 %.
    // Below 120 W no minute was above 82 °C on average (25 to 30 December 2026). So 90 °C there for 30 seconds means that the heat does not get away, for example because the cooler sits loose.
    // Here the pump turns at 2800 rpm at 60 %, the slowest it is ever told to, and at 3300 at 100 %.
    public static int PumpSlow = 2000;
    static readonly double[] since = { -1, -1, -1, -1, -1, -1 }; static double last, turns = -1; static readonly Stopwatch clock = Stopwatch.StartNew(); static long testEnd; static volatile string found = "";
    // Milliseconds since the start. Not the time of day: that can jump, and a pump that stops at that moment has to be noticed all the same.
    public static long Ticks { get { return clock.ElapsedMilliseconds; } }
    public static string Now { get { return found != "" ? found : Ticks < Interlocked.Read(ref testEnd) ? "test" : ""; } }
    // A smaller fault the user has seen in the window is not reported again: a dead case fan can wait for days, and the Stream Deck has to be usable until then.
    static volatile string known = ""; static bool Small(string what) { return what == "fans" || what == "slow" || what == "case"; }
    public static void Seen() { string f = found; if (Small(f) && !known.Contains(f)) known += f + " "; }
    public static bool On { get { return Now != ""; } }
    // What still has to be reported: on the cooler screen, the Stream Deck and by sound. The window shows Now.
    public static string Loud { get { string n = Now; return n != "" && known.Contains(n) ? "" : n; } }
    // Once a second. ours: the DeepCool app is not in control; answers: the Linker has reported its speeds within the last seconds. A fault has to last, so a restart or waking up does not count.
    // fans, cases: rpm, or -1 = there are none. watts: what the processor uses, 0 = not known: then the temperature alone decides.
    public static string Judge(double now, bool ours, bool answers, int rpm, bool fresh, double cpu, int fans = -1, int cases = -1, double watts = 0) {
        if (now - last > 20) for (int i = 0; i < since.Length; i++) since[i] = -1; last = now;      // the PC has slept in between
        bool heard = ours && answers; bool[] bad = { heard && rpm < PumpStands, ours && !answers, fresh && cpu >= TooHot && watts < HeavyLoad, heard && fans >= 0 && fans < FanStands, heard && rpm < PumpSlow, heard && cases >= 0 && cases < FanStands }; string worst = "";
        if (bad[0] || !heard) turns = -1; else if (turns < 0) turns = now;      // a pump that starts and stops counts as standing still until it has turned for 5 seconds without a break
        for (int i = since.Length - 1; i >= 0; i--) { if (!bad[i]) { if (i > 0 || turns < 0 || now - turns >= 5) since[i] = -1; } else if (since[i] < 0) since[i] = now; if (since[i] >= 0 && now - since[i] >= Seconds[i]) worst = Names[i]; }
        return worst;
    }
    // Fans that have never turned are not there. Once they have, it is kept, so that a fan that is dead from the start is noticed as well.
    static readonly string[] SeenKeys = { "fans_seen", "case_fans_seen" }; static readonly bool[] there = new bool[2];
    static int Fan(int i, bool answers, int rpm) {
        if (!there[i]) { if (Config.Get(SeenKeys[i], "") == "yes") there[i] = true; else if (answers && rpm >= 2 * FanStands) { there[i] = true; try { Config.Set(SeenKeys[i], "yes"); } catch (Exception) { } } }
        return there[i] ? rpm : -1;
    }
    // PumpWeak: it has stood still or been slow once, so it stays at 100 % until CoolDeck starts again. Otherwise a pump that only fails at low speed would stop over and over.
    // FansWeak: the same for the radiator fans, with at least 60 %.
    public static volatile bool PumpWeak, FansWeak;
    public static void Look(bool ours, bool answers) {
        string was = found; found = Judge(Ticks / 1000.0, ours, answers, Linker.PumpRpm, Sensors.Fresh, Sensors.Cpu, Fan(0, answers, Linker.FanRpm), Fan(1, answers, Linker.CaseRpm), Sensors.CpuPower);
        if (found == "pump" || found == "slow") PumpWeak = true; if (found == "fans") FansWeak = true; if (found != was) Log.Note(found == "" ? "alarm over" : "ALARM: " + Text(found));
    }
    public static void Test() { Interlocked.Exchange(ref testEnd, Ticks + 10000); }
    // The pump stands still and nobody reacts: "go" = shut the PC down now, "stay" = call that off again. Asked once a second. It happens once for every alarm:
    // whoever stops it by Cancel on the Stream Deck wants to stay. answered: the window has been opened since the alarm began.
    static double alone = -1, asked, went; static bool gone, leaving;
    public static string Leave(double now, string what, bool answered, int minutes) {
        if (now - asked > 20) alone = -1; asked = now; if (leaving && now - went > 90) leaving = false;      // slept in between; stopped by someone else
        if (what != "pump" || answered) { alone = -1; if (what != "pump") gone = false; if (!leaving) return ""; leaving = false; return "stay"; }
        if (alone < 0) alone = now; if (gone || minutes <= 0 || now - alone < minutes * 60) return ""; gone = leaving = true; went = now; return "go";
    }
    public static int Minutes { get { return Config.Int("pump_shutdown", 5, 0, 60); } }
    public static string Text(string what) {
        return what == "pump" ? "The pump is not turning. All fans run at 100 %. Save your work and shut the PC down." + (Minutes > 0 ? " If nobody opens this window, that happens by itself after " + Minutes + " minutes." : "")
            : what == "cooler" ? "The cooler has not answered for 30 seconds. CoolDeck can't control pump and fans." : what == "hot" ? "The processor is at " + Math.Round(Sensors.Cpu) + " °C" + (Sensors.CpuPower > 0 ? " and only uses " + Math.Round(Sensors.CpuPower) + " W" : "") + (Linker.InControl ? ", although pump and fans run at 100 %." : ".") + " Check that the cooler sits firmly on it."
            : what == "fans" ? "The radiator fans are not turning. Check whether something blocks them, and their cable." : what == "slow" ? "The pump turns too slowly: " + Linker.PumpRpm + " rpm. It is set to 100 % until CoolDeck starts again."
            : what == "case" ? "The case fans are not turning. Check whether something blocks them, and the cable of the fan hub." : what == "test" ? "This is a test. Nothing is wrong." : "";
    }
    public static string[] Short(string what) { return what == "pump" ? new[] { "PUMP", "STOPPED" } : what == "cooler" ? new[] { "COOLER", "NO ANSWER" } : what == "hot" ? new[] { "CPU", "TOO HOT" } : what == "fans" ? new[] { "FANS", "STOPPED" } : what == "slow" ? new[] { "PUMP", "TOO SLOW" } : what == "case" ? new[] { "CASE", "FANS STOP" } : new[] { "ALARM", "TEST" }; }
    public static void Sound() {
        const int rate = 48000, len = rate / 5; int[] notes = { 880, 660, 880, 660, 880, 660 }; var s = new MemoryStream(); var w = new BinaryWriter(s); int bytes = notes.Length * len * 2;
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + bytes); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(bytes);
        foreach (int hz in notes) for (int i = 0; i < len; i++) w.Write((short)(9000 * Math.Sin(2 * Math.PI * hz * i / rate) * Math.Min(1.0, Math.Min(i, len - i) / 480.0)));
        s.Position = 0; try { using (var p = new SoundPlayer(s)) p.PlaySync(); } catch (Exception) { }      // no sound device: the rest of the alarm still shows
    }
}

// One line a minute with averages and extremes, and a line of its own for every change of state. Semicolons, so that a German Excel opens it by a double click.
static class Log {
    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"CoolDeck\log");
    public const string Head = "time;mode;cpu °C;cpu max °C;gpu max °C;cpu W;pump %;pump rpm;pump min rpm;radiator fans %;radiator fans rpm;case fans %;case fans rpm;note"; const int Days = 90; static readonly object gate = new object();
    static readonly Queue<KeyValuePair<DateTime, string>> waiting = new Queue<KeyValuePair<DateTime, string>>(); static volatile bool looping;
    // Lines wait here and are written by the loop, so a slow disk never holds up the cooling. While the file can't be written, for example because it is open in Excel, up to 2000 lines are kept.
    static void Write(string line) { lock (waiting) { waiting.Enqueue(new KeyValuePair<DateTime, string>(DateTime.Now, line)); if (waiting.Count > 2000) waiting.Dequeue(); } if (!looping) Flush(); }
    static void Flush() {
        lock (gate) for (;;) {
            KeyValuePair<DateTime, string> l; lock (waiting) { if (waiting.Count == 0) return; l = waiting.Peek(); }
            try {
                string file = Path.Combine(Folder, l.Key.ToString("yyyy-MM-dd") + ".csv"); bool fresh = !File.Exists(file); if (fresh) { Directory.CreateDirectory(Folder); Tidy(); }
                using (var w = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(fresh))) { if (fresh) w.WriteLine(Head); w.WriteLine(l.Key.ToString("HH:mm:ss") + ";" + l.Value); }
            } catch (Exception) { return; }      // next time
            lock (waiting) if (waiting.Count > 0 && waiting.Peek().Value == l.Value) waiting.Dequeue();
        }
    }
    static void Tidy() { foreach (string x in Directory.GetFiles(Folder, "????-??-??.csv")) try { if (File.GetLastWriteTime(x) < DateTime.Now.AddDays(-Days)) File.Delete(x); } catch (Exception) { } }
    public static void Note(string text) { Write(Mode.Now + new string(';', 12) + text.Replace(';', ',')); }
    public static void End() { looping = false; Flush(); }
    static int n; static double cpu, watts, pump, fans, cases, cpuMax, gpuMax, pumpMin;
    public static void Add(double c, double g, double w, int p, int f, int k) { if (n++ == 0) { cpu = watts = pump = fans = cases = cpuMax = gpuMax = 0; pumpMin = p; } cpu += c; watts += w; pump += p; fans += f; cases += k; cpuMax = Math.Max(cpuMax, c); gpuMax = Math.Max(gpuMax, g); pumpMin = Math.Min(pumpMin, p); }
    public static string Line(string mode, int pumpDuty, int fanDuty, int caseDuty) {
        if (n == 0) return null; Func<double, string> r = v => Math.Round(v).ToString(CultureInfo.InvariantCulture);
        string l = string.Join(";", new[] { mode, r(cpu / n), r(cpuMax), r(gpuMax), r(watts / n), r(pumpDuty), r(pump / n), r(pumpMin), r(fanDuty), r(fans / n), r(caseDuty), r(cases / n), "" }); n = 0; return l;
    }
    public static void Loop() {
        string state = ""; int minute = DateTime.Now.Minute; looping = true;
        for (;;) {
            try {
            if (Sensors.Fresh && Linker.InControl) Add(Sensors.Cpu, Sensors.Gpu, Sensors.CpuPower, Linker.PumpRpm, Linker.FanRpm, Linker.CaseRpm);
            string now = Linker.State; if (now != state) { state = now; Note(now); }
            if (DateTime.Now.Minute != minute) { minute = DateTime.Now.Minute; string l = Line(Mode.Now, Linker.PumpDuty, Linker.FanDuty, Linker.CaseDuty); if (l != null) Write(l); }
            Flush(); } catch (Exception) { }
            Thread.Sleep(1000);
        }
    }
}

static class Linker {
    public const int PumpMin = 60, HotAt = 85;
    public const string UsualCurve = "30:40 45:50 54:71 60:85 68:100";      // what the DeepCool app did on this PC on 2026-12-23
    // Quiet: slow until it gets warm, still 100 % at 84 °C.
    public const string UsualQuiet = "30:20 62:20 72:40 80:75 84:100"; static readonly byte[] Black = new byte[3];
    // Case fans at the hotter of processor and graphics card. Measured here on 2026-12-25: 20 % = 640 rpm, 30 % = 860, 40 % = 1055, 55 % = 1325, 75 % = 1690, 100 % = 2120.
    // Usual: up to 70 °C about as fast as the BIOS ran them before.
    public const string UsualCase = "30:20 45:28 60:40 70:50 80:75 85:100", UsualQuietCase = "30:20 60:20 70:35 80:65 85:100"; public static List<Point> CaseCurve = new List<Point>(), QuietCaseCurve = new List<Point>();
    public static int CaseDuty, CaseRpm; static double caseLevel = -1;
    public static int QuietPump = PumpMin; public static List<Point> QuietCurve = new List<Point>();
    public static readonly object Gate = new object();
    public static string Effect = "rainbow"; public static byte[] Color = { 0, 60, 255 };
    public static int Pump = 100; public static List<Point> Curve = new List<Point>();
    public static int PumpDuty, FanDuty, PumpRpm, FanRpm; public static string State = "starting"; public static readonly AutoResetEvent News = new AutoResetEvent(false);
    static double level = -1; static IntPtr write = Usb.Bad; static Thread listener; static string path; static volatile bool ending; static long heard = -5000, sent = -5000, cancelled; static readonly object Sending = new object(); static IntPtr hearing = Usb.Bad;
    static bool Answers { get { return Alarm.Ticks - Interlocked.Read(ref heard) < 5000; } }
    static bool Works { get { return Answers && Alarm.Ticks - Interlocked.Read(ref sent) < 5000; } }      // it reports its speeds, and it takes ours
    // The four curves by number, for the window: radiator fans, the same in Quiet mode, case fans, the same in Quiet mode.
    public static readonly string[] CurveKeys = { "fans", "quiet_fans", "case_fans", "quiet_case_fans" }, UsualCurves = { UsualCurve, UsualQuiet, UsualCase, UsualQuietCase };
    public static List<Point> GetCurve(int i) { lock (Gate) return i == 0 ? Curve : i == 1 ? QuietCurve : i == 2 ? CaseCurve : QuietCaseCurve; }
    public static void SetCurve(int i, List<Point> c) { lock (Gate) { if (i == 0) Curve = c; else if (i == 1) QuietCurve = c; else if (i == 2) CaseCurve = c; else QuietCaseCurve = c; } }
    public static string CurveText(int i) { var s = new List<string>(); foreach (Point p in GetCurve(i)) s.Add(p.X + ":" + p.Y); return string.Join(" ", s.ToArray()); }
    // The button "Usual curve": goes to the usual curve, and from there back to your own one, which is kept as mine.
    public static string OtherCurve(string now, string usual, ref string mine) { if (now != usual) { mine = now; return usual; } return mine != "" ? mine : usual; }

    public static List<Point> ParseCurve(string s, string usual = UsualCurve) {
        var l = new List<Point>(); foreach (string p in s.Split((char)32)) { string[] x = p.Split(':'); int t, d; if (x.Length == 2 && int.TryParse(x[0], out t) && int.TryParse(x[1], out d) && t >= 20 && t <= 100 && d >= 20 && d <= 100 && (l.Count == 0 || (t > l[l.Count - 1].X && d >= l[l.Count - 1].Y))) l.Add(new Point(t, d)); }
        return l.Count >= 2 ? l : (s == usual ? l : ParseCurve(usual, usual));
    }
    public static void Load() { Load(Config.Get("light", "rainbow 0 60 255")); }
    public static void Load(string light) {
        string[] w = light.Split((char)32); byte r, g, b;
        if (w.Length == 4 && Array.IndexOf(new[] { "fixed", "breathing", "rainbow" }, w[0]) >= 0 && byte.TryParse(w[1], out r) && byte.TryParse(w[2], out g) && byte.TryParse(w[3], out b)) { Effect = w[0]; Color = new[] { r, g, b }; }
        Pump = Config.Int("pump", 100, PumpMin, 100); Alarm.PumpSlow = Config.Int("pump_slow", 2000, 0, 5000); Curve = ParseCurve(Config.Get("fans", UsualCurve));
        QuietPump = Config.Int("quiet_pump", PumpMin, PumpMin, 100); QuietCurve = ParseCurve(Config.Get("quiet_fans", UsualQuiet)); CaseCurve = ParseCurve(Config.Get("case_fans", UsualCase), UsualCase); QuietCaseCurve = ParseCurve(Config.Get("quiet_case_fans", UsualQuietCase), UsualQuietCase);
    }
    public static double At(List<Point> c, double t) {
        if (t <= c[0].X) return c[0].Y;
        for (int i = 1; i < c.Count; i++) if (t <= c[i].X) return c[i - 1].Y + (t - c[i - 1].X) * (c[i].Y - c[i - 1].Y) / (c[i].X - c[i - 1].X);
        return c[c.Count - 1].Y;
    }
    // Up quickly, down slowly, so the fans do not follow every short peak.
    public static void Decide(bool fresh, double cpu, out int pump, out int fans) {
        List<Point> c; lock (Gate) { c = Mode.Quiet ? QuietCurve : Curve; pump = Math.Max(PumpMin, Mode.Quiet ? QuietPump : Mode.Fast ? 100 : Pump); }
        if (!fresh || cpu >= HotAt) { level = 100; pump = fans = 100; return; }
        double want = At(c, cpu); level = level < 0 ? want : level + (want - level) * (want > level ? 0.3 : 0.12); fans = (int)Math.Round(Math.Max(20, Math.Min(100, level)));
    }
    public static int DecideCase(bool fresh, double cpu, double gpu) {
        if (!fresh || cpu >= HotAt || gpu >= HotAt) { caseLevel = 100; return 100; }
        double want = At(Mode.Quiet ? QuietCaseCurve : CaseCurve, Math.Max(cpu, gpu)); if (gpu <= 0) want = Math.Max(want, 50);
        caseLevel = caseLevel < 0 ? want : caseLevel + (want - caseLevel) * (want > caseLevel ? 0.3 : 0.12); return (int)Math.Round(Math.Max(20, Math.Min(100, caseLevel)));
    }
    // The four channels: pump, radiator fans, EXFAN_1, EXFAN_2. Without cases both outputs get the speed of the radiator fans, as the DeepCool app sends it.
    public static byte[] Message(string effect, byte[] color, int pump, int fans, int pumpRpm, int fanRpm, int cases = -1) {
        byte[] b = new byte[64]; new byte[] { 0x10, 0x68, 0x05, 0x02, 0x20, 0x08 }.CopyTo(b, 0);
        b[6] = (byte)(effect == "fixed" ? 4 : effect == "breathing" ? 2 : 3); b[7] = 0x0A; b[11] = 0xFF; b[12] = 0x0A; color.CopyTo(b, 8); color.CopyTo(b, 13); b[16] = 1;
        for (int i = 0; i < 4; i++) { b[17 + i * 3] = (byte)(i == 0 ? pump : i > 1 && cases >= 0 ? cases : fans); b[19 + i * 3] = 1; }
        b[29] = (byte)(pumpRpm >> 8); b[30] = (byte)pumpRpm; b[31] = (byte)(fanRpm >> 8); b[32] = (byte)fanRpm;
        int sum = 0; for (int i = 1; i < 37; i++) sum += b[i]; b[37] = (byte)sum; b[38] = 0x16; return b;
    }
    static void Close() { if (write != Usb.Bad) { Usb.CloseHandle(write); write = Usb.Bad; } }
    static bool Open() {
        if (write == Usb.Bad) {
            Guid g; Usb.HidD_GetHidGuid(out g); path = Usb.Find(g, "vid_3633&pid_002d"); if (path == null) { State = "Linker not found"; return false; }
            write = Usb.CreateFile(path, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); if (write == Usb.Bad) { State = "Linker is in use by another program"; return false; }
        }
        // looked at every time: it can end by itself while sending still works, and without it a pump that stops would go unnoticed
        if (listener == null || !listener.IsAlive) { string p = path; listener = new Thread(() => Listen(p)); listener.IsBackground = true; listener.Start(); }
        return true;
    }
    static void Listen(string path) {
        IntPtr h = Usb.CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); if (h == Usb.Bad) return; lock (Gate) hearing = h; byte[] b = new byte[64]; int n;
        while (Usb.ReadFile(h, b, 64, out n, IntPtr.Zero)) if (n == 64 && b[0] == 0x10 && b[1] == 0x68 && b[38] == 0x16) { PumpRpm = b[29] << 8 | b[30]; FanRpm = b[31] << 8 | b[32]; CaseRpm = Math.Max(b[33] << 8 | b[34], b[35] << 8 | b[36]); Interlocked.Exchange(ref heard, Alarm.Ticks); }
        lock (Gate) { hearing = Usb.Bad; Usb.CloseHandle(h); }
    }
    // Sending works, but nothing has come back for a while: the reader may hang on an old connection. It is told to give up, and Open starts a new one.
    static void ListenAgain() { if (Answers || Alarm.Ticks - Math.Max(cancelled, Interlocked.Read(ref heard)) < 10000) return; cancelled = Alarm.Ticks; lock (Gate) if (hearing != Usb.Bad) Usb.CancelIoEx(hearing, IntPtr.Zero); }
    static bool Send(int pump, int fans, int cases) {
        byte[] m; lock (Gate) m = Mode.Quiet ? Message("fixed", Black, pump, fans, 0, 0, cases) : Message(Effect, Color, pump, fans, 0, 0, cases); int n; if (Usb.WriteFile(write, m, 64, out n, IntPtr.Zero) && n == 64) return true;
        Close(); State = "Linker does not answer"; return false;
    }
    public static void Loop() {
        while (!ending) {
            Program.Alive.Set(); bool ours = true;
            try {
                Mode.Look(); ours = !Usb.DeepCoolRuns(); if (!ours) { Close(); level = caseLevel = -1; State = "The DeepCool app is in control"; }
                else if (Open()) {
                    int p, f; bool fresh = Sensors.Fresh; Decide(fresh, Sensors.Cpu, out p, out f); PumpDuty = p; FanDuty = f; int c = CaseDuty = DecideCase(fresh, Sensors.Cpu, Sensors.Gpu);
                    if (Alarm.PumpWeak) p = PumpDuty = 100; if (Alarm.FansWeak) f = FanDuty = Math.Max(60, f);
                    if (Alarm.Now == "pump") { level = caseLevel = 100; p = f = c = PumpDuty = FanDuty = CaseDuty = 100; }
                    bool ok; lock (Sending) ok = !ending && Send(p, f, c);
                    if (ok) { Interlocked.Exchange(ref sent, Alarm.Ticks); State = !fresh ? "No temperature: everything at 100 %" : !Answers ? "Sending, waiting for the Linker" : PumpRpm < 500 ? "PUMP IS NOT TURNING" : "CoolDeck is in control"; } ListenAgain();
                }
            } catch (Exception e) { State = e.Message; Close(); }
            try { Alarm.Look(ours, Works); } catch (Exception e) { State = e.Message; } News.WaitOne(1000);
        }
    }
    public static bool InControl { get { return write != Usb.Bad; } }
    // The last word: after this the loop sends nothing any more, so these speeds stay
    public static void End() { ending = true; News.Set(); bool mine = Monitor.TryEnter(Sending, 3000); try { if (!Usb.DeepCoolRuns() && Open()) Send(100, 85, 60); Close(); } finally { if (mine) Monitor.Exit(Sending); } }
    public static void Light(string effect, byte[] color) { lock (Gate) { Effect = effect; Color = color; } Config.Set("light", effect + " " + color[0] + " " + color[1] + " " + color[2]); News.Set(); Board.News.Set(); }
}

static class Board {
    static IntPtr h = Usb.Bad; static volatile bool ending, again; public static string State = "starting"; public static readonly AutoResetEvent News = new AutoResetEvent(false);
    static void Close() { if (h != Usb.Bad) { Usb.CloseHandle(h); h = Usb.Bad; } }
    // The board has two lights of its own, 0 and 1; both get the same colour, in the order green, red, blue.
    public static byte[] Colour(byte light, byte r, byte g, byte b) { byte[] m = new byte[64]; m[0] = 0x41; m[1] = 5; m[2] = 1; m[6] = light; m[16] = 1; m[18] = g; m[19] = r; m[20] = b; return m; }
    public static byte[] Prepare(byte light) { byte[] m = new byte[64]; m[0] = 0x41; m[1] = 5; m[2] = 1; m[6] = light; m[8] = 1; return m; }
    public static byte[] Activate() { byte[] m = new byte[64]; m[0] = 0x41; m[1] = 0x21; m[3] = 1; return m; }
    static void Put(byte[] m) { if (!Usb.HidD_SetOutputReport(h, m, m.Length)) throw new IOException("Mainboard light: error " + Marshal.GetLastWin32Error()); Thread.Sleep(30); }
    static bool Open() {
        if (h != Usb.Bad) return true; Guid g; Usb.HidD_GetHidGuid(out g); string path = Usb.Find(g, "vid_0b05&pid_1cd2&mi_01"); if (path == null) { State = "not found"; return false; }
        h = Usb.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); if (h == Usb.Bad) { State = "in use by another program"; return false; }
        Put(Prepare(0)); Put(Prepare(1)); Thread.Sleep(2200); Put(Activate()); Thread.Sleep(1000); return true;     // the waiting times are part of the recorded sequence
    }
    public static byte[] Now(string effect, byte[] c, double seconds) {
        if (effect == "fixed") return c;
        if (effect == "breathing") { double l = 0.525 - 0.475 * Math.Cos(seconds * Math.PI / 2); return new[] { (byte)(c[0] * l), (byte)(c[1] * l), (byte)(c[2] * l) }; }
        Color x = Face.Turned(seconds * 60); return new[] { x.R, x.G, x.B };
    }
    public static void Loop() {
        SystemEvents.PowerModeChanged += (s, e) => { if (e.Mode == PowerModes.Resume) { again = true; News.Set(); } }; var clock = Stopwatch.StartNew();
        while (!ending) {
            int wait = 5000;
            try {
                if (again) { again = false; Close(); }
                if (Open()) { string effect; byte[] c; lock (Linker.Gate) { effect = Mode.Quiet ? "fixed" : Linker.Effect; c = Mode.Quiet ? new byte[3] : Linker.Color; } c = Now(effect, c, clock.Elapsed.TotalSeconds); Put(Colour(0, c[0], c[1], c[2])); Put(Colour(1, c[0], c[1], c[2])); State = "on"; if (effect != "fixed") wait = 20; }
            } catch (Exception e) { State = e.Message; Close(); }
            News.WaitOne(wait);
        }
        Close();
    }
    public static void End() { ending = true; News.Set(); }
}

// The charging dock of the mouse. In Quiet mode its light goes off; what it showed before is noted in CoolDeck.ini and comes back afterwards, also after a restart.
// The dock remembers what it is told, so it is told once at every change and asked whether it took it. While it is missing, this is tried again every 5 seconds.
// Messages, the same in github.com/HyperBeats/mchose-lite (docs/magdock-protocol.md) and github.com/mansur54321/mchose-hub-rust: AA, command, 0, 0, 0, length, data.
// 07 asks for the state, 27 sets the light. Never send any other command: the dock also takes new firmware this way.
static class Dock {
    static volatile bool ending; public static string State = "not asked yet"; public static readonly AutoResetEvent News = new AutoResetEvent(false);
    // The byte in front is the number of the report, always 0.
    public static byte[] Message(byte command, params byte[] data) { byte[] m = new byte[65]; m[1] = 0xAA; m[2] = command; m[6] = (byte)data.Length; data.CopyTo(m, 7); return m; }
    // Out of the answer to 07 the ten values that 27 takes: on, effect, number of effects, speed, brightness, music, red, green, blue, direction. null = some other message
    public static byte[] Light(byte[] a) {
        if (a.Length < 37 || a[1] != 0xAA || a[2] != 7 || a[3] != 2 || a[6] < 30 || a[7] > 1 || a[8] > 5 || a[10] > 4 || a[11] > 4 || a[12] > 1 || a[36] > 1) return null;
        byte[] l = new byte[10]; Array.Copy(a, 7, l, 0, 9); l[9] = a[36]; return l;
    }
    public static byte[] Noted(string s) { string[] w = s.Split((char)32); byte[] l = new byte[10]; if (w.Length != 10) return null; for (int i = 0; i < 10; i++) if (!byte.TryParse(w[i], out l[i])) return null; return l; }
    static FileStream Open() {
        Guid g; Usb.HidD_GetHidGuid(out g); string path = Usb.Find(g, "vid_3837&pid_1012"); if (path == null) throw new IOException("not found");
        IntPtr h = Usb.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero); if (h == Usb.Bad) throw new IOException("in use by another program"); return new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(h, true), FileAccess.ReadWrite, 1, true);
    }
    static byte[] Ask(FileStream s) {
        s.Write(Message(7), 0, 65);
        for (int i = 0; i < 8; i++) { byte[] a = new byte[65]; if (!s.ReadAsync(a, 0, 65).Wait(1000)) break; byte[] l = Light(a); if (l != null) return l; }     // answers to 27 come in between
        throw new IOException("does not answer");
    }
    static void Tell(FileStream s, byte[] light) {
        s.Write(Message(0x27, light), 0, 65); for (int i = 0; i < 4; i++) { Thread.Sleep(60); if (BitConverter.ToString(Ask(s)) == BitConverter.ToString(light)) return; } throw new IOException("did not take the light");
    }
    public static string Look() { using (FileStream s = Open()) return string.Join(" ", Ask(s)); }
    static void Change(bool dark, string noted) {
        using (FileStream s = Open()) {
            byte[] now = Ask(s);
            if (!dark) { byte[] before = Noted(noted); if (before == null) { before = now; before[0] = 1; } Tell(s, before); Config.Set("dock", ""); }
            else if (now[0] != 0) { if (noted == "") Config.Set("dock", string.Join(" ", now)); now[0] = 0; Tell(s, now); }     // noted first, so that nothing is lost if this ends in between
        }
    }
    public static void Loop() {
        string done = "";
        while (!ending) {
            bool dark = Mode.Quiet; string want = dark ? "dark" : "on", noted = Config.Get("dock", "");
            if (done != want) try { if (dark || noted != "") Change(dark, noted); State = dark ? "dark" : "as set"; done = want; } catch (Exception e) { State = (e.InnerException ?? e).Message; }
            News.WaitOne(5000);
        }
    }
    public static void End() { ending = true; News.Set(); }
}

static class Panel480 {
    static readonly Guid Door = new Guid("1D4B2365-4749-48EA-B38A-7C6FDDDD7E26");
    static IntPtr device = Usb.Bad, usb = IntPtr.Zero; static volatile bool ending; static int wishBrightness = -1; static bool dark; static List<byte[]> black; public static string State = "starting"; public static int Turn;
    // The screen falls back to its logo when it gets no usable pictures for about 15 seconds, and then goes on taking pictures without showing them. It does not say so, so this can't be
    // noticed here: "send screen reset" and waking up from sleep leave picture mode properly and start it again.
    static volatile bool again; public static void Reset() { again = true; }
    static void Leave() { if (usb != IntPtr.Zero) try { Put(2, Finish()); Put(4, Command(5, 0)); Hear(); Thread.Sleep(300); } catch (Exception) { } Close(); }
    static readonly ManualResetEvent gone = new ManualResetEvent(false);
    static void Close() { if (usb != IntPtr.Zero) { Usb.WinUsb_Free(usb); usb = IntPtr.Zero; } if (device != Usb.Bad) { Usb.CloseHandle(device); device = Usb.Bad; } }
    static void Put(byte pipe, byte[] b) { int n; if (!Usb.WinUsb_WritePipe(usb, pipe, b, b.Length, out n, IntPtr.Zero) || n != b.Length) throw new IOException("Cooler screen: error " + Marshal.GetLastWin32Error()); }
    public static byte[] Command(byte what, params byte[] values) { byte[] b = new byte[46]; b[0] = 0xAA; b[1] = 0x2E; b[2] = what; values.CopyTo(b, 3); int sum = 0; for (int i = 0; i < 44; i++) sum += b[i]; b[44] = (byte)sum; b[45] = (byte)(sum >> 8); return b; }
    public static List<byte[]> Picture(byte[] jpeg) {
        const int part = 505; int parts = (jpeg.Length + part - 1) / part, sum = 0; foreach (byte x in jpeg) sum += x; var l = new List<byte[]>();
        byte[] b = new byte[512]; Encoding.ASCII.GetBytes("Start").CopyTo(b, 0); b[5] = 1; BitConverter.GetBytes(jpeg.Length).CopyTo(b, 6); b[10] = (byte)sum; b[11] = (byte)(sum >> 8); b[12] = (byte)parts; b[13] = (byte)(parts >> 8); l.Add(b);
        for (int i = 0; i < parts; i++) { b = new byte[512]; Encoding.ASCII.GetBytes("trans").CopyTo(b, 0); b[5] = (byte)(i + 1); b[6] = (byte)(i + 1 >> 8); Array.Copy(jpeg, i * part, b, 7, Math.Min(part, jpeg.Length - i * part)); l.Add(b); }
        l.Add(Finish()); return l;
    }
    static byte[] Finish() { byte[] b = new byte[512]; Encoding.ASCII.GetBytes("DCLdfinish").CopyTo(b, 0); return b; }
    // For finding faults: the screen's connections and its last answer. Its answers have to be collected in any case.
    public static string Pipes = "", Heard = "";
    static void Hear() { foreach (byte id in new byte[] { 0x81, 0x83 }) { byte[] b = new byte[512]; int n; if (Usb.WinUsb_ReadPipe(usb, id, b, b.Length, out n, IntPtr.Zero) && n > 0) Heard = DateTime.Now.ToString("HH:mm:ss ") + id.ToString("X2") + ": " + BitConverter.ToString(b, 0, Math.Min(n, 46)); } }
    static bool Open() {
        if (usb != IntPtr.Zero) return true; string path = Usb.Find(Door, "vid_3633&pid_0027"); if (path == null) { State = "not found"; return false; }
        device = Usb.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080, IntPtr.Zero); if (device == Usb.Bad || !Usb.WinUsb_Initialize(device, out usb)) { usb = IntPtr.Zero; Close(); State = "in use by another program"; return false; }
        int ms = 2000; Usb.WinUsb_SetPipePolicy(usb, 2, 3, 4, ref ms); Usb.WinUsb_SetPipePolicy(usb, 4, 3, 4, ref ms); Usb.WinUsb_ResetPipe(usb, 2); Usb.WinUsb_ResetPipe(usb, 4);
        Pipes = ""; Usb.Pipe p; for (byte i = 0; Usb.WinUsb_QueryPipe(usb, 0, i, out p); i++) { Pipes += p.Id.ToString("X2") + " type " + p.Type + " packet " + p.Packet + ", "; if (p.Id >= 0x80) { int shortly = 10; Usb.WinUsb_SetPipePolicy(usb, p.Id, 3, 4, ref shortly); } }
        // First ends a picture that the program before us may have left unfinished. Picture mode only once: repeated, it makes the screen go dark.
        Put(2, Finish()); Put(4, Command(5, 1)); Hear(); return true;
    }
    public static byte[] Jpeg(Bitmap b) {
        ImageCodecInfo codec = null; foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders()) if (c.FormatID == ImageFormat.Jpeg.Guid) codec = c;
        using (var p = new EncoderParameters(1)) using (var m = new MemoryStream()) { p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L); b.Save(m, codec, p); return m.ToArray(); }
    }
    static byte Shine { get { return (byte)Config.Int("brightness", 80, 5, 100); } }
    // Switched off by the button in the window (or "send screen off"); kept in CoolDeck.ini.
    public static bool Wanted { get { return Config.Get("screen", "on") != "off"; } set { Config.Set("screen", value ? "on" : "off"); } }
    // Switched off or Quiet mode: black pictures (without any, the screen shows its logo) and no backlight. The screen keeps its brightness without power, so CoolDeck.ini notes
    // that it is dark, and it is only sent when it changes.
    static void Darken(bool on) { if (on == dark) return; Put(4, Command(4, 1, on ? (byte)0 : Shine)); dark = on; Config.Set("dark", on ? "yes" : "no"); }
    static List<byte[]> Black() { if (black == null) using (var b = new Bitmap(480, 480)) { using (Graphics g = Graphics.FromImage(b)) g.Clear(Color.Black); black = Picture(Jpeg(b)); } return black; }
    public static void Loop() {
        dark = Config.Get("dark", "no") == "yes"; SystemEvents.PowerModeChanged += (s, e) => { if (e.Mode == PowerModes.Resume) Reset(); };
        while (!ending) {
            try {
                if (again) { again = false; Leave(); }
                if (Usb.DeepCool) { Close(); State = "used by the DeepCool app"; }
                else if (Open()) {
                    // brightness and direction are stored in the screen itself: only sent when changed
                    string alarm = Alarm.Loud; Darken((Mode.Quiet || !Wanted) && alarm == ""); int w = Interlocked.Exchange(ref wishBrightness, -1); if (w >= 0 && !dark) Put(4, Command(4, 1, (byte)w));
                    // A new picture every second, sent 10 times a second: the screen expects a steady stream, as the DeepCool app sends it.
                    List<byte[]> now; if (dark) now = Black(); else using (Bitmap b = alarm != "" ? Face.Warn(alarm, DateTime.Now.Second % 2 == 0) : Face.Draw()) { if (Turn != 0) b.RotateFlip((RotateFlipType)Turn); now = Picture(Jpeg(b)); }
                    var second = Stopwatch.StartNew(); for (int i = 0; i < 10 && !ending; i++) { foreach (byte[] x in now) Put(2, x); if (i == 0) Hear(); State = dark ? "dark" : alarm != "" ? "alarm" : "on"; int left = (i + 1) * 100 - (int)second.ElapsedMilliseconds; if (left > 0) Thread.Sleep(left); }
                    continue;
                }
            } catch (Exception e) { State = e.Message; Close(); }
            Thread.Sleep(1000);
        }
        try { if (usb != IntPtr.Zero) Darken(false); } catch (Exception) { }     // whoever uses the screen next should not find it dark
        Close(); gone.Set();
    }
    public static void Brightness(int percent) { Interlocked.Exchange(ref wishBrightness, Math.Max(5, Math.Min(100, percent))); }
    public static void End() { ending = true; }
    // Lets the picture on its way arrive in full: half a picture can leave the screen at its logo.
    public static void Wait() { gone.WaitOne(1000); }
}

// What the cooler screen shows: processor temperature big, below it processor load, processor power and memory in use with the last minute.
// The graphics card is not here because the case display shows it.
static class Face {
    public static readonly Color Back = Color.FromArgb(11, 13, 18), Soft = Color.FromArgb(139, 148, 163), Bright = Color.FromArgb(244, 246, 250), Line = Color.FromArgb(35, 40, 51);
    static bool Plain() { lock (Linker.Gate) { byte[] c = Linker.Color; return Linker.Effect == "rainbow" || c[0] + c[1] + c[2] < 120; } }
    public static Color Accent() { if (Plain()) return Color.FromArgb(34, 211, 238); byte[] c; lock (Linker.Gate) c = Linker.Color; return Color.FromArgb(c[0], c[1], c[2]); }
    // The second colour of the frames: yellow next to cyan, otherwise a neighbour of the light's colour.
    static Color Second() { if (Plain()) return Color.FromArgb(250, 224, 40); Color a = Accent(); if (a.GetSaturation() < 0.2) return Color.FromArgb(96, 165, 250); return Turned(a.GetHue() + 45); }
    public static Color Turned(double hue) { double h = (hue % 360) / 60; Func<double, int> part = at => { double d = Math.Abs(h - at); d = Math.Min(d, 6 - d); return (int)(255 * Math.Max(0, Math.Min(1, 2 - d))); }; return Color.FromArgb(part(0), part(2), part(4)); }
    static Color Mix(Color a, Color b, double t) { return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t)); }
    static GraphicsPath Cut(float x, float y, float w, float h, float c) { var p = new GraphicsPath(); p.AddPolygon(new[] { new PointF(x + c, y), new PointF(x + w, y), new PointF(x + w, y + h - c), new PointF(x + w - c, y + h), new PointF(x, y + h), new PointF(x, y + c) }); return p; }
    // align: 0 = left, 1 = middle, 2 = right; y is the line the letters stand on. Returns where the text ends.
    static float Write(Graphics g, string s, string font, float size, Color c, float x, float y, int align) {
        using (var p = new GraphicsPath(FillMode.Winding)) using (var ff = new FontFamily(font)) using (var b = new SolidBrush(c)) {
            float up = size * ff.GetCellAscent(FontStyle.Regular) / ff.GetEmHeight(FontStyle.Regular); p.AddString(s, ff, (int)FontStyle.Regular, size, new PointF(0, -up), StringFormat.GenericTypographic); RectangleF r = p.GetBounds();
            float dx = x - (align == 0 ? r.Left : align == 1 ? r.Left + r.Width / 2 : r.Right); using (var m = new Matrix()) { m.Translate(dx, y); p.Transform(m); } g.FillPath(b, p); return dx + r.Right;
        }
    }
    static void Graph(Graphics g, double[] v, RectangleF r, double low, double high, Color c) {
        using (var grid = new Pen(Color.FromArgb(38, c))) { for (int i = 0; i <= 4; i++) g.DrawLine(grid, r.Left + i * r.Width / 4, r.Top, r.Left + i * r.Width / 4, r.Bottom); for (int i = 0; i <= 2; i++) g.DrawLine(grid, r.Left, r.Top + i * r.Height / 2, r.Right, r.Top + i * r.Height / 2); }
        if (v.Length < 2) return; var l = new List<PointF>(); for (int i = 0; i < v.Length; i++) l.Add(new PointF(r.Right - (v.Length - 1 - i) * r.Width / 59, (float)(r.Bottom - Math.Max(0, Math.Min(1, (v[i] - low) / (high - low))) * r.Height)));
        var area = new List<PointF>(l); area.Add(new PointF(r.Right, r.Bottom)); area.Add(new PointF(l[0].X, r.Bottom)); using (var b = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2), Color.FromArgb(120, c), Color.FromArgb(10, c), 90f)) g.FillPolygon(b, area.ToArray()); using (var p = new Pen(c, 2.4f) { LineJoin = LineJoin.Round }) g.DrawLines(p, l.ToArray());
    }
    // Instead of the usual picture while something is wrong with the cooling; lit alternates every second.
    public static Bitmap Warn(string what, bool lit) {
        const string strong = "Bahnschrift SemiBold"; string[] s = Alarm.Short(what); Color red = Color.FromArgb(255, 48, 48); var b = new Bitmap(480, 480, PixelFormat.Format24bppRgb);
        using (Graphics g = Graphics.FromImage(b)) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.Clear(Color.Black);
            using (GraphicsPath p = Cut(14, 14, 452, 452, 34)) using (var fill = new SolidBrush(lit ? Color.FromArgb(150, 0, 0) : Color.FromArgb(40, 0, 0))) using (var line = new Pen(red, 7)) { g.FillPath(fill, p); g.DrawPath(line, p); }
            using (var t = new Pen(Color.White, 12) { LineJoin = LineJoin.Round }) g.DrawPolygon(t, new[] { new PointF(240, 52), new PointF(312, 172), new PointF(168, 172) }); Write(g, "!", strong, 92, Color.White, 240, 158, 1);
            Write(g, s[0], strong, 100, Color.White, 240, 276, 1); Write(g, s[1], strong, 74, Color.White, 240, 352, 1); Write(g, "CPU " + (Sensors.Fresh ? Math.Round(Sensors.Cpu).ToString() : "--") + " °C", strong, 46, Color.White, 240, 426, 1);
        }
        return b;
    }
    public static Bitmap Draw() {
        const string strong = "Bahnschrift SemiBold", normal = "Bahnschrift"; var b = new Bitmap(480, 480, PixelFormat.Format24bppRgb); bool ok = Sensors.Fresh; double t = Sensors.Cpu; bool hot = ok && t >= 80; Color one = hot ? Color.FromArgb(255, 70, 70) : Accent(), two = hot ? Color.FromArgb(255, 170, 40) : Second();
        using (Graphics g = Graphics.FromImage(b)) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.Clear(Color.Black);
            // main field
            using (GraphicsPath p = Cut(14, 14, 452, 288, 30)) using (var fill = new LinearGradientBrush(new Rectangle(0, 0, 480, 310), Color.FromArgb(34, one), Color.FromArgb(6, two), 60f)) using (var edge = new LinearGradientBrush(new Rectangle(0, 0, 480, 320), one, two, 35f)) {
                g.FillPath(fill, p); g.SetClip(p); Graph(g, Sensors.Past(0), new RectangleF(14, 190, 452, 112), 30, 95, Color.FromArgb(90, one)); g.ResetClip();
                using (var glow = new Pen(Color.FromArgb(46, one), 11)) g.DrawPath(glow, p); using (var line = new Pen(edge, 3.5f)) g.DrawPath(line, p);
            }
            using (var s = new SolidBrush(one)) g.FillPolygon(s, new[] { new PointF(14, 34), new PointF(34, 14), new PointF(20, 14), new PointF(14, 20) });
            Write(g, "CPU TEMP", normal, 34, Color.FromArgb(225, 230, 238), 50, 66, 0);
            for (int i = 0; i < 12; i++) { bool on = ok && t >= 30 + i * 5; float x = 270 + i * 14.5f; using (var s = new SolidBrush(on ? Mix(one, two, i / 11.0) : Color.FromArgb(38, 42, 50))) g.FillPolygon(s, new[] { new PointF(x + 6, 44), new PointF(x + 15, 44), new PointF(x + 9, 66), new PointF(x, 66) }); }
            string big = ok ? Math.Round(t).ToString() : "--"; float end = Write(g, big, strong, 218, Color.White, big.Length > 2 ? 218 : 226, 252, 1); Write(g, "°C", normal, 50, Mix(one, Color.White, 0.35), end + 12, 252, 0);
            // three small fields
            string[] name = { "CPU LOAD", "CPU POWER", "RAM" }, unit = { "%", "W", "%" }; double[] v = { Sensors.CpuLoad, Sensors.CpuPower, Sensors.Ram }; int[] full = { 100, 170, 100 };
            for (int i = 0; i < 3; i++) {
                float x = 14 + i * 154; Color c = Mix(one, two, i / 2.0); using (GraphicsPath p = Cut(x, 316, 144, 150, 16)) using (var fill = new SolidBrush(Color.FromArgb(20, c))) using (var line = new Pen(Color.FromArgb(200, c), 2)) { g.FillPath(fill, p); g.DrawPath(line, p); }
                Write(g, name[i], normal, 21, Color.FromArgb(200, 206, 216), x + 72, 344, 1); string n = ok ? Math.Round(v[i]).ToString() : "--"; float e = Write(g, n, strong, 54, Color.White, x + 62, 396, 1); Write(g, unit[i], normal, 23, Mix(c, Color.White, 0.35), e + 5, 396, 0);
                Graph(g, Sensors.Past(i + 1), new RectangleF(x + 12, 410, 120, 44), 0, full[i], c);
            }
        }
        return b;
    }
}

// One of the four fan curves: drag the points. Left to right = temperature, bottom to top = fan speed. The one in use right now has the colour of the light.
class CurveBox : Control {
    public event Action Changed; int drag = -1, which; public int Which { get { return which; } set { which = value; drag = -1; Invalidate(); } }
    public CurveBox() { DoubleBuffered = true; SetStyle(ControlStyles.ResizeRedraw, true); }
    Rectangle Area { get { return new Rectangle(38, 10, Width - 50, Height - 36); } }
    PointF Spot(double t, double d) { var a = Area; return new PointF((float)(a.Left + (t - 20) / 80 * a.Width), (float)(a.Bottom - (d - 20) / 80 * a.Height)); }
    protected override void OnPaint(PaintEventArgs e) {
        var g = e.Graphics; var a = Area; g.Clear(Form1.Card); g.SmoothingMode = SmoothingMode.AntiAlias; List<Point> c = Linker.GetCurve(which); bool used = which % 2 == 1 == Mode.Quiet;
        using (var p = new Pen(Face.Line)) using (var f = new Font("Segoe UI", 8)) using (var b = new SolidBrush(Face.Soft)) for (int v = 20; v <= 100; v += 20) { PointF x = Spot(v, 20), y = Spot(20, v); g.DrawLine(p, x.X, a.Top, x.X, a.Bottom); g.DrawLine(p, a.Left, y.Y, a.Right, y.Y); g.DrawString(v + "°", f, b, x.X - 11, a.Bottom + 6); g.DrawString(v + "%", f, b, 2, y.Y - 8); }
        var l = new List<PointF> { Spot(20, c[0].Y) }; foreach (Point p in c) l.Add(Spot(p.X, p.Y)); l.Add(Spot(100, c[c.Count - 1].Y));
        using (var p = new Pen(used ? Face.Accent() : Face.Soft, 2.5f)) g.DrawLines(p, l.ToArray());
        if (Sensors.Fresh) { PointF n = Spot(Math.Max(20, Math.Min(100, which < 2 ? Sensors.Cpu : Math.Max(Sensors.Cpu, Sensors.Gpu))), 20); using (var p = new Pen(Face.Soft) { DashStyle = DashStyle.Dash }) g.DrawLine(p, n.X, a.Top, n.X, a.Bottom); }
        foreach (Point p in c) { PointF s = Spot(p.X, p.Y); g.FillEllipse(Brushes.White, s.X - 6, s.Y - 6, 12, 12); }
        string say = drag >= 0 && drag < c.Count ? c[drag].X + " °C: " + c[drag].Y + " %" : used ? "in use now" : which % 2 == 1 ? "used in Quiet mode" : "used outside Quiet mode";
        using (var f = new Font("Segoe UI", 9, FontStyle.Bold)) g.DrawString(say, f, drag >= 0 ? Brushes.White : Brushes.Gray, a.Left + 8, a.Top + 4);
    }
    protected override void OnMouseDown(MouseEventArgs e) { List<Point> c = Linker.GetCurve(which); for (int i = 0; i < c.Count; i++) { PointF s = Spot(c[i].X, c[i].Y); if (Math.Abs(s.X - e.X) < 14 && Math.Abs(s.Y - e.Y) < 14) drag = i; } Invalidate(); }
    protected override void OnMouseMove(MouseEventArgs e) {
        if (drag < 0) return; var a = Area; var c = new List<Point>(Linker.GetCurve(which)); int t = 20 + (e.X - a.Left) * 80 / Math.Max(1, a.Width), d = 20 + (a.Bottom - e.Y) * 80 / Math.Max(1, a.Height);
        t = Math.Max(drag == 0 ? 20 : c[drag - 1].X + 1, Math.Min(drag == c.Count - 1 ? 100 : c[drag + 1].X - 1, t)); d = Math.Max(drag == 0 ? 20 : c[drag - 1].Y, Math.Min(drag == c.Count - 1 ? 100 : c[drag + 1].Y, d));
        c[drag] = new Point(t, d); Linker.SetCurve(which, c); Invalidate();
    }
    protected override void OnMouseUp(MouseEventArgs e) { if (drag < 0) return; drag = -1; Invalidate(); if (Changed != null) Changed(); }
}

class Form1 : Form {
    public static readonly Color Card = Color.FromArgb(20, 23, 31); static readonly string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly NotifyIcon tray; readonly System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer { Interval = 1000 }; readonly Label[] big = new Label[4]; readonly Label state, screenState, pumpText; readonly PictureBox preview; readonly CurveBox curve; readonly Button takeOver, caseButton, screenButton, usualButton; readonly Button[] effects = new Button[4], curves = new Button[4]; bool quitting; DateTime check = DateTime.MaxValue;
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); }
    Panel Box(string title, int x, int y, int w, int h) { var p = new Panel { Left = x, Top = y, Width = w, Height = h, BackColor = Card }; p.Controls.Add(new Label { Text = title, Left = 14, Top = 10, AutoSize = true, ForeColor = Face.Soft, Font = new Font("Segoe UI", 9, FontStyle.Bold) }); Controls.Add(p); return p; }
    Button Key(Control on, string text, int x, int y, int w, Action click) { var b = new Button { Text = text, Left = x, Top = y, Width = w, Height = 32, FlatStyle = FlatStyle.Flat, BackColor = Face.Line, ForeColor = Face.Bright }; b.FlatAppearance.BorderSize = 0; b.Click += (s, e) => click(); on.Controls.Add(b); return b; }
    Label Say(Control on, string text, int x, int y, float size, Color c) { var l = new Label { Text = text, Left = x, Top = y, AutoSize = true, Font = new Font("Segoe UI", size), ForeColor = c }; on.Controls.Add(l); return l; }
    public Form1() {
        Text = "CoolDeck"; ClientSize = new Size(884, 652); BackColor = Face.Back; ForeColor = Face.Bright; Font = new Font("Segoe UI", 9); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen; Icon = Picture();
        string[] names = { "Processor", "Graphics card", "Pump", "Radiator fans" }; for (int i = 0; i < 4; i++) { var p = Box(names[i], 16 + i * 216, 16, 204, 86); big[i] = Say(p, "--", 11, 32, 19, Face.Bright); }
        var light = Box("Light: case fans and mainboard", 16, 114, 420, 118); int[][] c = { new[] { 255, 0, 0 }, new[] { 0, 255, 0 }, new[] { 0, 60, 255 }, new[] { 150, 0, 255 }, new[] { 255, 255, 255 } };
        for (int i = 0; i < c.Length; i++) { byte[] rgb = { (byte)c[i][0], (byte)c[i][1], (byte)c[i][2] }; var b = Key(light, "", 14 + i * 46, 38, 38, () => Linker.Light(Linker.Effect == "breathing" ? "breathing" : "fixed", rgb)); b.BackColor = Color.FromArgb(rgb[0], rgb[1], rgb[2]); }
        Key(light, "Other colour", 250, 38, 156, () => { using (var d = new ColorDialog { FullOpen = true, Color = Color.FromArgb(Linker.Color[0], Linker.Color[1], Linker.Color[2]) }) if (d.ShowDialog(this) == DialogResult.OK) Linker.Light(Linker.Effect == "breathing" ? "breathing" : "fixed", new[] { d.Color.R, d.Color.G, d.Color.B }); });
        string[] kinds = { "Fixed", "Breathing", "Rainbow", "Off" }; for (int i = 0; i < 4; i++) { int k = i; effects[i] = Key(light, kinds[i], 14 + i * 99, 78, 95, () => { if (k == 3) Linker.Light("fixed", new byte[3]); else Linker.Light(new[] { "fixed", "breathing", "rainbow" }[k], Linker.Color[0] + Linker.Color[1] + Linker.Color[2] == 0 ? new byte[] { 0, 60, 255 } : Linker.Color); Refill(); }); }
        var cool = Box("Fan curves: speed at temperature", 16, 244, 420, 328); curve = new CurveBox { Left = 8, Top = 76, Width = 404, Height = 166 }; cool.Controls.Add(curve); curve.Changed += SaveCurve;
        string[] kind = { "Radiator", "Radiator Quiet", "Case", "Case Quiet" }; for (int i = 0; i < 4; i++) { int k = i; curves[i] = Key(cool, kind[i], 14 + i * 99, 40, 95, () => { curve.Which = k; Refill(); }); }
        Key(cool, "Log", 226, 4, 62, OpenLog); usualButton = Key(cool, "Usual curve", 294, 4, 116, () => {
            int i = curve.Which; string usual = Linker.UsualCurves[i], key = Linker.CurveKeys[i] + "_mine", was = Config.Get(key, ""), mine = was, next = Linker.OtherCurve(Linker.CurveText(i), usual, ref mine);
            if (mine != was) Config.Set(key, mine); Linker.SetCurve(i, Linker.ParseCurve(next, usual)); SaveCurve(); Refill(); });      // your own curve is on the disk before it is replaced
        pumpText = Say(cool, "", 14, 252, 9, Face.Soft); var pump = new TrackBar { Left = 8, Top = 274, Width = 404, Minimum = Linker.PumpMin, Maximum = 100, TickFrequency = 10, Value = Linker.Pump, BackColor = Card }; pump.ValueChanged += (s, e) => { lock (Linker.Gate) Linker.Pump = pump.Value; ShowPump(); }; pump.MouseUp += (s, e) => Config.Set("pump", pump.Value.ToString()); pump.KeyUp += (s, e) => Config.Set("pump", pump.Value.ToString()); cool.Controls.Add(pump); ShowPump();
        var screen = Box("Cooler screen", 448, 114, 420, 458); preview = new PictureBox { Left = 52, Top = 38, Width = 316, Height = 316, SizeMode = PictureBoxSizeMode.Zoom }; screen.Controls.Add(preview); screenState = Say(screen, "", 120, 10, 9, Face.Soft);
        Say(screen, "Brightness", 14, 372, 9, Face.Soft); var shine = new TrackBar { Left = 84, Top = 366, Width = 230, Minimum = 5, Maximum = 100, TickFrequency = 10, Value = Config.Int("brightness", 80, 5, 100), BackColor = Card }; Action set = () => { Config.Set("brightness", shine.Value.ToString()); Panel480.Brightness(shine.Value); }; shine.MouseUp += (s, e) => set(); shine.KeyUp += (s, e) => set(); screen.Controls.Add(shine);
        Key(screen, "Turn", 326, 366, 80, () => { Panel480.Turn = (Panel480.Turn + 1) % 4; Config.Set("turn", Panel480.Turn.ToString()); });
        screenButton = Key(screen, "", 14, 412, 192, () => { Panel480.Wanted = !Panel480.Wanted; Refill(); });
        caseButton = Key(screen, "", 214, 412, 192, () => { bool on = CaseRuns(); Config.Set("case", on ? "off" : "on"); StartCase(on ? "stop" : "run"); });
        state = Say(this, "", 18, 598, 10, Face.Bright); takeOver = Key(this, "", 608, 590, 260, Swap); takeOver.Height = 40;
        var menu = new ContextMenuStrip(); menu.Items.Add("Open", null, (s, e) => Open()); menu.Items.Add("Log", null, (s, e) => OpenLog()); menu.Items.Add("Quit", null, (s, e) => Quit());
        tray = new NotifyIcon { Icon = Icon, Text = "CoolDeck", ContextMenuStrip = menu, Visible = true }; tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Open(); }; tray.BalloonTipClicked += (s, e) => Open(); Activated += (s, e) => Heard();
        clock.Tick += (s, e) => Refill(); clock.Start(); IntPtr made = Handle;
    }
    void ShowPump() { pumpText.Text = "Pump: always " + Linker.Pump + " %"; }
    static void OpenLog() { Directory.CreateDirectory(Log.Folder); Process.Start("explorer.exe", "\"" + Log.Folder + "\""); }
    void SaveCurve() { Config.Set(Linker.CurveKeys[curve.Which], Linker.CurveText(curve.Which)); }
    // A message once, the sound every minute until the window has been opened.
    string alarm = ""; bool heardIt; long nextSound; void Heard() { heardIt = true; Alarm.Seen(); }
    void LookAtAlarm() {
        string now = Alarm.Loud; if (now != alarm) { alarm = now; heardIt = false; nextSound = Alarm.Ticks; if (now != "") tray.ShowBalloonTip(20000, "CoolDeck: check the cooling", Alarm.Text(now), ToolTipIcon.Error); }
        if (now != "" && !heardIt && Alarm.Ticks >= nextSound) { nextSound = Alarm.Ticks + 60000; var t = new Thread(Alarm.Sound); t.IsBackground = true; t.Start(); }
        GoOrStay(now, heardIt);
    }
    public static void GoOrStay(string now, bool answered) {
        string leave = Alarm.Leave(Alarm.Ticks / 1000.0, now, answered, Alarm.Minutes); if (leave == "go") { Log.Note("nobody has reacted to the pump alarm: shutting down"); Shutdown("/s /t 60 /c \"CoolDeck: the pump is not turning. The PC shuts down in one minute. To stop this, open CoolDeck or press Cancel on the Stream Deck.\""); }
        else if (leave == "stay") { Log.Note("shutdown called off"); Shutdown("/a"); }
    }
    static void Shutdown(string how) { try { using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), how) { UseShellExecute = false, CreateNoWindow = true })) { } } catch (Exception e) { Log.Note("shutdown " + how.Substring(0, 2) + ": " + e.Message); } }
    static void StartCase(string what) { string x = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CasePower.exe"); if (File.Exists(x)) Process.Start(x, what); }
    int caseMissing;
    static bool CaseRuns() { EventWaitHandle e; if (!EventWaitHandle.TryOpenExisting("CasePower.Running", out e)) return false; e.Close(); return true; }
    static Icon Picture() { using (var b = new Bitmap(32, 32)) { using (Graphics g = Graphics.FromImage(b)) { g.SmoothingMode = SmoothingMode.AntiAlias; using (var p = new Pen(Color.FromArgb(56, 189, 248), 4)) g.DrawArc(p, 4, 4, 24, 24, 140, 260); g.FillEllipse(Brushes.White, 11, 11, 10, 10); } return Icon.FromHandle(b.GetHicon()); } }
    void Refill() {
        if (!shot) LookAtAlarm(); bool ok = Sensors.Fresh, mine = Linker.InControl; string said = "CoolDeck: " + Linker.State; tray.Text = said.Substring(0, Math.Min(63, said.Length)); if (DateTime.UtcNow > check) {     // some seconds after taking over: does it really work? If not, the DeepCool app gets everything back
            check = DateTime.MaxValue; if (Linker.State != "CoolDeck is in control") { string why = Linker.State; Hand(false); MessageBox.Show(this, "CoolDeck could not take over (" + why + "). The DeepCool app is in control again.", "CoolDeck"); }
        }
        if (!shot && Config.Get("case", "on") == "on") { caseMissing = CaseRuns() ? 0 : caseMissing + 1; if (caseMissing == 10) { caseMissing = -50; StartCase("run"); } }     // it ended by itself: start it again
        if (!Visible && !shot) return;
        big[0].Text = ok ? Math.Round(Sensors.Cpu) + " °C   " + Math.Round(Sensors.CpuLoad) + " %" : "--"; big[1].Text = ok ? Math.Round(Sensors.Gpu) + " °C   " + Math.Round(Sensors.GpuLoad) + " %" : "--"; big[2].Text = mine ? Linker.PumpRpm + " rpm" : "--"; big[3].Text = mine ? Linker.FanRpm + " rpm  " + Linker.FanDuty + " %" : "--";
        state.Text = Linker.State + (Mode.Quiet ? ". Quiet mode: slow fans, everything dark" : Mode.Fast ? ". Performance mode" : "") + (mine && Linker.CaseRpm > 0 ? ". Case fans " + Linker.CaseRpm + " rpm" : ""); if (Alarm.On) state.Text = Alarm.Text(Alarm.Now); else if (Alarm.PumpWeak) state.Text += ". The pump had a fault, so it stays at 100 %"; else if (Alarm.FansWeak) state.Text += ". The radiator fans had a fault, so they stay at 60 % or more"; state.ForeColor = Alarm.On ? Color.FromArgb(248, 113, 113) : Linker.State == "CoolDeck is in control" ? Color.FromArgb(74, 222, 128) : Color.FromArgb(251, 191, 36); for (int i = 0; i < 4; i++) curves[i].BackColor = i == curve.Which ? Color.FromArgb(14, 116, 160) : Face.Line; usualButton.Text = Linker.CurveText(curve.Which) == Linker.UsualCurves[curve.Which] && Config.Get(Linker.CurveKeys[curve.Which] + "_mine", "") != "" ? "My curve" : "Usual curve"; screenState.Text = Panel480.State != "dark" ? Panel480.State : Panel480.Wanted ? "dark (Quiet mode)" : "off"; screenButton.Text = Panel480.Wanted ? "Turn the cooler screen OFF" : "Turn the cooler screen ON"; caseButton.Text = CaseRuns() ? "Turn the case display OFF" : "Turn the case display ON"; takeOver.Text = Usb.DeepCoolRuns() ? "Take over from the DeepCool app" : "Give back to the DeepCool app";
        bool dark = Linker.Color[0] + Linker.Color[1] + Linker.Color[2] == 0; int kind = Linker.Effect == "rainbow" ? 2 : dark ? 3 : Linker.Effect == "breathing" ? 1 : 0; for (int i = 0; i < 4; i++) { effects[i].BackColor = i == kind ? Color.FromArgb(14, 116, 160) : Face.Line; }
        Image old = preview.Image; preview.Image = Alarm.Loud != "" ? Face.Warn(Alarm.Loud, true) : Face.Draw(); if (old != null) old.Dispose(); curve.Invalidate();
    }
    // Only by this button: the DeepCool app is closed and no longer starts with Windows, CoolDeck does; or the other way round. Its services stay as they are.
    const string App = @"C:\DeepCool\DeepCool.exe";
    void Swap() {
        bool take = Usb.DeepCoolRuns(); if (take && !Sensors.Fresh) { MessageBox.Show(this, "There is no temperature reading right now, so CoolDeck does not take over.", "CoolDeck"); return; }
        if (MessageBox.Show(this, take ? "Close the DeepCool app and let CoolDeck control pump, fans, light and cooler screen from now on, also after a restart?" : "Start the DeepCool app again and let it control everything, also after a restart?", "CoolDeck", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        try { Hand(take); if (take) check = DateTime.UtcNow.AddSeconds(10); } catch (Exception e) { MessageBox.Show(this, e.Message, "CoolDeck"); }
    }
    public static bool StartsWithWindows { get { try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("CoolDeck") != null; } catch (Exception) { return true; } } }
    static void Hand(bool take) {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true)) {
            if (take) { k.SetValue("CoolDeck", "\"" + Application.ExecutablePath + "\" run"); k.DeleteValue("DeepCool", false); foreach (Process p in Process.GetProcessesByName("DeepCool")) try { if (p.MainModule.FileName.Equals(App, StringComparison.OrdinalIgnoreCase)) p.Kill(); } catch (Exception) { } }
            else { k.SetValue("DeepCool", App + " -autoRun"); k.DeleteValue("CoolDeck", false); Process.Start("explorer.exe", App); }
        }
        Linker.News.Set();
    }
    public void Open() { Heard(); Show(); if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Activate(); Refill(); }
    public void Quit() { quitting = true; Close(); }
    protected override void OnFormClosing(FormClosingEventArgs e) { if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; } base.OnFormClosing(e); }
    // Only here and not above: Windows first asks whether it may shut down, and that can still be called off. Then the cooling has to go on.
    protected override void OnFormClosed(FormClosedEventArgs e) { tray.Visible = false; base.OnFormClosed(e); Program.End(quitting); Application.Exit(); }
    protected override void SetVisibleCore(bool v) { base.SetVisibleCore(v && opened); } bool opened; public new void Show() { opened = true; base.Show(); }
    // a picture of the window without showing it
    bool shot; static void Make(Control c) { IntPtr h = c.Handle; foreach (Control x in c.Controls) Make(x); }
    public Bitmap Shot() { shot = true; Make(this); Refill(); var b = new Bitmap(ClientSize.Width, ClientSize.Height); using (Graphics g = Graphics.FromImage(b)) g.Clear(BackColor); foreach (Control c in Controls) c.DrawToBitmap(b, c.Bounds); return b; }
}

// Before anyone has signed in, for example after a power cut: a Windows task starts "CoolDeck early" together with the PC, in the session of the services. It does the cooling, the log and the
// shutdown after a pump alarm; window, messages, cooler screen and the other lights need someone signed in. Windows only keeps names apart within one session, hence "Global": the usual CoolDeck
// signals TakeOver as long as it runs, and waits until the early one has let go of Cooling. So there are never two that send.
static class Early {
    static EventWaitHandle takeOver;      // kept until the program ends: the signal is gone with its last owner
    static EventWaitHandle Signal() {
        var who = new EventWaitHandleSecurity(); who.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User, EventWaitHandleRights.FullControl, AccessControlType.Allow)); bool made;
        return new EventWaitHandle(false, EventResetMode.ManualReset, @"Global\CoolDeck.TakeOver", out made, who);
    }
    static Mutex Cooling() {
        var who = new MutexSecurity(); who.AddAccessRule(new MutexAccessRule(WindowsIdentity.GetCurrent().User, MutexRights.FullControl, AccessControlType.Allow)); bool made;
        return new Mutex(false, @"Global\CoolDeck.Cooling", out made, who);
    }
    static bool Get(Mutex m, int ms) { try { return m.WaitOne(ms); } catch (AbandonedMutexException) { return true; } }      // its owner crashed: it is ours now
    // The usual CoolDeck, right before it starts to send. Whatever goes wrong here, it goes on: two that send the same are better than none.
    public static void End() {
        try { takeOver = Signal(); takeOver.Set(); using (Mutex m = Cooling()) { if (Get(m, 10000)) m.ReleaseMutex(); else Log.Note("the early CoolDeck does not end"); } }
        catch (Exception e) { Log.Note("early CoolDeck: " + e.Message); }
    }
    public static int Work() {
        using (Mutex m = Cooling()) {
            if (!Get(m, 0)) return Program.Busy;
            try {
                // in this order: whoever signals from now on finds the lock taken and waits
                takeOver = Signal(); if (takeOver.WaitOne(0)) return 0; Mode.Look(); if (!Form1.StartsWithWindows) { Log.Note("not started early: CoolDeck does not start with Windows"); return 0; }
                Log.Note("CoolDeck started before anyone has signed in"); Linker.Load(); Usb.DeepCoolRuns(); Program.Back(Sensors.Loop);
                // The sensor service may start later than this. Until then the cooler runs as it does on its own, instead of everything at 100 % for some seconds after every start.
                for (int i = 0; i < 30 && !Sensors.Fresh; i++) { Program.Alive.Set(); if (takeOver.WaitOne(1000)) { Log.Note("handed over before the first reading"); return 0; } }
                Program.Back(Linker.Loop); Program.Back(Log.Loop);
                while (!takeOver.WaitOne(1000)) Form1.GoOrStay(Alarm.Loud, false);
                Linker.End(); Log.Note("handed over to the signed-in user's CoolDeck"); return 0;
            } finally { Log.End(); m.ReleaseMutex(); }
        }
    }
}

static class Program {
    static readonly string Exe = Application.ExecutablePath; static Form1 form; public static readonly EventWaitHandle Alive = new EventWaitHandle(false, EventResetMode.AutoReset, "CoolDeck.Alive");
    static string Send(string line, int ms) { using (var p = new NamedPipeClientStream(".", "CoolDeck", PipeDirection.InOut)) { p.Connect(ms); var w = new StreamWriter(p) { AutoFlush = true }; w.WriteLine(line); return new StreamReader(p).ReadLine() ?? ""; } }
    static string Do(string line) {
        string[] w = line.Trim().Split((char)32); byte[] c = new byte[3];
        if (w[0] == "light" && w.Length > 1) {
            if (w[1] == "rainbow") { lock (Linker.Gate) c = Linker.Color; } else if ((w[1] != "fixed" && w[1] != "breathing") || w.Length != 5 || !byte.TryParse(w[2], out c[0]) || !byte.TryParse(w[3], out c[1]) || !byte.TryParse(w[4], out c[2])) return "error use light fixed R G B, light breathing R G B or light rainbow";
            Linker.Light(w[1], c); return Linker.InControl ? "ok" : "error " + Linker.State;
        }
        if (w[0] == "state") return "ok " + Linker.State + "; cpu " + Sensors.Cpu.ToString("0.0", CultureInfo.InvariantCulture) + " fresh " + Sensors.Fresh + "; pump " + Linker.PumpDuty + " % " + Linker.PumpRpm + " rpm; fans " + Linker.FanDuty + " % " + Linker.FanRpm + " rpm; case fans " + Linker.CaseDuty + " % " + Linker.CaseRpm + " rpm; gpu " + Sensors.Gpu.ToString("0.0", CultureInfo.InvariantCulture) + "; light " + Linker.Effect + " " + string.Join(" ", Linker.Color) + "; screen " + Panel480.State + "; mainboard " + Board.State + "; dock " + Dock.State + "; mode " + Mode.Now + "; alarm " + (Alarm.On ? Alarm.Now : "none");
        if (w[0] == "screen" && w.Length == 2 && (w[1] == "on" || w[1] == "off")) { Panel480.Wanted = w[1] == "on"; return "ok"; }
        if (w[0] == "screen" && w.Length == 2 && w[1] == "reset") { Panel480.Reset(); return "ok"; }
        if (w[0] == "screen") return "ok " + Panel480.State + "; pipes " + Panel480.Pipes + "heard " + Panel480.Heard;
        if (w[0] == "alarm") { if (w.Length == 2 && w[1] == "test") Alarm.Test(); string a = Alarm.Loud; return a == "" ? "ok" : "ok " + a + " " + Alarm.Text(a); }
        if (w[0] == "show") { form.BeginInvoke(new Action(form.Open)); return "ok"; }
        if (w[0] == "quit") { form.BeginInvoke(new Action(form.Quit)); return "ok"; }
        return "error unknown command";
    }
    static void Serve() { for (;;) try { using (var p = new NamedPipeServerStream("CoolDeck", PipeDirection.InOut, 1)) { p.WaitForConnection(); string l = new StreamReader(p).ReadLine(); var w = new StreamWriter(p) { AutoFlush = true }; w.WriteLine(l == null ? "" : Do(l)); p.WaitForPipeDrain(); } } catch (Exception) { Thread.Sleep(100); } }
    public static void Back(ThreadStart t) { var x = new Thread(t); x.IsBackground = true; x.Start(); }
    static void Work() {
        bool first; using (var one = new Mutex(true, "CoolDeck.Work", out first)) {
            if (!first) { Environment.ExitCode = Busy; return; } Mode.Look(); Log.Note("CoolDeck started");
            // An error in the window is noted and the program goes on. Windows' own message has a button that would end it as if by "Quit".
            string error = ""; Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); Application.ThreadException += (s, e) => { if (e.Exception.Message != error) Log.Note("window: " + (error = e.Exception.Message)); };
            try { if (Config.Get("ended", "") != "") Config.Set("ended", ""); } catch (Exception) { } Linker.Load(); Panel480.Turn = Config.Int("turn", 0, 0, 3); form = new Form1(); Usb.DeepCoolRuns(); Back(Sensors.Loop); Thread.Sleep(1500); Early.End(); Back(Linker.Loop); Back(Panel480.Loop); Back(Board.Loop); Back(Dock.Loop); Back(Log.Loop); Back(Serve);
            Application.Run(form); End(false);
        }
    }
    // "ended" in CoolDeck.ini tells the Stream Deck that this was on purpose, so it does not warn. Windows shutting down is not on purpose: CoolDeck has to be there again after the next start,
    // unless it does not start with Windows, because the cooler was given back to the DeepCool app.
    static int over; public static void End(bool onPurpose) { if (Interlocked.Exchange(ref over, 1) == 1) return; Panel480.End(); Board.End(); Dock.End(); Linker.End(); Panel480.Wait(); if (onPurpose || !Form1.StartsWithWindows) try { Config.Set("ended", "yes"); } catch (Exception) { } Log.Note("CoolDeck ended"); Log.End(); }
    public const int Busy = 3; const int Look = 5000, Silent = 6;      // exit code when another one is still working; how often the watcher looks, and how often in a row it may find no sign of life
    // The watcher: starts the working process again if it ends in any way other than "Quit", or if its cooling loop has shown no sign of life for 30 seconds.
    // It counts its own looks and not the time, so that sleep mode does not count as silence.
    static void Watch(string name = "CoolDeck.Watch", string work = "work") {
        bool first; using (var one = new Mutex(true, name, out first)) {
            if (!first) return; int quick = 0; bool closing = false;
            for (;;) {
                int code = -1; bool ended = false; var lived = Stopwatch.StartNew();
                try {
                    using (Process p = Process.Start(new ProcessStartInfo(Exe, work) { UseShellExecute = false })) {
                        int silent = 0;
                        while (!(ended = p.WaitForExit(Look))) {
                            silent = Alive.WaitOne(0) ? 0 : silent + 1; if (silent < Silent) continue;
                            Tell("CoolDeck did not respond any more: started again"); try { p.Kill(); } catch (Exception) { } p.WaitForExit(10000); break;
                        }
                        if (ended) code = p.ExitCode;
                    }
                } catch (Exception e) { Tell("CoolDeck could not be started: " + e.Message); }      // the watcher itself must never end because of this
                if (ended && code == 0) return; if (lived.ElapsedMilliseconds >= 60000) closing = false; string why = ended ? Why(code, ref closing) : null; if (why != null) Tell(why);
                quick = lived.ElapsedMilliseconds < 60000 ? quick + 1 : 0; Thread.Sleep(code == Busy ? 10000 : Math.Min(10000, 1000 + quick * 1000));      // at once, but not every second for hours if it can't start at all
            }
        }
    }
    // What the log says about a working process that has ended, null = nothing. When Windows shuts down or signs out, it ends the process with the first of these two codes, and a new one can't start
    // any more (the second). That is no crash and is noted once. The watcher goes on trying all the same: should Windows stay after all, the cooling is controlled again.
    static string Why(int code, ref bool closing) {
        if (code == 0 || code == Busy) return null; if (code != 0x40010004 && code != unchecked((int)0xC000026B)) return "CoolDeck crashed (" + code + "): started again";
        if (closing) return null; closing = true; return "Windows is shutting down or signing out";
    }
    static void Tell(string what) { try { Mode.Look(); } catch (Exception) { } Log.Note(what); }
    static string Hex(byte[] b, int n) { return BitConverter.ToString(b, 0, n).Replace("-", " "); }
    static string SelfTest() {
        var o = new StringBuilder(); Action<string, bool> t = (name, ok) => o.AppendLine((ok ? "ok    " : "WRONG ") + name);
        const string real = "10 68 05 02 20 08 03 0A FF FF FF FF 0A 00 FF 00 01 64 00 01 56 00 01 56 00 01 56 00 01 0C FC 08 D1 00 00 00 00 F5 16"; // recorded from the DeepCool app
        byte[] m = Linker.Message("rainbow", new byte[] { 255, 255, 255 }, 100, 0x56, 0x0CFC, 0x08D1); m[13] = 0; m[15] = 0; int sum = 0; for (int i = 1; i < 37; i++) sum += m[i]; m[37] = (byte)sum; t("Linker message as recorded", Hex(m, 39) == real);
        var c = Linker.ParseCurve(Linker.UsualCurve); t("curve", c.Count == 5 && Linker.At(c, 10) == 40 && Linker.At(c, 57) == 78 && Linker.At(c, 90) == 100); t("bad curve falls back", Linker.ParseCurve("60:90 50:10").Count == 5);
        int p, f; Linker.Curve = c; Linker.Pump = 10; Linker.Decide(true, 40, out p, out f); t("pump never below " + Linker.PumpMin, p == Linker.PumpMin); Linker.Decide(false, 40, out p, out f); t("no temperature: 100 %", p == 100 && f == 100); Linker.Decide(true, 90, out p, out f); t("too hot: 100 %", p == 100 && f == 100);
        Linker.Decide(true, 40, out p, out f); t("slowly down", f > 90); for (int i = 0; i < 80; i++) Linker.Decide(true, 40, out p, out f); t("then down to the curve", f <= 48 && f >= 46);
        Linker.QuietCurve = Linker.ParseCurve(Linker.UsualQuiet); t("quiet curve", Linker.QuietCurve.Count == 5 && Linker.At(Linker.QuietCurve, 55) == 20 && Linker.At(Linker.QuietCurve, 84) == 100);
        Linker.Pump = 100; Mode.Now = "quiet"; for (int i = 0; i < 80; i++) Linker.Decide(true, 55, out p, out f); t("quiet: slow pump and fans", p == Linker.PumpMin && f == 20); Linker.Decide(false, 40, out p, out f); t("quiet without temperature: 100 %", p == 100 && f == 100);
        Linker.Decide(true, Linker.HotAt, out p, out f); t("quiet and too hot: 100 %", p == 100 && f == 100); Linker.QuietPump = 10; Linker.Decide(true, 40, out p, out f); t("quiet: pump never below " + Linker.PumpMin, p == Linker.PumpMin); Linker.QuietPump = Linker.PumpMin;
        Mode.Now = "performance"; for (int i = 0; i < 80; i++) Linker.Decide(true, 54, out p, out f); t("performance: full pump, usual fans", p == 100 && f == 71); Mode.Now = "normal"; for (int i = 0; i < 80; i++) Linker.Decide(true, 54, out p, out f); t("normal again", p == 100 && f == 71);
        Linker.CaseCurve = Linker.ParseCurve(Linker.UsualCase, Linker.UsualCase); Linker.QuietCaseCurve = Linker.ParseCurve(Linker.UsualQuietCase, Linker.UsualQuietCase); Func<double, double, int> cf = (cpu, gpu) => { int d = 0; for (int i = 0; i < 80; i++) d = Linker.DecideCase(true, cpu, gpu); return d; };
        t("case fans: curves", Linker.CaseCurve.Count == 6 && Linker.QuietCaseCurve.Count == 5 && Linker.ParseCurve("60:90 50:10", Linker.UsualCase).Count == 6); t("case fans: the hotter one counts", cf(40, 70) == 50 && cf(70, 40) == 50); t("case fans: no graphics card temperature: 50 %", cf(40, 0) == 50);
        t("case fans: too hot or no temperature: 100 %", Linker.DecideCase(true, 40, 85) == 100 && Linker.DecideCase(true, 85, 40) == 100 && Linker.DecideCase(false, 40, 40) == 100); Mode.Now = "quiet"; t("case fans: quiet", cf(55, 40) == 20 && cf(55, 80) == 65); Mode.Now = "normal";
        Func<int, bool, bool, int, double, string> after = (secs, ours, answers, rpm, cpu) => { Alarm.Judge(0, false, false, 0, false, 0); string x = ""; for (int i = 0; i <= secs; i++) x = Alarm.Judge(i, ours, answers, rpm, true, cpu); return x; };
        t("alarm: pump", after(7, true, true, 0, 50) == "" && after(8, true, true, 0, 50) == "pump" && after(60, true, true, 2800, 50) == ""); t("alarm: Linker silent", after(29, true, false, 2800, 50) == "" && after(30, true, false, 0, 50) == "cooler"); t("alarm: too hot", after(29, true, true, 2800, 90) == "" && after(30, true, true, 2800, 90) == "hot" && after(60, true, true, 2800, 89) == "");
        Func<int, double, double, string> hot = (secs, cpu, watts) => { Alarm.Judge(0, false, false, 0, false, 0); string x = ""; for (int i = 0; i <= secs; i++) x = Alarm.Judge(i, true, true, 3300, true, cpu, 2400, 2100, watts); return x; };
        t("alarm: hot under a heavy load is normal", hot(900, 95, 156) == "" && hot(60, 95, 120) == ""); t("alarm: hot with little load", hot(29, 92, 119) == "" && hot(30, 92, 119) == "hot" && hot(30, 95, 40) == "hot"); t("alarm: hot without a power reading", hot(29, 95, 0) == "" && hot(30, 95, 0) == "hot" && hot(60, 89, 0) == "");
        hot(60, 95, 156); string cooling = ""; for (int i = 61; i <= 90; i++) cooling += Alarm.Judge(i, true, true, 3300, true, 93, 2400, 2100, 60); t("alarm: the 30 seconds begin when the load ends", cooling == "" && Alarm.Judge(91, true, true, 3300, true, 93, 2400, 2100, 60) == "hot");
        // 27 December 2026 from the log, 20:23 to 20:36: twelve minutes at 95 °C and 156 W, then at most 21 seconds at 90 °C or more in a minute with 107 W
        hot(723, 95, 156); string test = ""; for (int i = 724; i <= 760; i++) test += Alarm.Judge(i, true, true, 3300, true, i <= 744 ? 95 : 80, 2400, 2100, 107); t("alarm: the heavy test of 27 December stays quiet", test == ""); Alarm.Judge(0, false, false, 0, false, 0);
        Alarm.Judge(0, false, false, 0, false, 0); Alarm.Judge(1, true, false, 0, true, 50); t("alarm: sleep does not count", Alarm.Judge(9000, true, false, 0, true, 50) == "" && Alarm.Judge(9019, true, false, 0, true, 50) == "" && Alarm.Judge(9031, true, false, 0, true, 50) == "cooler");
        t("alarm: pump counts before heat", after(60, true, true, 0, 95) == "pump"); t("alarm: not while the DeepCool app is in control", after(60, false, false, 0, 50) == ""); after(20, true, true, 0, 50); t("alarm: over when the pump turns", Alarm.Judge(21, true, true, 2800, true, 50) == "pump" && Alarm.Judge(26, true, true, 2800, true, 50) == "");
        Alarm.Judge(0, false, false, 0, false, 0); string stutter = ""; for (int i = 0; i < 12; i++) stutter = Alarm.Judge(i, true, true, i % 3 == 0 ? 0 : 900, true, 50); t("alarm: pump that starts and stops", stutter == "pump"); Alarm.Judge(0, false, false, 0, false, 0); for (int i = 0; i < 30; i++) if (Alarm.Judge(i, true, true, i == 3 ? 0 : 2800, true, 50) != "") stutter = "wrong"; t("alarm: a single wrong reading does not count", stutter == "pump"); Alarm.Judge(0, false, false, 0, false, 0);
        // fans and slow pump
        Func<int, int, int, int, string> fan = (secs, rpm, fans, cases) => { Alarm.Judge(0, false, false, 0, false, 0); string x = ""; for (int i = 0; i <= secs; i++) x = Alarm.Judge(i, true, true, rpm, true, 50, fans, cases); return x; };
        t("alarm: radiator fans", fan(19, 2800, 0, 680) == "" && fan(20, 2800, 0, 680) == "fans" && fan(90, 2800, 727, 680) == ""); t("alarm: case fans", fan(19, 2800, 727, 0) == "" && fan(20, 2800, 727, 0) == "case"); t("alarm: no such fans, no alarm", fan(90, 2800, -1, -1) == "");
        t("alarm: slow pump", fan(59, 1500, 727, 680) == "" && fan(60, 1500, 727, 680) == "slow" && fan(90, 2000, 727, 680) == ""); t("alarm: the most serious one counts", fan(90, 0, 0, 0) == "pump" && fan(90, 1500, 0, 0) == "fans"); int usually = Alarm.PumpSlow; Alarm.PumpSlow = 0; t("alarm: slow pump switched off", fan(90, 1500, 727, 680) == ""); Alarm.PumpSlow = usually; Alarm.Judge(0, false, false, 0, false, 0);
        // shutdown: from, to = seconds; answered from this second on
        Func<int, int, string, int, int, string> leave = (from, to, what, answered, minutes) => { string x = ""; for (int i = from; i <= to; i++) { string a = Alarm.Leave(i, what, i >= answered, minutes); if (a != "") x += a + (i - from) + " "; } return x; };
        t("shutdown: 5 minutes after the pump alarm, once", leave(1000, 2000, "pump", 9999, 5) == "go300 " && leave(2001, 2002, "", 9999, 5) == ""); t("shutdown: again at the next alarm", leave(2003, 2400, "pump", 9999, 5) == "go300 "); t("shutdown: called off when the pump turns again", leave(2401, 2402, "", 9999, 5) == "" && leave(2403, 2723, "pump", 9999, 5) == "go300 " && leave(2724, 2724, "", 9999, 5) == "stay0 ");
        t("shutdown: called off by opening the window", leave(3000, 3310, "pump", 3305, 5) == "go300 stay305 " && leave(3311, 4000, "pump", 0, 5) == ""); leave(4001, 4002, "", 9999, 5); t("shutdown: not if someone has looked", leave(4003, 5000, "pump", 4013, 5) == ""); leave(5001, 5002, "", 9999, 5);
        t("shutdown: only for the pump, not in a test, not if switched off", leave(5003, 5900, "hot", 9999, 5) == "" && leave(5901, 6500, "test", 9999, 5) == "" && leave(6501, 7200, "pump", 9999, 0) == ""); leave(7201, 7202, "", 9999, 5); leave(7203, 7400, "pump", 9999, 5); t("shutdown: sleep does not count", leave(9000, 9200, "pump", 9999, 5) == ""); leave(9201, 9202, "", 9999, 5);
        string own = ""; string to1 = Linker.OtherCurve("30:20 70:90", Linker.UsualCurve, ref own), to2 = Linker.OtherCurve(to1, Linker.UsualCurve, ref own); t("usual curve and back to the own one", to1 == Linker.UsualCurve && to2 == "30:20 70:90" && own == to2); own = ""; t("usual curve without an own one", Linker.OtherCurve(Linker.UsualCurve, Linker.UsualCurve, ref own) == Linker.UsualCurve && own == "");
        bool same4 = true; for (int i = 0; i < 4; i++) { Linker.SetCurve(i, Linker.ParseCurve(Linker.UsualCurves[i], Linker.UsualCurves[i])); same4 &= Linker.CurveText(i) == Linker.UsualCurves[i]; } t("curves as text", same4);
        Log.Add(50, 40, 60, 2800, 700, 680); Log.Add(60, 44, 80, 2700, 720, 690); string line = Log.Line("quiet", 60, 20, 20); t("log line", line == "quiet;55;60;44;70;60;2750;2700;20;710;20;685;" && line.Split(';').Length == Log.Head.Split(';').Length - 1 && Log.Line("quiet", 0, 0, 0) == null);
        bool four = true; for (int i = 0; i < 4; i++) { var x = Linker.ParseCurve("30:2" + i + " 90:100", Linker.UsualCurves[i]); Linker.SetCurve(i, x); four &= Linker.GetCurve(i) == x && Linker.ParseCurve(Linker.UsualCurves[i], Linker.UsualCurves[i]).Count > 2; } t("four curves", four && Linker.Curve[0].Y == 20 && Linker.QuietCurve[0].Y == 21 && Linker.CaseCurve[0].Y == 22 && Linker.QuietCaseCurve[0].Y == 23);
        byte[] cm = Linker.Message("fixed", new byte[3], 100, 40, 0, 0, 25); int cs = 0; for (int i = 1; i < 37; i++) cs += cm[i]; t("case fans: message", cm[17] == 100 && cm[20] == 40 && cm[23] == 25 && cm[26] == 25 && cm[37] == (byte)cs);
        t("mainboard light", Hex(Board.Colour(1, 1, 2, 3), 22) == "41 05 01 00 00 00 01 00 00 00 00 00 00 00 00 00 01 00 02 01 03 00" && Hex(Board.Prepare(0), 10) == "41 05 01 00 00 00 00 00 01 00" && Hex(Board.Activate(), 5) == "41 21 00 01 00"); t("mainboard light found", FindHid("vid_0b05&pid_1cd2&mi_01"));
        // an answer of a real dock, from the tests of mchose-lite: flowing colours, brightness 3 of 5
        byte[] da = new byte[65]; new byte[] { 0, 0xAA, 7, 2, 0, 0, 0x1E, 1, 4, 6, 1, 2 }.CopyTo(da, 0); byte[] dl = Dock.Light(da); t("mouse dock: answer", dl != null && string.Join(" ", dl) == "1 4 6 1 2 0 0 0 0 0" && string.Join(" ", Dock.Noted("1 4 6 1 2 0 0 0 0 0")) == "1 4 6 1 2 0 0 0 0 0" && Dock.Noted("1 4") == null);
        da[2] = 0x27; t("mouse dock: other messages do not count", Dock.Light(da) == null); t("mouse dock: message", Hex(Dock.Message(0x27, 0, 0, 6, 1, 2, 0, 12, 128, 255, 0), 18) == "00 AA 27 00 00 00 0A 00 00 06 01 02 00 0C 80 FF 00 00" && Dock.Message(7).Length == 65);
        try { t("mouse dock: light now " + Dock.Look(), true); } catch (Exception e) { t("mouse dock: " + (e.InnerException ?? e).Message, false); }
        byte[] k = Panel480.Command(5, 1); t("screen command", k.Length == 46 && k[44] == 0xDE && k[45] == 0); byte[] j; using (Bitmap b = Face.Draw()) j = Panel480.Jpeg(b); var l = Panel480.Picture(j); bool plain = false; for (int i = 0; i < j.Length - 1; i++) if (j[i] == 0xFF && j[i + 1] == 0xC0) plain = true;
        var back = new MemoryStream(); for (int i = 1; i < l.Count - 1; i++) back.Write(l[i], 7, 505); byte[] r = back.ToArray(); bool same = true; for (int i = 0; i < j.Length; i++) same &= r[i] == j[i]; t("picture: " + j.Length + " bytes, " + l.Count + " packets, baseline " + plain, plain && same);
        try { using (var s = Sensors.Connect()) { string a = Sensors.Ask(s, 1, "GET_SENSOR_SNAPSHOT"); bool good = Sensors.Read(a); t("temperatures: cpu " + Sensors.Cpu + " " + Sensors.CpuLoad + " %, " + Sensors.CpuPower + " W, memory " + Sensors.Ram + " %, gpu " + Sensors.Gpu + " " + Sensors.GpuLoad + " %", good && Sensors.Fresh && Sensors.CpuPower > 0 && Sensors.Ram > 0); Thread.Sleep(6500); t("frozen values count as old", Sensors.Read(a) && !Sensors.Fresh); Sensors.Read(Sensors.Ask(s, 2, "GET_SENSOR_SNAPSHOT")); t("fresh again", Sensors.Fresh); } } catch (Exception e) { t("sensor service: " + e.Message, false); }
        bool off = false; string w1 = Why(1073807364, ref off), w2 = Why(-1073741205, ref off), w3 = Why(-1, ref off); t("watcher: a shutdown is no crash, noted once", w1 == "Windows is shutting down or signing out" && w2 == null && w3 == "CoolDeck crashed (-1): started again" && Why(0, ref off) == null && Why(Busy, ref off) == null);
        t("Linker found", FindHid("vid_3633&pid_002d")); o.AppendLine(Usb.Find(new Guid("1D4B2365-4749-48EA-B38A-7C6FDDDD7E26"), "vid_3633&pid_0027") != null ? "ok    cooler screen found" : "note  cooler screen not found"); return o.ToString();      // the cooling works without it
    }
    static bool FindHid(string ids) { Guid g; Usb.HidD_GetHidGuid(out g); return Usb.Find(g, ids) != null; }
    [STAThread] static int Main(string[] a) {
        Application.EnableVisualStyles(); string what = a.Length == 0 ? "" : a[0];
        try {
            if (what == "work" || what.EndsWith("preview") || what == "selftest") Config.Load();      // the watcher needs none, so nothing about them can stop it
            switch (what) {
                case "work": if (a.Length > 1 && a[1] == "early") return Early.Work(); Work(); return Environment.ExitCode;
                case "run": Watch(); break;
                case "early": Watch("CoolDeck.EarlyWatch", "work early"); break;
                case "send": { string r = Send(string.Join(" ", a, 1, a.Length - 1), 2000); Console.Out.Write(r); Console.Out.Flush(); return r.StartsWith("ok") ? 0 : 1; }
                case "selftest": { string r = SelfTest(); Console.Out.Write(r); Console.Out.Flush(); return r.Contains("WRONG") ? 1 : 0; }
                case "alarm-preview": using (Bitmap b = Face.Warn(a[2], true)) b.Save(a[1], ImageFormat.Png); break;
                case "preview": Linker.Load(); if (a.Length > 3) Linker.Load(a[3]); for (int i = 0; i < 59; i++) Sensors.Remember(56 + 7 * Math.Sin(i / 6.0), 30 + 18 * Math.Sin(i / 3.0) * Math.Sin(i / 7.0), 85 + 20 * Math.Sin(i / 4.0), 46 + i / 30.0); /* made-up past */ try { using (var s = Sensors.Connect()) Sensors.Read(Sensors.Ask(s, 1, "GET_SENSOR_SNAPSHOT")); } catch (Exception) { } using (Bitmap b = Face.Draw()) b.Save(a[1], ImageFormat.Png); if (a.Length > 2) using (var f = new Form1()) using (Bitmap b = f.Shot()) b.Save(a[2], ImageFormat.Png); break;
                default: try { Send("show", 300); } catch (Exception) { Process.Start(Exe, "run"); Send("show", 8000); } break;
            }
            return 0;
        } catch (Exception e) { if (what == "send" || what == "work") { Console.Out.Write("error " + e.Message); Console.Out.Flush(); } else MessageBox.Show(e.Message, "CoolDeck"); return 1; }
    }
}
