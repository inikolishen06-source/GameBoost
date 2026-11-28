# GameBoost

A lightweight Windows 10/11 utility that prepares your PC for gaming — for any game.
It frees up RAM and CPU, pauses unneeded Windows services while you play, and puts everything back when you're done.

**Languages:** English, Русский, Español, Українська, Nederlands, Deutsch, Português, Français, Polski, Italiano
(picked automatically from the Windows language, switchable in the app).

## Features

**Game Mode (one click or fully automatic)**
- Detects running games automatically (Steam, Epic, GOG, Riot, EA, Ubisoft, Xbox, Battle.net, any `Games` folder) — or add your own `.exe`
- Sets the game's process priority to High
- Switches to the High / Ultimate Performance power plan
- Disables Xbox Game Bar background recording and enables Windows Game Mode
- Clears the standby memory list and keeps doing it during play when free RAM drops below a threshold
- **Auto mode:** turns on when a game starts and restores everything when it closes

**Background scanner**
- Measures the CPU usage of every process and flags anything using **≥ 1% CPU** (adjustable) or a lot of RAM
- Recognises 150+ known background apps: updaters, cloud sync, game launchers, telemetry, Windows extras, RGB/peripheral tools
- In Game Mode it closes safe background software and window-less processes that load the CPU
- Apps with windows (browsers, DAWs, editors) are only closed if you tick them — no lost work
- Never touches system processes, drivers, Defender, Steam, Discord, OBS or anti-cheat (FACEIT, Vanguard, EAC, BattlEye…)

**Windows services**
- Pauses 50+ unneeded services while you play (search indexing, SysMain, telemetry, delivery optimisation, updaters…)
- Startup types are not changed; services start again after the game

**Windows cleanup — "like a fresh install"**
- Creates a **System Restore point** first and records every change
- Disables telemetry services and tasks, the advertising ID, tips and silent installation of junk apps
- Turns off Widgets, the news feed, Copilot, Recall and Bing in Start search
- Sets unneeded services to Manual/Disabled
- Removes built-in junk apps (Clipchamp, News, Weather, Solitaire, Tips, Teams, new Outlook, Copilot…)
- Deletes temporary files
- **Undo cleanup** restores the registry, services and tasks
- Defender, Windows Update, Microsoft Store, Xbox / Game Pass, Edge/WebView2, drivers, network and audio are never touched

## Install

1. Download this repository (**Code → Download ZIP**) and unzip it anywhere.
2. Run **`Install GameBoost.bat`** and allow administrator rights.
   It compiles `GameBoost.exe` with the .NET Framework compiler built into Windows (nothing to download),
   installs it to `C:\Program Files\GameBoost`, creates Start menu and desktop shortcuts and can start it with Windows.

Settings and the log are stored in `%APPDATA%\GameBoost`.

## Uninstall

**Settings → Apps → Installed apps → GameBoost → Uninstall** (or the *Uninstall GameBoost* shortcut / button inside the app).
All changes made by the program are restored first.

## Requirements

Windows 10 or 11 (64-bit) with .NET Framework 4.x (included in Windows). Administrator rights.

## License

[MIT](LICENSE) — free to use, modify and share.

## Disclaimer

The cleanup changes system settings. A restore point is created and every change can be undone, but use it at your own risk.
