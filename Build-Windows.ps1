[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$Build,
    [ValidateRange(1,2147483647)][int]$Attempt = 1
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
$previousBuild = $env:SteamDeltaBuild
try {
    foreach ($dir in 'stage','source','dist') {
        if (Test-Path $dir) { throw "Use a clean checkout. $dir already exists." }
    }
    $changes = git status --porcelain
    if ($LASTEXITCODE -or $changes) { throw "Package only a clean committed Git checkout." }
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Missing numeric product version' }
    $env:SteamDeltaBuild = "build$Build"
    if ($Attempt -gt 1) { $env:SteamDeltaBuild += "-attempt$Attempt" }
    $prefix = "SteamDelta-v$version-$env:SteamDeltaBuild"
    New-Item -ItemType Directory dist | Out-Null
    # Export once. The clean source artifact and both builds use this exact tree.
    $archive = "dist/$prefix-source.zip"
    git archive --format=zip -o $archive HEAD
    if ($LASTEXITCODE) { throw "Cannot export the source revision." }
    Expand-Archive -LiteralPath $archive -DestinationPath source
    Copy-Item source stage -Recurse -Force
    & .\stage\build.cmd
    if ($LASTEXITCODE) { throw "Build or tests failed ($LASTEXITCODE)" }
    foreach ($app in 'Client','Server') {
        $base = "stage/release/$app"
        foreach ($file in "SteamDelta.$app.exe","SteamDelta.$app.dll",'coreclr.dll','README.md','Notices/Readme.txt') {
            if (!(Test-Path "$base/$file" -PathType Leaf)) { throw "Missing $app/$file" }
        }
        if (Get-ChildItem $base -Recurse -File -Include *.db,*.jinfo,*.jcheck,*.jrepair,*.jpatch,*.pfx,*.secret,account.bin,server.json) {
            throw 'Unexpected data in package'
        }
        $product = (Get-Item "$base/SteamDelta.$app.dll").VersionInfo.ProductVersion
        if ($product -ne "$version+$env:SteamDeltaBuild") { throw "Unexpected $app version $product" }
        Copy-Item "stage/release/SteamDelta-$app-win-x64.zip" "dist/$prefix-$app-win-x64.zip"
    }
    Get-ChildItem dist/*.zip | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash $_.FullName).Hash)  $($_.Name)"
    } | Set-Content "dist/$prefix-SHA256SUMS.txt" -Encoding ascii
    if ($env:GITHUB_ACTIONS -eq 'true') { "PREFIX=$prefix" >> $env:GITHUB_ENV }
    Write-Output "Verified local packages under dist/$prefix-*"
} finally {
    $env:SteamDeltaBuild = $previousBuild
    Pop-Location
}
