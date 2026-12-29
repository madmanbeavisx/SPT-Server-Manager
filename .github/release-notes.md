
## Without Docker

Take the `win-x64.zip` for Windows or the `linux-x64.tar.gz` for Linux below. [How to set it up](https://github.com/madmanbeavisx/SPT-Server-Manager#without-docker). To update, close the manager, extract the new download over its folder and start it again.

## Update with Docker

Your mods, profiles and settings stay. Updating restarts SPT, so do it when nobody is playing.

If you turned on the **Update panel** button, click it. Otherwise do this **in the folder you already have**. In a new folder, Docker starts a second, empty server.

```
docker compose pull
docker compose up -d
```

**Coming from 1.0?** See "Update" in the [README](https://github.com/madmanbeavisx/SPT-Server-Manager#readme) first.

This is an unofficial project, not made or supported by the SPT, Fika, Forge or SVM teams. The image contains the SPT server, which is under CC BY-NC-SA 4.0. The downloads do not contain it.
