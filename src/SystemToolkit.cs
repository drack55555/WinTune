using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinTune
{
    /// <summary>
    /// Provides live hardware/OS telemetry, memory standby purging, Defender exclusion management,
    /// AppX/OneDrive debloating, Optimus GPU preferences, laptop-safe power profiles, and config persistence.
    /// </summary>
    public static class SystemToolkit
    {
        public const string BalancedPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
        public const string GamingPlanName = "WinTune Gaming (AC)";
        public const string BatteryPlanName = "WinTune Battery";
        public const string OverlayBalancedGuid = "00000000-0000-0000-0000-000000000000";
        public const string OverlayBestPerformanceGuid = "ded574b5-45a0-4f42-8737-46345c09c238";
        public const string OverlayBestEfficiencyGuid = "961cc777-2547-4f9d-8174-7d86181b8a7a";

        [DllImport("powrprof.dll", EntryPoint = "PowerGetActualOverlayScheme")]
        private static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

        [DllImport("powrprof.dll", EntryPoint = "PowerSetActiveOverlayScheme")]
        private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

        private static readonly string ConfigFilePath = Path.Combine(AuditLogger.DataDir, "config.json");
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static readonly object CounterLock = new object();
        private static bool _countersInitialized = false;
        private static PerformanceCounter _cpuCounter = null;
        private static PerformanceCounter _standbyNormalCounter = null;
        private static PerformanceCounter _standbyReserveCounter = null;
        private static PerformanceCounter _standbyCoreCounter = null;
        private static PerformanceCounter _diskActiveCounter = null;

        private static readonly object CacheLock = new object();
        private static bool? _cachedMemoryCompression = null;
        private static bool? _cachedVbsActive = null;
        private static bool _powerPlansEnsured = false;
        private static bool? _lastEnsuredThermalSafe = null;
        private static string _cachedGamingPlanGuid = null;
        private static string _cachedBatteryPlanGuid = null;

        private static readonly HashSet<string> TrimWhitelist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SearchHost",
            "StartMenuExperienceHost",
            "Widgets",
            "WidgetService",
            "PhoneExperienceHost",
            "OneDrive",
            "Teams",
            "ms-teams",
            "MicrosoftEdgeUpdate",
            "ArmouryCrate"
        };

        private static readonly string[] KnownBloatTokens = new string[]
        {
            "Clipchamp",
            "BingSearch",
            "BingWeather",
            "Copilot",
            "Edge.GameAssist",
            "GetHelp",
            "SolitaireCollection",
            "MixedReality",
            "OneDrive",
            "OutlookForWindows",
            "People",
            "PowerAutomateDesktop",
            "SkypeApp",
            "StartExperiencesApp",
            "Todos",
            "WidgetsPlatformRuntime",
            "Client.WebExperience",
            "DevHome",
            "windowscommunicationsapps",
            "FeedbackHub",
            "WindowsMaps",
            "SoundRecorder",
            "ZuneMusic",
            "ZuneVideo",
            "CrossDevice",
            "StickyNotes",
            "OneNote"
        };

        private static readonly string[] SystemFrameworkPrefixes = new string[]
        {
            "Microsoft.Windows.Apprep",
            "Microsoft.Windows.AssignedAccessLockApp",
            "Microsoft.Windows.BioEnrollment",
            "Microsoft.Windows.CallingShellApp",
            "Microsoft.Windows.CapturePicker",
            "Microsoft.Windows.CloudExperienceHost",
            "Microsoft.Windows.ContentDeliveryManager",
            "Microsoft.Windows.EyeControl",
            "Microsoft.Windows.FileExplorer",
            "Microsoft.Windows.LockApp",
            "Microsoft.Windows.NarratorQuickStart",
            "Microsoft.Windows.OOBENetwork",
            "Microsoft.Windows.ParentalControls",
            "Microsoft.Windows.PeopleExperienceHost",
            "Microsoft.Windows.PinningConfirmationDialog",
            "Microsoft.Windows.PrintDialog",
            "Microsoft.Windows.PrintQueueActionCenter",
            "Microsoft.Windows.Search",
            "Microsoft.Windows.SecureAssessmentBrowser",
            "Microsoft.Windows.ShellExperienceHost",
            "Microsoft.Windows.StartMenuExperienceHost",
            "Microsoft.Windows.XGpuEjectDialog",
            "Microsoft.AAD.BrokerPlugin",
            "Microsoft.AccountsControl",
            "Microsoft.AsyncTextService",
            "Microsoft.CredDialogHost",
            "Microsoft.ECApp",
            "Microsoft.LockApp",
            "Microsoft.Win32WebViewHost",
            "Microsoft.MicrosoftEdge",
            "Microsoft.Services.Store.Engagement",
            "Microsoft.Advertising",
            "Microsoft.DirectX",
            "Windows.CBSPreview",
            "windows.immersivecontrolpanel",
            "NcsiUwpApp"
        };

        private static readonly string[] GameScanSkipTokens = new string[]
        {
            "Redist",
            "_CommonRedist",
            "DirectX",
            "vc_redist",
            "CrashReport",
            "UnrealCEFSubProcess"
        };

        private static readonly string[] DefaultMonitoredGames = new string[]
        {
            "cs2",
            "VALORANT-Win64-Shipping",
            "RainbowSix",
            "RainbowSix_Vulkan",
            "RainbowSix_BE",
            "RocketLeague",
            "FortniteClient-Win64-Shipping",
            "r5apex",
            "GTA5",
            "Cyberpunk2077",
            "eldenring"
        };

        private static readonly Regex GuidRegex = new Regex(
            "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
            RegexOptions.Compiled);

        private static readonly Regex PowerSchemeLineRegex = new Regex(
            @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*\((.+)\)\s*\*?\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

        #region P/Invoke Declarations

        private const uint TOKEN_QUERY = 0x0008;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const int ERROR_NOT_ALL_ASSIGNED = 1300;
        private const int SystemMemoryListInformation = 80;
        private const int MemoryPurgeStandbyList = 4;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PERFORMANCE_INFORMATION
        {
            public int cb;
            public IntPtr CommitTotal;
            public IntPtr CommitLimit;
            public IntPtr CommitPeak;
            public IntPtr PhysicalTotal;
            public IntPtr PhysicalAvailable;
            public IntPtr SystemCache;
            public IntPtr KernelTotal;
            public IntPtr KernelPaged;
            public IntPtr KernelNonpaged;
            public IntPtr PageSize;
            public int HandleCount;
            public int ProcessCount;
            public int ThreadCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, int cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr TokenHandle,
            [MarshalAs(UnmanagedType.Bool)] bool DisableAllPrivileges,
            ref TOKEN_PRIVILEGES NewState,
            uint BufferLength,
            IntPtr PreviousState,
            IntPtr ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern int NtSetSystemInformation(
            int SystemInformationClass,
            ref int SystemInformation,
            int SystemInformationLength);

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSize(
            IntPtr hProcess,
            IntPtr dwMinimumWorkingSetSize,
            IntPtr dwMaximumWorkingSetSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            int dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(
            IntPtr hProcess,
            int dwFlags,
            StringBuilder lpExeName,
            ref int lpdwSize);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

        [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint PowerReadFriendlyName(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            IntPtr PowerSettingGuid,
            IntPtr Buffer,
            ref uint BufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        /// <summary>
        /// Resolves the full executable path of a process using PROCESS_QUERY_LIMITED_INFORMATION,
        /// avoiding MainModule DLL enumeration and Access Denied errors on protected anti-cheat processes.
        /// </summary>
        public static string TryGetProcessImagePath(int pid)
        {
            if (pid <= 0)
            {
                return string.Empty;
            }

            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (handle == IntPtr.Zero)
                {
                    return string.Empty;
                }

                StringBuilder sb = new StringBuilder(1024);
                int capacity = sb.Capacity;
                if (QueryFullProcessImageName(handle, 0, sb, ref capacity) && capacity > 0)
                {
                    return sb.ToString(0, capacity);
                }
            }
            catch
            {
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    CloseHandle(handle);
                }
            }

            return string.Empty;
        }

        #endregion

        #region 1. Live Telemetry

        /// <summary>
        /// Captures a live snapshot of CPU, RAM, standby cache, commit, disk, power, pagefile, VBS, and memory compression.
        /// </summary>
        public static TelemetrySnapshot GetLiveTelemetry()
        {
            TelemetrySnapshot snap = new TelemetrySnapshot();

            long totalRamMb;
            long availRamMb;
            GetPhysicalMemoryMB(out totalRamMb, out availRamMb);
            snap.TotalRamMB = totalRamMb;
            snap.AvailableRamMB = availRamMb;

            long commitUsedMb;
            long commitLimitMb;
            GetCommitInfoMB(out commitUsedMb, out commitLimitMb);
            snap.CommitUsedMB = commitUsedMb;
            snap.CommitLimitMB = commitLimitMb;

            double cpuPct;
            long standbyMb;
            double diskPct;
            SamplePerformanceCounters(out cpuPct, out standbyMb, out diskPct);
            snap.CpuLoadPercent = cpuPct;
            snap.StandbyRamMB = standbyMb;
            snap.DiskActivePercent = diskPct;

            try
            {
                PowerStatus power = SystemInformation.PowerStatus;
                snap.IsAcPower = (power.PowerLineStatus == PowerLineStatus.Online);
                int pct = (int)(power.BatteryLifePercent * 100.0f);
                if (pct < 0) pct = 0;
                if (pct > 100) pct = 100;
                snap.BatteryPercent = pct;
            }
            catch
            {
                snap.IsAcPower = true;
                snap.BatteryPercent = 100;
            }

            try
            {
                Process[] svchosts = Process.GetProcessesByName("svchost");
                snap.SvchostCount = svchosts.Length;
                for (int i = 0; i < svchosts.Length; i++)
                {
                    svchosts[i].Dispose();
                }
            }
            catch
            {
                snap.SvchostCount = 0;
            }

            string planGuid;
            string planName;
            GetActivePowerPlan(out planGuid, out planName);
            snap.ActivePowerPlanGuid = planGuid;
            snap.ActivePowerPlanName = planName;

            snap.PagefileInfo = ReadPagefileInfo();
            snap.VbsActive = IsVbsActiveCached();
            snap.MemoryCompressionEnabled = IsMemoryCompressionEnabledCached();
            snap.GameModeActive = false;
            snap.ActiveGameName = string.Empty;

            return snap;
        }

        public static long GetAvailableRamMB()
        {
            long totalMb;
            long availMb;
            GetPhysicalMemoryMB(out totalMb, out availMb);
            return availMb;
        }

        public static long GetStandbyRamMB()
        {
            lock (CounterLock)
            {
                if (!_countersInitialized)
                {
                    _countersInitialized = true;
                    _cpuCounter = TryCreateCounter("Processor", "% Processor Time", "_Total");
                    _standbyNormalCounter = TryCreateCounter("Memory", "Standby Cache Normal Priority Bytes", null);
                    _standbyReserveCounter = TryCreateCounter("Memory", "Standby Cache Reserve Bytes", null);
                    _standbyCoreCounter = TryCreateCounter("Memory", "Standby Cache Core Bytes", null);
                    _diskActiveCounter = TryCreateCounter("PhysicalDisk", "% Disk Time", "_Total");

                    TryNextValue(_cpuCounter);
                    TryNextValue(_diskActiveCounter);
                }

                double standbyBytes =
                    TryNextValue(_standbyNormalCounter) +
                    TryNextValue(_standbyReserveCounter) +
                    TryNextValue(_standbyCoreCounter);
                if (standbyBytes < 0.0) standbyBytes = 0.0;
                return (long)(standbyBytes / (1024.0 * 1024.0));
            }
        }

        private static void GetPhysicalMemoryMB(out long totalRamMb, out long availRamMb)
        {
            totalRamMb = 0;
            availRamMb = 0;
            try
            {
                MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
                mem.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (GlobalMemoryStatusEx(ref mem))
                {
                    totalRamMb = (long)(mem.ullTotalPhys / (1024UL * 1024UL));
                    availRamMb = (long)(mem.ullAvailPhys / (1024UL * 1024UL));
                }
            }
            catch
            {
            }
        }

        private static void GetCommitInfoMB(out long commitUsedMb, out long commitLimitMb)
        {
            commitUsedMb = 0;
            commitLimitMb = 0;
            try
            {
                PERFORMANCE_INFORMATION pi;
                int size = Marshal.SizeOf(typeof(PERFORMANCE_INFORMATION));
                if (GetPerformanceInfo(out pi, size))
                {
                    long pageSize = pi.PageSize.ToInt64();
                    long commitTotalPages = pi.CommitTotal.ToInt64();
                    long commitLimitPages = pi.CommitLimit.ToInt64();
                    commitUsedMb = (commitTotalPages * pageSize) / (1024L * 1024L);
                    commitLimitMb = (commitLimitPages * pageSize) / (1024L * 1024L);
                }
            }
            catch
            {
            }
        }

        private static void SamplePerformanceCounters(out double cpuPct, out long standbyMb, out double diskPct)
        {
            cpuPct = 0.0;
            standbyMb = 0;
            diskPct = 0.0;

            lock (CounterLock)
            {
                if (!_countersInitialized)
                {
                    _countersInitialized = true;
                    _cpuCounter = TryCreateCounter("Processor", "% Processor Time", "_Total");
                    _standbyNormalCounter = TryCreateCounter("Memory", "Standby Cache Normal Priority Bytes", null);
                    _standbyReserveCounter = TryCreateCounter("Memory", "Standby Cache Reserve Bytes", null);
                    _standbyCoreCounter = TryCreateCounter("Memory", "Standby Cache Core Bytes", null);
                    _diskActiveCounter = TryCreateCounter("PhysicalDisk", "% Disk Time", "_Total");

                    // Prime rate counters once so subsequent samples are meaningful.
                    TryNextValue(_cpuCounter);
                    TryNextValue(_diskActiveCounter);
                }

                double cpuVal = TryNextValue(_cpuCounter);
                if (cpuVal < 0.0) cpuVal = 0.0;
                if (cpuVal > 100.0) cpuVal = 100.0;
                cpuPct = Math.Round(cpuVal, 1);

                double standbyBytes =
                    TryNextValue(_standbyNormalCounter) +
                    TryNextValue(_standbyReserveCounter) +
                    TryNextValue(_standbyCoreCounter);
                if (standbyBytes < 0.0) standbyBytes = 0.0;
                standbyMb = (long)(standbyBytes / (1024.0 * 1024.0));

                double diskVal = TryNextValue(_diskActiveCounter);
                if (diskVal < 0.0) diskVal = 0.0;
                if (diskVal > 100.0) diskVal = 100.0;
                diskPct = Math.Round(diskVal, 1);
            }
        }

        private static PerformanceCounter TryCreateCounter(string category, string counterName, string instanceName)
        {
            try
            {
                if (string.IsNullOrEmpty(instanceName))
                {
                    return new PerformanceCounter(category, counterName, true);
                }
                return new PerformanceCounter(category, counterName, instanceName, true);
            }
            catch
            {
                return null;
            }
        }

        private static double TryNextValue(PerformanceCounter counter)
        {
            if (counter == null)
            {
                return 0.0;
            }
            try
            {
                return counter.NextValue();
            }
            catch
            {
                return 0.0;
            }
        }

        public static bool GetActivePowerPlan(out string guid, out string name)
        {
            guid = string.Empty;
            name = "Unknown";

            IntPtr ptr = IntPtr.Zero;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
                {
                    Guid schemeGuid = (Guid)Marshal.PtrToStructure(ptr, typeof(Guid));
                    guid = schemeGuid.ToString("D").ToLowerInvariant();
                    string friendly = ReadPowerSchemeFriendlyName(schemeGuid);
                    if (!string.IsNullOrEmpty(friendly))
                    {
                        name = friendly;
                    }
                    return true;
                }
            }
            catch
            {
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    LocalFree(ptr);
                }
            }

            int exitCode;
            string stdOut;
            string stdErr;
            if (!RunProcess("powercfg.exe", "/getactivescheme", 5000, out exitCode, out stdOut, out stdErr) || exitCode != 0)
            {
                return false;
            }

            Match m = PowerSchemeLineRegex.Match(stdOut);
            if (m.Success)
            {
                guid = m.Groups[1].Value.Trim().ToLowerInvariant();
                name = m.Groups[2].Value.Trim();
                return true;
            }

            Match g = GuidRegex.Match(stdOut);
            if (g.Success)
            {
                guid = g.Value.Trim().ToLowerInvariant();
                return true;
            }

            return false;
        }

        private static string ReadPowerSchemeFriendlyName(Guid schemeGuid)
        {
            try
            {
                uint size = 0;
                PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
                if (size > 0 && size < 4096)
                {
                    IntPtr buf = Marshal.AllocHGlobal((int)size);
                    try
                    {
                        if (PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buf, ref size) == 0)
                        {
                            string s = Marshal.PtrToStringUni(buf);
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                return s.Trim();
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                }
            }
            catch
            {
            }

            string gStr = schemeGuid.ToString("D").ToLowerInvariant();
            if (gStr == BalancedPlanGuid) return "Balanced";
            if (gStr == "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c") return "High performance";
            if (gStr == "a1841308-3541-4fab-bc81-f71556f20b4a") return "Power saver";
            return string.Empty;
        }

        private static string ReadPagefileInfo()
        {
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", false))
                {
                    if (key == null)
                    {
                        return "Unknown";
                    }

                    object val = key.GetValue("PagingFiles");
                    string[] multi = val as string[];
                    if (multi != null)
                    {
                        List<string> items = new List<string>();
                        for (int i = 0; i < multi.Length; i++)
                        {
                            if (!string.IsNullOrWhiteSpace(multi[i]))
                            {
                                items.Add(multi[i].Trim());
                            }
                        }
                        if (items.Count > 0)
                        {
                            return string.Join(", ", items.ToArray());
                        }
                        return "Disabled";
                    }

                    string single = val as string;
                    if (!string.IsNullOrWhiteSpace(single))
                    {
                        return single.Trim();
                    }
                    return "Disabled";
                }
            }
            catch
            {
                return "Unknown";
            }
        }

        private static bool IsVbsActiveCached()
        {
            lock (CacheLock)
            {
                if (_cachedVbsActive.HasValue)
                {
                    return _cachedVbsActive.Value;
                }

                bool vbs = false;
                try
                {
                    using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                        @"root\Microsoft\Windows\DeviceGuard",
                        "SELECT VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard"))
                    using (ManagementObjectCollection results = searcher.Get())
                    {
                        foreach (ManagementObject obj in results)
                        {
                            using (obj)
                            {
                                object raw = obj["VirtualizationBasedSecurityStatus"];
                                if (raw != null)
                                {
                                    int status = Convert.ToInt32(raw);
                                    if (status == 1 || status == 2)
                                    {
                                        vbs = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                }

                if (!vbs)
                {
                    try
                    {
                        using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                        using (RegistryKey key = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", false))
                        {
                            if (key != null)
                            {
                                object regVal = key.GetValue("EnableVirtualizationBasedSecurity");
                                if (regVal != null && Convert.ToInt32(regVal) == 1)
                                {
                                    vbs = true;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                _cachedVbsActive = vbs;
                return vbs;
            }
        }

        private static bool IsMemoryCompressionEnabledCached()
        {
            lock (CacheLock)
            {
                if (_cachedMemoryCompression.HasValue)
                {
                    return _cachedMemoryCompression.Value;
                }

                bool enabled = false;
                int exitCode;
                string stdOut;
                string stdErr;
                if (RunPowerShell("(Get-MMAgent).MemoryCompression", 8000, out exitCode, out stdOut, out stdErr) && exitCode == 0)
                {
                    bool parsed;
                    if (bool.TryParse(stdOut.Trim(), out parsed))
                    {
                        enabled = parsed;
                    }
                }

                _cachedMemoryCompression = enabled;
                return enabled;
            }
        }

        #endregion

        #region 2. Smart Standby RAM Purge & Background Process Trim

        /// <summary>
        /// Purges the Windows standby memory list using NtSetSystemInformation(SystemMemoryListInformation).
        /// </summary>
        public static bool PurgeStandbyList(out string detail)
        {
            long beforeStandbyMb = GetStandbyRamMB();
            long beforeAvailMb = GetAvailableRamMB();
            IntPtr tokenHandle = IntPtr.Zero;

            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out tokenHandle))
                {
                    int err = Marshal.GetLastWin32Error();
                    detail = string.Format("OpenProcessToken failed (Win32 error {0}).", err);
                    AuditLogger.Log("PurgeStandbyList", "Memory", "Failed", detail);
                    return false;
                }

                LUID luid;
                if (!LookupPrivilegeValue(null, "SeProfileSingleProcessPrivilege", out luid))
                {
                    int err = Marshal.GetLastWin32Error();
                    detail = string.Format("LookupPrivilegeValue failed (Win32 error {0}).", err);
                    AuditLogger.Log("PurgeStandbyList", "Memory", "Failed", detail);
                    return false;
                }

                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Luid = luid;
                tp.Attributes = SE_PRIVILEGE_ENABLED;

                if (!AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    detail = string.Format("AdjustTokenPrivileges failed (Win32 error {0}).", err);
                    AuditLogger.Log("PurgeStandbyList", "Memory", "Failed", detail);
                    return false;
                }

                if (Marshal.GetLastWin32Error() == ERROR_NOT_ALL_ASSIGNED)
                {
                    detail = "SeProfileSingleProcessPrivilege not held. Run WinTune as Administrator.";
                    AuditLogger.Log("PurgeStandbyList", "Memory", "Denied", detail);
                    return false;
                }

                int command = MemoryPurgeStandbyList;
                int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
                if (status != 0)
                {
                    detail = string.Format("NtSetSystemInformation failed with NTSTATUS 0x{0:X8}.", status);
                    AuditLogger.Log("PurgeStandbyList", "Memory", "Failed", detail);
                    return false;
                }

                long afterStandbyMb = GetStandbyRamMB();
                long afterAvailMb = GetAvailableRamMB();
                long clearedMb = beforeStandbyMb - afterStandbyMb;
                if (clearedMb < 0)
                {
                    clearedMb = 0;
                }

                detail = string.Format(
                    "Purged standby list: {0} MB cleared ({1} MB -> {2} MB standby; {3} -> {4} MB avail).",
                    clearedMb,
                    beforeStandbyMb,
                    afterStandbyMb,
                    beforeAvailMb,
                    afterAvailMb);
                AuditLogger.Log("PurgeStandbyList", "Memory", "Success", detail);
                return true;
            }
            catch (Exception ex)
            {
                detail = string.Format("Standby purge error: {0}", ex.Message);
                AuditLogger.Log("PurgeStandbyList", "Memory", "Error", detail);
                return false;
            }
            finally
            {
                if (tokenHandle != IntPtr.Zero)
                {
                    CloseHandle(tokenHandle);
                }
            }
        }

        /// <summary>
        /// Safely trims working sets only for known idle non-game helper apps.
        /// Never touches games, csrss, dwm, explorer, svchost, or audio/GPU drivers.
        /// </summary>
        public static int TrimIdleBackgroundProcesses(out long freedMb)
        {
            long beforeMb = GetAvailableRamMB();
            int trimmedCount = 0;
            Process[] procs = null;

            try
            {
                procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        if (!TrimWhitelist.Contains(p.ProcessName))
                        {
                            continue;
                        }

                        if (SetProcessWorkingSetSize(p.Handle, new IntPtr(-1), new IntPtr(-1)))
                        {
                            trimmedCount++;
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch
            {
            }

            long afterMb = GetAvailableRamMB();
            freedMb = afterMb - beforeMb;
            if (freedMb < 0)
            {
                freedMb = 0;
            }

            AuditLogger.Log(
                "TrimBackgroundProcesses",
                "WorkingSet",
                "Success",
                string.Format("Trimmed {0} helper process(es), +{1} MB freed.", trimmedCount, freedMb));
            return trimmedCount;
        }

        #endregion

        #region 3. Defender Game-Folder Exclusions & Detection

        /// <summary>
        /// Detects existing game library folders from common roots and Steam libraryfolders.vdf.
        /// </summary>
        public static List<string> DetectGameFolders()
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> results = new List<string>();

            string[] candidates = new string[]
            {
                @"C:\Riot Games",
                @"D:\Games",
                @"D:\Games\steamapps\common",
                @"D:\Games\Riot Games",
                @"C:\Program Files (x86)\Steam\steamapps\common",
                @"C:\Program Files\Epic Games",
                @"C:\XboxGames"
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                TryAddExistingFolder(candidates[i], seen, results);
            }

            List<string> vdfPaths = new List<string>();
            vdfPaths.Add(@"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf");
            vdfPaths.Add(@"D:\Games\steamapps\libraryfolders.vdf");

            try
            {
                using (RegistryKey steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", false))
                {
                    if (steamKey != null)
                    {
                        string steamPath = steamKey.GetValue("SteamPath") as string;
                        if (!string.IsNullOrWhiteSpace(steamPath))
                        {
                            string normalized = steamPath.Replace('/', '\\');
                            vdfPaths.Add(Path.Combine(normalized, @"steamapps\libraryfolders.vdf"));
                        }
                    }
                }
            }
            catch
            {
            }

            for (int i = 0; i < vdfPaths.Count; i++)
            {
                ParseSteamLibraryVdf(vdfPaths[i], seen, results);
            }

            return results;
        }

        private static void ParseSteamLibraryVdf(string vdfPath, HashSet<string> seen, List<string> results)
        {
            if (string.IsNullOrWhiteSpace(vdfPath) || !File.Exists(vdfPath))
            {
                return;
            }

            try
            {
                string content = File.ReadAllText(vdfPath);
                MatchCollection matches = Regex.Matches(content, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
                for (int i = 0; i < matches.Count; i++)
                {
                    string rawPath = matches[i].Groups[1].Value.Replace("\\\\", "\\").Trim();
                    if (string.IsNullOrEmpty(rawPath))
                    {
                        continue;
                    }

                    TryAddExistingFolder(Path.Combine(rawPath, @"steamapps\common"), seen, results);
                    TryAddExistingFolder(rawPath, seen, results);
                }
            }
            catch
            {
            }
        }

        private static void TryAddExistingFolder(string path, HashSet<string> seen, List<string> results)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                string full = Path.GetFullPath(path).TrimEnd('\\');
                if (Directory.Exists(full) && seen.Add(full))
                {
                    results.Add(full);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Reads configured Windows Defender path exclusions from registry or PowerShell fallback.
        /// </summary>
        public static List<string> GetDefenderExclusions()
        {
            return GetDefenderExclusionList(@"SOFTWARE\Microsoft\Windows Defender\Exclusions\Paths", "ExclusionPath");
        }

        public static List<string> GetDefenderProcessExclusions()
        {
            return GetDefenderExclusionList(@"SOFTWARE\Microsoft\Windows Defender\Exclusions\Processes", "ExclusionProcess");
        }

        private static List<string> GetDefenderExclusionList(string regSubKey, string mpProperty)
        {
            List<string> exclusions = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool registrySucceeded = false;

            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(regSubKey, false))
                {
                    if (key != null)
                    {
                        string[] names = key.GetValueNames();
                        for (int i = 0; i < names.Length; i++)
                        {
                            string item = (names[i] ?? string.Empty).Trim();
                            if (item.Length > 0 && seen.Add(item))
                            {
                                exclusions.Add(item);
                            }
                        }
                        registrySucceeded = true;
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (SecurityException)
            {
            }
            catch
            {
            }

            if (!registrySucceeded || exclusions.Count == 0)
            {
                int exitCode;
                string stdOut;
                string stdErr;
                string ps = string.Format("(Get-MpPreference).{0}", mpProperty);
                if (RunPowerShell(ps, 10000, out exitCode, out stdOut, out stdErr) && exitCode == 0)
                {
                    string[] lines = stdOut.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i].Trim();
                        if (line.Length > 0 && seen.Add(line))
                        {
                            exclusions.Add(line);
                        }
                    }
                }
            }

            return exclusions;
        }

        public static bool AddDefenderExclusion(string folderPath, out string msg)
        {
            return ModifyDefenderExclusionCore("-ExclusionPath", folderPath, true, "Defender exclusion", out msg);
        }

        public static bool RemoveDefenderExclusion(string folderPath, out string msg)
        {
            return ModifyDefenderExclusionCore("-ExclusionPath", folderPath, false, "Defender exclusion", out msg);
        }

        public static bool AddDefenderProcessExclusion(string processNameOrPath, out string msg)
        {
            return ModifyDefenderExclusionCore("-ExclusionProcess", processNameOrPath, true, "Defender process exclusion", out msg);
        }

        public static bool RemoveDefenderProcessExclusion(string processNameOrPath, out string msg)
        {
            return ModifyDefenderExclusionCore("-ExclusionProcess", processNameOrPath, false, "Defender process exclusion", out msg);
        }

        private static bool ModifyDefenderExclusionCore(string flagName, string target, bool add, string label, out string msg)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                msg = "Target cannot be empty.";
                return false;
            }

            string trimmed = target.Trim();
            string cmdlet = add ? "Add-MpPreference" : "Remove-MpPreference";
            string psScript = string.Format("{0} {1} {2}", cmdlet, flagName, EscapePsSingleQuoted(trimmed));

            int exitCode;
            string stdOut;
            string stdErr;
            bool started = RunPowerShell(psScript, 15000, out exitCode, out stdOut, out stdErr);

            if (started && exitCode == 0)
            {
                msg = string.Format("{0} {1}: {2}", add ? "Added" : "Removed", label, trimmed);
                AuditLogger.Log(cmdlet, trimmed, "Success", msg);
                return true;
            }

            string errText = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
            if (string.IsNullOrEmpty(errText))
            {
                errText = string.Format("PowerShell exited with code {0}.", exitCode);
            }
            msg = string.Format("Failed to {0} {1}: {2}", add ? "add" : "remove", label, errText);
            AuditLogger.Log(cmdlet, trimmed, "Failed", msg);
            return false;
        }

        /// <summary>
        /// Opens Windows Security directly to Virus &amp; threat protection settings where Tamper-Protected
        /// Real-Time Protection can be manually paused (Windows auto-resumes it later or on reboot).
        /// </summary>
        public static bool OpenDefenderThreatSettings(out string msg)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "windowsdefender://threatsettings/";
                psi.UseShellExecute = true;
                Process.Start(psi);
                msg = "Opened Windows Security Threat Settings (toggle Real-time protection to pause; Windows auto-resumes it automatically).";
                AuditLogger.Log("OpenDefenderUI", "windowsdefender://threatsettings/", "Success", msg);
                return true;
            }
            catch (Exception ex)
            {
                msg = "Could not open Windows Security settings: " + ex.Message;
                AuditLogger.Log("OpenDefenderUI", "windowsdefender://threatsettings/", "Failed", msg);
                return false;
            }
        }

        /// <summary>
        /// Queries live Windows Defender real-time, tamper protection, and scan throttling state.
        /// </summary>
        public static DefenderStatusInfo GetDefenderStatus()
        {
            DefenderStatusInfo info = new DefenderStatusInfo();
            string script =
                "$s = Get-MpComputerStatus; $p = Get-MpPreference; " +
                "Write-Output (\"RT=\" + [bool]$s.RealTimeProtectionEnabled); " +
                "Write-Output (\"TP=\" + [bool]$s.IsTamperProtected); " +
                "Write-Output (\"CPU=\" + [int]$p.ScanAvgCPULoadFactor); " +
                "Write-Output (\"IDLE=\" + [bool]$p.ScanOnlyIfIdleEnabled); " +
                "Write-Output (\"NOCQ=\" + [bool]$p.DisableCatchupQuickScan); " +
                "Write-Output (\"NOCF=\" + [bool]$p.DisableCatchupFullScan)";

            int exitCode;
            string stdOut;
            string stdErr;
            if (!RunPowerShell(script, 12000, out exitCode, out stdOut, out stdErr) || exitCode != 0 || string.IsNullOrWhiteSpace(stdOut))
            {
                return info;
            }

            string[] lines = stdOut.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                if (string.Equals(k, "RT", StringComparison.OrdinalIgnoreCase))
                {
                    bool b;
                    if (bool.TryParse(v, out b)) info.RealtimeEnabled = b;
                }
                else if (string.Equals(k, "TP", StringComparison.OrdinalIgnoreCase))
                {
                    bool b;
                    if (bool.TryParse(v, out b)) info.TamperProtected = b;
                }
                else if (string.Equals(k, "CPU", StringComparison.OrdinalIgnoreCase))
                {
                    int n;
                    if (int.TryParse(v, out n)) info.ScanAvgCpuLoadFactor = n;
                }
                else if (string.Equals(k, "IDLE", StringComparison.OrdinalIgnoreCase))
                {
                    bool b;
                    if (bool.TryParse(v, out b)) info.ScanOnlyIfIdle = b;
                }
                else if (string.Equals(k, "NOCQ", StringComparison.OrdinalIgnoreCase))
                {
                    bool b;
                    if (bool.TryParse(v, out b)) info.DisableCatchupQuickScan = b;
                }
                else if (string.Equals(k, "NOCF", StringComparison.OrdinalIgnoreCase))
                {
                    bool b;
                    if (bool.TryParse(v, out b)) info.DisableCatchupFullScan = b;
                }
            }

            info.QuerySucceeded = true;
            return info;
        }

        /// <summary>
        /// Configures supported Defender scan throttling (idle-only scans, no catch-up scans, low CPU cap)
        /// or restores stock defaults without touching Real-Time Protection or Tamper Protection.
        /// </summary>
        public static bool SetDefenderLowImpactScanMode(bool enable, out string msg)
        {
            string psScript = enable
                ? "Set-MpPreference -ScanOnlyIfIdleEnabled $true -DisableCatchupQuickScan $true -DisableCatchupFullScan $true -ScanAvgCPULoadFactor 10"
                : "Set-MpPreference -ScanOnlyIfIdleEnabled $true -DisableCatchupQuickScan $false -DisableCatchupFullScan $false -ScanAvgCPULoadFactor 50";

            int exitCode;
            string stdOut;
            string stdErr;
            if (RunPowerShell(psScript, 15000, out exitCode, out stdOut, out stdErr) && exitCode == 0)
            {
                msg = enable
                    ? "Applied Low-Impact Defender Scan Mode (Idle-only, Catch-up scans off, 10% CPU limit)."
                    : "Restored Defender Scan Defaults (50% CPU limit, Catch-up scans enabled).";
                AuditLogger.Log("SetDefenderScanMode", enable ? "LowImpact" : "StockDefaults", "Success", msg);
                return true;
            }

            string errText = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
            msg = "Failed to update Defender scan preferences: " + (string.IsNullOrEmpty(errText) ? "Exit " + exitCode : errText);
            AuditLogger.Log("SetDefenderScanMode", enable ? "LowImpact" : "StockDefaults", "Failed", msg);
            return false;
        }

        public static bool SetDefenderScanCpuLoadFactor(int targetPercent, out int previousPercent, out string msg)
        {
            previousPercent = -1;
            int clamped = Math.Max(5, Math.Min(100, targetPercent));
            string psScript = string.Format(
                "$prev = [int](Get-MpPreference).ScanAvgCPULoadFactor; " +
                "if ($prev -lt 1 -or $prev -gt 100) {{ throw \"Unexpected ScanAvgCPULoadFactor: $prev\" }}; " +
                "if ($prev -ne {0}) {{ Set-MpPreference -ScanAvgCPULoadFactor {0} }}; " +
                "Write-Output (\"PREV=\" + $prev)",
                clamped);

            int exitCode;
            string stdOut;
            string stdErr;
            if (RunPowerShell(psScript, 15000, out exitCode, out stdOut, out stdErr) && exitCode == 0)
            {
                string[] lines = stdOut.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.StartsWith("PREV=", StringComparison.OrdinalIgnoreCase))
                    {
                        int parsed;
                        if (int.TryParse(line.Substring(5), out parsed) && parsed >= 1 && parsed <= 100)
                        {
                            previousPercent = parsed;
                        }
                    }
                }
                if (previousPercent > 0)
                {
                    msg = string.Format("Set Defender ScanAvgCPULoadFactor to {0}% (previous={1}%).", clamped, previousPercent);
                    AuditLogger.Log("SetDefenderScanCpu", clamped + "%", "Success", msg);
                    return true;
                }

                msg = string.Format("Defender ScanAvgCPULoadFactor updated to {0}%, but previous value could not be parsed.", clamped);
                AuditLogger.Log("SetDefenderScanCpu", clamped + "%", "Warning", msg);
                return false;
            }

            string errText = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
            msg = "Failed to set Defender ScanAvgCPULoadFactor: " + (string.IsNullOrEmpty(errText) ? "Exit " + exitCode : errText);
            AuditLogger.Log("SetDefenderScanCpu", clamped + "%", "Failed", msg);
            return false;
        }

        public static bool RestoreDefenderScanCpuLoadFactor(int percent, out string msg)
        {
            int clamped = Math.Max(5, Math.Min(100, percent));
            string psScript = string.Format("Set-MpPreference -ScanAvgCPULoadFactor {0}", clamped);
            int exitCode;
            string stdOut;
            string stdErr;
            if (RunPowerShell(psScript, 15000, out exitCode, out stdOut, out stdErr) && exitCode == 0)
            {
                msg = string.Format("Restored Defender ScanAvgCPULoadFactor to {0}%.", clamped);
                AuditLogger.Log("RestoreDefenderScanCpu", clamped + "%", "Success", msg);
                return true;
            }
            string errText = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
            msg = "Failed to restore Defender ScanAvgCPULoadFactor: " + (string.IsNullOrEmpty(errText) ? "Exit " + exitCode : errText);
            AuditLogger.Log("RestoreDefenderScanCpu", clamped + "%", "Failed", msg);
            return false;
        }

        #endregion

        #region 4. Safe Bloat AppX & OneDrive Debloater

        /// <summary>
        /// Lists non-protected installed AppX packages and flags known bloat as RecommendedRemove.
        /// </summary>
        public static List<BloatAppInfo> GetInstalledBloatApps()
        {
            List<BloatAppInfo> apps = new List<BloatAppInfo>();

            int exitCode;
            string stdOut;
            string stdErr;
            string ps = "Get-AppxPackage | Select-Object Name,PackageFullName | ConvertTo-Csv -NoTypeInformation";
            if (!RunPowerShell(ps, 20000, out exitCode, out stdOut, out stdErr) || exitCode != 0)
            {
                return apps;
            }

            string[] lines = stdOut.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                List<string> cols = ParseCsvLine(line);
                if (cols.Count < 2)
                {
                    continue;
                }

                string name = cols[0].Trim();
                string fullName = cols[1].Trim();
                if (string.Equals(name, "Name", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(fullName, "PackageFullName", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (ProtectedAssets.IsAppxProtected(name) || IsSystemFrameworkAppx(name))
                {
                    continue;
                }

                bool recommended = IsKnownBloatAppx(name);
                BloatAppInfo info = new BloatAppInfo();
                info.Name = name;
                info.PackageFullName = fullName;
                info.RecommendedRemove = recommended;
                info.Category = recommended ? "Recommended Bloat" : "Optional Store App";
                apps.Add(info);
            }

            apps.Sort(delegate(BloatAppInfo a, BloatAppInfo b)
            {
                int recCmp = b.RecommendedRemove.CompareTo(a.RecommendedRemove);
                if (recCmp != 0)
                {
                    return recCmp;
                }
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return apps;
        }

        private static bool IsSystemFrameworkAppx(string name)
        {
            for (int i = 0; i < SystemFrameworkPrefixes.Length; i++)
            {
                string prefix = SystemFrameworkPrefixes[i];
                if (string.Equals(name, prefix, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (name.StartsWith("Microsoft.Windows.", StringComparison.OrdinalIgnoreCase) && !IsKnownBloatAppx(name))
            {
                return true;
            }

            return false;
        }

        private static bool IsKnownBloatAppx(string name)
        {
            for (int i = 0; i < KnownBloatTokens.Length; i++)
            {
                if (name.IndexOf(KnownBloatTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        public static bool RemoveBloatApp(string packageName, out string msg)
        {
            if (string.IsNullOrWhiteSpace(packageName))
            {
                msg = "Package name cannot be empty.";
                return false;
            }

            string trimmed = packageName.Trim();
            if (ProtectedAssets.IsAppxProtected(trimmed) || IsSystemFrameworkAppx(trimmed))
            {
                msg = string.Format("Package '{0}' is protected and cannot be removed.", trimmed);
                AuditLogger.Log("RemoveBloatApp", trimmed, "Blocked", msg);
                return false;
            }

            string escaped = EscapePsSingleQuoted(trimmed);
            string likeEscaped = EscapePsSingleQuoted(trimmed + "*");
            string script = string.Format(
                "Get-AppxPackage | Where-Object {{ $_.Name -eq {0} -or $_.PackageFullName -eq {0} }} | Remove-AppxPackage -ErrorAction Stop; " +
                "Get-AppxProvisionedPackage -Online | Where-Object {{ $_.DisplayName -eq {0} -or $_.PackageName -eq {0} -or $_.PackageName -like {1} }} | Remove-AppxProvisionedPackage -Online -ErrorAction Stop | Out-Null",
                escaped,
                likeEscaped);

            int exitCode;
            string stdOut;
            string stdErr;
            bool started = RunPowerShell(script, 90000, out exitCode, out stdOut, out stdErr);

            if (started && exitCode == 0)
            {
                msg = string.Format("Removed AppX package '{0}' (and provisioned copy if present).", trimmed);
                AuditLogger.Log("RemoveBloatApp", trimmed, "Success", msg);
                return true;
            }

            string err = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
            msg = string.Format("Failed to remove '{0}': {1}", trimmed, err);
            AuditLogger.Log("RemoveBloatApp", trimmed, "Failed", msg);
            return false;
        }

        /// <summary>
        /// Stops OneDrive, runs OneDriveSetup.exe /uninstall, and cleans HKCU Run entry.
        /// </summary>
        public static bool RemoveOneDrive(out string msg)
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("OneDrive");
                for (int i = 0; i < procs.Length; i++)
                {
                    try
                    {
                        procs[i].Kill();
                        procs[i].WaitForExit(5000);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        procs[i].Dispose();
                    }
                }
            }
            catch
            {
            }

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sys32Setup = Path.Combine(winDir, @"System32\OneDriveSetup.exe");
            string sysWowSetup = Path.Combine(winDir, @"SysWOW64\OneDriveSetup.exe");

            string setupExe = null;
            if (File.Exists(sysWowSetup))
            {
                setupExe = sysWowSetup;
            }
            else if (File.Exists(sys32Setup))
            {
                setupExe = sys32Setup;
            }

            if (setupExe == null)
            {
                msg = "OneDriveSetup.exe not found in System32 or SysWOW64.";
                AuditLogger.Log("RemoveOneDrive", "OneDrive", "NotFound", msg);
                return false;
            }

            int exitCode;
            string stdOut;
            string stdErr;
            bool ran = RunProcess(setupExe, "/uninstall", 60000, out exitCode, out stdOut, out stdErr);

            try
            {
                using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (runKey != null)
                    {
                        runKey.DeleteValue("OneDrive", false);
                    }
                }
            }
            catch
            {
            }

            if (ran && (exitCode == 0 || exitCode == -2147219193))
            {
                msg = "OneDrive uninstalled and startup Run entry cleaned.";
                AuditLogger.Log("RemoveOneDrive", "OneDrive", "Success", msg);
                return true;
            }

            msg = string.Format("OneDrive uninstaller exited with code {0}. {1}", exitCode, stdErr).Trim();
            AuditLogger.Log("RemoveOneDrive", "OneDrive", "Failed", msg);
            return false;
        }

        #endregion

        #region 5. Optimus Per-Game GPU Preference & Game Scanner

        /// <summary>
        /// Scans common game roots up to depth 2, merges monitored games, and checks UserGpuPreferences.
        /// </summary>
        public static List<GameExeEntry> ScanInstalledGames()
        {
            AppConfig cfg = LoadConfig();
            Dictionary<string, string> gpuPrefs = ReadUserGpuPreferences();
            HashSet<string> monitoredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (cfg != null && cfg.MonitoredGames != null)
            {
                for (int i = 0; i < cfg.MonitoredGames.Count; i++)
                {
                    string item = (cfg.MonitoredGames[i] ?? string.Empty).Trim();
                    if (item.Length > 0)
                    {
                        monitoredSet.Add(item);
                    }
                }
            }

            Dictionary<string, GameExeEntry> byPath = new Dictionary<string, GameExeEntry>(StringComparer.OrdinalIgnoreCase);

            List<string> scanRoots = DetectGameFolders();
            for (int i = 0; i < scanRoots.Count; i++)
            {
                if (Directory.Exists(scanRoots[i]))
                {
                    ScanDirectoryForGameExes(scanRoots[i], 0, 4, byPath, gpuPrefs, monitoredSet);
                }
            }

            if (cfg != null && cfg.MonitoredGames != null)
            {
                for (int i = 0; i < cfg.MonitoredGames.Count; i++)
                {
                    string item = (cfg.MonitoredGames[i] ?? string.Empty).Trim();
                    if (item.Length == 0)
                    {
                        continue;
                    }

                    if (item.IndexOf('\\') >= 0 || item.IndexOf('/') >= 0)
                    {
                        string normalized = item;
                        try
                        {
                            normalized = Path.GetFullPath(item);
                        }
                        catch
                        {
                        }

                        if (!byPath.ContainsKey(normalized))
                        {
                            GameExeEntry entry = CreateGameEntry(normalized, gpuPrefs, monitoredSet);
                            byPath[normalized] = entry;
                        }
                    }
                }
            }

            List<GameExeEntry> results = new List<GameExeEntry>(byPath.Values);
            results.Sort(delegate(GameExeEntry a, GameExeEntry b)
            {
                int monCmp = b.IsMonitored.CompareTo(a.IsMonitored);
                if (monCmp != 0)
                {
                    return monCmp;
                }
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return results;
        }

        private static void ScanDirectoryForGameExes(
            string directory,
            int depth,
            int maxDepth,
            Dictionary<string, GameExeEntry> byPath,
            Dictionary<string, string> gpuPrefs,
            HashSet<string> monitoredSet)
        {
            if (ContainsSkipToken(directory))
            {
                return;
            }

            try
            {
                string[] exes = Directory.GetFiles(directory, "*.exe");
                for (int i = 0; i < exes.Length; i++)
                {
                    string exePath = exes[i];
                    if (ContainsSkipToken(Path.GetFileName(exePath)))
                    {
                        continue;
                    }

                    if (!byPath.ContainsKey(exePath))
                    {
                        byPath[exePath] = CreateGameEntry(exePath, gpuPrefs, monitoredSet);
                    }
                }
            }
            catch
            {
            }

            if (depth >= maxDepth)
            {
                return;
            }

            try
            {
                string[] subDirs = Directory.GetDirectories(directory);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    ScanDirectoryForGameExes(subDirs[i], depth + 1, maxDepth, byPath, gpuPrefs, monitoredSet);
                }
            }
            catch
            {
            }
        }

        private static bool ContainsSkipToken(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }
            for (int i = 0; i < GameScanSkipTokens.Length; i++)
            {
                if (text.IndexOf(GameScanSkipTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static GameExeEntry CreateGameEntry(
            string exePath,
            Dictionary<string, string> gpuPrefs,
            HashSet<string> monitoredSet)
        {
            string fileName = Path.GetFileName(exePath);
            string noExt = Path.GetFileNameWithoutExtension(exePath);

            string prefVal;
            bool highPerf = gpuPrefs.TryGetValue(exePath, out prefVal) &&
                            prefVal != null &&
                            prefVal.IndexOf("GpuPreference=2", StringComparison.OrdinalIgnoreCase) >= 0;

            bool isMonitored = monitoredSet.Contains(exePath) ||
                               monitoredSet.Contains(fileName) ||
                               monitoredSet.Contains(noExt);

            GameExeEntry entry = new GameExeEntry();
            entry.ExePath = exePath;
            entry.Name = noExt;
            entry.GpuPreferenceHighPerf = highPerf;
            entry.IsMonitored = isMonitored;
            return entry;
        }

        private static Dictionary<string, string> ReadUserGpuPreferences()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", false))
                {
                    if (key == null)
                    {
                        return map;
                    }

                    string[] names = key.GetValueNames();
                    for (int i = 0; i < names.Length; i++)
                    {
                        string valName = names[i];
                        if (string.IsNullOrWhiteSpace(valName))
                        {
                            continue;
                        }
                        string valData = key.GetValue(valName) as string;
                        map[valName] = valData ?? string.Empty;
                    }
                }
            }
            catch
            {
            }
            return map;
        }

        /// <summary>
        /// Sets or clears Windows Graphics High Performance (GTX 1050 Ti) preference for an executable.
        /// </summary>
        public static bool SetOptimusHighPerformance(string exePath, bool enable, out string msg)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                msg = "Executable path cannot be empty.";
                return false;
            }

            string trimmed = exePath.Trim();
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
                {
                    if (key == null)
                    {
                        msg = "Unable to open HKCU UserGpuPreferences registry key.";
                        return false;
                    }

                    if (enable)
                    {
                        key.SetValue(trimmed, "GpuPreference=2;", RegistryValueKind.String);
                        msg = string.Format("Set High Performance GPU preference for {0}.", trimmed);
                    }
                    else
                    {
                        key.DeleteValue(trimmed, false);
                        msg = string.Format("Cleared High Performance GPU preference for {0}.", trimmed);
                    }
                }

                AuditLogger.Log("SetOptimusHighPerformance", trimmed, "Success", msg);
                return true;
            }
            catch (Exception ex)
            {
                msg = string.Format("Failed to update GPU preference: {0}", ex.Message);
                AuditLogger.Log("SetOptimusHighPerformance", trimmed, "Failed", msg);
                return false;
            }
        }

        #endregion

        #region 6. Laptop-Safe Power Profiles & AppConfig Persistence

        /// <summary>
        /// Ensures WinTune Gaming (AC) and WinTune Battery power schemes exist with laptop-safe settings.
        /// Caches configuration in memory to avoid spawning powercfg.exe repeatedly on every switch.
        /// </summary>
        public static void EnsureWinTunePowerPlans(out string gamingGuid, out string batteryGuid)
        {
            EnsureWinTunePowerPlans(true, false, out gamingGuid, out batteryGuid);
        }

        public static void EnsureWinTunePowerPlans(
            bool thermalSafeBoostLimit,
            bool forceReconfigure,
            out string gamingGuid,
            out string batteryGuid)
        {
            lock (CacheLock)
            {
                if (!forceReconfigure &&
                    _powerPlansEnsured &&
                    _lastEnsuredThermalSafe.HasValue &&
                    _lastEnsuredThermalSafe.Value == thermalSafeBoostLimit &&
                    !string.IsNullOrEmpty(_cachedGamingPlanGuid) &&
                    !string.IsNullOrEmpty(_cachedBatteryPlanGuid))
                {
                    gamingGuid = _cachedGamingPlanGuid;
                    batteryGuid = _cachedBatteryPlanGuid;
                    return;
                }

                gamingGuid = string.Empty;
                batteryGuid = string.Empty;

                Dictionary<string, string> schemes = ListPowerSchemes();
                foreach (KeyValuePair<string, string> kvp in schemes)
                {
                    if (string.Equals(kvp.Value, GamingPlanName, StringComparison.OrdinalIgnoreCase))
                    {
                        gamingGuid = kvp.Key;
                    }
                    else if (string.Equals(kvp.Value, BatteryPlanName, StringComparison.OrdinalIgnoreCase))
                    {
                        batteryGuid = kvp.Key;
                    }
                }

                bool gamingCreated = false;
                if (string.IsNullOrEmpty(gamingGuid))
                {
                    gamingGuid = DuplicatePowerScheme(BalancedPlanGuid);
                    if (!string.IsNullOrEmpty(gamingGuid))
                    {
                        gamingCreated = true;
                        RunPowerCfg(string.Format(
                            "/changename {0} \"{1}\" \"WinTune Laptop-Safe AC Gaming Profile\"",
                            gamingGuid,
                            GamingPlanName));
                    }
                }

                if (!string.IsNullOrEmpty(gamingGuid) &&
                    (gamingCreated || forceReconfigure || !_powerPlansEnsured || !_lastEnsuredThermalSafe.HasValue || _lastEnsuredThermalSafe.Value != thermalSafeBoostLimit))
                {
                    // Laptop-safe AC gaming tuning: keep minimum processor state at 5% to avoid idle heat.
                    RunPowerCfg(string.Format("/setacvalueindex {0} SUB_PROCESSOR PROCTHROTTLEMIN 5", gamingGuid));
                    RunPowerCfg(string.Format("/setacvalueindex {0} SUB_PROCESSOR PROCTHROTTLEMAX 100", gamingGuid));
                    RunPowerCfg(string.Format("/setacvalueindex {0} SUB_PROCESSOR PERFEPP {1}", gamingGuid, thermalSafeBoostLimit ? 15 : 0));
                    RunPowerCfg(string.Format("/setacvalueindex {0} SUB_PROCESSOR PERFBOOSTMODE {1}", gamingGuid, thermalSafeBoostLimit ? 1 : 2));
                    // Prevent 5400 RPM SSHD spin-down mid-game on AC (DISKIDLE = 0)
                    RunPowerCfg(string.Format("/setacvalueindex {0} SUB_DISK DISKIDLE 0", gamingGuid));
                    // USB selective suspend AC disabled (0)
                    RunPowerCfg(string.Format("/setacvalueindex {0} 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0", gamingGuid));
                    // PCIe Link State Power Management (ASPM) AC off (0)
                    RunPowerCfg(string.Format("/setacvalueindex {0} SUB_PCIEXPRESS ASPM 0", gamingGuid));
                }

                bool batteryCreated = false;
                if (string.IsNullOrEmpty(batteryGuid))
                {
                    batteryGuid = DuplicatePowerScheme(BalancedPlanGuid);
                    if (!string.IsNullOrEmpty(batteryGuid))
                    {
                        batteryCreated = true;
                        RunPowerCfg(string.Format(
                            "/changename {0} \"{1}\" \"WinTune Laptop Battery Efficiency Profile\"",
                            batteryGuid,
                            BatteryPlanName));
                    }
                }

                if (!string.IsNullOrEmpty(batteryGuid) && (batteryCreated || forceReconfigure || !_powerPlansEnsured))
                {
                    RunPowerCfg(string.Format("/setdcvalueindex {0} SUB_PROCESSOR PERFEPP 70", batteryGuid));
                    RunPowerCfg(string.Format("/setdcvalueindex {0} SUB_PROCESSOR PROCTHROTTLEMAX 80", batteryGuid));
                    RunPowerCfg(string.Format("/setdcvalueindex {0} SUB_PROCESSOR PERFBOOSTMODE 0", batteryGuid));
                }

                if (!string.IsNullOrEmpty(gamingGuid) && !string.IsNullOrEmpty(batteryGuid))
                {
                    _cachedGamingPlanGuid = gamingGuid;
                    _cachedBatteryPlanGuid = batteryGuid;
                    _lastEnsuredThermalSafe = thermalSafeBoostLimit;
                    _powerPlansEnsured = true;
                }
            }
        }

        private static Dictionary<string, string> ListPowerSchemes()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int exitCode;
            string stdOut;
            string stdErr;
            if (!RunProcess("powercfg.exe", "/list", 5000, out exitCode, out stdOut, out stdErr) || exitCode != 0)
            {
                return map;
            }

            string[] lines = stdOut.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                Match m = PowerSchemeLineRegex.Match(lines[i]);
                if (m.Success)
                {
                    string guid = m.Groups[1].Value.Trim().ToLowerInvariant();
                    string name = m.Groups[2].Value.Trim();
                    map[guid] = name;
                }
            }
            return map;
        }

        private static string DuplicatePowerScheme(string sourceGuid)
        {
            int exitCode;
            string stdOut;
            string stdErr;
            if (!RunProcess("powercfg.exe", "/duplicatescheme " + sourceGuid, 5000, out exitCode, out stdOut, out stdErr) || exitCode != 0)
            {
                return string.Empty;
            }

            Match m = GuidRegex.Match(stdOut);
            return m.Success ? m.Value.Trim().ToLowerInvariant() : string.Empty;
        }

        private static bool RunPowerCfg(string args)
        {
            int exitCode;
            string stdOut;
            string stdErr;
            return RunProcess("powercfg.exe", args, 5000, out exitCode, out stdOut, out stdErr) && exitCode == 0;
        }

        /// <summary>
        /// Activates Gaming, Balanced, or Battery power profile.
        /// </summary>
        public static bool ActivateProfile(string profileName, AppConfig config, out string msg)
        {
            bool overlayChanged;
            return ActivateProfile(profileName, config, out overlayChanged, out msg);
        }

        public static bool ActivateProfile(string profileName, AppConfig config, out bool overlayChanged, out string msg)
        {
            overlayChanged = false;
            string normalized = (profileName ?? "Balanced").Trim();
            bool thermalSafe = (config != null) ? config.ThermalSafeBoostLimit : true;
            string gamingGuid;
            string batteryGuid;
            EnsureWinTunePowerPlans(thermalSafe, false, out gamingGuid, out batteryGuid);

            string targetGuid = BalancedPlanGuid;
            string targetOverlayGuid = OverlayBalancedGuid;
            string targetLabel = "Balanced";

            if (normalized.IndexOf("Gaming", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                targetGuid = !string.IsNullOrEmpty(gamingGuid) ? gamingGuid : BalancedPlanGuid;
                targetOverlayGuid = OverlayBestPerformanceGuid;
                targetLabel = "Gaming";
            }
            else if (normalized.IndexOf("Battery", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                targetGuid = !string.IsNullOrEmpty(batteryGuid) ? batteryGuid : BalancedPlanGuid;
                targetOverlayGuid = OverlayBestEfficiencyGuid;
                targetLabel = "Battery";
            }

            if (SetActivePowerPlan(targetGuid, out msg))
            {
                string overlayMsg;
                bool overlayOk = SetActivePowerOverlay(targetOverlayGuid, out overlayMsg);
                overlayChanged = overlayOk;
                if (config != null)
                {
                    config.ActiveProfile = targetLabel;
                }
                msg = overlayOk
                    ? string.Format("Activated '{0}' power profile ({1}) and Power Mode overlay ({2}).", targetLabel, targetGuid, GetOverlayFriendlyName(targetOverlayGuid))
                    : string.Format("Activated '{0}' power profile ({1}); overlay unchanged ({2}).", targetLabel, targetGuid, overlayMsg);
                AuditLogger.Log("ActivateProfile", targetLabel, "Success", msg);
                return true;
            }

            AuditLogger.Log("ActivateProfile", targetLabel, "Failed", msg);
            return false;
        }

        public static string GetOverlayFriendlyName(string guid)
        {
            if (string.Equals(guid, OverlayBestPerformanceGuid, StringComparison.OrdinalIgnoreCase))
            {
                return "Best performance";
            }
            if (string.Equals(guid, OverlayBestEfficiencyGuid, StringComparison.OrdinalIgnoreCase))
            {
                return "Best power efficiency";
            }
            return "Balanced";
        }

        public static bool GetActivePowerOverlay(out string guid)
        {
            guid = string.Empty;
            try
            {
                Guid actualGuid;
                uint rc = PowerGetActualOverlayScheme(out actualGuid);
                if (rc == 0)
                {
                    guid = actualGuid.ToString("d").ToLowerInvariant();
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        public static bool SetActivePowerOverlay(string guid, out string msg)
        {
            if (string.IsNullOrWhiteSpace(guid))
            {
                msg = "Power Mode overlay GUID cannot be empty.";
                return false;
            }

            Guid parsed;
            if (!Guid.TryParse(guid.Trim(), out parsed))
            {
                msg = string.Format("Invalid Power Mode overlay GUID: {0}", guid);
                return false;
            }

            try
            {
                uint rc = PowerSetActiveOverlayScheme(parsed);
                if (rc == 0)
                {
                    msg = string.Format("Power Mode overlay set to {0} ({1}).", GetOverlayFriendlyName(parsed.ToString("d")), parsed.ToString("d").ToLowerInvariant());
                    return true;
                }

                msg = string.Format("PowerSetActiveOverlayScheme failed with code {0}.", rc);
                return false;
            }
            catch (Exception ex)
            {
                msg = string.Format("PowerSetActiveOverlayScheme error: {0}", ex.Message);
                return false;
            }
        }

        public static bool SetActivePowerPlan(string guid, out string msg)
        {
            if (string.IsNullOrWhiteSpace(guid))
            {
                msg = "Power plan GUID cannot be empty.";
                return false;
            }

            int exitCode;
            string stdOut;
            string stdErr;
            if (RunProcess("powercfg.exe", "/setactive " + guid.Trim(), 5000, out exitCode, out stdOut, out stdErr) && exitCode == 0)
            {
                msg = string.Format("Power scheme set to {0}.", guid.Trim());
                return true;
            }

            string err = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
            msg = string.Format("powercfg /setactive failed: {0}", err);
            return false;
        }

        public static DateTime GetConfigLastWriteUtc()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    return File.GetLastWriteTimeUtc(ConfigFilePath);
                }
            }
            catch
            {
            }
            return DateTime.MinValue;
        }

        private static Mutex CreateConfigMutex()
        {
            try
            {
                return new Mutex(false, @"Global\WinTune.Config.v1");
            }
            catch (UnauthorizedAccessException)
            {
                return new Mutex(false, @"Local\WinTune.Config.v1");
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Loads %ProgramData%\WinTune\config.json, seeding defaults only if the file does not exist.
        /// Never overwrites an existing config.json on transient IO errors.
        /// </summary>
        public static AppConfig LoadConfig()
        {
            AppConfig cfg = null;
            bool fileExists = File.Exists(ConfigFilePath);
            bool shouldSave = false;
            string rawJson = null;

            if (fileExists)
            {
                Mutex cfgMutex = CreateConfigMutex();
                bool acquired = false;
                try
                {
                    if (cfgMutex != null)
                    {
                        try { acquired = cfgMutex.WaitOne(500); } catch (AbandonedMutexException) { acquired = true; }
                    }

                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            using (FileStream fs = new FileStream(ConfigFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (StreamReader reader = new StreamReader(fs, Utf8NoBom))
                            {
                                rawJson = reader.ReadToEnd();
                                cfg = JsonHelper.Deserialize<AppConfig>(rawJson);
                                break;
                            }
                        }
                        catch (IOException)
                        {
                            Thread.Sleep(50);
                        }
                        catch
                        {
                            cfg = null;
                            break;
                        }
                    }
                }
                finally
                {
                    if (acquired && cfgMutex != null) { try { cfgMutex.ReleaseMutex(); } catch { } }
                    if (cfgMutex != null) { try { cfgMutex.Close(); } catch { } }
                }
            }

            if (cfg == null)
            {
                cfg = new AppConfig();
                cfg.ExcludedGameFolders = DetectGameFolders();
                cfg.MonitoredGames = new List<string>(DefaultMonitoredGames);
                // Only write defaults to disk if config.json didn't exist yet; never clobber on transient read error.
                shouldSave = !fileExists;
            }
            else if (!string.IsNullOrEmpty(rawJson) &&
                     rawJson.IndexOf("AutoDefenderGameModeEnabled", StringComparison.OrdinalIgnoreCase) < 0)
            {
                // Migrate existing config files to enable automatic in-game Defender relief by default.
                cfg.AutoDefenderGameModeEnabled = true;
                shouldSave = true;
            }

            if (cfg.MonitoredGames == null)
            {
                cfg.MonitoredGames = new List<string>(DefaultMonitoredGames);
                shouldSave = !fileExists;
            }

            if (cfg.ExcludedGameFolders == null)
            {
                cfg.ExcludedGameFolders = DetectGameFolders();
                shouldSave = !fileExists;
            }

            if (cfg.GpuPreferenceGames == null)
            {
                cfg.GpuPreferenceGames = new List<string>();
            }

            if (string.IsNullOrWhiteSpace(cfg.ActiveProfile))
            {
                cfg.ActiveProfile = "Balanced";
            }

            if (shouldSave)
            {
                SaveConfig(cfg);
            }

            return cfg;
        }

        public static void SaveConfig(AppConfig cfg)
        {
            if (cfg == null)
            {
                return;
            }

            Mutex cfgMutex = CreateConfigMutex();
            bool acquired = false;
            try
            {
                if (cfgMutex != null)
                {
                    try { acquired = cfgMutex.WaitOne(1000); } catch (AbandonedMutexException) { acquired = true; }
                }

                if (!Directory.Exists(AuditLogger.DataDir))
                {
                    Directory.CreateDirectory(AuditLogger.DataDir);
                }

                string json = JsonHelper.Serialize(cfg);
                string tmpPath = ConfigFilePath + ".tmp";
                File.WriteAllText(tmpPath, json, Utf8NoBom);
                if (File.Exists(ConfigFilePath))
                {
                    File.Copy(tmpPath, ConfigFilePath, true);
                    try { File.Delete(tmpPath); } catch { }
                }
                else
                {
                    File.Move(tmpPath, ConfigFilePath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            finally
            {
                if (acquired && cfgMutex != null) { try { cfgMutex.ReleaseMutex(); } catch { } }
                if (cfgMutex != null) { try { cfgMutex.Close(); } catch { } }
            }
        }

        #endregion

        #region Shared Process & CSV Helpers

        private static bool RunPowerShell(string script, int timeoutMs, out int exitCode, out string stdOut, out string stdErr)
        {
            string escapedCommand = (script ?? string.Empty).Replace("\"", "\\\"");
            string args = string.Format("-NoProfile -ExecutionPolicy Bypass -Command \"{0}\"", escapedCommand);
            return RunProcess("powershell.exe", args, timeoutMs, out exitCode, out stdOut, out stdErr);
        }

        private static bool RunProcess(string fileName, string arguments, int timeoutMs, out int exitCode, out string stdOut, out string stdErr)
        {
            exitCode = -1;
            stdOut = string.Empty;
            stdErr = string.Empty;

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = arguments ?? string.Empty;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    StringBuilder outBuilder = new StringBuilder();
                    StringBuilder errBuilder = new StringBuilder();

                    p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                        {
                            outBuilder.AppendLine(e.Data);
                        }
                    };
                    p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                        {
                            errBuilder.AppendLine(e.Data);
                        }
                    };

                    if (!p.Start())
                    {
                        return false;
                    }

                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(timeoutMs))
                    {
                        try
                        {
                            p.Kill();
                        }
                        catch
                        {
                        }
                        stdOut = outBuilder.ToString();
                        stdErr = "Process timed out.";
                        return false;
                    }

                    // Ensure async output buffers are completely flushed.
                    p.WaitForExit();
                    exitCode = p.ExitCode;
                    stdOut = outBuilder.ToString();
                    stdErr = errBuilder.ToString();
                    return true;
                }
            }
            catch (Exception ex)
            {
                stdErr = ex.Message;
                return false;
            }
        }

        private static string EscapePsSingleQuoted(string value)
        {
            if (value == null)
            {
                return "''";
            }
            return "'" + value.Replace("'", "''") + "'";
        }

        private static List<string> ParseCsvLine(string line)
        {
            List<string> fields = new List<string>();
            StringBuilder current = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            current.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        current.Append(ch);
                    }
                }
                else
                {
                    if (ch == '"')
                    {
                        inQuotes = true;
                    }
                    else if (ch == ',')
                    {
                        fields.Add(current.ToString());
                        current.Length = 0;
                    }
                    else
                    {
                        current.Append(ch);
                    }
                }
            }

            fields.Add(current.ToString());
            return fields;
        }

        #endregion
    }
}
