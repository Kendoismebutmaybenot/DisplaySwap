$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$src = "$root\src"
$out = "$PSScriptRoot\bin"
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc = "$fw\csc.exe"
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc" }
New-Item -ItemType Directory -Force $out | Out-Null
$refs = @(
  "/r:$fw\System.Runtime.dll",
  "/r:$env:WINDIR\System32\WinMetadata\Windows.Media.winmd",
  "/r:$env:WINDIR\System32\WinMetadata\Windows.Foundation.winmd",
  "/r:System.Core.dll",
  "/r:System.dll",
  "/r:System.Runtime.Serialization.dll"
)
$files = @(
  "$src\DisplayCore.cs", "$src\Engine.cs", "$src\Audio.cs", "$src\AudioFormat.cs",
  "$src\Demo.cs", "$src\LgTv.cs", "$src\TvDrivers.cs", "$PSScriptRoot\AudioFormatTests.cs"
)
& $csc /nologo /target:exe /platform:x64 "/out:$out\AudioFormatTests.exe" $refs $files
if ($LASTEXITCODE -ne 0) { throw "Building the tests failed" }
& "$out\AudioFormatTests.exe"
exit $LASTEXITCODE
