# WinTune

A lightweight, zero-dependency Windows 11 gaming and system optimizer written in **C# 5 / WPF** and compiled directly with the built-in **.NET Framework v4.0.30319 (`csc.exe`)**—no Visual Studio, Rust, or external runtime required.

Inspired by declarative Windows tuning workflows (`AtlasOS`), **WinTune** is tailored specifically for **Windows 11 Home** and **gaming laptops** (safe defaults, baseline snapshots, per-game Optimus dGPU routing, and AC-only Auto Game Mode).

## Features
- **Declarative Tweak Engine (`catalog.json` + `TweakEngine.cs`):** Typed `Registry`, `Service`, `ScheduledTask`, `PowerPlan`, and `BoundedCli` operations powering both apply/revert and live OS drift detection (`--check`).
- **Safety & 1-Click Rollback (`BaselineManager.cs`):** Automatically creates a Windows System Restore Point, exports a full registry backup (`baseline-registry.reg`), captures pre-change values (`baseline.json`), and generates an offline recovery script (`Restore-Defaults.ps1`).
- **Protected Assets Policy (`ProtectedAssets.cs`):** Blocks destructive modifications to Windows Defender, `SysMain`, Pagefile, Memory Compression, CPU security mitigations, UAC, Windows Update services, and core system AppX frameworks.
- **5-Tab WPF Control Center (`MainWindow.cs`):**
  1. **Dashboard & Profiles:** Live CPU, RAM + Standby cache, Disk activity, AC/Battery state, `WinTune Gaming (AC)` / `Balanced` / `WinTune Battery` profiles, and 1-click Tier 1 baseline apply.
  2. **Optimization Catalog:** Searchable Tier 1 (safe baseline) and Tier 2 (optional) toggles with live `Applied` / `Stock` / `Partial` status badges.
  3. **RAM & Storage Toolkit:** Pagefile & Memory Compression checks, Windows Defender game-folder exclusion wizard, Standby RAM purge, idle helper working-set trim, and safe AppX/OneDrive debloater.
  4. **Auto Game Mode & Optimus GPU:** Game `.exe` scanner (`Steam`, `Riot`, `Epic`, `XboxGames`), Tier 3 auto-gaming rules, and per-game High Performance dGPU routing (`UserGpuPreferences`).
  5. **Safety, Snapshots & Recovery:** Baseline inspection, 1-click **Restore Stock Windows**, diagnostics ZIP export, and live JSONL audit log viewer.
- **Lightweight Elevated Tray Watcher (`GameModeWatcher.cs`):** Background `System.Threading.Timer` watcher (`--tray`) using `QueryFullProcessImageName` (compatible with anti-cheat protected games), AC-aware power switching, optional in-game `SysMain` pause, periodic standby RAM trim, and crash/shutdown state recovery.

## Build & Install

Run from PowerShell (Administrator required for installation and system-wide tweaks):

```powershell
# Compile WinTune.exe (C# 5 via .NET Framework 4.0 x64 csc.exe)
.\build.ps1

# Install to C:\Program Files\WinTune and register \WinTune\GameModeWatcher scheduled task
.\Install-WinTune.ps1
```

## CLI Modes

```powershell
WinTune.exe --check           # Print live status of all catalog tweaks
WinTune.exe --apply-baseline  # Capture baseline (if missing) and apply Tier 1 tweaks
WinTune.exe --restore-all     # Revert all catalog tweaks from baseline snapshot
WinTune.exe --tray            # Run background Auto Game Mode system tray watcher
```

## Uninstall

```powershell
# Uninstall and optionally restore all Windows defaults + clean custom power plans
.\Uninstall-WinTune.ps1 -RestoreDefaults
```
