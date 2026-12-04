[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$version = '0.1.0'
$cache = Join-Path $root 'build/dependencies'
$stage = Join-Path $root 'build/package'
$dist = Join-Path $root 'build/dist'

function Fetch-File
{
    param([string]$Url, [string]$Path, [string]$Hash)

    if (-not (Test-Path -LiteralPath $Path))
    {
        Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $Path
    }

    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Hash)
    {
        throw "Dependency hash mismatch: $Path"
    }
}

function Run-Tool
{
    param([string]$Path, [string[]]$Arguments)

    & $Path @Arguments
    if ($LASTEXITCODE -ne 0)
    {
        throw "Packaging command failed: $Path"
    }
}

& (Join-Path $root 'Build.ps1')
New-Item -ItemType Directory -Path $cache, $stage, $dist, (Join-Path $stage 'licenses') -Force | Out-Null

$wixArchive = Join-Path $cache 'wix314-binaries.zip'
$wixSources = Join-Path $cache 'wix314-sources.zip'
$runtime = Join-Path $cache 'winfsp-2.1.25156.msi'
Fetch-File 'https://github.com/wixtoolset/wix3/releases/download/wix3141rtm/wix314-binaries.zip' $wixArchive '6AC824E1642D6F7277D0ED7EA09411A508F6116BA6FAE0AA5F2C7DAA2FF43D31'
Fetch-File 'https://github.com/wixtoolset/wix3/archive/refs/tags/wix3141rtm.zip' $wixSources 'A56184E798885641821666BD389FE6276F99363F65BAE8F88630B17DE297FE9F'
Fetch-File 'https://github.com/winfsp/winfsp/releases/download/v2.1/winfsp-2.1.25156.msi' $runtime '073A70E00F77423E34BED98B86E600DEF93393BA5822204FAC57A29324DB9F7A'
if ((Get-AuthenticodeSignature -LiteralPath $runtime).Status -ne 'Valid')
{
    throw 'The official WinFsp installer signature is invalid.'
}

$wix = Join-Path $cache 'wix314'
if (-not (Test-Path -LiteralPath (Join-Path $wix 'candle.exe')))
{
    Expand-Archive -LiteralPath $wixArchive -DestinationPath $wix
}

foreach ($name in @('JAF.exe', 'JafFs.exe', 'JafLink.exe'))
{
    Copy-Item -LiteralPath (Join-Path $root "build/app/$name") -Destination $stage -Force
}

Copy-Item -LiteralPath (Join-Path $root 'assets') -Destination $stage -Recurse -Force
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $stage 'LICENSE.txt') -Force
foreach ($name in @('README.md', 'INSTALL.md', 'THIRD_PARTY_NOTICES.md'))
{
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $stage -Force
}
foreach ($name in @('SCRIPT.md', 'SCRIPT_DIFFS.md'))
{
    $oldDocument = Join-Path $stage $name
    if (Test-Path -LiteralPath $oldDocument)
    {
        Remove-Item -LiteralPath $oldDocument
    }
}

$winfsp = @('HKLM:\SOFTWARE\WOW6432Node\WinFsp', 'HKLM:\SOFTWARE\WinFsp') |
    ForEach-Object { (Get-ItemProperty -LiteralPath $_ -ErrorAction SilentlyContinue).InstallDir } |
    Where-Object { $_ } | Select-Object -First 1
Copy-Item -LiteralPath (Join-Path $winfsp 'License.txt') -Destination (Join-Path $stage 'licenses/WinFsp-License.txt') -Force
Copy-Item -LiteralPath (Join-Path $wix 'LICENSE.TXT') -Destination (Join-Path $stage 'licenses/WiX-License.txt') -Force
[IO.File]::WriteAllText((Join-Path $stage '.jaf-install-v1'), 'JAF.Desktop.v1')

