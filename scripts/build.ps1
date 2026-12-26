# PowerShell 7. All fetched tools live in .tools, beside the sources.
[CmdletBinding()]
param([switch]$Test, [switch]$Offline, [switch]$Package)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath (Split-Path $PSScriptRoot)
$root = (Get-Location).Path
$tools = Join-Path $root '.tools'
New-Item -ItemType Directory -Force -Path $tools, '.tools/bootstrap', 'build/checks', 'build/publish', 'dist' | Out-Null

function Expand-HubDependency([string]$Url, [string]$File, [string]$Digest, [string]$Destination, [string]$Algorithm = 'SHA256') {
    $archive = Join-Path $tools $File
    if (-not (Test-Path -LiteralPath $archive)) {
        if ($Offline) { throw "Missing local dependency: $File" }
        & curl.exe --fail --location --show-error --silent --retry 2 --max-time 900 $Url -o "$archive.part"
        if ($LASTEXITCODE) { throw "Download failed for $File" }
        Move-Item -LiteralPath "$archive.part" -Destination $archive
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm $Algorithm).Hash -ne $Digest) {
        throw "Check the source and digest of $archive"
    }
    $out = Join-Path $tools $Destination
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    & tar.exe -xf $archive -C $out
    if ($LASTEXITCODE) { throw "Extraction failed for $File" }
}

$env:DOTNET_ROOT = Join-Path $tools 'sdk'
$env:DOTNET_CLI_HOME = Join-Path $tools 'home'
$env:NUGET_PACKAGES = Join-Path $tools 'nuget'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) {
    Expand-HubDependency 'https://dotnetcli.blob.core.windows.net/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip' 'sdk-10.zip' '0f6f74b00a3a610520f722ae54ef00fdd5039df797eae23f42ed705a0d7d156759ca4aedbf888f5039d60d75e9a547e330e03e3f73a567a06c519fb09237c282' 'sdk' 'SHA512'
}
if ((& $dotnet --version) -ne '10.0.405') { throw 'Unexpected SDK version' }
Expand-HubDependency 'https://www.python.org/ftp/python/3.13.17/python-3.13.17-embed-amd64.zip' 'python-embed.zip' '9e35319bffedab8b36ad44d8f377cb4f1733bcec257a0b6d04d94f01486ddb38' 'analysis'
Expand-HubDependency 'https://files.pythonhosted.org/packages/ba/7b/5504f91c9c2733f693d7759e50ede5d27119d4da7e5836c46d3b5ff81d56/packaging-26.4-py3-none-any.whl' 'packaging.whl' '81383611a09c1bc0b08b76e0fd5829d7c6824c65b27a6aee339da133f4233ea2' 'analysis'

