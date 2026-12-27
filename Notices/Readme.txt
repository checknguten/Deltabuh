SteamDelta uses unmodified, separately replaceable runtime libraries.

Both apps
* .NET 8 and Windows Desktop Runtime, Microsoft and .NET Foundation, MIT.
  https://github.com/dotnet/runtime and https://github.com/dotnet/winforms
* Lucide 0.468.0 icons (recolored and rasterized), ISC and Feather MIT.
  https://github.com/lucide-icons/lucide

Server only
* SteamKit2 3.4.0, Ryan Stecker and SteamRE Team, LGPL 2.1.
  Corresponding source https://github.com/SteamRE/SteamKit/tree/3.4.0
  You may replace the DLL and reverse engineer for debugging modifications.
* protobuf-net and protobuf-net.Core 3.2.56, Apache 2.0.
  https://github.com/protobuf-net/protobuf-net
* ZstdSharp.Port 0.8.7, MIT. https://github.com/oleg-st/ZstdSharp
* System.IO.Hashing 10.0.1 and System.Security.Cryptography.ProtectedData
  8.0.0, MIT. https://github.com/dotnet/runtime

See adjacent files for license terms. SteamRE/DepotDownloader served as a
protocol workflow reference. No DepotDownloader code is included.
Steam is a trademark of Valve Corporation. SteamDelta is independent.
