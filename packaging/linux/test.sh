#!/bin/bash
# SPDX-License-Identifier: MIT
# Prüft ein Paket in einem Container mit systemd: einrichten, aktualisieren, wiederholen, entfernen, Daten behalten, purge.
#   test.sh <abbild> <älteres paket> <paket>      z. B. test.sh debian:13 alt/vorrat-linux-x64.deb publish/vorrat-linux-x64.deb
# Abbilder: Debian, Ubuntu (deb), Fedora, RHEL und Verwandte (rpm). Braucht podman; anderer Aufruf mit PODMAN="sudo podman".
set -euo pipefail

if [ $# -ne 3 ]; then sed -n '3,5s/^# \?//p' "$0" >&2; exit 2; fi
image=$1 old=$(realpath "$2") new=$(realpath "$3")
kind=${new##*.}
read -ra podman <<<"${PODMAN:-podman}"
name=vorrat-paket-$$
data=/var/lib/ictbaden/vorrat
port=9330

# shellcheck disable=SC2329 # läuft über trap
finish() {
    code=$?
    if [ "$code" -ne 0 ]; then "${podman[@]}" exec "$name" journalctl -u ictbaden-vorrat --no-pager -n 50 >&2 || true; fi
    "${podman[@]}" rm -f -t 5 "$name" >/dev/null 2>&1 || true
    exit "$code"
}
trap finish EXIT

run() { "${podman[@]}" exec -e DEBIAN_FRONTEND=noninteractive "$name" "$@"; }
sh() { run sh -c "$1"; }
step() { echo "== $image: $*"; }
fail() { echo "FEHLER ($image): $*" >&2; exit 1; }
check() { local text=$1; shift; "$@" >/dev/null 2>&1 || fail "$text"; } # check <was gelten soll> <befehl...>
refuse() { local text=$1; shift; if "$@" >/dev/null 2>&1; then fail "$text"; fi; }

ready() {
    for _ in $(seq 60); do
        if run curl -fsS "http://127.0.0.1:$port/health/ready" >/dev/null 2>&1; then return; fi
        sleep 1
    done
    fail "Der Server wird auf Port $port nicht bereit."
}
version() { if [ "$kind" = deb ]; then run dpkg-query -W -f '${Version}' ictbaden-vorrat; else run rpm -q --qf '%{VERSION}-%{RELEASE}' ictbaden-vorrat; fi; }
pid() { run systemctl show -P MainPID ictbaden-vorrat; }
code() { run cat $data/einrichtungscode.txt; }
install() { if [ "$kind" = deb ]; then run apt-get install -y --allow-downgrades "$@"; else run dnf install -y "$@"; fi; }
remove() { if [ "$kind" = deb ]; then run apt-get remove -y ictbaden-vorrat; else run dnf remove -y ictbaden-vorrat; fi; }

step "Container mit systemd"
if [ "$kind" = deb ]; then
    setup='apt-get update -q && apt-get install -y -q --no-install-recommends systemd systemd-sysv dbus curl ca-certificates && rm -f /usr/sbin/policy-rc.d' # Abbilder verbieten damit das Starten von Diensten
else
    setup='dnf install -y -q systemd && { command -v curl >/dev/null || dnf install -y -q curl; }'
fi
"${podman[@]}" run -d --name "$name" --privileged --systemd=always -v "$(dirname "$old")":/alt:ro,z -v "$(dirname "$new")":/neu:ro,z \
    "$image" bash -c "($setup) >/setup.log 2>&1 || { cat /setup.log; exit 1; }; exec /sbin/init" >/dev/null
for _ in $(seq 300); do
    state=$(run systemctl is-system-running 2>/dev/null || true)
    case "$state" in running | degraded) break ;; esac
    [ "$("${podman[@]}" inspect -f '{{.State.Running}}' "$name")" = true ] || { "${podman[@]}" logs "$name" >&2; fail "Der Container läuft nicht."; }
    sleep 1
done
case "${state:-}" in running | degraded) ;; *) fail "systemd wird nicht fertig: ${state:-}" ;; esac

step "Einrichten"
install "/alt/$(basename "$old")" | tail -n 12
if [ "$kind" = rpm ]; then
    refuse "Fedora und RHEL schalten Dienste nicht von selbst ein" run systemctl is-enabled ictbaden-vorrat
    run systemctl enable --now ictbaden-vorrat
fi
ready
check "Der Dienst ist eingeschaltet" run systemctl is-enabled ictbaden-vorrat
check "Den Einrichtungscode gibt es" run test -s $data/einrichtungscode.txt
[ "$(sh "ps -o uid= -p $(pid) 2>/dev/null || stat -c %u /proc/$(pid)" | tr -d ' ')" != 0 ] || fail "Der Dienst läuft als root."
[ "$(run stat -Lc %a $data)" = 700 ] || fail "Der Datenordner ist nicht geschlossen."
[ "$(run stat -c %a /etc/ictbaden/vorrat/vorrat.env)" = 600 ] || fail "vorrat.env ist lesbar."
check "Das Programm liegt im Suchpfad" run vorrat --version

