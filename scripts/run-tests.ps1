$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$outDir = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$testExe = Join-Path $outDir "EngineTests.exe"

Write-Host "Compiling EngineTests.exe..."
& $csc /nologo /target:exe /platform:x64 "/out:$testExe" `
    /reference:System.dll /reference:System.Core.dll /reference:System.Runtime.Serialization.dll /reference:System.Xml.dll `
    (Join-Path $root "src\AppSettings.cs") `
    (Join-Path $root "src\ClearanceRecorderEngine.cs") `
    (Join-Path $root "tests\EngineTests.cs")

if ($LASTEXITCODE -ne 0) {
    throw "Test compilation failed with exit code $LASTEXITCODE"
}

Write-Host "Running EngineTests.exe..."
& $testExe
$exitCode = $LASTEXITCODE
Remove-Item -Force -ErrorAction SilentlyContinue $testExe
if ($exitCode -ne 0) {
    throw "Unit tests failed with exit code $exitCode"
}
