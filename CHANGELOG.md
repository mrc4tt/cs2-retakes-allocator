# Changelog

## 2.5.0
- The admin menu (`!gpool`) is shown with CS2MenuManager when the server has it (`addons/counterstrikesharp/shared/CS2MenuManager`), in the menu style the admin picked there: the same menus as CS2-SimpleAdmin. It stays on screen instead of scrolling away in chat, has a back button on every page, and a page stays open while weapons, setups and round types are switched.
- Menu titles and labels are short (for example `Setup: All weapons`, `Rounds: 15/25/60`), so a page fits on the screen without wrapped lines. The active setup and round type carry the same `[ON]` mark as an enabled weapon.
- An admin who picked the WASD menu gets the center menu while dead or spectating, since the WASD menu needs movement keys.
- Without CS2MenuManager the menu is the chat menu from 2.4.9. Nothing to configure, and the plugin does not ship or require the library.
- Root admins get one chat line per map, at round start, in their own language: `!gpool` changes weapons and round types, `!gphelp` lists all commands. Turn it off with `"EnableAdminCommandHint": false`.
- Replies to admins say "saved on the server" instead of "saved to config.json", and `!gphelp` no longer lists `!reload_allocator_config`: nothing in game suggests that a file has to be edited. The command itself still works.
- The admin menus this plugin has open are closed when it unloads.

## 2.4.9
- Ready-made setups for root admins, applied and saved to `config.json` in one go and kept until an admin changes them (also across map changes and restarts): `!gpsetup pistolonly` (pistols + pistol rounds only), `standard`, `fullbuy` (AK/M4/AWP every round), `nosnipers`, `default` (all weapons, 15/25/60).
- Round types can be changed in game: `!gprounds pistol|halfbuy|fullbuy|mixed`, or three percentages such as `!gprounds 20 30 50`. Writes `RoundTypePercentages` and sets `RoundTypeSelection` to `Random` (the mode that reads them); applies from the next round.
- `!gphelp` lists every admin command with examples, in the admin's language; `!gpool` points to it.
- The `!gpool` menu now starts with Ready setups and Round types, then the weapon categories (build your own), presets and Help.
- New weapon preset `pistols`.
- Long names: `css_allocator_setup`, `css_allocator_rounds`, `css_allocator_help`.
- Changing round types mid-map keeps the round in progress and a pending `!setnextround`.

## 2.4.8
- Every message a player sees is now in that player's own language (`!lang`), not the server language: chat replies, menus, the center gun menu, round type and bombsite announcements, and next round voting. Logs and console output stay in the server language.
- The next round vote messages (vote started, vote registered, vote result) and the "valid player only" / "voting disabled" replies are now translated in all languages.
- New languages: Turkish (`tr`) and Albanian (`sq`).

## 2.4.7
- Root admins can change the weapon pool (`UsableWeapons`) without FTP: `!allocator_weapons` opens a chat menu (per category, toggle a weapon or the whole category, presets), and `css_allocator_weapons` / `css_allocator_weapon <weapon> [on|off]` / `css_allocator_preset <name>` work from the console and RCON.
- Short aliases: `!gpool` / `!weaponpool` (menu), `!gpon <weapon...>` and `!gpoff <weapon...>` (several weapons in one go, e.g. `!gpoff ump ssg08 scar20 g3sg1`), `!gpt <weapon> [on|off]`, `!gpreset [name]`. All also work as `css_...` in the console and RCON.
- Presets: `standard` (AK-47, M4A4, M4A1-S, FAMAS, Galil AR, AWP, MAC-10, MP9, common pistols), `nosnipers`, `noauto`, `all`.
- Changes apply immediately and are saved to `config.json`. Only the `UsableWeapons` array is rewritten, so comments and other settings are kept; the previous file is saved as `config.json.bak`.
- The admin is warned when a round type has no weapon left for a team.
- Fix: with `Random` selection and every weapon of a type removed (for example all SMGs), players got Kevlar in that slot instead of falling back to the default weapon.
- `!reload_allocator_config` also refreshes the center gun menu's weapon lists and replies with the config path.

## 2.4.6
- `AutoUpdateSignatures` now only downloads `gamedata/RetakesAllocator.json` when it is missing. It used to replace the file from GitHub main whenever it differed, with no check of the game build, which undid the per-signature fixes CounterStrikeSharp's gamedata updater (mrc4tt fork, `PluginGamedataAutoUpdate`) applies at start-up.
- A gamedata copy left inside the plugin folder by releases before 2.4.3 (`plugins/RetakesAllocator/gamedata/RetakesAllocator_gamedata.json`) is moved to `addons/counterstrikesharp/gamedata/RetakesAllocator.json`, or deleted when that file exists. Nothing read it, and it showed up as broken signatures in CounterStrikeSharp's gamedata status.

## 2.4.5
- Gamedata updated for CS2 build 14192.

## 2.4.4
- The center gun menu sends its HTML only when it changes (or once a second to keep it up), instead of on every tick while open. Buttons still respond every tick.
- The bombsite center announcement (`EnableBombSiteAnnouncementCenter`) is sent once a second instead of every tick, without the per-tick entity scan.
- Both are lighter on players' FPS: each send makes the client re-layout the panel.

## 2.4.3
- First fshost release, based on yonilerner/cs2-retakes-allocator 2.4.3.
- Built against CounterStrikeSharp 1.0.407 (mrc4tt/CounterStrikeSharp).
- Works when loaded with `css_plugins load` (also mid-map): subscribes to the retakes plugin's events without needing `OnAllPluginsLoaded`, retries for 30 seconds if the retakes plugin is not loaded yet, and re-subscribes on map start after the retakes plugin is reloaded.
- Unloads cleanly even when the retakes plugin is already unloaded, and always removes its CanAcquire hook.
- Config lives in `addons/counterstrikesharp/configs/plugins/RetakesAllocator/config.json`, found correctly when the plugin sits in `plugins/disabled/`. Older locations (inside the plugin folder, or the stray `plugins/configs/...`) are migrated automatically.
- Custom gamedata ships as `addons/counterstrikesharp/gamedata/RetakesAllocator.json`; `AutoUpdateSignatures` refreshes that file.
- Ships a patched SQLite 3.50.2 native that loads on the game container's glibc.
- Gun menu no longer rebuilds every tick; weapon commands no longer block the game thread.
