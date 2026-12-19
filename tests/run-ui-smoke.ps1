<# Build first with build.ps1. Run in Windows PowerShell; no display/audio changes. Optional
   -ScreenshotDir C:\path\to\preview renders the actual WPF controls and exports fictional demo profiles. #>
param([string]$ScreenshotDir)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = (Select-String -LiteralPath (Join-Path $root 'src\App.cs') -Pattern 'public const string Version = "([^"]+)"').Matches[0].Groups[1].Value
$zip = Join-Path $root "dist\DisplaySwap-v$version.zip"
if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw 'Build the portable app with build.ps1 first.' }
$bin = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'bin'))
if ((Test-Path -LiteralPath $bin) -and (Get-Item -LiteralPath $bin).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'tests/bin must be a normal directory' }
$work = Join-Path $bin ('ui-' + [Guid]::NewGuid().ToString('N'))
$modeBefore = $env:DISPLAYSWAP_DEMO
$idBefore = $env:DISPLAYSWAP_INSTANCE
try {
    $null = New-Item -ItemType Directory -Path $work
    $null = New-Item -ItemType File -Path (Join-Path $work '.ui-smoke-fixture')
    $env:DISPLAYSWAP_DEMO = '1'
    $env:DISPLAYSWAP_INSTANCE = [Guid]::NewGuid().ToString('N')
    Expand-Archive -LiteralPath $zip -DestinationPath $work -Force
    $exe = Join-Path $work 'DisplaySwap.exe'
    $fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
    $refs = @('PresentationFramework','PresentationCore','WindowsBase','UIAutomationTypes') | ForEach-Object { "/r:$fw\WPF\$_.dll" }
    $runner = Join-Path $work 'OledUiSmoke.exe'
    & "$fw\csc.exe" /nologo /target:exe /platform:x64 "/out:$runner" "/r:$exe" /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll "/r:$fw\System.Xaml.dll" $refs (Join-Path $PSScriptRoot 'OledUiSmoke.cs')
    if ($LASTEXITCODE) { throw 'UI smoke runner did not compile.' }
    if ($ScreenshotDir) { & $runner ([IO.Path]::GetFullPath($ScreenshotDir)) } else { & $runner }
    if ($LASTEXITCODE) { throw 'UI smoke run failed.' }
    $fixtures = @(Get-ChildItem -LiteralPath (Join-Path $work 'restarts') -Filter '*.json' -File)
    if ($fixtures.Count -ne 9) { throw 'Expected seven preset and two custom background restart fixtures.' }
    foreach ($fixture in $fixtures) {
        if ($fixture.BaseName -notmatch '^[0-9A-Fa-f]{6}$') { throw 'Unexpected background restart fixture.' }
        Copy-Item -LiteralPath $fixture.FullName -Destination (Join-Path $work 'profiles.json') -Force
        & $runner '--verify-theme' ('#' + $fixture.BaseName)
        if ($LASTEXITCODE) { throw ('Background restart smoke failed for #' + $fixture.BaseName) }
    }
} finally {
    $env:DISPLAYSWAP_DEMO = $modeBefore
    $env:DISPLAYSWAP_INSTANCE = $idBefore
    if ((Test-Path -LiteralPath $work) -and (Split-Path $work -Parent) -eq $bin -and
        (Split-Path $work -Leaf) -match '^ui-[a-f0-9]{32}$' -and
        -not (Get-Item -LiteralPath $work).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -and
        (Test-Path -LiteralPath (Join-Path $work '.ui-smoke-fixture') -PathType Leaf)) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
