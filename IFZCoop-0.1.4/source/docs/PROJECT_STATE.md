# Project state — IFZ Co-op 0.1.4 (2026-12-16)

## Verified
| What | How | Result |
|---|---|---|
| Mod DLL builds against the game's Managed DLLs and BepInEx 5.4.23.4 refs | `dotnet build`, netstandard2.1 | OK, 0 errors |
| BepInEx API surface matches what a known-working BepInEx 5 mod uses | metadata member-ref comparison | Only new refs: `ConfigEntry<int/string>.set_Value` (same generic method) |
| Protocol, sessions, save transfer, limits, cleanup | 27 test groups / 103 checks on loopback (net8.0) | 103/103 passed, 3 consecutive runs |
| Firewall scripts are narrow and never remove foreign/BLOCK rules | text-level tests on the generated PowerShell | passed |

## NOT verified
- **Real host ↔ client connection between two PCs (Hamachi, ZeroTier or LAN).** This has never succeeded in the field. Last field report (0.1.3): on the host PC, the game answers on 127.0.0.1 but connections to its own Hamachi, ZeroTier and Wi-Fi addresses time out. There is no incoming connection in the host log. Allow rules exist, no block rules were found, and Defender is the only antivirus.
- The mod running in-game on Unity Mono: UI, PowerShell elevation, the outside-process probe. 0.1.3's UI ran in the field, but 0.1.4's split UI has not been run in the game yet.
- Save loading on the joiner from a received save (`SaveValidator.TryRun` path) has not been tested end-to-end in the game.
- Behaviour under real packet loss or latency.

## Next decision point
Get the 0.1.4 RUN CONNECTION TEST report from the **host** PC. Its first line will be one of:
- `BLOCKED FOR THE GAME ONLY` → something filters by program (firewall rule set, per-app filter); the report lists candidates.
- `BLOCKED FOR ALL PROGRAMS` → a filter driver or VPN client blocks inbound traffic on non-loopback addresses for everyone; the report names detected tools.
- `READY` → the host side is fine. Next, run the joiner's test and compare the correlation IDs in both logs.

Gameplay sync (squads, buildings, world) stays **blocked** until a real two-PC join succeeds and is recorded here.

## Feature status
| Feature | Status |
|---|---|
| Host / join by IP, password | implemented, loopback-tested |
| Chat | implemented, loopback-tested |
| Save transfer (pack, chunked, SHA-256, unpack) | implemented, loopback-tested |
| Load received save on joiner | implemented, not field-tested |
| Connection diagnostics & firewall helper | implemented, PowerShell parts untested on Windows from this build |
| Gameplay synchronisation | **not started (blocked)** |
