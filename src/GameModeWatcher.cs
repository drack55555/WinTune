using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinTune
{
    /// <summary>
    /// Monitors configured game executables on AC power, automatically switching to the laptop-safe
    /// WinTune Gaming (AC) profile, prioritizing the game process, trimming standby RAM when low,
    /// temporarily pausing SysMain if enabled, and restoring baseline state on exit or Dispose().
    /// </summary>
    public class GameModeWatcher : IDisposable
    {
        private const int PollIntervalMs = 3000;
        private const int StandbyPurgeCooldownMinutes = 15;
        private const long LowAvailableRamThresholdMb = 1800;
        private const long HighStandbyRamThresholdMb = 1200;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private System.Threading.Timer _bgPollTimer;
        private SynchronizationContext _uiContext;
        private NotifyIcon _notifyIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _pauseMenuItem;
        private ToolStripMenuItem _statusMenuItem;
        private Font _boldMenuFont;
        private Icon _trayIcon;
        private IntPtr _trayIconHandle = IntPtr.Zero;
        private bool _sessionEndingHooked = false;

        private readonly object _pollLock = new object();
        private int _isPollingFlag = 0;
        private volatile bool _disposed = false;
        private string _previousPowerPlanGuid = null;
        private string _previousPowerOverlayGuid = null;
        private bool _changedPowerOverlayByUs = false;
        private bool _pausedSysMainByUs = false;
        private string _tempExcludedGameProcess = null;
        private int? _previousDefenderScanCpuLoad = null;
        private int _activeGamePid = 0;
        private DateTime _lastStandbyPurgeUtc = DateTime.MinValue;
        private DateTime _lastConfigWriteUtc = DateTime.MinValue;
        private AppConfig _cachedConfig = null;

        private static readonly string TrayStateFilePath = Path.Combine(AuditLogger.DataDir, "tray-state.json");
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public bool IsGameActive { get; private set; }
        public string ActiveGameName { get; private set; }
        public string LastActionNote { get; private set; }
        public bool IsAutoModePaused { get; private set; }

        public event EventHandler StatusChanged;

        public GameModeWatcher()
        {
            IsGameActive = false;
            ActiveGameName = string.Empty;
            LastActionNote = "Idle (monitoring ready)";
            IsAutoModePaused = false;
        }

        /// <summary>
        /// Standalone entry helper for `--tray` mode with single-instance Mutex protection.
        /// </summary>
        public static void RunStandaloneTray()
        {
            using (GameModeWatcher watcher = new GameModeWatcher())
            {
                watcher.RunTray();
            }
        }

        /// <summary>
        /// Starts background polling on a worker timer without blocking the UI message loop.
        /// </summary>
        public void Start()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException("GameModeWatcher");
            }

            if (_bgPollTimer != null)
            {
                return;
            }

            if (_uiContext == null)
            {
                _uiContext = SynchronizationContext.Current;
            }

            RecoverInterruptedSessionState();
            _bgPollTimer = new System.Threading.Timer(OnBgPollTimerTick, null, 0, PollIntervalMs);
        }

        /// <summary>
        /// Stops polling and restores any active Game Mode changes.
        /// </summary>
        public void Stop()
        {
            if (_bgPollTimer != null)
            {
                try
                {
                    _bgPollTimer.Dispose();
                }
                catch
                {
                }
                _bgPollTimer = null;
            }

            lock (_pollLock)
            {
                if (IsGameActive ||
                    !string.IsNullOrEmpty(_previousPowerPlanGuid) ||
                    _changedPowerOverlayByUs ||
                    _pausedSysMainByUs ||
                    !string.IsNullOrEmpty(_tempExcludedGameProcess) ||
                    _previousDefenderScanCpuLoad.HasValue)
                {
                    DeactivateGameMode("Watcher stopped");
                }
            }
        }

        /// <summary>
        /// Runs the standalone WinForms tray application loop.
        /// </summary>
        public void RunTray()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException("GameModeWatcher");
            }

            InitializeTrayUi();
            _uiContext = SynchronizationContext.Current;

            if (!_sessionEndingHooked)
            {
                SystemEvents.SessionEnding += OnSessionEnding;
                _sessionEndingHooked = true;
            }

            Start();
            AuditLogger.Log("TrayWatcher", "GameModeWatcher", "Started", "Running in system tray mode (3000ms background poll).");

            Application.Run();
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            try
            {
                Stop();
            }
            catch
            {
            }
        }

        public void SetAutoModePaused(bool paused)
        {
            IsAutoModePaused = paused;
            if (paused)
            {
                lock (_pollLock)
                {
                    if (IsGameActive)
                    {
                        DeactivateGameMode("Auto Game Mode paused by user");
                    }
                    else
                    {
                        LastActionNote = "Auto Game Mode paused";
                        RaiseStatusChanged();
                    }
                }
            }
            else
            {
                LastActionNote = "Auto Game Mode active (monitoring)";
                RaiseStatusChanged();
            }

            UpdateTrayUiState();
        }

        private void InitializeTrayUi()
        {
            _trayMenu = new ContextMenuStrip();

            _statusMenuItem = new ToolStripMenuItem("Status: Monitoring");
            _statusMenuItem.Enabled = false;
            _trayMenu.Items.Add(_statusMenuItem);
            _trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem openItem = new ToolStripMenuItem("Open WinTune Control Center");
            _boldMenuFont = new Font(openItem.Font, FontStyle.Bold);
            openItem.Font = _boldMenuFont;
            openItem.Click += delegate(object sender, EventArgs e)
            {
                LaunchWinTuneGui();
            };
            _trayMenu.Items.Add(openItem);
            _trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem gamingItem = new ToolStripMenuItem("Profile: Gaming (AC)");
            gamingItem.Click += delegate(object sender, EventArgs e)
            {
                SwitchProfileFromTray("Gaming");
            };
            _trayMenu.Items.Add(gamingItem);

            ToolStripMenuItem balancedItem = new ToolStripMenuItem("Profile: Balanced");
            balancedItem.Click += delegate(object sender, EventArgs e)
            {
                SwitchProfileFromTray("Balanced");
            };
            _trayMenu.Items.Add(balancedItem);

            ToolStripMenuItem batteryItem = new ToolStripMenuItem("Profile: Battery");
            batteryItem.Click += delegate(object sender, EventArgs e)
            {
                SwitchProfileFromTray("Battery");
            };
            _trayMenu.Items.Add(batteryItem);

            _trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem purgeItem = new ToolStripMenuItem("Purge Standby RAM Now");
            purgeItem.Click += delegate(object sender, EventArgs e)
            {
                string detail;
                bool ok = SystemToolkit.PurgeStandbyList(out detail);
                LastActionNote = detail;
                RaiseStatusChanged();
                ShowTrayBalloon("WinTune Standby Purge", detail, ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
            };
            _trayMenu.Items.Add(purgeItem);

            ToolStripMenuItem defenderItem = new ToolStripMenuItem("Pause/Resume Defender (Windows Security)...");
            defenderItem.Click += delegate(object sender, EventArgs e)
            {
                string detail;
                bool ok = SystemToolkit.OpenDefenderThreatSettings(out detail);
                LastActionNote = detail;
                RaiseStatusChanged();
                if (!ok)
                {
                    ShowTrayBalloon("WinTune Defender Shortcut", detail, ToolTipIcon.Warning);
                }
            };
            _trayMenu.Items.Add(defenderItem);

            _pauseMenuItem = new ToolStripMenuItem("Pause Auto Game Mode");
            _pauseMenuItem.Click += delegate(object sender, EventArgs e)
            {
                SetAutoModePaused(!IsAutoModePaused);
            };
            _trayMenu.Items.Add(_pauseMenuItem);

            _trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += delegate(object sender, EventArgs e)
            {
                Stop();
                if (_notifyIcon != null)
                {
                    _notifyIcon.Visible = false;
                }
                Application.Exit();
            };
            _trayMenu.Items.Add(exitItem);

            _trayIcon = CreateCrispTrayIcon();

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _trayIcon ?? SystemIcons.Application;
            _notifyIcon.Text = "WinTune Game Mode Watcher";
            _notifyIcon.ContextMenuStrip = _trayMenu;
            _notifyIcon.DoubleClick += delegate(object sender, EventArgs e)
            {
                LaunchWinTuneGui();
            };
            _notifyIcon.Visible = true;

            UpdateTrayUiState();
        }

        private Icon CreateCrispTrayIcon()
        {
            try
            {
                using (Bitmap bmp = new Bitmap(32, 32))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);

                    using (SolidBrush bgBrush = new SolidBrush(Color.FromArgb(18, 24, 38)))
                    {
                        g.FillEllipse(bgBrush, 1, 1, 30, 30);
                    }

                    using (Pen ringPen = new Pen(Color.FromArgb(0, 196, 140), 2.5f))
                    {
                        g.DrawEllipse(ringPen, 2, 2, 28, 28);
                    }

                    using (Font font = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (SolidBrush textBrush = new SolidBrush(Color.White))
                    using (StringFormat sf = new StringFormat())
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawString("W", font, textBrush, new RectangleF(0, 1, 32, 31), sf);
                    }

                    _trayIconHandle = bmp.GetHicon();
                    return Icon.FromHandle(_trayIconHandle);
                }
            }
            catch
            {
                return null;
            }
        }

        private void LaunchWinTuneGui()
        {
            try
            {
                string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinTune.exe");
                if (!File.Exists(exePath))
                {
                    exePath = Application.ExecutablePath;
                }

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exePath;
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                ShowTrayBalloon("WinTune", "Could not launch Control Center: " + ex.Message, ToolTipIcon.Error);
            }
        }

        private void SwitchProfileFromTray(string profileName)
        {
            AppConfig cfg = SystemToolkit.LoadConfig();
            string msg;
            bool ok = SystemToolkit.ActivateProfile(profileName, cfg, out msg);
            if (ok)
            {
                SystemToolkit.SaveConfig(cfg);
            }
            LastActionNote = msg;
            RaiseStatusChanged();
            ShowTrayBalloon("WinTune Power Profile", msg, ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }

        private void ShowTrayBalloon(string title, string text, ToolTipIcon icon)
        {
            if (_notifyIcon != null && _notifyIcon.Visible)
            {
                _notifyIcon.ShowBalloonTip(3000, title, text ?? string.Empty, icon);
            }
        }

        private void UpdateTrayUiState()
        {
            SynchronizationContext ctx = _uiContext;
            if (ctx != null && SynchronizationContext.Current != ctx)
            {
                try
                {
                    ctx.Post(delegate(object state) { UpdateTrayUiStateDirect(); }, null);
                    return;
                }
                catch
                {
                }
            }
            UpdateTrayUiStateDirect();
        }

        private void UpdateTrayUiStateDirect()
        {
            if (_disposed)
            {
                return;
            }

            if (_statusMenuItem != null)
            {
                if (IsAutoModePaused)
                {
                    _statusMenuItem.Text = "Status: Auto Mode Paused";
                }
                else if (IsGameActive)
                {
                    _statusMenuItem.Text = string.Format("Status: Gaming ({0})", ActiveGameName);
                }
                else
                {
                    _statusMenuItem.Text = "Status: Monitoring";
                }
            }

            if (_pauseMenuItem != null)
            {
                _pauseMenuItem.Checked = IsAutoModePaused;
                _pauseMenuItem.Text = IsAutoModePaused ? "Resume Auto Game Mode" : "Pause Auto Game Mode";
            }

            if (_notifyIcon != null)
            {
                string tip = IsGameActive
                    ? string.Format("WinTune: Gaming ({0})", ActiveGameName)
                    : (IsAutoModePaused ? "WinTune: Auto Mode Paused" : "WinTune: Monitoring");
                if (tip.Length > 63)
                {
                    tip = tip.Substring(0, 63);
                }
                _notifyIcon.Text = tip;
            }
        }

        private void OnBgPollTimerTick(object state)
        {
            PollOnce();
        }

        private AppConfig GetCachedConfig()
        {
            DateTime mtime = SystemToolkit.GetConfigLastWriteUtc();
            if (_cachedConfig == null || (mtime != DateTime.MinValue && mtime != _lastConfigWriteUtc))
            {
                _cachedConfig = SystemToolkit.LoadConfig();
                _lastConfigWriteUtc = mtime;
            }
            return _cachedConfig;
        }

        private void PollOnce()
        {
            if (_disposed || Interlocked.CompareExchange(ref _isPollingFlag, 1, 0) != 0)
            {
                return;
            }

            try
            {
                lock (_pollLock)
                {
                    AppConfig config = GetCachedConfig();

                    if (IsAutoModePaused || config == null || !config.AutoGameModeEnabled)
                    {
                        if (IsGameActive)
                        {
                            DeactivateGameMode(IsAutoModePaused ? "Auto mode paused" : "Auto mode disabled");
                        }
                        return;
                    }

                    bool isAcPower = IsOnAcPower();

                    if (IsGameActive)
                    {
                        if (!isAcPower)
                        {
                            DeactivateGameMode("AC power unplugged");
                            return;
                        }

                        if (IsPidStillRunning(_activeGamePid))
                        {
                            TryPeriodicStandbyTrim(config);
                            return;
                        }
                    }

                    Process matchedProcess = null;
                    string matchedGameName = null;

                    if (isAcPower)
                    {
                        matchedProcess = FindRunningMonitoredGame(config.MonitoredGames, out matchedGameName);
                    }

                    try
                    {
                        if (matchedProcess != null && isAcPower)
                        {
                            if (!IsGameActive)
                            {
                                ActivateGameMode(matchedProcess, matchedGameName, config);
                            }
                            else
                            {
                                _activeGamePid = matchedProcess.Id;
                            }
                        }
                        else
                        {
                            if (IsGameActive)
                            {
                                string reason = !isAcPower ? "AC power unplugged" : "Game process exited";
                                DeactivateGameMode(reason);
                            }
                        }
                    }
                    finally
                    {
                        if (matchedProcess != null)
                        {
                            matchedProcess.Dispose();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LastActionNote = "Watcher poll error: " + ex.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _isPollingFlag, 0);
            }
        }

        private static bool IsPidStillRunning(int pid)
        {
            if (pid <= 0)
            {
                return false;
            }
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    return !p.HasExited;
                }
            }
            catch
            {
                return false;
            }
        }

        private void TryPeriodicStandbyTrim(AppConfig config)
        {
            if (config == null || !config.AutoStandbyTrimEnabled)
            {
                return;
            }

            double minutesSinceLastPurge = (DateTime.UtcNow - _lastStandbyPurgeUtc).TotalMinutes;
            if (minutesSinceLastPurge < StandbyPurgeCooldownMinutes)
            {
                return;
            }

            long availMb = SystemToolkit.GetAvailableRamMB();
            long standbyMb = SystemToolkit.GetStandbyRamMB();
            if (availMb < LowAvailableRamThresholdMb && standbyMb > HighStandbyRamThresholdMb)
            {
                string purgeDetail;
                if (SystemToolkit.PurgeStandbyList(out purgeDetail))
                {
                    _lastStandbyPurgeUtc = DateTime.UtcNow;
                    LastActionNote = string.Format("Game Mode ({0}): {1}", ActiveGameName, purgeDetail);
                    RaiseStatusChanged();
                }
            }
        }

        private static bool IsOnAcPower()
        {
            try
            {
                return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
            }
            catch
            {
                return false;
            }
        }

        private static Process FindRunningMonitoredGame(List<string> monitoredGames, out string matchedName)
        {
            matchedName = string.Empty;
            if (monitoredGames == null || monitoredGames.Count == 0)
            {
                return null;
            }

            Process[] allProcesses;
            try
            {
                allProcesses = Process.GetProcesses();
            }
            catch
            {
                return null;
            }

            Process winner = null;
            for (int i = 0; i < allProcesses.Length; i++)
            {
                Process p = allProcesses[i];
                if (winner == null)
                {
                    string procName = string.Empty;
                    try
                    {
                        procName = p.ProcessName;
                    }
                    catch
                    {
                    }

                    if (!string.IsNullOrEmpty(procName) && MatchesMonitoredEntry(p, procName, monitoredGames))
                    {
                        winner = p;
                        matchedName = procName;
                        continue;
                    }
                }

                p.Dispose();
            }

            return winner;
        }

        private static bool MatchesMonitoredEntry(Process proc, string procName, List<string> monitoredGames)
        {
            for (int i = 0; i < monitoredGames.Count; i++)
            {
                string raw = (monitoredGames[i] ?? string.Empty).Trim();
                if (raw.Length == 0)
                {
                    continue;
                }

                bool hasPathSeparator = (raw.IndexOf('\\') >= 0 || raw.IndexOf('/') >= 0);
                string entryNameNoExt;
                try
                {
                    entryNameNoExt = Path.GetFileNameWithoutExtension(raw);
                }
                catch
                {
                    entryNameNoExt = raw;
                }

                if (!string.Equals(procName, entryNameNoExt, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!hasPathSeparator)
                {
                    return true;
                }

                try
                {
                    string exePath = SystemToolkit.TryGetProcessImagePath(proc.Id);
                    if (!string.IsNullOrEmpty(exePath) &&
                        string.Equals(Path.GetFullPath(exePath), Path.GetFullPath(raw), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private void ActivateGameMode(Process gameProcess, string gameName, AppConfig config)
        {
            string prevGuid;
            string prevName;
            if (SystemToolkit.GetActivePowerPlan(out prevGuid, out prevName) && !string.IsNullOrEmpty(prevGuid))
            {
                _previousPowerPlanGuid = prevGuid;
            }

            string prevOverlayGuid;
            if (SystemToolkit.GetActivePowerOverlay(out prevOverlayGuid) && !string.IsNullOrEmpty(prevOverlayGuid))
            {
                _previousPowerOverlayGuid = prevOverlayGuid;
            }

            List<string> notes = new List<string>();

            string planMsg;
            bool overlayChanged;
            if (SystemToolkit.ActivateProfile("Gaming", config, out overlayChanged, out planMsg))
            {
                notes.Add("Power=Gaming(AC)");
                if (overlayChanged)
                {
                    _changedPowerOverlayByUs = true;
                    notes.Add("PowerMode=BestPerformance");
                }
            }

            try
            {
                if (!gameProcess.HasExited)
                {
                    gameProcess.PriorityClass = ProcessPriorityClass.High;
                    notes.Add("Priority=High");
                }
            }
            catch
            {
            }

            if (config.AutoStandbyTrimEnabled)
            {
                long availMb = SystemToolkit.GetAvailableRamMB();
                long standbyMb = SystemToolkit.GetStandbyRamMB();
                double minutesSinceLastPurge = (DateTime.UtcNow - _lastStandbyPurgeUtc).TotalMinutes;
                if (availMb < LowAvailableRamThresholdMb &&
                    standbyMb > HighStandbyRamThresholdMb &&
                    minutesSinceLastPurge >= StandbyPurgeCooldownMinutes)
                {
                    string purgeDetail;
                    if (SystemToolkit.PurgeStandbyList(out purgeDetail))
                    {
                        _lastStandbyPurgeUtc = DateTime.UtcNow;
                        notes.Add("StandbyPurged");
                    }
                }
            }

            if (config.AutoPauseSysMain)
            {
                if (TryPauseSysMain())
                {
                    notes.Add("SysMain=Paused");
                }
            }

            if (config.AutoDefenderGameModeEnabled)
            {
                if (ApplyInGameDefenderRelief(gameProcess, gameName))
                {
                    notes.Add("Defender=GameMode");
                }
            }

            IsGameActive = true;
            ActiveGameName = gameName ?? string.Empty;
            try
            {
                _activeGamePid = gameProcess.Id;
            }
            catch
            {
                _activeGamePid = 0;
            }
            SaveTrayRecoveryState();
            string summary = string.Join(", ", notes.ToArray());
            LastActionNote = string.Format("Game Mode ON ({0}): {1}", ActiveGameName, summary);

            AuditLogger.Log("AutoGameMode", ActiveGameName, "Activated", LastActionNote);
            UpdateTrayUiState();
            RaiseStatusChanged();
        }

        private void DeactivateGameMode(string reason)
        {
            string prevGame = ActiveGameName;
            List<string> notes = new List<string>();

            if (!string.IsNullOrEmpty(_previousPowerPlanGuid))
            {
                string restoreMsg;
                if (SystemToolkit.SetActivePowerPlan(_previousPowerPlanGuid, out restoreMsg))
                {
                    notes.Add("RestoredPowerPlan");
                }
                _previousPowerPlanGuid = null;
            }

            if (_changedPowerOverlayByUs)
            {
                string restoreOverlayGuid = !string.IsNullOrWhiteSpace(_previousPowerOverlayGuid)
                    ? _previousPowerOverlayGuid
                    : SystemToolkit.OverlayBalancedGuid;
                string overlayMsg;
                if (SystemToolkit.SetActivePowerOverlay(restoreOverlayGuid, out overlayMsg))
                {
                    notes.Add("PowerMode=" + SystemToolkit.GetOverlayFriendlyName(restoreOverlayGuid).Replace(" ", string.Empty));
                }
                _changedPowerOverlayByUs = false;
                _previousPowerOverlayGuid = null;
            }

            if (_pausedSysMainByUs)
            {
                if (TryResumeSysMain())
                {
                    notes.Add("SysMain=Resumed");
                }
                _pausedSysMainByUs = false;
            }

            if (RestoreInGameDefenderRelief(_tempExcludedGameProcess, _previousDefenderScanCpuLoad))
            {
                notes.Add("Defender=Restored");
            }
            _tempExcludedGameProcess = null;
            _previousDefenderScanCpuLoad = null;

            IsGameActive = false;
            ActiveGameName = string.Empty;
            _activeGamePid = 0;
            ClearTrayRecoveryState();
            string summary = notes.Count > 0 ? string.Join(", ", notes.ToArray()) : "No changes needed";
            LastActionNote = string.Format("Game Mode OFF ({0}): {1}", reason, summary);

            AuditLogger.Log(
                "AutoGameMode",
                string.IsNullOrEmpty(prevGame) ? "Session" : prevGame,
                "Deactivated",
                LastActionNote);
            UpdateTrayUiState();
            RaiseStatusChanged();
        }

        private class TrayRecoveryState
        {
            public string PreviousPowerPlanGuid { get; set; }
            public string PreviousPowerOverlayGuid { get; set; }
            public bool ChangedPowerOverlayByUs { get; set; }
            public bool PausedSysMainByUs { get; set; }
            public string TempExcludedGameProcess { get; set; }
            public int? PreviousDefenderScanCpuLoad { get; set; }
        }

        private void SaveTrayRecoveryState()
        {
            try
            {
                if (!Directory.Exists(AuditLogger.DataDir))
                {
                    Directory.CreateDirectory(AuditLogger.DataDir);
                }
                TrayRecoveryState st = new TrayRecoveryState();
                st.PreviousPowerPlanGuid = _previousPowerPlanGuid ?? string.Empty;
                st.PreviousPowerOverlayGuid = _previousPowerOverlayGuid ?? string.Empty;
                st.ChangedPowerOverlayByUs = _changedPowerOverlayByUs;
                st.PausedSysMainByUs = _pausedSysMainByUs;
                st.TempExcludedGameProcess = _tempExcludedGameProcess ?? string.Empty;
                st.PreviousDefenderScanCpuLoad = _previousDefenderScanCpuLoad;
                File.WriteAllText(TrayStateFilePath, JsonHelper.Serialize(st), Utf8NoBom);
            }
            catch
            {
            }
        }

        private void ClearTrayRecoveryState()
        {
            try
            {
                if (File.Exists(TrayStateFilePath))
                {
                    File.Delete(TrayStateFilePath);
                }
            }
            catch
            {
            }
        }

        private void RecoverInterruptedSessionState()
        {
            try
            {
                if (!File.Exists(TrayStateFilePath))
                {
                    return;
                }

                string json = File.ReadAllText(TrayStateFilePath, Utf8NoBom);
                TrayRecoveryState st = JsonHelper.Deserialize<TrayRecoveryState>(json);
                if (st != null)
                {
                    if (!string.IsNullOrEmpty(st.PreviousPowerPlanGuid))
                    {
                        string restoreMsg;
                        SystemToolkit.SetActivePowerPlan(st.PreviousPowerPlanGuid, out restoreMsg);
                    }
                    if (st.ChangedPowerOverlayByUs)
                    {
                        string restoreOverlayGuid = !string.IsNullOrWhiteSpace(st.PreviousPowerOverlayGuid)
                            ? st.PreviousPowerOverlayGuid
                            : SystemToolkit.OverlayBalancedGuid;
                        string overlayMsg;
                        SystemToolkit.SetActivePowerOverlay(restoreOverlayGuid, out overlayMsg);
                    }
                    if (st.PausedSysMainByUs)
                    {
                        TryResumeSysMain();
                    }
                    RestoreInGameDefenderRelief(st.TempExcludedGameProcess, st.PreviousDefenderScanCpuLoad);
                    AuditLogger.Log("AutoGameMode", "Recovery", "Restored",
                        "Restored previous power plan / SysMain / Defender state from interrupted tray session.");
                }
                ClearTrayRecoveryState();
            }
            catch
            {
            }
        }

        private bool ApplyInGameDefenderRelief(Process gameProcess, string gameName)
        {
            bool changed = false;

            string targetProc = null;
            try
            {
                if (gameProcess != null && !gameProcess.HasExited)
                {
                    targetProc = SystemToolkit.TryGetProcessImagePath(gameProcess.Id);
                }
            }
            catch
            {
                targetProc = null;
            }

            if (string.IsNullOrWhiteSpace(targetProc) && !string.IsNullOrWhiteSpace(gameName))
            {
                targetProc = gameName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? gameName
                    : gameName + ".exe";
            }

            if (!string.IsNullOrWhiteSpace(targetProc))
            {
                bool alreadyExcluded = IsPathCoveredByExclusions(targetProc, SystemToolkit.GetDefenderExclusions());
                if (!alreadyExcluded)
                {
                    List<string> existing = SystemToolkit.GetDefenderProcessExclusions();
                    for (int i = 0; i < existing.Count; i++)
                    {
                        if (string.Equals(existing[i], targetProc, StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyExcluded = true;
                            break;
                        }
                    }
                }

                if (!alreadyExcluded)
                {
                    string exclMsg;
                    if (SystemToolkit.AddDefenderProcessExclusion(targetProc, out exclMsg))
                    {
                        _tempExcludedGameProcess = targetProc;
                        changed = true;
                    }
                }
            }

            int prevCpu;
            string cpuMsg;
            if (SystemToolkit.SetDefenderScanCpuLoadFactor(5, out prevCpu, out cpuMsg))
            {
                if (prevCpu > 5)
                {
                    _previousDefenderScanCpuLoad = prevCpu;
                    changed = true;
                }
            }

            return changed;
        }

        private static bool IsPathCoveredByExclusions(string targetPath, List<string> folderExclusions)
        {
            if (string.IsNullOrWhiteSpace(targetPath) || folderExclusions == null || folderExclusions.Count == 0)
            {
                return false;
            }

            // Only full rooted paths can be reliably matched against folder exclusions.
            if (!Path.IsPathRooted(targetPath))
            {
                return false;
            }

            string normalizedTarget;
            try
            {
                normalizedTarget = Path.GetFullPath(targetPath);
            }
            catch
            {
                return false;
            }

            for (int i = 0; i < folderExclusions.Count; i++)
            {
                string folder = folderExclusions[i];
                if (string.IsNullOrWhiteSpace(folder))
                {
                    continue;
                }

                try
                {
                    string normalizedFolder = Path.GetFullPath(folder).TrimEnd('\\', '/');
                    if (normalizedFolder.Length == 0)
                    {
                        continue;
                    }

                    if (string.Equals(normalizedTarget, normalizedFolder, StringComparison.OrdinalIgnoreCase) ||
                        normalizedTarget.StartsWith(normalizedFolder + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private static bool RestoreInGameDefenderRelief(string tempProcess, int? prevScanCpuLoad)
        {
            bool restored = false;

            if (!string.IsNullOrWhiteSpace(tempProcess))
            {
                string msg;
                if (SystemToolkit.RemoveDefenderProcessExclusion(tempProcess, out msg))
                {
                    restored = true;
                }
            }

            if (prevScanCpuLoad.HasValue && prevScanCpuLoad.Value > 5)
            {
                string msg;
                if (SystemToolkit.RestoreDefenderScanCpuLoadFactor(prevScanCpuLoad.Value, out msg))
                {
                    restored = true;
                }
            }

            return restored;
        }

        private bool TryPauseSysMain()
        {
            try
            {
                using (ServiceController sc = new ServiceController("SysMain"))
                {
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        return false;
                    }

                    if (sc.CanPauseAndContinue)
                    {
                        sc.Pause();
                        _pausedSysMainByUs = true;
                        try { sc.WaitForStatus(ServiceControllerStatus.Paused, TimeSpan.FromSeconds(5)); } catch { }
                        return true;
                    }

                    sc.Stop();
                    _pausedSysMainByUs = true;
                    try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5)); } catch { }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private bool TryResumeSysMain()
        {
            try
            {
                using (ServiceController sc = new ServiceController("SysMain"))
                {
                    sc.Refresh();
                    if (sc.Status == ServiceControllerStatus.Paused)
                    {
                        sc.Continue();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(5));
                        return true;
                    }

                    if (sc.Status == ServiceControllerStatus.Stopped)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(5));
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private void RaiseStatusChanged()
        {
            EventHandler handler = StatusChanged;
            if (handler != null)
            {
                try
                {
                    handler(this, EventArgs.Empty);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            Stop();
            _disposed = true;

            if (_sessionEndingHooked)
            {
                try
                {
                    SystemEvents.SessionEnding -= OnSessionEnding;
                }
                catch
                {
                }
                _sessionEndingHooked = false;
            }

            if (_notifyIcon != null)
            {
                try
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Dispose();
                }
                catch
                {
                }
                _notifyIcon = null;
            }

            if (_trayMenu != null)
            {
                try
                {
                    _trayMenu.Dispose();
                }
                catch
                {
                }
                _trayMenu = null;
            }

            if (_boldMenuFont != null)
            {
                try
                {
                    _boldMenuFont.Dispose();
                }
                catch
                {
                }
                _boldMenuFont = null;
            }

            if (_trayIcon != null)
            {
                try
                {
                    _trayIcon.Dispose();
                }
                catch
                {
                }
                _trayIcon = null;
            }

            if (_trayIconHandle != IntPtr.Zero)
            {
                try
                {
                    DestroyIcon(_trayIconHandle);
                }
                catch
                {
                }
                _trayIconHandle = IntPtr.Zero;
            }
        }
    }
}
