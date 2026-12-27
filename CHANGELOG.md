# Change log

## 1.2.8

- Resolve compatible Windows depots per product from active packages and individual access checks before requiring public manifests. Retry incomplete metadata and distinguish transient errors from denials.
- Review exact manifests, sizes, shared providers, exclusions and validated edition choices. Keep selected DLC and request owners pinned across restarts.
- Require verified content at the planned destination for an installed ACF. Recheck existing outputs at queue execution. Reuse eligibility checks on subsequent Client exports, updates, checklists and repairs.
- Track the solution directly on main. Build both programs and matching source from the same commit, retaining run and retry numbering.
- The SHA-256 verified 1.2.7 baseline passed 145 checks. The 1.2.8 Linux cross-build with .NET SDK 8.0.428 passed 180 checks and published both self-contained win-x64 targets. See the matching Windows workflow for native results. No live Steam transfer was run.

## Build infrastructure for 1.2.7

Added a pinned-source Windows build, synthetic tests, separate numbered Client, Server and source artifacts, local SHA-256 manifests and maintenance instructions. The original transfer branch and application code are unchanged.
