using System;
using System.Collections.Generic;

namespace WinTune
{
    public enum TweakState
    {
        Stock,
        Applied,
        Partial,
        Unsupported,
        Error
    }

    public class TweakOperation
    {
        public string Type { get; set; }
        public string Hive { get; set; }
        public string Path { get; set; }
        public string ValueName { get; set; }
        public string ValueType { get; set; }
        public string ApplyValue { get; set; }
        public string DefaultValue { get; set; }
        public bool AbsentOnDefault { get; set; }
        public string ServiceName { get; set; }
        public string ApplyStartType { get; set; }
        public string DefaultStartType { get; set; }
        public string TaskPath { get; set; }
        public string TaskName { get; set; }
        public bool ApplyTaskEnabled { get; set; }
        public string PowerSubGroup { get; set; }
        public string PowerSetting { get; set; }
        public int? PowerAcValue { get; set; }
        public int? PowerDcValue { get; set; }
        public string CliCommand { get; set; }
        public string CliArgsApply { get; set; }
        public string CliArgsRevert { get; set; }
        public string CliCheckCommand { get; set; }
        public string CliCheckExpected { get; set; }

        public TweakOperation()
        {
        }
    }

    public class TweakDefinition
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Category { get; set; }
        public int Tier { get; set; }
        public string Risk { get; set; }
        public string Description { get; set; }
        public string TradeOffNote { get; set; }
        public bool RequiresReboot { get; set; }
        public bool HomeEffective { get; set; }
        public bool RecommendedBaseline { get; set; }
        public List<TweakOperation> Operations { get; set; }

        public TweakDefinition()
        {
            Operations = new List<TweakOperation>();
        }
    }

    public class TweakCatalog
    {
        public int SchemaVersion { get; set; }
        public List<TweakDefinition> Tweaks { get; set; }

        public TweakCatalog()
        {
            Tweaks = new List<TweakDefinition>();
        }
    }

    public class TweakStatusResult
    {
        public string TweakId { get; set; }
        public TweakState State { get; set; }
        public string Details { get; set; }

        public TweakStatusResult()
        {
        }
    }

    public class OperationBackup
    {
        public string Key { get; set; }
        public string Type { get; set; }
        public bool Existed { get; set; }
        public string OriginalValue { get; set; }
        public string OriginalKind { get; set; }

        public OperationBackup()
        {
        }
    }

    public class BaselineSnapshot
    {
        public string CreatedAtUtc { get; set; }
        public string OsBuild { get; set; }
        public string EditionId { get; set; }
        public bool RestorePointCreated { get; set; }
        public string RestorePointNote { get; set; }
        public string OriginalPowerSchemeGuid { get; set; }
        public Dictionary<string, OperationBackup> Entries { get; set; }

        public BaselineSnapshot()
        {
            Entries = new Dictionary<string, OperationBackup>();
        }
    }

    public class AppConfig
    {
        public List<string> MonitoredGames { get; set; }
        public List<string> ExcludedGameFolders { get; set; }
        public bool AutoGameModeEnabled { get; set; }
        public bool AutoStandbyTrimEnabled { get; set; }
        public bool AutoPauseSysMain { get; set; }
        public bool AutoDefenderGameModeEnabled { get; set; }
        public bool AutoTimerBoost { get; set; }
        public bool ThermalSafeBoostLimit { get; set; }
        public string ActiveProfile { get; set; }
        public List<string> GpuPreferenceGames { get; set; }

        public AppConfig()
        {
            MonitoredGames = new List<string>();
            ExcludedGameFolders = new List<string>();
            GpuPreferenceGames = new List<string>();
            AutoGameModeEnabled = true;
            AutoStandbyTrimEnabled = true;
            AutoPauseSysMain = false;
            AutoDefenderGameModeEnabled = true;
            AutoTimerBoost = false;
            ThermalSafeBoostLimit = true;
            ActiveProfile = "Balanced";
        }
    }

    public class DefenderStatusInfo
    {
        public bool QuerySucceeded { get; set; }
        public bool RealtimeEnabled { get; set; }
        public bool TamperProtected { get; set; }
        public int ScanAvgCpuLoadFactor { get; set; }
        public bool ScanOnlyIfIdle { get; set; }
        public bool DisableCatchupQuickScan { get; set; }
        public bool DisableCatchupFullScan { get; set; }

        public DefenderStatusInfo()
        {
        }
    }

    public class TelemetrySnapshot
    {
        public double CpuLoadPercent { get; set; }
        public long TotalRamMB { get; set; }
        public long AvailableRamMB { get; set; }
        public long StandbyRamMB { get; set; }
        public long CommitUsedMB { get; set; }
        public long CommitLimitMB { get; set; }
        public double DiskActivePercent { get; set; }
        public int SvchostCount { get; set; }
        public bool IsAcPower { get; set; }
        public int BatteryPercent { get; set; }
        public string ActivePowerPlanName { get; set; }
        public string ActivePowerPlanGuid { get; set; }
        public bool MemoryCompressionEnabled { get; set; }
        public string PagefileInfo { get; set; }
        public bool VbsActive { get; set; }
        public bool GameModeActive { get; set; }
        public string ActiveGameName { get; set; }

        public TelemetrySnapshot()
        {
        }
    }

    public class BloatAppInfo
    {
        public string Name { get; set; }
        public string PackageFullName { get; set; }
        public string Category { get; set; }
        public bool RecommendedRemove { get; set; }

        public BloatAppInfo()
        {
        }
    }

    public class GameExeEntry
    {
        public string ExePath { get; set; }
        public string Name { get; set; }
        public bool GpuPreferenceHighPerf { get; set; }
        public bool IsMonitored { get; set; }

        public GameExeEntry()
        {
        }
    }
}
