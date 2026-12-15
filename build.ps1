param(
    [string]$Configuration = "Release",
    [string]$OutDir = "dist"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$outFull = Join-Path $root $OutDir
New-Item -ItemType Directory -Force -Path $outFull | Out-Null
$exePath = Join-Path $outFull "PilotEdgeClearanceRecorder.exe"

$sources = @(
    "src\Program.cs",
    "src\AppSettings.cs",
    "src\ClearanceRecorderEngine.cs",
    "src\WasapiInterop.cs",
    "src\ProcessAudioCapture.cs",
    "src\AudioPlaybackService.cs",
    "src\SimConnectBridge.cs",
    "src\InputTriggers.cs",
    "src\TrayAppContext.cs",
    "src\MainForm.cs"
) | ForEach-Object { Join-Path $root $_ }

$flags = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64",
    "/out:$exePath",
    "/reference:System.dll",
    "/reference:System.Core.dll",
    "/reference:System.Drawing.dll",
    "/reference:System.Runtime.Serialization.dll",
    "/reference:System.Windows.Forms.dll",
    "/reference:System.Xml.dll"
)

if ($Configuration -eq "Release") {
    $flags += "/optimize+"
} else {
    $flags += "/debug+"
}

Write-Host "Building $exePath ($Configuration, x64)..."
& $csc @flags @sources
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}

$fi = Get-Item $exePath
Write-Host ("Built successfully: {0} ({1:N0} bytes)" -f $fi.FullName, $fi.Length)
