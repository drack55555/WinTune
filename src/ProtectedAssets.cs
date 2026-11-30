using System;
using System.Collections.Generic;

namespace WinTune
{
    public static class ProtectedAssets
    {
        private static readonly HashSet<string> ProtectedServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "WinDefend",
            "WdNisSvc",
            "Sense",
            "MDCoreSvc",
            "SecurityHealthService",
            "mpssvc",
            "SysMain",
            "NVDisplay.ContainerLocalSystem",
            "WlanSvc",
            "Audiosrv",
            "AudioEndpointBuilder",
            "vgc",
            "vgk",
            "AsRogAuraService",
            "AsusOptimization",
            "ATKGFNEXSrv",
            "Dhcp",
            "Dnscache",
            "RpcSs",
            "DcomLaunch",
            "wuauserv",
            "BITS",
            "CryptSvc",
            "BFE",
            "EventLog"
        };

        private static readonly string[] ProtectedRegistryNames = new string[]
        {
            "PagingFiles",
            "MemoryCompression",
            "FeatureSettingsOverride",
            "FeatureSettingsOverrideMask",
            "MitigationOptions",
            "DisableExceptionChainValidation",
            "PromptOnSecureDesktop",
            "VerifiedAndReputablePolicyState",
            "DisableRealtimeMonitoring",
            "TamperProtection",
            "SpyNetReporting",
            "SubmitSamplesConsent",
            "__COMPAT_LAYER",
            "FSOGameBar"
        };

