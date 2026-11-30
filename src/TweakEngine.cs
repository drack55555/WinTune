using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WinTune
{
    public class TweakEngine
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly Regex PowerAcRegex = new Regex(
            @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PowerDcRegex = new Regex(
            @"Current DC Power Setting Index:\s*0x([0-9a-fA-F]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private TweakCatalog _cachedCatalog;

        public TweakCatalog LoadCatalog(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Catalog path is required.", "path");
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Tweak catalog file not found.", path);
            }

            string json = File.ReadAllText(path, Utf8NoBom);
            TweakCatalog catalog = JsonHelper.Deserialize<TweakCatalog>(json);
            if (catalog == null)
            {
                catalog = new TweakCatalog();
            }
            if (catalog.Tweaks == null)
            {
                catalog.Tweaks = new List<TweakDefinition>();
            }

            _cachedCatalog = catalog;
            return catalog;
        }

        public TweakStatusResult CheckStatus(TweakDefinition tweak)
        {
            TweakStatusResult result = new TweakStatusResult();
            if (tweak == null)
            {
                result.TweakId = string.Empty;
                result.State = TweakState.Error;
                result.Details = "Tweak definition is null.";
                return result;
            }

            result.TweakId = tweak.Id ?? string.Empty;

            if (tweak.Operations == null || tweak.Operations.Count == 0)
            {
                result.State = TweakState.Unsupported;
                result.Details = "No operations defined for this tweak.";
                return result;
            }

            int total = tweak.Operations.Count;
            int appliedCount = 0;
            int unsupportedCount = 0;
            int errorCount = 0;
            StringBuilder details = new StringBuilder();

            for (int i = 0; i < total; i++)
            {
                TweakOperation op = tweak.Operations[i];
                bool matchedApply;
                bool unsupported;
                bool errored;
                string opDetail;

                CheckSingleOperation(op, out matchedApply, out unsupported, out errored, out opDetail);

                if (i > 0)
                {
                    details.Append("; ");
                }
                details.Append(opDetail);

                if (errored)
                {
                    errorCount++;
                }
                else if (unsupported)
                {
                    unsupportedCount++;
                }
                else if (matchedApply)
                {
                    appliedCount++;
                }
            }

            if (errorCount > 0 && appliedCount == 0)
            {
                result.State = TweakState.Error;
            }
            else if (unsupportedCount == total)
            {
                result.State = TweakState.Unsupported;
            }
            else if (errorCount == 0 && appliedCount > 0 && appliedCount == (total - unsupportedCount))
            {
                result.State = TweakState.Applied;
            }
            else if (errorCount == 0 && appliedCount == 0)
            {
                result.State = TweakState.Stock;
            }
            else
            {
                result.State = TweakState.Partial;
            }

            result.Details = details.ToString();
            return result;
        }

        public List<TweakStatusResult> CheckAll(TweakCatalog catalog)
        {
            List<TweakStatusResult> results = new List<TweakStatusResult>();
            if (catalog == null || catalog.Tweaks == null)
            {
                return results;
            }

            for (int i = 0; i < catalog.Tweaks.Count; i++)
            {
                TweakDefinition tweak = catalog.Tweaks[i];
                if (tweak != null)
                {
                    results.Add(CheckStatus(tweak));
                }
            }
            return results;
        }

        public bool ApplyTweak(TweakDefinition tweak, BaselineManager baseline, out string message)
        {
            if (tweak == null)
            {
                message = "Tweak definition cannot be null.";
                return false;
            }

            if (tweak.Operations == null || tweak.Operations.Count == 0)
            {
                message = "Tweak contains no operations.";
                AuditLogger.Log("ApplyTweak", tweak.Id, "Failed", message);
                return false;
            }

            for (int i = 0; i < tweak.Operations.Count; i++)
            {
                string reason;
                if (!ProtectedAssets.IsOperationAllowed(tweak.Operations[i], out reason))
                {
                    message = string.Format("Blocked by protection policy: {0}", reason);
                    AuditLogger.Log("ApplyTweak", tweak.Id, "Blocked", message);
                    return false;
                }
            }

            if (baseline != null)
            {
                TweakCatalog baselineCatalog = _cachedCatalog ?? WrapSingleTweak(tweak);
                baseline.EnsureBaselineAndRestorePoint(baselineCatalog, null);
                for (int i = 0; i < tweak.Operations.Count; i++)
                {
                    baseline.EnsureOperationCaptured(tweak.Operations[i]);
                }
            }

            for (int i = 0; i < tweak.Operations.Count; i++)
            {
                string opErr;
                if (!ApplySingleOperation(tweak.Operations[i], out opErr))
                {
                    message = string.Format("Operation {0} failed: {1}", i + 1, opErr);
                    AuditLogger.Log("ApplyTweak", tweak.Id, "Failed", message);
                    return false;
                }
            }

            TweakStatusResult verification = CheckStatus(tweak);
            if (verification.State == TweakState.Applied)
            {
                message = tweak.RequiresReboot
                    ? "Applied successfully (reboot required for full effect)."
                    : "Applied and verified.";
                AuditLogger.Log("ApplyTweak", tweak.Id, "Success", verification.Details);
                return true;
            }

            if (tweak.RequiresReboot)
            {
                message = string.Format("Applied (reboot required). Current check: {0}", verification.Details);
                AuditLogger.Log("ApplyTweak", tweak.Id, "Success", message);
                return true;
            }

            message = string.Format("Applied commands completed, verification status={0}: {1}",
                verification.State,
                verification.Details);
            AuditLogger.Log("ApplyTweak", tweak.Id, "Partial", message);
            return false;
        }

        public bool RevertTweak(TweakDefinition tweak, BaselineManager baseline, out string message)
        {
            if (tweak == null)
            {
                message = "Tweak definition cannot be null.";
                return false;
            }

            if (tweak.Operations == null || tweak.Operations.Count == 0)
            {
                message = "Tweak contains no operations.";
                AuditLogger.Log("RevertTweak", tweak.Id, "Failed", message);
                return false;
            }

            for (int i = 0; i < tweak.Operations.Count; i++)
            {
                string reason;
                if (!ProtectedAssets.IsOperationAllowed(tweak.Operations[i], out reason))
                {
                    message = string.Format("Blocked by protection policy: {0}", reason);
                    AuditLogger.Log("RevertTweak", tweak.Id, "Blocked", message);
                    return false;
                }
            }

            BaselineSnapshot snapshot = (baseline != null) ? baseline.LoadBaseline() : null;

            for (int i = 0; i < tweak.Operations.Count; i++)
            {
                TweakOperation op = tweak.Operations[i];
                OperationBackup backup = FindBackupEntry(snapshot, op);
                string opErr;
                if (!RevertSingleOperation(op, backup, out opErr))
                {
                    message = string.Format("Revert operation {0} failed: {1}", i + 1, opErr);
                    AuditLogger.Log("RevertTweak", tweak.Id, "Failed", message);
                    return false;
                }
            }

            TweakStatusResult verification = CheckStatus(tweak);
            message = tweak.RequiresReboot
                ? string.Format("Reverted to baseline (reboot may be required). Status={0}", verification.State)
                : string.Format("Reverted to baseline. Status={0}", verification.State);

            AuditLogger.Log("RevertTweak", tweak.Id, "Success", verification.Details);
            return true;
        }

        public int ApplyTier1Baseline(TweakCatalog catalog, BaselineManager baseline, Action<string> log)
        {
            if (catalog == null || catalog.Tweaks == null)
            {
                return 0;
            }

            _cachedCatalog = catalog;
            if (baseline != null)
            {
                baseline.EnsureBaselineAndRestorePoint(catalog, log);
            }

            int appliedCount = 0;
            for (int i = 0; i < catalog.Tweaks.Count; i++)
            {
                TweakDefinition tweak = catalog.Tweaks[i];
                if (tweak == null || tweak.Tier != 1)
                {
                    continue;
                }

                TweakStatusResult status = CheckStatus(tweak);
                if (status.State == TweakState.Applied)
                {
                    ReportLog(log, string.Format("[SKIP] {0} ({1}) is already applied.", tweak.Id, tweak.Name));
                    continue;
                }

                if (status.State == TweakState.Unsupported)
                {
                    ReportLog(log, string.Format("[SKIP] {0} ({1}) is unsupported on this OS.", tweak.Id, tweak.Name));
                    continue;
                }

                string msg;
                if (ApplyTweak(tweak, baseline, out msg))
                {
                    appliedCount++;
                    ReportLog(log, string.Format("[OK] {0} ({1}): {2}", tweak.Id, tweak.Name, msg));
                }
                else
                {
                    ReportLog(log, string.Format("[FAIL] {0} ({1}): {2}", tweak.Id, tweak.Name, msg));
                }
            }

            return appliedCount;
        }

        public int RestoreAllToBaseline(TweakCatalog catalog, BaselineManager baseline, Action<string> log)
        {
            if (catalog == null || catalog.Tweaks == null)
            {
                return 0;
            }

            int revertedCount = 0;
            for (int i = 0; i < catalog.Tweaks.Count; i++)
            {
                TweakDefinition tweak = catalog.Tweaks[i];
                if (tweak == null)
                {
                    continue;
                }

                TweakStatusResult status = CheckStatus(tweak);
                if (status.State == TweakState.Stock || status.State == TweakState.Unsupported)
                {
                    ReportLog(log, string.Format("[SKIP] {0} ({1}) is already {2}.", tweak.Id, tweak.Name, status.State));
                    continue;
                }

                string msg;
                if (RevertTweak(tweak, baseline, out msg))
                {
                    revertedCount++;
                    ReportLog(log, string.Format("[OK] Reverted {0} ({1}): {2}", tweak.Id, tweak.Name, msg));
                }
                else
                {
                    ReportLog(log, string.Format("[FAIL] Revert {0} ({1}): {2}", tweak.Id, tweak.Name, msg));
                }
            }

            if (baseline != null)
            {
                BaselineSnapshot snap = baseline.LoadBaseline();
                if (snap != null && !string.IsNullOrWhiteSpace(snap.OriginalPowerSchemeGuid))
                {
                    int exitCode;
                    string stdout;
                    string stderr;
                    string powerCfg = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
                    if (BaselineManager.RunHiddenProcess(
                        powerCfg,
                        "/setactive " + snap.OriginalPowerSchemeGuid.Trim(),
                        10000,
                        out exitCode,
                        out stdout,
                        out stderr) && exitCode == 0)
                    {
                        ReportLog(log, string.Format("[OK] Restored original power scheme {0}.", snap.OriginalPowerSchemeGuid));
                    }
                }
            }

            return revertedCount;
        }

        public string ExportDiagnosticsZip(TweakCatalog catalog)
        {
            string diagDir = Path.Combine(AuditLogger.DataDir, "Diagnostics");
            Directory.CreateDirectory(diagDir);

            string timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string zipPath = Path.Combine(diagDir, string.Format("WinTune-diag-{0}.zip", timestamp));
            string stagingDir = Path.Combine(Path.GetTempPath(), "WinTuneDiag_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDir);

            try
            {
                // 1. baseline.json
                string srcBaseline = Path.Combine(Path.Combine(AuditLogger.DataDir, "Snapshots"), "baseline.json");
                string dstBaseline = Path.Combine(stagingDir, "baseline.json");
                if (File.Exists(srcBaseline))
                {
                    File.Copy(srcBaseline, dstBaseline, true);
                }
                else
                {
                    File.WriteAllText(dstBaseline, "{\"status\":\"No baseline snapshot captured yet.\"}", Utf8NoBom);
                }

                // 2. audit.jsonl
                string srcAudit = Path.Combine(AuditLogger.LogsDir, "audit.jsonl");
                string dstAudit = Path.Combine(stagingDir, "audit.jsonl");
                if (File.Exists(srcAudit))
                {
                    CopyFileShared(srcAudit, dstAudit);
                }
                else
                {
                    File.WriteAllText(dstAudit, string.Empty, Utf8NoBom);
                }

                // 3. drift-report.txt
                string dstDrift = Path.Combine(stagingDir, "drift-report.txt");
                File.WriteAllText(dstDrift, BuildDriftReport(catalog), Utf8NoBom);

                // 4. system-summary.txt
                string dstSummary = Path.Combine(stagingDir, "system-summary.txt");
                File.WriteAllText(dstSummary, BuildSystemSummary(), Utf8NoBom);

                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }

                try
                {
                    ZipFile.CreateFromDirectory(stagingDir, zipPath);
                }
                catch (Exception)
                {
                    string psArgs = string.Format(
                        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Compress-Archive -Path '{0}\\*' -DestinationPath '{1}' -Force\"",
                        stagingDir.Replace("'", "''"),
                        zipPath.Replace("'", "''"));
                    int exitCode;
                    string stdout;
                    string stderr;
                    string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    if (!BaselineManager.RunHiddenProcess(psExe, psArgs, 30000, out exitCode, out stdout, out stderr) ||
                        exitCode != 0)
                    {
                        throw new IOException("Failed to create diagnostics archive: " + stderr);
                    }
                }

                AuditLogger.Log("ExportDiagnostics", zipPath, "Success", "Diagnostics archive exported.");
                return zipPath;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stagingDir))
                    {
                        Directory.Delete(stagingDir, true);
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

        private void CheckSingleOperation(
            TweakOperation op,
            out bool matchedApply,
            out bool unsupported,
            out bool errored,
            out string detail)
        {
            matchedApply = false;
            unsupported = false;
            errored = false;
            detail = string.Empty;

            if (op == null || string.IsNullOrWhiteSpace(op.Type))
            {
                errored = true;
                detail = "Invalid operation";
                return;
            }

            string opType = op.Type.Trim();

            try
            {
                if (string.Equals(opType, "Registry", StringComparison.OrdinalIgnoreCase))
                {
                    bool existed;
                    string rawVal;
                    string kindStr;
                    BaselineManager.ReadRegistryValueRaw(op.Hive, op.Path, op.ValueName, out existed, out rawVal, out kindStr);

                    string label = BaselineManager.NormalizeHiveName(op.Hive) + "\\" +
                                   BaselineManager.NormalizeRegPath(op.Path) + "\\" +
                                   (string.IsNullOrEmpty(op.ValueName) ? "(Default)" : op.ValueName);

                    if (!existed)
                    {
                        matchedApply = false;
                        detail = string.Format("{0}=<absent>", label);
                        return;
                    }

                    matchedApply = RegistryValuesEqual(rawVal, kindStr, op.ApplyValue, op.ValueType);
                    detail = string.Format("{0}={1}", label, rawVal);
                    return;
                }

                if (string.Equals(opType, "Service", StringComparison.OrdinalIgnoreCase))
                {
                    bool existed;
                    string currentStart = BaselineManager.ReadServiceStartType(op.ServiceName, out existed);
                    if (!existed)
                    {
                        unsupported = true;
                        detail = string.Format("SVC:{0}=<not installed>", op.ServiceName);
                        return;
                    }

                    string targetStart = BaselineManager.NormalizeServiceStartType(op.ApplyStartType);
                    matchedApply = string.Equals(currentStart, targetStart, StringComparison.OrdinalIgnoreCase);
                    detail = string.Format("SVC:{0}={1}", op.ServiceName, currentStart);
                    return;
                }

                if (string.Equals(opType, "ScheduledTask", StringComparison.OrdinalIgnoreCase))
                {
                    bool existed;
                    bool enabled;
                    BaselineManager.QueryScheduledTaskState(op.TaskPath, op.TaskName, out existed, out enabled);
                    string fullName = BaselineManager.BuildTaskFullName(op.TaskPath, op.TaskName);

                    if (!existed)
                    {
                        unsupported = true;
                        detail = string.Format("TASK:{0}=<not found>", fullName);
                        return;
                    }

                    matchedApply = (enabled == op.ApplyTaskEnabled);
                    detail = string.Format("TASK:{0}={1}", fullName, enabled ? "Enabled" : "Disabled");
                    return;
                }

                if (string.Equals(opType, "BoundedCli", StringComparison.OrdinalIgnoreCase))
                {
                    string checkExe;
                    string checkArgs;
                    if (!ResolveBoundedCliCheck(op, out checkExe, out checkArgs))
                    {
                        unsupported = true;
                        detail = string.Format("CLI:{0}=<no check command>", op.CliCommand);
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(op.CliCheckExpected))
                    {
                        unsupported = true;
                        detail = string.Format("CLI:{0}=<no expected pattern>", op.CliCommand);
                        return;
                    }

                    int exitCode;
                    string stdout;
                    string stderr;
                    if (!BaselineManager.RunHiddenProcess(checkExe, checkArgs, 15000, out exitCode, out stdout, out stderr))
                    {
                        errored = true;
                        detail = string.Format("CLI:{0} check failed: {1}", op.CliCommand, stderr);
                        return;
                    }

                    string combined = (stdout ?? string.Empty) + Environment.NewLine + (stderr ?? string.Empty);
                    matchedApply = combined.IndexOf(op.CliCheckExpected, StringComparison.OrdinalIgnoreCase) >= 0;
                    detail = string.Format("CLI:{0}={1}", op.CliCommand, matchedApply ? "Matched" : "Stock");
                    return;
                }

                if (string.Equals(opType, "PowerPlan", StringComparison.OrdinalIgnoreCase))
                {
                    CheckPowerPlanOperation(op, out matchedApply, out unsupported, out detail);
                    return;
                }

                unsupported = true;
                detail = string.Format("Unsupported op type '{0}'", opType);
            }
            catch (Exception ex)
            {
                errored = true;
                detail = ex.Message;
            }
        }

        private static bool ApplySingleOperation(TweakOperation op, out string error)
        {
            error = string.Empty;
            string opType = op.Type.Trim();

            try
            {
                if (string.Equals(opType, "Registry", StringComparison.OrdinalIgnoreCase))
                {
                    RegistryValueKind kind = BaselineManager.ParseRegistryValueKind(op.ValueType);
                    object typedValue = BaselineManager.ParseRegistryValue(op.ApplyValue, kind);
                    string regPath = BaselineManager.NormalizeRegPath(op.Path);

                    using (RegistryKey baseKey = BaselineManager.OpenNativeBaseKey(op.Hive))
                    using (RegistryKey sub = baseKey.CreateSubKey(regPath, RegistryKeyPermissionCheck.ReadWriteSubTree))
                    {
                        if (sub == null)
                        {
                            error = string.Format("Could not open or create registry key '{0}\\{1}'.", op.Hive, regPath);
                            return false;
                        }
                        sub.SetValue(op.ValueName ?? string.Empty, typedValue, kind);
                    }
                    return true;
                }

                if (string.Equals(opType, "Service", StringComparison.OrdinalIgnoreCase))
                {
                    bool existed;
                    BaselineManager.ReadServiceStartType(op.ServiceName, out existed);
                    if (!existed)
                    {
                        error = string.Format("Service '{0}' does not exist on this system.", op.ServiceName);
                        return false;
                    }

                    string targetStart = BaselineManager.NormalizeServiceStartType(op.ApplyStartType);
                    return ConfigureAndTransitionService(op.ServiceName, targetStart, out error);
                }

                if (string.Equals(opType, "ScheduledTask", StringComparison.OrdinalIgnoreCase))
                {
                    bool existed;
                    bool currentEnabled;
                    BaselineManager.QueryScheduledTaskState(op.TaskPath, op.TaskName, out existed, out currentEnabled);
                    if (!existed)
                    {
                        return true;
                    }
                    string fullName = BaselineManager.BuildTaskFullName(op.TaskPath, op.TaskName);
                    string flag = op.ApplyTaskEnabled ? "/ENABLE" : "/DISABLE";
                    return RunSchtasksChange(fullName, flag, out error);
                }

                if (string.Equals(opType, "BoundedCli", StringComparison.OrdinalIgnoreCase))
                {
                    string exePath = ResolveAllowedCliExecutable(op.CliCommand);
                    if (string.IsNullOrEmpty(exePath))
                    {
                        error = string.Format("CLI command '{0}' is not allowed or not found.", op.CliCommand);
                        return false;
                    }

                    int exitCode;
                    string stdout;
                    string stderr;
                    if (!BaselineManager.RunHiddenProcess(exePath, op.CliArgsApply, 60000, out exitCode, out stdout, out stderr))
                    {
                        error = string.Format("Failed to execute {0}: {1}", op.CliCommand, stderr);
                        return false;
                    }

                    if (exitCode != 0)
                    {
                        error = string.Format("{0} exited with code {1}: {2} {3}",
                            op.CliCommand,
                            exitCode,
                            stdout,
                            stderr).Trim();
                        return false;
                    }
                    return true;
                }

                if (string.Equals(opType, "PowerPlan", StringComparison.OrdinalIgnoreCase))
                {
                    return ApplyPowerPlanOperation(op, out error);
                }

                error = string.Format("Unsupported operation type '{0}'.", opType);
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool RevertSingleOperation(TweakOperation op, OperationBackup backup, out string error)
        {
            error = string.Empty;
            string opType = op.Type.Trim();

            try
            {
                if (string.Equals(opType, "Registry", StringComparison.OrdinalIgnoreCase))
                {
                    string regPath = BaselineManager.NormalizeRegPath(op.Path);
                    string valName = op.ValueName ?? string.Empty;

                    if (backup != null)
                    {
                        if (!backup.Existed)
                        {
                            DeleteRegistryValueIfPresent(op.Hive, regPath, valName);
                            return true;
                        }

                        RegistryValueKind kind = BaselineManager.ParseRegistryValueKind(backup.OriginalKind);
                        object typedValue = BaselineManager.ParseRegistryValue(backup.OriginalValue, kind);
                        using (RegistryKey baseKey = BaselineManager.OpenNativeBaseKey(op.Hive))
                        using (RegistryKey sub = baseKey.CreateSubKey(regPath, RegistryKeyPermissionCheck.ReadWriteSubTree))
                        {
                            if (sub == null)
                            {
                                error = string.Format("Could not open registry key '{0}\\{1}'.", op.Hive, regPath);
                                return false;
                            }
                            sub.SetValue(valName, typedValue, kind);
                        }
                        return true;
                    }

                    if (op.AbsentOnDefault)
                    {
                        DeleteRegistryValueIfPresent(op.Hive, regPath, valName);
                        return true;
                    }

                    if (op.DefaultValue != null)
                    {
                        RegistryValueKind kind = BaselineManager.ParseRegistryValueKind(op.ValueType);
                        object typedValue = BaselineManager.ParseRegistryValue(op.DefaultValue, kind);
                        using (RegistryKey baseKey = BaselineManager.OpenNativeBaseKey(op.Hive))
                        using (RegistryKey sub = baseKey.CreateSubKey(regPath, RegistryKeyPermissionCheck.ReadWriteSubTree))
                        {
                            if (sub == null)
                            {
                                error = string.Format("Could not open registry key '{0}\\{1}'.", op.Hive, regPath);
                                return false;
                            }
                            sub.SetValue(valName, typedValue, kind);
                        }
                    }
                    return true;
                }

                if (string.Equals(opType, "Service", StringComparison.OrdinalIgnoreCase))
                {
                    string targetStart;
                    if (backup != null)
                    {
                        if (!backup.Existed || string.IsNullOrWhiteSpace(backup.OriginalValue))
                        {
                            return true;
                        }
                        targetStart = BaselineManager.NormalizeServiceStartType(backup.OriginalValue);
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(op.DefaultStartType))
                        {
                            return true;
                        }
                        targetStart = BaselineManager.NormalizeServiceStartType(op.DefaultStartType);
                    }

                    return ConfigureAndTransitionService(op.ServiceName, targetStart, out error);
                }

                if (string.Equals(opType, "ScheduledTask", StringComparison.OrdinalIgnoreCase))
                {
                    string fullName = BaselineManager.BuildTaskFullName(op.TaskPath, op.TaskName);
                    bool targetEnabled;

                    if (backup != null)
                    {
                        if (!backup.Existed)
                        {
                            return true;
                        }
                        targetEnabled = string.Equals(backup.OriginalValue, "Enabled", StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        targetEnabled = !op.ApplyTaskEnabled;
                    }

                    string flag = targetEnabled ? "/ENABLE" : "/DISABLE";
                    return RunSchtasksChange(fullName, flag, out error);
                }

                if (string.Equals(opType, "BoundedCli", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(op.CliArgsRevert))
                    {
                        return true;
                    }

                    string exePath = ResolveAllowedCliExecutable(op.CliCommand);
                    if (string.IsNullOrEmpty(exePath))
                    {
                        error = string.Format("CLI command '{0}' is not allowed or not found.", op.CliCommand);
                        return false;
                    }

                    int exitCode;
                    string stdout;
                    string stderr;
                    if (!BaselineManager.RunHiddenProcess(exePath, op.CliArgsRevert, 60000, out exitCode, out stdout, out stderr))
                    {
                        error = string.Format("Failed to execute {0}: {1}", op.CliCommand, stderr);
                        return false;
                    }

                    if (exitCode != 0)
                    {
                        error = string.Format("{0} revert exited with code {1}: {2} {3}",
                            op.CliCommand,
                            exitCode,
                            stdout,
                            stderr).Trim();
                        return false;
                    }
                    return true;
                }

                if (string.Equals(opType, "PowerPlan", StringComparison.OrdinalIgnoreCase))
                {
                    return RevertPowerPlanOperation(op, out error);
                }

                error = string.Format("Unsupported operation type '{0}'.", opType);
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static OperationBackup FindBackupEntry(BaselineSnapshot snapshot, TweakOperation op)
        {
            if (snapshot == null || snapshot.Entries == null || op == null)
            {
                return null;
            }

            string key = BaselineManager.GetOperationKey(op);
            if (string.IsNullOrEmpty(key))
            {
                return null;
            }

            OperationBackup backup;
            if (snapshot.Entries.TryGetValue(key, out backup))
            {
                return backup;
            }

            return null;
        }

        private static void DeleteRegistryValueIfPresent(string hive, string regPath, string valName)
        {
            using (RegistryKey baseKey = BaselineManager.OpenNativeBaseKey(hive))
            using (RegistryKey sub = baseKey.OpenSubKey(regPath, true))
            {
                if (sub != null)
                {
                    sub.DeleteValue(valName ?? string.Empty, false);
                }
            }
        }

        private static bool ConfigureAndTransitionService(string serviceName, string targetStart, out string error)
        {
            error = string.Empty;
            string scExe = Path.Combine(Environment.SystemDirectory, "sc.exe");
            string args = string.Format("config \"{0}\" start= {1}", serviceName.Trim(), targetStart);

            int exitCode;
            string stdout;
            string stderr;
            if (!BaselineManager.RunHiddenProcess(scExe, args, 15000, out exitCode, out stdout, out stderr))
            {
                error = string.Format("Failed to invoke sc.exe: {0}", stderr);
                return false;
            }

            if (exitCode != 0)
            {
                error = string.Format("sc.exe config failed (exit {0}): {1} {2}", exitCode, stdout, stderr).Trim();
                return false;
            }

            try
            {
                using (ServiceController sc = new ServiceController(serviceName.Trim()))
                {
                    ServiceControllerStatus status = sc.Status;
                    if (string.Equals(targetStart, "disabled", StringComparison.OrdinalIgnoreCase))
                    {
                        if (status != ServiceControllerStatus.Stopped &&
                            status != ServiceControllerStatus.StopPending)
                        {
                            if (sc.CanStop)
                            {
                                sc.Stop();
                                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                            }
                        }
                    }
                    else if (string.Equals(targetStart, "auto", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(targetStart, "delayed-auto", StringComparison.OrdinalIgnoreCase))
                    {
                        if (status == ServiceControllerStatus.Stopped)
                        {
                            sc.Start();
                            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                        }
                    }
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (Win32Exception)
            {
            }
            catch (System.ServiceProcess.TimeoutException)
            {
            }

            return true;
        }

        private static bool RunSchtasksChange(string fullTaskName, string flag, out string error)
        {
            error = string.Empty;
            string schtasksExe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            string args = string.Format("/Change /TN \"{0}\" {1}", fullTaskName, flag);

            int exitCode;
            string stdout;
            string stderr;
            if (!BaselineManager.RunHiddenProcess(schtasksExe, args, 15000, out exitCode, out stdout, out stderr))
            {
                error = string.Format("Failed to invoke schtasks.exe: {0}", stderr);
                return false;
            }

            if (exitCode != 0)
            {
                error = string.Format("schtasks.exe failed (exit {0}): {1} {2}", exitCode, stdout, stderr).Trim();
                return false;
            }

            return true;
        }

        private static bool ResolveBoundedCliCheck(TweakOperation op, out string exePath, out string args)
        {
            exePath = string.Empty;
            args = string.Empty;

            if (op == null)
            {
                return false;
            }

            string rawCheck = (op.CliCheckCommand ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(rawCheck))
            {
                int spaceIdx = rawCheck.IndexOf(' ');
                if (spaceIdx > 0)
                {
                    string cmdToken = rawCheck.Substring(0, spaceIdx).Trim();
                    exePath = ResolveAllowedCliExecutable(cmdToken);
                    args = rawCheck.Substring(spaceIdx + 1).Trim();
                    return !string.IsNullOrEmpty(exePath);
                }

                exePath = ResolveAllowedCliExecutable(rawCheck);
                if (string.IsNullOrEmpty(exePath))
                {
                    return false;
                }

                string applyArgs = (op.CliArgsApply ?? string.Empty).Trim();
                if (string.Equals(rawCheck, "fsutil", StringComparison.OrdinalIgnoreCase))
                {
                    string[] tokens = applyArgs.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Length >= 3 &&
                        string.Equals(tokens[0], "behavior", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(tokens[1], "set", StringComparison.OrdinalIgnoreCase))
                    {
                        args = "behavior query " + tokens[2];
                        return true;
                    }
                }
                else if (string.Equals(rawCheck, "powercfg", StringComparison.OrdinalIgnoreCase))
                {
                    if (applyArgs.IndexOf("hibernate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        applyArgs.IndexOf("/h", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        args = "/availablesleepstates";
                        return true;
                    }
                    args = "/getactivescheme";
                    return true;
                }
                else if (string.Equals(rawCheck, "dism", StringComparison.OrdinalIgnoreCase))
                {
                    args = applyArgs;
                    return !string.IsNullOrEmpty(args);
                }
            }

            return false;
        }

        private static string ResolveAllowedCliExecutable(string cliCommand)
        {
            if (string.IsNullOrWhiteSpace(cliCommand))
            {
                return string.Empty;
            }

            string cmd = cliCommand.Trim().ToLowerInvariant();
            if (cmd == "fsutil" || cmd == "fsutil.exe")
            {
                return Path.Combine(Environment.SystemDirectory, "fsutil.exe");
            }
            if (cmd == "dism" || cmd == "dism.exe")
            {
                return Path.Combine(Environment.SystemDirectory, "dism.exe");
            }
            if (cmd == "powercfg" || cmd == "powercfg.exe")
            {
                return Path.Combine(Environment.SystemDirectory, "powercfg.exe");
            }
            return string.Empty;
        }

        private static void CheckPowerPlanOperation(
            TweakOperation op,
            out bool matchedApply,
            out bool unsupported,
            out string detail)
        {
            matchedApply = false;
            unsupported = false;

            if (string.IsNullOrWhiteSpace(op.PowerSubGroup) && !string.IsNullOrWhiteSpace(op.ApplyValue))
            {
                string activeGuid = BaselineManager.GetActivePowerSchemeGuid();
                matchedApply = string.Equals(activeGuid, op.ApplyValue.Trim(), StringComparison.OrdinalIgnoreCase);
                detail = string.Format("PowerScheme={0}", activeGuid);
                return;
            }

            if (string.IsNullOrWhiteSpace(op.PowerSubGroup) || string.IsNullOrWhiteSpace(op.PowerSetting))
            {
                unsupported = true;
                detail = "PowerPlan setting identifiers missing.";
                return;
            }

            string powerCfg = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
            string args = string.Format("/query SCHEME_CURRENT {0} {1}", op.PowerSubGroup.Trim(), op.PowerSetting.Trim());
            int exitCode;
            string stdout;
            string stderr;
            if (!BaselineManager.RunHiddenProcess(powerCfg, args, 10000, out exitCode, out stdout, out stderr) || exitCode != 0)
            {
                unsupported = true;
                detail = string.Format("PowerSetting {0} unavailable", op.PowerSetting);
                return;
            }

            Match acMatch = PowerAcRegex.Match(stdout ?? string.Empty);
            Match dcMatch = PowerDcRegex.Match(stdout ?? string.Empty);
            int? curAc = acMatch.Success ? (int?)Convert.ToInt32(acMatch.Groups[1].Value, 16) : null;
            int? curDc = dcMatch.Success ? (int?)Convert.ToInt32(dcMatch.Groups[1].Value, 16) : null;

            bool acOk = !op.PowerAcValue.HasValue || (curAc.HasValue && curAc.Value == op.PowerAcValue.Value);
            bool dcOk = !op.PowerDcValue.HasValue || (curDc.HasValue && curDc.Value == op.PowerDcValue.Value);
            matchedApply = acOk && dcOk;
            detail = string.Format("Power:{0} AC={1} DC={2}",
                op.PowerSetting,
                curAc.HasValue ? curAc.Value.ToString(CultureInfo.InvariantCulture) : "?",
                curDc.HasValue ? curDc.Value.ToString(CultureInfo.InvariantCulture) : "?");
        }

        private static bool ApplyPowerPlanOperation(TweakOperation op, out string error)
        {
            error = string.Empty;
            string powerCfg = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
            int exitCode;
            string stdout;
            string stderr;

            if (string.IsNullOrWhiteSpace(op.PowerSubGroup) && !string.IsNullOrWhiteSpace(op.ApplyValue))
            {
                if (!BaselineManager.RunHiddenProcess(powerCfg, "/setactive " + op.ApplyValue.Trim(), 10000, out exitCode, out stdout, out stderr) ||
                    exitCode != 0)
                {
                    error = string.Format("powercfg /setactive failed: {0} {1}", stdout, stderr).Trim();
                    return false;
                }
                return true;
            }

            if (op.PowerAcValue.HasValue)
            {
                string acArgs = string.Format("/setacvalueindex SCHEME_CURRENT {0} {1} {2}",
                    op.PowerSubGroup.Trim(),
                    op.PowerSetting.Trim(),
                    op.PowerAcValue.Value);
                if (!BaselineManager.RunHiddenProcess(powerCfg, acArgs, 10000, out exitCode, out stdout, out stderr) ||
                    exitCode != 0)
                {
                    error = string.Format("powercfg /setacvalueindex failed: {0} {1}", stdout, stderr).Trim();
                    return false;
                }
            }

            if (op.PowerDcValue.HasValue)
            {
                string dcArgs = string.Format("/setdcvalueindex SCHEME_CURRENT {0} {1} {2}",
                    op.PowerSubGroup.Trim(),
                    op.PowerSetting.Trim(),
                    op.PowerDcValue.Value);
                if (!BaselineManager.RunHiddenProcess(powerCfg, dcArgs, 10000, out exitCode, out stdout, out stderr) ||
                    exitCode != 0)
                {
                    error = string.Format("powercfg /setdcvalueindex failed: {0} {1}", stdout, stderr).Trim();
                    return false;
                }
            }

            BaselineManager.RunHiddenProcess(powerCfg, "/setactive SCHEME_CURRENT", 10000, out exitCode, out stdout, out stderr);
            return true;
        }

        private static bool RevertPowerPlanOperation(TweakOperation op, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(op.PowerSubGroup) && !string.IsNullOrWhiteSpace(op.DefaultValue))
            {
                string powerCfg = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
                int exitCode;
                string stdout;
                string stderr;
                if (!BaselineManager.RunHiddenProcess(powerCfg, "/setactive " + op.DefaultValue.Trim(), 10000, out exitCode, out stdout, out stderr) ||
                    exitCode != 0)
                {
                    error = string.Format("powercfg /setactive failed: {0} {1}", stdout, stderr).Trim();
                    return false;
                }
                return true;
            }

            if (!string.IsNullOrWhiteSpace(op.DefaultValue) &&
                !string.IsNullOrWhiteSpace(op.PowerSubGroup) &&
                !string.IsNullOrWhiteSpace(op.PowerSetting))
            {
                long defaultNum;
                if (BaselineManager.TryParseNumericValue(op.DefaultValue, out defaultNum))
                {
                    string powerCfg = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
                    int exitCode;
                    string stdout;
                    string stderr;
                    string acArgs = string.Format("/setacvalueindex SCHEME_CURRENT {0} {1} {2}",
                        op.PowerSubGroup.Trim(), op.PowerSetting.Trim(), defaultNum);
                    string dcArgs = string.Format("/setdcvalueindex SCHEME_CURRENT {0} {1} {2}",
                        op.PowerSubGroup.Trim(), op.PowerSetting.Trim(), defaultNum);
                    BaselineManager.RunHiddenProcess(powerCfg, acArgs, 10000, out exitCode, out stdout, out stderr);
                    BaselineManager.RunHiddenProcess(powerCfg, dcArgs, 10000, out exitCode, out stdout, out stderr);
                    BaselineManager.RunHiddenProcess(powerCfg, "/setactive SCHEME_CURRENT", 10000, out exitCode, out stdout, out stderr);
                }
            }
            return true;
        }

        private static bool RegistryValuesEqual(string liveRaw, string liveKind, string expectedRaw, string expectedType)
        {
            RegistryValueKind kind = BaselineManager.ParseRegistryValueKind(
                !string.IsNullOrWhiteSpace(expectedType) ? expectedType : liveKind);

            if (kind == RegistryValueKind.DWord)
            {
                long a;
                long b;
                if (BaselineManager.TryParseNumericValue(liveRaw, out a) &&
                    BaselineManager.TryParseNumericValue(expectedRaw, out b))
                {
                    return unchecked((int)a) == unchecked((int)b);
                }
                return false;
            }

            if (kind == RegistryValueKind.QWord)
            {
                long a;
                long b;
                if (BaselineManager.TryParseNumericValue(liveRaw, out a) &&
                    BaselineManager.TryParseNumericValue(expectedRaw, out b))
                {
                    return a == b;
                }
                return false;
            }

            if (kind == RegistryValueKind.Binary)
            {
                byte[] aBytes = BaselineManager.ParseHexBytes(liveRaw);
                byte[] bBytes = BaselineManager.ParseHexBytes(expectedRaw);
                if (aBytes.Length != bBytes.Length)
                {
                    return false;
                }
                for (int i = 0; i < aBytes.Length; i++)
                {
                    if (aBytes[i] != bBytes[i])
                    {
                        return false;
                    }
                }
                return true;
            }

            return string.Equals(
                (liveRaw ?? string.Empty).Trim(),
                (expectedRaw ?? string.Empty).Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        private static TweakCatalog WrapSingleTweak(TweakDefinition tweak)
        {
            TweakCatalog catalog = new TweakCatalog();
            catalog.SchemaVersion = 1;
            catalog.Tweaks.Add(tweak);
            return catalog;
        }

        private static void CopyFileShared(string sourcePath, string destPath)
        {
            using (FileStream inStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (FileStream outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[8192];
                int read;
                while ((read = inStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    outStream.Write(buffer, 0, read);
                }
            }
        }

        private string BuildDriftReport(TweakCatalog catalog)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("WinTune Drift Report");
            sb.AppendLine("Generated UTC: " + DateTime.UtcNow.ToString("o"));
            sb.AppendLine(new string('=', 72));

            if (catalog == null || catalog.Tweaks == null || catalog.Tweaks.Count == 0)
            {
                sb.AppendLine("No tweak catalog supplied.");
                return sb.ToString();
            }

            List<TweakStatusResult> statuses = CheckAll(catalog);
            Dictionary<string, TweakDefinition> defsById = new Dictionary<string, TweakDefinition>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < catalog.Tweaks.Count; i++)
            {
                TweakDefinition def = catalog.Tweaks[i];
                if (def != null && !string.IsNullOrEmpty(def.Id) && !defsById.ContainsKey(def.Id))
                {
                    defsById[def.Id] = def;
                }
            }

            for (int i = 0; i < statuses.Count; i++)
            {
                TweakStatusResult st = statuses[i];
                TweakDefinition def;
                defsById.TryGetValue(st.TweakId ?? string.Empty, out def);
                string name = def != null ? def.Name : string.Empty;
                int tier = def != null ? def.Tier : 0;

                sb.AppendLine(string.Format("[{0,-11}] Tier {1} | {2} ({3}) | {4}",
                    st.State,
                    tier,
                    st.TweakId,
                    name,
                    st.Details));
            }

            return sb.ToString();
        }

        private static string BuildSystemSummary()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("WinTune System Summary");
            sb.AppendLine("Generated UTC: " + DateTime.UtcNow.ToString("o"));
            sb.AppendLine("Machine Name : " + Environment.MachineName);
            sb.AppendLine("OS Version   : " + Environment.OSVersion.VersionString);
            sb.AppendLine("64-Bit OS    : " + Environment.Is64BitOperatingSystem);
            sb.AppendLine("CPU Count    : " + Environment.ProcessorCount);

            try
            {
                using (RegistryKey baseKey = BaselineManager.OpenNativeBaseKey("HKLM"))
                using (RegistryKey cv = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (cv != null)
                    {
                        sb.AppendLine("ProductName  : " + (cv.GetValue("ProductName") ?? string.Empty));
                        sb.AppendLine("EditionID    : " + (cv.GetValue("EditionID") ?? string.Empty));
                        sb.AppendLine("CurrentBuild : " + (cv.GetValue("CurrentBuild") ?? string.Empty));
                        sb.AppendLine("UBR          : " + (cv.GetValue("UBR") ?? string.Empty));
                        sb.AppendLine("DisplayVer   : " + (cv.GetValue("DisplayVersion") ?? string.Empty));
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("Registry OS Info Error: " + ex.Message);
            }

            sb.AppendLine("Active Power : " + BaselineManager.GetActivePowerSchemeGuid());
            return sb.ToString();
        }

        private static void ReportLog(Action<string> log, string message)
        {
            if (log != null)
            {
                log(message);
            }
        }
    }
}
