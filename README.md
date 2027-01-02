# SPT Server Manager

An SPT 5.0 server with [Fika](https://github.com/project-fika/Fika-Server-CSharp) to play together, and a web page to start and stop the server and install mods from GitHub, from a file or from the [Forge](https://sp-mod.com).

There are two ways to run it:

| | [With Docker](#start) | [Without Docker](#without-docker) |
|---|---|---|
| For | Linux, or a Windows PC with Docker Desktop | Windows 10 and 11, Windows Server and Linux |
| SPT | comes with it | downloaded by the setup, or a folder you have |
| Server mods | cannot reach the manager's files | can reach them, see [SECURITY.md](SECURITY.md) |
| Updates of the manager | two commands or a button | a new download |

This is an unofficial project. It is not made or supported by the SPT, Fika or Forge teams, so please report problems with it here and not to them.

## Start

This is the way with Docker. You need 64-bit Linux on an Intel or AMD processor, with Docker and Docker Compose, about 5 GB of disk space and 2 GB of free memory. More mods need more. For a Windows PC, read [On Windows](#on-windows) first.

1. Make a folder, put [`compose.yaml`](compose.yaml) in it, and open a terminal there. Then open the file and change two values:
   - `MANAGER_PASSWORD`: a long password for the web page. Keep the quotes, and use only letters and digits. The container does not start with the example password.
   - `SPT_BACKEND_IP`: the address players use to reach this computer, such as `192.168.1.20`.
2. Check that `PUID` and `PGID` match your user (`id -u` and `id -g` show the numbers). They cannot be 0, 900 or 901.
3. Start it. This first downloads the image.

   ```bash
   docker compose up -d
   ```

4. Open `http://<address>:8080` and sign in. The first start downloads Fika and then starts SPT. If the download fails, SPT stays stopped and the page has a button to try again.

If the page does not open, `docker compose logs` says why.

## On Windows

Windows 10 and 11 can run it with Docker Desktop. **Windows Server cannot**, because Docker Desktop does not support it: use a Linux virtual machine there, for example in Hyper-V.

Folders from Windows do not keep the file rights that the manager needs, so let Docker keep the data itself. Before the first start, make a file `compose.override.yaml` next to `compose.yaml`:

```yaml
services:
  spt:
    volumes:
      - spt-user:/opt/spt/user
      - spt-manager:/data
volumes:
  spt-user:
  spt-manager:
```

There is then no `data` folder, so the parts of this page about it do not apply. `docker compose down -v` deletes these volumes, **with all profiles and mods**.

## Without Docker

You need 64-bit Windows 10, 11 or Server 2019 and later, or 64-bit Linux with glibc (Debian, Ubuntu, Fedora and the like), on an Intel or AMD processor. A new SPT server needs about 4 GB of disk space, and 2 GB of free memory. .NET comes with it.

**Windows**

1. Download `SPT-Server-Manager-…-win-x64.zip` from the [newest release](https://github.com/madmanbeavisx/SPT-Server-Manager/releases/latest) and extract it into a folder of its own, such as `C:\SPT-Server-Manager`. Not into "Program Files".
2. Start `SPT-Server-Manager.exe`. Windows may warn about an unknown publisher: click **More info**, then **Run anyway**.
3. When Windows asks about the network, allow private networks. Players cannot connect otherwise.

**Linux**

```bash
mkdir -p ~/spt-server-manager
tar -xzf SPT-Server-Manager-*-linux-x64.tar.gz -C ~/spt-server-manager
cd ~/spt-server-manager && ./SPT-Server-Manager
```

Use an ordinary user, not root. .NET needs the libraries ICU and OpenSSL, which most systems have. If it says that one is missing, install it, for example with `sudo apt install libicu-dev libssl3`. If your system has a firewall, open TCP 6969 and 8080 for your own network.

**Then, on both,** a page opens, or the window shows its address. It also works from another computer. Choose a password, the address players use, and one of these:

- **Set up a new SPT server:** the manager downloads SPT from its team's own release page and checks it.
- **Use an SPT folder I have:** it must be SPT 5.0. The page first shows what it will change. Your mods stay and are listed as "added by hand". Only Fika is managed by the manager from then on, and keeps its settings. The game itself is left alone.

Keep the window open while people play. Closing it stops SPT, but Windows only waits about 5 seconds for that, so the **Stop** button or Ctrl+C is better.

| In a terminal in its folder | |
|---|---|
| `SPT-Server-Manager autostart on` | Starts it with the computer from now on, without a window. Close the manager first. Needs administrator rights once. On Linux it needs systemd. |
| `SPT-Server-Manager autostart off` | Undoes that. |
| `SPT-Server-Manager reset-password` | Asks for a new password for the page. |

In PowerShell and on Linux, put `.\` or `./` before it.

**If it does not start with the computer,** `data/autostart-error.txt` says why on Windows, and `journalctl -u spt-server-manager` on Linux. When Windows shuts down, it gives a service about 5 seconds. That was enough for SPT in all our tests, but with many mods it is safer to click **Stop** first.

**Where things are.** Other parts of this page name the folders of Docker:

| With Docker | Without |
|---|---|
| `data/spt` | `spt/user`, or `user` in your own SPT folder |
| `data/manager` | `data` |
| `docker compose restart` | close the program and start it again |

**To update the manager,** close it, extract the new download over its folder, and start it again. `data` and `spt` are not in the download, so they stay. If it starts with the computer: on Windows run `autostart off` first and `autostart on` afterwards. On Linux use `sudo systemctl stop spt-server-manager` and `start`.

**To update SPT,** click the button on the **Versions** card, which appears when the manager comes with a newer one. All players need that version at the same time. The old SPT stays in `spt.old` until the next update. In an SPT folder of your own, you update SPT yourself.

**To remove it,** run `autostart off` if you used it, close the manager and delete its folder. **That also deletes the profiles** of an SPT server that the manager set up. In an SPT folder of your own, also delete `user/mods/spt-server-manager`.

**To move or back up everything,** close the manager and copy the whole folder. The address players use and an SPT folder elsewhere are in `data/settings.json`.

## Play

Every player needs their own working SPT on a Windows PC, in the version that the page shows.

1. On the page, click **Copy link** under "For your friends" and send the link to them. Anyone with the link can download the pack, so do not post it in public.
2. They extract the zip into their SPT folder, the one with `EscapeFromTarkov.exe`.
3. If the zip has a `REMOVE-THESE-FILES.txt`, they delete the files it lists.
4. They set the server address in the SPT launcher to `https://<address>:6969`.

Do this again whenever client mods change. Everyone needs the same mods.

The container does not run the raids. The player who starts a raid hosts it on their own PC.

## Ports

| Port | Where | For |
|---|---|---|
| 6969 TCP | this server | SPT and Fika. Players need it. |
| 8080 TCP | this server | The manager's page and the player pack. Keep it in your own network. |
| 25566 UDP and up | this server | One for each [headless client](#headless-clients), if you have any. |
| 25565 UDP | the PC that hosts a raid | Fika's default port for raids. Set in Fika's settings in the game. |

To use another port for the page, change the **left** number in `compose.yaml`, for example `"8081:8080"`, and run `docker compose up -d`.

**Do not open 8080 to the internet.** The page uses plain HTTP, so others on the way could read your password. The same goes for 6969 if you can avoid it. For friends elsewhere, use a VPN such as WireGuard or Tailscale: then nobody has to open ports, and the pack link works too.

**On a rented server**, do not rely on `ufw`: ports that Docker opens usually bypass it. Use the provider's own firewall, and check from outside that 8080 is closed.

## Mods

- Installing, updating or removing a **server mod** restarts SPT. The manager first backs up all profiles and server mods. If SPT does not come back within 3 minutes, or does not accept a mod and so would run without any, it puts the previous mods back.
- A **client mod** only changes the player pack. SPT keeps running.
- Server mods are programs. They can read and change everything SPT can, including profiles. **Only install mods you trust.**
- Removing a mod also deletes its settings.
- The folder `spt-server-manager` in `data/spt/mods` belongs to the manager. Its small mod saves all profiles when SPT closes, because SPT itself only does that about once a minute. The manager puts it back before every start.
- **Mods on GitHub:** paste a link and click **Get from GitHub**. The link can be of the repository, which means its newest release, of one release, or of a zip or 7z in a release. If a release has several files, the page lets you choose.
  - The same rules as for uploads apply to what is inside. In addition, the manager looks for new releases and offers them with **Update**. It cannot tell whether they work with your SPT version and Fika, or need other mods, so read the release's page first.
  - An update takes the file with the same name, apart from the version. If that is not clear, the page says so, and you paste the link of the right file.
  - A pre-release is only used if you paste its own link. Private repositories and GitHub's "Source code" files do not work.
- **Mods as a file:** click **Upload a mod** and choose a zip or 7z of up to 1 GB. Inside, it must have `user/mods/…`, `SPT_Runtime/user/mods/…` or `BepInEx/…`, because that is how the manager knows where the files go. Loose DLLs are refused.
  - The upload gets the same backup, undo and place in the player pack as any other mod.
  - For a new version, upload it again. If it has a folder in common with a mod you uploaded before, it updates that one and keeps the settings you changed in its server files.
  - The manager cannot check uploads for updates, needed mods, or whether they work with SPT 5.0 and Fika.
- **Mods on the Forge:** the search at the bottom of **Add a mod** finds them. Nothing else needs the Forge. While it cannot be reached, mods from there stay installed and work as before, but get no updates.
  - To get updates again, paste the mod's GitHub link under **Add a mod**, or upload its new version. If it has a file in common with the installed mod, it takes its place, and the settings you changed in its server files are kept. From then on, a mod with a link gets its updates from GitHub.
- You can also copy a mod into `data/spt/mods` yourself. Restart SPT afterwards to load it. The page lists it as "added by hand" and never changes it. There is no backup or undo for it, and it is not in the player pack.
- **Sync mods such as NarcoNet:** upload NarcoNet like any other mod. It then sends the client mods you install on the page to players, and a change reaches them the next time they start the game. Every player installs NarcoNet once from the player pack.
  - Unless a player turns off "Delete Removed Files", NarcoNet also **deletes client mods that are not on your server** from their game, including ones they added themselves.
  - The manager keeps these files in `/opt/BepInEx` inside the container and replaces whatever else is put there.
- Mods that put files anywhere but `user/mods` and `BepInEx` are not fully supported.

## Tabs and cards

The page has the tabs Server, Mods, Client mods, Headless, Files and Stats, and one each for NarcoNet and SVM if they are installed. In a wide window you can drag a card by its title and resize it from its lower right corner. The **⋯** button on a card does the same with the keyboard. Each browser remembers its own layout, and **Reset layout** puts back the open tab. In a narrow window, such as on a phone, the cards are below each other.

## Players online

The **Stats** tab shows how many players are online, with their level and the map they are on. This comes from Fika and is renewed every 15 seconds. Fika's headless clients are not counted.

## Server usage

The **Stats** tab shows how busy the processor is, and how much memory and storage are used. The first number in each line is for the whole computer. With Docker Desktop on Windows, that is Docker's own Linux system. The sizes of profiles, mods and backups are measured every 5 minutes.

## Client mods

On the **Client mods** tab you decide the settings of client mods for all players, such as what Dynamic Maps shows.

1. Start your own game once with the mod and set it up as you like it.
2. Click **Upload settings** and choose the mod's file from `BepInEx/config` in your game, or drop it on the page. You can also upload other text files of up to 1 MB, or a zip or 7z with `BepInEx` inside.
3. Choose what players get for each setting, then click **Save and send**. SPT does not restart.

| Choice | What players get |
| --- | --- |
| **Must match** | Your value, at every start. If a player changes it in the game, it is put back. |
| **Starting value** | Your value once. After that they can change it. **Give it to everyone again** sets it one more time. |
| **Player's own** | Nothing. All settings start like this. |

### With NarcoNet 2.2.0

**After the update to 2.2.0, every player has to install the new player pack once.** An older NarcoNet in their game does not update itself, and until then that player gets no settings, first-time files or group mods.

NarcoNet then sets the settings itself, at each player's next game start. SPT does not have to restart for a setting. The page also has more choices:

- **For** chooses who gets it. For a [group](#groups) you only choose what is different. The rest is **Same as everyone**.
- **In F12** chooses what players see in the game's mod settings: **Automatic** greys out what must match, and **Shown**, **Greyed out** and **Hidden** do what they say. **This mod in F12** does the same for the whole mod. Hiding a setting does not protect the player's file.
- Files that are sent whole have **Player's own**, **First time only** and **Always match**. With **First time only**, a player who has the file keeps their own. Restart SPT after you change who gets a file.
- Settings that are usually personal, such as keys, positions, colors and volumes, are marked. **Leave the personal settings to the players** changes them all at once, and you still have to save.
- The choices are in NarcoNet's `settings.yaml`. If you wrote that file yourself, the manager leaves it alone until you click **Replace it with the choices here**, and then keeps a copy in `data/client-settings`.
- The plugin **Server Settings** is no longer sent. NarcoNet removes it from players, who keep their values.

### Good to know

- Settings files that are not a `.cfg` in `BepInEx/config` can only be sent whole. In `BepInEx/config` they then replace the player's file at every start. In other folders they do so when the player extracts the new pack or NarcoNet sends them.
- Players get changes with the new player pack, or from NarcoNet at their next game start. If NarcoNet is set to hold the plugin back, the tab says so.
- Without NarcoNet 2.2.0, the small plugin **Server Settings** does this in the players' game. It comes with the player pack by itself, only while you send something. If you stop sending, players who use the pack remove the files that the pack lists.
- If you remove a file here, players keep the values they have and can change them again.
- **This does not stop cheating.** A player who removes the plugin can change everything again.
- Fika's own file also holds network settings of one player. Leave those as the player's own.
- A few mods only use a new value after the game is started again.

## Headless clients

A headless client is the game without a picture. It hosts raids, so that no player's PC has to. For now this needs the manager [without Docker](#without-docker) on Windows.

You need:

- a game with the same SPT version on the same computer, such as the one you play with. It is only read.
- an NTFS drive with about 85 GB of free space. All clients share one copy of the game, and each further one takes about 1 GB.
- about 2 GB of free memory for each client that waits, and up to 8 GB for each one with a raid.

1. Open the **Headless** tab, enter the folder of your game and a folder for the headless clients, and click **Copy the game**. SPT keeps running meanwhile.
2. Click **New client**. Enter the address that players reach this computer by, and a UDP port that nothing else has. The first one is 25566.
3. Open that UDP port in the Windows firewall, and for players from outside also in the router.

After about a minute the client waits for players. In the game they choose the headless client as the host of the raid. They see its name after the next restart of SPT.

Good to know:

- Headless clients get the client mods and settings that you send to players. You can leave out mods that they do not need. With NarcoNet, its tab decides that.
- They stop and start together with SPT. Before you stop SPT or change mods, the page tells you if a raid is running on one. That raid ends.
- After a change of client mods or settings, a client starts again as soon as it has no raid.
- After an update of SPT, update your game and click **Copy the game again**. Only changed files are copied.
- One client hosts one raid at a time. For two raids at once you need two, and the memory for both.
- The plugin for headless clients, Fika.Headless, is made by the Fika team and is downloaded from [their page](https://github.com/project-fika/Fika-Headless).

## Planned restarts

On the **Server** tab, under **Planned restarts**, choose days, a time and a time zone. Or click **Begin countdown** to restart once.

- Players are warned 30, 10 and 1 minute before, in the game and, with the bot, in Discord.
- If a raid runs, the restart waits until it has ended, 60 minutes at most. You can change that. Then there is one last warning of a minute. A raid that begins in that minute does not stop the restart.
- A restart that was missed because the manager was off is skipped. An SPT that is stopped stays stopped.
- **Make the queued mod changes at the same time** applies the [queue](#mods) then. If that does not work, SPT restarts without them, and the page says why.

## Discord bot

The bot shows in Discord whether the server is up, and people with the right role can control it from there. It is part of the manager, so it is offline when the manager is. It opens no port.

1. Open the **Discord** tab and follow its steps: make a bot on Discord's page for developers, paste its token, and add it to your Discord server.
2. Choose a status channel. Make a new one for it, as the bot renames it to 🟢server-status or 🔴server-status. Most people let everyone read it and only the bot write in it.
3. Choose a channel for news, and the roles.

| Command | Who can use it |
|---|---|
| `/status`, `/players`, `/raids`, `/mods`, `/updates`, `/changelog`, `/queue` | everyone |
| `/leaderboard`: level, raids, survival rate and kills of the best 20 players | everyone |
| `/notify`: pings you once when the server is up or a headless client is free | everyone |
| `/join`: address, versions and the link to the player pack | roles of players |
| `/server start`, `stop`, `restart` | roles that may control |
| `/restart-in`, `/restart-cancel` | roles that may control |
| `/headless start`, `stop`, `restart` | roles that may control |
| `/say`: a message in the game to everyone online | roles that may control |

Good to know:

- Without a chosen role nobody can use the commands that need one, not even the owner of the Discord server.
- Stopping and restarting asks first and shows who plays. Only the person who asked sees that and the answer.
- Discord lets a channel be renamed about twice in 10 minutes. So it turns red after the server was down for 2 minutes, and may turn green a few minutes late.
- If the computer itself goes down, nothing can turn the channel red. **Last checked** in the status message then shows an old time.
- The token is in `discord-token` in the manager's data folder. The page never shows it again, and it is not in logs or backups. If somebody else has it, click **Reset Token** on Discord's page.
- `/leaderboard` counts what players did as a PMC. The numbers come from SPT's profiles, so a raid counts once SPT has saved it. You can leave players out of it on the **Discord** tab. Headless clients are never in it.
- `/notify` pings in the channel where you ask, so the bot must be able to write there. A wait ends after 7 days, and survives a restart of the manager. It knows only headless clients made on the **Headless** tab.
- The bot cannot read messages or the list of members.

## NarcoNet

If NarcoNet is installed, the page has a tab for what it sends. SPT uses changes after a restart.

- For each client mod: **Everyone** gets it, **Players choose** (it is on at first), or **Don't send**. Clear **On headless** for mods that Fika headless clients do not need.
- **Also send** is for other files, such as the settings of a mod. A folder is made the same as on the server, so players lose what else is in it.
- With NarcoNet 2.2.0, a mod can also be **Only** for one [group](#groups).
- **Never send** and **Not on headless** take files, folders and patterns such as `**/*.log`.
- Players who already have a mod keep it when you choose **Don't send**.
- **Never send does not make a file secret.** Someone who knows its name can still download it from NarcoNet if a folder above it is in the settings, even one that is off. NarcoNet's own settings list `user/mods`, so this includes the settings of server mods. Remove `SPT_Runtime/user/mods` under **Also send** if you do not send server mods.
- Only the lines you change are touched in NarcoNet's `config.yaml`, so your comments stay. You can still change the file under **Edit files**, which is the only way if it is JSON.

### Groups

With NarcoNet 2.2.0, some players can get other mods and settings than the rest, for example admins.

1. Click **Add a group**, name it, and choose its players. **Everyone in Fika's list of admins** follows `adminIds` in Fika's settings.
2. Choose **Only** and the group's name for a mod, or choose the group on the **Client mods** tab.
3. Restart SPT. Until then, everyone still gets a mod that you gave to a group.

- If somebody is in several groups, the first one counts.
- The player pack does not have a group's mods, because everyone can use its link. Players in the group get them from NarcoNet.
- To delete a group, first choose who gets its mods.
- **A profile ID is not a password.** Groups keep mods away from ordinary players, but not from somebody who forges requests.

## SVM

If [SVM](https://github.com/GhostFenixx/svm-csharp) (Server Value Modifier) is installed, the page has a tab with the settings of its own program, Greed, which only runs on Windows.

1. Turn on a section, and in it the groups you want. What is off changes nothing in the game.
2. Change the settings. **↺** puts one back to its default, and **?** explains it.
3. Type a name and choose **Save as new**, then **Use on the server**.
4. Restart SPT.

- Presets are SVM's own files. **Import a preset file** takes one that was made with Greed, and Greed opens one that you download.
- Some settings change player profiles for good, such as the health of your PMC. Make a backup first.
- SVM comes without its English texts. The first time you open the tab, the manager downloads them from SVM's project on GitHub. If that fails, or if you choose **English (short)**, the settings have the manager's own names. Other languages come from the installed SVM.
- The page was made for SVM 2.3.0. It says so if you have another version, and leaves settings that it does not know as they are.

## Edit files

Under **Edit files** you can change settings files on the page: those of server mods (also ones you added by hand), of client mods, and SPT's own. It opens text files of up to 1 MB, such as `.json`, `.yaml`, `.ini`, `.cfg` and `.txt`.

- JSON and YAML with a typing mistake are not saved, and the page says which line to look at.
- **Undo last save** puts the previous version back. Click it again to take that back.
- SPT reads its files when it starts, so click **Restart SPT** afterwards. The page never does that by itself, because it ends a running raid.
- Players get a changed client mod file with the new player pack, or from a sync mod.
- Updating a mod keeps the files you changed. Removing it deletes them.
- Player profiles, `http.json` (the manager sets it) and programs cannot be edited here.

## SPT's own panel

The page links to SPT's panel on port 6969, for game settings and profiles, and shows the first password. Your browser warns about the certificate because SPT makes its own. The manager keeps the settings you change there, also when you update.

Sign out of the manager before you open SPT's panel. Browsers send cookies to every port of the same address, so a malicious server mod could otherwise use your sign-in.

## Backups

| Folder | Holds |
|---|---|
| `data/spt/profiles` | the players' profiles |
| `data/spt/mods` | server mods |
| `data/manager/backups` | the last 10 backups, one from before each server mod change |

Files that did not change are shared between these backups, so ten of them take little more space than one. Copy a file out before you edit it. These backups are only made when server mods change. For your own, stop the container and copy the whole `data` folder as root, so that the owners stay the same:

```bash
docker compose stop
sudo cp -a data data-copy
docker compose start
```

The manager never puts old profiles back by itself. To do it yourself:

```bash
docker compose stop
sudo ls data/manager/backups
sudo cp data/manager/backups/<date>/profiles/<profile>.json data/spt/profiles/
docker compose start
```

## Move to another computer

Everything is in this folder. Stop SPT and pack the folder as root, so that the owners stay the same:

```bash
docker compose stop
sudo tar czf ../spt-move.tgz --numeric-owner -C .. "$(basename "$PWD")"
```

Copy `spt-move.tgz` to the other Linux computer, and there:

```bash
sudo tar xzpf spt-move.tgz --numeric-owner
cd SPT-Server-Manager # or what the folder was called
docker compose up -d
```

Players then need the new address in their launcher. Leave the old server stopped, or progress is split between the two. The file contains your password and the profiles, so keep it private.

## Update

- **Mods:** with the buttons on the page. Send players the new pack afterwards.
  - To change several mods with one restart, click **Add to queue** in each confirm window, then **Apply all** in the queue above the installed mods. It works for installs, updates, uploads, GitHub links and removals, takes the newest versions at that moment and shows them first. What cannot be done is left out and stays in the queue. If SPT does not accept the result, everything is undone and the queue stays.
  - Mods from the Forge bring the mods they need, while the Forge can be reached. If one is missing or too old later, the list says so and **Fix** gets it. For uploads and mods from GitHub, you have to look after this yourself.
  - While the page is open, it looks for updates every 30 minutes. **Check for updates** asks GitHub and the Forge at once. The Forge itself can take about 5 minutes to show a new version. Without the button, a new release on GitHub can take 2 hours to show up, because GitHub only allows 60 questions an hour.
- **The manager:** the page says when there is a new version. Run `docker compose pull`, then `docker compose up -d`, or use [the button](#the-update-panel-button). This restarts SPT. Everything in `data` stays. Do it in the folder you already have: in a new folder, Docker starts a second, empty server.
  - **From 1.0**, once: in `compose.yaml`, replace the four lines from `build:` to `image: spt-server-manager:local` with `image: ghcr.io/madmanbeavisx/spt-server-manager:1`. Keep everything else, then do the same as above.
- **SPT and Fika:** they come with a new version of the manager, as a pair that was tested together.

### New versions of SPT and Fika

The **Versions** card shows what you have, what is newer, and which of your mods do not support the next SPT. Look at it before you update: with one mod that does not fit, SPT loads no mods at all.

The first start after an update makes a backup of the profiles and mods in `data/manager/backups`, brings Fika to the matching version, and then starts SPT. Players need the same SPT, and the new pack if Fika changed.

If SPT does not run with your mods then, the Update panel button brings the previous version back by itself. That takes up to five minutes. If you updated with the two commands, the page says what is wrong. To go back by hand, put the previous version in both `image:` lines of `compose.yaml`, for example `:1.3.0` instead of `:1`, and run `docker compose up -d`. The profiles are not put back by themselves. If you need the old ones, they are in the backup.

- A newer Fika that is not tested with your SPT yet is not part of **Update all**. You can still install it with its own button.
- To hold Fika at a version yourself, add `FIKA_VERSION: "3.0.0"` under `environment` in `compose.yaml`. An older Fika is brought up to it, but a newer one is never taken down.

### The Update panel button

A container cannot replace itself, so the button needs a second small container, the updater. It is off at first:

1. In `compose.yaml`, delete the line `profiles: ["off"]` under `updater`. If your file is from before 1.2 and has no `updater`, take the new [`compose.yaml`](compose.yaml) and put your own values in it. The `updater:/updater` line under `spt` is needed too.
2. Run `docker compose up -d`.

The button appears when there is a new version. The updater downloads it, stops SPT, and starts the new version with your settings. If that does not work, the previous version comes back and the page says why.

**Know what you turn on:** the updater controls Docker, and whoever controls Docker controls the whole computer. So it has no network and no ports, and the page can only tell it "update now". Mods cannot reach it. If you would rather not have it, the two commands do the same.

- The updater itself is only renewed by `docker compose pull` and `docker compose up -d`. Do that now and then.
- It does not work for an image you built yourself.
- `docker compose logs updater` shows what it did.

## If something goes wrong

- **"Not running properly":** SPT stopped by itself, or could not be stopped. Read the log on the page. You can click Stop, remove the last mod, then click Start.
- **A mod is listed but does nothing:** SPT skips a mod it cannot read and loads the others. The log says so when SPT starts.
- **"SPT does not accept one of the mods":** SPT then loads no mods at all, not even Fika. The page shows what SPT said about it. Remove or update it, then restart SPT.
- **"The last undo is not finished":** run `docker compose restart`. The manager finishes it before SPT starts.
- **"Access to the path … is denied":** a mod made a file that the manager cannot read. `docker compose restart` repairs the rights.
- **The disk is full:** free some space, then run `docker compose restart`.
- **Too many wrong passwords:** wait a minute. Behind Docker Desktop all visitors share one address, so this blocks everyone.
- **You forgot the password:** set a new one in `compose.yaml` and run `docker compose up -d`. This signs everyone out.

## Not included

- Headless clients in Docker or on another computer. For now they need [Windows without Docker](#headless-clients).
- HTTPS for the page, several admins, updates that start by themselves, and turning a mod off without removing it.

## Good to know

- Do not mount `user/mods` as a volume of its own. The undo would fail.
- The manager asks GitHub every 6 hours whether there is a new version. It sends nothing about your server. If SVM is installed, it also gets SVM's English texts from there once. If you installed mods from GitHub, it asks about their releases too. Only if you set up the [Discord bot](#discord-bot), it connects to Discord.
- `data/manager` belongs to user 900 and only that user and root can read it.
- Use a Linux disk for `data`, and not a folder from Windows (see [On Windows](#on-windows)).

## For developers

- `src/Manager.Core`: Forge client, archives, mod changes and undo, editing files, running SPT. `src/Manager.Web`: API and page. `docker/`: image and scripts. `src/SaveOnClose`: the server mod that saves profiles when SPT closes. It needs SPT's files, so only the image build builds it. `src/ServerSettings`: the plugin and the patcher that set client mod settings in the players' game. Each is built by itself, and only needs BepInEx's packages.
- Unit tests: `dotnet test` (.NET 10). Some only run on Linux.
- `versions.json` names the tested pair. A job on GitHub (`.github/workflows/versions.yml`) looks every day for a new SPT or Fika, tests small steps such as SPT 5.0.2 with the container tests, and publishes them as a new version. For big ones, such as SPT 5.1, it opens an issue. `dotnet run --project tools/Versions -- find` shows what it would do.
- The downloads without Docker: `docker build -f docker/Dockerfile --target standalone -o artifacts/standalone .` makes both, on any system with Docker. `tests/standalone/smoke.mjs` tries one for real, and says at its top how. The version of .NET in them is set in `docker/Dockerfile` and is not renewed by itself.
- Container tests with the real SPT and Fika, in containers of their own: `docker compose -f compose.yaml -f compose.build.yaml build`, then `node tests/container/smoke.mjs`. The Forge is only tried with `--only forge`.
- `tests/game/game-check.ps1` tries the client parts in a real SPT 5.0 game, without changing it.
- To run your own build, use the same two files with `up -d --build`. The version of SPT is set in `docker/Dockerfile`.
- Pushing a tag such as `v1.1.0` publishes the image.
- The page without SPT: `dotnet run --project src/Manager.Web -- --fake-server` with `ASPNETCORE_ENVIRONMENT=Development`. It needs `MANAGER_PASSWORD`, `SPT_DIR`, `DATA_DIR`, `PRISTINE_CONFIGS` and `SPT_VERSION`.

## Licence

The code in this project is under the [MIT licence](LICENSE.md). It uses [SharpCompress](https://github.com/adamhathcock/sharpcompress), [YamlDotNet](https://github.com/aaubry/YamlDotNet), [Discord.Net](https://github.com/discord-net/Discord.Net) and [Newtonsoft.Json](https://www.newtonsoft.com/json), which are MIT too, and the page uses [GridStack](https://gridstackjs.com), also MIT.

SPT and Fika are not part of this project and have their own licence, CC BY-NC-SA 4.0, which does not allow commercial use. The image contains the SPT server as its team published it, so that licence applies to the image too. The downloads without Docker contain Microsoft's [.NET](https://github.com/dotnet/dotnet) (MIT) but not SPT: the manager gets that from its team's release page. It downloads Fika from its releases on GitHub.

Escape from Tarkov belongs to Battlestate Games. Players need their own copy of the game.
