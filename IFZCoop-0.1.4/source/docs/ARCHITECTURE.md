# Architecture

## Layers
```
Frontend      CoopWindow (IMGUI, draws state, calls controllers) · UiTheme (styles)
   │
Integration   Plugin (BepInEx bootstrap, Unity callbacks)
              CoopConfig (BepInEx config) · StatusFeed (status line + log lines for the UI)
              SessionController (start/stop host or client, chat, events)
              SaveSyncController (pick save, share, receive, unpack, load)
              DiagnosticsController (connection test, firewall add/remove, copy report)
              GameLifecycle (samples game phase) · GameBridge (game API via Ifz.dll) · Firewall (UAC + PowerShell)
   │
Backend       HostSession · ClientSession · Connection · SavePack · FileLog
              Diagnostics/ NetDiag · Diagnostics · FirewallScripts
   │
Shared        Protocol (frames, Msg builders, PacketReader/Writer, NetLimits, Stages, TextRules)
```
`Shared` and `Backend` have no Unity references, so they are unit-tested on .NET 8.

## Threads
| Thread | Owner | Does |
|---|---|---|
| Unity main | Plugin.Update/OnGUI | `HostSession.Poll` / `ClientSession.Poll` (bounded to 4 ms), UI, game calls |
| Accept | HostSession | accepts TCP, applies pending/rate limits, **sends Challenge immediately**, starts the connection |
| Reader ×N | Connection | reads frames → event queue; answers nothing itself; pauses when the backlog > 4 MB |
| Writer ×N | Connection | drains the send queue, sends keepalive pings after 3 s idle, reports `Sent` for stage logs |
| Connect worker | ClientSession | DNS + TCP connect with timeout; cancellable (socket closed by `Disconnect`) |
| Tasks | HostSession / SaveSync / Diagnostics | save packing, unpacking, connection test, elevated PowerShell |

All cross-thread hand-off goes through `BlockingCollection`/`ConcurrentQueue` event queues that are drained on the main thread. Session state is only mutated on the main thread, except for the accept-thread counters, which are guarded by a lock.

## Connection lifecycle (host side)
`accept → TCP_ACCEPTED → limits? (Reject Busy) → Challenge (CHALLENGE_SENT) → Accepted event → [main] Hello → version, lockout, proof, capacity → Welcome + PlayerList (LOBBY_JOINED) → … → Bye / error → CLOSED`

`HostSession.Dispose`: stop the listener → join the accept thread → Bye + CloseAfterFlush to every peer (hard close after 3 s) → close any connections that were accepted but not yet polled → delete the pack, or delete it later when packing finishes.

## Save transfer
The host packs the selected save folder into `IFZCPK1` (file list + contents + SHA-256) in its work dir on a task. When a player joins, or when the host shares, it sends SaveOffer → 256 KB SaveChunks paced by the send queue (≤ ~2 MB in flight) → SaveEnd. The client writes to a temp file, verifies the size and SHA-256, unpacks with path validation into the game's saves dir, and replies with SaveResult.

## Design choices
- **Plain TCP, length-prefixed frames, one connection per player.** Simple, testable, easy to inspect.
- **Single DLL**, no third-party networking library.
- **Controllers are concrete classes** wired by hand in `Plugin.Awake`; there is no DI container and no interfaces.
