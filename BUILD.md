# Windows build

Use a fresh checkout, Windows x64, PowerShell 7 and the .NET 8 SDK. Download only [the pinned source ZIP](https://github.com/checknguten/Deltabuh/blob/10f2f770aa02675b8295b91f318a3dd4804c9b48/SteamDelta-source.zip). Run the following in the checkout, adjusting the path and the build number.

```powershell
./Build-Windows.ps1 -Build 1 -Archive C:\Downloads\SteamDelta-source.zip
```

The script verifies the SHA-256 pin before extraction. It retains a clean source copy and runs the existing build.cmd in a separate directory. That command restores, builds, runs the test executable and publishes two self-contained applications. Inspect dist for numbered ZIPs and their checksums. Use a fresh directory for the next run.

CI creates a fresh Windows Server 2022 runner. Download all three matching artifacts from one successful run. Extract each Windows ZIP into its own empty folder. CI packages the directory contents directly, so the local ZIP checksums apply only to the local files. The new CI sequence starts at build 1. Old transfer jobs have separate numbering. Reruns add an attempt suffix.

For an approved source update, change the checkout commit and archive SHA-256 together, verify the project and notice paths, then run both application checks. Never use a transfer job as evidence of compilation.
