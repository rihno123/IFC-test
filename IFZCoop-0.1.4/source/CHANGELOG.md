# Changelog

## 0.1.4 — network reliability and architecture hardening (protocol 2)

Not compatible with 0.1.3: both players must run 0.1.4 (clean "different version" message otherwise).

### Connection reliability and diagnostics
- Every connection attempt has a correlation id (`J<n>` joiner, `H<n>` host side); both ids are exchanged in Challenge/Hello and logged by both sides.
- Stage log with elapsed time on both sides: LISTENER_INIT/READY/FAILED, TCP_CONNECTING/CONNECTED/FAILED, TCP_ACCEPTED, CHALLENGE_SENT/RECEIVED, HELLO_SENT/RECEIVED, AUTH_OK/FAILED, WELCOME_SENT/RECEIVED, LOBBY_JOINED, REJECT_SENT/RECEIVED, HANDSHAKE_TIMEOUT, CLOSED, CANCELLED. Socket failures carry the exact `SocketError` name and code.
- The host sends Challenge from the accept thread instead of waiting for the Unity main thread, so a loading or stalled game no longer delays or times out the handshake.
- Client failures are classified (`Network`, `TransportClosed`, `HandshakeTimeout`, `ProtocolMismatch`, `Rejected`, `BadData`, `Disconnected`, `Cancelled`). The UI shows the last attempt's class.
- Timeout messages no longer blame Windows Firewall by default; they list causes in order of likelihood.
- Connection test now does an application-level probe (TCP connect + waits for the co-op Challenge), so it separates "network blocked" from "TCP works but the co-op handshake fails" and from "different version".
- Host self-test compares the in-game probe with a probe from a separate PowerShell process. The two results tell apart "blocked for the game only", "blocked for every program", and "OK", and the report names any network-filtering software it finds running.

### Firewall handling (safety)
- **Removed** the automatic deletion of existing Windows Firewall BLOCK rules (0.1.3 "FIX FIREWALL").
- New rule is narrow: this game's exe + TCP + port + Domain/Private profiles (Public only when opted in) + RemoteAddress LocalSubnet (which also covers Hamachi/ZeroTier virtual adapters), in group "IFZ Co-op".
- New REMOVE button deletes only rules in the "IFZ Co-op" group (and 0.1.x legacy rules by their exact old names, only if they have no group).
- Diagnostics are read-only. Block rules and "block all incoming connections" settings are reported for an administrator to decide; the mod does not change them.

### Resource management
- Bounded per-connection send queue (8 MB; a peer that never reads is dropped) and receive backpressure (reader pauses above 4 MB of unprocessed data).
- Pending handshake cap (16), per-address connection rate limit (10 per 10 s), per-address wrong-password lockout (5 failures → 60 s).
- Main-thread poll has a time budget (4 ms per frame).
- Close-after-flush has a hard 3 s deadline; cancel closes an in-progress connect socket immediately.
- Host stop during save packing deletes the pack when packing completes; queued not-yet-polled connections are closed on stop.
- Leftover temp packs are removed at startup.

### Architecture
- Plugin.cs split into Plugin (bootstrap), CoopConfig, StatusFeed, GameLifecycle, SessionController, SaveSyncController, DiagnosticsController and Frontend/CoopWindow (drawing only).
- Source folders: `src/Shared`, `src/Backend`, `src/Backend/Diagnostics`, `src/Integration`, `src/Frontend`.

### Tests
- The 15 original groups were kept. Groups 11, 14 and 15 were rewritten for the new APIs and stricter rules.
- 12 new regression groups (R1–R12).
- Result: 27 groups, 103 checks, 103 passed, run 3× in a row. All of these are loopback tests on one machine; see docs/TESTING.md.

### Docs
- Added CLAUDE.md, this changelog, SECURITY.md and docs/{PROJECT_STATE, ARCHITECTURE, NETWORK_PROTOCOL, KNOWN_ISSUES, TESTING, ROADMAP}.md.

## 0.1.3
Connection test with host self-test over every own address, file log with rotation, firewall fix button, UI styled after the game's HOST CAMPAIGN screen.

## 0.1.2
File logging (`BepInEx/IFZCoop/IFZCoop.log`), connect trace, Windows network-category check.

## 0.1.1
UI rework, firewall rule button.

## 0.1.0
First version: direct-IP host/join, password (HMAC challenge), chat, save transfer with SHA-256 verification.
