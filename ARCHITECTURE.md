# Source map

The tracked solution builds two portable WinForms programs. The offline Client reads local Steam installations and applies verified updates. The Server manages SteamKit2 sessions, product metadata and a persistent queue. The programs exchange files manually. UI contains shared resources and Notices travels with both applications.

## Windows full installations

1. Server/Steam.cs reads current product information, active licenses and package grants. It keeps keys, tokens and package membership out of the installation plan. Incomplete package snapshots are retried.
2. Catalog and FullInstall filter Windows candidates, resolve eligibility for the base and each selected DLC, and validate exact public manifests. Shared installs become provider references. Steam checks keys again when resolving a plan, including on resume.
3. Core/Plan.cs deduplicates chunks and rejects conflicting files. FullInstall can propose two separately granted alternatives after a file conflict only if both plans validate with every other depot retained. The user must choose. Installed-set checks repeat eligibility and conflict checks before accepting an alternative exclusion.
4. Server/Store.cs pins the chosen build, manifests, DLC and request owners. Core/CleanDownload.cs resumes a fingerprinted tree, checks every file hash and publishes to a new directory. Its completion result binds the installed ACF to that plan and destination. Planning exports have only staged targets.
5. Core/Game.cs imports the completed ACF and exports .jinfo. Package, Repair and Apply support .jcheck, .jrepair and .jpatch. SteamSync and Rediscovery remain separate, explicit operations with closed-Steam checks and backups.

Tests/Program.cs exercises these boundaries with synthetic metadata and disposable files.
