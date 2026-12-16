# Testing

## 1. Automated tests (one machine, loopback only)
```
cd tests
dotnet run -c Release
```
The runner (net8.0) compiles `src/Shared` and `src/Backend` directly and drives real TCP sockets on **127.0.0.1**.

**What this proves:** protocol logic, handshake ordering, limits, cleanup and save integrity on one machine.
**What it does not prove:** that two PCs can reach each other over Hamachi, ZeroTier or a LAN, or anything about Windows Firewall, filter drivers, routing or the game's Mono runtime.

### Result for 0.1.4 (2026-12-16, Linux sandbox, .NET 8)
**27 groups, 103 checks: 103 passed, 0 failed.** The same result in 3 consecutive runs.

| Group | Checks | Group | Checks |
|---|---|---|---|
| 1 join without password | 4 | R1 delayed handshake (host main thread stalled 5 s) | 3 |
| 2 password | 3 | R2 TCP ok + handshake fails (silent / closes / old protocol / junk) | 5 |
| 3 version mismatch, full server | 3 | R3 cancelled connects, 20 rapid connect/cancel cycles, leak check | 4 |
| 4 chat, rich text stripped | 2 | R4 host shutdown during 30 concurrent accepts, port reusable | 4 |
| 5 save transfer before join | 3 | R5 host shutdown during packing, no orphan pack | 2 |
| 6 save shared after join, re-share | 2 | R6 15 host/join/chat/leave cycles, leak check | 2 |
| 7 malicious pack paths | 6 | R7 slow client: paced transfer, others unaffected, drop at queue limit | 4 |
| 8 connect failures fast and explained | 2 | R8 receive backpressure bounded while main thread stalls | 2 |
| 9 garbage and slow clients | 3 | R9 pending-handshake cap, Busy reject, per-address rate limit | 4 |
| 10 frozen game not kicked, host stop reported | 2 | R10 7 kinds of malformed messages contained | 8 |
| 11 joiner verdicts (no default firewall blame) | 9 | R11 cleanup: threads, sockets, partial downloads | 4 |
| 12 connection test, both roles | 4 | R12 wrong-password lockout | 1 |
| 13 connect trace and log format | 3 | | |
| 14 host verdicts (incl. the 0.1.3 field case) | 7 | | |
| 15 firewall scripts narrow and reversible | 7 | | |
| **Original groups 1–15** | **60** | **Regression R1–R12** | **43** |

Leak checks use `Connection.LiveThreads` / `Connection.OpenSockets` and `HostSession.GetStats()`.

## 2. Build verification
- `dotnet build IFZCoop.csproj` against the game's Managed DLLs: 0 errors.
- Metadata check: BepInEx assembly ref 5.4.23.4. All member refs except `ConfigEntry<T>.set_Value` for int/string also appear in a known-working BepInEx 5 mod.

## 3. Manual tests on one Windows PC (to do in the field)
1. Start the game; the F8 window opens. The log has `IFZ Co-op 0.1.4 (protocol 2) loaded`.
2. HOST → RUN CONNECTION TEST. Expected: in-game probe OK on 127.0.0.1. Note the verdict line for every own address.
3. ADD CO-OP FIREWALL RULE → approve UAC → the status says the rule was added. In an admin PowerShell, `Get-NetFirewallRule -Group 'IFZ Co-op'` shows 2 rules.
4. REMOVE → approve → the rules are gone, and other rules are unchanged.

## 4. Two-PC tests (required before any gameplay sync work)
Record the date, versions, network type (Hamachi/ZeroTier/LAN) and both logs in PROJECT_STATE.md.
1. Host: HOST, then RUN CONNECTION TEST; save the report.
2. Joiner: enter the host's address, then RUN CONNECTION TEST; save the report.
3. Joiner: JOIN. Both sides should reach LOBBY_JOINED with matching J/H correlation ids.
4. Chat both ways. Share a save, check that the joiner verifies and unpacks it, then LOAD RECEIVED SAVE.
5. Leave and rejoin 3 times. Then stop hosting while the joiner is connected; the joiner should get "host stopped".

**Only step 3 succeeding on two physical PCs counts as "remote connectivity verified".**
