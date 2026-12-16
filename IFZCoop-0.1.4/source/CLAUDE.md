# CLAUDE.md — working notes for AI assistants on IFZ Co-op

Read `docs/PROJECT_STATE.md` first. It is the single source of truth for what works, what is verified and what is not.

## Ground rules
- **Continue the existing code; do not rewrite from scratch.** v0.1.3 is tagged in git (`git checkout v0.1.3`) as the recoverable baseline.
- **One DLL** (`IFZCoop.dll`, netstandard2.1, BepInEx 5 plugin). No extra runtime dependencies.
- **No gameplay sync** (squads, buildings, world state) until real two-PC connectivity is verified and recorded in PROJECT_STATE.md.
- **Never claim remote connectivity works based on localhost tests.** The test suite runs on 127.0.0.1 only.
- **Firewall code must stay narrow and reversible:** only add/remove rules in the `IFZ Co-op` group. Never delete, disable or change other rules, BLOCK rules, profiles, or security products. Diagnostics are read-only.
- **No custom cryptography.** Use the .NET primitives (HMACSHA256, RandomNumberGenerator, SslStream later).
- **No passwords or proofs in logs or diagnostic reports.** Log only "password set/none".
- **Do not touch DRM / crack / launcher components** or anything outside the plugin and its own log/temp folder.
- Keep abstractions minimal: plain classes, no DI container, no interfaces unless a test needs them.

## Layout
```
src/Shared/        Protocol.cs — frame format, message builders, limits, stage names (no Unity)
src/Backend/       Connection, HostSession, ClientSession, SavePack, FileLog (no Unity)
src/Backend/Diagnostics/  NetDiag (probes, verdicts), Diagnostics (report), FirewallScripts (PowerShell text)
src/Integration/   Unity/BepInEx side: Plugin (bootstrap), CoopConfig, StatusFeed, GameLifecycle,
                   SessionController, SaveSyncController, DiagnosticsController, GameBridge, Firewall
src/Frontend/      CoopWindow (IMGUI drawing only), UiTheme
tests/             net8.0 console test runner; compiles src/Shared + src/Backend directly
docs/              PROJECT_STATE, ARCHITECTURE, NETWORK_PROTOCOL, KNOWN_ISSUES, TESTING, ROADMAP
```
Rule: `Shared` and `Backend` never reference UnityEngine, so they are testable on plain .NET.

## Build
```
dotnet build IFZCoop.csproj -c Release -o out \
  -p:GameManaged="<game>/Infection Free Zone_Data/Managed" -p:BepInExCore="<game>/BepInEx/core"
cd tests && dotnet run -c Release
```
In the sandbox: reference stubs in `/home/claude/stubs/out`, game DLLs in `/home/claude/managed/Managed`, offline `nuget.config` (NuGet is blocked). After any change to BepInEx usage, compare member refs against the old known-good set (`/tmp/extrefs.txt`) with the refdump tool.

## When changing the protocol
Bump `Protocol.Version`, keep the version int as the first field of Challenge and Hello, update `docs/NETWORK_PROTOCOL.md`, add a test.

## When a user reports "can't connect"
Ask for both `BepInEx/IFZCoop/IFZCoop.log` files and the RUN CONNECTION TEST output from both PCs. Match lines by correlation id (`J…` joiner attempt, `H…` host connection — the host logs the joiner's id in HELLO_RECEIVED). The last stage reached tells you which layer failed (see NETWORK_PROTOCOL.md → "Reading a connection trace").
