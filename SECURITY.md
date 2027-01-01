# Security

Please report a security problem privately: on GitHub, open the **Security** tab and choose **Report a vulnerability**. Do not open a public issue for it. Fixes are made for the newest version only.

## What to expect from the manager

- It is made for a home network or a VPN. The page uses plain HTTP, so do not open its port to the internet.
- Whoever has the password can install server mods, and server mods are programs. Treat the password like one for the computer itself.
- With the Discord bot, whoever has a role you chose can start and stop the server, and whoever can give out that role decides who that is.
- Server mods can read and change everything SPT can, including profiles. The manager cannot tell whether a mod is safe.
- With Docker, SPT and the manager run as different users, and neither is root. This only works if `data` is on a Linux disk or in Docker volumes.
- **Without Docker, SPT runs as the same user as the manager.** A server mod can then read and change the manager's files too, such as the hash of your password and the backups, and whatever else that user may open. With `autostart on`, Windows uses an account of its own for it, which cannot open your own files. It can change the manager's programs, so a bad mod could too, and `autostart off` runs them with administrator rights. Only install mods that you trust. On Linux you can make a user of its own for it.
- To set it up without Docker, the page asks for a code that only the program's window shows.