Expand-HubDependency 'https://files.pythonhosted.org/packages/bf/58/06a44d31faa6c149eb8ff52b5f8788a1a7ab49a99600d648c49c96d0f53d/uv-0.14.0-py3-none-win_amd64.whl' 'bootstrap/uv.whl' 'bf2aa77b0798ddc74520593c4a89f37deca603761eec08a792587a934f42ecb3' 'bootstrap'
$python = Join-Path $tools 'bootstrap/python.zip'
if (-not (Test-Path -LiteralPath $python)) {
    if ($Offline) { throw 'Missing local Python archive' }
    & curl.exe -fsSL --retry 2 --max-time 900 'https://api.nuget.org/v3-flatcontainer/python/3.13.17/python.3.13.17.nupkg' -o "$python.part"
    if ($LASTEXITCODE) { throw 'Runtime download failed' }
    Move-Item -LiteralPath "$python.part" -Destination $python
}
if ((Get-FileHash -LiteralPath $python).Hash -ne 'dce409744b088f94c6e37ba41f8100c384c27e029e843237364c602d30d475e5') { throw 'Runtime checksum mismatch' }
function Get-HubArchive([string]$Name, [string]$Url, [string]$Hash) {
    $path = Join-Path $tools "bootstrap/$Name.zip"
    if (-not (Test-Path -LiteralPath $path)) {
        if ($Offline) { throw "Missing local dependency: $Name" }
        & curl.exe -fsSL --retry 2 --max-time 900 $Url -o "$path.part"
        if ($LASTEXITCODE) { throw "Download failed for $Name" }
        if ((Get-FileHash -LiteralPath "$path.part").Hash -ne $Hash) { throw "Checksum mismatch for $Name" }
        Move-Item -LiteralPath "$path.part" -Destination $path
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $Hash) { throw "Checksum mismatch for $Name" }
}
Get-HubArchive python312 'https://api.nuget.org/v3-flatcontainer/python/3.12.10/python.3.12.10.nupkg' '0eb85c2dfccccf1b17352de4c397f69194035b7d37149eacc16f1147d93de3b8'
Get-HubArchive core 'https://codeload.github.com/Comfy-Org/ComfyUI/zip/refs/tags/v0.41.0' '6c7b57d07aa2f54300676adb046680e25d41a4138d05e1dc6cafac7cc6c7bae3'
Get-HubArchive gguf 'https://codeload.github.com/city96/ComfyUI-GGUF/zip/6ea2651e7df66d7585f6ffee804b20e92fb38b8a' 'aad273a0b774684285b4496f6edff7e2293bd29d71ef89926d6861bfdf4947ac'
Get-HubArchive scripts 'https://codeload.github.com/pythongosssss/ComfyUI-Custom-Scripts/zip/609f3afaa74b2f88ef9ce8d939626065e3247469' 'c82b520f2a1eb769742ea1c385d2c3522257a8b6a732f7def128871352334337'
$project = 'src/Desktop/Hub.csproj'
$source = if ($Offline) { $env:NUGET_PACKAGES } else { 'https://api.nuget.org/v3/index.json' }
& $dotnet restore $project --locked-mode --source $source
if ($LASTEXITCODE) { throw 'NuGet restore failed' }
$dist = Join-Path $root 'build/publish/ComfyUI-Hub'
$app = Join-Path $dist 'app'
foreach ($path in @($root, "$root/build", "$root/build/publish", $dist, $app)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to publish through an indirect path: $path"
    }
}
if (Test-Path -LiteralPath $dist) {
    $unexpected = Get-ChildItem -LiteralPath $dist -Force | Where-Object Name -NotIn @('app','ComfyUI.Hub.exe','使用说明.md')
    if ($unexpected) { throw "The publish directory contains local files. Preserve them in place and use a clean publish directory." }
}
& $dotnet publish $project -c Release --no-restore -o $app -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE) { throw 'Publish failed' }
# The official apphost resolves the managed DLL relative to the root executable.
# Keep the .NET runtime, language resources and both Python distributions together.
$generatedHost = Join-Path $app 'ComfyUI.Hub.exe'
Move-Item -LiteralPath $generatedHost -Destination (Join-Path $root 'build/obj/published-host.exe') -Force
$hostTemplate = Get-ChildItem -LiteralPath "$env:DOTNET_ROOT/packs/Microsoft.NETCore.App.Host.win-x64" -Recurse -File -Filter apphost.exe | Select-Object -First 1
[void][Reflection.Assembly]::LoadFrom("$env:DOTNET_ROOT/sdk/10.0.405/Microsoft.NET.HostModel.dll")
$temporaryHost = Join-Path $root ('build/obj/' + [guid]::NewGuid().ToString('N') + '.exe')
[Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost(
    $hostTemplate.FullName, $temporaryHost, 'app\ComfyUI.Hub.dll', $true, "$app/ComfyUI.Hub.dll")
Move-Item -LiteralPath $temporaryHost -Destination (Join-Path $dist 'ComfyUI.Hub.exe') -Force
foreach ($dep in 'communitytoolkit.mvvm/8.4.2','wpf-ui/4.3.0','wpf-ui.abstractions/4.3.0',
                 'microsoft.netcore.app.runtime.win-x64/10.0.16','microsoft.windowsdesktop.app.runtime.win-x64/10.0.16') {
    $folder = Join-Path $env:NUGET_PACKAGES $dep
    $notices = Join-Path $app "notices/$dep"
    New-Item -ItemType Directory -Path $notices -Force | Out-Null
    Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match '^(LICENSE|ThirdPartyNotices)' |
        Copy-Item -Destination $notices
}
Copy-Item -LiteralPath 'docs/使用说明.md' -Destination $dist
if ($Test) {
    & .tools/analysis/python.exe -I -B -X utf8 tests/verify_downloads.py
    if ($LASTEXITCODE) { throw 'Download checks failed' }
    & .tools/analysis/python.exe -I -B -X utf8 tests/verify_releases.py
    if ($LASTEXITCODE) { throw 'Version and snapshot checks failed' }
    & .tools/analysis/python.exe -I -B -X utf8 tests/verify_batch.py
    if ($LASTEXITCODE) { throw 'Workflow batch checks failed' }
    & .tools/analysis/python.exe -I -B -X utf8 tests/verify_resources.py
    if ($LASTEXITCODE) { throw 'Shared repository and isolation checks failed' }
    & .tools/analysis/python.exe -I -B -X utf8 tests/verify_workflow_index.py
    if ($LASTEXITCODE) { throw 'Workflow index and slim copy checks failed' }
    & .tools/analysis/python.exe -I -B -X utf8 tests/verify_snapshot_copy.py
    if ($LASTEXITCODE) { throw 'Snapshot recovery and copy checks failed' }
    & .tools/analysis/python.exe -I -B -X utf8 tests/verify_inventory.py "$dist/ComfyUI.Hub.exe"
    if ($LASTEXITCODE) { throw 'Inventory checks failed' }
}
if ($Package) {
    & .tools/analysis/python.exe -I -B -X utf8 scripts/package.py
    if ($LASTEXITCODE) { throw 'Packaging checks failed' }
}
Write-Output "$dist/ComfyUI.Hub.exe"
