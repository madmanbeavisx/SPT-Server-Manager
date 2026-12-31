SPT Server Manager for Linux (Intel or AMD, 64-bit)

1. Extract this into a folder of its own:
     mkdir -p ~/spt-server-manager && tar -xzf SPT-Server-Manager-*-linux-x64.tar.gz -C ~/spt-server-manager
2. Start it as an ordinary user, not as root:
     cd ~/spt-server-manager && ./SPT-Server-Manager
3. Open the address it shows. It works from another computer too.

Ctrl+C stops the manager and SPT.

  ./SPT-Server-Manager autostart on      starts it with the computer (systemd). It asks for your password for sudo.
  ./SPT-Server-Manager autostart off     undoes that
  ./SPT-Server-Manager reset-password    if you forgot the password

.NET needs the libraries ICU and OpenSSL, which most systems have. If it says that one is missing, install it, for
example with "sudo apt install libicu-dev libssl3".

To update: stop the manager, extract the new file over this folder, and start it again. "data" and "spt" are yours and
stay. If it starts with the computer:
  sudo systemctl stop spt-server-manager     before
  sudo systemctl start spt-server-manager    after

"SPT_Runtime" only holds a small server mod of the manager, which it puts into your SPT by itself. "BepInEx" only holds the
plugin that gives your settings to the players. The manager sends it to them. Leave both there.

To remove everything: run "autostart off" if you used it, stop the manager and delete this folder. That also deletes the
profiles of an SPT server that the manager set up. In an SPT folder of your own, also delete
user/mods/spt-server-manager.

Everything else: https://github.com/madmanbeavisx/SPT-Server-Manager
