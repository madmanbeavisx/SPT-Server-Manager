# Security

Please report a security problem privately: on GitHub, open the **Security** tab and choose **Report a vulnerability**. Do not open a public issue for it. Fixes are made for the newest version only.

## What to expect from the manager

- It is made for a home network or a VPN. The page uses plain HTTP, so do not open its port to the internet.
- Whoever has the password can install server mods, and server mods are programs. Treat the password like one for the computer itself.
- Server mods can read and change everything SPT can, including profiles. The manager cannot tell whether a mod is safe.
- SPT and the manager run as different users, and neither is root. This only works if `data` is on a Linux disk or in Docker volumes.
