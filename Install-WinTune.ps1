[CmdletBinding()]
param(
    [switch]$Rebuild
)

$ErrorActionPreference = "Stop"

$principal = New-Object System.Security.Principal.WindowsPrincipal([System.Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Install-WinTune.ps1 must be run as Administrator."
    exit 1
}

$RootDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$BuildScript = Join-Path $RootDir "build.ps1"
$BuiltExe = Join-Path $RootDir "build\WinTune.exe"
$CatalogSrc = Join-Path $RootDir "catalog.json"
$UninstallSrc = Join-Path $RootDir "Uninstall-WinTune.ps1"

$InstallDir = "C:\Program Files\WinTune"
$DataDir = Join-Path $env:ProgramData "WinTune"
$LogsDir = Join-Path $DataDir "Logs"
$StartMenuShortcut = "C:\ProgramData\Microsoft\Windows\Start Menu\Programs\WinTune.lnk"
$UninstallRegPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WinTune"
$TaskFolder = "\WinTune\"
$TaskName = "GameModeWatcher"

if ($Rebuild -or -not (Test-Path $BuiltExe)) {
    if (-not (Test-Path $BuildScript)) {
        Write-Error "Cannot find $BuiltExe or $BuildScript."
        exit 1
    }
    Write-Host "Building WinTune before installation..."
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $BuildScript
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Build failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
}

if (-not (Test-Path $BuiltExe)) {
    Write-Error "Built executable not found: $BuiltExe"
    exit 1
}

if (-not (Test-Path $CatalogSrc)) {
    $BuiltCatalog = Join-Path $RootDir "build\catalog.json"
    if (Test-Path $BuiltCatalog) {
        $CatalogSrc = $BuiltCatalog
    } else {
        Write-Error "catalog.json not found."
        exit 1
    }
}

Write-Host "Stopping any running WinTune processes..."
Get-Process -Name "WinTune" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

if (-not (Test-Path $InstallDir)) {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
}
if (-not (Test-Path $DataDir)) {
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
}
if (-not (Test-Path $LogsDir)) {
    New-Item -ItemType Directory -Path $LogsDir -Force | Out-Null
}

$InstalledExe = Join-Path $InstallDir "WinTune.exe"
$InstalledCatalog = Join-Path $InstallDir "catalog.json"
$InstalledUninstaller = Join-Path $InstallDir "Uninstall-WinTune.ps1"

Copy-Item -Path $BuiltExe -Destination $InstalledExe -Force
Copy-Item -Path $CatalogSrc -Destination $InstalledCatalog -Force
if (Test-Path $UninstallSrc) {
    Copy-Item -Path $UninstallSrc -Destination $InstalledUninstaller -Force
}

Write-Host "Creating Start Menu shortcut at $StartMenuShortcut..."
$WshShell = New-Object -ComObject WScript.Shell
$Shortcut = $WshShell.CreateShortcut($StartMenuShortcut)
$Shortcut.TargetPath = $InstalledExe
$Shortcut.WorkingDirectory = $InstallDir
$Shortcut.IconLocation = "$InstalledExe,0"
$Shortcut.Description = "WinTune — Gaming Optimizer for Windows 11"
$Shortcut.Save()

Write-Host "Registering Add/Remove Programs entry..."
if (-not (Test-Path $UninstallRegPath)) {
    New-Item -Path $UninstallRegPath -Force | Out-Null
}
Set-ItemProperty -Path $UninstallRegPath -Name "DisplayName" -Value "WinTune — Gaming Optimizer for Windows 11" -Type String
Set-ItemProperty -Path $UninstallRegPath -Name "UninstallString" -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$InstalledUninstaller`"" -Type String
Set-ItemProperty -Path $UninstallRegPath -Name "DisplayIcon" -Value $InstalledExe -Type String
Set-ItemProperty -Path $UninstallRegPath -Name "InstallLocation" -Value $InstallDir -Type String
Set-ItemProperty -Path $UninstallRegPath -Name "Publisher" -Value "WinTune" -Type String
Set-ItemProperty -Path $UninstallRegPath -Name "DisplayVersion" -Value "1.0.0" -Type String
Set-ItemProperty -Path $UninstallRegPath -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $UninstallRegPath -Name "NoRepair" -Value 1 -Type DWord

Write-Host "Registering elevated scheduled task $TaskFolder$TaskName..."
$currentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$action = New-ScheduledTaskAction -Execute $InstalledExe -Argument "--tray" -WorkingDirectory $InstallDir
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $currentUser
$principalTask = New-ScheduledTaskPrincipal -UserId $currentUser -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskPath $TaskFolder -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principalTask -Settings $settings -Force | Out-Null

Write-Host "WinTune installed successfully to $InstallDir"
Write-Host "Data directory: $DataDir"
exit 0
