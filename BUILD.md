# Build SteamDelta for Windows x64

The tracked .NET 8 solution in this checkout is the source of truth. Start with a clean checkout, Git, PowerShell 7, the .NET 8 SDK and NuGet access. Use an unused positive build number for a local package. GitHub Actions uses the SteamDelta Windows run number and appends `-attemptN` after the first attempt.

```powershell
./Build-Windows.ps1 -Build 3
```

The script uses `git archive HEAD` to capture the committed tree including the workflow, documentation and notices. It expands the archive into `source`, runs `build.cmd` in a separate `stage` copy, checks the product version and required files, and writes numbered self-contained Client, Server and source ZIPs and SHA-256 sums in `dist`. Use a fresh checkout for each package. The version comes from Directory.Build.props and the assembly informational version includes the build identifier.

For a development build, or from the extracted source ZIP without Git, run `build.cmd`. To repeat only the offline suite run `dotnet run --project Tests -c Release`. Tests use synthetic manifests and a temporary directory. They require no Steam account. For cross-compilation, use the .NET 8 SDK and the restore, Release build and publish commands in build.cmd. Windows is required to exercise the UI.

[Windows runs](../../actions/workflows/windows.yml) use Windows Server 2022 and launch and close both extracted portable applications on a fresh runner without signing in. Download the three matching artifacts from one successful run. CI zips folder contents directly, so compare those downloads with the Actions artifact digests. The sums under dist apply to the local ZIPs.

## Historical source

The original 1.2.7 [source ZIP](https://github.com/checknguten/Deltabuh/blob/10f2f770aa02675b8295b91f318a3dd4804c9b48/SteamDelta-source.zip) had SHA-256 `f1b0558fa2f5c9b11bb3b2e64818bcb95d796b0d06f07fd988fcc54f3703f362`. It supplied the baseline for 1.2.8. Leave transfer branches and previous releases intact.
