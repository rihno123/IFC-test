# Roadmap

## Now — 0.1.x: connectivity
- [x] 0.1.4 stage tracing, firewall safety, resource limits, architecture split, regression tests
- [ ] **Field: first verified two-PC join** (TESTING.md §4). Gate for everything below.
- [ ] Fix whatever the 0.1.4 host report identifies.
- [ ] Optional: TLS via SslStream with a pinned self-signed certificate, if it works on Unity Mono (SECURITY.md).

## Next — 0.2: shared session basics (blocked until two-PC join verified)
- Host-authoritative game speed and pause.
- Joiner loads the host's save automatically and reports "ready"; the host starts when everyone is ready.
- Reconnect to a running session (re-send the current save).

## Later — 0.3+: gameplay sync (blocked)
- Squad orders, buildings, resource events: research which game systems are deterministic and which need state snapshots.
- Desync detection (periodic state hash).

## Not planned
- Internet matchmaking or relay servers, Steam networking, NAT punch-through.
- Changing users' firewall policies beyond the mod's own narrow rule.
