# The number after @ is this exact image, so that a changed one cannot slip in. versions.json has the same, and
# tools/Versions changes both.
FROM ghcr.io/sp-tushonka/server-csharp:5.0.1@sha256:9edec63d11e32f6ccdc594f752294858421601b81636d87c3c54f349f6b17d4a AS spt

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Manager.Core/Manager.Core.csproj Manager.Core/
COPY src/Manager.Web/Manager.Web.csproj Manager.Web/
RUN dotnet restore Manager.Web
COPY src/ ./
# Two folders above the project, as in the repository.
COPY versions.json /
RUN dotnet publish Manager.Web --no-restore -c Release -o /app -p:UseAppHost=false

# The two parts that run in the players' game. They only need BepInEx to compile.
RUN dotnet build ServerSettings/Plugin -c Release -o /server-settings/plugin \
    && dotnet build ServerSettings/Patcher -c Release -o /server-settings/patcher \
    && install -D -m 0644 /server-settings/plugin/ServerSettings.dll \
        /app/server-settings/BepInEx/plugins/ServerSettings/ServerSettings.dll \
    && install -D -m 0644 /server-settings/patcher/ServerSettings.Patcher.dll \
        /app/server-settings/BepInEx/patchers/ServerSettings/ServerSettings.Patcher.dll

# The manager's own server mod. It needs SPT's files.
COPY --from=spt /opt/spt/SPTarkov.Server.Core.dll /opt/spt/SPTarkov.Common.dll /opt/spt/SPTarkov.DI.dll /opt/spt/SemanticVersioning.dll /spt/
RUN dotnet build SaveOnClose -c Release -p:SptServerDir=/spt -o /save-on-close \
    && install -D -m 0644 /save-on-close/SaveOnClose.dll /app/save-on-close/SaveOnClose.dll

# ---- The downloads for Windows and Linux without Docker ----
#   docker build -f docker/Dockerfile --target standalone -o artifacts/standalone .
# The image does not need these stages, so its build leaves them out.
FROM build AS standalone-files
# Microsoft's .NET with ASP.NET Core, for the manager and SPT. The checksums are from
# https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
ARG DOTNET=10.0.16
ARG DOTNET_WIN=f269067d5c062825b6fde8a098fe04454827dc33f61a553214526b436199d717dd800e601e4c357deb49662614ce30a1cc7e809b6d12ee0e6c8bacf94beb6c8f
ARG DOTNET_LINUX=83b3fb5c730d118e3dfc23b3ec3bc52b3340bf793a73ed16c1e4d15fc8baf85ebe4b4d52f5ca2dc542dda67a55c060bc8911204ba2f3217d4b644b966cf1aa72
RUN apt-get update && apt-get install -y --no-install-recommends unzip zip && rm -rf /var/lib/apt/lists/*
WORKDIR /dotnet
RUN url=https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/$DOTNET/aspnetcore-runtime-$DOTNET \
    && curl -fsSL -o win.zip $url-win-x64.zip && curl -fsSL -o linux.tar.gz $url-linux-x64.tar.gz \
    && echo "$DOTNET_WIN  win.zip" | sha512sum -c - && echo "$DOTNET_LINUX  linux.tar.gz" | sha512sum -c -
WORKDIR /src
# The small programs that start app/Manager.Web.dll with the .NET next to that folder.
RUN for system in win-x64 linux-x64; do \
        dotnet publish Manager.Web -r $system --self-contained false -c Release -o /starters/$system \
            -p:AppHostDotNetSearch=AppRelative -p:AppHostRelativeDotNet=../dotnet || exit 1; \
    done
COPY LICENSE.md docker/standalone/ /texts/
COPY docker/standalone.sh /
RUN sh /standalone.sh

FROM scratch AS standalone
COPY --from=standalone-files /downloads /

# ---- The image ----
FROM spt

# tini is the container's first process. It clears away what ended programs leave behind, and passes on Docker's
# request to stop.
RUN apt-get update \
    && apt-get install -y --no-install-recommends sudo tini \
    && rm -rf /var/lib/apt/lists/*

# The manager may do three things as root and nothing else. Its user ID is fixed, because it owns /data.
# spt-signal is only used by spt-ctl, while it sends a signal to SPT.
RUN useradd --system --uid 900 --user-group --home-dir /nonexistent --shell /usr/sbin/nologin manager \
    && useradd --system --uid 901 --user-group --home-dir /nonexistent --shell /usr/sbin/nologin spt-signal \
    && ctl=/usr/local/bin/spt-ctl \
    && echo "manager ALL=(root) NOPASSWD: $ctl start, $ctl stop, $ctl kill" >/etc/sudoers.d/manager \
    && chmod 0440 /etc/sudoers.d/manager \
    && visudo -c -q

# SPT's own settings as they came, to tell later what the user changed.
RUN mkdir -p /opt/manager /data && cp -r /opt/spt/SPT_Data/configs /opt/manager/pristine-configs

COPY --chmod=0755 docker/entrypoint.sh docker/spt-ctl /usr/local/bin/
COPY --from=build /app /opt/manager/app
COPY LICENSE.md docker/NOTICE.txt /opt/manager/
WORKDIR /opt/manager/app

# NarcoNet and other sync mods look for client mods here. entrypoint.sh makes the folder.
ENV SERVED_CLIENT_DIR=/opt/BepInEx

# Shared with the updater. See compose.yaml.
ENV UPDATER_DIR=/updater

# Cleared, because the manager sets its own port and would write a warning about this one.
ENV ASPNETCORE_HTTP_PORTS=

LABEL org.opencontainers.image.title="SPT Server Manager" \
      org.opencontainers.image.source="https://github.com/madmanbeavisx/SPT-Server-Manager" \
      org.opencontainers.image.licenses="MIT AND CC-BY-NC-SA-4.0"

EXPOSE 6969 8080
# The first start with a new SPT is only healthy when SPT runs, which can take minutes. The updater waits five.
HEALTHCHECK --interval=30s --timeout=5s --start-period=300s --start-interval=2s --retries=3 \
    CMD ["curl", "-fsS", "-o", "/dev/null", "http://localhost:8080/healthz"]

ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/entrypoint.sh"]
CMD []
