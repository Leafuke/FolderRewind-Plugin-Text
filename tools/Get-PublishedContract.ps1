[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$HostRoot,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$hostRepo = (Resolve-Path -LiteralPath $HostRoot).Path
. (Join-Path $hostRepo 'scripts/release/PluginContractEvidence.ps1')
$manifest = Get-Content -Raw -LiteralPath "$PSScriptRoot/../TextRewind/manifest.json" | ConvertFrom-Json
$api = "$($manifest.pluginApi.major).$($manifest.pluginApi.minor)"
if ($api -cnotmatch '^3\.\d+$') { throw 'Invalid Plugin API version.' }
$version = "$api.0"
$root = [IO.Path]::GetFullPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($root)
$url = "https://api.nuget.org/v3-flatcontainer/folderrewind.plugin.abstractions/$version/folderrewind.plugin.abstractions.$version.nupkg"
$package = Join-Path $root "FolderRewind.Plugin.Abstractions.$version.nupkg"
Invoke-WebRequest -Uri $url -OutFile $package
dotnet nuget verify $package --all
if ($LASTEXITCODE) { throw 'NuGet signature verification failed.' }
$metadata = Read-ApiPackage $package
$commit = $metadata.sourceCommit
if ($metadata.version -cne $version -or $commit -cnotmatch '^[a-f0-9]{40}$') {
    throw 'The SDK does not identify the expected version and source commit.'
}
git -C $hostRepo merge-base --is-ancestor $commit HEAD
if ($LASTEXITCODE) { throw 'SDK source commit is not in the checked-out Host release history.' }
$source = Get-ApiSourceEvidence $hostRepo $commit 'src/FolderRewind.Plugin.Abstractions'
[ordered]@{
    packageId = 'FolderRewind.Plugin.Abstractions'
    version = $version
    apiVersion = $api
    assemblyVersion = '3.0.0.0'
    sourceState = 'committed'
    sourceCommit = $commit
    sources = $source.sources
    sourceDigestSha256 = $source.digest
    packageSource = $url
    packageSha256 = (Get-FileHash -LiteralPath $package).Hash.ToLowerInvariant()
    assemblySha256 = $metadata.assemblySha256
} | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 -LiteralPath (Join-Path $root 'contract.json')
