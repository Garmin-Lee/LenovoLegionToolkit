# Builds the installer of this fork.
#
# The official build is signed with a private key this fork does not have. Without it Windows
# refuses to start an executable that asks for UIAccess, so UIAccess and the package identity are
# left out here. All changes are made to temporary copies or reverted afterwards.

param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+\.\d+$')][string]$Version,
    [string]$Dotnet = "dotnet",
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

$manifest = Join-Path $root "LenovoLegionToolkit.WPF\app.manifest"
$original = [IO.File]::ReadAllBytes($manifest)
$text = [IO.File]::ReadAllText($manifest)
if ($text -notmatch 'uiAccess="true"') { throw "app.manifest changed, check UIAccess handling." }

if (Test-Path build) { Remove-Item build -Recurse -Force }

try {
    [IO.File]::WriteAllText($manifest, $text.Replace('uiAccess="true"', 'uiAccess="false"'))

    foreach ($project in "WPF", "SpectrumTester", "Probe", "CLI") {
        & $Dotnet publish "LenovoLegionToolkit.$project\LenovoLegionToolkit.$project.csproj" -c Release -o build -v q /p:DebugType=None /p:FileVersion=$Version /p:Version=$Version
        if ($LASTEXITCODE -ne 0) { throw "Publishing $project failed." }
    }
}
finally {
    [IO.File]::WriteAllBytes($manifest, $original)
}

Copy-Item "LenovoLegionToolkit.Lib\Resources\PawnIO\COPYING" "build\LpcACPIEC.LICENSE.txt"

if ($SkipInstaller) { return }

# Same installer as upstream, minus the steps that trust the official certificate and register the
# official package identity. The step removing an earlier identity stays.
$script = [IO.File]::ReadAllLines((Join-Path $root "make_installer_action.iss"))
$kept = $script | Where-Object { $_ -notmatch '^Filename:.*(Import-Certificate|Add-AppxPackage)' }
if ($script.Count - $kept.Count -ne 3) { throw "make_installer_action.iss changed, check the identity steps." }
$kept = $kept -replace 'https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit', 'https://github.com/Garmin-Lee/LenovoLegionToolkit'

$temporary = Join-Path $root "make_installer_fork.iss"
try {
    [IO.File]::WriteAllLines($temporary, $kept, (New-Object Text.UTF8Encoding $true))
    $iscc = Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"
    & $iscc $temporary "/DMyAppVersion=$Version" /Q
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed." }
}
finally {
    Remove-Item $temporary -ErrorAction SilentlyContinue
}