step "Einstellungen aus /etc"
port=9340
sh "sed -i 's|^#VORRAT_URLS=.*|VORRAT_URLS=http://127.0.0.1:$port|' /etc/ictbaden/vorrat/vorrat.env"
run systemctl restart ictbaden-vorrat
ready

step "Befehle als root"
run /opt/ictbaden/vorrat/vorrat backup >/dev/null # unmittelbar, wie aus dem Archiv
[ -z "$(sh "find $data/ -user 0")" ] || fail "Das Programm selbst hinterlässt Dateien, die der Dienst nicht lesen kann."
run vorrat certificate client --name updates.example.com >/dev/null
run vorrat backup >/dev/null
[ -z "$(sh "find $data/ -user 0")" ] || fail "Ein Befehl als root hinterlässt Dateien, die der Dienst nicht lesen kann."
refuse "Den Dienst hat schon das Paket eingerichtet" run vorrat service install
run systemctl restart ictbaden-vorrat
ready
[ "$(sh "curl -ks -o /dev/null -w '%{http_code}' https://127.0.0.1:8531/")" != 000 ] || fail "Der Windows-Zugang öffnet nicht."
before=$(code) first=$(version) process=$(pid)

step "Aktualisieren von $first"
install "/neu/$(basename "$new")" | tail -n 12
ready
[ "$(version)" != "$first" ] || fail "Die Fassung ist noch $first."
[ "$(pid)" != "$process" ] || fail "Der Dienst wurde nicht neu gestartet."
[ "$(code)" = "$before" ] || fail "Die Daten sind nicht dieselben."
check "Eigene Einstellungen bleiben" run grep -q "^VORRAT_URLS=http://127.0.0.1:$port" /etc/ictbaden/vorrat/vorrat.env

step "Dieselbe Fassung noch einmal"
if [ "$kind" = deb ]; then run apt-get install -y --reinstall "/neu/$(basename "$new")" >/dev/null; else run dnf reinstall -y "/neu/$(basename "$new")" >/dev/null; fi
ready
check "Der Dienst bleibt eingeschaltet" run systemctl is-enabled ictbaden-vorrat

step "Abgeschaltet bleibt abgeschaltet"
run systemctl disable --now ictbaden-vorrat
install "/alt/$(basename "$old")" >/dev/null 2>&1 || run dnf downgrade -y "/alt/$(basename "$old")" >/dev/null
install "/neu/$(basename "$new")" >/dev/null
refuse "Eine Aktualisierung schaltet den Dienst nicht wieder ein" run systemctl is-enabled ictbaden-vorrat
refuse "Eine Aktualisierung startet einen abgeschalteten Dienst nicht" run systemctl is-active ictbaden-vorrat
run systemctl enable --now ictbaden-vorrat
ready

step "Entfernen"
remove >/dev/null
refuse "Nach dem Entfernen läuft nichts mehr" run systemctl is-active ictbaden-vorrat
refuse "Nach dem Entfernen antwortet niemand" run curl -fs "http://127.0.0.1:$port/health/live"
refuse "Das Programm ist weg" run test -e /opt/ictbaden/vorrat/vorrat
[ "$(code)" = "$before" ] || fail "Die Daten fehlen nach dem Entfernen."

step "Wieder einrichten"
install "/neu/$(basename "$new")" >/dev/null
if [ "$kind" = rpm ]; then
    # rpm legt geänderte Einstellungen beim Entfernen als .rpmsave ab
    port=9330
    run systemctl enable --now ictbaden-vorrat
fi
ready
[ "$(code)" = "$before" ] || fail "Die Daten wurden nicht wieder benutzt."

if [ "$kind" = deb ]; then
    step "Purge"
    run apt-get purge -y ictbaden-vorrat >/dev/null
    for path in /var/lib/ictbaden /var/lib/private/ictbaden /var/cache/ictbaden-vorrat /var/cache/private/ictbaden-vorrat /etc/ictbaden /opt/ictbaden; do
        refuse "$path ist nach purge weg" run ls -d "$path"
    done
    refuse "Das Paket ist vollständig weg" run dpkg -s ictbaden-vorrat
else
    remove >/dev/null
fi
[ -z "$(sh "systemctl list-unit-files 'ictbaden-vorrat*' --no-legend 2>/dev/null")" ] || fail "Reste der Einheit sind noch da."
echo "Paket bestanden: $image, $(basename "$new")"
