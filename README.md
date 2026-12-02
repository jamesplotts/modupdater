# Mod Updates

Download: https://www.nexusmods.com/railroader/mods/2504 (or the GitHub releases)

A Railroader 0.6+ mod that adds a **Mod Updates** option to the Main Menu and checks all of your installed mods against Nexus Mods.

## What It Does

- Adds a **Mod Updates** button right under **Mods** on the Main Menu.
- Lists **all** installed external mods, with **updatable mods pinned to the top** showing installed vs. latest Nexus version and a one-click **Open Nexus** button (opening the Files tab in your browser).
- Clearly flags any mod whose `Info.json` is missing the `"url"` field with a visual error message so players know why it can't be checked and can let the mod author know.
- Uses Nexus Mods' public v2 GraphQL API in a single batched lookup—no Nexus API key required, no Harmony dependency, and no changes to your saves.

## For Mod Authors

Railroader's `Info.json` schema officially supports a `"url"` field. Add your mod's Nexus Mods page URL so players using **Mod Updates** can automatically track new versions:

```json
{
  "identifier": "yourname/your-mod",
  "version": "1.0.0",
  "name": "Your Mod",
  "author": "yourname",
  "url": "https://www.nexusmods.com/railroader/mods/1234",
  "dependencies": {
    "required": ["rr/game >=0.6.0"]
  }
}
```

## Installing

1. Enable **Allow DLL Mods** in Railroader's **Preferences**.
2. Extract the `ModUpdater` folder into your Railroader `Mods` folder.
3. Enable **Mod Updates** under **Mods** on the Main Menu and click **Apply**.

## Building from Source

Copy `Paths.user.example` to `Paths.user`, point `GameDir` at your Railroader install, and run:

```bash
dotnet build -c Release
```

The release zip is created at `bin/ModUpdater_<version>.zip`.

## Changelog

### 0.1.1
- Grouped companion asset packs sharing the same Nexus Mods URL (such as SCOLD) into a single row using the highest installed version across the group and displaying the Nexus mod name and pack count.
- Added Mod Updates' own Nexus Mods `"url"` to `Info.json` so it checks itself for updates.

### 0.1.0
- Initial release for Railroader 0.6+.
