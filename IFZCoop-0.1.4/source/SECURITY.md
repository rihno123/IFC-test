# Security notes — IFZ Co-op 0.1.4

IFZ Co-op is a hobby mod for playing with friends over a LAN or a virtual LAN (Hamachi, ZeroTier). It is **not** designed to be exposed to the open internet.

## What the password does
The host's password is never sent. The handshake is a challenge–response:

1. host → client: `Challenge` with a 16-byte random nonce (`RandomNumberGenerator`).
2. client → host: `Hello` with `proof = HMAC-SHA256(key = UTF-8(password), message = nonce)`.
3. The host computes the same value and compares in constant time (`Hex.FixedTimeEquals`).

Only standard .NET primitives are used. There is no custom cryptography.

## Limits of this scheme (by design, documented honestly)
- **Authentication, not encryption.** After the handshake, chat, player names and save files are sent **in plaintext**. Anyone who can see the traffic can read it.
- **Offline guessing.** Someone who captures one nonce + proof pair can try passwords offline as fast as they can compute HMAC-SHA256. Short or common passwords can be found. Use a long random password if the network is not trusted.
- **No host authentication.** The client does not verify that it is talking to the real host. A man-in-the-middle on the path could relay or impersonate the host. A rogue "host" also learns nothing about the password itself, except a pair that enables offline guessing, as above.
- **No integrity protection after the handshake**, except the SHA-256 check of the whole save file. That check catches corruption, not an active attacker, because the attacker could replace the hash too.
- **No replay protection beyond the nonce.** Every connection gets a new nonce, so an old proof doesn't work for a new connection.

**Hamachi and ZeroTier already encrypt and authenticate traffic between members of the same network.** When you play over them, the points above only matter if you don't trust the other members of that network.

## Abuse limits (0.1.4)
| Limit | Value | Effect |
|---|---|---|
| Pending (unauthenticated) connections | 16 | Extra connections get `Reject Busy` and are closed |
| New connections per address | 10 per 10 s | Extra connections get `Reject Busy` |
| Wrong passwords per address | 5 → locked 60 s | `Reject TooManyAttempts`, even with the right password, until the lockout ends |
| Handshake time | 15 s (host), 20 s (client) | Silent peers are dropped |
| Frame size | 1 MB | Larger length prefix = connection closed |
| Send queue | 8 MB per peer | A peer that stops reading is dropped |
| Unprocessed received data | 4 MB per peer | Reader pauses (TCP backpressure) |
| Names / chat | 24 / 300 chars, control chars and `<` `>` stripped | No rich-text or log-line injection |
| Save packs | path traversal, absolute paths and duplicates refused; size and SHA-256 checked | Nothing is written outside the target folder |

## Secrets in logs and reports
- Logs and the connection-test report say only `password set` / `password none`. Proofs and nonces are never logged.
- Reports contain local IP addresses, adapter names, Windows network categories, firewall rule names and running process names of known network-filtering tools. Users should know this before posting a report publicly.

## Firewall changes
- The mod only adds and removes its own rules (group `IFZ Co-op`), each time after a Windows UAC prompt that the user must approve.
- It never deletes or disables other rules (including BLOCK rules), never changes firewall profiles, and never turns off security software. If something blocks the game, the report says what it found, and an administrator decides what to change.

## Transport encryption: options evaluated (not implemented in 0.1.4)
1. **TLS via `System.Net.Security.SslStream`, with a self-signed certificate the host creates on first run**, pinned by the joiner through its fingerprint (shown on the HOST tab, or derived from the password, e.g. by sending the fingerprint inside an HMAC-keyed message). This uses only platform crypto. Before committing to it, it must be **verified on the game's Unity Mono runtime**: Mono's TLS backend (BoringTLS/Mono BTLS vs. legacy) and certificate generation (`CertificateRequest` may be missing on netstandard2.1/Mono) are the risks. Status: candidate for a later version, behind a protocol bump.
2. **PAKE (e.g. SRP or OPAQUE)** would remove the offline-guessing weakness. There is no maintained implementation in the .NET base library, and we will not write one ourselves. Rejected for now.
3. **Rely on the VPN layer (Hamachi/ZeroTier/WireGuard).** This is the recommended setup today. It costs nothing and is already encrypted.

## Reporting a problem
Open an issue with a description and your logs, with passwords removed. The mod never writes passwords into the logs.
