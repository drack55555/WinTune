[CmdletBinding()]
param(
    [switch]$RestoreDefaults
)

$ErrorActionPreference = "Continue"

$principal = New-Object System.Security.Principal.WindowsPrincipal([System.Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Uninstall-WinTune.ps1 must be run as Administrator."
    exit 1
}

$InstallDir = "C:\Program Files\WinTune"
$InstalledExe = Join-Path $InstallDir "WinTune.exe"
$StartMenuShortcut = "C:\ProgramData\Microsoft\Windows\Start Menu\Programs\WinTune.lnk"
$UninstallRegPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WinTune"
$TaskFolder = "\WinTune\"
$TaskName = "GameModeWatcher"

Write-Host "Stopping running WinTune processes..."
Get-Process -Name "WinTune" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

if ($RestoreDefaults) {
    if (Test-Path $InstalledExe) {
        Write-Host "Restoring Windows defaults via WinTune --restore-all..."
        $restoreProc = Start-Process -FilePath $InstalledExe -ArgumentList "--restore-all" -Wait -PassThru -NoNewWindow
        if ($restoreProc.ExitCode -ne 0) {
            Write-Warning "WinTune --restore-all exited with code $($restoreProc.ExitCode)."
        }
    } else {
        Write-Warning "WinTune.exe not found at $InstalledExe; skipping --restore-all."
    }

    Write-Host "Cleaning up WinTune custom power plans..."
    & powercfg.exe /setactive 381b4222-f694-41f0-9685-ff5bb260df2e 2>$null | Out-Null
    $schemes = & powercfg.exe /list 2>$null
    foreach ($line in $schemes) {
        if ($line -match '([0-9a-fA-F-]{36})\s*\((WinTune Gaming \(AC\)|WinTune Battery)\)') {
            & powercfg.exe /delete $Matches[1] 2>$null | Out-Null
        }
    }
}

Write-Host "Removing Scheduled Task $TaskFolder$TaskName..."
try {
    $existingTask = Get-ScheduledTask -TaskPath $TaskFolder -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($existingTask) {
        Unregister-ScheduledTask -TaskPath $TaskFolder -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    }
    $scheduleService = New-Object -ComObject Schedule.Service
    $scheduleService.Connect()
    $rootFolder = $scheduleService.GetFolder("\")
    $rootFolder.DeleteFolder("WinTune", 0)
} catch {
    # Folder may not exist or may not be empty; ignore cleanup error.
}

if (Test-Path $StartMenuShortcut) {
    Write-Host "Removing Start Menu shortcut..."
    Remove-Item -Path $StartMenuShortcut -Force -ErrorAction SilentlyContinue
}

if (Test-Path $UninstallRegPath) {
    Write-Host "Removing Uninstall registry entry..."
    Remove-Item -Path $UninstallRegPath -Recurse -Force -ErrorAction SilentlyContinue
}

if (Test-Path $InstallDir) {
    Write-Host "Removing installation directory $InstallDir..."
    Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "WinTune uninstalled."
Write-Host "Note: Backups and logs in '$env:ProgramData\WinTune' were preserved for safety."
exit 0
