/*
 * HpBatteryLimiter — Lightweight HP WMI (0x2B) Battery Charge Limiter for Windows
 *
 * Zero external dependencies. Compiles with Windows' built-in .NET Framework 4.x
 * compiler (csc.exe) via build.bat into a single tiny (~40 KB) tray executable.
 *
 * Protocol (same firmware interface as omen-space driver/hp-wmi.c & hp-charge-limit-rs):
 *   WMI namespace : root\WMI
 *   WMI class     : hpqBIntM (methods: hpqBIOSInt4 read, hpqBIOSInt0 write)
 *   Input class   : hpqBDataIn (Sign="SECU", Command=1 read / 2 write, CommandType=0x2B)
 *   Safe write whitelist (4-byte LE payloads — force-discharge & ship modes NEVER sent):
 *     auto    = { 0x00, 0x00, 0x00, 0x00 } (0x0000) — normal charging
 *     inhibit = { 0x00, 0x05, 0x00, 0x00 } (0x0500) — SBIS inhibit charging while running
 *     hold    = { 0x00, 0x03, 0x00, 0x00 } (0x0300) — SBTC hold charging across sleep/shutdown
 *
 * Strict C# 5 syntax for compatibility with Framework64\v4.0.30319\csc.exe.
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("HP Battery Limiter")]
[assembly: System.Reflection.AssemblyDescription("Lightweight HP WMI 0x2B hysteretic battery charge limiter")]
[assembly: System.Reflection.AssemblyProduct("HpBatteryLimiter")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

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

                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# HP Battery Limiter configuration");
                sb.AppendLine("enabled=" + (Enabled ? "true" : "false"));
                sb.AppendLine("stop_pct=" + StopPct);
                sb.AppendLine("start_pct=" + StartPct);
                sb.AppendLine("off_hold=" + (OffHold ? "true" : "false"));
                sb.AppendLine("bypass=" + (Bypass ? "true" : "false"));
                sb.AppendLine("hold_unsupported=" + (HoldUnsupported ? "true" : "false"));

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
    /// Hysteretic charge controller ported 1:1 from omen-space battery_limit.rs
    /// (originally adapted from kralonur/hp-charge-limit-rs).
    /// </summary>
    public sealed class HysteresisLimiter
    {
        public LimiterState State = LimiterState.Starting;
        public bool HoldSupported = true;
        public bool HoldRejected = false;

        private bool _hasLastMode = false;
        private ChargeMode _lastWrittenMode = ChargeMode.Auto;
        private bool _failing = false;
        private bool _hasWasOnAc = false;
        private bool _wasOnAc = false;
        private bool _forceReconcile = false;

        private Action<string> _log;

        public HysteresisLimiter(Action<string> logger)
        {
            _log = logger;
        }

        private void Log(string msg)
        {
            if (_log != null) _log(msg);
        }

        private bool WriteMode(IChargeModeWriter writer, ChargeMode mode, string reason, int capacity)
        {
            string err;
            if (writer.SetMode(mode, out err))
            {
                if (!_hasLastMode || _lastWrittenMode != mode || _failing)
                {
                    Log(string.Format("[{0}] cap={1}% -> {2}", reason, capacity, ModeHelper.ToName(mode)));
                }
                _hasLastMode = true;
                _lastWrittenMode = mode;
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

        /// <summary>
        /// Force fresh reconciliation on next tick without collapsing active Charging vs Limiting.
        /// </summary>
        public void ResetForReconfigure()
        {
            _hasLastMode = false;
            _forceReconcile = true;
        }

        /// <summary>
        /// Mark firmware state stale after sleep/resume so next tick re-asserts mode.
        /// </summary>
        public void OnResume()
        {
            _hasLastMode = false;
            _forceReconcile = true;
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
                if (needAuto && WriteMode(writer, ChargeMode.Auto, "disable", reading.Capacity))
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
            }
            _hasWasOnAc = true;
            _wasOnAc = true;

            if (cfg.Bypass)
            {
                if (State == LimiterState.Bypassed)
                {
                    string fw = checkFwDrift ? ReadModeSafe(writer) : null;
                    bool fwBlocked = (fw != null && ModeHelper.FwIsBlocking(fw));
                    if ((_forceReconcile || fwBlocked)
                        && WriteMode(writer, ChargeMode.Auto, "bypass_keep", reading.Capacity))
                    {
                        _forceReconcile = false;
                    }
                }
                else if (WriteMode(writer, ChargeMode.Auto, "bypass", reading.Capacity))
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
                if (WriteMode(writer, targetMode, reason, reading.Capacity))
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
                    if (WriteMode(writer, ChargeMode.Inhibit, "stop_reached", reading.Capacity))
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
                        if (WriteMode(writer, ChargeMode.Auto, "reassert_auto", reading.Capacity))
                        {
                            _forceReconcile = false;
                        }
                    }
                }
            }
            else if (State == LimiterState.Limiting)
            {
                if (reading.Capacity <= cfg.StartPct)
                {
                    if (WriteMode(writer, ChargeMode.Auto, "resume_charge", reading.Capacity))
                    {
                        State = LimiterState.Charging;
                        _forceReconcile = false;
                    }
                }
                else
                {
                    bool fwDrifted = false;
                    if (checkFwDrift)
                    {
                        string fw = ReadModeSafe(writer);
                        fwDrifted = (fw == null || !ModeHelper.FwIsInhibited(fw));
                    }
                    if (_forceReconcile || reading.IsCharging || fwDrifted)
                    {
                        if (reading.IsCharging || fwDrifted) _hasLastMode = false;
                        if (WriteMode(writer, ChargeMode.Inhibit, "reassert_inhibit", reading.Capacity))
                        {
                            _forceReconcile = false;
                        }
                    }
                }
            }

            return clearedBypass;
        }

        /// <summary>
        /// Apply off-state policy before sleep/shutdown/exit.
        /// </summary>
        public ChargeMode? OnShutdown(BatteryReading reading, LimiterConfig cfg, IChargeModeWriter writer)
        {
            int cap = (reading != null) ? reading.Capacity : 100;
            if (!cfg.Enabled || cfg.Bypass)
            {
                if (State != LimiterState.Disabled)
                {
                    WriteMode(writer, ChargeMode.Auto, "shutdown_auto", cap);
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
                    return ChargeMode.Hold;
                }
                // Firmware may refuse `hold` (e.g. OMEN 878A error 0x35) while accepting auto/inhibit.
                // Never leave EC in running-only `inhibit` across power-off: fall back to `auto`.
                if (WriteMode(writer, ChargeMode.Auto, "shutdown_hold_fallback", cap))
                {
                    Log("Firmware rejected 'hold' (" + err + "); falling back to 'auto' and disabling hold.");
                    HoldRejected = true;
                    return ChargeMode.Auto;
                }
                return null;
            }

            return WriteMode(writer, ChargeMode.Auto, "shutdown", cap) ? (ChargeMode?)ChargeMode.Auto : null;
        }
    }

    /// <summary>
    /// Windows HP WMI client for root\WMI hpqBIntM command type 0x2B (GBCC / SBCC).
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
        private string _cachedInstancePath = null;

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

        private ManagementObject OpenInstance(out string error)
        {
            error = null;
            if (!string.IsNullOrEmpty(_cachedInstancePath))
            {
                try
                {
                    ManagementObject obj = new ManagementObject(WmiNamespace, _cachedInstancePath, null);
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
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(WmiNamespace, "SELECT * FROM " + WmiClass))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    ManagementObject fallback = null;
                    foreach (ManagementObject inst in results)
                    {
                        bool hasRead = false;
                        bool hasWrite = false;
                        foreach (MethodData md in inst.ClassPath != null ? GetMethodsSafe(inst) : new List<MethodData>())
                        {
                            if (md.Name == "hpqBIOSInt4") hasRead = true;
                            if (md.Name == "hpqBIOSInt0") hasWrite = true;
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

        private static List<MethodData> GetMethodsSafe(ManagementObject inst)
        {
            List<MethodData> list = new List<MethodData>();
            try
            {
                using (ManagementClass mc = new ManagementClass(inst.Scope, new ManagementPath(inst.ClassPath.ClassName), null))
                {
                    foreach (MethodData md in mc.Methods) list.Add(md);
                }
            }
            catch { }
            return list;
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

        private static void SetSignature(ManagementBaseObject dataIn)
        {
            PropertyData signProp = dataIn.Properties["Sign"];
            if (signProp != null && !signProp.IsArray && signProp.Type == CimType.UInt32)
            {
                dataIn["Sign"] = 0x55434553u; // "SECU" LE
            }
            else
            {
                dataIn["Sign"] = new byte[] { 0x53, 0x45, 0x43, 0x55 }; // "SECU"
            }
        }

        private static int GetDataMaxLen(ManagementBaseObject dataIn)
        {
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
                            if (maxVal >= 4 && maxVal <= 4096) return maxVal;
                        }
                    }
                }
            }
            catch { }
            return 0;
        }

        private bool InvokeRaw(uint command, uint cmdType, byte[] payload, uint size, int outSize, out uint returnCode, out byte[] outBytes, out string error)
        {
            returnCode = 0xFFFFFFFFu;
            outBytes = null;
            error = null;

            string methodName = (outSize == 0) ? "hpqBIOSInt0" : "hpqBIOSInt4";
            ManagementObject inst = OpenInstance(out error);
            if (inst == null) return false;

            using (inst)
            {
                using (ManagementClass inClass = new ManagementClass(WmiNamespace, InputClass, null))
                using (ManagementBaseObject dataIn = inClass.CreateInstance())
                {
                    int maxLen = GetDataMaxLen(dataIn);
                    int[] bufSizes = (maxLen > 0)
                        ? new int[] { maxLen }
                        : new int[] { Math.Max(4, payload != null ? payload.Length : 0), 128 };

                    for (int attempt = 0; attempt < bufSizes.Length; attempt++)
                    {
                        try
                        {
                            SetSignature(dataIn);
                            dataIn["Command"] = command;
                            dataIn["CommandType"] = cmdType;
                            dataIn["Size"] = size;

                            byte[] buf = new byte[bufSizes[attempt]];
                            if (payload != null && payload.Length > 0)
                            {
                                Array.Copy(payload, 0, buf, 0, Math.Min(payload.Length, buf.Length));
                            }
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

                                using (ManagementBaseObject outParams = inst.InvokeMethod(methodName, inParams, null))
                                {
                                    if (outParams == null)
                                    {
                                        // Some BIOS MOFs return void on hpqBIOSInt0.
                                        if (outSize == 0)
                                        {
                                            returnCode = 0;
                                            return true;
                                        }
                                        error = methodName + " returned null output.";
                                        return false;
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
                                            {
                                                outBytes = outData["Data"] as byte[];
                                            }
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
                                 mex.ErrorCode == ManagementStatus.TypeMismatch ||
                                 mex.ErrorCode == ManagementStatus.Failed))
                            {
                                continue;
                            }
                            return false;
                        }
                        catch (Exception ex)
                        {
                            error = ex.Message;
                            return false;
                        }
                    }
                }
            }
            return false;
        }

        private static bool HasProperty(ManagementBaseObject obj, string name)
        {
            foreach (PropertyData p in obj.Properties)
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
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
                    // Mirror driver/hp-wmi.c retry with insize = 0.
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
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== HP Battery Limiter Diagnostics (Read-Only) ===");
            sb.AppendLine("Time       : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Elevated   : " + Program.IsAdministrator());
            sb.AppendLine("System     : " + ReadWmiScalar("root\\cimv2", "SELECT Manufacturer, Model FROM Win32_ComputerSystem", "Manufacturer", "Model"));
            sb.AppendLine("Board      : " + ReadWmiScalar("root\\cimv2", "SELECT Manufacturer, Product FROM Win32_BaseBoard", "Manufacturer", "Product"));
            sb.AppendLine("BIOS       : " + ReadWmiScalar("root\\cimv2", "SELECT SMBIOSBIOSVersion FROM Win32_BIOS", "SMBIOSBIOSVersion", null));

            BatteryReading br = WindowsBatteryReader.Read();
            sb.AppendLine(string.Format("OS Battery : present={0}, cap={1}%, ac={2}, charging={3}, raw={4}",
                br.Present, br.Capacity, br.OnAc, br.IsCharging, br.RawStatus));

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
                        count++;
                        sb.AppendLine("Instance #" + count + ": " + inst.Path.RelativePath);
                        List<MethodData> methods = GetMethodsSafe(inst);
                        StringBuilder ms = new StringBuilder();
                        for (int i = 0; i < methods.Count; i++)
                        {
                            if (i > 0) ms.Append(", ");
                            ms.Append(methods[i].Name);
                        }
                        sb.AppendLine("Methods    : " + ms.ToString());
                        inst.Dispose();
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

    public static class WindowsBatteryReader
    {
        public static BatteryReading Read()
        {
            PowerStatus ps = SystemInformation.PowerStatus;
            BatteryReading r = new BatteryReading();
            BatteryChargeStatus st = ps.BatteryChargeStatus;
            r.RawStatus = st.ToString();

            bool noBat = (st & BatteryChargeStatus.NoSystemBattery) != 0;
            bool invalidPct = float.IsNaN(ps.BatteryLifePercent) || ps.BatteryLifePercent < 0.0f || ps.BatteryLifePercent > 1.0f;
            r.Present = !noBat && !invalidPct;
            r.Capacity = r.Present ? (int)Math.Round(ps.BatteryLifePercent * 100.0f) : 0;
            if (r.Capacity < 0) r.Capacity = 0;
            if (r.Capacity > 100) r.Capacity = 100;

            r.OnAc = (ps.PowerLineStatus == PowerLineStatus.Online);
            r.IsCharging = (st & BatteryChargeStatus.Charging) != 0;
            r.IsFull = r.Present && r.OnAc && !r.IsCharging && r.Capacity >= 99;
            return r;
        }
    }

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
                string tr = "\\\"" + exe + "\\\" --minimized";
                string args = "/Create /TN \"" + TaskName + "\" /TR \"" + tr + "\" /SC ONLOGON /RL HIGHEST /F";
                RunSchtasks(args, out code, out output);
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

    public sealed class LimiterAppContext : ApplicationContext
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private readonly string _configPath = LimiterConfig.DefaultPath;
        private readonly string _logPath = Path.Combine(LimiterConfig.DefaultDir, "limiter.log");
        private readonly object _stateLock = new object();
        private readonly object _logFileLock = new object();

        private readonly HpWmiBackend _wmi = new HpWmiBackend();
        private readonly HysteresisLimiter _limiter;
        private LimiterConfig _config;

        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _miStatus;
        private readonly ToolStripMenuItem _miEnable;
        private readonly ToolStripMenuItem _miBypass;
        private readonly ControlForm _form;
        private readonly System.Windows.Forms.Timer _pollTimer;

        private int _tickCount = 0;
        private int _workerBusy = 0;
        private volatile bool _pausedForSleep = false;
        private bool _allowExit = false;

        private bool _wmiSupported = false;
        private string _lastFwMode = "unknown";
        private string _lastError = "";
        private BatteryReading _lastReading = WindowsBatteryReader.Read();
        private IntPtr _currentIconHandle = IntPtr.Zero;
        private readonly List<string> _recentLogs = new List<string>();
        private string _lastIconKey = "";

        public LimiterAppContext(bool startMinimized)
        {
            _config = LimiterConfig.Load(_configPath);
            _limiter = new HysteresisLimiter(AddLog);
            _limiter.HoldSupported = !_config.HoldUnsupported;

            _miStatus = new ToolStripMenuItem("Battery: --% | Starting...");
            _miStatus.Enabled = false;
            _miEnable = new ToolStripMenuItem("Enable Charge Limiter", null, OnTrayToggleEnable);
            _miBypass = new ToolStripMenuItem("One-Shot Charge to 100%", null, OnTrayToggleBypass);

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add(_miStatus);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_miEnable);
            menu.Items.Add(_miBypass);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open Control Window", null, delegate { ShowWindow(); });
            menu.Items.Add("Diagnostics (Read-Only Probe)", null, delegate { ShowDiagnostics(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { ExitApplication(); });

            _tray = new NotifyIcon();
            _tray.ContextMenuStrip = menu;
            _tray.Text = "HP Battery Limiter";
            _tray.DoubleClick += delegate { ShowWindow(); };
            UpdateTrayIcon(0, LimiterState.Starting, false);
            _tray.Visible = true;

            _form = new ControlForm(this);
            _form.FormClosing += OnFormClosing;
            _form.SyncFromConfig(_config);

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionEnding += OnSessionEnding;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = 5000;
            _pollTimer.Tick += delegate
            {
                _tickCount++;
                bool checkFw = (_tickCount % 6) == 0; // Every 30 seconds
                ScheduleTick(checkFw, false);
            };
            _pollTimer.Start();

            AddLog("Started (config: stop=" + _config.StopPct + "%, start=" + _config.StartPct + "%, enabled=" + _config.Enabled + ", off_hold=" + _config.OffHold + ").");
            ScheduleTick(true, true);

            if (!startMinimized)
            {
                _form.Show();
            }
        }

        private void AddLog(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
            lock (_stateLock)
            {
                _recentLogs.Add(line);
                if (_recentLogs.Count > 100) _recentLogs.RemoveAt(0);
            }
            lock (_logFileLock)
            {
                try
                {
                    if (!Directory.Exists(LimiterConfig.DefaultDir))
                        Directory.CreateDirectory(LimiterConfig.DefaultDir);
                    if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 524288)
                        File.WriteAllText(_logPath, "", Encoding.UTF8);
                    File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
            UiBeginInvoke(delegate
            {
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
            bool supported = _wmiSupported;
            string fwMode = _lastFwMode;
            string err = "";

            if (probeSupport || !supported)
            {
                string detail;
                string probedMode;
                supported = _wmi.IsSupported(out probedMode, out detail);
                if (supported)
                {
                    fwMode = probedMode;
                    if (probeSupport) AddLog("WMI 0x2B detected: " + detail);
                }
                else
                {
                    err = detail;
                    if (probeSupport) AddLog("WMI 0x2B unavailable: " + detail);
                }
            }

            LimiterState st;
            LimiterConfig cfgSnapshot;
            bool saveNeeded = false;

            lock (_stateLock)
            {
                _wmiSupported = supported;
                _lastReading = reading;
                _lastError = err;

                if (supported && reading.Present)
                {
                    _limiter.HoldSupported = !_config.HoldUnsupported;
                    bool cleared = _limiter.Tick(reading, _config, _wmi, checkFwDrift);
                    if (cleared) saveNeeded = true;
                    if (checkFwDrift || probeSupport)
                    {
                        uint rc;
                        byte raw;
                        string rerr;
                        string m = _wmi.ReadMode(out rc, out raw, out rerr);
                        if (m != null) fwMode = m;
                    }
                }
                _lastFwMode = fwMode;
                st = _limiter.State;
                cfgSnapshot = _config.Clone();
            }

            if (saveNeeded) cfgSnapshot.Save(_configPath);

            UiBeginInvoke(delegate
            {
                RefreshUi(reading, cfgSnapshot, st, supported, fwMode, err);
            });
        }

        private void RefreshUi(BatteryReading reading, LimiterConfig cfg, LimiterState state, bool supported, string fwMode, string err)
        {
            string acText = reading.OnAc ? "AC" : "Battery";
            string stateLabel = !supported ? "Unsupported" : (!cfg.Enabled ? "Disabled" : ModeHelper.ToName(state));

            string trayTip = string.Format("HP Bat: {0}% ({1}) - {2}", reading.Capacity, acText, stateLabel);
            if (trayTip.Length > 63) trayTip = trayTip.Substring(0, 63);
            _tray.Text = trayTip;

            _miStatus.Text = string.Format("Battery: {0}% ({1}) | {2} | FW: {3}", reading.Capacity, acText, stateLabel, fwMode);
            _miEnable.Checked = cfg.Enabled;
            _miEnable.Enabled = supported;
            _miBypass.Checked = cfg.Bypass;
            _miBypass.Enabled = supported && cfg.Enabled;

            UpdateTrayIcon(reading.Capacity, state, supported && cfg.Enabled);
            _form.UpdateTelemetry(reading, cfg, state, supported, fwMode, err);
        }

        private void UpdateTrayIcon(int pct, LimiterState state, bool active)
        {
            Color bg;
            if (!active) bg = Color.FromArgb(90, 96, 106);
            else if (state == LimiterState.Limiting) bg = Color.FromArgb(16, 148, 108);
            else if (state == LimiterState.Charging) bg = Color.FromArgb(37, 118, 224);
            else if (state == LimiterState.Bypassed) bg = Color.FromArgb(209, 130, 18);
            else bg = Color.FromArgb(90, 96, 106);

            string text = (pct > 0 && pct < 100) ? pct.ToString() : (pct >= 100 ? "F" : "--");
            string key = text + "|" + bg.ToArgb();
            if (key == _lastIconKey) return;
            _lastIconKey = key;

            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.Transparent);
                using (Brush b = new SolidBrush(bg))
                {
                    g.FillRectangle(b, 1, 1, 30, 30);
                }
                using (Pen p = new Pen(Color.FromArgb(210, 255, 255, 255), 1.5f))
                {
                    g.DrawRectangle(p, 1, 1, 29, 29);
                }
                using (Font f = new Font("Segoe UI", text.Length >= 2 ? 12f : 13f, FontStyle.Bold, GraphicsUnit.Point))
                using (Brush tb = new SolidBrush(Color.White))
                {
                    StringFormat sf = new StringFormat();
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(text, f, tb, new RectangleF(0, 1, 32, 31), sf);
                }
            }

            IntPtr hIcon = bmp.GetHicon();
            Icon newIcon = (Icon)Icon.FromHandle(hIcon).Clone();
            DestroyIcon(hIcon);
            bmp.Dispose();

            Icon old = _tray.Icon;
            _tray.Icon = newIcon;
            if (old != null) old.Dispose();
            _currentIconHandle = IntPtr.Zero;
        }

        public void ApplyNewConfig(bool enabled, int stopPct, int startPct, bool offHold, bool bypass, bool retryHold)
        {
            LimiterConfig snap;
            lock (_stateLock)
            {
                _config.Enabled = enabled;
                _config.StopPct = stopPct;
                _config.StartPct = startPct;
                _config.OffHold = offHold;
                _config.Bypass = enabled && bypass;
                if (retryHold)
                {
                    _config.HoldUnsupported = false;
                    _limiter.HoldSupported = true;
                    _limiter.HoldRejected = false;
                }
                _config.Sanitize();
                _limiter.ResetForReconfigure();
                snap = _config.Clone();
            }
            snap.Save(_configPath);
            AddLog(string.Format("Config updated: enabled={0}, stop={1}%, start={2}%, off_hold={3}, bypass={4}",
                snap.Enabled, snap.StopPct, snap.StartPct, snap.OffHold, snap.Bypass));
            ScheduleTick(true, true);
        }

        private void OnTrayToggleEnable(object sender, EventArgs e)
        {
            LimiterConfig c;
            lock (_stateLock) c = _config.Clone();
            ApplyNewConfig(!c.Enabled, c.StopPct, c.StartPct, c.OffHold, false, false);
        }

        private void OnTrayToggleBypass(object sender, EventArgs e)
        {
            LimiterConfig c;
            lock (_stateLock) c = _config.Clone();
            ApplyNewConfig(c.Enabled, c.StopPct, c.StartPct, c.OffHold, !c.Bypass, false);
        }

        private void ApplyOffStatePolicySync(string cause)
        {
            _pausedForSleep = true;
            // Wait briefly for any in-flight tick to finish cleanly.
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
                AddLog("System resumed; reconciling WMI 0x2B after EC settle...");
                lock (_stateLock) _limiter.OnResume();
                _pausedForSleep = false;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(500);
                    ScheduleTick(true, true);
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
                _form.Hide();
            }
        }

        public void ShowWindow()
        {
            if (!_form.Visible) _form.Show();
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

        public void ExitApplication()
        {
            _allowExit = true;
            _pollTimer.Stop();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            ApplyOffStatePolicySync("exit");
            _tray.Visible = false;
            _tray.Dispose();
            if (_form != null && !_form.IsDisposed) _form.Dispose();
            if (_currentIconHandle != IntPtr.Zero) DestroyIcon(_currentIconHandle);
            ExitThread();
        }

        public List<string> GetRecentLogs()
        {
            lock (_stateLock) return new List<string>(_recentLogs);
        }
    }

    public sealed class ControlForm : Form
    {
        private readonly LimiterAppContext _ctx;

        private readonly Label _badgeLabel;
        private readonly Label _pctLabel;
        private readonly Label _acLabel;
        private readonly Label _osStatusLabel;
        private readonly Label _fwModeLabel;
        private readonly Label _errorLabel;

        private readonly CheckBox _chkEnabled;
        private readonly NumericUpDown _numStop;
        private readonly NumericUpDown _numStart;
        private readonly CheckBox _chkOffHold;
        private readonly CheckBox _chkBypass;
        private readonly CheckBox _chkAutostart;
        private readonly Button _btnRetryHold;
        private readonly Button _btnApply;
        private readonly TextBox _logBox;

        private bool _syncing = false;

        public ControlForm(LimiterAppContext ctx)
        {
            _ctx = ctx;

            Text = "HP Battery Limiter";
            ClientSize = new Size(440, 485);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(24, 26, 32);
            ForeColor = Color.FromArgb(232, 236, 242);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

            Label title = new Label();
            title.Text = "HP Battery Limiter (WMI 0x2B)";
            title.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            title.Location = new Point(16, 14);
            title.AutoSize = true;
            Controls.Add(title);

            _badgeLabel = new Label();
            _badgeLabel.Text = "Starting";
            _badgeLabel.TextAlign = ContentAlignment.MiddleCenter;
            _badgeLabel.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _badgeLabel.BackColor = Color.FromArgb(72, 78, 92);
            _badgeLabel.ForeColor = Color.White;
            _badgeLabel.Location = new Point(322, 14);
            _badgeLabel.Size = new Size(102, 24);
            Controls.Add(_badgeLabel);

            // Telemetry panel
            Panel tel = new Panel();
            tel.BackColor = Color.FromArgb(34, 37, 46);
            tel.Location = new Point(16, 48);
            tel.Size = new Size(408, 74);
            Controls.Add(tel);

            _pctLabel = MakeValueLabel("--%", 14, 10, 20f, Color.White);
            tel.Controls.Add(_pctLabel);

            _acLabel = MakeInfoLabel("Power: --", 122, 12);
            _osStatusLabel = MakeInfoLabel("Status: --", 122, 32);
            _fwModeLabel = MakeInfoLabel("Firmware (0x2B): --", 122, 52);
            tel.Controls.Add(_acLabel);
            tel.Controls.Add(_osStatusLabel);
            tel.Controls.Add(_fwModeLabel);

            _errorLabel = new Label();
            _errorLabel.Text = "";
            _errorLabel.ForeColor = Color.FromArgb(245, 166, 35);
            _errorLabel.Location = new Point(16, 128);
            _errorLabel.Size = new Size(408, 18);
            Controls.Add(_errorLabel);

            // Controls
            _chkEnabled = MakeCheck("Enable battery charge limiter", 16, 152, 320);
            Controls.Add(_chkEnabled);

            Label lblStop = MakeInfoLabel("Max charge (Stop %):", 36, 184);
            lblStop.Size = new Size(190, 22);
            Controls.Add(lblStop);

            _numStop = new NumericUpDown();
            _numStop.Minimum = 50;
            _numStop.Maximum = 95;
            _numStop.Value = 80;
            _numStop.Location = new Point(250, 181);
            _numStop.Width = 70;
            _numStop.BackColor = Color.FromArgb(40, 44, 54);
            _numStop.ForeColor = Color.White;
            _numStop.ValueChanged += OnStopChanged;
            Controls.Add(_numStop);

            Label lblStart = MakeInfoLabel("Min charge (Resume %):", 36, 214);
            lblStart.Size = new Size(190, 22);
            Controls.Add(lblStart);

            _numStart = new NumericUpDown();
            _numStart.Minimum = 20;
            _numStart.Maximum = 79;
            _numStart.Value = 75;
            _numStart.Location = new Point(250, 211);
            _numStart.Width = 70;
            _numStart.BackColor = Color.FromArgb(40, 44, 54);
            _numStart.ForeColor = Color.White;
            Controls.Add(_numStart);

            _chkOffHold = MakeCheck("Hold limit while sleeping / shut down (0x0300)", 36, 244, 310);
            Controls.Add(_chkOffHold);

            _btnRetryHold = MakeButton("Retry", 352, 241, 72, 26);
            _btnRetryHold.Visible = false;
            _btnRetryHold.Click += delegate
            {
                _ctx.ApplyNewConfig(_chkEnabled.Checked, (int)_numStop.Value, (int)_numStart.Value, true, _chkBypass.Checked, true);
            };
            Controls.Add(_btnRetryHold);

            _chkBypass = MakeCheck("One-shot charge to 100% (resets automatically)", 36, 272, 370);
            Controls.Add(_chkBypass);

            _chkAutostart = MakeCheck("Start automatically at Windows login (no UAC prompt)", 16, 304, 400);
            _chkAutostart.Checked = AutostartHelper.IsEnabled();
            _chkAutostart.CheckedChanged += OnAutostartChanged;
            Controls.Add(_chkAutostart);

            _btnApply = MakeButton("Apply", 16, 336, 120, 30);
            _btnApply.BackColor = Color.FromArgb(16, 148, 108);
            _btnApply.Click += delegate
            {
                _ctx.ApplyNewConfig(_chkEnabled.Checked, (int)_numStop.Value, (int)_numStart.Value, _chkOffHold.Checked, _chkBypass.Checked, false);
            };
            Controls.Add(_btnApply);

            Button btnDiag = MakeButton("Diagnostics (Read-Only)", 146, 336, 170, 30);
            btnDiag.Click += delegate { _ctx.ShowDiagnostics(); };
            Controls.Add(btnDiag);

            Button btnExit = MakeButton("Quit", 326, 336, 98, 30);
            btnExit.Click += delegate { _ctx.ExitApplication(); };
            Controls.Add(btnExit);

            _logBox = new TextBox();
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.BackColor = Color.FromArgb(16, 18, 22);
            _logBox.ForeColor = Color.FromArgb(182, 192, 208);
            _logBox.Font = new Font("Consolas", 8.2f);
            _logBox.Location = new Point(16, 376);
            _logBox.Size = new Size(408, 96);
            Controls.Add(_logBox);

            _chkEnabled.CheckedChanged += delegate { UpdateControlSensitivity(true, false); };

            List<string> initialLogs = _ctx.GetRecentLogs();
            for (int i = 0; i < initialLogs.Count; i++) AppendLog(initialLogs[i]);
        }

        private static Label MakeValueLabel(string text, int x, int y, float size, Color color)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI", size, FontStyle.Bold);
            l.ForeColor = color;
            l.Location = new Point(x, y);
            l.AutoSize = true;
            return l;
        }

        private static Label MakeInfoLabel(string text, int x, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = Color.FromArgb(204, 212, 224);
            l.Location = new Point(x, y);
            l.AutoSize = true;
            return l;
        }

        private static CheckBox MakeCheck(string text, int x, int y, int w)
        {
            CheckBox cb = new CheckBox();
            cb.Text = text;
            cb.Location = new Point(x, y);
            cb.Size = new Size(w, 22);
            cb.ForeColor = Color.FromArgb(228, 232, 240);
            return cb;
        }

        private static Button MakeButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = Color.FromArgb(52, 57, 70);
            b.ForeColor = Color.White;
            b.Cursor = Cursors.Hand;
            return b;
        }

        private void OnStopChanged(object sender, EventArgs e)
        {
            int maxStart = Math.Max(20, (int)_numStop.Value - 1);
            if (_numStart.Value > maxStart) _numStart.Value = maxStart;
            _numStart.Maximum = maxStart;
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
            _btnApply.Enabled = supported;
        }

        public void UpdateTelemetry(BatteryReading r, LimiterConfig cfg, LimiterState state, bool supported, string fwMode, string err)
        {
            _pctLabel.Text = r.Present ? (r.Capacity + "%") : "N/A";
            _acLabel.Text = "Power: " + (r.OnAc ? "AC Adapter (Plugged in)" : "Battery (Unplugged)");
            _osStatusLabel.Text = "OS Status: " + (r.IsFull ? "Full" : (r.IsCharging ? "Charging" : (r.OnAc ? "Not Charging" : "Discharging")));
            _fwModeLabel.Text = "Firmware (0x2B): " + (supported ? fwMode : "unavailable");
            _errorLabel.Text = supported ? "" : ("WMI 0x2B unavailable: " + err);

            if (!supported)
            {
                _badgeLabel.Text = "Unsupported";
                _badgeLabel.BackColor = Color.FromArgb(180, 72, 54);
            }
            else if (!cfg.Enabled)
            {
                _badgeLabel.Text = "Disabled";
                _badgeLabel.BackColor = Color.FromArgb(78, 84, 96);
            }
            else if (cfg.Bypass)
            {
                _badgeLabel.Text = "Bypassed";
                _badgeLabel.BackColor = Color.FromArgb(209, 130, 18);
            }
            else if (state == LimiterState.Charging)
            {
                _badgeLabel.Text = "Charging";
                _badgeLabel.BackColor = Color.FromArgb(37, 118, 224);
            }
            else
            {
                _badgeLabel.Text = "Limiting";
                _badgeLabel.BackColor = Color.FromArgb(16, 148, 108);
            }

            // Sync bypass if it auto-cleared at 100%
            if (_chkBypass.Checked != cfg.Bypass)
            {
                _chkBypass.Checked = cfg.Bypass;
            }
            UpdateControlSensitivity(supported, cfg.HoldUnsupported);
        }

        public void AppendLog(string line)
        {
            if (_logBox.TextLength > 16000)
                _logBox.Text = _logBox.Text.Substring(_logBox.TextLength - 8000);
            _logBox.AppendText(line + Environment.NewLine);
        }
    }

    static class SelfTest
    {
        private sealed class FakeWriter : IChargeModeWriter
        {
            public List<ChargeMode> Calls = new List<ChargeMode>();
            public string Current = "auto";
            public bool FailNext = false;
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
            // 1. Hysteresis band
            HysteresisLimiter lim = new HysteresisLimiter(null);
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
            lim = new HysteresisLimiter(null); fw = new FakeWriter();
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
            lim = new HysteresisLimiter(null); fw = new FakeWriter();
            fw.Current = "inhibit"; fw.RejectHold = true;
            ChargeMode? res = lim.OnShutdown(R(85, true, false, false), c, fw);
            Check(res == ChargeMode.Auto && lim.HoldRejected && fw.Current == "auto", "hold rejected fallback");

            // 5. All writes fail -> do NOT mark hold unsupported
            lim = new HysteresisLimiter(null); fw = new FakeWriter();
            fw.FailAll = true;
            res = lim.OnShutdown(R(85, true, false, false), c, fw);
            Check(res == null && !lim.HoldRejected, "all writes fail does not set hold_rejected");

            return "ALL 5 SELF-TESTS PASSED";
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
                        "  (no args)                 Launch system tray app + control window\r\n" +
                        "  --minimized               Start hidden in system tray\r\n" +
                        "  --probe                   Read-only WMI 0x2B hardware check\r\n" +
                        "  --status                  Print current battery + 0x2B mode\r\n" +
                        "  --set-mode auto|inhibit|hold  Manual whitelisted write test\r\n" +
                        "  --selftest                Run hysteresis state-machine tests\r\n" +
                        "  --no-elevate              Do not auto-prompt for UAC",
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
                uint rc; byte raw; string err;
                string m = wmi.ReadMode(out rc, out raw, out err);
                WriteCli(string.Format("Battery: {0}% (AC={1}, Charging={2})\r\nWMI 0x2B: {3}",
                    br.Capacity, br.OnAc, br.IsCharging,
                    m != null ? (m + " (raw=0x" + raw.ToString("X2") + ")") : ("ERROR " + err)),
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

            bool createdNew;
            using (Mutex singleInstance = new Mutex(true, "Local\\HpBatteryLimiter_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("HP Battery Limiter is already running in the system tray.",
                        "HP Battery Limiter", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.Run(new LimiterAppContext(minimized));
            }
        }
    }
}
