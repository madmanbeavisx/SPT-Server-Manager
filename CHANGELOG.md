# Changelog

## 1.8.0

- New: groups of players on the **NarcoNet** tab, such as admins. A group has the players you choose, everyone in Fika's list of admins, or both. A mod can be **Only** for one group.
- New: on the **Client mods** tab, a group can get other settings than everyone else.
- New: you choose for each setting, or for a whole mod, whether players see it in the game's mod settings (F12), see it greyed out, or do not see it. This does not protect the file on the player's computer.
- New: **First time only** for files that are sent whole. A player who has the file keeps their own.
- New: the page says which settings are usually personal, such as keys and volumes, and can leave them all to the players.
- Changed: with NarcoNet 2.2.0, NarcoNet sets the settings itself. The plugin "Server Settings" is then no longer sent, and NarcoNet removes it from players. They keep the values they have, and nobody gets a starting value twice.
- **After you update NarcoNet to 2.2.0, every player has to install the new player pack once.** An older NarcoNet in their game does not update itself. It still removes Server Settings, so until then that player gets no settings from you.
- All of this needs NarcoNet 2.2.0. With an older one, or without NarcoNet, everything works as in 1.6.0.

## 1.7.0

- New: install mods straight from GitHub. Paste the link of a repository, a release or a file in a release, and click **Get from GitHub**. It gets the same confirmation, backup and undo as an upload.
- New: the manager looks for new releases of these mods and offers them with **Update** and **Update all**.

## 1.6.0

- New: a **Client mods** tab, to give all players the same settings for client mods such as Dynamic Maps. Upload the files from your own game, or change them on the page as a list of settings or as text.
- New: for each setting you choose what players get: **Must match**, **Starting value** or **Player's own**. Nothing is sent until you choose it, so nobody loses their hotkeys.
- New: a small client plugin, "Server Settings", sets the values in the players' game. The manager adds it to the player pack and to what NarcoNet sends, but only when there is something to send.
- Changed: **Check for updates** now always asks the Forge again, at most once a minute. Before, a click within five minutes of the last check did nothing.
- Changed: while the page is open, the manager checks for updates every 30 minutes instead of every 2 hours.
- New: the page shows when it last checked and how many updates there are.

## 1.5.0

- New: SPT Server Manager without Docker, as a download for Windows and one for Linux. Extract it, start it, and a page in the browser sets everything up: a new SPT server, or an SPT folder that you already have. See "Without Docker" in the readme.
- New there: `autostart on` starts the manager with the computer, and `reset-password` helps if you forgot the password.
- New there: a button that updates SPT. If the new SPT does not run with your mods, the old one comes back.
- Docker stays as it was. Nothing changes if you use the image.

## 1.4.2

- Fixed: SPT only saves profiles about once a minute and not when it closes, so a stop or restart could lose the last minute of progress. The manager now adds a small server mod of its own, "Save on close", that saves all profiles when SPT closes. It is in `user/mods/spt-server-manager`. Players do not need it. After a crash or a forced end, the last minute can still be lost.
- Fixed: a few quick searches could use up what the Forge allows in a minute, which blocks your address for an hour. The manager now stays below the limit. If a search needs more, some results do not say whether the mod is for the server or the players.
- Fixed: the manager kept asking while the Forge blocked it. Now it waits until the block is over and says how long that takes.
- Changed: answers from the Forge are kept for 2 hours, as the Forge asks. New mods and updates can take up to about 4 hours to show up, because the Forge keeps them for up to 2 hours too.
- New: a **Check for updates** button.

## 1.4.1

- Fixed: when SPT does not accept a mod, the page now shows the reason SPT gave. Before, it pointed to the log, where the restart with the previous mods had already pushed the reason out.

## 1.4.0

- SPT 5.0.1 instead of 5.0.0. Players need it too. What changed: https://github.com/sp-tushonka/build/releases/tag/5.0.1
- New: small updates of SPT and Fika now come as tested pairs. A daily job tests them together and publishes them as a new version of the manager.
- New: a Versions card with SPT and Fika, what is newer, and which of your mods do not support the next SPT.
- New: when the manager is updated, it brings Fika to the matching version before SPT starts. If SPT does not run with your mods, the **Update panel** button goes back to the previous version.
- New: a backup of the profiles and mods before the first start of a new SPT.
- Changed: **Update all** leaves out a Fika that is not tested with your SPT yet. Its own button still installs it.
- Changed: `FIKA_VERSION` in `compose.yaml` now holds Fika at that version. Before, it was only for the first install. If you set it once and do not want that, remove it.

## 1.3.0

- New: the page uses the whole window and has tabs: Server, Mods, Files, Stats, and NarcoNet if it is installed.
- New: cards that you can drag and resize. Each browser remembers its own layout, and **Reset layout** puts it back.
- New: the Stats tab shows how many players are online, who they are and which map they are on.
- New: an SVM tab, if SVM (Server Value Modifier) is installed. It has the presets and settings of SVM's own program, which only runs on Windows: make, change, import and download presets, and choose the one that the server uses.

## 1.2.0

- New: the page shows how much processor time, memory and storage the server uses.
- New: the page says when there is a new version of the manager, with a link to what changed.
- New: an **Update panel** button, if you turn it on. It is off because its helper controls Docker. See "Update" in the readme.

## 1.1.0

- New: settings for NarcoNet on the page, if it is installed. Choose for each client mod whether everyone gets it, players choose, or it is not sent, and whether Fika headless clients get it. Add other files, folders and patterns with a file picker.
- The image can now be downloaded, so nothing has to be built. To change over from 1.0, see "Update" in the readme.

## 1.0.1

- Fixed: an add-on that brings the same license or readme file as its mod can now be installed.

## 1.0.0

The first public version, for SPT 5.0.0 and Fika 3.0.0.

- One container with the SPT server, Fika and a web page to manage them.
- Start, stop and restart SPT, and read its log.
- Find, install, update and remove mods from the Forge, with the mods they need.
- Upload mods that are not on the Forge.
- A backup before every server mod change, and an automatic undo if SPT does not start with the change.
- A zip with the matching client mods for players, and support for sync mods such as NarcoNet.
- Edit settings files on the page, with a check for typing mistakes and an undo.
