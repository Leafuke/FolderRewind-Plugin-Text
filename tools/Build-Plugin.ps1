[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Provenance,
    [string]$NuGetConfig = "$PSScriptRoot/../NuGet.Config",
    [string]$PackageCache,
    [string]$OutputDirectory = "$PSScriptRoot/../artifacts/packages"
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$NuGetConfig = (Resolve-Path -LiteralPath $NuGetConfig).Path
$contract = Get-Content -Raw -LiteralPath $Provenance | ConvertFrom-Json
$manifest = Get-Content -Raw -LiteralPath "$root/TextRewind/manifest.json" | ConvertFrom-Json
if ($manifest.settingsSchema -cne 'settings.schema.json') { throw 'Unexpected plugin settings path.' }
$settings = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText("$root/TextRewind/settings.schema.json"))
try {
    if ($settings.RootElement.GetProperty('schemaVersion').GetInt32() -ne 1 -or
        $settings.RootElement.GetProperty('settings').ValueKind -ne [Text.Json.JsonValueKind]::Array) {
        throw 'Host plugin settings must declare schemaVersion 1 and a settings array.'
    }
} finally { $settings.Dispose() }
$version = $manifest.version
$api = "$($manifest.pluginApi.major).$($manifest.pluginApi.minor)"
if ($contract.packageId -cne 'FolderRewind.Plugin.Abstractions' -or $contract.version -cne "$api.0" -or $contract.apiVersion -cne $api) { throw 'Manifest and SDK provenance differ.' }
if ($contract.sourceDigestSha256 -notmatch '^[0-9A-Fa-f]{64}$' -or $contract.sourceCommit -notmatch '^[0-9A-Fa-f]{40}$') { throw 'Missing SDK source identity.' }
$out = [IO.Path]::GetFullPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($out)
$cacheBefore = $env:NUGET_PACKAGES
Push-Location $root
try {
    if ($PackageCache) { $env:NUGET_PACKAGES = [IO.Path]::GetFullPath($PackageCache) }
    & dotnet restore FolderRewind-Plugin-Text.slnx --configfile $NuGetConfig -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Restore failed.' }
    $assets = Get-Content -Raw TextRewind/obj/project.assets.json | ConvertFrom-Json -AsHashtable
    $sdkLib = $assets.libraries["FolderRewind.Plugin.Abstractions/$($contract.version)"]
    if (!$sdkLib) { throw 'Resolved SDK differs from provenance.' }
    $folder = @($assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $sdkLib.path } | Where-Object { Test-Path -LiteralPath $_ -PathType Container })[0]
    $pkg = Join-Path $folder "folderrewind.plugin.abstractions.$($contract.version).nupkg"
    if ((Get-FileHash -LiteralPath $pkg).Hash -ine $contract.packageSha256 -or
        (Get-FileHash -LiteralPath "$folder/lib/net10.0/FolderRewind.Plugin.Abstractions.dll").Hash -ine $contract.assemblySha256) { throw 'Resolved nupkg or DLL digest mismatch.' }
    & dotnet test FolderRewind-Plugin-Text.slnx -c Release --no-restore --filter 'TestCategory!=PerformanceBenchmark'
    if ($LASTEXITCODE) { throw 'Plugin tests failed.' }
    $bin = "$root/TextRewind/bin/Release/net10.0"
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo("$bin/TextRewind.dll").ProductVersion.Split('+')[0] -cne $version) { throw 'Plugin assembly and manifest versions differ.' }
    $package = Join-Path $out "TextRewind-$version.frplugin"
    $temporary = $package + "." + [guid]::NewGuid().ToString('N') + ".tmp"
    try {
        $zip = [IO.Compression.ZipFile]::Open($temporary,'Create')
        try {
            $inventory = @('TextRewind.dll','DiffPlex.dll','DiffPlex-LICENSE.txt','manifest.json','settings.schema.json')
            foreach ($file in $inventory) {
                $entry = $zip.CreateEntry($file,'Optimal')
                $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
                $stream = $entry.Open()
                try { $input = [IO.File]::OpenRead("$bin/$file"); try { $input.CopyTo($stream) } finally { $input.Dispose() } } finally { $stream.Dispose() }
            }
            $entry = $zip.CreateEntry('contract-source.json','Optimal')
            $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $stream = $entry.Open()
            try { $stream.Write([Text.Encoding]::UTF8.GetBytes(($contract | Select-Object packageId,version,apiVersion,assemblyVersion,sourceState,sourceCommit,sourceDigestSha256,packageSha256,assemblySha256 | ConvertTo-Json -Compress))) } finally { $stream.Dispose() }
        } finally { $zip.Dispose() }
        [IO.File]::Move($temporary,$package,$true)
    } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
    $hash = (Get-FileHash -LiteralPath $package).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$package.sha256","$hash  $([IO.Path]::GetFileName($package))" + [Environment]::NewLine)
    Write-Output "$package $hash"
} finally { Pop-Location; $env:NUGET_PACKAGES = $cacheBefore }
