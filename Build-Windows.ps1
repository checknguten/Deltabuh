[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$Build,
    [ValidateRange(1,2147483647)][int]$Attempt = 1,
    [string]$Archive = "$PSScriptRoot\incoming\SteamDelta-source.zip"
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $expected = 'f1b0558fa2f5c9b11bb3b2e64818bcb95d796b0d06f07fd988fcc54f3703f362'
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $expected) {
        throw 'Unexpected source revision. Verify the archive and update the pin before building.'
    }
    foreach ($dir in 'stage','source','dist') {
        if (Test-Path $dir) { throw "Use a clean checkout. $dir already exists." }
    }
    Expand-Archive -LiteralPath $Archive -DestinationPath source
    $version = ([xml](Get-Content source/Directory.Build.props -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Missing numeric product version' }
    $prefix = "SteamDelta-v$version-build$Build"
    if ($Attempt -gt 1) { $prefix += "-attempt$Attempt" }
    Copy-Item source stage -Recurse
    & .\stage\build.cmd
    if ($LASTEXITCODE) { throw "Build or tests failed ($LASTEXITCODE)" }
    New-Item -ItemType Directory dist | Out-Null
    foreach ($app in 'Client','Server') {
        $base = "stage/release/$app"
        foreach ($file in "SteamDelta.$app.exe",'coreclr.dll','README.md','Notices/Readme.txt') {
            if (!(Test-Path "$base/$file" -PathType Leaf)) { throw "Missing $app/$file" }
        }
        if (Get-ChildItem $base -Recurse -File -Include *.db,*.jinfo,*.jrepair,*.jpatch,*.pfx,*.secret) {
            throw 'Unexpected data in package'
        }
        Copy-Item "stage/release/SteamDelta-$app-win-x64.zip" "dist/$prefix-$app-win-x64.zip"
    }
    Copy-Item -LiteralPath $Archive -Destination "dist/$prefix-source.zip"
    Get-ChildItem dist/*.zip | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash $_.FullName).Hash)  $($_.Name)"
    } | Set-Content "dist/$prefix-SHA256SUMS.txt" -Encoding ascii
    if ($env:GITHUB_ACTIONS -eq 'true') { "PREFIX=$prefix" >> $env:GITHUB_ENV }
    Write-Output "Verified local packages under dist/$prefix-*"
} finally { Pop-Location }
