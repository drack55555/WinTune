using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows;

namespace WinTune
{
    internal static class Program
    {
        private const string GuiMutexName = @"Global\WinTune.UI.v1";
        private const string TrayMutexName = @"Global\WinTune.Tray.v1";
        private const int ATTACH_PARENT_PROCESS = -1;
        private const int SW_RESTORE = 9;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [STAThread]
        private static int Main(string[] args)
        {
            string mode = ParseMode(args);

            if (string.Equals(mode, "--tray", StringComparison.OrdinalIgnoreCase))
            {
                return RunTrayMode();
            }

            if (string.Equals(mode, "--check", StringComparison.OrdinalIgnoreCase))
            {
                AttachConsole(ATTACH_PARENT_PROCESS);
                return RunCheckMode();
            }

            if (string.Equals(mode, "--apply-baseline", StringComparison.OrdinalIgnoreCase))
            {
                AttachConsole(ATTACH_PARENT_PROCESS);
                return RunApplyBaselineMode();
            }

            if (string.Equals(mode, "--restore-all", StringComparison.OrdinalIgnoreCase))
            {
                AttachConsole(ATTACH_PARENT_PROCESS);
                return RunRestoreAllMode();
            }

            return RunGuiMode(args);
        }

        private static string ParseMode(string[] args)
        {
            if (args == null || args.Length == 0)
            {
                return string.Empty;
            }

            for (int i = 0; i < args.Length; i++)
            {
                string arg = (args[i] ?? string.Empty).Trim();
                if (string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "--apply-baseline", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "--check", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "--restore-all", StringComparison.OrdinalIgnoreCase))
                {
                    return arg;
                }
            }

            return string.Empty;
        }

        private static int RunTrayMode()
        {
            Mutex trayMutex = null;
            bool createdNew = false;

            if (!TryAcquireMutex(TrayMutexName, @"Local\WinTune.Tray.v1", out trayMutex, out createdNew))
            {
                return 0;
            }

            try
            {
                System.Windows.Forms.Application.EnableVisualStyles();
                System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
                GameModeWatcher.RunStandaloneTray();
                return 0;
            }
            catch (Exception ex)
            {
                AuditLogger.Log("TrayMain", "WinTune", "Error", ex.Message);
                return 1;
            }
            finally
            {
                ReleaseAndCloseMutex(trayMutex, createdNew);
            }
        }

