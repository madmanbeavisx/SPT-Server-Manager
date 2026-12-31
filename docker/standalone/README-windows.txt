SPT Server Manager for Windows

1. Extract this zip into a folder of its own, for example C:\SPT-Server-Manager. Not into "Program Files", and not into
   your game.
2. Start SPT-Server-Manager.exe. Windows may warn about an unknown publisher: click "More info", then "Run anyway".
3. If Windows asks about the network, allow private networks. Players cannot connect otherwise.
4. Follow the page that opens. If none opens, the window shows the address.

Keep the window open while people play. Closing it also stops SPT.

In a terminal in this folder:
  .\SPT-Server-Manager autostart on      starts it with the computer, without a window
  .\SPT-Server-Manager autostart off     undoes that
  .\SPT-Server-Manager reset-password    if you forgot the password

To update: close the manager, extract the new zip over this folder, and start it again. "data" and "spt" are yours and
stay. If it starts with the computer, run "autostart off" first and "autostart on" afterwards.

"SPT_Runtime" only holds a small server mod of the manager, which it puts into your SPT by itself. "BepInEx" only holds the
plugin that gives your settings to the players. The manager sends it to them. Leave both there.

To remove everything: run "autostart off" if you used it, close the manager and delete this folder. That also deletes the
profiles of an SPT server that the manager set up. In an SPT folder of your own, also delete
SPT_Runtime\user\mods\spt-server-manager.

Everything else: https://github.com/madmanbeavisx/SPT-Server-Manager
