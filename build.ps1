$ErrorActionPreference = "Stop"

$RootDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$SrcDir = Join-Path $RootDir "src"
$BuildDir = Join-Path $RootDir "build"
$OutExe = Join-Path $BuildDir "WinTune.exe"
$CatalogSrc = Join-Path $RootDir "catalog.json"
$CatalogDst = Join-Path $BuildDir "catalog.json"

$FrameworkDir = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$CscExe = Join-Path $FrameworkDir "csc.exe"
$WpfDir = Join-Path $FrameworkDir "WPF"

if (-not (Test-Path $CscExe)) {
    Write-Error "C# compiler not found at: $CscExe"
    exit 1
}

if (-not (Test-Path $SrcDir)) {
    Write-Error "Source directory not found: $SrcDir"
    exit 1
}

$SourceFiles = Get-ChildItem -Path $SrcDir -Filter "*.cs" | Sort-Object Name | ForEach-Object { $_.FullName }
if (-not $SourceFiles -or $SourceFiles.Count -eq 0) {
    Write-Error "No .cs files found in $SrcDir"
    exit 1
}

if (-not (Test-Path $BuildDir)) {
    New-Item -ItemType Directory -Path $BuildDir -Force | Out-Null
}

$References = @(
    "System.dll",
    "System.Core.dll",
    "System.Drawing.dll",
    "System.Management.dll",
    "System.ServiceProcess.dll",
    "System.Web.Extensions.dll",
    "System.Windows.Forms.dll",
    "System.Xaml.dll",
    "System.IO.Compression.dll",
    "System.IO.Compression.FileSystem.dll",
    (Join-Path $WpfDir "WindowsBase.dll"),
    (Join-Path $WpfDir "PresentationCore.dll"),
    (Join-Path $WpfDir "PresentationFramework.dll")
)

$CompilerArgs = New-Object System.Collections.Generic.List[string]
$CompilerArgs.Add("/nologo")
$CompilerArgs.Add("/utf8output")
$CompilerArgs.Add("/target:winexe")
$CompilerArgs.Add("/optimize+")
$CompilerArgs.Add("/platform:x64")
$CompilerArgs.Add("/out:$OutExe")

foreach ($ref in $References) {
    if ($ref -match "\\") {
        if (-not (Test-Path $ref)) {
            Write-Error "Required assembly not found: $ref"
            exit 1
        }
    }
    $CompilerArgs.Add("/reference:$ref")
}

foreach ($src in $SourceFiles) {
    $CompilerArgs.Add($src)
}

Write-Host "Building WinTune.exe with C# 5 compiler ($CscExe)..."
Write-Host ("Sources: " + ($SourceFiles.Count) + " file(s)")

$output = & $CscExe @CompilerArgs 2>&1
$exitCode = $LASTEXITCODE

if ($output) {
    $output | ForEach-Object { Write-Host $_ }
}

if ($exitCode -ne 0) {
    Write-Error "Build failed with exit code $exitCode."
    exit $exitCode
}

if (-not (Test-Path $OutExe)) {
    Write-Error "Build appeared to succeed, but $OutExe was not produced."
    exit 1
}

if (Test-Path $CatalogSrc) {
    Copy-Item -Path $CatalogSrc -Destination $CatalogDst -Force
    Write-Host "Copied catalog.json to $CatalogDst"
} else {
    Write-Warning "catalog.json not found at $CatalogSrc"
}

Write-Host "Build succeeded: $OutExe"
exit 0
