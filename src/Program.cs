// TempMonitor - lightweight always-on-top CPU/GPU temperature and fan overlay.
// Uses LibreHardwareMonitorLib (MPL-2.0) for sensor access. Requires admin
// rights (kernel driver) to read CPU temperature sensors.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Media;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using LibreHardwareMonitor.Hardware;

namespace TempMonitor
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // Global\ so the mutex spans logon sessions: a Local\ mutex let an
            // instance surviving from a previous session coexist with a fresh
            // one, and the two would spawn overlapping OpenRGB detections whose
            // colliding SMBus traffic wedged an ENE DRAM RGB controller.
            bool createdNew;
            Mutex mutex = new Mutex(true, "Global\\TempMonitor_SingleInstance", out createdNew);
            if (!createdNew)
                return;
            GC.KeepAlive(mutex);

            // Without these an unhandled exception kills the process with no
            // trace in error.txt.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { LogCrash("UI thread", e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { LogCrash("fatal", e.ExceptionObject); };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new OverlayForm());
        }

        private static void LogCrash(string where, object ex)
        {
            try
            {
                Log.Append("error.txt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + where + "] " + ex, true);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- config
    internal sealed class Config
    {
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly string _path;

        public Config()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TempMonitor");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "config.txt");
            try
            {
                if (File.Exists(_path))
                {
                    foreach (string line in File.ReadAllLines(_path))
                    {
                        int i = line.IndexOf('=');
                        if (i > 0)
                            _values[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                    }
                }
            }
            catch { }
        }

        public void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (KeyValuePair<string, string> kv in _values)
                    sb.AppendLine(kv.Key + "=" + kv.Value);
                File.WriteAllText(_path, sb.ToString());
            }
            catch { }
        }

        public int GetInt(string key, int fallback)
        {
            string s;
            int v;
            if (_values.TryGetValue(key, out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                return v;
            return fallback;
        }

        // Drops learned fanmax.* values above the sanity caps (older builds
        // learned garbage such as 58695 / 175953 rpm) and keys for fans that
        // are no longer shown. Returns true if any value was removed.
        public bool RemoveBadFanMax()
        {
            const string prefix = "fanmax.";
            List<string> bad = new List<string>();
            foreach (KeyValuePair<string, string> kv in _values)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string name = kv.Key.Substring(prefix.Length);
                if (!name.StartsWith("GPU", StringComparison.Ordinal) &&
                    Array.IndexOf(SensorReader.KnownFans, name) < 0)
                {
                    bad.Add(kv.Key);
                    continue;
                }
                long v;
                if (long.TryParse(kv.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) &&
                    v > SensorReader.FanCap(name))
                    bad.Add(kv.Key);
            }
            foreach (string k in bad)
                _values.Remove(k);
            return bad.Count > 0;
        }

        public string GetString(string key, string fallback)
        {
            string s;
            return _values.TryGetValue(key, out s) ? s : fallback;
        }

        public void Set(string key, object value)
        {
            _values[key] = Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }

    // ------------------------------------------------------------- snapshot
    internal sealed class Snapshot
    {
        public float? CpuTemp;
        public float? GpuTemp;
        public float? CpuLoad;   // percent
        public float? GpuLoad;   // percent
        public float? RamLoad;   // percent
        public float? RamUsedGb;
        public List<KeyValuePair<string, int>> Fans = new List<KeyValuePair<string, int>>();
        public string Error;
        public int MbSeq;        // count of motherboard fan refreshes (ok or failed) at snapshot time
        public bool MbFailed;    // the latest motherboard refresh threw
        public string MbRaw;     // every motherboard fan channel unfiltered, or "fail"
        public List<string> MbZero = new List<string>(); // known fans reading exactly 0
    }

    // Monotonic milliseconds (immune to wall-clock jumps and sleep/resume).
    internal static class Clock
    {
        private static readonly Stopwatch Sw = Stopwatch.StartNew();
        public static long Ms { get { return Sw.ElapsedMilliseconds; } }
    }

    // Best-effort append-only logs under %APPDATA%\TempMonitor. Never throws.
    internal static class Log
    {
        private const long MaxBytes = 5L * 1024 * 1024;

        public static void Append(string file, string line, bool rotate)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TempMonitor");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, file);
                if (rotate)
                {
                    FileInfo fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string old = Path.Combine(dir, Path.GetFileNameWithoutExtension(file) + ".1" + Path.GetExtension(file));
                        if (File.Exists(old))
                            File.Delete(old);
                        File.Move(path, old);
                    }
                }
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------- fan tracker
    // About 1% of motherboard fan reads are bad (all zero, or junk), so the
    // overlay holds the last good rpm and only calls a fan stopped once it has
    // had no valid reading for a full minute, or sooner when it reads exactly 0
    // while every other fan reads fine. The time is always passed in.
    internal sealed class FanTracker
    {
        public const long HoldMs = 60000;
        public const int HoldReads = 3;
        public const int IsolatedReads = 2;

        public enum FanState { Ok, Checking, Stopped }

        public sealed class FanRow
        {
            public string Name;
            public int Rpm;        // -1 = never had a valid reading
            public FanState State;
            public long ZeroMs;    // how long a Stopped fan has been at 0
        }

        private sealed class Track
        {
            public string Name;
            public int LastGood = -1;
            public long BadSinceMs = -1; // -1 = no bad streak running
            public int BadCount;
            public int IsolatedCount;    // lone exact zeros within the bad streak
        }

        private readonly List<Track> _tracks = new List<Track>();

        public FanTracker(string[] names)
        {
            foreach (string name in names)
            {
                Track t = new Track();
                t.Name = name;
                _tracks.Add(t);
            }
        }

        // Call once per motherboard refresh with the readings that passed FanSane
        // and the names of the fans that read exactly 0.
        public void Update(List<KeyValuePair<string, int>> valid, List<string> zero, long nowMs)
        {
            int[] rpms = new int[_tracks.Count];
            int missing = 0;
            for (int i = 0; i < _tracks.Count; i++)
            {
                foreach (KeyValuePair<string, int> f in valid)
                    if (f.Key == _tracks[i].Name && f.Value > 0) { rpms[i] = f.Value; break; }
                if (rpms[i] <= 0)
                    missing++;
            }
            for (int i = 0; i < _tracks.Count; i++)
            {
                Track t = _tracks[i];
                if (rpms[i] > 0)
                {
                    t.LastGood = rpms[i];
                    t.BadSinceMs = -1;
                    t.BadCount = 0;
                    t.IsolatedCount = 0;
                }
                else
                {
                    if (t.BadSinceMs < 0) t.BadSinceMs = nowMs;
                    t.BadCount++;
                    if (missing == 1 && zero.Contains(t.Name))
                        t.IsolatedCount++;
                }
            }
        }

        public List<FanRow> View(long nowMs)
        {
            List<FanRow> rows = new List<FanRow>();
            foreach (Track t in _tracks)
            {
                FanRow row = new FanRow();
                row.Name = t.Name;
                row.Rpm = t.LastGood;
                if (t.BadSinceMs < 0)
                    row.State = t.LastGood < 0 ? FanState.Checking : FanState.Ok;
                else if (t.IsolatedCount < IsolatedReads &&
                    (nowMs - t.BadSinceMs < HoldMs || t.BadCount < HoldReads))
                    row.State = FanState.Checking;
                else
                {
                    row.State = FanState.Stopped;
                    row.Rpm = 0;
                    row.ZeroMs = nowMs - t.BadSinceMs;
                }
                rows.Add(row);
            }
            return rows;
        }

        // m:ss, or h:mm:ss from one hour up.
        public static string FormatTimer(long ms)
        {
            long s = ms / 1000;
            if (s >= 3600)
                return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", s / 3600, s / 60 % 60, s % 60);
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", s / 60, s % 60);
        }
    }

    // ------------------------------------------------------- case fan alert
    // The chip has stopped the case fan header by itself at normal
    // temperatures while everything else ran, which the hot-CPU alarm misses.
    internal static class CaseFanRule
    {
        public const long AlertMs = 30000;

        // True when the case fans alone are stopped. If the CPU fan or the pump
        // is stopped too it is a chip read fault, not this.
        public static bool Stopped(List<FanTracker.FanRow> rows)
        {
            bool caseStopped = false, cpuOk = false, pumpOk = false;
            foreach (FanTracker.FanRow r in rows)
            {
                bool stopped = r.State == FanTracker.FanState.Stopped;
                if (r.Name == "Case Fans")
                    caseStopped = stopped && r.ZeroMs >= AlertMs;
                else if (r.Name == "CPU Fan")
                    cpuOk = !stopped;
                else if (r.Name == "AIO Pump")
                    pumpOk = !stopped;
            }
            return caseStopped && cpuOk && pumpOk;
        }
    }

    // Formats and compares the chip register snapshots written to fanregs.log.
    internal static class ChipDump
    {
        // Rows of 16 registers starting at multiples of 16: "0800: 01 20 ...".
        public static string FormatRows(SortedDictionary<int, byte> regs)
        {
            List<string> rows = new List<string>();
            int last = -1;
            foreach (int addr in regs.Keys)
            {
                int start = addr & ~15;
                if (start == last)
                    continue;
                last = start;
                StringBuilder sb = new StringBuilder(start.ToString("X4", CultureInfo.InvariantCulture)).Append(':');
                for (int i = 0; i < 16; i++)
                {
                    byte v;
                    sb.Append(' ').Append(regs.TryGetValue(start + i, out v)
                        ? v.ToString("X2", CultureInfo.InvariantCulture) : "--");
                }
                rows.Add(sb.ToString());
            }
            return string.Join(Environment.NewLine, rows.ToArray());
        }

        // "0x800 01->00, 0x809 64->00" or "none", over addresses in both.
        public static string Diff(SortedDictionary<int, byte> before, SortedDictionary<int, byte> after)
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<int, byte> kv in before)
            {
                byte v;
                if (!after.TryGetValue(kv.Key, out v) || v == kv.Value)
                    continue;
                sb.Append(sb.Length > 0 ? ", " : "").AppendFormat(CultureInfo.InvariantCulture,
                    "0x{0:X3} {1:X2}->{2:X2}", kv.Key, kv.Value, v);
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }
    }

    // ---------------------------------------------------------- sensor loop
    internal sealed class SensorReader : IDisposable
    {
        private readonly Thread _thread;
        private volatile bool _stop;
        public Action<Snapshot> OnSnapshot; // invoked on reader thread

        // The Nuvoton NCT6701D returns 0 rpm for every fan after an LHM
        // instance has been open for a few seconds (library bug, a fresh
        // instance always reads correctly). Workaround: motherboard fans are
        // read through a short-lived instance recreated on a slower cadence.
        private volatile List<KeyValuePair<string, int>> _mbFans = new List<KeyValuePair<string, int>>();
        private volatile int _mbSeq; // bumped after every refresh, successful or not
        private volatile bool _mbFailed;
        private volatile string _mbRaw;
        private volatile List<string> _mbZero = new List<string>();

        // Chip register dumps asked for by the overlay, served by the sensor
        // thread. The queue is locked; the baseline is sensor thread only.
        private sealed class DumpRequest
        {
            public string Reason;
            public int Attempts;
        }
        private const int MaxDumpQueue = 4;
        private const int MaxDumpAttempts = 3;
        private readonly Queue<DumpRequest> _dumps = new Queue<DumpRequest>();
        private SortedDictionary<int, byte> _baseline;

        // The motherboard fans actually fitted, in display order.
        public static readonly string[] KnownFans = { "CPU Fan", "CPU Opt Fan", "Case Fans", "AIO Pump" };

        // Readings above these are sensor garbage (seen: 58695, 175953 rpm).
        // Real motherboard maxima are about 2096 (fans) and 3150 (pump).
        public static int FanCap(string name)
        {
            if (name.StartsWith("GPU", StringComparison.Ordinal))
                return 5000;
            return name == "AIO Pump" ? 3450 : 2400;
        }

        private const int MbFanMin = 200; // lower motherboard readings are junk too

        public static bool FanSane(string name, int rpm)
        {
            if (rpm > FanCap(name))
                return false;
            return name.StartsWith("GPU", StringComparison.Ordinal) || rpm >= MbFanMin;
        }

        public SensorReader()
        {
            _thread = new Thread(Run);
            _thread.IsBackground = true;
            _thread.Priority = ThreadPriority.Normal;
        }

        // Started explicitly after OnSnapshot is wired up, so an init error
        // raised in the first milliseconds isn't reported into a null handler
        // and silently lost.
        public void Start()
        {
            _thread.Start();
        }

        public void RequestChipDump(string reason)
        {
            lock (_dumps)
            {
                if (_dumps.Count >= MaxDumpQueue)
                    return;
                DumpRequest r = new DumpRequest();
                r.Reason = reason;
                _dumps.Enqueue(r);
            }
        }

        private void Run()
        {
            try { RunCore(); }
            catch (Exception ex)
            {
                LogError(ex);
                Snapshot err = new Snapshot();
                err.Error = "Sensor thread died: " + ex.Message;
                Report(err);
            }
        }

        private void RunCore()
        {
            Computer computer = null;
            try
            {
                WriteMarker("initializing sensors " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                computer = new Computer();
                computer.IsCpuEnabled = true;
                computer.IsGpuEnabled = true;
                computer.IsMemoryEnabled = true;
                computer.IsControllerEnabled = true;
                computer.Open();
            }
            catch (Exception ex)
            {
                LogError(ex);
                Snapshot err = new Snapshot();
                err.Error = "Sensor init failed: " + ex.Message;
                Report(err);
                return;
            }

            int cycle = 0;
            while (!_stop)
            {
                if (cycle % 5 == 0) // every 10 s
                    RefreshMotherboardFans();

                Snapshot snap = new Snapshot();
                try
                {
                    snap.MbSeq = _mbSeq;
                    snap.MbFailed = _mbFailed;
                    snap.MbRaw = _mbRaw;
                    snap.MbZero = _mbZero;
                    snap.Fans.AddRange(_mbFans);
                    Read(computer, snap);
                }
                catch (Exception ex)
                {
                    snap.Error = ex.Message;
                }
                Report(snap);

                if (cycle % 15 == 0)
                    Dump(computer, snap);
                cycle++;

                for (int i = 0; i < 20 && !_stop; i++)
                    Thread.Sleep(100);
            }

            try { computer.Close(); }
            catch { }
        }

        // Overwrites sensors.txt with a one-line stage marker so a hang during
        // library init is distinguishable from a throw (error.txt) after the fact.
        private static void WriteMarker(string text)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TempMonitor");
                File.WriteAllText(Path.Combine(dir, "sensors.txt"), text + Environment.NewLine);
            }
            catch { }
        }

        private static void LogError(Exception ex)
        {
            try
            {
                Log.Append("error.txt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + ex, true);
            }
            catch { }
        }

        private void Report(Snapshot snap)
        {
            Action<Snapshot> h = OnSnapshot;
            if (h != null)
                h(snap);
        }

        private static void Read(Computer computer, Snapshot snap)
        {
            IHardware bestGpu = null;
            int bestScore = -1;

            foreach (IHardware hw in computer.Hardware)
            {
                hw.Update();
                foreach (IHardware sub in hw.SubHardware)
                    sub.Update();

                if (hw.HardwareType == HardwareType.Cpu)
                {
                    snap.CpuTemp = PickTemp(hw, snap.CpuTemp,
                        new string[] { "Core (Tctl/Tdie)", "CPU Package", "Package", "Core Average" });
                    snap.CpuLoad = PickSensor(hw, SensorType.Load, "CPU Total", snap.CpuLoad);
                }

                if (hw.HardwareType == HardwareType.Memory)
                {
                    snap.RamLoad = PickSensor(hw, SensorType.Load, "Memory", snap.RamLoad);
                    snap.RamUsedGb = PickSensor(hw, SensorType.Data, "Memory Used", snap.RamUsedGb);
                }

                bool isGpu = hw.HardwareType == HardwareType.GpuNvidia
                          || hw.HardwareType == HardwareType.GpuAmd
                          || hw.HardwareType == HardwareType.GpuIntel;
                if (isGpu)
                {
                    // Prefer the discrete card over an integrated GPU: a "GPU Core"
                    // temperature sensor and physical fans are strong indicators.
                    int score = 0;
                    foreach (ISensor s in hw.Sensors)
                    {
                        if (s.SensorType == SensorType.Temperature && s.Value.HasValue &&
                            string.Equals(s.Name, "GPU Core", StringComparison.OrdinalIgnoreCase))
                            score |= 2;
                        if (s.SensorType == SensorType.Fan)
                            score |= 1;
                    }
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestGpu = hw;
                    }
                }
                else
                {
                    CollectFans(hw, snap, "", false);
                    foreach (IHardware sub in hw.SubHardware)
                        CollectFans(sub, snap, "", false);
                }
            }

            if (bestGpu != null)
            {
                snap.GpuTemp = PickTemp(bestGpu, null, new string[] { "GPU Core" });
                snap.GpuLoad = PickSensor(bestGpu, SensorType.Load, "GPU Core", null);
                CollectFans(bestGpu, snap, "", true); // sensor names already start with "GPU"
            }
        }

        private static float? PickSensor(IHardware hw, SensorType type, string name, float? current)
        {
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType == type && s.Value.HasValue &&
                    string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                    return s.Value.Value;
            }
            return current;
        }

        private void RefreshMotherboardFans()
        {
            Computer mini = null;
            try
            {
                mini = new Computer();
                mini.IsMotherboardEnabled = true;
                mini.Open();
                List<KeyValuePair<string, int>> fans = new List<KeyValuePair<string, int>>();
                StringBuilder raw = new StringBuilder();
                List<string> zero = new List<string>();
                foreach (IHardware hw in mini.Hardware)
                {
                    hw.Update();
                    CollectFansInto(hw, fans, raw, zero);
                    foreach (IHardware sub in hw.SubHardware)
                    {
                        sub.Update();
                        CollectFansInto(sub, fans, raw, zero);
                    }
                }
                _mbFans = fans;
                _mbRaw = raw.ToString();
                _mbZero = zero;
                _mbFailed = false;
                _mbSeq++;
            }
            catch
            {
                // Still advance: every known fan then counts as missing, so
                // the alarm keeps evaluating instead of freezing on stale data.
                _mbFans = new List<KeyValuePair<string, int>>();
                _mbFailed = true;
                _mbRaw = "fail";
                _mbZero = new List<string>();
                _mbSeq++;
            }
            if (!_mbFailed)
                ServeChipDump(mini);
            // Deliberately NOT calling mini.Close(): the library's kernel-driver
            // layer is a process-wide singleton and Close() tears it down for the
            // long-lived main instance too (CPU reads start throwing). Abandoned
            // instances hold no unmanaged per-instance state and are GC'd.
            GC.KeepAlive(mini);
        }

        // Serves at most one queued dump per refresh, to keep chip traffic low.
        // Never throws: a failed dump must not disturb the fan readings.
        private void ServeChipDump(Computer mini)
        {
            try
            {
                DumpRequest request;
                lock (_dumps)
                {
                    if (_dumps.Count == 0)
                        return;
                    request = _dumps.Peek();
                }
                request.Attempts++;
                string error;
                try { error = WriteChipDump(mini, request.Reason); }
                catch (Exception ex) { error = ex.Message; }
                if (error != null && request.Attempts < MaxDumpAttempts)
                    return;
                lock (_dumps)
                    _dumps.Dequeue();
                if (error != null)
                    Log.Append("fanregs.log", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + request.Reason +
                        " dump failed " + MaxDumpAttempts + " times: " + error, true);
            }
            catch { }
        }

        // Reads the fan registers under the ISA bus mutex and logs them. Only
        // reads: no chip setting is ever changed. Returns null on success, else
        // why nothing was logged.
        private string WriteChipDump(Computer mini, string reason)
        {
            Func<ushort, byte> readByte = FindChipReader(mini);
            if (readByte == null)
                return "NCT6701D not found";

            Type mutexes = typeof(Computer).Assembly.GetType("LibreHardwareMonitor.Hardware.Mutexes", true);
            BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo wait = mutexes.GetMethod("WaitIsaBus", flags);
            MethodInfo release = mutexes.GetMethod("ReleaseIsaBus", flags);
            if (!(bool)wait.Invoke(null, new object[] { 500 }))
                return "ISA bus mutex busy";

            SortedDictionary<int, byte> regs = new SortedDictionary<int, byte>();
            int vendor;
            try
            {
                vendor = VendorId(readByte);
                if (vendor == 0 || vendor == 0xFFFF)
                    return "vendor ID check failed: 0x" + vendor.ToString("X4");
                ReadRegisters(readByte, regs, 0x800, 0x87F); // case fans
                ReadRegisters(readByte, regs, 0x200, 0x27F); // CPU fan, to compare
                ReadRegisters(readByte, regs, 0x073, 0x07F); // temperatures
                int after = VendorId(readByte);
                if (after != vendor)
                    return "vendor ID changed during the read: 0x" + after.ToString("X4");
            }
            finally
            {
                release.Invoke(null, null);
            }

            StringBuilder sb = new StringBuilder();
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append(' ').Append(reason)
                .Append(" vendor=0x").Append(vendor.ToString("X4"));
            sb.Append(Environment.NewLine).Append(ChipDump.FormatRows(regs));
            if (reason == "baseline")
                _baseline = regs;
            else
                sb.Append(Environment.NewLine).Append(_baseline == null ? "no baseline this run"
                    : "changed since baseline: " + ChipDump.Diff(_baseline, regs));
            Log.Append("fanregs.log", sb.ToString(), true);
            return null;
        }

        private static int VendorId(Func<ushort, byte> readByte)
        {
            return (readByte(0x804F) << 8) | readByte(0x004F);
        }

        private static void ReadRegisters(Func<ushort, byte> readByte, SortedDictionary<int, byte> regs,
            int first, int last)
        {
            for (int addr = first; addr <= last; addr++)
                regs[addr] = readByte((ushort)addr);
        }

        // The library's own register read method for the SuperIO chip, or null.
        private static Func<ushort, byte> FindChipReader(Computer computer)
        {
            BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (IHardware hw in computer.Hardware)
            {
                List<IHardware> all = new List<IHardware>();
                all.Add(hw);
                all.AddRange(hw.SubHardware);
                foreach (IHardware h in all)
                {
                    if (h.GetType().FullName != "LibreHardwareMonitor.Hardware.Motherboard.SuperIOHardware")
                        continue;
                    FieldInfo field = h.GetType().GetField("_superIO", flags);
                    object io = field == null ? null : field.GetValue(h);
                    if (io == null || io.GetType().FullName != "LibreHardwareMonitor.Hardware.Motherboard.Lpc.Nct677X")
                        continue;
                    PropertyInfo name = io.GetType().GetProperty("Chip", flags);
                    if (name == null || name.GetValue(io, null).ToString() != "NCT6701D")
                        continue;
                    return (Func<ushort, byte>)Delegate.CreateDelegate(typeof(Func<ushort, byte>), io,
                        io.GetType().GetMethod("ReadByte", flags, null, new Type[] { typeof(ushort) }, null));
                }
            }
            return null;
        }

        private static void CollectFansInto(IHardware hw, List<KeyValuePair<string, int>> fans,
            StringBuilder raw, List<string> zero)
        {
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType != SensorType.Fan)
                    continue;
                raw.Append(raw.Length > 0 ? "," : "").Append(s.Name.Replace("Fan ", "")).Append('=')
                    .Append(s.Value.HasValue ? ((int)s.Value.Value).ToString(CultureInfo.InvariantCulture) : "n/a");
                if (!s.Value.HasValue)
                    continue;
                int rpm = (int)s.Value.Value;
                string name = FriendlyFanName(s.Name);
                if (name != null && s.Value.Value == 0f)
                    zero.Add(name);
                if (name != null && FanSane(name, rpm) && fans.Count < 16)
                    fans.Add(new KeyValuePair<string, int>(name, rpm));
            }
        }

        // Header names for this board (ASUS X870 MAX GAMING WIFI7): the Nuvoton
        // chip only reports generic indices. #2 = CPU_FAN, #5 = CPU_OPT, #4 =
        // chassis fan 3 (all four tower fans), #7 = AIO_PUMP; the other headers are empty and return
        // null (not shown). Adjust here and in KnownFans if fans get replugged.
        private static string FriendlyFanName(string name)
        {
            switch (name)
            {
                case "Fan #2": return "CPU Fan";
                case "Fan #5": return "CPU Opt Fan";
                case "Fan #4": return "Case Fans";
                case "Fan #7": return "AIO Pump";
                default: return null;
            }
        }

        private static float? PickTemp(IHardware hw, float? current, string[] preferredNames)
        {
            float? preferred = null;
            float? max = null;
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType != SensorType.Temperature || !s.Value.HasValue)
                    continue;
                float v = s.Value.Value;
                if (v <= 0f || v >= 128f)
                    continue;
                if (!max.HasValue || v > max.Value)
                    max = v;
                for (int i = 0; i < preferredNames.Length; i++)
                {
                    if (string.Equals(s.Name, preferredNames[i], StringComparison.OrdinalIgnoreCase))
                    {
                        if (!preferred.HasValue || v > preferred.Value)
                            preferred = v;
                    }
                }
            }
            float? result = preferred.HasValue ? preferred : max;
            if (!result.HasValue)
                return current;
            if (current.HasValue && current.Value > result.Value)
                return current;
            return result;
        }

        // GPU fans keep their sensor names and 0 rpm readings; anything else is
        // limited to the known motherboard fans.
        private static void CollectFans(IHardware hw, Snapshot snap, string prefix, bool isGpu)
        {
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType != SensorType.Fan || !s.Value.HasValue)
                    continue;
                int rpm = (int)s.Value.Value;
                string name = isGpu ? prefix + s.Name : FriendlyFanName(s.Name);
                if (name == null)
                    continue; // empty motherboard fan header
                if (!FanSane(name, rpm))
                    continue; // impossible reading
                if (snap.Fans.Count < 16)
                    snap.Fans.Add(new KeyValuePair<string, int>(name, rpm));
            }
        }

        // Diagnostic snapshot of everything the sensor library sees, written to
        // %APPDATA%\TempMonitor\sensors.txt every ~30 s.
        private static void Dump(Computer computer, Snapshot snap)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("dump " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                foreach (IHardware hw in computer.Hardware)
                    DumpHardware(sb, hw, "");
                sb.AppendLine(string.Format("snapshot: cpu={0} gpu={1} cpuload={2} gpuload={3} ramload={4} ramused={5} fans={6} err={7}",
                    snap.CpuTemp, snap.GpuTemp, snap.CpuLoad, snap.GpuLoad,
                    snap.RamLoad, snap.RamUsedGb, snap.Fans.Count,
                    snap.Error == null ? "none" : snap.Error));
                foreach (KeyValuePair<string, int> f in snap.Fans)
                    sb.AppendLine("  shown: " + f.Key + " = " + f.Value + " rpm");
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TempMonitor");
                File.WriteAllText(Path.Combine(dir, "sensors.txt"), sb.ToString());
            }
            catch { }
        }

        private static void DumpHardware(StringBuilder sb, IHardware hw, string indent)
        {
            sb.AppendLine(indent + "[" + hw.HardwareType + "] " + hw.Name);
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType == SensorType.Temperature || s.SensorType == SensorType.Fan ||
                    s.SensorType == SensorType.Load || s.SensorType == SensorType.Data)
                    sb.AppendLine(indent + "  " + s.SensorType + " \"" + s.Name + "\" = " +
                        (s.Value.HasValue ? s.Value.Value.ToString("0.0", CultureInfo.InvariantCulture) : "n/a"));
            }
            foreach (IHardware sub in hw.SubHardware)
                DumpHardware(sb, sub, indent + "  ");
        }

        public void Dispose()
        {
            _stop = true;
        }
    }

    // ------------------------------------------------------------- rgb link
    // Optional OpenRGB tie-in: LEDs turn red while a temperature alert is
    // active, and the user's saved OpenRGB profile is restored when it clears
    // (also applied once at startup). Runs the OpenRGB CLI hidden on state
    // transitions only - nothing stays resident.
    internal static class RgbControl
    {
        private static Process _proc;

        public static string ExePath = "C:\\Program Files\\OpenRGB\\OpenRGB.exe";

        public static bool Available()
        {
            return File.Exists(ExePath);
        }

        public static void ApplyProfile(string name)
        {
            string resolved = ResolveProfile(name);
            if (resolved != null)
                Run("--profile \"" + resolved + "\"");
        }

        public static void ApplyColor(string hexRrggbb)
        {
            Run("--mode static --color " + hexRrggbb);
        }

        // Falls back to the most recently saved OpenRGB profile when the
        // configured name doesn't exist.
        private static string ResolveProfile(string name)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenRGB");
                if (File.Exists(Path.Combine(dir, name + ".orp")))
                    return name;
                string best = null;
                DateTime bestTime = DateTime.MinValue;
                foreach (string f in Directory.GetFiles(dir, "*.orp"))
                {
                    DateTime t = File.GetLastWriteTimeUtc(f);
                    if (t > bestTime) { bestTime = t; best = f; }
                }
                return best == null ? null : Path.GetFileNameWithoutExtension(best);
            }
            catch { return null; }
        }

        // Every OpenRGB launch runs a full ~7 s device detection that probes the
        // motherboard SMBus and the GPU's I2C bus. Killing it mid-detection (the
        // old behaviour) or launching it often is suspected of wedging the fan
        // controllers, so: never kill, never overlap, at most one launch per
        // MinLaunchGapSeconds, and none while a fan alarm is active. The latest
        // requested args are held as pending and launched by Pump().
        private const int MinLaunchGapSeconds = 120;
        private static string _pendingArgs;
        private static long _lastLaunchMs;
        private static bool _launchedOnce;

        public static volatile bool Suppressed; // set while a fan-stop alarm is active
        public static string Context = "";      // extra text for rgb.log (EMA temps)

        private static void Run(string args)
        {
            _pendingArgs = args; // latest request wins
            Pump();
        }

        public static void ClearPending()
        {
            _pendingArgs = null;
        }

        private static bool OpenRgbRunning()
        {
            Process[] procs = null;
            try
            {
                procs = Process.GetProcessesByName("OpenRGB");
                return procs.Length > 0;
            }
            catch { return true; } // can't tell: be conservative
            finally
            {
                if (procs != null)
                    foreach (Process p in procs)
                        try { p.Dispose(); } catch { }
            }
        }

        // Called from the UI thread on every snapshot.
        public static void Pump()
        {
            try
            {
                if (_pendingArgs == null || Suppressed)
                    return;
                if (_proc != null)
                {
                    if (!_proc.HasExited)
                        return; // never interrupt or overlap a running detection
                    try { _proc.Dispose(); } catch { }
                    _proc = null;
                }
                if (_launchedOnce && Clock.Ms - _lastLaunchMs < MinLaunchGapSeconds * 1000L)
                    return;
                if (OpenRgbRunning())
                    return; // someone else's detection is in flight; keep pending

                string args = _pendingArgs;
                _pendingArgs = null;
                _lastLaunchMs = Clock.Ms; // also throttles failed launches
                _launchedOnce = true;
                Log.Append("rgb.log", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                    " launch args=[" + args + "] " + Context, true);
                ProcessStartInfo psi = new ProcessStartInfo(ExePath, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                _proc = Process.Start(psi);
            }
            catch { }
        }
    }

    // -------------------------------------------------------------- overlay
    internal sealed class OverlayForm : Form
    {
        private const int WarnRearmDelta = 5; // deg C below limit before popup re-arms

        private readonly Config _config;
        private readonly SensorReader _reader;
        private readonly NotifyIcon _tray;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _monitorMenu;
        private readonly ToolStripMenuItem _popupItem;
        private readonly ToolStripMenuItem _startupItem;
        private readonly Font _bigFont = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        private readonly Font _smallFont = new Font("Segoe UI", 8.25f, FontStyle.Regular);

        private Snapshot _snap;
        private bool _cpuAlertArmed = true;
        private bool _gpuAlertArmed = true;
        private AlertForm _alert;

        // Fan % is current rpm vs the highest rpm ever observed for that fan
        // (the SuperIO chip doesn't report a rated max). Learned maxes are
        // persisted as "fanmax.<name>" config keys; saves are throttled so
        // slow upward creep during the first ramp doesn't hammer the disk.
        private bool _fanMaxDirty;
        private DateTime _fanMaxSaved = DateTime.MinValue;

        private ToolStripMenuItem _rgbItem; // null when OpenRGB isn't installed

        // LEDs as a 4-level temperature gauge: blue / green / yellow / red.
        // Band boundaries come from config (rgbcpubands / rgbgpubands, three
        // rising values each); the higher of the CPU and GPU bands wins. A
        // band change only steps down after the temp falls RgbHyst below the
        // boundary, so a temp sitting on a boundary can't flap the color.
        private int _rgbBand = -1; // -1 = nothing applied yet
        private const int RgbHyst = 5;
        // Bands are decided from an EMA of each temp (alpha 0.15 per ~2 s
        // sample, ~12 s time constant) and a new band must persist for
        // RgbConfirmSnapshots consecutive snapshots before it is applied.
        private const float EmaAlpha = 0.15f;
        private const int RgbConfirmSnapshots = 3;
        private float _cpuEma, _gpuEma;
        private bool _hasCpuEma, _hasGpuEma;
        private int _pendBand = -1;
        private int _pendCount;

        // Fan-stop alarm (see ApplySnapshot). GPU fan names seen spinning are
        // remembered so a fan that goes missing counts as 0.
        private sealed class FanAlarm
        {
            public int Count;
            public bool Active;
            public bool Armed = true;
            public long ClearSinceMs = -1; // monotonic; -1 = not clear yet
            public long BadSinceMs = -1;   // monotonic; -1 = not currently bad
        }
        private readonly FanAlarm _cpuFan = new FanAlarm();
        private readonly FanAlarm _gpuFan = new FanAlarm();
        private readonly FanAlarm _caseFan = new FanAlarm();
        private bool _baselineRequested;
        private bool _stopDumped; // a "stopped" dump is waiting for its "recovered"
        private readonly FanTracker _fanTracker = new FanTracker(SensorReader.KnownFans);
        private readonly List<string> _gpuSeen = new List<string>();
        private List<KeyValuePair<string, int>> _fanView = new List<KeyValuePair<string, int>>();
        private long _lastFanLogMs;
        private bool _fanLogged;

        // Watchdog: a hung or starved sensor thread would otherwise leave the
        // overlay frozen on its last (possibly healthy-looking) values.
        private const int StallSnapshotMs = 20000;
        private const int StallMbMs = 45000;
        private readonly System.Windows.Forms.Timer _watchdog = new System.Windows.Forms.Timer();
        private long _lastSnapMs;
        private long _mbAdvMs;
        private int _watchSeq;
        private bool _stalled;
        private float? _lastCpuTemp;
        private static readonly string[] RgbBandColors = { "0000FF", "00FF00", "FFFF00", "FF0000" };

        private static readonly Color ColOk = Color.FromArgb(235, 235, 235);
        private static readonly Color ColHot = Color.FromArgb(255, 72, 72);
        private static readonly Color ColDim = Color.FromArgb(160, 165, 175);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr h);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOMOVE = 0x2, SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10;

        public OverlayForm()
        {
            _config = new Config();
            _config.RemoveBadFanMax();
            _config.Save();

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(16, 17, 21);
            DoubleBuffered = true;
            Text = "TempMonitor";
            ClientSize = new Size(150, 64);

            // tray icon + menu ------------------------------------------------
            _menu = new ContextMenuStrip();
            _monitorMenu = new ToolStripMenuItem("Monitor");
            _menu.Items.Add(_monitorMenu);
            _menu.Items.Add(new ToolStripMenuItem("CPU alert threshold…", null, OnEditCpuLimit));
            _menu.Items.Add(new ToolStripMenuItem("GPU alert threshold…", null, OnEditGpuLimit));
            _popupItem = new ToolStripMenuItem("Popup warning", null, OnTogglePopup);
            _popupItem.Checked = _config.GetInt("popup", 1) != 0;
            _menu.Items.Add(_popupItem);
            RgbControl.ExePath = _config.GetString("rgbexe", RgbControl.ExePath);
            if (RgbControl.Available())
            {
                _rgbItem = new ToolStripMenuItem("RGB alert lighting", null, OnToggleRgb);
                _rgbItem.Checked = _config.GetInt("rgb", 1) != 0;
                _menu.Items.Add(_rgbItem);
            }
            _startupItem = new ToolStripMenuItem("Start with Windows", null, OnToggleStartup);
            _menu.Items.Add(_startupItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { Close(); }));
            _menu.Opening += delegate { RebuildMonitorMenu(); };
            ContextMenuStrip = _menu;

            _tray = new NotifyIcon();
            _tray.Icon = MakeTrayIcon();
            _tray.Text = "TempMonitor";
            _tray.Visible = true;
            _tray.ContextMenuStrip = _menu;
            _tray.DoubleClick += delegate { Visible = true; AssertTopMost(); };

            _startupItem.Checked = StartupTask.Exists();
            // Repairs tasks registered by older builds with schtasks' 72 h limit.
            if (_startupItem.Checked)
                ThreadPool.QueueUserWorkItem(delegate { StartupTask.FixSettings(); });

            // First run: enable start-with-Windows by default (user can untick it).
            if (_config.GetInt("startupset", 0) == 0)
            {
                if (!_startupItem.Checked && StartupTask.Create())
                    _startupItem.Checked = true;
                _config.Set("startupset", 1);
                _config.Save();
            }

            RestorePosition();

            _reader = new SensorReader();
            _reader.OnSnapshot = delegate(Snapshot s)
            {
                try
                {
                    if (IsHandleCreated && !IsDisposed)
                        BeginInvoke(new Action<Snapshot>(ApplySnapshot), s);
                }
                catch { }
            };
            _lastSnapMs = Clock.Ms;
            _mbAdvMs = _lastSnapMs;
            _watchdog.Interval = 5000;
            _watchdog.Tick += delegate { WatchdogTick(); };
            _watchdog.Start();
            _reader.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80;        // WS_EX_TOOLWINDOW: keep out of Alt-Tab
                cp.ExStyle |= 0x08000000;  // WS_EX_NOACTIVATE: never steal focus
                return cp;
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        // ------------------------------------------------------------ layout
        private void ApplySnapshot(Snapshot s)
        {
            _snap = s;

            long nowMs = Clock.Ms;
            _lastSnapMs = nowMs;
            bool mbAdvanced = s.MbSeq > _watchSeq;
            if (s.MbSeq != _watchSeq)
            {
                _watchSeq = s.MbSeq;
                _mbAdvMs = nowMs;
            }
            _stalled = StalledNow();
            if (s.CpuTemp.HasValue)
                _lastCpuTemp = s.CpuTemp.Value;

            foreach (KeyValuePair<string, int> fan in s.Fans)
            {
                if (fan.Value > _config.GetInt("fanmax." + fan.Key, 0))
                {
                    _config.Set("fanmax." + fan.Key, fan.Value);
                    _fanMaxDirty = true;
                }
            }
            if (_fanMaxDirty && (DateTime.UtcNow - _fanMaxSaved).TotalSeconds > 60)
            {
                _config.Save();
                _fanMaxDirty = false;
                _fanMaxSaved = DateTime.UtcNow;
            }

            int cpuMax = _config.GetInt("cpumax", 85);
            int gpuMax = _config.GetInt("gpumax", 80);
            bool cpuHot = s.CpuTemp.HasValue && s.CpuTemp.Value >= cpuMax;
            bool gpuHot = s.GpuTemp.HasValue && s.GpuTemp.Value >= gpuMax;

            // popup warning with hysteresis so it fires once per over-temp episode
            if (s.CpuTemp.HasValue && s.CpuTemp.Value <= cpuMax - WarnRearmDelta) _cpuAlertArmed = true;
            if (s.GpuTemp.HasValue && s.GpuTemp.Value <= gpuMax - WarnRearmDelta) _gpuAlertArmed = true;

            if (_popupItem.Checked && ((cpuHot && _cpuAlertArmed) || (gpuHot && _gpuAlertArmed)))
            {
                StringBuilder msg = new StringBuilder();
                if (cpuHot && _cpuAlertArmed)
                {
                    msg.AppendLine(string.Format("CPU temperature {0:0}°C exceeds the {1}°C limit!", s.CpuTemp.Value, cpuMax));
                    _cpuAlertArmed = false;
                }
                if (gpuHot && _gpuAlertArmed)
                {
                    msg.AppendLine(string.Format("GPU temperature {0:0}°C exceeds the {1}°C limit!", s.GpuTemp.Value, gpuMax));
                    _gpuAlertArmed = false;
                }
                ShowAlert(msg.ToString().TrimEnd());
            }

            {
                if (s.CpuTemp.HasValue)
                {
                    _cpuEma = _hasCpuEma ? _cpuEma + EmaAlpha * (s.CpuTemp.Value - _cpuEma) : s.CpuTemp.Value;
                    _hasCpuEma = true;
                }
                if (s.GpuTemp.HasValue)
                {
                    _gpuEma = _hasGpuEma ? _gpuEma + EmaAlpha * (s.GpuTemp.Value - _gpuEma) : s.GpuTemp.Value;
                    _hasGpuEma = true;
                }
                RgbControl.Context = string.Format(CultureInfo.InvariantCulture, "cpuEma={0} gpuEma={1}",
                    _hasCpuEma ? _cpuEma.ToString("0.0", CultureInfo.InvariantCulture) : "--",
                    _hasGpuEma ? _gpuEma.ToString("0.0", CultureInfo.InvariantCulture) : "--");

                bool badRead = UpdateFans(s, mbAdvanced);
                LogFans(s, badRead);
            }

            if (_rgbItem != null && _rgbItem.Checked && s.Error == null &&
                (s.CpuTemp.HasValue || s.GpuTemp.HasValue))
            {
                float? ce = _hasCpuEma ? (float?)_cpuEma : null;
                float? ge = _hasGpuEma ? (float?)_gpuEma : null;
                int[] cb = ParseBands("rgbcpubands", "50,60,72");
                int[] gb = ParseBands("rgbgpubands", "45,55,70");
                int candUp = Math.Max(BandOf(ce, cb, 0), BandOf(ge, gb, 0));
                int candDown = Math.Max(BandOf(ce, cb, RgbHyst), BandOf(ge, gb, RgbHyst));
                int band = _rgbBand;
                if (_rgbBand < 0)
                    band = candUp;          // first reading after start/enable
                else if (candUp > _rgbBand)
                    band = candUp;          // heating
                else if (candDown < _rgbBand)
                    band = candDown;        // cooling: only after clearing hysteresis
                if (band == _rgbBand)
                {
                    _pendBand = -1;
                    _pendCount = 0;
                }
                else
                {
                    if (band == _pendBand)
                        _pendCount++;
                    else
                    {
                        _pendBand = band;
                        _pendCount = 1;
                    }
                    if (_pendCount >= RgbConfirmSnapshots)
                    {
                        RgbControl.ApplyColor(RgbBandColors[band]);
                        _rgbBand = band;
                        _pendBand = -1;
                        _pendCount = 0;
                    }
                }
            }

            RgbControl.Pump(); // launches any pending OpenRGB request once it is allowed

            _tray.Text = BuildTrayText(s);
            Resize2Content();
            Invalidate();
            AssertTopMost();
        }

        private static bool IsGpuFan(string name)
        {
            return name.StartsWith("GPU", StringComparison.Ordinal);
        }

        // Builds the raw fan list (a known motherboard fan or remembered GPU fan
        // without a reading is 0), feeds the display hold and runs the fan-stop
        // alarms. Returns true if a new refresh had a bad known fan.
        private bool UpdateFans(Snapshot s, bool mbAdvanced)
        {
            List<KeyValuePair<string, int>> mb = new List<KeyValuePair<string, int>>();
            List<KeyValuePair<string, int>> gpu = new List<KeyValuePair<string, int>>();
            foreach (KeyValuePair<string, int> fan in s.Fans)
            {
                if (IsGpuFan(fan.Key))
                {
                    gpu.Add(fan);
                    if (fan.Value > 0 && !_gpuSeen.Contains(fan.Key))
                        _gpuSeen.Add(fan.Key);
                }
            }
            if (mbAdvanced)
                _fanTracker.Update(s.Fans, s.MbZero, Clock.Ms);
            bool badRead = false;
            foreach (string name in SensorReader.KnownFans)
            {
                int rpm = 0;
                foreach (KeyValuePair<string, int> fan in s.Fans)
                    if (fan.Key == name) { rpm = fan.Value; break; }
                mb.Add(new KeyValuePair<string, int>(name, rpm));
                if (rpm <= 0 && mbAdvanced)
                    badRead = true;
            }
            AddMissing(gpu, _gpuSeen);
            List<KeyValuePair<string, int>> view = new List<KeyValuePair<string, int>>(mb);
            view.AddRange(gpu);
            _fanView = view;

            long now = Clock.Ms;
            StringBuilder msg = new StringBuilder();

            // GPU side: hot and every GPU fan at 0 (a remembered fan that went
            // missing counts as 0) for ~10 s, at least 2 evaluations.
            bool gpuAllZero = gpu.Count > 0;
            foreach (KeyValuePair<string, int> g in gpu)
                if (g.Value > 0) gpuAllZero = false;
            bool gpuBad = s.GpuTemp.HasValue && s.GpuTemp.Value >= 70f && gpuAllZero;
            if (StepAlarm(_gpuFan, gpuBad, now, 10000, 2))
            {
                StringBuilder names = new StringBuilder();
                foreach (KeyValuePair<string, int> g in gpu)
                    names.Append(names.Length > 0 ? ", " : "").Append(g.Key);
                msg.AppendLine(string.Format("GPU fans stopped (0 rpm) at {0:0}°C: {1}", s.GpuTemp.Value, names));
            }

            // CPU side: hot and the AIO pump (which also covers every fan being
            // stopped) at 0/missing for ~30 s, judged on the latest raw reading,
            // never the held one. A failed motherboard refresh yields an empty
            // list, i.e. everything missing. Skipped until the first refresh has
            // completed.
            if (s.MbSeq > 0)
            {
                int pump = 0;
                foreach (KeyValuePair<string, int> m in mb)
                    if (m.Key == "AIO Pump") pump = m.Value;
                bool cpuBad = s.CpuTemp.HasValue && s.CpuTemp.Value >= 75f && pump <= 0;
                if (StepAlarm(_cpuFan, cpuBad, now, 30000, 2))
                {
                    StringBuilder names = new StringBuilder();
                    foreach (KeyValuePair<string, int> m in mb)
                        if (m.Value <= 0)
                            names.Append(names.Length > 0 ? ", " : "").Append(m.Key);
                    msg.AppendLine(string.Format("CPU fans stopped (0 rpm) at {0:0}°C: {1}", s.CpuTemp.Value, names));
                }
            }
            else
            {
                StepAlarm(_cpuFan, false, now, 30000, 2);
            }

            RgbControl.Suppressed = _cpuFan.Active || _gpuFan.Active || _stalled;

            // Case fans alone stopped, at any temperature.
            List<FanTracker.FanRow> rows = _fanTracker.View(now);
            if (StepAlarm(_caseFan, CaseFanRule.Stopped(rows), now, 0, 1))
            {
                msg.AppendLine("Case fans stopped (0 rpm)" +
                    (s.CpuTemp.HasValue ? string.Format(", CPU {0:0}°C", s.CpuTemp.Value) : ""));
                msg.AppendLine("Reboot to get them back. Avoid heavy load.");
                _reader.RequestChipDump("stopped");
                _stopDumped = true;
            }
            RequestFanDumps(rows, s.MbSeq);

            if (msg.Length > 0)
            {
                string text = msg.ToString().TrimEnd();
                Log.Append("fanalert.log", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " +
                    text.Replace(Environment.NewLine, " | "), true);
                if (_popupItem.Checked)
                    ShowAlert(text);
            }
            return badRead;
        }

        // A healthy baseline once per run, and one dump when the case fans come
        // back after a stop.
        private void RequestFanDumps(List<FanTracker.FanRow> rows, int mbSeq)
        {
            bool allOk = true;
            foreach (FanTracker.FanRow r in rows)
            {
                if (r.State != FanTracker.FanState.Ok)
                    allOk = false;
                else if (r.Name == "Case Fans" && _stopDumped)
                {
                    _reader.RequestChipDump("recovered");
                    _stopDumped = false;
                }
            }
            if (!_baselineRequested && allOk && mbSeq >= 6)
            {
                _reader.RequestChipDump("baseline");
                _baselineRequested = true;
            }
        }

        private static void AddMissing(List<KeyValuePair<string, int>> list, List<string> remembered)
        {
            foreach (string name in remembered)
            {
                bool present = false;
                foreach (KeyValuePair<string, int> f in list)
                    if (f.Key == name) { present = true; break; }
                if (!present)
                    list.Add(new KeyValuePair<string, int>(name, 0));
            }
        }

        // Advances an alarm by one evaluation. It becomes active once the bad
        // condition has held for needMs of monotonic time over at least
        // needCount evaluations. Returns true when it newly fires; it re-arms
        // after being clear for 60 s.
        private static bool StepAlarm(FanAlarm a, bool bad, long now, long needMs, int needCount)
        {
            if (bad)
            {
                if (a.BadSinceMs < 0) a.BadSinceMs = now;
                a.Count++;
            }
            else
            {
                a.BadSinceMs = -1;
                a.Count = 0;
            }
            a.Active = bad && a.Count >= needCount && now - a.BadSinceMs >= needMs;
            if (a.Active)
            {
                a.ClearSinceMs = -1;
                if (a.Armed)
                {
                    a.Armed = false;
                    return true;
                }
                return false;
            }
            if (a.ClearSinceMs < 0)
                a.ClearSinceMs = now;
            else if (!a.Armed && now - a.ClearSinceMs >= 60000)
                a.Armed = true;
            return false;
        }

        private bool StalledNow()
        {
            long now = Clock.Ms;
            return now - _lastSnapMs >= StallSnapshotMs || now - _mbAdvMs >= StallMbMs;
        }

        private void WatchdogTick()
        {
            try
            {
                if (_snap == null)
                    return; // still initialising; the sensor library can be slow to open
                bool stalled = StalledNow();
                long now = Clock.Ms;
                if (stalled && !_stalled)
                {
                    _stalled = true;
                    string cpu = _lastCpuTemp.HasValue ? string.Format("{0:0}°C", _lastCpuTemp.Value) : "unknown";
                    string text = "Sensor reads stalled; fan state unknown. Last known CPU temp " + cpu + ".";
                    Log.Append("fanalert.log", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text +
                        " (no snapshot for " + ((now - _lastSnapMs) / 1000) + " s, no motherboard refresh for " +
                        ((now - _mbAdvMs) / 1000) + " s)", true);
                    if (_popupItem.Checked)
                        ShowAlert(text);
                }
                else if (!stalled && _stalled)
                {
                    _stalled = false;
                    Log.Append("fanalert.log", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " sensor reads recovered", true);
                }
                RgbControl.Suppressed = _stalled || _cpuFan.Active || _gpuFan.Active;
                Invalidate();
            }
            catch { }
        }

        // Rolling evidence log: one line every 30 s of raw values, plus one at
        // once for every bad motherboard read (which leaves the 30 s cadence be).
        private void LogFans(Snapshot s, bool badRead)
        {
            bool due = !_fanLogged || Clock.Ms - _lastFanLogMs >= 30000;
            if (!due && !badRead)
                return;
            if (due)
            {
                _lastFanLogMs = Clock.Ms;
                _fanLogged = true;
            }
            try
            {
                CultureInfo ic = CultureInfo.InvariantCulture;
                StringBuilder sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", ic));
                sb.Append(" cpu=").Append(s.CpuTemp.HasValue ? s.CpuTemp.Value.ToString("0.0", ic) : "--");
                sb.Append(" gpu=").Append(s.GpuTemp.HasValue ? s.GpuTemp.Value.ToString("0.0", ic) : "--");
                sb.Append(" cpuEma=").Append(_hasCpuEma ? _cpuEma.ToString("0.0", ic) : "--");
                sb.Append(" gpuEma=").Append(_hasGpuEma ? _gpuEma.ToString("0.0", ic) : "--");
                sb.Append(" cpuLoad=").Append(s.CpuLoad.HasValue ? s.CpuLoad.Value.ToString("0", ic) : "--");
                sb.Append(" gpuLoad=").Append(s.GpuLoad.HasValue ? s.GpuLoad.Value.ToString("0", ic) : "--");
                if (s.MbFailed)
                    sb.Append(" mbrefresh=fail");
                if (s.Error != null)
                    sb.Append(" err=").Append(s.Error.Replace("\r", " ").Replace("\n", " "));
                foreach (KeyValuePair<string, int> f in _fanView)
                    sb.Append(" | ").Append(f.Key).Append("=").Append(f.Value.ToString(ic));
                if (badRead)
                    sb.Append(" | badread raw=").Append(s.MbRaw);
                Log.Append("fanlog.txt", sb.ToString(), true);
            }
            catch { }
        }

        private static string BuildTrayText(Snapshot s)
        {
            string t = "TempMonitor";
            if (s.CpuTemp.HasValue) t += string.Format("\nCPU {0:0}°C", s.CpuTemp.Value);
            if (s.GpuTemp.HasValue) t += string.Format("  GPU {0:0}°C", s.GpuTemp.Value);
            if (t.Length > 63) t = t.Substring(0, 63);
            return t;
        }

        private List<object[]> BuildRows() // { name, value, color, font }
        {
            List<object[]> rows = new List<object[]>();
            Snapshot s = _snap;
            int cpuMax = _config.GetInt("cpumax", 85);
            int gpuMax = _config.GetInt("gpumax", 80);

            if (s == null)
            {
                rows.Add(new object[] { "Starting", "…", ColDim, _bigFont });
                return rows;
            }
            if (s.Error != null)
            {
                rows.Add(new object[] { "Error", "", ColHot, _smallFont });
                rows.Add(new object[] { s.Error.Length > 40 ? s.Error.Substring(0, 40) : s.Error, "", ColDim, _smallFont });
                return rows;
            }

            rows.Add(new object[] { "CPU",
                TempLoadText(s.CpuTemp, s.CpuLoad),
                s.CpuTemp.HasValue && s.CpuTemp.Value >= cpuMax ? ColHot : ColOk, _bigFont });
            rows.Add(new object[] { "GPU",
                TempLoadText(s.GpuTemp, s.GpuLoad),
                s.GpuTemp.HasValue && s.GpuTemp.Value >= gpuMax ? ColHot : ColOk, _bigFont });

            if (s.RamLoad.HasValue || s.RamUsedGb.HasValue)
            {
                string ram = "";
                if (s.RamUsedGb.HasValue)
                    ram = string.Format("{0:0.0} GB", s.RamUsedGb.Value);
                if (s.RamLoad.HasValue)
                    ram = string.Format("{0:0}%", s.RamLoad.Value) + (ram.Length > 0 ? "  " + ram : "");
                rows.Add(new object[] { "RAM", ram, ColOk, _bigFont });
            }

            foreach (FanTracker.FanRow fan in _fanTracker.View(Clock.Ms))
            {
                if (fan.State == FanTracker.FanState.Stopped)
                    rows.Add(new object[] { fan.Name, "0 rpm  " + FanTracker.FormatTimer(fan.ZeroMs), ColHot, _smallFont });
                else if (fan.State == FanTracker.FanState.Checking)
                    rows.Add(new object[] { fan.Name, fan.Rpm < 0 ? "--" : fan.Rpm + " rpm ?", ColDim, _smallFont });
                else
                    rows.Add(new object[] { fan.Name, FanText(fan.Name, fan.Rpm), ColDim, _smallFont });
            }
            foreach (KeyValuePair<string, int> fan in _fanView)
            {
                if (!IsGpuFan(fan.Key))
                    continue;
                // A 0 rpm GPU fan is red only when the GPU fan alarm is active
                // (idle semi-passive is normal).
                bool stopped = fan.Value <= 0 && _gpuFan.Active;
                rows.Add(new object[] { fan.Key, FanText(fan.Key, fan.Value), stopped ? ColHot : ColDim, _smallFont });
            }

            if (_stalled)
            {
                foreach (object[] r in rows)
                    r[2] = ColDim;
                rows.Insert(0, new object[] { "(stale)",
                    string.Format("no data {0} s", (Clock.Ms - _lastSnapMs) / 1000), ColHot, _smallFont });
            }

            return rows;
        }

        private string FanText(string name, int rpm)
        {
            string val = string.Format("{0} rpm", rpm);
            int max = _config.GetInt("fanmax." + name, 0);
            if (max > 0 && rpm > 0)
                val += string.Format("  {0:0}%", Math.Min(100, rpm * 100 / max));
            return val;
        }

        private static string TempLoadText(float? temp, float? load)
        {
            string t = temp.HasValue ? string.Format("{0:0}°C", temp.Value) : "--";
            if (load.HasValue)
                t += string.Format("  {0:0}%", load.Value);
            return t;
        }

        private void Resize2Content()
        {
            List<object[]> rows = BuildRows();
            int pad = 9, gap = 14;
            int w = 0, h = pad;
            foreach (object[] r in rows)
            {
                Font f = (Font)r[3];
                Size a = TextRenderer.MeasureText((string)r[0], f);
                Size b = TextRenderer.MeasureText((string)r[1], f);
                if (a.Width + gap + b.Width > w) w = a.Width + gap + b.Width;
                h += Math.Max(a.Height, b.Height) + 1;
            }
            h += pad - 1;
            w += pad * 2;
            if (w < 132) w = 132;
            Size wanted = new Size(w, h);
            if (ClientSize != wanted)
            {
                ClientSize = wanted;
                Region = new Region(); // replaced below in OnResize
                ApplyRoundCorners();
            }
        }

        private void ApplyRoundCorners()
        {
            IntPtr rgn = CreateRoundRectRgn(0, 0, Width + 1, Height + 1, 12, 12);
            // FromHrgn copies the region, so the HRGN is still ours to free; leaking
            // it exhausts the process GDI handle quota after a few days.
            try { Region = System.Drawing.Region.FromHrgn(rgn); }
            finally { DeleteObject(rgn); }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ApplyRoundCorners();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            List<object[]> rows = BuildRows();
            int pad = 9;
            int y = pad;
            foreach (object[] r in rows)
            {
                Font f = (Font)r[3];
                Color c = (Color)r[2];
                string name = (string)r[0];
                string val = (string)r[1];
                Size a = TextRenderer.MeasureText(name, f);
                Size b = TextRenderer.MeasureText(val, f);
                TextRenderer.DrawText(e.Graphics, name, f, new Point(pad, y), c == ColHot ? ColHot : (f == _bigFont ? ColOk : ColDim));
                TextRenderer.DrawText(e.Graphics, val, f, new Point(ClientSize.Width - pad - b.Width, y), c);
                y += Math.Max(a.Height, b.Height) + 1;
            }
        }

        // ------------------------------------------------- drag + persistence
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1 /*WM_NCLBUTTONDOWN*/, 2 /*HTCAPTION*/, 0);
                SavePosition();
            }
        }

        private void RestorePosition()
        {
            Screen target = FindConfiguredScreen();
            int x = _config.GetInt("x", int.MinValue);
            int y = _config.GetInt("y", int.MinValue);
            Rectangle wa = target.WorkingArea;
            if (x == int.MinValue || y == int.MinValue ||
                x < wa.Left - 20 || x > wa.Right - 40 || y < wa.Top - 20 || y > wa.Bottom - 20)
                Location = new Point(wa.Right - Width - 14, wa.Top + 14);
            else
                Location = new Point(x, y);
        }

        private Screen FindConfiguredScreen()
        {
            string name = _config.GetString("screen", "");
            foreach (Screen sc in Screen.AllScreens)
                if (sc.DeviceName == name)
                    return sc;
            return Screen.PrimaryScreen;
        }

        private void SavePosition()
        {
            _config.Set("x", Location.X);
            _config.Set("y", Location.Y);
            _config.Set("screen", Screen.FromControl(this).DeviceName);
            _config.Save();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x232 /*WM_EXITSIZEMOVE*/)
                SavePosition();
        }

        private void AssertTopMost()
        {
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        // ------------------------------------------------------------- menu
        private void RebuildMonitorMenu()
        {
            _monitorMenu.DropDownItems.Clear();
            Screen current = Screen.FromControl(this);
            List<Screen> screens = new List<Screen>(Screen.AllScreens);
            screens.Sort(delegate(Screen a, Screen b)
            {
                return string.CompareOrdinal(a.DeviceName, b.DeviceName);
            });
            foreach (Screen sc in screens)
            {
                // "\\.\DISPLAY2" -> "Display 2" (matches Windows display numbering)
                string label = string.Format("{0}  ({1}×{2}){3}",
                    sc.DeviceName.Replace("\\\\.\\DISPLAY", "Display "),
                    sc.Bounds.Width, sc.Bounds.Height, sc.Primary ? " – primary" : "");
                ToolStripMenuItem item = new ToolStripMenuItem(label);
                item.Checked = sc.DeviceName == current.DeviceName;
                Screen captured = sc;
                item.Click += delegate { MoveToScreen(captured); };
                _monitorMenu.DropDownItems.Add(item);
            }
        }

        private void MoveToScreen(Screen sc)
        {
            Rectangle wa = sc.WorkingArea;
            Location = new Point(wa.Right - Width - 14, wa.Top + 14);
            SavePosition();
            AssertTopMost();
        }

        private void OnEditCpuLimit(object sender, EventArgs e)
        {
            int v = ThresholdDialog.Ask("CPU alert threshold", _config.GetInt("cpumax", 85));
            if (v > 0) { _config.Set("cpumax", v); _config.Save(); Invalidate(); }
        }

        private void OnEditGpuLimit(object sender, EventArgs e)
        {
            int v = ThresholdDialog.Ask("GPU alert threshold", _config.GetInt("gpumax", 80));
            if (v > 0) { _config.Set("gpumax", v); _config.Save(); Invalidate(); }
        }

        private void OnToggleRgb(object sender, EventArgs e)
        {
            _rgbItem.Checked = !_rgbItem.Checked;
            _config.Set("rgb", _rgbItem.Checked ? 1 : 0);
            _config.Save();
            if (!_rgbItem.Checked)
            {
                RgbControl.ClearPending(); // a queued band color must not outlive the toggle
                RgbControl.ApplyProfile(_config.GetString("rgbprofile", "normal")); // hand the LEDs back to the saved look
            }
            _rgbBand = -1;
            _pendBand = -1;
            _pendCount = 0;
        }

        private int[] ParseBands(string key, string fallback)
        {
            string[] parts = _config.GetString(key, fallback).Split(',');
            int[] b = new int[3];
            if (parts.Length != 3)
                parts = fallback.Split(',');
            for (int i = 0; i < 3; i++)
            {
                int v;
                b[i] = int.TryParse(parts[i].Trim(), out v) ? v : int.Parse(fallback.Split(',')[i]);
            }
            return b;
        }

        private static int BandOf(float? t, int[] bounds, int shift)
        {
            if (!t.HasValue)
                return 0;
            int band = 0;
            for (int i = 0; i < bounds.Length; i++)
                if (t.Value >= bounds[i] - shift)
                    band = i + 1;
            return band;
        }

        private void OnTogglePopup(object sender, EventArgs e)
        {
            _popupItem.Checked = !_popupItem.Checked;
            _config.Set("popup", _popupItem.Checked ? 1 : 0);
            _config.Save();
        }

        private void OnToggleStartup(object sender, EventArgs e)
        {
            if (_startupItem.Checked)
            {
                if (StartupTask.Remove())
                    _startupItem.Checked = false;
            }
            else
            {
                if (StartupTask.Create())
                    _startupItem.Checked = true;
                else
                    MessageBox.Show("Could not create the startup task.", "TempMonitor",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShowAlert(string message)
        {
            if (_alert == null || _alert.IsDisposed)
                _alert = new AlertForm();
            _alert.Present(message, Screen.FromControl(this));
            SystemSounds.Exclamation.Play();
        }

        private static Icon MakeTrayIcon()
        {
            // Embedded via /resource so the tray gets the hand-tuned small frame
            // rather than a downscaled 32 px one.
            using (Stream s = typeof(OverlayForm).Assembly.GetManifestResourceStream("helios.ico"))
                return s == null ? SystemIcons.Application : new Icon(s, System.Windows.Forms.SystemInformation.SmallIconSize);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_fanMaxDirty)
                _config.Save();
            _watchdog.Stop();
            _watchdog.Dispose();
            _reader.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            base.OnFormClosed(e);
        }
    }

    // -------------------------------------------------------------- dialogs
    internal sealed class ThresholdDialog : Form
    {
        private readonly NumericUpDown _num;

        private ThresholdDialog(string title, int value)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(230, 92);

            Label lbl = new Label();
            lbl.Text = "Warn when temperature reaches (°C):";
            lbl.SetBounds(12, 12, 210, 18);
            Controls.Add(lbl);

            _num = new NumericUpDown();
            _num.Minimum = 40;
            _num.Maximum = 110;
            _num.Value = Math.Max(40, Math.Min(110, value));
            _num.SetBounds(12, 34, 70, 24);
            Controls.Add(_num);

            Button ok = new Button();
            ok.Text = "OK";
            ok.DialogResult = DialogResult.OK;
            ok.SetBounds(64, 62, 75, 24);
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(145, 62, 75, 24);
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }

        public static int Ask(string title, int current)
        {
            using (ThresholdDialog d = new ThresholdDialog(title, current))
                return d.ShowDialog() == DialogResult.OK ? (int)d._num.Value : -1;
        }
    }

    internal sealed class AlertForm : Form
    {
        private readonly Label _label;
        private readonly Button _ok;
        private readonly System.Windows.Forms.Timer _autoClose;

        public AlertForm()
        {
            Text = "Temperature warning";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(46, 12, 12);
            Size = new Size(360, 120);

            Panel border = new Panel();
            border.Dock = DockStyle.Fill;
            border.Padding = new Padding(2);
            border.BackColor = Color.FromArgb(220, 40, 40);
            Controls.Add(border);

            Panel inner = new Panel();
            inner.Dock = DockStyle.Fill;
            inner.BackColor = Color.FromArgb(46, 12, 12);
            border.Controls.Add(inner);

            Label title = new Label();
            title.Text = "⚠  TEMPERATURE WARNING";
            title.ForeColor = Color.FromArgb(255, 96, 96);
            title.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            title.SetBounds(14, 10, 320, 22);
            inner.Controls.Add(title);

            _label = new Label();
            _label.ForeColor = Color.White;
            _label.Font = new Font("Segoe UI", 9.5f);
            _label.SetBounds(14, 36, 330, 48);
            inner.Controls.Add(_label);

            Button ok = new Button();
            _ok = ok;
            ok.Text = "Dismiss";
            ok.ForeColor = Color.White;
            ok.FlatStyle = FlatStyle.Flat;
            ok.SetBounds(262, 88, 82, 24);
            ok.Click += delegate { Hide(); };
            inner.Controls.Add(ok);

            _autoClose = new System.Windows.Forms.Timer();
            _autoClose.Interval = 20000;
            _autoClose.Tick += delegate { _autoClose.Stop(); Hide(); };
        }

        public void Present(string message, Screen screen)
        {
            // A warning already on screen keeps its text; a new one is appended
            // so simultaneous alerts (temperature + fan) are all visible.
            if (Visible && _label.Text.Length > 0)
            {
                if (_label.Text.IndexOf(message, StringComparison.Ordinal) < 0)
                {
                    string[] lines = (_label.Text + "\n" + message).Split('\n');
                    int keep = Math.Min(lines.Length, 8);
                    _label.Text = string.Join("\n", lines, lines.Length - keep, keep);
                }
            }
            else
                _label.Text = message;
            int count = _label.Text.Split('\n').Length;
            int labelH = Math.Max(48, count * 20 + 4);
            _label.Height = labelH;
            _ok.Top = 36 + labelH + 4;
            Height = _ok.Top + 32;
            Rectangle wa = screen.WorkingArea;
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + wa.Height / 5);
            _autoClose.Stop();
            _autoClose.Start();
            Show();
            SetForegroundSafe();
        }

        private void SetForegroundSafe()
        {
            try { Activate(); }
            catch { }
        }
    }

    // ------------------------------------------------------- startup task
    // Uses a Task Scheduler logon task (highest privileges) so the app starts
    // elevated at logon without a UAC prompt each boot.
    internal static class StartupTask
    {
        private const string TaskName = "TempMonitor";

        private static int RunSchtasks(string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(15000);
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch
            {
                return -1;
            }
        }

        public static bool Exists()
        {
            return RunSchtasks("/Query /TN \"" + TaskName + "\"") == 0;
        }

        public static bool Create()
        {
            string exe = Application.ExecutablePath;
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            bool ok = RunSchtasks("/Create /F /TN \"" + TaskName + "\" /SC ONLOGON /RL HIGHEST /IT" +
                                  " /RU \"" + user + "\"" +
                                  " /TR \"\\\"" + exe + "\\\"\"") == 0;
            if (ok)
                FixSettings();
            return ok;
        }

        // schtasks /Create gives the task a 72 h execution limit (the clock keeps
        // running through sleep) plus stop-on-battery; Task Scheduler then kills
        // the overlay after a few days up. schtasks can't change those settings,
        // so go through the ScheduledTasks PowerShell module. Needs elevation.
        public static void FixSettings()
        {
            string ps = "$s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Seconds 0)" +
                        " -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew;" +
                        " Set-ScheduledTask -TaskName '" + TaskName + "' -Settings $s";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -Command \"" + ps + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                    p.WaitForExit(15000);
            }
            catch { }
        }

        public static bool Remove()
        {
            return RunSchtasks("/Delete /F /TN \"" + TaskName + "\"") == 0;
        }
    }
}
