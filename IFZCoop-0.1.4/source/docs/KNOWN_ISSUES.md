# Known issues and limits — 0.1.4

1. **Two-PC connection never confirmed in the field.** See PROJECT_STATE.md. On the reporting host PC, its own non-loopback addresses timed out even from the same machine, while 127.0.0.1 worked. That points to something on that PC filtering inbound traffic (a firewall setting, a filter driver or a VPN client), not to the mod's protocol. It is still unproven.
2. **The connection-test parts that run PowerShell have not been tested on Windows from this build** (firewall inspection, outside-process probe, elevated add/remove). Text generation is unit-tested.
3. **The UI has not been run in the game since the 0.1.4 split** into CoopWindow and the controllers. It compiles against the game's Unity modules, and the layout code was carried over from 0.1.3.
4. **No encryption** after the handshake (see SECURITY.md). Use Hamachi or ZeroTier, or a trusted LAN.
5. **No gameplay synchronisation.** Players share a starting save; after that, each game runs independently.
6. **IPv4 only.** Hostnames are resolved to IPv4.
7. **The firewall rule's `RemoteAddress LocalSubnet`** covers LAN and Hamachi/ZeroTier peers on the same virtual subnet. It does **not** allow connections from the internet through port forwarding. That needs a manually widened rule, which we deliberately don't offer.
8. **Version lock:** 0.1.4 (protocol 2) can't talk to 0.1.3 (protocol 1). Both sides get a clear message.
9. **Save loading on the joiner** uses game internals (`SaveHandler`, `SaveValidator`). A game update can break this; GameBridge catches the failure and logs it; the joiner can still load the save from the game's own Load menu.
10. **Game installation paths** seen in user logs look like non-Steam builds. The mod doesn't depend on or interact with how the game was installed; it is only tested against the game's own Managed assemblies.