        private static readonly HashSet<string> AllowedCliCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fsutil",
            "dism",
            "powercfg"
        };

        private static readonly string[] ForbiddenCliTokens = new string[]
        {
            "Disable-PnpDevice",
            "bcdedit",
            "useplatformclock",
            "disabledynamictick",
            "DISABLEDXMAXIMIZEDWINDOWEDMODE"
        };

        private static readonly string[] ProtectedAppxPackages = new string[]
        {
            "Microsoft.WindowsStore",
            "Microsoft.StorePurchaseApp",
            "Microsoft.DesktopAppInstaller",
            "Microsoft.WindowsTerminal",
            "Microsoft.SecHealthUI",
            "NVIDIACorp.NVIDIAControlPanel",
            "AppUp.IntelGraphicsExperience",
            "Microsoft.XboxIdentityProvider",
            "Microsoft.Xbox.TCUI",
            "Microsoft.XboxGamingOverlay",
            "Microsoft.XboxGameOverlay",
            "5319275A.WhatsAppDesktop",
            "Microsoft.VisualStudioCode",
            "Microsoft.Windows.ShellExperienceHost",
            "Microsoft.Windows.StartMenuExperienceHost",
            "Microsoft.VCLibs",
            "Microsoft.UI.Xaml",
            "Microsoft.NET.Native",
            "Microsoft.WindowsAppRuntime",
            "Microsoft.ScreenSketch",
            "Microsoft.WindowsCalculator"
        };

        public static bool IsOperationAllowed(TweakOperation op, out string reason)
        {
            if (op == null)
            {
                reason = "Operation cannot be null.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(op.Type))
            {
                reason = "Operation type is required.";
                return false;
            }

            string opType = op.Type.Trim();

            if (string.Equals(opType, "Service", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(op.ServiceName))
                {
                    reason = "ServiceName is required for Service operations.";
                    return false;
                }

                string svc = op.ServiceName.Trim();
                if (ProtectedServices.Contains(svc))
                {
                    reason = string.Format("Service '{0}' is protected and cannot be modified.", svc);
                    return false;
                }

                reason = string.Empty;
                return true;
            }

            if (string.Equals(opType, "Registry", StringComparison.OrdinalIgnoreCase))
            {
                string regPath = op.Path ?? string.Empty;
                string valName = op.ValueName ?? string.Empty;
                string applyVal = op.ApplyValue ?? string.Empty;

                if (ContainsProtectedServiceRegistryPath(regPath))
                {
                    reason = string.Format("Registry path '{0}' targets a protected service.", regPath);
                    return false;
                }

                for (int i = 0; i < ProtectedRegistryNames.Length; i++)
                {
                    string protectedName = ProtectedRegistryNames[i];
                    if (string.Equals(valName.Trim(), protectedName, StringComparison.OrdinalIgnoreCase) ||
                        ContainsIgnoreCase(valName, protectedName) ||
                        ContainsIgnoreCase(regPath, protectedName))
                    {
                        reason = string.Format("Registry target '{0}' ('{1}') is protected.", regPath, valName);
                        return false;
                    }
                }

                if (ContainsIgnoreCase(regPath, "AppCompatFlags\\Layers") ||
                    ContainsIgnoreCase(applyVal, "FSOGameBar") ||
                    ContainsIgnoreCase(applyVal, "DISABLEDXMAXIMIZEDWINDOWEDMODE"))
                {
                    reason = "Fullscreen optimizations and compatibility layer overrides are protected.";
                    return false;
                }

                reason = string.Empty;
                return true;
            }

            if (string.Equals(opType, "BoundedCli", StringComparison.OrdinalIgnoreCase))
            {
                string cmd = (op.CliCommand ?? string.Empty).Trim();
                if (!AllowedCliCommands.Contains(cmd))
                {
                    reason = string.Format("CLI command '{0}' is not in the strict allowlist (fsutil, dism, powercfg).", cmd);
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(op.CliCheckCommand))
                {
                    string checkTrimmed = op.CliCheckCommand.Trim();
                    int spaceIdx = checkTrimmed.IndexOf(' ');
                    string checkCmd = spaceIdx > 0 ? checkTrimmed.Substring(0, spaceIdx).Trim() : checkTrimmed;
                    if (!AllowedCliCommands.Contains(checkCmd))
                    {
                        reason = string.Format("CLI check command '{0}' is not in the strict allowlist (fsutil, dism, powercfg).", checkCmd);
                        return false;
                    }
                    if (HasForbiddenCliArgs(checkTrimmed, out reason))
                    {
                        return false;
                    }
                }

                if (HasForbiddenCliArgs(op.CliArgsApply, out reason) ||
                    HasForbiddenCliArgs(op.CliArgsRevert, out reason))
                {
                    return false;
                }

                reason = string.Empty;
                return true;
            }

            if (string.Equals(opType, "ScheduledTask", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(opType, "PowerPlan", StringComparison.OrdinalIgnoreCase))
            {
                reason = string.Empty;
                return true;
            }

            reason = string.Format("Unsupported operation type '{0}'.", opType);
            return false;
        }

        public static bool IsAppxProtected(string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName))
            {
                return false;
            }

            string trimmed = packageName.Trim();
            for (int i = 0; i < ProtectedAppxPackages.Length; i++)
            {
                string protectedPkg = ProtectedAppxPackages[i];
                if (string.Equals(trimmed, protectedPkg, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (trimmed.StartsWith(protectedPkg + ".", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith(protectedPkg + "_", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsProtectedServiceRegistryPath(string regPath)
        {
            if (string.IsNullOrWhiteSpace(regPath))
            {
                return false;
            }

            string normalized = regPath.Replace('/', '\\');
            string marker = "\\Services\\";
            int idx = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                if (normalized.StartsWith("Services\\", StringComparison.OrdinalIgnoreCase))
                {
                    idx = 0;
                    marker = "Services\\";
                }
                else
                {
                    return false;
                }
            }

            int start = idx + marker.Length;
            if (start >= normalized.Length)
            {
                return false;
            }

            int nextSlash = normalized.IndexOf('\\', start);
            string serviceSegment = nextSlash < 0
                ? normalized.Substring(start)
                : normalized.Substring(start, nextSlash - start);

            return ProtectedServices.Contains(serviceSegment.Trim());
        }

        private static bool HasForbiddenCliArgs(string args, out string reason)
        {
            if (string.IsNullOrEmpty(args))
            {
                reason = string.Empty;
                return false;
            }

            for (int i = 0; i < ForbiddenCliTokens.Length; i++)
            {
                if (ContainsIgnoreCase(args, ForbiddenCliTokens[i]))
                {
                    reason = string.Format("CLI arguments contain forbidden token '{0}'.", ForbiddenCliTokens[i]);
                    return true;
                }
            }

            if (ContainsShellMetacharacters(args))
            {
                reason = "CLI arguments contain disallowed shell control characters.";
                return true;
            }

            if (ContainsStandaloneNxToken(args))
            {
                reason = "CLI arguments contain forbidden 'nx' option.";
                return true;
            }

            reason = string.Empty;
            return false;
        }

        private static bool ContainsShellMetacharacters(string text)
        {
            char[] forbidden = new char[] { '&', '|', ';', '>', '<', '`' };
            return text.IndexOfAny(forbidden) >= 0;
        }

        private static bool ContainsStandaloneNxToken(string args)
        {
            string[] parts = args.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string token = parts[i].TrimStart('/', '-');
                if (string.Equals(token, "nx", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsIgnoreCase(string source, string value)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(value))
            {
                return false;
            }
            return source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
