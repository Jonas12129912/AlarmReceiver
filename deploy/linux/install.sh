#!/bin/bash
# AlarmReceiver unter Debian (12/13, systemd) installieren oder aktualisieren.
#
# Aufruf als root im Ordner der Linux-Veröffentlichung (dotnet publish ... -r linux-x64 --self-contained):
#   bash deploy/linux/install.sh                  Installation bzw. Update
#   bash deploy/linux/install.sh --keyring-cert   zusätzlich Zertifikat für den Schlüsselring einrichten
#   bash deploy/linux/install.sh --rollback       vorherige Programmversion wiederherstellen
set -euo pipefail

APP_DIR=/opt/alarmreceiver
DATA_DIR=/var/lib/alarmreceiver
SERVICE=alarmreceiver
SERVICE_USER=alarmreceiver
CREDENTIAL=/etc/credstore.encrypted/alarmreceiver-keyring.pfx
HEALTH_URL=${HEALTH_URL:-http://127.0.0.1:5080/health}

SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
KEYRING_CERT=0
ROLLBACK=0
for arg in "$@"; do
  case "$arg" in
    --keyring-cert) KEYRING_CERT=1 ;;
    --rollback) ROLLBACK=1 ;;
    -h|--help) sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Unbekannte Option: $arg" >&2; exit 2 ;;
  esac
done

info() { printf '\n== %s\n' "$*"; }
fail() { printf 'FEHLER: %s\n' "$*" >&2; exit 1; }

[ "$(id -u)" -eq 0 ] || fail "Bitte als root ausführen (sudo bash $0)."
command -v systemctl >/dev/null || fail "systemd wird benötigt."

# Wartet, bis der Dienst läuft und /health „gesund“ meldet (curl optional). 404 = ältere Version ohne /health,
# deren Weboberfläche aber antwortet (nach --rollback).
wait_healthy() {
  for _ in $(seq 1 60); do
    if systemctl is-active --quiet "$SERVICE"; then
      if ! command -v curl >/dev/null; then return 0; fi
      case "$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "$HEALTH_URL")" in
        200|404) return 0 ;;
      esac
    fi
    sleep 2
  done
  return 1
}

if [ "$ROLLBACK" -eq 1 ]; then
  [ -d "$APP_DIR.prev" ] || fail "Keine vorherige Version in $APP_DIR.prev."
  info "Vorherige Programmversion wiederherstellen"
  systemctl stop "$SERVICE"
  rm -rf "$APP_DIR.failed"
  mv "$APP_DIR" "$APP_DIR.failed"
  mv "$APP_DIR.prev" "$APP_DIR"
  echo "Hinweis: Hat die neue Version die Datenbank migriert, liegt die Sicherung davor in $DATA_DIR/backups."
  echo "Ältere Versionen können die migrierte Datenbank eventuell nicht lesen; dann die Sicherung als"
  echo "$DATA_DIR/alarmreceiver.db zurückspielen (Dienst gestoppt, -wal/-shm entfernen, Eigentümer $SERVICE_USER)."
  systemctl start "$SERVICE"
  wait_healthy || fail "Dienst startet nicht: journalctl -u $SERVICE -e"
  echo "Dienst läuft wieder."
  exit 0
fi

[ -x "$SRC/AlarmReceiver" ] || [ -f "$SRC/AlarmReceiver" ] || fail "$SRC enthält keine Linux-Veröffentlichung (Datei AlarmReceiver fehlt)."
[ -f "$SRC/deploy/linux/alarmreceiver.service" ] || fail "Unit-Datei fehlt in $SRC/deploy/linux."

info "Abhängigkeiten"
if ! ldconfig -p | grep -q 'libicuuc\.so'; then
  apt-get update -qq
  ICU=$(apt-cache search --names-only '^libicu[0-9]+$' | awk '{print $1}' | sort -V | tail -1)
  [ -n "$ICU" ] || fail "Kein libicu-Paket gefunden."
  apt-get install -y -qq "$ICU"
fi
echo "ICU vorhanden."

info "Dienstbenutzer"
if id "$SERVICE_USER" >/dev/null 2>&1; then
  echo "$SERVICE_USER vorhanden."
else
  useradd --system --no-create-home --home-dir "$DATA_DIR" --shell /usr/sbin/nologin "$SERVICE_USER"
  echo "$SERVICE_USER angelegt."
