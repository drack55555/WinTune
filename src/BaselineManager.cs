using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WinTune
{
    public class BaselineManager
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly Regex GuidRegex = new Regex(
            @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
            RegexOptions.Compiled);

        private readonly object _syncRoot = new object();

        public string SnapshotsDir
        {
            get { return Path.Combine(AuditLogger.DataDir, "Snapshots"); }
        }

        public string BackupsDir
        {
            get { return Path.Combine(AuditLogger.DataDir, "Backups"); }
        }

        public string BaselineJsonPath
        {
            get { return Path.Combine(SnapshotsDir, "baseline.json"); }
        }

        public string BaselineRegPath
        {
            get { return Path.Combine(SnapshotsDir, "baseline-registry.reg"); }
        }

        public string RestoreScriptPath
        {
            get { return Path.Combine(BackupsDir, "Restore-Defaults.ps1"); }
        }

        public bool HasBaseline()
        {
            try
            {
                if (!File.Exists(BaselineJsonPath))
                {
                    return false;
                }
                FileInfo info = new FileInfo(BaselineJsonPath);
                return info.Length > 0;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        public BaselineSnapshot LoadBaseline()
        {
            lock (_syncRoot)
            {
                if (!File.Exists(BaselineJsonPath))
                {
                    return null;
                }

                try
                {
                    string json = File.ReadAllText(BaselineJsonPath, Utf8NoBom);
                    BaselineSnapshot snapshot = JsonHelper.Deserialize<BaselineSnapshot>(json);
                    if (snapshot != null && snapshot.Entries == null)
                    {
                        snapshot.Entries = new Dictionary<string, OperationBackup>(StringComparer.OrdinalIgnoreCase);
                    }
                    else if (snapshot != null)
                    {
                        snapshot.Entries = new Dictionary<string, OperationBackup>(
                            snapshot.Entries,
                            StringComparer.OrdinalIgnoreCase);
                    }
                    return snapshot;
                }
                catch (Exception ex)
                {
                    AuditLogger.Log("LoadBaseline", BaselineJsonPath, "Error", ex.Message);
                    return null;
                }
            }
        }

        public bool CreateRestorePoint(string description, out string message)
        {
            string desc = string.IsNullOrWhiteSpace(description)
                ? "WinTune Pre-Optimization Baseline"
                : description.Trim();

            try
            {
                ManagementScope scope = new ManagementScope("\\\\.\\root\\default");
                scope.Connect();
                using (ManagementClass srClass = new ManagementClass(scope, new ManagementPath("SystemRestore"), null))
                using (ManagementBaseObject inParams = srClass.GetMethodParameters("CreateRestorePoint"))
                {
                    inParams["Description"] = desc;
                    inParams["RestorePointType"] = 12; // MODIFY_SETTINGS
                    inParams["EventType"] = 100; // BEGIN_SYSTEM_CHANGE

                    using (ManagementBaseObject outParams = srClass.InvokeMethod("CreateRestorePoint", inParams, null))
                    {
                        uint returnCode = 0;
                        if (outParams != null && outParams["ReturnValue"] != null)
                        {
                            returnCode = Convert.ToUInt32(outParams["ReturnValue"], CultureInfo.InvariantCulture);
                        }

                        if (returnCode == 0)
                        {
                            message = "System Restore Point created successfully.";
                            AuditLogger.Log("CreateRestorePoint", desc, "Success", message);
                            return true;
                        }

                        message = DescribeRestorePointCode(returnCode);
                        AuditLogger.Log("CreateRestorePoint", desc, "Skipped", message);
                        return false;
                    }
                }
            }
            catch (ManagementException ex)
            {
                message = string.Format("System Restore Point skipped ({0}): {1}", ex.ErrorCode, ex.Message);
                AuditLogger.Log("CreateRestorePoint", desc, "Skipped", message);
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                message = string.Format("System Restore Point requires administrator privileges: {0}", ex.Message);
                AuditLogger.Log("CreateRestorePoint", desc, "Skipped", message);
                return false;
            }
            catch (COMException ex)
            {
                message = string.Format("System Restore Point unavailable (0x{0:X8}): {1}", ex.ErrorCode, ex.Message);
                AuditLogger.Log("CreateRestorePoint", desc, "Skipped", message);
                return false;
            }
            catch (Exception ex)
            {
                message = string.Format("System Restore Point failed: {0}", ex.Message);
                AuditLogger.Log("CreateRestorePoint", desc, "Error", message);
                return false;
            }
        }

        public BaselineSnapshot EnsureBaselineAndRestorePoint(TweakCatalog catalog, Action<string> progress)
        {
            lock (_syncRoot)
            {
                if (HasBaseline())
                {
                    BaselineSnapshot existing = LoadBaseline();
                    if (existing != null)
                    {
                        return existing;
                    }
                }

                Directory.CreateDirectory(SnapshotsDir);
                Directory.CreateDirectory(BackupsDir);

                ReportProgress(progress, "Creating Windows System Restore Point...");
                string rpMessage;
                bool rpCreated = CreateRestorePoint("WinTune Pre-Optimization Baseline", out rpMessage);
                ReportProgress(progress, rpMessage);

                BaselineSnapshot snapshot = new BaselineSnapshot();
                snapshot.CreatedAtUtc = DateTime.UtcNow.ToString("o");
                snapshot.RestorePointCreated = rpCreated;
                snapshot.RestorePointNote = rpMessage;
                snapshot.Entries = new Dictionary<string, OperationBackup>(StringComparer.OrdinalIgnoreCase);

                string osBuild;
                string editionId;
                ReadOsVersionInfo(out osBuild, out editionId);
                snapshot.OsBuild = osBuild;
                snapshot.EditionId = editionId;

                ReportProgress(progress, "Capturing active power scheme...");
                snapshot.OriginalPowerSchemeGuid = GetActivePowerSchemeGuid();

                List<KeyValuePair<TweakOperation, OperationBackup>> capturedPairs =
                    new List<KeyValuePair<TweakOperation, OperationBackup>>();
                List<string> registryKeysToExport = new List<string>();
                HashSet<string> seenRegistryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (catalog != null && catalog.Tweaks != null)
                {
                    ReportProgress(progress, "Capturing baseline state for catalog operations...");
                    for (int i = 0; i < catalog.Tweaks.Count; i++)
                    {
                        TweakDefinition tweak = catalog.Tweaks[i];
                        if (tweak == null || tweak.Operations == null)
                        {
                            continue;
                        }

                        for (int j = 0; j < tweak.Operations.Count; j++)
                        {
                            TweakOperation op = tweak.Operations[j];
                            if (op == null)
                            {
                                continue;
                            }

                            OperationBackup backup = CaptureOperationBackup(op);
                            if (backup != null && !string.IsNullOrEmpty(backup.Key))
                            {
                                if (!snapshot.Entries.ContainsKey(backup.Key))
                                {
                                    snapshot.Entries[backup.Key] = backup;
                                    capturedPairs.Add(new KeyValuePair<TweakOperation, OperationBackup>(op, backup));
                                }
                            }

                            if (string.Equals(op.Type, "Registry", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(op.Hive) &&
                                !string.IsNullOrWhiteSpace(op.Path))
                            {
                                string regSpec = NormalizeHiveName(op.Hive) + "\\" + NormalizeRegPath(op.Path);
                                if (seenRegistryKeys.Add(regSpec))
                                {
                                    registryKeysToExport.Add(regSpec);
                                }
                            }
                        }
                    }
                }

                ReportProgress(progress, "Exporting touched registry trees...");
                ExportRegistryTrees(registryKeysToExport, BaselineRegPath);

                ReportProgress(progress, "Writing baseline snapshot JSON...");
                SaveBaselineSnapshot(snapshot);

                ReportProgress(progress, "Generating offline recovery script Restore-Defaults.ps1...");
                GenerateRestoreScriptFromSnapshot(snapshot, RestoreScriptPath);

                AuditLogger.Log(
                    "CreateBaseline",
                    BaselineJsonPath,
                    "Success",
                    string.Format("Captured {0} baseline entries; RestorePoint={1}.",
                        snapshot.Entries.Count,
                        rpCreated));

                return snapshot;
            }
        }

        public OperationBackup EnsureOperationCaptured(TweakOperation op)
        {
            if (op == null)
            {
                return null;
            }

            lock (_syncRoot)
            {
                BaselineSnapshot snapshot = LoadBaseline();
                if (snapshot == null)
                {
                    return null;
                }

                string key = GetOperationKey(op);
                if (string.IsNullOrEmpty(key))
                {
                    return null;
                }

                OperationBackup existing;
                if (snapshot.Entries.TryGetValue(key, out existing))
                {
                    return existing;
                }

                OperationBackup captured = CaptureOperationBackup(op);
                if (captured != null)
                {
                    snapshot.Entries[key] = captured;
                    SaveBaselineSnapshot(snapshot);
                    try
                    {
                        GenerateRestoreScriptFromSnapshot(snapshot, RestoreScriptPath);
                    }
                    catch (Exception)
                    {
                    }
                }
                return captured;
            }
        }

        private void SaveBaselineSnapshot(BaselineSnapshot snapshot)
        {
            Directory.CreateDirectory(SnapshotsDir);
            string json = JsonHelper.Serialize(snapshot);
            File.WriteAllText(BaselineJsonPath, json, Utf8NoBom);
        }

        internal static string GetOperationKey(TweakOperation op)
        {
            if (op == null || string.IsNullOrWhiteSpace(op.Type))
            {
                return string.Empty;
            }

            string opType = op.Type.Trim();
            if (string.Equals(opType, "Registry", StringComparison.OrdinalIgnoreCase))
            {
                string hive = NormalizeHiveName(op.Hive);
                string path = NormalizeRegPath(op.Path);
                string valName = op.ValueName ?? string.Empty;
                return hive + "\\" + path + "\\" + valName;
            }

            if (string.Equals(opType, "Service", StringComparison.OrdinalIgnoreCase))
            {
                return "SVC\\" + (op.ServiceName ?? string.Empty).Trim();
            }

            if (string.Equals(opType, "ScheduledTask", StringComparison.OrdinalIgnoreCase))
            {
                string taskPath = op.TaskPath ?? string.Empty;
                string taskName = op.TaskName ?? string.Empty;
                return "TASK\\" + taskPath + taskName;
            }

            if (string.Equals(opType, "PowerPlan", StringComparison.OrdinalIgnoreCase))
            {
                return "POWER\\" + (op.PowerSubGroup ?? string.Empty).Trim() + "\\" + (op.PowerSetting ?? string.Empty).Trim();
            }

            if (string.Equals(opType, "BoundedCli", StringComparison.OrdinalIgnoreCase))
            {
                string cmd = (op.CliCommand ?? string.Empty).Trim().ToLowerInvariant();
                string args = (op.CliArgsApply ?? string.Empty).Trim();
                return "CLI\\" + cmd + " " + args;
            }

            return string.Empty;
        }

        internal static OperationBackup CaptureOperationBackup(TweakOperation op)
        {
            if (op == null || string.IsNullOrWhiteSpace(op.Type))
            {
                return null;
            }

            string opType = op.Type.Trim();
            OperationBackup backup = new OperationBackup();
            backup.Key = GetOperationKey(op);
            backup.Type = opType;

            if (string.Equals(opType, "Registry", StringComparison.OrdinalIgnoreCase))
            {
                bool existed;
                string rawVal;
                string kindStr;
                ReadRegistryValueRaw(op.Hive, op.Path, op.ValueName, out existed, out rawVal, out kindStr);
                backup.Existed = existed;
                backup.OriginalValue = rawVal;
                backup.OriginalKind = kindStr;
                return backup;
            }

            if (string.Equals(opType, "Service", StringComparison.OrdinalIgnoreCase))
            {
                bool existed;
                string startType = ReadServiceStartType(op.ServiceName, out existed);
                backup.Existed = existed;
                backup.OriginalValue = startType;
                backup.OriginalKind = "ServiceStartType";
                return backup;
            }

            if (string.Equals(opType, "ScheduledTask", StringComparison.OrdinalIgnoreCase))
            {
                bool existed;
                bool enabled;
                QueryScheduledTaskState(op.TaskPath, op.TaskName, out existed, out enabled);
                backup.Existed = existed;
                backup.OriginalValue = existed ? (enabled ? "Enabled" : "Disabled") : string.Empty;
                backup.OriginalKind = "ScheduledTaskState";
                return backup;
            }

            if (string.Equals(opType, "BoundedCli", StringComparison.OrdinalIgnoreCase))
            {
                string cmd = (op.CliCommand ?? string.Empty).Trim();
                string revertArgs = (op.CliArgsRevert ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(cmd) && !string.IsNullOrEmpty(revertArgs))
                {
                    backup.Existed = true;
                    backup.OriginalValue = cmd + " " + revertArgs;
                    backup.OriginalKind = "BoundedCliRevert";
                    return backup;
                }
            }

            return null;
        }

        private static void ReadOsVersionInfo(out string osBuild, out string editionId)
        {
            osBuild = Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);
            editionId = string.Empty;

            try
            {
                using (RegistryKey baseKey = OpenNativeBaseKey("HKLM"))
                using (RegistryKey cv = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (cv != null)
                    {
                        object buildObj = cv.GetValue("CurrentBuild");
                        object ubrObj = cv.GetValue("UBR");
                        object editionObj = cv.GetValue("EditionID");

                        string buildStr = buildObj != null ? buildObj.ToString() : osBuild;
                        string ubrStr = ubrObj != null ? ubrObj.ToString() : string.Empty;
                        osBuild = string.IsNullOrEmpty(ubrStr) ? buildStr : (buildStr + "." + ubrStr);
                        editionId = editionObj != null ? editionObj.ToString() : string.Empty;
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        internal static string GetActivePowerSchemeGuid()
        {
            int exitCode;
            string stdout;
            string stderr;
            string powerCfgExe = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
            if (RunHiddenProcess(powerCfgExe, "/getactivescheme", 10000, out exitCode, out stdout, out stderr))
            {
                Match m = GuidRegex.Match(stdout ?? string.Empty);
                if (m.Success)
                {
                    return m.Value.ToLowerInvariant();
                }
            }
            return string.Empty;
        }

        private static void ExportRegistryTrees(List<string> registryKeys, string outputFile)
        {
            string regExe = Path.Combine(Environment.SystemDirectory, "reg.exe");
            string tempDir = Path.Combine(Path.GetTempPath(), "WinTuneRegExport_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                StringBuilder combined = new StringBuilder();
                combined.Append("Windows Registry Editor Version 5.00");
                combined.Append(Environment.NewLine);
                combined.Append(Environment.NewLine);

                for (int i = 0; i < registryKeys.Count; i++)
                {
                    string fullKey = registryKeys[i];
                    int slashIdx = fullKey.IndexOf('\\');
                    if (slashIdx <= 0 || slashIdx >= fullKey.Length - 1)
                    {
                        continue;
                    }

                    string hive = fullKey.Substring(0, slashIdx);
                    string subPath = fullKey.Substring(slashIdx + 1);
                    if (!RegistryKeyExists(hive, subPath))
                    {
                        continue;
                    }

                    string tempPart = Path.Combine(tempDir, string.Format("part_{0}.reg", i));
                    string args = string.Format("export \"{0}\" \"{1}\" /y", fullKey, tempPart);
                    int exitCode;
                    string stdout;
                    string stderr;
                    if (RunHiddenProcess(regExe, args, 15000, out exitCode, out stdout, out stderr) &&
                        exitCode == 0 &&
                        File.Exists(tempPart))
                    {
                        string[] lines = File.ReadAllLines(tempPart, Encoding.Unicode);
                        bool headerSkipped = false;
                        for (int l = 0; l < lines.Length; l++)
                        {
                            string line = lines[l];
                            if (!headerSkipped)
                            {
                                if (line.StartsWith("Windows Registry Editor Version", StringComparison.OrdinalIgnoreCase))
                                {
                                    headerSkipped = true;
                                    continue;
                                }
                                if (string.IsNullOrWhiteSpace(line))
                                {
                                    continue;
                                }
                            }

                            combined.Append(line);
                            combined.Append(Environment.NewLine);
                        }
                        combined.Append(Environment.NewLine);
                    }
                }

                File.WriteAllText(outputFile, combined.ToString(), Encoding.Unicode);
            }
            catch (Exception ex)
            {
                AuditLogger.Log("ExportRegistry", outputFile, "Warning", ex.Message);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        public static void GenerateRestoreScriptFromSnapshot(BaselineSnapshot snapshot, string scriptPath)
        {
            if (snapshot == null || snapshot.Entries == null)
            {
                return;
            }

            List<KeyValuePair<TweakOperation, OperationBackup>> pairs =
                new List<KeyValuePair<TweakOperation, OperationBackup>>();

            foreach (KeyValuePair<string, OperationBackup> kvp in snapshot.Entries)
            {
                OperationBackup backup = kvp.Value;
                if (backup == null)
                {
                    continue;
                }

                TweakOperation op = ParseOperationFromBackup(kvp.Key, backup);
                if (op != null)
                {
                    pairs.Add(new KeyValuePair<TweakOperation, OperationBackup>(op, backup));
                }
            }

            GenerateRestoreScript(snapshot, pairs, scriptPath);
        }

        private static TweakOperation ParseOperationFromBackup(string key, OperationBackup backup)
        {
            if (string.IsNullOrEmpty(key) || backup == null)
            {
                return null;
            }

            TweakOperation op = new TweakOperation();
            op.Type = backup.Type;

            if (string.Equals(backup.Type, "Registry", StringComparison.OrdinalIgnoreCase))
            {
                int firstSlash = key.IndexOf('\\');
                int lastSlash = key.LastIndexOf('\\');
                if (firstSlash <= 0 || lastSlash <= firstSlash)
                {
                    return null;
                }

                op.Hive = key.Substring(0, firstSlash);
                op.Path = key.Substring(firstSlash + 1, lastSlash - firstSlash - 1);
                op.ValueName = key.Substring(lastSlash + 1);
                return op;
            }

            if (string.Equals(backup.Type, "Service", StringComparison.OrdinalIgnoreCase))
            {
                op.ServiceName = key.StartsWith("SVC\\", StringComparison.OrdinalIgnoreCase)
                    ? key.Substring(4)
                    : key;
                return op;
            }

            if (string.Equals(backup.Type, "ScheduledTask", StringComparison.OrdinalIgnoreCase))
            {
                string full = key.StartsWith("TASK\\", StringComparison.OrdinalIgnoreCase)
                    ? key.Substring(5)
                    : key;
                int lastSlash = full.LastIndexOf('\\');
                if (lastSlash >= 0)
                {
                    op.TaskPath = full.Substring(0, lastSlash + 1);
                    op.TaskName = full.Substring(lastSlash + 1);
                }
                else
                {
                    op.TaskPath = "\\";
                    op.TaskName = full;
                }
                return op;
            }

            if (string.Equals(backup.Type, "BoundedCli", StringComparison.OrdinalIgnoreCase))
            {
                return op;
            }

            return null;
        }

        private static void GenerateRestoreScript(
            BaselineSnapshot snapshot,
            List<KeyValuePair<TweakOperation, OperationBackup>> pairs,
            string scriptPath)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# WinTune Offline Baseline Recovery Script");
            sb.AppendLine("# Generated UTC: " + (snapshot.CreatedAtUtc ?? DateTime.UtcNow.ToString("o")));
            sb.AppendLine("# OS Build: " + (snapshot.OsBuild ?? string.Empty) + " (" + (snapshot.EditionId ?? string.Empty) + ")");
            sb.AppendLine("# Full raw registry export: ..\\Snapshots\\baseline-registry.reg");
            sb.AppendLine();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine("$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)");
            sb.AppendLine("if (-not $isAdmin) { Write-Warning 'Please run PowerShell as Administrator to restore HKLM, services, and scheduled tasks.' }");
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(snapshot.OriginalPowerSchemeGuid))
            {
                sb.AppendLine("# Restore original active power scheme");
                sb.AppendLine(string.Format("& powercfg.exe /setactive {0}", snapshot.OriginalPowerSchemeGuid));
                sb.AppendLine();
            }

            for (int i = 0; i < pairs.Count; i++)
            {
                TweakOperation op = pairs[i].Key;
                OperationBackup backup = pairs[i].Value;

                if (string.Equals(backup.Type, "Registry", StringComparison.OrdinalIgnoreCase))
                {
                    string psHive = ToPowerShellHive(op.Hive);
                    string psPath = psHive + ":\\" + NormalizeRegPath(op.Path);
                    string escapedPath = EscapePowerShellSingleQuoted(psPath);
                    bool isDefaultValue = string.IsNullOrEmpty(op.ValueName);
                    string valName = isDefaultValue ? "(Default)" : op.ValueName;
                    string escapedName = EscapePowerShellSingleQuoted(valName);

                    if (!backup.Existed)
                    {
                        if (isDefaultValue)
                        {
                            sb.AppendLine(string.Format(
                                "if (Test-Path -LiteralPath '{0}') {{ try {{ $k = (Get-Item -LiteralPath '{0}').OpenSubKey('', $true); if ($k) {{ $k.DeleteValue('', $false); $k.Close() }} }} catch {{ }} }}",
                                escapedPath));
                        }
                        else
                        {
                            sb.AppendLine(string.Format(
                                "if (Test-Path -LiteralPath '{0}') {{ Remove-ItemProperty -LiteralPath '{0}' -Name '{1}' -ErrorAction SilentlyContinue }}",
                                escapedPath,
                                escapedName));
                        }
                    }
                    else
                    {
                        sb.AppendLine(string.Format(
                            "if (-not (Test-Path -LiteralPath '{0}')) {{ New-Item -Path '{0}' -Force | Out-Null }}",
                            escapedPath));
                        sb.AppendLine(BuildPowerShellSetItemProperty(escapedPath, escapedName, backup.OriginalValue, backup.OriginalKind));
                    }
                }
                else if (string.Equals(backup.Type, "Service", StringComparison.OrdinalIgnoreCase))
                {
                    if (backup.Existed && !string.IsNullOrWhiteSpace(backup.OriginalValue))
                    {
                        string scStart = NormalizeServiceStartType(backup.OriginalValue);
                        sb.AppendLine(string.Format(
                            "& sc.exe config \"{0}\" start= {1} | Out-Null",
                            op.ServiceName,
                            scStart));
                    }
                }
                else if (string.Equals(backup.Type, "ScheduledTask", StringComparison.OrdinalIgnoreCase))
                {
                    if (backup.Existed)
                    {
                        string fullTask = BuildTaskFullName(op.TaskPath, op.TaskName);
                        string flag = string.Equals(backup.OriginalValue, "Enabled", StringComparison.OrdinalIgnoreCase)
                            ? "/ENABLE"
                            : "/DISABLE";
                        sb.AppendLine(string.Format(
                            "& schtasks.exe /Change /TN \"{0}\" {1} | Out-Null",
                            fullTask,
                            flag));
                    }
                }
                else if (string.Equals(backup.Type, "BoundedCli", StringComparison.OrdinalIgnoreCase))
                {
                    if (backup.Existed && !string.IsNullOrWhiteSpace(backup.OriginalValue))
                    {
                        sb.AppendLine("& " + backup.OriginalValue + " | Out-Null");
                    }
                }
            }

            sb.AppendLine();
            sb.AppendLine("Write-Host 'WinTune baseline recovery commands finished. A reboot is recommended.'");
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(true));
        }

        private static string BuildPowerShellSetItemProperty(string escapedPath, string escapedName, string originalValue, string originalKind)
        {
            string kind = originalKind ?? "String";
            if (string.Equals(kind, "DWord", StringComparison.OrdinalIgnoreCase))
            {
                long numVal;
                if (!TryParseNumericValue(originalValue, out numVal))
                {
                    numVal = 0;
                }
                return string.Format(
                    "Set-ItemProperty -LiteralPath '{0}' -Name '{1}' -Value ([int]{2}) -Type DWord",
                    escapedPath,
                    escapedName,
                    unchecked((int)numVal));
            }

            if (string.Equals(kind, "QWord", StringComparison.OrdinalIgnoreCase))
            {
                long numVal;
                if (!TryParseNumericValue(originalValue, out numVal))
                {
                    numVal = 0;
                }
                return string.Format(
                    "Set-ItemProperty -LiteralPath '{0}' -Name '{1}' -Value ([long]{2}) -Type QWord",
                    escapedPath,
                    escapedName,
                    numVal);
            }

            if (string.Equals(kind, "Binary", StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = ParseHexBytes(originalValue);
                StringBuilder hexArray = new StringBuilder();
                for (int i = 0; i < bytes.Length; i++)
                {
                    if (i > 0)
                    {
                        hexArray.Append(",");
                    }
                    hexArray.Append("0x");
                    hexArray.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
                }
                return string.Format(
                    "Set-ItemProperty -LiteralPath '{0}' -Name '{1}' -Value ([byte[]]@({2})) -Type Binary",
                    escapedPath,
                    escapedName,
                    hexArray.ToString());
            }

            if (string.Equals(kind, "MultiString", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = (originalValue ?? string.Empty).Split(new char[] { '\n' }, StringSplitOptions.None);
                StringBuilder arr = new StringBuilder();
                for (int i = 0; i < parts.Length; i++)
                {
                    if (i > 0)
                    {
                        arr.Append(",");
                    }
                    arr.Append("'");
                    arr.Append(EscapePowerShellSingleQuoted(parts[i]));
                    arr.Append("'");
                }
                return string.Format(
                    "Set-ItemProperty -LiteralPath '{0}' -Name '{1}' -Value ([string[]]@({2})) -Type MultiString",
                    escapedPath,
                    escapedName,
                    arr.ToString());
            }

            string psType = string.Equals(kind, "ExpandString", StringComparison.OrdinalIgnoreCase)
                ? "ExpandString"
                : "String";

            return string.Format(
                "Set-ItemProperty -LiteralPath '{0}' -Name '{1}' -Value '{2}' -Type {3}",
                escapedPath,
                escapedName,
                EscapePowerShellSingleQuoted(originalValue ?? string.Empty),
                psType);
        }

        private static string EscapePowerShellSingleQuoted(string value)
        {
            return (value ?? string.Empty).Replace("'", "''");
        }

        private static string ToPowerShellHive(string hive)
        {
            string norm = NormalizeHiveName(hive);
            if (string.Equals(norm, "HKCU", StringComparison.OrdinalIgnoreCase))
            {
                return "HKCU";
            }
            if (string.Equals(norm, "HKCR", StringComparison.OrdinalIgnoreCase))
            {
                return "HKCR";
            }
            if (string.Equals(norm, "HKU", StringComparison.OrdinalIgnoreCase))
            {
                return "HKU";
            }
            return "HKLM";
        }

        private static string DescribeRestorePointCode(uint code)
        {
            if (code == 1058)
            {
                return "System Restore service is disabled (error 1058).";
            }
            if (code == 183)
            {
                return "System Restore Point skipped due to 24-hour cooldown or existing checkpoint.";
            }
            if (code == 0x80042302 || code == 0x80042301)
            {
                return "System Restore is disabled or VSS is unavailable.";
            }
            return string.Format("System Restore Point returned code {0} (0x{0:X}).", code);
        }

        private static void ReportProgress(Action<string> progress, string message)
        {
            if (progress != null)
            {
                progress(message);
            }
        }

        internal static string NormalizeHiveName(string hive)
        {
            string h = (hive ?? string.Empty).Trim().ToUpperInvariant();
            if (h == "HKEY_LOCAL_MACHINE" || h == "HKLM")
            {
                return "HKLM";
            }
            if (h == "HKEY_CURRENT_USER" || h == "HKCU")
            {
                return "HKCU";
            }
            if (h == "HKEY_CLASSES_ROOT" || h == "HKCR")
            {
                return "HKCR";
            }
            if (h == "HKEY_USERS" || h == "HKU")
            {
                return "HKU";
            }
            if (h == "HKEY_CURRENT_CONFIG" || h == "HKCC")
            {
                return "HKCC";
            }
            return h;
        }

        internal static string NormalizeRegPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }
            return path.Replace('/', '\\').Trim('\\');
        }

        internal static RegistryKey OpenNativeBaseKey(string hive)
        {
            RegistryView view = Environment.Is64BitOperatingSystem
                ? RegistryView.Registry64
                : RegistryView.Registry32;

            string norm = NormalizeHiveName(hive);
            if (norm == "HKCU")
            {
                return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            }
            if (norm == "HKCR")
            {
                return RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            }
            if (norm == "HKU")
            {
                return RegistryKey.OpenBaseKey(RegistryHive.Users, view);
            }
            if (norm == "HKCC")
            {
                return RegistryKey.OpenBaseKey(RegistryHive.CurrentConfig, view);
            }
            return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        }

        internal static bool RegistryKeyExists(string hive, string path)
        {
            try
            {
                using (RegistryKey baseKey = OpenNativeBaseKey(hive))
                using (RegistryKey sub = baseKey.OpenSubKey(NormalizeRegPath(path), false))
                {
                    return sub != null;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void ReadRegistryValueRaw(
            string hive,
            string path,
            string valueName,
            out bool existed,
            out string rawValue,
            out string kindStr)
        {
            existed = false;
            rawValue = null;
            kindStr = "String";

            try
            {
                using (RegistryKey baseKey = OpenNativeBaseKey(hive))
                using (RegistryKey sub = baseKey.OpenSubKey(NormalizeRegPath(path), false))
                {
                    if (sub == null)
                    {
                        return;
                    }

                    string name = valueName ?? string.Empty;
                    object val = sub.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (val == null)
                    {
                        return;
                    }

                    existed = true;
                    RegistryValueKind kind = sub.GetValueKind(name);
                    kindStr = kind.ToString();
                    rawValue = FormatRegistryValue(val, kind);
                }
            }
            catch (Exception)
            {
                existed = false;
                rawValue = null;
            }
        }

        internal static string FormatRegistryValue(object val, RegistryValueKind kind)
        {
            if (val == null)
            {
                return string.Empty;
            }

            if (kind == RegistryValueKind.Binary)
            {
                byte[] bytes = val as byte[];
                if (bytes == null)
                {
                    return string.Empty;
                }
                return BitConverter.ToString(bytes).Replace("-", string.Empty);
            }

            if (kind == RegistryValueKind.MultiString)
            {
                string[] arr = val as string[];
                if (arr == null)
                {
                    return string.Empty;
                }
                return string.Join("\n", arr);
            }

            if (kind == RegistryValueKind.DWord)
            {
                int iVal = Convert.ToInt32(val, CultureInfo.InvariantCulture);
                return iVal.ToString(CultureInfo.InvariantCulture);
            }

            if (kind == RegistryValueKind.QWord)
            {
                long lVal = Convert.ToInt64(val, CultureInfo.InvariantCulture);
                return lVal.ToString(CultureInfo.InvariantCulture);
            }

            return val.ToString();
        }

        internal static RegistryValueKind ParseRegistryValueKind(string valueType)
        {
            string t = (valueType ?? string.Empty).Trim().ToUpperInvariant();
            if (t == "DWORD" || t == "REG_DWORD")
            {
                return RegistryValueKind.DWord;
            }
            if (t == "QWORD" || t == "REG_QWORD")
            {
                return RegistryValueKind.QWord;
            }
            if (t == "EXPANDSTRING" || t == "REG_EXPAND_SZ")
            {
                return RegistryValueKind.ExpandString;
            }
            if (t == "MULTISTRING" || t == "REG_MULTI_SZ")
            {
                return RegistryValueKind.MultiString;
            }
            if (t == "BINARY" || t == "REG_BINARY")
            {
                return RegistryValueKind.Binary;
            }
            return RegistryValueKind.String;
        }

        internal static object ParseRegistryValue(string rawValue, RegistryValueKind kind)
        {
            string val = rawValue ?? string.Empty;
            if (kind == RegistryValueKind.DWord)
            {
                long parsed;
                if (!TryParseNumericValue(val, out parsed))
                {
                    throw new FormatException(string.Format("Invalid DWord value '{0}'.", val));
                }
                return unchecked((int)parsed);
            }

            if (kind == RegistryValueKind.QWord)
            {
                long parsed;
                if (!TryParseNumericValue(val, out parsed))
                {
                    throw new FormatException(string.Format("Invalid QWord value '{0}'.", val));
                }
                return parsed;
            }

            if (kind == RegistryValueKind.Binary)
            {
                return ParseHexBytes(val);
            }

            if (kind == RegistryValueKind.MultiString)
            {
                return val.Split(new char[] { '\n' }, StringSplitOptions.None);
            }

            return val;
        }

        internal static bool TryParseNumericValue(string input, out long result)
        {
            result = 0;
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }

            string trimmed = input.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                ulong uVal;
                if (ulong.TryParse(trimmed.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uVal))
                {
                    result = unchecked((long)uVal);
                    return true;
                }
                return false;
            }

            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }

            ulong unsignedVal;
            if (ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out unsignedVal))
            {
                result = unchecked((long)unsignedVal);
                return true;
            }

            return false;
        }

        internal static byte[] ParseHexBytes(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return new byte[0];
            }

            string cleaned = input.Replace("-", string.Empty)
                .Replace(",", string.Empty)
                .Replace(" ", string.Empty)
                .Trim();

            if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned.Substring(2);
            }

            if (cleaned.Length % 2 != 0)
            {
                cleaned = "0" + cleaned;
            }

            byte[] bytes = new byte[cleaned.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = byte.Parse(cleaned.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return bytes;
        }

        internal static string ReadServiceStartType(string serviceName, out bool existed)
        {
            existed = false;
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                return string.Empty;
            }

            try
            {
                string regPath = @"SYSTEM\CurrentControlSet\Services\" + serviceName.Trim();
                using (RegistryKey baseKey = OpenNativeBaseKey("HKLM"))
                using (RegistryKey sub = baseKey.OpenSubKey(regPath, false))
                {
                    if (sub == null)
                    {
                        return string.Empty;
                    }

                    object startObj = sub.GetValue("Start");
                    if (startObj == null)
                    {
                        return string.Empty;
                    }

                    existed = true;
                    int start = Convert.ToInt32(startObj, CultureInfo.InvariantCulture);
                    if (start == 4)
                    {
                        return "disabled";
                    }
                    if (start == 3)
                    {
                        return "demand";
                    }
                    if (start == 2)
                    {
                        object delayedObj = sub.GetValue("DelayedAutostart");
                        int delayed = delayedObj != null ? Convert.ToInt32(delayedObj, CultureInfo.InvariantCulture) : 0;
                        return delayed == 1 ? "delayed-auto" : "auto";
                    }
                    return start.ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (Exception)
            {
                existed = false;
                return string.Empty;
            }
        }

        internal static string NormalizeServiceStartType(string startType)
        {
            string s = (startType ?? string.Empty).Trim().ToLowerInvariant();
            if (s == "disabled" || s == "4")
            {
                return "disabled";
            }
            if (s == "demand" || s == "manual" || s == "3")
            {
                return "demand";
            }
            if (s == "delayed-auto" || s == "delayedauto" || s == "delayedautomatic" ||
                s == "automatic (delayed start)" || s == "2-delayed")
            {
                return "delayed-auto";
            }
            if (s == "auto" || s == "automatic" || s == "2")
            {
                return "auto";
            }
            return s;
        }

        internal static string BuildTaskFullName(string taskPath, string taskName)
        {
            string p = (taskPath ?? "\\").Replace('/', '\\').Trim();
            if (string.IsNullOrEmpty(p))
            {
                p = "\\";
            }
            if (!p.StartsWith("\\"))
            {
                p = "\\" + p;
            }
            if (!p.EndsWith("\\"))
            {
                p = p + "\\";
            }

            string n = (taskName ?? string.Empty).Trim().TrimStart('\\');
            return p + n;
        }

        internal static void QueryScheduledTaskState(string taskPath, string taskName, out bool existed, out bool enabled)
        {
            existed = false;
            enabled = false;

            if (string.IsNullOrWhiteSpace(taskName))
            {
                return;
            }

            if (TryQueryTaskViaCom(taskPath, taskName, out existed, out enabled))
            {
                return;
            }

            string fullName = BuildTaskFullName(taskPath, taskName);
            string schtasksExe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            string args = string.Format("/Query /TN \"{0}\" /FO CSV /NH", fullName);
            int exitCode;
            string stdout;
            string stderr;
            if (!RunHiddenProcess(schtasksExe, args, 10000, out exitCode, out stdout, out stderr) || exitCode != 0)
            {
                existed = false;
                return;
            }

            if (string.IsNullOrWhiteSpace(stdout))
            {
                existed = false;
                return;
            }

            existed = true;
            string[] lines = stdout.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 0)
            {
                string line = lines[0].Trim();
                // CSV columns: "TaskName","Next Run Time","Status"
                string[] cols = line.Split(new string[] { "\",\"" }, StringSplitOptions.None);
                string statusCol = cols.Length > 0 ? cols[cols.Length - 1].Trim('"', ' ', '\t') : line;
                enabled = !string.Equals(statusCol, "Disabled", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static bool TryQueryTaskViaCom(string taskPath, string taskName, out bool existed, out bool enabled)
        {
            existed = false;
            enabled = false;

            try
            {
                Type schedType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedType == null)
                {
                    return false;
                }

                object service = Activator.CreateInstance(schedType);
                object folder = null;
                object task = null;
                try
                {
                    schedType.InvokeMember("Connect", BindingFlags.InvokeMethod, null, service, null);

                    string folderPath = (taskPath ?? "\\").Replace('/', '\\').Trim();
                    if (string.IsNullOrEmpty(folderPath))
                    {
                        folderPath = "\\";
                    }
                    if (!folderPath.StartsWith("\\"))
                    {
                        folderPath = "\\" + folderPath;
                    }
                    if (folderPath.Length > 1 && folderPath.EndsWith("\\"))
                    {
                        folderPath = folderPath.TrimEnd('\\');
                    }

                    folder = schedType.InvokeMember(
                        "GetFolder",
                        BindingFlags.InvokeMethod,
                        null,
                        service,
                        new object[] { folderPath });

                    string cleanTaskName = (taskName ?? string.Empty).Trim().TrimStart('\\');
                    task = folder.GetType().InvokeMember(
                        "GetTask",
                        BindingFlags.InvokeMethod,
                        null,
                        folder,
                        new object[] { cleanTaskName });

                    object enabledObj = task.GetType().InvokeMember(
                        "Enabled",
                        BindingFlags.GetProperty,
                        null,
                        task,
                        null);

                    existed = true;
                    enabled = Convert.ToBoolean(enabledObj, CultureInfo.InvariantCulture);
                    return true;
                }
                finally
                {
                    if (task != null && Marshal.IsComObject(task))
                    {
                        Marshal.ReleaseComObject(task);
                    }
                    if (folder != null && Marshal.IsComObject(folder))
                    {
                        Marshal.ReleaseComObject(folder);
                    }
                    if (Marshal.IsComObject(service))
                    {
                        Marshal.ReleaseComObject(service);
                    }
                }
            }
            catch (TargetInvocationException tie)
            {
                if (tie.InnerException is FileNotFoundException ||
                    (tie.InnerException != null && tie.InnerException.Message != null &&
                     tie.InnerException.Message.IndexOf("cannot find", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    existed = false;
                    return true;
                }
                return false;
            }
            catch (COMException)
            {
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool RunHiddenProcess(
            string fileName,
            string arguments,
            int timeoutMs,
            out int exitCode,
            out string stdout,
            out string stderr)
        {
            exitCode = -1;
            stdout = string.Empty;
            stderr = string.Empty;

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = arguments ?? string.Empty;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        return false;
                    }

                    StringBuilder outSb = new StringBuilder();
                    StringBuilder errSb = new StringBuilder();

                    proc.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                        {
                            outSb.AppendLine(e.Data);
                        }
                    };
                    proc.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                        {
                            errSb.AppendLine(e.Data);
                        }
                    };

                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    if (!proc.WaitForExit(timeoutMs))
                    {
                        try
                        {
                            proc.Kill();
                        }
                        catch (Exception)
                        {
                        }
                        stderr = "Process timed out.";
                        return false;
                    }

                    proc.WaitForExit();
                    exitCode = proc.ExitCode;
                    stdout = outSb.ToString().Trim();
                    stderr = errSb.ToString().Trim();
                    return true;
                }
            }
            catch (Exception ex)
            {
                stderr = ex.Message;
                return false;
            }
        }
    }
}
