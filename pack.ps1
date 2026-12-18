# Builds the plugin and publishes it as a Jellyfin plugin repository.
#
#   .\pack.ps1 -Version 1.5.0.0 -Changelog "What changed"
#       GitHub (default): writes dist\lanradio_<version>.zip and adds the version to manifest.json
#       in the repo root. Commit and push both; Jellyfin installs from
#       https://raw.githubusercontent.com/<owner>/<repo>/<branch>/manifest.json
#
#   .\pack.ps1 -Local -Version 1.5.0.0
#       Local test repo: writes .\repo (served by .\serve.ps1) using this PC's LAN IP.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Changelog = "",
    [string]$TargetAbi = "12.4.0.0",
    [string]$GitHubRepo = "Geostedman/LANRadio",
    [string]$Branch = "main",
    [switch]$Local,
    [string]$RepoUrl,
    [int]$Port = 8765
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$proj = Join-Path $root "Jellyfin.Plugin.LanRadio"
$guid = "8f3b2c1e-5a7d-4e2f-9b6c-0d4a1e7f3c92"
$owner = $GitHubRepo.Split('/')[0]
$description = "Host live, synchronized audio and video stations that anyone on your LAN can tune into from a web page."
$overview = "Shared LAN radio / TV stations from your playlists, albums, audiobooks and videos."

if ($Local) {
    $outDir = Join-Path $root "repo"
    $manifestPath = Join-Path $outDir "manifest.json"
    if (-not $RepoUrl) {
        $ip = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.PrefixOrigin -in 'Dhcp','Manual' -and $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254*' } | Select-Object -First 1).IPAddress
        $RepoUrl = "http://${ip}:$Port"
    }
    $baseUrl = $RepoUrl
    $imageUrl = "$baseUrl/lanradio.png"
} else {
    $outDir = Join-Path $root "dist"
    $manifestPath = Join-Path $root "manifest.json"
    $baseUrl = "https://raw.githubusercontent.com/$GitHubRepo/$Branch/dist"
    $imageUrl = "https://raw.githubusercontent.com/$GitHubRepo/$Branch/assets/lanradio.png"
}

$dotnet = if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") { "$env:USERPROFILE\.dotnet\dotnet.exe" } else { "dotnet" }
& $dotnet build $proj -c Release "-p:AssemblyVersion=$Version" "-p:FileVersion=$Version" | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$stage = Join-Path $env:TEMP "lanradio-stage"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory $stage | Out-Null
Copy-Item (Join-Path $proj "bin\Release\net10.0\Jellyfin.Plugin.LanRadio.dll") $stage

# Tile picture: in the package for the installed plugin, and by URL for the catalog.
$image = "lanradio.png"
Copy-Item (Join-Path $root "assets\$image") $stage

$timestamp = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
if (-not $Changelog) { $Changelog = "Version $Version" }
$meta = [ordered]@{
    category = "General"; changelog = $Changelog; description = $description; guid = $guid
    name = "LAN Radio"; overview = $overview; owner = $owner; targetAbi = $TargetAbi
    timestamp = $timestamp; version = $Version; status = "Active"; autoUpdate = $true; imagePath = $image; assemblies = @()
}
$meta | ConvertTo-Json | Set-Content (Join-Path $stage "meta.json") -Encoding utf8

New-Item -ItemType Directory $outDir -Force | Out-Null
if ($Local) { Copy-Item (Join-Path $root "assets\$image") $outDir }
$zipName = "lanradio_$Version.zip"
$zip = Join-Path $outDir $zipName
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
$md5 = (Get-FileHash $zip -Algorithm MD5).Hash.ToLowerInvariant()

$entry = [ordered]@{
    version = $Version; changelog = $Changelog; targetAbi = $TargetAbi
    sourceUrl = "$baseUrl/$zipName"; checksum = $md5; timestamp = $timestamp
}

# Keep earlier versions listed (newest first) so Jellyfin can still offer them.
$versions = @($entry)
if (-not $Local -and (Test-Path $manifestPath)) {
    $old = Get-Content $manifestPath -Raw | ConvertFrom-Json
    $versions += @($old[0].versions | Where-Object { $_.version -ne $Version })
}

$manifest = @(
    [ordered]@{
        guid = $guid; name = "LAN Radio"; description = $description; overview = $overview
        owner = $owner; category = "General"; imageUrl = $imageUrl
        versions = $versions
    }
)
ConvertTo-Json -InputObject $manifest -Depth 5 | Set-Content $manifestPath -Encoding utf8
if ($Local) {
    Write-Host "Local repository ready: $baseUrl/manifest.json"
} else {
    Write-Host "Packed $zipName. Commit manifest.json and dist\$zipName, push, and Jellyfin can install from:"
    Write-Host "  https://raw.githubusercontent.com/$GitHubRepo/$Branch/manifest.json"
}
