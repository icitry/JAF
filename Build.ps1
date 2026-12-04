[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$output = Join-Path $root 'build/app'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'

function Run-Tool
{
    param([string]$Path, [string[]]$Arguments)

    & $Path @Arguments
    if ($LASTEXITCODE -ne 0)
    {
        throw "Build command failed: $Path"
    }
}

if (-not (Test-Path -LiteralPath $vswhere))
{
    throw 'Install Visual Studio Build Tools with Desktop development with C++.'
}

$studios = & $vswhere -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -format json | ConvertFrom-Json
$studio = $studios | Sort-Object { [version]$_.installationVersion } -Descending | Select-Object -First 1
if (-not $studio)
{
    throw 'MSVC x64 build tools are required.'
}

$generators = @{
    16 = 'Visual Studio 16 2019'
    17 = 'Visual Studio 17 2022'
    18 = 'Visual Studio 18 2026'
}
$generator = $generators[([version]$studio.installationVersion).Major]
if (-not $generator)
{
    throw 'This Visual Studio version has no configured CMake generator.'
}

$cmake = (Get-Command cmake.exe -ErrorAction SilentlyContinue).Source
if (-not $cmake)
{
    $cmake = Join-Path $studio.installationPath 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
}

$winfsp = @('HKLM:\SOFTWARE\WOW6432Node\WinFsp', 'HKLM:\SOFTWARE\WinFsp') |
    ForEach-Object { (Get-ItemProperty -LiteralPath $_ -ErrorAction SilentlyContinue).InstallDir } |
    Where-Object { $_ } | Select-Object -First 1
if (-not $winfsp)
{
    throw 'Install WinFsp Core and Developer components before building JAF.'
}

$winfsp = $winfsp.TrimEnd([char]92)

Run-Tool $cmake @('-S', $root, '-B', (Join-Path $root 'build/native'), '-G', $generator, '-A', 'x64', "-DWINFSP_ROOT=$winfsp")
Run-Tool $cmake @('--build', (Join-Path $root 'build/native'), '--config', 'Release')

$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (-not (Test-Path -LiteralPath $compiler))
{
    throw '.NET Framework 4.8 and its C# compiler are required.'
}

Add-Type -AssemblyName System.Speech
$speech = [System.Speech.Synthesis.SpeechSynthesizer].Assembly.Location
$linkPath = Join-Path $root 'src/DesktopLink'
$shared = @((Join-Path $linkPath 'LinkClient.cs'), (Join-Path $linkPath 'LinkFiles.cs'))
$app = @(Get-ChildItem -LiteralPath (Join-Path $root 'src/JAF') -Filter '*.cs' | Select-Object -ExpandProperty FullName)
$common = @('/nologo', '/codepage:65001', '/target:winexe', '/platform:x64', '/optimize+', '/debug-', '/r:System.Runtime.Serialization.dll', '/r:System.Core.dll')
$launcher = $common + @('/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', "/r:$speech", ('/win32manifest:' + (Join-Path $root 'src/JAF/app.manifest')), ('/out:' + (Join-Path $output 'JAF.exe'))) + $app + $shared
Run-Tool $compiler $launcher

$service = $common + @('/r:System.ServiceProcess.dll', ('/out:' + (Join-Path $output 'JafLink.exe')), (Join-Path $linkPath 'LinkService.cs')) + $shared
Run-Tool $compiler $service

Write-Output (Join-Path $output 'JAF.exe')