$sources = Join-Path $root ('build/sources-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $sources, (Join-Path $sources 'third-party') | Out-Null
foreach ($name in @('src', 'assets', 'installer'))
{
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $sources -Recurse
}
foreach ($name in @('Build.ps1', 'Build-Installer.ps1', 'CMakeLists.txt', '.editorconfig', '.clang-format', '.gitattributes', 'README.md', 'INSTALL.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md'))
{
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $sources
}
Copy-Item -LiteralPath $wixSources -Destination (Join-Path $sources 'third-party/wix314-sources.zip')
Copy-Item -LiteralPath (Join-Path $wix 'LICENSE.TXT') -Destination (Join-Path $sources 'third-party/WiX-License.txt')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = Join-Path $stage 'sources.zip'
if (Test-Path -LiteralPath $archive)
{
    Remove-Item -LiteralPath $archive
}
[IO.Compression.ZipFile]::CreateFromDirectory($sources, $archive)

$terms = [IO.File]::ReadAllText((Join-Path $root 'LICENSE')) + "`nSetup installs JAF, its Desktop Link service, and the official shared WinFsp runtime when needed. Administrator consent is required. Developer Mode is not required. Uninstall retains saved stories and shared WinFsp.`nWinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos`nhttps://github.com/winfsp/winfsp`nSee the included dependency notices and sources."
$terms = $terms.Replace('\', '\\').Replace('{', '\{').Replace('}', '\}').Replace("`r", '').Replace("`n", '\par ')
$license = Join-Path $stage 'license.rtf'
[IO.File]::WriteAllText($license, '{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\f0\fs18 ' + $terms + '}', [Text.Encoding]::ASCII)

$candle = Join-Path $wix 'candle.exe'
$light = Join-Path $wix 'light.exe'
$defines = @("-dStageDir=$stage", "-dAppVersion=$version", "-dLicenseRtf=$license")
$product = Join-Path $dist 'Product.wixobj'
$msi = Join-Path $dist 'JAF.msi'
Run-Tool $candle (@('-nologo', '-arch', 'x64') + $defines + @('-out', $product, (Join-Path $root 'installer/Product.wxs')))
Run-Tool $light @('-nologo', '-ext', (Join-Path $wix 'WixUIExtension.dll'), '-out', $msi, $product)

$bundle = Join-Path $dist 'Bundle.wixobj'
$setup = Join-Path $dist 'JAFSetup.exe'
$extensions = @('-ext', (Join-Path $wix 'WixBalExtension.dll'), '-ext', (Join-Path $wix 'WixUtilExtension.dll'))
Run-Tool $candle (@('-nologo') + $extensions + $defines + @("-dRuntimeMsi=$runtime", "-dAppMsi=$msi", '-out', $bundle, (Join-Path $root 'installer/Bundle.wxs')))
Run-Tool $light (@('-nologo') + $extensions + @('-out', $setup, $bundle))

$releaseName = "JAF-$version-windows-x64"
$release = Join-Path $dist $releaseName
New-Item -ItemType Directory -Path $release -Force | Out-Null
Copy-Item -LiteralPath $setup -Destination $release -Force
foreach ($name in @('README.md', 'INSTALL.md', 'THIRD_PARTY_NOTICES.md'))
{
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $release -Force
}
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $release 'LICENSE.txt') -Force
$releaseArchive = Join-Path $dist ($releaseName + '.zip')
if (Test-Path -LiteralPath $releaseArchive)
{
    Remove-Item -LiteralPath $releaseArchive
}
$releaseFiles = @('JAFSetup.exe', 'README.md', 'INSTALL.md', 'LICENSE.txt', 'THIRD_PARTY_NOTICES.md') |
    ForEach-Object { Join-Path $release $_ }
Compress-Archive -LiteralPath $releaseFiles -DestinationPath $releaseArchive
$hash = (Get-FileHash -LiteralPath $releaseArchive -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText(($releaseArchive + '.sha256'), $hash + '  ' + [IO.Path]::GetFileName($releaseArchive) + "`n", [Text.Encoding]::ASCII)
Write-Output $setup
Write-Output $releaseArchive
