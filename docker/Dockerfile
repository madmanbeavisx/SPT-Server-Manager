FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Manager.Core/Manager.Core.csproj Manager.Core/
COPY src/Manager.Web/Manager.Web.csproj Manager.Web/
RUN dotnet restore Manager.Web
COPY src/ ./
RUN dotnet publish Manager.Web --no-restore -c Release -o /app -p:UseAppHost=false

# The number after @ is this exact image, so that a changed 5.0.0 cannot slip in. Change both together.
FROM ghcr.io/sp-tushonka/server-csharp:5.0.0@sha256:2050ecbdce9f5e8ff40fa7148adc822f3e94a62ca497f554cac53347ca8204d7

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
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --start-interval=2s --retries=3 \
    CMD ["curl", "-fsS", "-o", "/dev/null", "http://localhost:8080/healthz"]

ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/entrypoint.sh"]
CMD []
