# Changelog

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
