# IFZ Co-op 0.1.4 (Stage 1)

## What's new in 0.1.4

**Both players need 0.1.4.** It can't connect to 0.1.3; you'll see a "different version" message.

- **Safer firewall button.** *FIX FIREWALL* is gone. **ADD CO-OP FIREWALL RULE** adds one narrow rule: only this game, only TCP port 27600, only Private/Domain networks, and only from your local network or Hamachi. **It no longer deletes any existing rules**, including Block rules. **REMOVE** deletes only the mod's own rules. Tick *also Public networks* if Windows marks your Hamachi network as Public.
- **Better connection test.** It now checks that the *co-op server itself* answers, not just that a port is open. It says plainly whether the network is blocked, or the network works but the co-op handshake fails, or it's a version mismatch.
  - On the host, it compares the game against a separate Windows program connecting to your own addresses. The result tells apart "blocked for the game only" and "blocked for every program", and names any network-filtering software it finds running. It doesn't assume Windows Firewall is the cause.
- **Step-by-step connection log.** Every attempt gets an id (`J3` on the joiner, `H5` on the host) and is logged stage by stage: TCP connect, challenge, hello, password check, welcome, lobby. Each stage has times and exact Windows error codes. When you send both logs, match the ids.
- **More robust:**
  - A loading or frozen game no longer delays the handshake.
  - Cancel works instantly.
  - A player with a bad connection can't use up the host's memory.
  - Connection floods and password guessing are limited.
  - Stopping the host cleans up everything.

A new multiplayer mod, written from scratch. Stage 1 covers **connecting, chat, and getting the host's save onto the other player's PC**.

> **What Stage 1 does NOT do yet:** once you're both in the game, nothing inside the game is synced. You both start from the same save, but each of you is playing your own copy. Squad and building sync is Stage 2. Stage 1 exists to prove that the connection and save transfer work on your PCs before that harder part gets built.

## Install (both players)

1. You need BepInEx 5, which you already have from the old multiplayer mod.
2. Copy `BepInEx/plugins/IFZCoop/IFZCoop.dll` into your game folder's `BepInEx/plugins/IFZCoop/`.
3. Start the game and press **F8** to open the co-op window.

It can sit next to the old multiplayer mod. They don't share code, and this one uses a different port (27600). If anything behaves oddly, move the old `IFZMultiplayer` folder out of `BepInEx/plugins` while testing.

## Can't connect?

1. **Both** of you: press **RUN CONNECTION TEST** (host after pressing HOST; the joiner after entering the host's address), then **COPY RESULT**.
2. Send both results plus both `IFZCoop.log` files (**OPEN LOG FOLDER**).
3. The host's first VERDICT line says where the problem is:
   - **NOT HOSTING**: press HOST first.
   - **BLOCKED FOR THE GAME ONLY**: other programs can receive connections, but the game can't. Look for a Block rule for the game in *Windows Defender Firewall → Advanced settings → Inbound Rules*, or in another firewall's per-app settings. **The mod won't delete Block rules for you.** Whoever administers the PC decides.
   - **BLOCKED FOR ALL PROGRAMS**: nothing can receive connections on that PC's network addresses. Check the listed filtering tools, VPN clients, and the firewall setting "Block all incoming connections".
   - **READY**: the host's side looks fine. Next, look at the joiner's test.

## Play

**Host:**

1. Load your campaign and **save it**, or stay on the main menu.
2. Press F8 and open the **HOST GAME** tab.
3. **First time only:** click **ADD CO-OP FIREWALL RULE** and approve the Windows prompt.
4. Optionally set a password, then click **HOST**.
5. Give your friend the address shown under *Your address*. A `25.x.x.x` address is your Hamachi one.
6. The last played save is shared automatically. Use the `<` `>` arrows to pick a different one.
7. After saving again later, click **RE-SEND AFTER SAVING**.

**Friend:**

1. Stay on the **main menu**.
2. Press F8, open **JOIN GAME**, enter the host's address, keep port `27600`, enter the password if there is one, then click **JOIN**.
3. The save downloads, is checked, and installs as a new save named `Coop - <host> - <save> - <date>`.
4. If you're on the main menu, it loads automatically. Otherwise go to the main menu and click **Load received save**.

Chat works for everyone in the window. Press Enter to send.

To check the network outside the game: once the host has clicked the firewall button, `ping <host address>` from the friend's PC should get replies.

## If joining fails

The window tells you why. The usual causes:

| Message | Meaning / fix |
|---|---|
| "refused the connection — is the host actually hosting" | The host isn't hosting yet, or the port is wrong. |
| "no answer within 8 s" | The host's Windows Firewall is dropping the connection. On the **host's** PC, click **FIX FIREWALL** and approve the prompt. Also check you typed your *friend's* address. With Hamachi, use their `25.x.x.x` address and make sure both dots are green. If it still fails, check other antivirus firewalls (Avast, Norton, Kaspersky…) on the host's PC. |
| "wrong password" / "server is full" | As it says. |
| "host has IFZ Co-op X, you have Y" | Install the same version on both PCs. |

Without Hamachi, the host must forward **TCP 27600** on their router. Both host and friend can change the port in `BepInEx/config/ifzcoop.multiplayer.cfg`, but they must use the same one.

Logs are in `BepInEx/IFZCoop/IFZCoop.log`, which **OPEN LOG FOLDER** opens. When asking for help, send that file from **both** PCs, plus the connection test result.

## What's tested

The networking was tested over real TCP: 30 checks covering joining, wrong passwords, version mismatch, a full server, chat, byte-identical save transfer (including re-sharing mid-transfer), malicious file paths in a save, connection errors, junk data sent to the host, and a 6-second game freeze without being kicked.

The in-game part has **not** been run, because I can't start the game here. It's built against your game's own DLLs, and every BepInEx call it makes matches one the old mod already uses successfully in your game. Please report what happens.

## Building from source

The mod is yours: everything is in `source/`.

```
cd source
dotnet build IFZCoop.csproj -c Release -p:GameManaged="<game>/<Game>_Data/Managed" -p:BepInExCore="<game>/BepInEx/core"
dotnet run --project tests/Tests.csproj -c Release      # network tests, no game needed
```

`src/Net` is plain C# with no game references; it handles the connection, protocol, password check, save packing and transfer. `src/Game/GameBridge.cs` is the only file that calls into the game, so a game update that breaks something should only need changes there. `src/Game/Plugin.cs` is the BepInEx plugin and the F8 window.

## Docs
`source/docs/` contains the protocol, architecture, testing, known issues and roadmap. `source/SECURITY.md` explains what the password protects and what it doesn't. Short version: it's authentication, not encryption, so play over Hamachi/ZeroTier or a LAN you trust.