fi

UPDATE=0
if [ -d "$APP_DIR" ]; then
  UPDATE=1
  info "Update: laufenden Dienst stoppen, bisherige Version nach $APP_DIR.prev"
  systemctl stop "$SERVICE" 2>/dev/null || true
  rm -rf "$APP_DIR.prev"
  mv "$APP_DIR" "$APP_DIR.prev"
else
  info "Neuinstallation nach $APP_DIR"
fi

mkdir -p "$APP_DIR"
cp -a "$SRC/." "$APP_DIR/"
rm -rf "$APP_DIR/deploy"
if [ -f "$APP_DIR.prev/appsettings.Production.json" ]; then
  cp -a "$APP_DIR.prev/appsettings.Production.json" "$APP_DIR/"
  echo "Eigene Einstellungen (appsettings.Production.json) übernommen."
fi
chown -R root:root "$APP_DIR"
find "$APP_DIR" -type d -exec chmod 755 {} +
find "$APP_DIR" -type f -exec chmod 644 {} +
chmod 755 "$APP_DIR/AlarmReceiver"
[ -f "$APP_DIR/createdump" ] && chmod 755 "$APP_DIR/createdump"

if [ "$KEYRING_CERT" -eq 1 ]; then
  info "Zertifikat für den Schlüsselring"
  if [ -f "$CREDENTIAL" ]; then
    echo "Bereits eingerichtet ($CREDENTIAL), unverändert."
  else
    command -v openssl >/dev/null || apt-get install -y -qq openssl
    TMP=$(mktemp -d)
    trap 'rm -rf "$TMP"' EXIT
    (
      umask 077
      openssl req -x509 -newkey rsa:3072 -nodes -days 36500 -subj "/CN=AlarmReceiver Schluesselring $(hostname)" \
        -keyout "$TMP/keyring.key" -out "$TMP/keyring.crt" 2>/dev/null
      openssl pkcs12 -export -inkey "$TMP/keyring.key" -in "$TMP/keyring.crt" -passout pass: -out "$TMP/keyring.pfx"
      mkdir -p "$(dirname "$CREDENTIAL")"
      systemd-creds encrypt --name=alarmreceiver-keyring.pfx "$TMP/keyring.pfx" "$CREDENTIAL"
      BACKUP="/root/alarmreceiver-keyring-$(date +%Y%m%d-%H%M%S).pfx"
      cp "$TMP/keyring.pfx" "$BACKUP"
      echo "Eingerichtet. Sicherungskopie: $BACKUP"
      echo "WICHTIG: Diese Datei außerhalb des Servers sicher aufbewahren und hier löschen. Ohne sie sind"
      echo "gespeicherte AES-Schlüssel und das SMTP-Passwort nach einem Serverwechsel nicht mehr lesbar."
    )
  fi
fi

info "systemd-Unit"
install -m 644 "$SRC/deploy/linux/alarmreceiver.service" /etc/systemd/system/alarmreceiver.service
systemctl daemon-reload
systemctl enable "$SERVICE" >/dev/null 2>&1
systemctl restart "$SERVICE"

info "Start prüfen"
if ! wait_healthy; then
  journalctl -u "$SERVICE" -n 30 --no-pager -o cat || true
  if [ "$UPDATE" -eq 1 ]; then
    fail "Dienst startet nicht. Vorherige Version wiederherstellen: bash $0 --rollback"
  fi
  fail "Dienst startet nicht (siehe Journal oben)."
fi
if command -v curl >/dev/null; then curl -s --max-time 5 "$HEALTH_URL" || true; echo; fi

HOST=$(hostname -f 2>/dev/null || hostname)
info "Fertig"
echo "Weboberfläche: https://$HOST:5443 (selbstsigniertes Zertifikat, Browserwarnung erwartet) bzw. http://$HOST:5080"
[ "$UPDATE" -eq 1 ] || echo "Erstanmeldung: admin / Initialpasswort aus AlarmReceiver:InitialAdminPassword (Standard: admin) – sofort ändern."
echo "Firewall: 5080/5443 (Web) sowie die VdS-Empfangsports (Standard 4100, 4101, 4200, 4201) freigeben."
echo "          Bei eingeschalteter App-Funktion zusätzlich den App-Port (Standard 5444) für den Reverse Proxy."
echo "Journal: journalctl -u $SERVICE -f"
