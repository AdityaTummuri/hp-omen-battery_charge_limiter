/*
 * HpBatteryLimiter v2.0 — Ultra-Light HP WMI (0x2B) Battery Charge Limiter for Windows
 *
 * Zero external dependencies. Compiles with Windows' built-in .NET Framework 4.x
 * compiler (csc.exe) via build.bat into a single compact tray executable.
 *
 * Key features:
 *   - Strict C# 5 syntax for compatibility with Framework64\v4.0.30319\csc.exe.
 *   - Zero-allocation battery polling via kernel32 GetSystemPowerStatus.
 *   - Cached WMI metadata + retry/backoff so OMEN Gaming Hub contention never stops it.
 *   - Smart OMEN Conflict Guard: reads 0x2B before re-asserting on OS lag (no spam writes),
 *     immediately restores overwritten modes, and tightens polling while OMEN Hub runs.
 *   - Battery-safe, never-expiring Task Scheduler XML (no 72h cap, no stop-on-battery).
 *   - Trims process working set when hidden to tray for minimal RAM footprint while gaming.
 *
 * Protocol (same firmware interface as omen-space driver/hp-wmi.c & hp-charge-limit-rs):
 *   WMI namespace : root\wmi
 *   WMI class     : hpqBIntM (methods: hpqBIOSInt4 read, hpqBIOSInt0 write)
 *   Input class   : hpqBDataIn (Sign="SECU", Command=1 read / 2 write, CommandType=0x2B)
 *   Safe write whitelist (4-byte LE payloads — force-discharge & ship modes NEVER sent):
 *     auto    = { 0x00, 0x00, 0x00, 0x00 } (0x0000) — normal charging
 *     inhibit = { 0x00, 0x05, 0x00, 0x00 } (0x0500) — SBIS inhibit charging while running
 *     hold    = { 0x00, 0x03, 0x00, 0x00 } (0x0300) — SBTC hold charging across sleep/shutdown
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("HP Battery Limiter")]
[assembly: System.Reflection.AssemblyDescription("Ultra-light HP WMI 0x2B hysteretic battery charge limiter with OMEN Conflict Guard")]
[assembly: System.Reflection.AssemblyProduct("HpBatteryLimiter")]
[assembly: System.Reflection.AssemblyCompany("AdityaTummuri")]
[assembly: System.Reflection.AssemblyVersion("2.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("2.0.0.0")]

namespace HpBatteryLimiter
{
    public enum ChargeMode
    {
        Auto,
        Inhibit,
        Hold
    }

    public enum LimiterState
    {
        Disabled,
        Starting,
        Charging,
        Limiting,
        Bypassed
    }

    public sealed class BatteryReading
    {
        public int Capacity;
        public bool OnAc;
        public bool IsFull;
        public bool IsCharging;
        public bool Present;
        public string RawStatus;
    }

    public sealed class OmenStatus
    {
        public bool Active;
        public string[] Processes = new string[0];
        public bool ServiceRunning;
        public string Summary = "No OMEN Hub detected";
    }

    public interface IChargeModeWriter
    {
        bool SetMode(ChargeMode mode, out string error);
        string ReadMode(out uint returnCode, out byte rawByte, out string error);
    }

    public sealed class LimiterConfig
    {
        public bool Enabled = true;
        public int StopPct = 80;
        public int StartPct = 75;
        public bool OffHold = true;
        public bool Bypass = false;
        public bool HoldUnsupported = false;
        public bool OmenGuard = true;

        public void Sanitize()
        {
            if (StopPct < 50) StopPct = 50;
            if (StopPct > 95) StopPct = 95;
            int maxStart = Math.Max(20, StopPct - 1);
            if (StartPct < 20) StartPct = 20;
            if (StartPct > maxStart) StartPct = maxStart;
            if (!Enabled) Bypass = false;
        }

        public LimiterConfig Clone()
        {
            LimiterConfig copy = new LimiterConfig();
            copy.Enabled = this.Enabled;
            copy.StopPct = this.StopPct;
            copy.StartPct = this.StartPct;
            copy.OffHold = this.OffHold;
            copy.Bypass = this.Bypass;
            copy.HoldUnsupported = this.HoldUnsupported;
            copy.OmenGuard = this.OmenGuard;
            return copy;
        }

        public static string DefaultDir
        {
            get
            {
                string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                return Path.Combine(pd, "HpBatteryLimiter");
            }
        }

        public static string DefaultPath
        {
            get { return Path.Combine(DefaultDir, "config.ini"); }
        }

        public static LimiterConfig Load(string path)
        {
            LimiterConfig cfg = new LimiterConfig();
            try
            {
                if (!File.Exists(path)) return cfg;
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string val = line.Substring(eq + 1).Trim();
                    int n;
                    bool b;
                    if (key == "enabled" && ParseBool(val, out b)) cfg.Enabled = b;
                    else if (key == "stop_pct" && int.TryParse(val, out n)) cfg.StopPct = n;
                    else if (key == "start_pct" && int.TryParse(val, out n)) cfg.StartPct = n;
                    else if (key == "off_hold" && ParseBool(val, out b)) cfg.OffHold = b;
                    else if (key == "bypass" && ParseBool(val, out b)) cfg.Bypass = b;
                    else if (key == "hold_unsupported" && ParseBool(val, out b)) cfg.HoldUnsupported = b;
                    else if (key == "omen_guard" && ParseBool(val, out b)) cfg.OmenGuard = b;
                }
            }
            catch
            {
                // Keep safe defaults on unreadable config.
            }
            cfg.Sanitize();
            return cfg;
        }

        public void Save(string path)
        {
            Sanitize();
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                StringBuilder sb = new StringBuilder(256);
                sb.AppendLine("# HP Battery Limiter configuration");
                sb.AppendLine("enabled=" + (Enabled ? "true" : "false"));
                sb.AppendLine("stop_pct=" + StopPct);
                sb.AppendLine("start_pct=" + StartPct);
                sb.AppendLine("off_hold=" + (OffHold ? "true" : "false"));
                sb.AppendLine("bypass=" + (Bypass ? "true" : "false"));
                sb.AppendLine("hold_unsupported=" + (HoldUnsupported ? "true" : "false"));
                sb.AppendLine("omen_guard=" + (OmenGuard ? "true" : "false"));

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch
            {
                // Non-fatal; next change or exit retries.
            }
        }

        private static bool ParseBool(string s, out bool result)
        {
            string lower = s.ToLowerInvariant();
            if (lower == "true" || lower == "1" || lower == "yes" || lower == "on")
            {
                result = true;
                return true;
            }
            if (lower == "false" || lower == "0" || lower == "no" || lower == "off")
            {
                result = false;
                return true;
            }
            result = false;
            return false;
        }
    }

    public static class ModeHelper
    {
        public static string ToName(ChargeMode mode)
        {
            switch (mode)
            {
                case ChargeMode.Auto: return "auto";
                case ChargeMode.Inhibit: return "inhibit";
                case ChargeMode.Hold: return "hold";
                default: return "auto";
            }
        }

        public static string ToName(LimiterState state)
        {
            switch (state)
            {
                case LimiterState.Disabled: return "Disabled";
                case LimiterState.Starting: return "Starting";
                case LimiterState.Charging: return "Charging";
                case LimiterState.Limiting: return "Limiting";
                case LimiterState.Bypassed: return "Bypassed";
                default: return "Unknown";
            }
        }

        public static string DecodeFirmwareByte(byte b)
        {
            switch (b)
            {
                case 0: return "auto";
                case 1: return "charging";
                case 2: return "discharging";
                case 3: return "hold";
                case 4: return "inhibit";
                case 5: return "inhibit_variant";
                case 6: return "inhibit_ship";
                case 0xFF: return "no_battery";
                default: return "unknown(0x" + b.ToString("X2") + ")";
            }
        }

        public static bool FwIsInhibited(string mode)
        {
            return mode == "inhibit" || mode == "inhibit_variant";
        }

        public static bool FwIsBlocking(string mode)
        {
            return mode == "inhibit" || mode == "inhibit_variant" || mode == "hold";
        }

        public static string DescribeReturnCode(uint rc)
        {
            switch (rc)
            {
                case 0x00: return "OK";
                case 0x02: return "WRONG_SIGNATURE";
                case 0x03: return "UNKNOWN_COMMAND";
                case 0x04: return "UNKNOWN_CMDTYPE (0x2B unsupported)";
                case 0x05: return "INVALID_PARAMETERS";
                case 0x35: return "REJECTED_BY_FIRMWARE (0x35)";
                default: return "WMI_ERROR_0x" + rc.ToString("X");
            }
        }
    }

    /// <summary>
    /// Hysteretic charge controller with smart OMEN Conflict Guard:
    ///   - Reads firmware 0x2B before re-writing when OS IsCharging lags behind inhibit,
    ///     avoiding WMI contention and log spam.
    ///   - Immediately restores inhibit/auto when OMEN Gaming Hub or BIOS overrides 0x2B
    ///     and tracks override counts for adaptive polling.
    /// </summary>
    public sealed class HysteresisLimiter
    {
        private const double LagReassertCooldownSeconds = 20.0;
        private const double BusyRetryCooldownSeconds = 10.0;

        public LimiterState State = LimiterState.Starting;
        public bool HoldSupported = true;
        public bool HoldRejected = false;
        public int ConflictsBlocked = 0;
        public DateTime LastConflictUtc = DateTime.MinValue;
        public string LastConflictDetail = "";

        private bool _hasLastMode = false;
        private ChargeMode _lastWrittenMode = ChargeMode.Auto;
        private DateTime _lastWriteUtc = DateTime.MinValue;
        private bool _failing = false;
        private bool _hasWasOnAc = false;
        private bool _wasOnAc = false;
        private bool _forceReconcile = false;

        private readonly Action<string> _log;
        private readonly Func<DateTime> _clock;

        public HysteresisLimiter(Action<string> logger)
            : this(logger, null)
        {
        }

        public HysteresisLimiter(Action<string> logger, Func<DateTime> clock)
        {
            _log = logger;
            _clock = (clock != null) ? clock : delegate { return DateTime.UtcNow; };
        }

        private void Log(string msg)
        {
            if (_log != null) _log(msg);
        }

        private void RecordConflict(string fromMode, ChargeMode restored, int capacity)
        {
            ConflictsBlocked++;
            LastConflictUtc = _clock();
            LastConflictDetail = string.Format("{0} -> {1}", fromMode, ModeHelper.ToName(restored));
            Log(string.Format("[omen_guard] cap={0}% fw={1} -> restored {2} (#{3})",
                capacity, fromMode, ModeHelper.ToName(restored), ConflictsBlocked));
        }

        private bool WriteMode(IChargeModeWriter writer, ChargeMode mode, string reason, int capacity, bool quietLog)
        {
            string err;
            if (writer.SetMode(mode, out err))
            {
                if (!quietLog && (!_hasLastMode || _lastWrittenMode != mode || _failing))
                {
                    Log(string.Format("[{0}] cap={1}% -> {2}", reason, capacity, ModeHelper.ToName(mode)));
                }
                _hasLastMode = true;
                _lastWrittenMode = mode;
                _lastWriteUtc = _clock();
                _failing = false;
                return true;
            }
            if (!_failing)
            {
                Log(string.Format("[{0}] cap={1}% -> {2} FAILED: {3}", reason, capacity, ModeHelper.ToName(mode), err));
            }
            _failing = true;
            return false;
        }

        private string ReadModeSafe(IChargeModeWriter writer)
        {
            uint rc;
            byte raw;
            string err;
            string mode = writer.ReadMode(out rc, out raw, out err);
            if (err != null) return null;
            return mode;
        }

        public void ResetForReconfigure()
        {
            _hasLastMode = false;
            _forceReconcile = true;
            _lastWriteUtc = DateTime.MinValue;
        }

        public void OnResume()
        {
            _hasLastMode = false;
            _forceReconcile = true;
            _lastWriteUtc = DateTime.MinValue;
        }

        public bool HadRecentConflict(double withinSeconds)
        {
            if (LastConflictUtc == DateTime.MinValue) return false;
            return (_clock() - LastConflictUtc).TotalSeconds <= withinSeconds;
        }

        /// <summary>
        /// Evaluate one poll cycle. Returns true if one-shot Bypass was cleared at 100%.
        /// </summary>
        public bool Tick(BatteryReading reading, LimiterConfig cfg, IChargeModeWriter writer, bool checkFwDrift)
        {
            bool clearedBypass = false;
            cfg.Sanitize();

            if (!cfg.Enabled)
            {
                bool needAuto = (State != LimiterState.Disabled)
                    || !_hasLastMode
                    || (_lastWrittenMode != ChargeMode.Auto)
                    || _forceReconcile;
                if (needAuto && WriteMode(writer, ChargeMode.Auto, "disable", reading.Capacity, false))
                {
                    State = LimiterState.Disabled;
                    _forceReconcile = false;
                }
                return false;
            }

            if (cfg.Bypass && (reading.IsFull || reading.Capacity >= 99))
            {
                Log("100% full charge reached; clearing one-shot bypass.");
                cfg.Bypass = false;
                clearedBypass = true;
            }

            // Do not write EC flags while running on battery, but force reconcile on replug.
            if (!reading.OnAc)
            {
                _hasWasOnAc = true;
                _wasOnAc = false;
                _forceReconcile = true;
                if (State == LimiterState.Disabled)
                {
                    State = LimiterState.Starting;
                }
                return clearedBypass;
            }

            if (_hasWasOnAc && !_wasOnAc)
            {
                _forceReconcile = true;
                _hasLastMode = false;
                _lastWriteUtc = DateTime.MinValue;
            }
            _hasWasOnAc = true;
            _wasOnAc = true;

            if (cfg.Bypass)
            {
                if (State == LimiterState.Bypassed)
                {
                    string fw = checkFwDrift ? ReadModeSafe(writer) : null;
                    bool fwBlocked = (fw != null && ModeHelper.FwIsBlocking(fw));
                    if (_forceReconcile || fwBlocked)
                    {
                        if (fwBlocked) _hasLastMode = false;
                        if (WriteMode(writer, ChargeMode.Auto, "bypass_keep", reading.Capacity, fwBlocked))
                        {
                            if (fwBlocked) RecordConflict(fw, ChargeMode.Auto, reading.Capacity);
                            _forceReconcile = false;
                        }
                    }
                }
                else if (WriteMode(writer, ChargeMode.Auto, "bypass", reading.Capacity, false))
                {
                    State = LimiterState.Bypassed;
                    _forceReconcile = false;
                }
                return clearedBypass;
            }

            if (State == LimiterState.Disabled || State == LimiterState.Starting || State == LimiterState.Bypassed)
            {
                ChargeMode targetMode;
                LimiterState nextState;
                string reason;
                if (reading.Capacity <= cfg.StartPct)
                {
                    targetMode = ChargeMode.Auto;
                    nextState = LimiterState.Charging;
                    reason = "start_below";
                }
                else
                {
                    targetMode = ChargeMode.Inhibit;
                    nextState = LimiterState.Limiting;
                    reason = "start_limit";
                }
                if (WriteMode(writer, targetMode, reason, reading.Capacity, false))
                {
                    State = nextState;
                    _forceReconcile = false;
                }
                return clearedBypass;
            }

            if (State == LimiterState.Charging)
            {
                if (reading.Capacity >= cfg.StopPct)
                {
                    if (WriteMode(writer, ChargeMode.Inhibit, "stop_reached", reading.Capacity, false))
                    {
                        State = LimiterState.Limiting;
                        _forceReconcile = false;
                    }
                }
                else
                {
                    string fw = checkFwDrift ? ReadModeSafe(writer) : null;
                    bool fwBlocked = (fw != null && ModeHelper.FwIsBlocking(fw));
                    if (_forceReconcile || fwBlocked)
                    {
                        if (fwBlocked) _hasLastMode = false;
                        if (WriteMode(writer, ChargeMode.Auto, "reassert_auto", reading.Capacity, fwBlocked))
                        {
                            if (fwBlocked) RecordConflict(fw, ChargeMode.Auto, reading.Capacity);
                            _forceReconcile = false;
                        }
                    }
                }
            }
            else if (State == LimiterState.Limiting)
            {
                if (reading.Capacity <= cfg.StartPct)
                {
                    if (WriteMode(writer, ChargeMode.Auto, "resume_charge", reading.Capacity, false))
                    {
                        State = LimiterState.Charging;
                        _forceReconcile = false;
                    }
                }
                else
                {
                    bool needWrite = false;
                    string conflictFrom = null;
                    string reason = "reassert_inhibit";

                    if (_forceReconcile)
                    {
                        needWrite = true;
                    }
                    else if (checkFwDrift || reading.IsCharging)
                    {
                        string fw = ReadModeSafe(writer);
                        if (fw == null)
                        {
                            // Transient WMI read error (e.g., OMEN contention). Avoid hammering.
                            double sinceWrite = (_clock() - _lastWriteUtc).TotalSeconds;
                            if (checkFwDrift && sinceWrite >= BusyRetryCooldownSeconds)
                            {
                                needWrite = true;
                                reason = "retry_inhibit";
                            }
                        }
                        else if (!ModeHelper.FwIsInhibited(fw))
                        {
                            // Firmware actually left inhibit (e.g. OMEN Gaming Hub override).
                            needWrite = true;
                            conflictFrom = fw;
                        }
                        else if (reading.IsCharging)
                        {
                            // Firmware already reports inhibit; OS charging bit is likely lagging.
                            double sinceWrite = (_clock() - _lastWriteUtc).TotalSeconds;
                            if (sinceWrite >= LagReassertCooldownSeconds)
                            {
                                needWrite = true;
                                reason = "reassert_lag";
                            }
                        }
                    }

                    if (needWrite)
                    {
                        bool isConflict = (conflictFrom != null);
                        if (isConflict) _hasLastMode = false;
                        if (WriteMode(writer, ChargeMode.Inhibit, reason, reading.Capacity, isConflict))
                        {
                            if (isConflict) RecordConflict(conflictFrom, ChargeMode.Inhibit, reading.Capacity);
                            _forceReconcile = false;
                        }
                    }
                }
            }

            return clearedBypass;
        }

        public ChargeMode? OnShutdown(BatteryReading reading, LimiterConfig cfg, IChargeModeWriter writer)
        {
            int cap = (reading != null) ? reading.Capacity : 100;
            if (!cfg.Enabled || cfg.Bypass)
            {
                if (State != LimiterState.Disabled)
                {
                    WriteMode(writer, ChargeMode.Auto, "shutdown_auto", cap, false);
                }
                return ChargeMode.Auto;
            }

            bool wantHold = cfg.OffHold && cap > cfg.StartPct;
            if (wantHold && HoldSupported)
            {
                string err;
                if (writer.SetMode(ChargeMode.Hold, out err))
                {
                    Log(string.Format("[shutdown] cap={0}% -> hold", cap));
                    _hasLastMode = true;
                    _lastWrittenMode = ChargeMode.Hold;
                    _lastWriteUtc = _clock();
                    return ChargeMode.Hold;
                }
                // Firmware may refuse `hold` (e.g. OMEN 878A error 0x35) while accepting auto/inhibit.
                // Never leave EC in running-only `inhibit` across power-off: fall back to `auto`.
                if (WriteMode(writer, ChargeMode.Auto, "shutdown_hold_fallback", cap, false))
                {
                    Log("Firmware rejected 'hold' (" + err + "); falling back to 'auto' and disabling hold.");
                    HoldRejected = true;
                    return ChargeMode.Auto;
                }
                return null;
            }

            return WriteMode(writer, ChargeMode.Auto, "shutdown", cap, false) ? (ChargeMode?)ChargeMode.Auto : null;
        }
    }

    /// <summary>
    /// Lightweight read-only detector for HP OMEN Gaming Hub processes/services that
    /// may share root\wmi:hpqBIntM or overwrite command 0x2B.
    /// </summary>
    public static class OmenDetector
    {
        private static readonly string[] KnownProcesses = new string[]
        {
            "OmenCommandCenterBackground",
            "OMENCommandCenter",
            "OmenCap",
            "OmenOverlay",
            "OMENStudio"
        };

        public static OmenStatus Check()
        {
            OmenStatus st = new OmenStatus();
            List<string> found = new List<string>(4);
            for (int i = 0; i < KnownProcesses.Length; i++)
            {
                string name = KnownProcesses[i];
                try
                {
                    Process[] procs = Process.GetProcessesByName(name);
                    if (procs != null && procs.Length > 0)
                    {
                        found.Add(name);
                        for (int j = 0; j < procs.Length; j++)
                        {
                            try { procs[j].Dispose(); } catch { }
                        }
                    }
                }
                catch { }
            }

            st.Processes = found.ToArray();
            st.Active = found.Count > 0;
            // Only query Win32_Service when no known OMEN process was already matched.
            st.ServiceRunning = st.Active ? true : IsServiceRunning("HPOmenCap");

            if (st.Active)
            {
                if (found.Contains("OmenCommandCenterBackground") || found.Contains("OMENCommandCenter"))
                    st.Summary = "OMEN Hub running";
                else
                    st.Summary = "HP OMEN svc active";
            }
            else if (st.ServiceRunning)
            {
                st.Active = true;
                st.Summary = "HPOmenCap active";
            }
            else
            {
                st.Summary = "Idle (no OMEN Hub)";
            }
            return st;
        }

        private static bool IsServiceRunning(string serviceName)
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                    @"root\cimv2",
                    "SELECT State FROM Win32_Service WHERE Name = '" + serviceName + "'"))
                using (ManagementObjectCollection col = s.Get())
                {
                    foreach (ManagementObject mo in col)
                    {
                        using (mo)
                        {
                            object state = mo["State"];
                            if (state != null && string.Equals(state.ToString(), "Running", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// Windows HP WMI client for root\wmi hpqBIntM command type 0x2B (GBCC / SBCC).
    /// Caches scope, instance path, and schema metadata; retries transient contention
    /// caused by OMEN Gaming Hub sharing the same BIOS WMI endpoint.
    /// </summary>
    public sealed class HpWmiBackend : IChargeModeWriter
    {
        private const string WmiNamespace = @"root\wmi";
        private const string WmiClass = "hpqBIntM";
        private const string InputClass = "hpqBDataIn";
        private const uint CmdRead = 0x01;
        private const uint CmdWrite = 0x02;
        private const uint CmdTypeBatteryChargeMode = 0x2B;
        private const uint ReturnInvalidParams = 0x05;

        private readonly object _sync = new object();
        private ManagementScope _scope = null;
        private string _cachedInstancePath = null;
        private bool _schemaCached = false;
        private bool _signIsUInt32 = false;
        private int _cachedMaxLen = 0;

        private static byte[] EncodeModePayload(ChargeMode mode)
        {
            // Strictly whitelisted 4-byte LE values matching driver/hp-wmi.c:
            // auto = 0x0000, inhibit = 0x0500, hold = 0x0300.
            // Force-discharge (0x0200) and ship modes (0x0600/0x0700) are NEVER allowed.
            switch (mode)
            {
                case ChargeMode.Auto: return new byte[] { 0x00, 0x00, 0x00, 0x00 };
                case ChargeMode.Inhibit: return new byte[] { 0x00, 0x05, 0x00, 0x00 };
                case ChargeMode.Hold: return new byte[] { 0x00, 0x03, 0x00, 0x00 };
                default: throw new ArgumentOutOfRangeException("mode");
            }
        }

        private static bool IsTransientWmiError(Exception ex)
        {
            ManagementException mex = ex as ManagementException;
            if (mex != null)
            {
                ManagementStatus st = mex.ErrorCode;
                if (st == ManagementStatus.CallCanceled ||
                    st == ManagementStatus.ServerTooBusy ||
                    st == ManagementStatus.Timedout ||
                    st == ManagementStatus.Failed ||
                    st == ManagementStatus.InvalidObject ||
                    st == ManagementStatus.NotFound ||
                    st == ManagementStatus.ResetToDefault ||
                    st == ManagementStatus.ShuttingDown)
                {
                    return true;
                }
            }
            COMException cex = ex as COMException;
            if (cex != null)
            {
                uint hr = unchecked((uint)cex.ErrorCode);
                if (hr == 0x80010001u || hr == 0x8001010Au || hr == 0x800706BAu || hr == 0x800706BEu)
                    return true;
            }
            return false;
        }

        private void ResetCache()
        {
            _scope = null;
            _cachedInstancePath = null;
            _schemaCached = false;
        }

        private ManagementScope EnsureScope()
        {
            if (_scope != null && _scope.IsConnected) return _scope;
            ConnectionOptions opts = new ConnectionOptions();
            opts.Timeout = TimeSpan.FromSeconds(4);
            opts.Impersonation = ImpersonationLevel.Impersonate;
            ManagementScope s = new ManagementScope(WmiNamespace, opts);
            s.Connect();
            _scope = s;
            return s;
        }

        private ManagementObject OpenInstance(out string error)
        {
            error = null;
            ManagementScope scope;
            try
            {
                scope = EnsureScope();
            }
            catch (UnauthorizedAccessException)
            {
                error = "Access denied to root\\wmi. Run as Administrator.";
                return null;
            }
            catch (Exception ex)
            {
                ResetCache();
                error = ex.Message;
                return null;
            }

            if (!string.IsNullOrEmpty(_cachedInstancePath))
            {
                try
                {
                    ManagementObject obj = new ManagementObject(scope, new ManagementPath(_cachedInstancePath), null);
                    obj.Get();
                    return obj;
                }
                catch
                {
                    _cachedInstancePath = null;
                }
            }

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM " + WmiClass)))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    ManagementObject fallback = null;
                    foreach (ManagementObject inst in results)
                    {
                        bool hasRead = false;
                        bool hasWrite = false;
                        List<string> methods = GetMethodNamesSafe(inst);
                        for (int i = 0; i < methods.Count; i++)
                        {
                            if (methods[i] == "hpqBIOSInt4") hasRead = true;
                            if (methods[i] == "hpqBIOSInt0") hasWrite = true;
                        }
                        if (hasRead && hasWrite)
                        {
                            if (fallback != null) fallback.Dispose();
                            _cachedInstancePath = inst.Path.RelativePath;
                            return inst;
                        }
                        if (fallback == null) fallback = inst;
                        else inst.Dispose();
                    }
                    if (fallback != null)
                    {
                        _cachedInstancePath = fallback.Path.RelativePath;
                        return fallback;
                    }
                    error = "WMI class root\\wmi:" + WmiClass + " has no instances (not supported HP firmware).";
                    return null;
                }
            }
            catch (ManagementException mex)
            {
                error = "WMI error (" + mex.ErrorCode + "): " + mex.Message;
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                error = "Access denied to root\\wmi. Run as Administrator.";
                return null;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static List<string> GetMethodNamesSafe(ManagementObject inst)
        {
            List<string> list = new List<string>(8);
            try
            {
                using (ManagementClass mc = new ManagementClass(inst.Scope, new ManagementPath(inst.ClassPath.ClassName), null))
                {
                    foreach (MethodData md in mc.Methods) list.Add(md.Name);
                }
            }
            catch { }
            return list;
        }

        private void CacheSchema(ManagementBaseObject dataIn)
        {
            if (_schemaCached) return;
            try
            {
                PropertyData signProp = dataIn.Properties["Sign"];
                _signIsUInt32 = (signProp != null && !signProp.IsArray && signProp.Type == CimType.UInt32);
            }
            catch { _signIsUInt32 = false; }

            _cachedMaxLen = 0;
            try
            {
                PropertyData pd = dataIn.Properties["hpqBData"];
                if (pd != null && pd.Qualifiers != null)
                {
                    foreach (QualifierData q in pd.Qualifiers)
                    {
                        if (string.Equals(q.Name, "MAX", StringComparison.OrdinalIgnoreCase))
                        {
                            int maxVal = Convert.ToInt32(q.Value);
                            if (maxVal >= 4 && maxVal <= 4096) _cachedMaxLen = maxVal;
                            break;
                        }
                    }
                }
            }
            catch { _cachedMaxLen = 0; }
            _schemaCached = true;
        }

        private static string FindEmbeddedParamName(ManagementBaseObject obj, string preferred)
        {
            if (obj == null) return null;
            foreach (PropertyData p in obj.Properties)
            {
                if (string.Equals(p.Name, preferred, StringComparison.OrdinalIgnoreCase)) return p.Name;
            }
            foreach (PropertyData p in obj.Properties)
            {
                if (p.Type == CimType.Object) return p.Name;
            }
            return null;
        }

        private static bool HasProperty(ManagementBaseObject obj, string name)
        {
            foreach (PropertyData p in obj.Properties)
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private bool InvokeRaw(uint command, uint cmdType, byte[] payload, uint size, int outSize, out uint returnCode, out byte[] outBytes, out string error)
        {
            returnCode = 0xFFFFFFFFu;
            outBytes = null;
            error = null;

            string methodName = (outSize == 0) ? "hpqBIOSInt0" : "hpqBIOSInt4";
            int[] backoffMs = new int[] { 0, 80, 200 };

            for (int retry = 0; retry < backoffMs.Length; retry++)
            {
                if (backoffMs[retry] > 0) Thread.Sleep(backoffMs[retry]);

                ManagementObject inst = OpenInstance(out error);
                if (inst == null)
                {
                    if (retry + 1 < backoffMs.Length && error != null && error.IndexOf("Access denied", StringComparison.OrdinalIgnoreCase) < 0 && error.IndexOf("no instances", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        ResetCache();
                        continue;
                    }
                    return false;
                }

                bool retryOuter = false;
                try
                {
                    using (inst)
                    using (ManagementClass inClass = new ManagementClass(inst.Scope, new ManagementPath(InputClass), null))
                    using (ManagementBaseObject dataIn = inClass.CreateInstance())
                    {
                        CacheSchema(dataIn);
                        int[] bufSizes = (_cachedMaxLen > 0)
                            ? new int[] { _cachedMaxLen }
                            : new int[] { Math.Max(4, payload != null ? payload.Length : 0), 128 };

                        for (int attempt = 0; attempt < bufSizes.Length; attempt++)
                        {
                            try
                            {
                                if (_signIsUInt32)
                                    dataIn["Sign"] = 0x55434553u; // "SECU" LE
                                else
                                    dataIn["Sign"] = new byte[] { 0x53, 0x45, 0x43, 0x55 };

                                dataIn["Command"] = command;
                                dataIn["CommandType"] = cmdType;
                                dataIn["Size"] = size;

                                byte[] buf = new byte[bufSizes[attempt]];
                                if (payload != null && payload.Length > 0)
                                    Array.Copy(payload, 0, buf, 0, Math.Min(payload.Length, buf.Length));
                                dataIn["hpqBData"] = buf;

                                using (ManagementBaseObject inParams = inst.GetMethodParameters(methodName))
                                {
                                    string inName = FindEmbeddedParamName(inParams, "InData");
                                    if (inName == null)
                                    {
                                        error = "Method " + methodName + " has no InData parameter.";
                                        return false;
                                    }
                                    inParams[inName] = dataIn;

                                    InvokeMethodOptions invOpts = new InvokeMethodOptions();
                                    invOpts.Timeout = TimeSpan.FromSeconds(4);

                                    using (ManagementBaseObject outParams = inst.InvokeMethod(methodName, inParams, invOpts))
                                    {
                                        if (outParams == null)
                                        {
                                            if (outSize == 0)
                                            {
                                                returnCode = 0;
                                                return true;
                                            }
                                            error = methodName + " returned null output.";
                                            retryOuter = true;
                                            break;
                                        }

                                        string outName = FindEmbeddedParamName(outParams, "OutData");
                                        ManagementBaseObject outData = (outName != null) ? (outParams[outName] as ManagementBaseObject) : null;

                                        if (outData != null)
                                        {
                                            using (outData)
                                            {
                                                object rcObj = HasProperty(outData, "rwReturnCode") ? outData["rwReturnCode"] : null;
                                                returnCode = (rcObj != null) ? Convert.ToUInt32(rcObj) : 0u;
                                                if (outSize > 0 && HasProperty(outData, "Data"))
                                                    outBytes = outData["Data"] as byte[];
                                                if (returnCode != 0)
                                                {
                                                    error = ModeHelper.DescribeReturnCode(returnCode);
                                                    return false;
                                                }
                                                return true;
                                            }
                                        }

                                        if (HasProperty(outParams, "rwReturnCode"))
                                        {
                                            returnCode = Convert.ToUInt32(outParams["rwReturnCode"]);
                                            if (outSize > 0 && HasProperty(outParams, "Data"))
                                                outBytes = outParams["Data"] as byte[];
                                            if (returnCode != 0)
                                            {
                                                error = ModeHelper.DescribeReturnCode(returnCode);
                                                return false;
                                            }
                                            return true;
                                        }

                                        if (outSize == 0)
                                        {
                                            returnCode = 0;
                                            return true;
                                        }

                                        error = "Unexpected OutData format from " + methodName + ".";
                                        return false;
                                    }
                                }
                            }
                            catch (ManagementException mex)
                            {
                                error = "WMI error (" + mex.ErrorCode + "): " + mex.Message;
                                if (attempt + 1 < bufSizes.Length &&
                                    (mex.ErrorCode == ManagementStatus.InvalidParameter ||
                                     mex.ErrorCode == ManagementStatus.TypeMismatch))
                                {
                                    continue;
                                }
                                if (IsTransientWmiError(mex))
                                {
                                    ResetCache();
                                    retryOuter = true;
                                    break;
                                }
                                return false;
                            }
                            catch (Exception ex)
                            {
                                error = ex.Message;
                                if (IsTransientWmiError(ex))
                                {
                                    ResetCache();
                                    retryOuter = true;
                                    break;
                                }
                                return false;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    if (IsTransientWmiError(ex))
                    {
                        ResetCache();
                        retryOuter = true;
                    }
                    else
                    {
                        return false;
                    }
                }

                if (!retryOuter) return false;
            }
            return false;
        }

        public bool SetMode(ChargeMode mode, out string error)
        {
            byte[] payload = EncodeModePayload(mode);
            lock (_sync)
            {
                uint rc;
                byte[] unused;
                return InvokeRaw(CmdWrite, CmdTypeBatteryChargeMode, payload, 4u, 0, out rc, out unused, out error);
            }
        }

        public string ReadMode(out uint returnCode, out byte rawByte, out string error)
        {
            rawByte = 0xFF;
            lock (_sync)
            {
                byte[] outBytes;
                bool ok = InvokeRaw(CmdRead, CmdTypeBatteryChargeMode, new byte[4], 4u, 4, out returnCode, out outBytes, out error);
                if (!ok && returnCode == ReturnInvalidParams)
                {
                    ok = InvokeRaw(CmdRead, CmdTypeBatteryChargeMode, new byte[4], 0u, 4, out returnCode, out outBytes, out error);
                }
                if (!ok) return null;
                if (outBytes == null || outBytes.Length == 0)
                {
                    error = "Empty response from 0x2B read.";
                    return null;
                }
                rawByte = outBytes[0];
                return ModeHelper.DecodeFirmwareByte(rawByte);
            }
        }

        public bool IsSupported(out string mode, out string detail)
        {
            uint rc;
            byte raw;
            string err;
            mode = ReadMode(out rc, out raw, out err);
            if (mode == null)
            {
                detail = err ?? "0x2B read failed";
                return false;
            }
            if (mode == "no_battery")
            {
                detail = "Firmware reported no_battery (0xFF).";
                return false;
            }
            detail = "OK (raw=0x" + raw.ToString("X2") + ", mode=" + mode + ")";
            return true;
        }

        public string BuildDiagnosticsReport()
        {
            StringBuilder sb = new StringBuilder(1024);
            sb.AppendLine("=== HP Battery Limiter v2.0 Diagnostics (Read-Only) ===");
            sb.AppendLine("Time       : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Elevated   : " + Program.IsAdministrator());
            sb.AppendLine("System     : " + ReadWmiScalar(@"root\cimv2", "SELECT Manufacturer, Model FROM Win32_ComputerSystem", "Manufacturer", "Model"));
            sb.AppendLine("Board      : " + ReadWmiScalar(@"root\cimv2", "SELECT Manufacturer, Product FROM Win32_BaseBoard", "Manufacturer", "Product"));
            sb.AppendLine("BIOS       : " + ReadWmiScalar(@"root\cimv2", "SELECT SMBIOSBIOSVersion FROM Win32_BIOS", "SMBIOSBIOSVersion", null));

            BatteryReading br = WindowsBatteryReader.Read();
            sb.AppendLine(string.Format("OS Battery : present={0}, cap={1}%, ac={2}, charging={3}, raw={4}",
                br.Present, br.Capacity, br.OnAc, br.IsCharging, br.RawStatus));

            OmenStatus omen = OmenDetector.Check();
            sb.AppendLine(string.Format("OMEN Hub   : active={0}, service_HPOmenCap={1}, procs=[{2}]",
                omen.Active, omen.ServiceRunning, string.Join(", ", omen.Processes)));

            sb.AppendLine();
            sb.AppendLine("--- root\\wmi hpqBIntM Instances ---");
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(WmiNamespace, "SELECT * FROM " + WmiClass))
                using (ManagementObjectCollection c = s.Get())
                {
                    int count = 0;
                    foreach (ManagementObject inst in c)
                    {
                        using (inst)
                        {
                            count++;
                            sb.AppendLine("Instance #" + count + ": " + inst.Path.RelativePath);
                            List<string> methods = GetMethodNamesSafe(inst);
                            sb.AppendLine("Methods    : " + string.Join(", ", methods.ToArray()));
                        }
                    }
                    if (count == 0) sb.AppendLine("(no instances found)");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR listing hpqBIntM: " + ex.Message);
            }

            sb.AppendLine();
            sb.AppendLine("--- hpqBDataIn Schema ---");
            try
            {
                using (ManagementClass mc = new ManagementClass(WmiNamespace, InputClass, null))
                {
                    foreach (PropertyData p in mc.Properties)
                    {
                        string maxInfo = "";
                        foreach (QualifierData q in p.Qualifiers)
                        {
                            if (string.Equals(q.Name, "MAX", StringComparison.OrdinalIgnoreCase))
                                maxInfo = " [MAX=" + q.Value + "]";
                        }
                        sb.AppendLine("  " + p.Name + " : " + p.Type + (p.IsArray ? "[]" : "") + maxInfo);
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR inspecting hpqBDataIn: " + ex.Message);
            }

            sb.AppendLine();
            sb.AppendLine("--- WMI 0x2B Read (GBCC) ---");
            uint rc;
            byte raw;
            string err;
            string mode = ReadMode(out rc, out raw, out err);
            if (mode != null)
            {
                sb.AppendLine("SUCCESS: return_code=0x" + rc.ToString("X") + ", raw_byte=0x" + raw.ToString("X2") + ", mode=" + mode);
                sb.AppendLine("Status : " + (mode == "no_battery" ? "NO BATTERY" : "SUPPORTED"));
            }
            else
            {
                sb.AppendLine("FAILED : return_code=0x" + rc.ToString("X") + " (" + err + ")");
                sb.AppendLine("Status : UNSUPPORTED (or not running as Administrator)");
            }

            return sb.ToString();
        }

        private static string ReadWmiScalar(string ns, string query, string prop1, string prop2)
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(ns, query))
                using (ManagementObjectCollection c = s.Get())
                {
                    foreach (ManagementObject mo in c)
                    {
                        using (mo)
                        {
                            string v1 = mo[prop1] != null ? mo[prop1].ToString().Trim() : "";
                            string v2 = (prop2 != null && mo[prop2] != null) ? mo[prop2].ToString().Trim() : "";
                            return (v1 + " " + v2).Trim();
                        }
                    }
                }
            }
            catch { }
            return "Unknown";
        }
    }

    /// <summary>
    /// Zero-allocation OS battery status reader using Win32 GetSystemPowerStatus.
    /// </summary>
    public static class WindowsBatteryReader
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps);

        public static BatteryReading Read()
        {
            BatteryReading r = new BatteryReading();
            SYSTEM_POWER_STATUS sps;
            if (!GetSystemPowerStatus(out sps))
            {
                r.Present = false;
                r.RawStatus = "Unknown";
                return r;
            }

            bool noBat = (sps.BatteryFlag == 255) || ((sps.BatteryFlag & 128) != 0);
            bool invalidPct = (sps.BatteryLifePercent > 100);
            r.Present = !noBat && !invalidPct;
            r.Capacity = r.Present ? (int)sps.BatteryLifePercent : 0;
            r.OnAc = (sps.ACLineStatus == 1);
            r.IsCharging = r.Present && ((sps.BatteryFlag & 8) != 0);
            r.IsFull = r.Present && r.OnAc && !r.IsCharging && r.Capacity >= 99;
            r.RawStatus = "flag=0x" + sps.BatteryFlag.ToString("X2") + ",ac=" + sps.ACLineStatus;
            return r;
        }
    }

    public static class MemoryHelper
    {
        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr minSize, IntPtr maxSize);

        public static void TrimWorkingSet()
        {
            try
            {
                using (Process p = Process.GetCurrentProcess())
                {
                    SetProcessWorkingSetSize(p.Handle, (IntPtr)(-1), (IntPtr)(-1));
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Creates a battery-safe, non-expiring elevated Scheduled Task via XML v1.2 so
    /// Windows never stops the limiter when unplugging AC or after 72 hours.
    /// </summary>
    public static class AutostartHelper
    {
        private const string TaskName = "HpBatteryLimiter";

        public static bool IsEnabled()
        {
            int code;
            string output;
            RunSchtasks("/Query /TN \"" + TaskName + "\"", out code, out output);
            return code == 0;
        }

        public static bool SetEnabled(bool enable, out string error)
        {
            error = null;
            int code;
            string output;
            if (enable)
            {
                string exe = Application.ExecutablePath;
                string workDir = Path.GetDirectoryName(exe) ?? "";
                string userId = "";
                try
                {
                    using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    {
                        if (id.User != null) userId = id.User.Value;
                    }
                }
                catch { }

                string xml = BuildTaskXml(exe, workDir, userId);
                string tmpXml = Path.Combine(Path.GetTempPath(), "HpBatteryLimiter_task_" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    File.WriteAllText(tmpXml, xml, Encoding.Unicode);
                    RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tmpXml + "\" /F", out code, out output);
                }
                finally
                {
                    try { if (File.Exists(tmpXml)) File.Delete(tmpXml); } catch { }
                }
            }
            else
            {
                RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out code, out output);
                if (code != 0 && output != null && output.IndexOf("cannot find", StringComparison.OrdinalIgnoreCase) >= 0)
                    code = 0;
            }
            if (code != 0)
            {
                error = string.IsNullOrEmpty(output) ? ("schtasks exit code " + code) : output.Trim();
                return false;
            }
            return true;
        }

        private static string BuildTaskXml(string exePath, string workDir, string userSid)
        {
            string escExe = SecurityElement.Escape(exePath);
            string escDir = SecurityElement.Escape(workDir);
            string escSid = SecurityElement.Escape(userSid);
            StringBuilder sb = new StringBuilder(1024);
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <RegistrationInfo>");
            sb.AppendLine("    <Description>HP WMI 0x2B Battery Charge Limiter (silent elevated autostart, battery-safe)</Description>");
            sb.AppendLine("  </RegistrationInfo>");
            sb.AppendLine("  <Triggers>");
            sb.AppendLine("    <LogonTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            if (!string.IsNullOrEmpty(escSid))
                sb.AppendLine("      <UserId>" + escSid + "</UserId>");
            sb.AppendLine("      <Delay>PT5S</Delay>");
            sb.AppendLine("    </LogonTrigger>");
            sb.AppendLine("  </Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            if (!string.IsNullOrEmpty(escSid))
                sb.AppendLine("      <UserId>" + escSid + "</UserId>");
            sb.AppendLine("      <LogonType>InteractiveToken</LogonType>");
            sb.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
            sb.AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>");
            sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            sb.AppendLine("    <IdleSettings>");
            sb.AppendLine("      <StopOnIdleEnd>false</StopOnIdleEnd>");
            sb.AppendLine("      <RestartOnIdle>false</RestartOnIdle>");
            sb.AppendLine("    </IdleSettings>");
            sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("    <Hidden>false</Hidden>");
            sb.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            sb.AppendLine("    <WakeToRun>false</WakeToRun>");
            sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            sb.AppendLine("    <Priority>7</Priority>");
            sb.AppendLine("    <RestartOnFailure>");
            sb.AppendLine("      <Interval>PT1M</Interval>");
            sb.AppendLine("      <Count>3</Count>");
            sb.AppendLine("    </RestartOnFailure>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec>");
            sb.AppendLine("      <Command>" + escExe + "</Command>");
            sb.AppendLine("      <Arguments>--minimized</Arguments>");
            if (!string.IsNullOrEmpty(escDir))
                sb.AppendLine("      <WorkingDirectory>" + escDir + "</WorkingDirectory>");
            sb.AppendLine("    </Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            return sb.ToString();
        }

        private static void RunSchtasks(string args, out int exitCode, out string output)
        {
            exitCode = -1;
            output = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    string e = p.StandardError.ReadToEnd();
                    p.WaitForExit(10000);
                    exitCode = p.ExitCode;
                    output = (o + " " + e).Trim();
                }
            }
            catch (Exception ex)
            {
                output = ex.Message;
            }
        }
    }

    public sealed class TelemetrySnapshot
    {
        public BatteryReading Reading;
        public LimiterConfig Config;
        public LimiterState State;
        public bool Supported;
        public bool TransientBusy;
        public string FirmwareMode;
        public string Error;
        public OmenStatus Omen;
        public int ConflictsBlocked;
        public int PollIntervalSec;
    }

    public sealed class LimiterAppContext : ApplicationContext
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private const string ShowEventName = @"Local\HpBatteryLimiter_ShowEvent";
        private const long MaxLogBytes = 524288;

        private readonly string _configPath = LimiterConfig.DefaultPath;
        private readonly string _logPath = Path.Combine(LimiterConfig.DefaultDir, "limiter.log");
        private readonly string _logOldPath = Path.Combine(LimiterConfig.DefaultDir, "limiter.log.old");
        private readonly object _stateLock = new object();
        private readonly object _logFileLock = new object();

        private readonly HpWmiBackend _wmi = new HpWmiBackend();
        private readonly HysteresisLimiter _limiter;
        private LimiterConfig _config;

        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _miStatus;
        private readonly ToolStripMenuItem _miOmen;
        private readonly ToolStripMenuItem _miEnable;
        private readonly ToolStripMenuItem _miBypass;
        private readonly ControlForm _form;
        private readonly System.Windows.Forms.Timer _pollTimer;

        private EventWaitHandle _showEvent;
        private RegisteredWaitHandle _showWaitReg;

        private int _tickCount = 0;
        private int _workerBusy = 0;
        private volatile bool _pausedForSleep = false;
        private bool _allowExit = false;

        private bool _wmiEverSupported = false;
        private bool _wmiSupported = false;
        private int _consecutiveWmiErrors = 0;
        private string _lastFwMode = "unknown";
        private OmenStatus _omenStatus = new OmenStatus();
        private DateTime _lastOmenCheckUtc = DateTime.MinValue;
        private long _logSizeBytes = -1;
        private readonly List<string> _recentLogs = new List<string>(128);
        private string _lastIconKey = "";

        public LimiterAppContext(bool startMinimized)
        {
            _config = LimiterConfig.Load(_configPath);
            _limiter = new HysteresisLimiter(AddLog);
            _limiter.HoldSupported = !_config.HoldUnsupported;

            _miStatus = new ToolStripMenuItem("Battery: --% | Starting...");
            _miStatus.Enabled = false;
            _miOmen = new ToolStripMenuItem("OMEN Guard: checking...");
            _miOmen.Enabled = false;
            _miEnable = new ToolStripMenuItem("Enable Charge Limiter", null, OnTrayToggleEnable);
            _miBypass = new ToolStripMenuItem("One-Shot Charge to 100%", null, OnTrayToggleBypass);

            ToolStripMenuItem miPresets = new ToolStripMenuItem("Quick Presets");
            miPresets.DropDownItems.Add("80% / 75% (Balanced)", null, delegate { ApplyPreset(80, 75); });
            miPresets.DropDownItems.Add("70% / 65% (Mostly Docked)", null, delegate { ApplyPreset(70, 65); });
            miPresets.DropDownItems.Add("60% / 55% (Max Lifespan)", null, delegate { ApplyPreset(60, 55); });
            miPresets.DropDownItems.Add("90% / 85% (Travel Prep)", null, delegate { ApplyPreset(90, 85); });

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add(_miStatus);
            menu.Items.Add(_miOmen);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_miEnable);
            menu.Items.Add(_miBypass);
            menu.Items.Add(miPresets);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open Control Window", null, delegate { ShowWindow(); });
            menu.Items.Add("Diagnostics (Read-Only Probe)", null, delegate { ShowDiagnostics(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { ExitApplication(); });

            _tray = new NotifyIcon();
            _tray.ContextMenuStrip = menu;
            _tray.Text = "HP Battery Limiter";
            _tray.DoubleClick += delegate { ShowWindow(); };
            UpdateTrayIcon(0, LimiterState.Starting, false, false);
            _tray.Visible = true;

            _form = new ControlForm(this);
            _form.FormClosing += OnFormClosing;
            _form.SyncFromConfig(_config);

            RegisterShowEvent();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionEnding += OnSessionEnding;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = 5000;
            _pollTimer.Tick += OnPollTimerTick;
            _pollTimer.Start();

            AddLog(string.Format("Started v2.0 (stop={0}%, start={1}%, enabled={2}, off_hold={3}, omen_guard={4}).",
                _config.StopPct, _config.StartPct, _config.Enabled, _config.OffHold, _config.OmenGuard));
            ScheduleTick(true, true);

            if (!startMinimized)
            {
                _form.Show();
            }
            else
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(2500);
                    MemoryHelper.TrimWorkingSet();
                });
            }
        }

        private void RegisterShowEvent()
        {
            try
            {
                _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                _showWaitReg = ThreadPool.RegisterWaitForSingleObject(
                    _showEvent,
                    delegate(object state, bool timedOut)
                    {
                        if (!timedOut && !_allowExit)
                            UiBeginInvoke(delegate { ShowWindow(); });
                    },
                    null, -1, false);
            }
            catch { }
        }

        public static void SignalExistingInstance()
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowEventName))
                {
                    ev.Set();
                }
            }
            catch { }
        }

        private int ComputeDriftIntervalTicks()
        {
            lock (_stateLock)
            {
                if (_config.OmenGuard && _limiter.HadRecentConflict(120.0))
                    return 2; // 10 s recovery window after blocking an override
                if (_config.OmenGuard && _omenStatus.Active)
                    return 3; // 15 s while OMEN Gaming Hub is actively running
                return 6;     // 30 s normal low-overhead drift check
            }
        }

        private void OnPollTimerTick(object sender, EventArgs e)
        {
            _tickCount++;
            int intervalTicks = ComputeDriftIntervalTicks();
            bool checkFw = (_tickCount % intervalTicks) == 0;
            ScheduleTick(checkFw, false);
        }

        private void AddLog(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
            lock (_stateLock)
            {
                _recentLogs.Add(line);
                if (_recentLogs.Count > 120) _recentLogs.RemoveAt(0);
            }
            lock (_logFileLock)
            {
                try
                {
                    if (!Directory.Exists(LimiterConfig.DefaultDir))
                        Directory.CreateDirectory(LimiterConfig.DefaultDir);
                    if (_logSizeBytes < 0)
                        _logSizeBytes = File.Exists(_logPath) ? new FileInfo(_logPath).Length : 0;
                    if (_logSizeBytes > MaxLogBytes)
                    {
                        try
                        {
                            if (File.Exists(_logOldPath)) File.Delete(_logOldPath);
                            File.Move(_logPath, _logOldPath);
                        }
                        catch { }
                        _logSizeBytes = 0;
                    }
                    string entry = line + Environment.NewLine;
                    File.AppendAllText(_logPath, entry, Encoding.UTF8);
                    _logSizeBytes += Encoding.UTF8.GetByteCount(entry);
                }
                catch { }
            }
            UiBeginInvoke(delegate
            {
                if (_form != null && !_form.IsDisposed && _form.Visible)
                    _form.AppendLog(line);
            });
        }

        private void UiBeginInvoke(Action action)
        {
            try
            {
                if (_form != null && !_form.IsDisposed && _form.IsHandleCreated)
                    _form.BeginInvoke(action);
            }
            catch { }
        }

        private void ScheduleTick(bool checkFwDrift, bool probeSupport)
        {
            if (_pausedForSleep || _allowExit) return;
            if (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    RunTickInternal(checkFwDrift, probeSupport);
                }
                catch (Exception ex)
                {
                    AddLog("Tick error: " + ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _workerBusy, 0);
                }
            });
        }

        private void RunTickInternal(bool checkFwDrift, bool probeSupport)
        {
            if (_pausedForSleep) return;

            BatteryReading reading = WindowsBatteryReader.Read();
            DateTime nowUtc = DateTime.UtcNow;

            // Check OMEN Gaming Hub presence at most once every 30 s (or on first probe).
            OmenStatus omen;
            if (probeSupport || (nowUtc - _lastOmenCheckUtc).TotalSeconds >= 30.0)
            {
                omen = OmenDetector.Check();
                bool firstCheck = (_lastOmenCheckUtc == DateTime.MinValue);
                bool changed = (!firstCheck && omen.Active != _omenStatus.Active);
                _lastOmenCheckUtc = nowUtc;
                lock (_stateLock) _omenStatus = omen;
                if (firstCheck && omen.Active)
                    AddLog("OMEN Guard: detected " + string.Join(", ", omen.Processes) + (omen.ServiceRunning && omen.Processes.Length == 0 ? "HPOmenCap" : "") + " — adaptive guard active.");
                else if (changed)
                    AddLog(omen.Active ? "OMEN Guard: OMEN Hub started — tightening drift checks." : "OMEN Guard: OMEN Hub exited — relaxing drift checks to 30s.");
            }
            else
            {
                lock (_stateLock) omen = _omenStatus;
            }

            bool supported = _wmiSupported;
            bool transientBusy = false;
            string fwMode = _lastFwMode;
            string err = "";

            if (probeSupport || !supported)
            {
                string detail;
                string probedMode;
                bool ok = _wmi.IsSupported(out probedMode, out detail);
                if (ok)
                {
                    supported = true;
                    _wmiEverSupported = true;
                    _consecutiveWmiErrors = 0;
                    fwMode = probedMode;
                    if (probeSupport && !_wmiSupported)
                        AddLog("WMI 0x2B detected: " + detail);
                }
                else
                {
                    err = detail;
                    _consecutiveWmiErrors++;
                    // Never drop a previously confirmed machine into "Unsupported" because
                    // OMEN Gaming Hub caused a transient WMI contention error.
                    if (_wmiEverSupported && (detail == null || detail.IndexOf("0x2B unsupported", StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        supported = true;
                        transientBusy = true;
                    }
                    else
                    {
                        supported = false;
                        if (probeSupport) AddLog("WMI 0x2B unavailable: " + detail);
                    }
                }
            }

            TelemetrySnapshot snap = new TelemetrySnapshot();
            bool saveNeeded = false;
            int conflicts;

            lock (_stateLock)
            {
                _wmiSupported = supported;

                if (supported && reading.Present)
                {
                    _limiter.HoldSupported = !_config.HoldUnsupported;
                    bool cleared = _limiter.Tick(reading, _config, _wmi, checkFwDrift);
                    if (cleared) saveNeeded = true;

                    if (reading.OnAc && (checkFwDrift || probeSupport))
                    {
                        uint rc;
                        byte raw;
                        string rerr;
                        string m = _wmi.ReadMode(out rc, out raw, out rerr);
                        if (m != null)
                        {
                            fwMode = m;
                            _consecutiveWmiErrors = 0;
                            transientBusy = false;
                        }
                        else if (_wmiEverSupported)
                        {
                            transientBusy = true;
                            err = rerr ?? "WMI busy";
                        }
                    }
                }

                _lastFwMode = fwMode;
                conflicts = _limiter.ConflictsBlocked;
                snap.Reading = reading;
                snap.Config = _config.Clone();
                snap.State = _limiter.State;
                snap.Supported = supported;
                snap.TransientBusy = transientBusy;
                snap.FirmwareMode = fwMode;
                snap.Error = err;
                snap.Omen = omen;
                snap.ConflictsBlocked = conflicts;
            }

            snap.PollIntervalSec = ComputeDriftIntervalTicks() * 5;
            if (saveNeeded) snap.Config.Save(_configPath);

            UiBeginInvoke(delegate
            {
                RefreshUi(snap);
            });
        }

        private void RefreshUi(TelemetrySnapshot snap)
        {
            string acText = snap.Reading.OnAc ? "AC" : "Bat";
            string stateLabel = !snap.Supported ? "Unsupported" : (!snap.Config.Enabled ? "Disabled" : ModeHelper.ToName(snap.State));
            if (snap.TransientBusy) stateLabel = stateLabel + " (retrying)";

            string trayTip = string.Format("HP Bat: {0}% ({1}) - {2}", snap.Reading.Capacity, acText, stateLabel);
            if (trayTip.Length > 63) trayTip = trayTip.Substring(0, 63);
            _tray.Text = trayTip;

            _miStatus.Text = string.Format("Battery: {0}% ({1}) | {2} | FW: {3}",
                snap.Reading.Capacity, acText, stateLabel, snap.FirmwareMode);
            _miOmen.Text = string.Format("OMEN Guard: {0} | {1}s | {2} blocked",
                snap.Omen.Active ? "active" : "idle", snap.PollIntervalSec, snap.ConflictsBlocked);
            _miEnable.Checked = snap.Config.Enabled;
            _miEnable.Enabled = snap.Supported;
            _miBypass.Checked = snap.Config.Bypass;
            _miBypass.Enabled = snap.Supported && snap.Config.Enabled;

            bool guardAlert = _limiter.HadRecentConflict(60.0);
            UpdateTrayIcon(snap.Reading.Capacity, snap.State, snap.Supported && snap.Config.Enabled, guardAlert);

            if (_form != null && !_form.IsDisposed)
                _form.UpdateTelemetry(snap);
        }

        private void UpdateTrayIcon(int pct, LimiterState state, bool active, bool guardAlert)
        {
            Color bg;
            if (!active) bg = Color.FromArgb(82, 88, 99);
            else if (state == LimiterState.Limiting) bg = Color.FromArgb(16, 152, 108);
            else if (state == LimiterState.Charging) bg = Color.FromArgb(37, 118, 224);
            else if (state == LimiterState.Bypassed) bg = Color.FromArgb(209, 130, 18);
            else bg = Color.FromArgb(82, 88, 99);

            string text = (pct > 0 && pct < 100) ? pct.ToString() : (pct >= 100 ? "F" : "--");
            string key = text + "|" + bg.ToArgb() + "|" + (guardAlert ? "1" : "0");
            if (key == _lastIconKey) return;
            _lastIconKey = key;

            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    g.Clear(Color.Transparent);

                    using (GraphicsPath pill = ControlForm.CreateRoundedRect(new RectangleF(1, 1, 30, 30), 7f))
                    using (Brush b = new SolidBrush(bg))
                    using (Pen p = new Pen(Color.FromArgb(170, 255, 255, 255), 1.4f))
                    {
                        g.FillPath(b, pill);
                        g.DrawPath(p, pill);
                    }

                    using (Font f = new Font("Segoe UI", text.Length >= 2 ? 11.5f : 12.5f, FontStyle.Bold, GraphicsUnit.Point))
                    using (Brush tb = new SolidBrush(Color.White))
                    using (StringFormat sf = new StringFormat())
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawString(text, f, tb, new RectangleF(0, 1, 32, 31), sf);
                    }

                    if (guardAlert)
                    {
                        using (Brush alertBrush = new SolidBrush(Color.FromArgb(251, 191, 36)))
                        using (Pen ring = new Pen(Color.FromArgb(18, 21, 28), 1.5f))
                        {
                            g.FillEllipse(alertBrush, 21, 2, 9, 9);
                            g.DrawEllipse(ring, 21, 2, 9, 9);
                        }
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon tmp = Icon.FromHandle(hIcon))
                    {
                        Icon newIcon = (Icon)tmp.Clone();
                        Icon old = _tray.Icon;
                        _tray.Icon = newIcon;
                        if (old != null) old.Dispose();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private void ApplyPreset(int stopPct, int startPct)
        {
            LimiterConfig c;
            lock (_stateLock) c = _config.Clone();
            ApplyNewConfig(true, stopPct, startPct, c.OffHold, false, c.OmenGuard, false);
            if (_form != null && !_form.IsDisposed)
            {
                lock (_stateLock) _form.SyncFromConfig(_config);
            }
        }

        public void ApplyNewConfig(bool enabled, int stopPct, int startPct, bool offHold, bool bypass, bool omenGuard, bool retryHold)
        {
            LimiterConfig snap;
            bool needProbe;
            lock (_stateLock)
            {
                _config.Enabled = enabled;
                _config.StopPct = stopPct;
                _config.StartPct = startPct;
                _config.OffHold = offHold;
                _config.Bypass = enabled && bypass;
                _config.OmenGuard = omenGuard;
                if (retryHold)
                {
                    _config.HoldUnsupported = false;
                    _limiter.HoldSupported = true;
                    _limiter.HoldRejected = false;
                }
                _config.Sanitize();
                _limiter.ResetForReconfigure();
                snap = _config.Clone();
                needProbe = !_wmiEverSupported;
            }
            snap.Save(_configPath);
            AddLog(string.Format("Config applied: enabled={0}, stop={1}%, start={2}%, off_hold={3}, bypass={4}, omen_guard={5}",
                snap.Enabled, snap.StopPct, snap.StartPct, snap.OffHold, snap.Bypass, snap.OmenGuard));
            ScheduleTick(true, needProbe);
        }

        private void OnTrayToggleEnable(object sender, EventArgs e)
        {
            LimiterConfig c;
            lock (_stateLock) c = _config.Clone();
            ApplyNewConfig(!c.Enabled, c.StopPct, c.StartPct, c.OffHold, false, c.OmenGuard, false);
        }

        private void OnTrayToggleBypass(object sender, EventArgs e)
        {
            LimiterConfig c;
            lock (_stateLock) c = _config.Clone();
            ApplyNewConfig(c.Enabled, c.StopPct, c.StartPct, c.OffHold, !c.Bypass, c.OmenGuard, false);
        }

        private void ApplyOffStatePolicySync(string cause)
        {
            _pausedForSleep = true;
            for (int i = 0; i < 20; i++)
            {
                if (Interlocked.CompareExchange(ref _workerBusy, 1, 0) == 0) break;
                Thread.Sleep(50);
            }
            try
            {
                bool saveNeeded = false;
                LimiterConfig snap;
                lock (_stateLock)
                {
                    if (!_wmiSupported) return;
                    BatteryReading reading = WindowsBatteryReader.Read();
                    _limiter.HoldSupported = !_config.HoldUnsupported;
                    _limiter.HoldRejected = false;
                    AddLog("Applying off-state policy (" + cause + ")...");
                    _limiter.OnShutdown(reading, _config, _wmi);
                    if (_limiter.HoldRejected)
                    {
                        _config.HoldUnsupported = true;
                        saveNeeded = true;
                    }
                    snap = _config.Clone();
                }
                if (saveNeeded) snap.Save(_configPath);
            }
            finally
            {
                Interlocked.Exchange(ref _workerBusy, 0);
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                ApplyOffStatePolicySync("suspend");
            }
            else if (e.Mode == PowerModes.Resume)
            {
                AddLog("System resumed; reconciling WMI 0x2B (t+0.5s & t+5s for OMEN/EC settle)...");
                lock (_stateLock) _limiter.OnResume();
                _pausedForSleep = false;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(500);
                    ScheduleTick(true, true);
                    Thread.Sleep(4500);
                    ScheduleTick(true, false);
                });
            }
            else if (e.Mode == PowerModes.StatusChange)
            {
                ScheduleTick(true, false);
            }
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            _allowExit = true;
            ApplyOffStatePolicySync("session_ending:" + e.Reason);
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideWindow();
            }
        }

        public void HideWindow()
        {
            if (_form != null && !_form.IsDisposed) _form.Hide();
            MemoryHelper.TrimWorkingSet();
        }

        public void ShowWindow()
        {
            if (!_form.Visible)
            {
                _form.ReloadLogs(GetRecentLogs());
                _form.Show();
            }
            if (_form.WindowState == FormWindowState.Minimized)
                _form.WindowState = FormWindowState.Normal;
            _form.Activate();
        }

        public void ShowDiagnostics()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string report = _wmi.BuildDiagnosticsReport();
                UiBeginInvoke(delegate
                {
                    try { Clipboard.SetText(report); } catch { }
                    MessageBox.Show(report + "\r\n(Copied to clipboard.)",
                        "HP Battery Limiter — Diagnostics",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                });
            });
        }

        public void ClearRecentLogs()
        {
            lock (_stateLock) _recentLogs.Clear();
        }

        public void ExitApplication()
        {
            _allowExit = true;
            _pollTimer.Stop();
            _pollTimer.Dispose();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            if (_showWaitReg != null) { _showWaitReg.Unregister(null); _showWaitReg = null; }
            if (_showEvent != null) { _showEvent.Close(); _showEvent = null; }
            ApplyOffStatePolicySync("exit");
            _tray.Visible = false;
            Icon old = _tray.Icon;
            _tray.Icon = null;
            if (old != null) old.Dispose();
            _tray.Dispose();
            if (_form != null && !_form.IsDisposed) _form.Dispose();
            ExitThread();
        }

        public List<string> GetRecentLogs()
        {
            lock (_stateLock) return new List<string>(_recentLogs);
        }

        public string GetLogText()
        {
            lock (_stateLock) return string.Join(Environment.NewLine, _recentLogs.ToArray());
        }
    }

    public sealed class BatteryGaugeBar : Control
    {
        public int Capacity = 80;
        public int StartPct = 75;
        public int StopPct = 80;
        public Color FillColor = Color.FromArgb(16, 185, 129);

        public BatteryGaugeBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Size = new Size(388, 16);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(27, 32, 43));

            RectangleF track = new RectangleF(0, 3, Width - 1, Height - 7);
            using (GraphicsPath tp = ControlForm.CreateRoundedRect(track, 5f))
            using (Brush tb = new SolidBrush(Color.FromArgb(16, 20, 28)))
            using (Pen border = new Pen(Color.FromArgb(46, 54, 72), 1f))
            {
                g.FillPath(tb, tp);
                int clamped = Math.Max(0, Math.Min(100, Capacity));
                if (clamped > 0)
                {
                    float fw = Math.Max(8f, (track.Width * clamped) / 100f);
                    if (fw > track.Width) fw = track.Width;
                    using (GraphicsPath fp = ControlForm.CreateRoundedRect(new RectangleF(track.X, track.Y, fw, track.Height), 5f))
                    using (Brush fb = new SolidBrush(FillColor))
                    {
                        g.FillPath(fb, fp);
                    }
                }
                g.DrawPath(border, tp);
            }

            // Min (Start %) marker
            float sx = (track.Width * Math.Max(0, Math.Min(100, StartPct))) / 100f;
            using (Pen sp = new Pen(Color.FromArgb(148, 163, 184), 2f))
                g.DrawLine(sp, sx, 0, sx, Height - 1);

            // Max (Stop %) marker
            float ex = (track.Width * Math.Max(0, Math.Min(100, StopPct))) / 100f;
            using (Pen ep = new Pen(Color.FromArgb(230, 255, 250), 2f))
                g.DrawLine(ep, ex, 0, ex, Height - 1);
        }
    }

    public sealed class ControlForm : Form
    {
        private static readonly Color BgWindow = Color.FromArgb(18, 21, 28);
        private static readonly Color BgCard = Color.FromArgb(27, 32, 43);
        private static readonly Color BorderCard = Color.FromArgb(44, 51, 68);
        private static readonly Color TextPrimary = Color.FromArgb(236, 240, 246);
        private static readonly Color TextMuted = Color.FromArgb(156, 166, 186);
        private static readonly Color AccentEmerald = Color.FromArgb(16, 152, 108);
        private static readonly Color AccentBlue = Color.FromArgb(37, 118, 224);
        private static readonly Color AccentAmber = Color.FromArgb(209, 130, 18);
        private static readonly Color AccentRed = Color.FromArgb(185, 68, 56);
        private static readonly Color AccentSlate = Color.FromArgb(72, 79, 94);

        private readonly LimiterAppContext _ctx;

        private readonly Font _fontTitle = new Font("Segoe UI", 12.5f, FontStyle.Bold);
        private readonly Font _fontSub = new Font("Segoe UI", 8.2f, FontStyle.Regular);
        private readonly Font _fontBadge = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        private readonly Font _fontPct = new Font("Segoe UI", 22f, FontStyle.Bold);
        private readonly Font _fontLog = new Font("Consolas", 8.1f, FontStyle.Regular);

        private readonly Label _badgeLabel;
        private readonly Label _pctLabel;
        private readonly Label _bandLabel;
        private readonly BatteryGaugeBar _gauge;
        private readonly Label _acLabel;
        private readonly Label _osStatusLabel;
        private readonly Label _fwModeLabel;
        private readonly Label _omenLabel;
        private readonly Label _errorLabel;

        private readonly CheckBox _chkEnabled;
        private readonly NumericUpDown _numStop;
        private readonly NumericUpDown _numStart;
        private readonly CheckBox _chkOffHold;
        private readonly CheckBox _chkBypass;
        private readonly CheckBox _chkOmenGuard;
        private readonly CheckBox _chkAutostart;
        private readonly Button _btnRetryHold;
        private readonly Button _btnApply;
        private readonly TextBox _logBox;

        private bool _syncing = false;
        private bool _disposedFonts = false;
        private Icon _windowIcon = null;

        public ControlForm(LimiterAppContext ctx)
        {
            _ctx = ctx;

            Text = "HP Battery Limiter";
            ClientSize = new Size(460, 576);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgWindow;
            ForeColor = TextPrimary;
            Font = new Font("Segoe UI", 9f, FontStyle.Regular);

            try
            {
                _windowIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (_windowIcon != null) Icon = _windowIcon;
            }
            catch { }

            // Header bar
            Panel logoBadge = new Panel();
            logoBadge.Location = new Point(16, 14);
            logoBadge.Size = new Size(34, 34);
            logoBadge.BackColor = BgWindow;
            logoBadge.Paint += PaintHeaderLogo;
            Controls.Add(logoBadge);

            Label title = new Label();
            title.Text = "HP Battery Limiter";
            title.Font = _fontTitle;
            title.ForeColor = TextPrimary;
            title.Location = new Point(58, 11);
            title.AutoSize = true;
            Controls.Add(title);

            Label subtitle = new Label();
            subtitle.Text = "WMI 0x2B Charge Controller  •  v2.0";
            subtitle.Font = _fontSub;
            subtitle.ForeColor = TextMuted;
            subtitle.Location = new Point(59, 33);
            subtitle.AutoSize = true;
            Controls.Add(subtitle);

            _badgeLabel = new Label();
            _badgeLabel.Text = "Starting";
            _badgeLabel.TextAlign = ContentAlignment.MiddleCenter;
            _badgeLabel.Font = _fontBadge;
            _badgeLabel.BackColor = AccentSlate;
            _badgeLabel.ForeColor = Color.White;
            _badgeLabel.Location = new Point(334, 18);
            _badgeLabel.Size = new Size(110, 26);
            _badgeLabel.Paint += PaintBadgeBorder;
            Controls.Add(_badgeLabel);

            // Telemetry Card
            Panel tel = MakeCard(16, 60, 428, 118);
            Controls.Add(tel);

            _pctLabel = new Label();
            _pctLabel.Text = "--%";
            _pctLabel.Font = _fontPct;
            _pctLabel.ForeColor = Color.White;
            _pctLabel.Location = new Point(14, 8);
            _pctLabel.AutoSize = true;
            tel.Controls.Add(_pctLabel);

            _bandLabel = new Label();
            _bandLabel.Text = "Range: 75% – 80%";
            _bandLabel.Font = _fontSub;
            _bandLabel.ForeColor = TextMuted;
            _bandLabel.Location = new Point(16, 48);
            _bandLabel.AutoSize = true;
            tel.Controls.Add(_bandLabel);

            _acLabel = MakeInfoLabel("Power: --", 134, 10);
            _osStatusLabel = MakeInfoLabel("OS Status: --", 134, 29);
            _fwModeLabel = MakeInfoLabel("Firmware (0x2B): --", 134, 48);
            _omenLabel = MakeInfoLabel("OMEN Guard: checking...", 134, 67);
            _omenLabel.ForeColor = Color.FromArgb(134, 239, 172);
            tel.Controls.Add(_acLabel);
            tel.Controls.Add(_osStatusLabel);
            tel.Controls.Add(_fwModeLabel);
            tel.Controls.Add(_omenLabel);

            _gauge = new BatteryGaugeBar();
            _gauge.Location = new Point(14, 92);
            _gauge.Size = new Size(400, 16);
            tel.Controls.Add(_gauge);

            _errorLabel = new Label();
            _errorLabel.Text = "";
            _errorLabel.Font = _fontSub;
            _errorLabel.ForeColor = Color.FromArgb(251, 191, 36);
            _errorLabel.Location = new Point(16, 182);
            _errorLabel.Size = new Size(428, 16);
            Controls.Add(_errorLabel);

            // Settings Card
            Panel cfgCard = MakeCard(16, 202, 428, 206);
            Controls.Add(cfgCard);

            _chkEnabled = MakeCheck("Enable battery charge limiter", 14, 12, 340);
            cfgCard.Controls.Add(_chkEnabled);

            Label lblStop = MakeInfoLabel("Max charge (Stop %)", 34, 42);
            cfgCard.Controls.Add(lblStop);

            _numStop = new NumericUpDown();
            _numStop.Minimum = 50;
            _numStop.Maximum = 95;
            _numStop.Value = 80;
            _numStop.Location = new Point(332, 39);
            _numStop.Width = 78;
            _numStop.BackColor = Color.FromArgb(18, 21, 28);
            _numStop.ForeColor = Color.White;
            _numStop.ValueChanged += OnThresholdChanged;
            cfgCard.Controls.Add(_numStop);

            Label lblStart = MakeInfoLabel("Min charge (Resume %)", 34, 71);
            cfgCard.Controls.Add(lblStart);

            _numStart = new NumericUpDown();
            _numStart.Minimum = 20;
            _numStart.Maximum = 79;
            _numStart.Value = 75;
            _numStart.Location = new Point(332, 68);
            _numStart.Width = 78;
            _numStart.BackColor = Color.FromArgb(18, 21, 28);
            _numStart.ForeColor = Color.White;
            _numStart.ValueChanged += OnThresholdChanged;
            cfgCard.Controls.Add(_numStart);

            _chkOffHold = MakeCheck("Hold limit while sleeping / shut down (0x0300)", 34, 100, 314);
            cfgCard.Controls.Add(_chkOffHold);

            _btnRetryHold = MakeButton("Retry", 352, 98, 58, 24, AccentSlate);
            _btnRetryHold.Visible = false;
            _btnRetryHold.Click += delegate
            {
                _ctx.ApplyNewConfig(_chkEnabled.Checked, (int)_numStop.Value, (int)_numStart.Value, true, _chkBypass.Checked, _chkOmenGuard.Checked, true);
            };
            cfgCard.Controls.Add(_btnRetryHold);

            _chkBypass = MakeCheck("One-shot charge to 100% (resets automatically)", 34, 125, 376);
            cfgCard.Controls.Add(_chkBypass);

            _chkOmenGuard = MakeCheck("OMEN Conflict Guard (auto-tighten checks & recover)", 34, 150, 380);
            cfgCard.Controls.Add(_chkOmenGuard);

            _chkAutostart = MakeCheck("Start at Windows login (no UAC, battery-safe task)", 14, 177, 400);
            _chkAutostart.Checked = AutostartHelper.IsEnabled();
            _chkAutostart.CheckedChanged += OnAutostartChanged;
            cfgCard.Controls.Add(_chkAutostart);

            // Action Buttons
            _btnApply = MakeButton("Apply", 16, 418, 106, 32, AccentEmerald);
            _btnApply.Font = _fontBadge;
            _btnApply.Click += delegate
            {
                _ctx.ApplyNewConfig(_chkEnabled.Checked, (int)_numStop.Value, (int)_numStart.Value,
                    _chkOffHold.Checked, _chkBypass.Checked, _chkOmenGuard.Checked, false);
                _btnApply.Text = "Applied";
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 900;
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    if (!IsDisposed && !_btnApply.IsDisposed) _btnApply.Text = "Apply";
                };
                t.Start();
            };
            Controls.Add(_btnApply);

            Button btnDiag = MakeButton("Diagnostics", 130, 418, 110, 32, AccentSlate);
            btnDiag.Click += delegate { _ctx.ShowDiagnostics(); };
            Controls.Add(btnDiag);

            Button btnHide = MakeButton("Hide to Tray", 248, 418, 106, 32, AccentSlate);
            btnHide.Click += delegate { _ctx.HideWindow(); };
            Controls.Add(btnHide);

            Button btnExit = MakeButton("Quit", 362, 418, 82, 32, Color.FromArgb(68, 42, 46));
            btnExit.Click += delegate { _ctx.ExitApplication(); };
            Controls.Add(btnExit);

            // Log header
            Label logHdr = new Label();
            logHdr.Text = "Activity Log";
            logHdr.Font = _fontSub;
            logHdr.ForeColor = TextMuted;
            logHdr.Location = new Point(16, 458);
            logHdr.AutoSize = true;
            Controls.Add(logHdr);

            LinkLabel lnkCopy = new LinkLabel();
            lnkCopy.Text = "Copy";
            lnkCopy.Font = _fontSub;
            lnkCopy.LinkColor = Color.FromArgb(96, 165, 250);
            lnkCopy.Location = new Point(372, 458);
            lnkCopy.AutoSize = true;
            lnkCopy.Click += delegate
            {
                try { Clipboard.SetText(_ctx.GetLogText()); } catch { }
            };
            Controls.Add(lnkCopy);

            LinkLabel lnkClear = new LinkLabel();
            lnkClear.Text = "Clear";
            lnkClear.Font = _fontSub;
            lnkClear.LinkColor = TextMuted;
            lnkClear.Location = new Point(410, 458);
            lnkClear.AutoSize = true;
            lnkClear.Click += delegate
            {
                _ctx.ClearRecentLogs();
                _logBox.Clear();
            };
            Controls.Add(lnkClear);

            _logBox = new TextBox();
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.BorderStyle = BorderStyle.FixedSingle;
            _logBox.BackColor = Color.FromArgb(12, 14, 19);
            _logBox.ForeColor = Color.FromArgb(176, 188, 206);
            _logBox.Font = _fontLog;
            _logBox.Location = new Point(16, 476);
            _logBox.Size = new Size(428, 86);
            Controls.Add(_logBox);

            _chkEnabled.CheckedChanged += delegate { UpdateControlSensitivity(true, false); };

            ReloadLogs(_ctx.GetRecentLogs());

            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
        }

        public static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
        {
            float d = radius * 2f;
            GraphicsPath path = new GraphicsPath();
            if (d <= 0f)
            {
                path.AddRectangle(bounds);
                return path;
            }
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static Panel MakeCard(int x, int y, int w, int h)
        {
            Panel p = new Panel();
            p.BackColor = BgCard;
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(BorderCard, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private void PaintHeaderLogo(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (_windowIcon != null)
            {
                Control ctrl = sender as Control;
                int cw = (ctrl != null) ? ctrl.Width : 34;
                int ch = (ctrl != null) ? ctrl.Height : 34;
                g.DrawIcon(_windowIcon, new Rectangle(0, 0, cw, ch));
                return;
            }
            using (GraphicsPath sq = CreateRoundedRect(new RectangleF(1, 1, 31, 31), 7f))
            using (Brush bg = new SolidBrush(Color.FromArgb(20, 26, 36)))
            using (Pen bd = new Pen(Color.FromArgb(46, 56, 76), 1.2f))
            {
                g.FillPath(bg, sq);
                g.DrawPath(bd, sq);
            }
            using (Brush term = new SolidBrush(Color.FromArgb(148, 163, 184)))
                g.FillRectangle(term, 13, 6, 8, 3);
            using (Pen body = new Pen(Color.FromArgb(148, 163, 184), 1.6f))
            using (GraphicsPath bp = CreateRoundedRect(new RectangleF(9, 9, 16, 19), 2.5f))
                g.DrawPath(body, bp);
            using (Brush fill = new SolidBrush(Color.FromArgb(16, 185, 129)))
                g.FillRectangle(fill, 11.5f, 15f, 11f, 10.5f);
            using (Pen cap = new Pen(Color.FromArgb(230, 255, 250), 2f))
                g.DrawLine(cap, 10, 14, 24, 14);
        }

        private static void PaintBadgeBorder(object sender, PaintEventArgs e)
        {
            Label lbl = sender as Label;
            if (lbl == null) return;
            using (Pen pen = new Pen(Color.FromArgb(70, 255, 255, 255), 1f))
                e.Graphics.DrawRectangle(pen, 0, 0, lbl.Width - 1, lbl.Height - 1);
        }

        private static Label MakeInfoLabel(string text, int x, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = Color.FromArgb(204, 214, 228);
            l.Location = new Point(x, y);
            l.AutoSize = true;
            return l;
        }

        private static CheckBox MakeCheck(string text, int x, int y, int w)
        {
            CheckBox cb = new CheckBox();
            cb.Text = text;
            cb.Location = new Point(x, y);
            cb.Size = new Size(w, 21);
            cb.ForeColor = Color.FromArgb(228, 232, 240);
            return cb;
        }

        private static Button MakeButton(string text, int x, int y, int w, int h, Color bg)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Color.FromArgb(56, 65, 84);
            b.BackColor = bg;
            b.ForeColor = Color.White;
            b.Cursor = Cursors.Hand;
            return b;
        }

        private void OnThresholdChanged(object sender, EventArgs e)
        {
            int maxStart = Math.Max(20, (int)_numStop.Value - 1);
            if (_numStart.Value > maxStart) _numStart.Value = maxStart;
            _numStart.Maximum = maxStart;
            _bandLabel.Text = string.Format("Range: {0}% – {1}%", (int)_numStart.Value, (int)_numStop.Value);
            _gauge.StartPct = (int)_numStart.Value;
            _gauge.StopPct = (int)_numStop.Value;
            _gauge.Invalidate();
        }

        private void OnAutostartChanged(object sender, EventArgs e)
        {
            if (_syncing) return;
            string err;
            if (!AutostartHelper.SetEnabled(_chkAutostart.Checked, out err))
            {
                MessageBox.Show("Failed to update login task:\r\n" + err,
                    "HP Battery Limiter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _syncing = true;
                _chkAutostart.Checked = AutostartHelper.IsEnabled();
                _syncing = false;
            }
        }

        public void SyncFromConfig(LimiterConfig cfg)
        {
            _syncing = true;
            _chkEnabled.Checked = cfg.Enabled;
            _numStop.Value = Math.Max(50, Math.Min(95, cfg.StopPct));
            int maxStart = Math.Max(20, (int)_numStop.Value - 1);
            _numStart.Maximum = maxStart;
            _numStart.Value = Math.Max(20, Math.Min(maxStart, cfg.StartPct));
            _chkOffHold.Checked = cfg.OffHold;
            _chkBypass.Checked = cfg.Bypass;
            _chkOmenGuard.Checked = cfg.OmenGuard;
            _bandLabel.Text = string.Format("Range: {0}% – {1}%", (int)_numStart.Value, (int)_numStop.Value);
            _gauge.StartPct = (int)_numStart.Value;
            _gauge.StopPct = (int)_numStop.Value;
            UpdateControlSensitivity(true, cfg.HoldUnsupported);
            _syncing = false;
        }

        private void UpdateControlSensitivity(bool supported, bool holdUnsupported)
        {
            bool en = _chkEnabled.Checked;
            _chkEnabled.Enabled = supported;
            _numStop.Enabled = supported && en;
            _numStart.Enabled = supported && en;
            _chkOffHold.Enabled = supported && en && !holdUnsupported;
            _chkOffHold.Text = holdUnsupported
                ? "Hold limit when off (unsupported by firmware)"
                : "Hold limit while sleeping / shut down (0x0300)";
            _btnRetryHold.Visible = supported && holdUnsupported;
            _chkBypass.Enabled = supported && en;
            _chkOmenGuard.Enabled = supported && en;
            _btnApply.Enabled = supported;
        }

        public void UpdateTelemetry(TelemetrySnapshot snap)
        {
            BatteryReading r = snap.Reading;
            LimiterConfig cfg = snap.Config;
            LimiterState state = snap.State;

            _pctLabel.Text = r.Present ? (r.Capacity + "%") : "N/A";
            _acLabel.Text = "Power: " + (r.OnAc ? "AC Adapter (Plugged in)" : "Battery (Unplugged)");
            _osStatusLabel.Text = "OS Status: " + (r.IsFull ? "Full" : (r.IsCharging ? "Charging" : (r.OnAc ? "Not Charging" : "Discharging")));
            _fwModeLabel.Text = "Firmware (0x2B): " + (snap.Supported ? snap.FirmwareMode : "unavailable");

            if (snap.Omen != null)
            {
                string guardTxt = snap.Config.OmenGuard
                    ? string.Format("Guard: {0} ({1}s, {2} blocked)",
                        snap.Omen.Active ? "OMEN active" : "idle", snap.PollIntervalSec, snap.ConflictsBlocked)
                    : string.Format("Guard: off ({0}s poll)", snap.PollIntervalSec);
                _omenLabel.Text = guardTxt;
                _omenLabel.ForeColor = (snap.ConflictsBlocked > 0)
                    ? Color.FromArgb(251, 191, 36)
                    : (snap.Omen.Active ? Color.FromArgb(134, 239, 172) : TextMuted);
            }

            if (!snap.Supported)
                _errorLabel.Text = "WMI 0x2B unavailable: " + snap.Error;
            else if (snap.TransientBusy)
                _errorLabel.Text = "WMI contention detected — retrying automatically...";
            else
                _errorLabel.Text = "";

            Color badgeColor;
            string badgeText;
            if (!snap.Supported)
            {
                badgeText = "Unsupported";
                badgeColor = AccentRed;
            }
            else if (!cfg.Enabled)
            {
                badgeText = "Disabled";
                badgeColor = AccentSlate;
            }
            else if (cfg.Bypass)
            {
                badgeText = "Bypassed";
                badgeColor = AccentAmber;
            }
            else if (state == LimiterState.Charging)
            {
                badgeText = "Charging";
                badgeColor = AccentBlue;
            }
            else
            {
                badgeText = snap.TransientBusy ? "Retrying" : "Limiting";
                badgeColor = snap.TransientBusy ? AccentAmber : AccentEmerald;
            }

            _badgeLabel.Text = badgeText;
            _badgeLabel.BackColor = badgeColor;

            _gauge.Capacity = r.Present ? r.Capacity : 0;
            _gauge.StartPct = cfg.StartPct;
            _gauge.StopPct = cfg.StopPct;
            _gauge.FillColor = badgeColor;
            _gauge.Invalidate();

            if (_chkBypass.Checked != cfg.Bypass)
            {
                _syncing = true;
                _chkBypass.Checked = cfg.Bypass;
                _syncing = false;
            }
            UpdateControlSensitivity(snap.Supported, cfg.HoldUnsupported);
        }

        public void ReloadLogs(List<string> lines)
        {
            _logBox.SuspendLayout();
            _logBox.Text = string.Join(Environment.NewLine, lines.ToArray());
            if (_logBox.TextLength > 0) _logBox.AppendText(Environment.NewLine);
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
            _logBox.ResumeLayout();
        }

        public void AppendLog(string line)
        {
            if (_logBox.TextLength > 16000)
                _logBox.Text = _logBox.Text.Substring(_logBox.TextLength - 8000);
            _logBox.AppendText(line + Environment.NewLine);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposedFonts)
            {
                _disposedFonts = true;
                _fontTitle.Dispose();
                _fontSub.Dispose();
                _fontBadge.Dispose();
                _fontPct.Dispose();
                _fontLog.Dispose();
                if (_windowIcon != null) { _windowIcon.Dispose(); _windowIcon = null; }
            }
            base.Dispose(disposing);
        }
    }

    static class SelfTest
    {
        private sealed class FakeWriter : IChargeModeWriter
        {
            public List<ChargeMode> Calls = new List<ChargeMode>();
            public int ReadCalls = 0;
            public string Current = "auto";
            public bool FailNext = false;
            public bool FailReads = false;
            public bool RejectHold = false;
            public bool FailAll = false;

            public bool SetMode(ChargeMode mode, out string error)
            {
                error = null;
                if (FailNext) { FailNext = false; error = "simulated error"; return false; }
                if (FailAll) { error = "node gone"; return false; }
                if (RejectHold && mode == ChargeMode.Hold) { error = "0x35"; return false; }
                Calls.Add(mode);
                Current = ModeHelper.ToName(mode);
                return true;
            }

            public string ReadMode(out uint rc, out byte raw, out string error)
            {
                ReadCalls++;
                if (FailReads || FailAll) { rc = 0xFFFFFFFFu; raw = 0xFF; error = "wmi busy"; return null; }
                rc = 0; raw = 0; error = null;
                return Current;
            }
        }

        private static BatteryReading R(int cap, bool ac, bool full, bool chg)
        {
            BatteryReading r = new BatteryReading();
            r.Capacity = cap; r.OnAc = ac; r.IsFull = full; r.IsCharging = chg; r.Present = true;
            return r;
        }

        private static void Check(bool cond, string msg)
        {
            if (!cond) throw new Exception("ASSERT FAILED: " + msg);
        }

        public static string RunAll()
        {
            DateTime fakeNow = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
            Func<DateTime> clock = delegate { return fakeNow; };

            // 1. Hysteresis band
            HysteresisLimiter lim = new HysteresisLimiter(null, clock);
            FakeWriter fw = new FakeWriter();
            LimiterConfig c = new LimiterConfig();
            c.StopPct = 80; c.StartPct = 75; c.Enabled = true;

            lim.Tick(R(60, true, false, true), c, fw, true);
            Check(lim.State == LimiterState.Charging && fw.Current == "auto", "start below");
            lim.Tick(R(78, true, false, true), c, fw, true);
            Check(lim.State == LimiterState.Charging, "deadband charging");
            lim.Tick(R(80, true, false, false), c, fw, true);
            Check(lim.State == LimiterState.Limiting && fw.Current == "inhibit", "stop reached");
            lim.Tick(R(77, true, false, false), c, fw, true);
            Check(lim.State == LimiterState.Limiting, "deadband limiting");
            lim.Tick(R(75, true, false, false), c, fw, true);
            Check(lim.State == LimiterState.Charging && fw.Current == "auto", "resume charge");

            // 2. Unplugged does not write, replug reconciles
            lim = new HysteresisLimiter(null, clock); fw = new FakeWriter();
            lim.Tick(R(82, true, false, false), c, fw, true);
            int before = fw.Calls.Count;
            lim.Tick(R(50, false, false, false), c, fw, true);
            Check(fw.Calls.Count == before, "unplugged no writes");
            fw.Current = "auto";
            lim.Tick(R(77, true, false, false), c, fw, false);
            Check(fw.Current == "inhibit", "replug reconciles inside deadband");

            // 3. One-shot bypass clears at 100%
            c.Bypass = true;
            Check(!lim.Tick(R(85, true, false, true), c, fw, true), "bypass active");
            Check(lim.State == LimiterState.Bypassed && fw.Current == "auto", "bypass sets auto");
            Check(lim.Tick(R(100, true, true, false), c, fw, true), "bypass cleared at 100%");
            Check(!c.Bypass && lim.State == LimiterState.Limiting && fw.Current == "inhibit", "resumed limiting");

            // 4. Hold rejected fallback
            lim = new HysteresisLimiter(null, clock); fw = new FakeWriter();
            fw.Current = "inhibit"; fw.RejectHold = true;
            ChargeMode? res = lim.OnShutdown(R(85, true, false, false), c, fw);
            Check(res == ChargeMode.Auto && lim.HoldRejected && fw.Current == "auto", "hold rejected fallback");

            // 5. All writes fail -> do NOT mark hold unsupported
            lim = new HysteresisLimiter(null, clock); fw = new FakeWriter();
            fw.FailAll = true;
            res = lim.OnShutdown(R(85, true, false, false), c, fw);
            Check(res == null && !lim.HoldRejected, "all writes fail does not set hold_rejected");

            // 6. OMEN Gaming Hub override detection & recovery
            lim = new HysteresisLimiter(null, clock); fw = new FakeWriter();
            lim.Tick(R(81, true, false, false), c, fw, true);
            Check(lim.State == LimiterState.Limiting && fw.Current == "inhibit", "enter limiting");
            fw.Current = "auto"; // Simulate OMEN Gaming Hub flipping 0x2B back to auto
            lim.Tick(R(81, true, false, false), c, fw, true);
            Check(fw.Current == "inhibit" && lim.ConflictsBlocked == 1, "omen override restored & counted");
            Check(lim.HadRecentConflict(60.0), "recent conflict window active");

            // 7. OS IsCharging lag while FW is already inhibit does NOT spam writes
            lim = new HysteresisLimiter(null, clock); fw = new FakeWriter();
            lim.Tick(R(81, true, false, false), c, fw, true);
            int afterStop = fw.Calls.Count;
            fakeNow = fakeNow.AddSeconds(5);
            lim.Tick(R(81, true, false, true), c, fw, false);
            fakeNow = fakeNow.AddSeconds(5);
            lim.Tick(R(81, true, false, true), c, fw, false);
            Check(fw.Calls.Count == afterStop, "os charging lag while fw=inhibit does not spam writes");
            fakeNow = fakeNow.AddSeconds(15); // Total 25s >= 20s cooldown
            lim.Tick(R(81, true, false, true), c, fw, false);
            Check(fw.Calls.Count == afterStop + 1, "persistent lag triggers gentle re-assert after cooldown");

            // 8. Transient WMI read contention preserves state and avoids spam
            lim = new HysteresisLimiter(null, clock); fw = new FakeWriter();
            lim.Tick(R(81, true, false, false), c, fw, true);
            int wCount = fw.Calls.Count;
            fw.FailReads = true;
            fakeNow = fakeNow.AddSeconds(5);
            lim.Tick(R(81, true, false, true), c, fw, false);
            Check(lim.State == LimiterState.Limiting && fw.Calls.Count == wCount, "transient read error skips premature write");
            fw.FailReads = false;
            fw.Current = "auto";
            lim.Tick(R(81, true, false, false), c, fw, true);
            Check(fw.Current == "inhibit" && lim.ConflictsBlocked == 1, "recovers cleanly once contention clears");

            return "ALL 8 SELF-TESTS PASSED";
        }
    }

    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        public static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal p = new WindowsPrincipal(id);
                    return p.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        private static bool TryRelaunchElevated(string[] args)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < args.Length; i++)
                {
                    if (i > 0) sb.Append(" ");
                    sb.Append("\"" + args[i].Replace("\"", "\\\"") + "\"");
                }
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, sb.ToString());
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void WriteCli(string text, string title)
        {
            if (AttachConsole(-1))
            {
                Console.WriteLine();
                Console.WriteLine(text);
            }
            else
            {
                MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private static void LogCrash(string tag, Exception ex)
        {
            try
            {
                string dir = LimiterConfig.DefaultDir;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + tag + "] " + (ex != null ? ex.ToString() : "null") + Environment.NewLine;
                File.AppendAllText(Path.Combine(dir, "limiter.log"), line, Encoding.UTF8);
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            bool minimized = false;
            bool probe = false;
            bool status = false;
            bool selftest = false;
            bool noElevate = false;
            string setMode = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--minimized" || a == "-m") minimized = true;
                else if (a == "--probe") probe = true;
                else if (a == "--status") status = true;
                else if (a == "--selftest") selftest = true;
                else if (a == "--no-elevate") noElevate = true;
                else if (a == "--set-mode" && i + 1 < args.Length) { setMode = args[++i].ToLowerInvariant(); }
                else if (a == "--help" || a == "-h")
                {
                    WriteCli(
                        "HpBatteryLimiter.exe [options]\r\n" +
                        "  (no args)                     Launch system tray app + control window\r\n" +
                        "  --minimized                   Start hidden in system tray\r\n" +
                        "  --probe                       Read-only WMI 0x2B + OMEN Hub check\r\n" +
                        "  --status                      Print current battery + 0x2B mode\r\n" +
                        "  --set-mode auto|inhibit|hold  Manual whitelisted write test\r\n" +
                        "  --selftest                    Run hysteresis + OMEN guard self-tests\r\n" +
                        "  --no-elevate                  Do not auto-prompt for UAC",
                        "HP Battery Limiter");
                    return;
                }
            }

            if (selftest)
            {
                try { WriteCli(SelfTest.RunAll(), "Self-Test"); }
                catch (Exception ex) { WriteCli(ex.Message, "Self-Test Failed"); Environment.ExitCode = 1; }
                return;
            }

            if (!IsAdministrator() && !noElevate)
            {
                if (TryRelaunchElevated(args)) return;
                MessageBox.Show("Administrator privileges are required to access HP WMI (root\\wmi).",
                    "HP Battery Limiter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (probe)
            {
                HpWmiBackend wmi = new HpWmiBackend();
                WriteCli(wmi.BuildDiagnosticsReport(), "HP Battery Limiter — Probe");
                return;
            }

            if (status)
            {
                HpWmiBackend wmi = new HpWmiBackend();
                BatteryReading br = WindowsBatteryReader.Read();
                OmenStatus om = OmenDetector.Check();
                uint rc; byte raw; string err;
                string m = wmi.ReadMode(out rc, out raw, out err);
                WriteCli(string.Format("Battery: {0}% (AC={1}, Charging={2})\r\nWMI 0x2B: {3}\r\nOMEN Hub: {4}",
                    br.Capacity, br.OnAc, br.IsCharging,
                    m != null ? (m + " (raw=0x" + raw.ToString("X2") + ")") : ("ERROR " + err),
                    om.Summary),
                    "HP Battery Limiter — Status");
                return;
            }

            if (setMode != null)
            {
                ChargeMode cm;
                if (setMode == "auto") cm = ChargeMode.Auto;
                else if (setMode == "inhibit") cm = ChargeMode.Inhibit;
                else if (setMode == "hold") cm = ChargeMode.Hold;
                else
                {
                    WriteCli("Rejected unsafe/unknown mode '" + setMode + "'. Allowed: auto, inhibit, hold.", "HP Battery Limiter");
                    Environment.ExitCode = 1;
                    return;
                }
                HpWmiBackend wmi = new HpWmiBackend();
                string err;
                if (wmi.SetMode(cm, out err))
                    WriteCli("OK: set mode -> " + setMode, "HP Battery Limiter");
                else
                {
                    WriteCli("FAILED: " + err, "HP Battery Limiter");
                    Environment.ExitCode = 1;
                }
                return;
            }

            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                LogCrash("UI_THREAD_EXCEPTION", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                LogCrash("UNHANDLED_EXCEPTION", e.ExceptionObject as Exception);
            };

            bool createdNew;
            using (Mutex singleInstance = new Mutex(true, @"Local\HpBatteryLimiter_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    if (!minimized) LimiterAppContext.SignalExistingInstance();
                    return;
                }
                Application.Run(new LimiterAppContext(minimized));
            }
        }
    }
}