        private static int RunCheckMode()
        {
            try
            {
                string catalogPath = ResolveCatalogPath();
                if (string.IsNullOrEmpty(catalogPath))
                {
                    Console.Error.WriteLine("Error: catalog.json not found.");
                    return 1;
                }

                TweakEngine engine = new TweakEngine();
                TweakCatalog catalog = engine.LoadCatalog(catalogPath);
                List<TweakStatusResult> statuses = engine.CheckAll(catalog);

                Dictionary<string, TweakDefinition> defsById = new Dictionary<string, TweakDefinition>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < catalog.Tweaks.Count; i++)
                {
                    TweakDefinition def = catalog.Tweaks[i];
                    if (def != null && !string.IsNullOrEmpty(def.Id) && !defsById.ContainsKey(def.Id))
                    {
                        defsById[def.Id] = def;
                    }
                }

                Console.WriteLine("WinTune System Check ({0} tweaks)", statuses.Count);
                Console.WriteLine(new string('-', 96));
                Console.WriteLine("{0,-30} {1,-6} {2,-12} {3}", "ID", "Tier", "Status", "Name");
                Console.WriteLine(new string('-', 96));

                int applied = 0;
                int stock = 0;
                int partial = 0;
                for (int i = 0; i < statuses.Count; i++)
                {
                    TweakStatusResult st = statuses[i];
                    TweakDefinition def;
                    defsById.TryGetValue(st.TweakId ?? string.Empty, out def);
                    int tier = def != null ? def.Tier : 0;
                    string name = def != null ? def.Name : string.Empty;

                    if (st.State == TweakState.Applied) applied++;
                    else if (st.State == TweakState.Stock) stock++;
                    else if (st.State == TweakState.Partial) partial++;

                    Console.WriteLine("{0,-30} T{1,-5} {2,-12} {3}", st.TweakId, tier, st.State, name);
                }

                Console.WriteLine(new string('-', 96));
                Console.WriteLine("Summary: Applied={0}, Stock={1}, Partial={2}, Total={3}",
                    applied, stock, partial, statuses.Count);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Check failed: " + ex.Message);
                return 1;
            }
        }

        private static int RunApplyBaselineMode()
        {
            if (!IsAdministrator())
            {
                Console.Error.WriteLine("Error: --apply-baseline requires Administrator privileges.");
                return 1;
            }

            try
            {
                string catalogPath = ResolveCatalogPath();
                if (string.IsNullOrEmpty(catalogPath))
                {
                    Console.Error.WriteLine("Error: catalog.json not found.");
                    return 1;
                }

                TweakEngine engine = new TweakEngine();
                TweakCatalog catalog = engine.LoadCatalog(catalogPath);
                BaselineManager baseline = new BaselineManager();

                Console.WriteLine("Ensuring baseline snapshot and System Restore point...");
                BaselineSnapshot snap = baseline.EnsureBaselineAndRestorePoint(catalog, delegate(string msg)
                {
                    Console.WriteLine("  " + msg);
                });

                Console.WriteLine("Baseline ready ({0} entries).", snap != null && snap.Entries != null ? snap.Entries.Count : 0);
                Console.WriteLine("Applying Safe Tier 1 baseline tweaks...");

                int count = engine.ApplyTier1Baseline(catalog, baseline, delegate(string msg)
                {
                    Console.WriteLine("  " + msg);
                });

                Console.WriteLine("Tier 1 baseline complete. Newly applied tweaks: {0}.", count);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Apply baseline failed: " + ex.Message);
                return 1;
            }
        }

        private static int RunRestoreAllMode()
        {
            if (!IsAdministrator())
            {
                Console.Error.WriteLine("Error: --restore-all requires Administrator privileges.");
                return 1;
            }

            try
            {
                string catalogPath = ResolveCatalogPath();
                if (string.IsNullOrEmpty(catalogPath))
                {
                    Console.Error.WriteLine("Error: catalog.json not found.");
                    return 1;
                }

                TweakEngine engine = new TweakEngine();
                TweakCatalog catalog = engine.LoadCatalog(catalogPath);
                BaselineManager baseline = new BaselineManager();

                Console.WriteLine("Restoring all WinTune tweaks to baseline...");
                int count = engine.RestoreAllToBaseline(catalog, baseline, delegate(string msg)
                {
                    Console.WriteLine("  " + msg);
                });

                Console.WriteLine("Restore complete. Reverted tweaks: {0}.", count);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Restore failed: " + ex.Message);
                return 1;
            }
        }

        private static int RunGuiMode(string[] args)
        {
            if (!IsAdministrator())
            {
                if (RelaunchAsAdministrator(args))
                {
                    return 0;
                }

                MessageBox.Show(
                    "WinTune requires Administrator privileges to inspect and apply Windows optimizations.",
                    "WinTune — Administrator Required",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return 1;
            }

            Mutex uiMutex = null;
            bool createdNew = false;
            if (!TryAcquireMutex(GuiMutexName, @"Local\WinTune.UI.v1", out uiMutex, out createdNew))
            {
                ActivateExistingGuiWindow();
                return 0;
            }

            try
            {
                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                MainWindow window = new MainWindow();
                app.MainWindow = window;
                app.Run(window);
                return 0;
            }
            catch (Exception ex)
            {
                AuditLogger.Log("GuiMain", "WinTune", "Error", ex.Message);
                MessageBox.Show(
                    "WinTune encountered a fatal error: " + ex.Message,
                    "WinTune Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return 1;
            }
            finally
            {
                ReleaseAndCloseMutex(uiMutex, createdNew);
            }
        }

        internal static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool RelaunchAsAdministrator(string[] args)
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exePath;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                if (args != null && args.Length > 0)
                {
                    List<string> quoted = new List<string>();
                    for (int i = 0; i < args.Length; i++)
                    {
                        quoted.Add("\"" + (args[i] ?? string.Empty).Replace("\"", "\\\"") + "\"");
                    }
                    psi.Arguments = string.Join(" ", quoted.ToArray());
                }

                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryAcquireMutex(string primaryName, string fallbackName, out Mutex mutex, out bool createdNew)
        {
            mutex = null;
            createdNew = false;

            try
            {
                mutex = new Mutex(true, primaryName, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                mutex = new Mutex(true, fallbackName, out createdNew);
            }
            catch (AbandonedMutexException)
            {
                createdNew = true;
            }

            if (!createdNew)
            {
                if (mutex != null)
                {
                    mutex.Close();
                    mutex = null;
                }
                return false;
            }

            return true;
        }

        private static void ReleaseAndCloseMutex(Mutex mutex, bool createdNew)
        {
            if (mutex == null)
            {
                return;
            }

            if (createdNew)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                }
            }

            try
            {
                mutex.Close();
            }
            catch
            {
            }
        }

        private static void ActivateExistingGuiWindow()
        {
            try
            {
                int currentPid = Process.GetCurrentProcess().Id;
                Process[] procs = Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName);
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        if (p.Id != currentPid && p.MainWindowHandle != IntPtr.Zero)
                        {
                            ShowWindow(p.MainWindowHandle, SW_RESTORE);
                            SetForegroundWindow(p.MainWindowHandle);
                            break;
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
        }

        internal static string ResolveCatalogPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new string[]
            {
                Path.Combine(baseDir, "catalog.json"),
                Path.Combine(Directory.GetCurrentDirectory(), "catalog.json"),
                Path.GetFullPath(Path.Combine(baseDir, "..\\catalog.json"))
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    return candidates[i];
                }
            }

            return string.Empty;
        }
    }
}
