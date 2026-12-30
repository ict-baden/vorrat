# syntax=docker/dockerfile:1
# SPDX-License-Identifier: MIT
# Container von Vorrat (Ubuntu 24.04, ohne root). Bauen im Hauptordner des Repos:
#   docker build -f packaging/Dockerfile --build-arg REVISION=$(git rev-parse HEAD) -t vorrat .
# Der Bau läuft immer auf der Architektur des Rechners und übersetzt für das Ziel (linux/amd64, linux/arm64).

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG TARGETARCH
ARG REVISION=
ENV DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true
WORKDIR /src
COPY . .
# Als Ordner statt als eine Datei: Im Container muss dann nichts entpackt werden, das Dateisystem darf schreibgeschützt sein.
RUN case "$TARGETARCH" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) echo "Architektur $TARGETARCH wird nicht unterstützt" >&2; exit 1 ;; esac \
 && dotnet publish src/Vorrat -c Release -r "$rid" --self-contained -p:SourceRevisionId="$REVISION" -o /app \
 && mkdir -p /daten

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
LABEL org.opencontainers.image.title="Vorrat" \
      org.opencontainers.image.description="Self-hosted update server for Windows computers" \
      org.opencontainers.image.source="https://github.com/ict-baden/vorrat" \
      org.opencontainers.image.vendor="ICT Baden GmbH" \
      org.opencontainers.image.licenses="MIT"
COPY --from=build /app /opt/ictbaden/vorrat
# Konto „app“ (1654) aus dem Basisabbild; ein neues Volume übernimmt den Besitzer dieses Ordners.
COPY --from=build --chown=1654:1654 --chmod=0700 /daten /var/lib/ictbaden/vorrat
ENV VORRAT_DATA=/var/lib/ictbaden/vorrat \
    VORRAT_URLS=http://*:9330 \
    VORRAT_LOG_FILE=false
USER 1654:1654
WORKDIR /opt/ictbaden/vorrat
VOLUME /var/lib/ictbaden/vorrat
# 9330 Verwaltung; 8531 (HTTPS) und 8530 (HTTP) für die Windows-Rechner, sobald ein Zertifikat da oder VORRAT_CLIENT_URLS gesetzt ist
EXPOSE 9330 8531 8530
# Die lange Anlaufzeit gilt der Aktualisierung einer großen Datenbank: So lange heißt der Container „starting“ statt „unhealthy“, und niemand beendet ihn mittendrin. Bereit ist er trotzdem sofort.
# Ohne curl im Abbild: bash spricht HTTP selbst. Wer VORRAT_URLS auf HTTPS oder einen anderen Port stellt, setzt eine eigene Prüfung.
HEALTHCHECK --interval=30s --timeout=5s --start-period=1h CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/9330 && printf 'GET /health/ready HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && read -r _ status _ <&3 && [ \"$status\" = 200 ]"]
ENTRYPOINT ["./vorrat"]
