@echo off
setlocal
cd /d "%~dp0"
dotnet restore SteamDelta.sln || exit /b 1
dotnet build SteamDelta.sln -c Release --no-restore || exit /b 1
dotnet run --project Tests -c Release --no-build || exit /b 1
for %%P in (Client Server) do (
    dotnet publish %%P\%%P.csproj -c Release -r win-x64 --self-contained true --no-build -o release\%%P || exit /b 1
    xcopy Notices release\%%P\Notices\ /E /I /Y >nul || exit /b 1
    copy /Y README.md release\%%P\ >nul || exit /b 1
    powershell -NoProfile -Command "Compress-Archive -Path 'release\%%P' -DestinationPath 'release\SteamDelta-%%P-win-x64.zip' -Force" || exit /b 1
)
echo Portable builds are in release\
