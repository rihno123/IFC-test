# Network protocol — version 2 (mod 0.1.4)

## Transport
- TCP, default port **27600**, IPv4. NoDelay on.
- Frame: `int32 little-endian length` + `payload[length]`, 1 ≤ length ≤ 1 048 576. `payload[0]` = message type.
- Primitive encodings: `i32`/`i64` LE; `bool` = 1 byte; `bytes` = i32 length + raw; `str` = `bytes` of UTF-8.
- Keepalive: either side sends `Ping` (1-byte frame) after 3 s without sending. If nothing is received for 30 s, the connection is dead.

## Messages
| Type | Id | Direction | Layout after the type byte |
|---|---|---|---|
| Ping | 0 | both | — |
| Challenge | 1 | H→C | i32 protocol, bytes nonce(16), str hostName, bool needsPassword, str hostCorr |
| Hello | 2 | C→H | i32 protocol, str modVersion, str name, bytes proof(32), str clientCorr |
| Welcome | 3 | H→C | i32 yourPlayerId |
| Reject | 4 | H→C | u8 reason, str text — then the host closes |
| PlayerList | 5 | H→all | i32 count, { i32 id, str name } × count |
| Chat | 6 | C→H: i32 0, str "", str text · H→all: i32 fromId, str fromName, str text |
| SaveOffer | 7 | H→C | i32 transferId, str displayName, i64 totalBytes, bytes sha256(32) |
| SaveChunk | 8 | H→C | i32 transferId, i64 offset, bytes data (≤ 256 KB) |
| SaveEnd | 9 | H→C | i32 transferId |
| SaveResult | 10 | C→H | i32 transferId, bool ok, str message |
| Bye | 11 | both | str reason — then close |

**Rule kept across versions:** the protocol version is the first field of Challenge and Hello, so any version can report a clean mismatch.

Reject reasons: 0 Unknown, 1 ProtocolMismatch, 2 ModVersionMismatch, 3 WrongPassword, 4 Full, 5 HandshakeTimeout, 6 BadMessage, 7 TooManyAttempts, 8 Busy.

## Handshake
```
C: TCP connect ───────────────►  H: accept (TCP_ACCEPTED), limit check
C: CHALLENGE_RECEIVED ◄────────  H: Challenge (CHALLENGE_SENT, from the accept thread)
C: Hello (HELLO_SENT) ─────────►  H: HELLO_RECEIVED → protocol → mod version → lockout → proof (AUTH_OK/FAILED) → capacity
C: WELCOME_RECEIVED ◄──────────  H: Welcome (WELCOME_SENT) + PlayerList to everyone (LOBBY_JOINED)
C: LOBBY_JOINED (own id seen in PlayerList)
```
`proof = HMAC-SHA256(UTF-8(password), nonce)`; with no password the key is empty. See SECURITY.md.

Timeouts: the host drops a connection without a valid Hello after 15 s. The client gives up if Welcome hasn't arrived 20 s after TCP connect. The TCP connect itself times out after 8 s.

## Correlation ids
The joiner names each attempt `J<n>` and the host names each accepted socket `H<n>`. The host sends its id in Challenge, and the client sends its id in Hello. The host logs `client attempt J7` in HELLO_RECEIVED, and the client logs the host id in CHALLENGE_RECEIVED. Search both logs for the same pair.

## Reading a connection trace
| Last stage on the joiner | Host log shows | Meaning |
|---|---|---|
| TCP_FAILED ConnectionRefused | — | Host PC reachable, nothing listening on the port (not hosting / wrong port) |
| TCP_FAILED TimedOut | no TCP_ACCEPTED | Packets don't arrive or the reply doesn't come back: wrong address, VPN/Hamachi down, firewall or filter driver on the host, router/AP isolation |
| TCP_CONNECTED, then HANDSHAKE_TIMEOUT | TCP_ACCEPTED but no HELLO_RECEIVED | Network works. Something on the path drops data after the connect (proxy, filtering software), or the peer isn't the co-op host |
| TCP_CONNECTED, then CLOSED (TransportClosed) | — | Something accepted and immediately closed (other program on the port, or a security tool resetting the connection) |
| REJECT_RECEIVED | REJECT_SENT with a reason | Application refusal: version, password, full, busy, lockout |
| LOBBY_JOINED | LOBBY_JOINED | Connected |
