# Installing the client (players joining a server)

This fork adds automatic mod installation: the server tells your game which mods it
requires, and one click installs all of them on your PC — via CKAN for public mods
(downloaded from each mod's official source, version-pinned by the server) and directly
from the game server for anything not on CKAN.

## Requirements

- **Kerbal Space Program 1.12.x** (Steam or store version)
- **Windows** with PowerShell (preinstalled on Windows 10/11 — used by the mod installer)
- Internet access (mods download from their official sources through CKAN)

## 1. Install the client

1. Get the client zip from your server host (built from this fork — the public LMP
   release is **not** compatible with servers running this fork).
2. Extract it into your KSP folder so that `GameData` ends up containing **both**:
   - `LunaMultiplayer`
   - `000_Harmony`

   Your `GameData` should look like:

   ```
   GameData/
     000_Harmony/
     LunaMultiplayer/
     Squad/
   ```

3. In KSP: **Settings → Graphics → Terrain Detail = High** (must match the server's
   setting or you will be kicked with a terrain mismatch).

## 2. Connect

1. Launch KSP. On the main menu, open the **LMP** window (top-right toolbar button).
2. Set your **Player Name** (letters, numbers, `-` and `_` only).
3. Add the server: **Address**, **Port** (default `8800`) and **Password** as given by
   your host, then click the **Add** (+) icon.
4. Select the saved server in the list and press **Connect**.

## 3. One-click mod install

If the server requires mods you don't have, the LMP mod window opens automatically and
shows **"Close KSP and install mods"**. Click it once:

1. KSP closes itself; an installer window opens and shows progress, download speed and
   time remaining for every mod.
2. The installer downloads `ckan.exe` once (from the official CKAN project), installs
   the server's mod list against your KSP copy, removes any files the server marked as
   conflicting, and downloads server-distributed mods directly.
3. When it finishes, **KSP relaunches automatically**. Loading takes noticeably longer
   than stock the first time — that is normal with large mod packs.
4. Connect again. You're in.

Re-running is always safe: the installer skips everything that is already correct.

## Troubleshooting

| Problem | Fix |
|---|---|
| Installer says CKAN could not install / files are locked | Make sure KSP is fully closed, then run `LMP-CkanSync.bat` in your KSP folder and relaunch |
| Windows says KSP is "Not Responding" during loading | It almost never is — big mod packs load for 10–30 minutes on first boot. Wait for the loading bar |
| "Failed mod validation" lists files you think you have | Reconnect once (the server may have just changed its mod set), then use the install button again |
| Want to see what the server requires | Ask your host — the server's admin page lists every mod and how it is delivered |

## Notes

- Mods installed through CKAN can also be managed later with the normal CKAN client,
  **except** any mods the server replaces with its own versions (your host can tell you
  which) — don't let CKAN "repair" those.
- The installer never touches `Squad`, `SquadExpansion`, `LunaMultiplayer` or
  `000_Harmony` beyond what CKAN itself manages.
