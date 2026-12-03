# Mod Updates

Download: https://www.nexusmods.com/railroader/mods/2504 (or the GitHub releases)

A Railroader 0.6+ mod that adds a **Mod Updates** option to the Main Menu and checks all of your installed mods against Nexus Mods.

## What It Does

- Adds a **Mod Updates** button right under **Mods** on the Main Menu.
- Lists **all** installed external mods, with **updatable mods pinned to the top** showing installed vs. latest Nexus version and one-click **Vortex** (opens Nexus's Mod Manager download page for the latest main file in your browser) and **Files** buttons.
- **Automatically matches mods missing `"url"` in `Info.json`** against the Nexus Mods Railroader catalog (cached locally for 24 hours) plus a curated multi-pack map (`known-mods.json`) and optional user overrides (`links.json`).
- Clearly flags any remaining unmatched mods whose `Info.json` is missing `"url"` so players know why they can't be checked and can let the mod author know.
- Uses Nexus Mods' public v2 GraphQL API in batched lookups—no Nexus API key required, no Harmony dependency, and no changes to your saves.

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

### 0.2.0
- Added one-click **Vortex** + **Files** buttons on updatable mods (opening Nexus's Mod Manager download page `?tab=files&file_id=<id>&nmm=1` in your browser when a unique latest main file exists, falling back to **Open Nexus** if a mod has multiple main variants).
- Added automatic Nexus Mods Railroader catalog matching (24-hour local cache) for mods missing `"url"` in `Info.json`, using high-confidence name + author/uploader scoring and tagging matched rows as `[Matched]`.
- Added curated multi-pack mapping (`known-mods.json`, e.g. collapsing all `RTM` scenery packs into one row) and optional user overrides (`links.json` in Railroader's `ModUpdater` data folder or next to `ModUpdater.dll`, supporting exact IDs, trailing `*` wildcards, or `""` to suppress an auto-match).

### 0.1.1
- Grouped companion asset packs sharing the same Nexus Mods URL (such as SCOLD) into a single row using the highest installed version across the group and displaying the Nexus mod name and pack count.
- Added Mod Updates' own Nexus Mods `"url"` to `Info.json` so it checks itself for updates.

### 0.1.0
- Initial release for Railroader 0.6+.
