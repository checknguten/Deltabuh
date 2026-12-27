[CmdletBinding()]
param([Parameter(Mandatory)][string]$Prefix)
$ErrorActionPreference = 'Stop'
# CI only. Each runner has a fresh profile. Launch and close without signing in.
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Run this smoke test in a disposable Actions job.' }
foreach ($app in 'Client','Server') {
    $dir = Join-Path $env:RUNNER_TEMP "$Prefix-$app"
    Expand-Archive "dist/$Prefix-$app-win-x64.zip" $dir
    $exe = Get-ChildItem $dir -Filter "SteamDelta.$app.exe" -File -Recurse
    if (@($exe).Count -ne 1) { throw "Missing or ambiguous $app executable" }
    $process = Start-Process $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru
    try {
        $limit = [DateTime]::UtcNow.AddSeconds(35)
        do {
            Start-Sleep -Milliseconds 250
            $process.Refresh()
            if ($process.HasExited) { throw "$app exited during startup" }
        } until ($process.MainWindowTitle.StartsWith("SteamDelta $app ") -or [DateTime]::UtcNow -gt $limit)
        if (!$process.MainWindowTitle.StartsWith("SteamDelta $app ")) { throw "$app startup timed out" }
        Write-Output "Opened $($process.MainWindowTitle)"
        if (!$process.CloseMainWindow() -or !$process.WaitForExit(15000) -or $process.ExitCode -ne 0) {
            throw "$app did not shut down cleanly"
        }
        Write-Output "PASS  $app portable startup and shutdown"
    } finally {
        if (!$process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
}
