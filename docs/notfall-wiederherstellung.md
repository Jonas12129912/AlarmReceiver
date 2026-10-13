# Notfall: Sicherung zurückspielen

Diese Anleitung beschreibt, wie der AlarmReceiver aus einer Sicherung wiederhergestellt wird – auf demselben Server
(z. B. beschädigte Datenbank, Fehlbedienung) oder auf einem neuen Server (Hardwareausfall), sowie die Rückkehr nach
einem fehlgeschlagenen Update.

**Während der Wiederherstellung empfängt der AlarmReceiver keine Meldungen.** Die Übertragungseinrichtungen melden
dann einen Ausfall des Übertragungswegs und wiederholen nicht quittierte Meldungen; falls vorhanden, übernimmt der
Ersatzweg bzw. die Ersatzempfangsstelle. Die Wiederherstellung deshalb zügig und ohne Unterbrechung durchführen.

## 1. Vorab klären

**Welche Sicherung?**

| Datei | Entsteht | Verwendung |
|---|---|---|
| `sicherung-<Datum>-<Uhrzeit>.zip` | täglich (Standard 02:30 Uhr), mit „Jetzt sichern“ oder beim Herunterladen | Normalfall: vollständiger Stand mit Datenbank, Schlüsselring, HTTPS-Zertifikat und Eventcodetabelle |
| `vor-migration-<Datum>-<Uhrzeit>-<Migration>.db` | automatisch vor einer Datenbankumstellung bei einem Update | nur für die Rückkehr zur vorherigen Programmversion (Abschnitt 4) |

Die Sicherungen liegen im Ordner `backups` des Datenverzeichnisses (Linux `/var/lib/alarmreceiver/backups`, Windows
`%ProgramData%\AlarmReceiver\backups`) bzw. im unter `AlarmReceiver:Backup:Directory` eingestellten Ordner, außerdem
überall dort, wohin Sicherungen kopiert oder heruntergeladen wurden. Die jüngste Sicherung **vor** dem Problem
wählen. Alles, was danach empfangen oder geändert wurde, fehlt nach der Wiederherstellung.

**Programmversion:** Eine Sicherung lässt sich mit derselben oder einer neueren Programmversion zurückspielen (die
Datenbank wird beim Start automatisch umgestellt), nicht mit einer älteren.

**Gespeicherte Geheimnisse:** AES-Schlüssel der Übertragungseinrichtungen, SecurIP-Schlüssel und das SMTP-Passwort
sind mit dem Schlüsselring verschlüsselt. Der Schlüsselring ist in der Sicherung enthalten, aber zusätzlich geschützt:

| System | Schutz des Schlüsselrings | Auf einem neuen Server zusätzlich nötig |
|---|---|---|
| Linux ohne Schlüsselring-Zertifikat | Dateirechte | nichts |
| Linux mit Schlüsselring-Zertifikat (`install.sh --keyring-cert`) | Zertifikat | die Sicherungskopie des Zertifikats (`alarmreceiver-keyring-<Datum>.pfx`) |
| Windows | DPAPI, an den Rechner gebunden | nicht möglich – Geheimnisse neu eingeben (Abschnitt 5) |

**Nicht in der Sicherung** und bei einem neuen Server separat bereitzuhalten: eigene Einstellungen
(Linux `/opt/alarmreceiver/appsettings.Production.json` und Ergänzungen der Unit aus `systemctl edit alarmreceiver`,
Windows `appsettings.Production.json` im Programmordner), ein eigenes HTTPS-Zertifikat außerhalb des
Datenverzeichnisses sowie Firewall-Regeln.

## 2. Linux

Alle Befehle als root. `SICHERUNG` ist der Pfad zur ZIP-Datei.

### 2.1 Auf demselben Server

```bash
SICHERUNG=/var/lib/alarmreceiver/backups/sicherung-20261007-023000.zip   # anpassen
systemctl stop alarmreceiver
cd /var/lib/alarmreceiver

# aktuellen Stand nicht löschen, sondern beiseitelegen (bleibt im geschützten Datenverzeichnis)
ALT=vor-wiederherstellung-$(date +%Y%m%d-%H%M%S)
mkdir "$ALT"
mv alarmreceiver.db* keys https *.json "$ALT"/ 2>/dev/null

# Sicherung entpacken (unzip ggf. mit „apt install unzip“ nachinstallieren)
unzip -o "$SICHERUNG" -d /var/lib/alarmreceiver
chown -R alarmreceiver:alarmreceiver /var/lib/alarmreceiver
chmod -R u=rwX,go= /var/lib/alarmreceiver

systemctl start alarmreceiver
journalctl -u alarmreceiver -n 50 --no-pager
```

Danach prüfen (Abschnitt 6). Den Ordner `vor-wiederherstellung-…` erst löschen, wenn alles in Ordnung ist.

### 2.2 Auf einem neuen Server

1. Programm installieren wie in der README beschrieben (`bash out/deploy/linux/install.sh`, **ohne**
   `--keyring-cert`). Eigene `appsettings.Production.json` nach `/opt/alarmreceiver` kopieren (enthält ggf.
   Passwörter: `chown root:alarmreceiver` und `chmod 640`) und eigene Unit-Ergänzungen
   (`systemctl edit alarmreceiver`) wieder einrichten.
2. Nur wenn der alte Server ein Schlüsselring-Zertifikat hatte: die Sicherungskopie des Zertifikats einspielen.

   ```bash
   mkdir -p /etc/credstore.encrypted
   systemd-creds encrypt --name=alarmreceiver-keyring.pfx alarmreceiver-keyring-20261007-110401.pfx \
     /etc/credstore.encrypted/alarmreceiver-keyring.pfx
   ```

3. Die Sicherung zurückspielen wie in 2.1. Der dabei beiseitegelegte Ordner enthält nur die leere Erstinstallation
   und kann gelöscht werden.

Fehlt in Schritt 2 das Zertifikat, obwohl der Schlüsselring damit verschlüsselt ist, startet der Dienst nicht und
meldet im Journal „Schlüsselring … ist mit einem Zertifikat verschlüsselt, es ist aber keines eingerichtet“. Dann das
Zertifikat einspielen und `systemctl restart alarmreceiver`. Ist die Zertifikatskopie verloren, die Ordner `keys` im
Datenverzeichnis leeren und vorgehen wie in Abschnitt 5.

## 3. Windows

In einer PowerShell als Administrator. `$sicherung` ist der Pfad zur ZIP-Datei.

### 3.1 Auf demselben Rechner

```powershell
$sicherung = "C:\ProgramData\AlarmReceiver\backups\sicherung-20261007-023000.zip"   # anpassen
$daten = "$env:ProgramData\AlarmReceiver"
Stop-Service AlarmReceiver   # wartet, bis der Dienst beendet ist (anders als „sc.exe stop“)

# aktuellen Stand nicht löschen, sondern beiseitelegen (bleibt im geschützten Datenverzeichnis); „alarmreceiver.db*“
# umfasst auch alarmreceiver.db-wal und -shm. -ErrorAction Stop: Ist eine Datei noch gesperrt, hier abbrechen.
$alt = Join-Path $daten ("vor-wiederherstellung-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
New-Item -ItemType Directory $alt | Out-Null
Get-ChildItem $daten | Where-Object { $_.Name -like "alarmreceiver.db*" -or $_.Name -in "keys", "https" -or $_.Extension -eq ".json" } |
    Move-Item -Destination $alt -ErrorAction Stop

# Eine zurückgebliebene alarmreceiver.db-wal würde auf die zurückgespielte Datenbank angewendet und sie beschädigen.
if (Get-ChildItem $daten -Filter "alarmreceiver.db*") { throw "Datenbankdateien noch vorhanden – nicht fortfahren." }

Expand-Archive $sicherung -DestinationPath $daten -Force
Start-Service AlarmReceiver
```

Bricht ein Schritt ab, nicht weitermachen: Dienststatus prüfen (`Get-Service AlarmReceiver` muss „Stopped“ zeigen)
und ggf. Programme schließen, die Dateien im Datenverzeichnis geöffnet haben (z. B. ein SQLite-Werkzeug).

Beim Start setzt der AlarmReceiver die Rechte des Datenverzeichnisses wieder auf SYSTEM, Administratoren und das
Dienstkonto. Danach prüfen (Abschnitt 6).

### 3.2 Auf einem neuen Rechner

Programm installieren und den Dienst einrichten wie in der README beschrieben, einmal starten und wieder stoppen
(legt das Datenverzeichnis mit den richtigen Rechten an), eigene `appsettings.Production.json` in den Programmordner
kopieren, dann vorgehen wie in 3.1. Der Schlüsselring des alten Rechners ist hier nicht lesbar: gespeicherte
Geheimnisse wie in Abschnitt 5 neu eingeben. Ausnahme: Der alte Rechner wurde aus einem Systemabbild
wiederhergestellt – dann gilt 3.1.

## 4. Zurück nach einem fehlgeschlagenen Update

Startet eine neue Programmversion nicht oder arbeitet sie fehlerhaft, zuerst die vorherige Programmversion
wiederherstellen. Hat die neue Version beim Start die Datenbank umgestellt, liegt im Ordner `backups` eine Datei
`vor-migration-…db` mit dem Stand davor; die ältere Version braucht diese Datenbank.

**Linux:**

```bash
bash out/deploy/linux/install.sh --rollback     # vorherige Programmversion
systemctl stop alarmreceiver
cd /var/lib/alarmreceiver
rm -f alarmreceiver.db-wal alarmreceiver.db-shm   # zuerst! sonst wird die Umstellung auf die Kopie angewendet
cp backups/vor-migration-20261007-101500-NeueMigration.db alarmreceiver.db   # anpassen
chown alarmreceiver:alarmreceiver alarmreceiver.db && chmod 600 alarmreceiver.db
systemctl start alarmreceiver
```

**Windows** (PowerShell als Administrator):

```powershell
.\deploy\windows\install.ps1 -Rollback     # vorherige Programmversion
Stop-Service AlarmReceiver                 # wartet, bis der Dienst beendet ist
cd "$env:ProgramData\AlarmReceiver"
Remove-Item alarmreceiver.db-wal, alarmreceiver.db-shm -ErrorAction SilentlyContinue   # zuerst!
if (Test-Path alarmreceiver.db-wal) { throw "alarmreceiver.db-wal noch vorhanden – Dienst wirklich gestoppt?" }
Copy-Item backups\vor-migration-20261007-101500-NeueMigration.db alarmreceiver.db -Force -ErrorAction Stop   # anpassen
Start-Service AlarmReceiver
```

Meldungen, die die neue Version seit dem Update empfangen hat, sind danach nicht mehr in der Datenbank.

## 5. Wenn gespeicherte Geheimnisse nicht lesbar sind

Erkennbar an Einträgen „Schlüssel für Objekt … kann nicht entschlüsselt werden“ im Journal bzw. Ereignisprotokoll und
an Übertragungseinrichtungen, die sich nicht mehr verbinden können. Der AlarmReceiver läuft trotzdem; betroffen sind
nur die verschlüsselt gespeicherten Werte:

- **SMTP-Passwort:** unter Administration → E-Mail-Versand neu eingeben und speichern, Test-E-Mail senden.
- **VdS 2465-S2 mit Verschlüsselung:** im Objekt unter „Übertragungswege“ den AES-Schlüssel neu eingeben (aus der
  Dokumentation der Inbetriebnahme bzw. der Parametrierung der Übertragungseinrichtung).
- **VdS-SecurIP:** Der MASTER_KEY ist nicht wiederherstellbar. Im Objekt unter „SecurIP“ eine neue
  Erstinbetriebnahme starten, einen neuen INIT_KEY erzeugen und an der Übertragungseinrichtung eingeben.
- **Zwei-Faktor-Anmeldung (2FA):** Codes aus der Authenticator-App werden nicht mehr angenommen. Anmelden mit einem
  Wiederherstellungscode oder als Administrator ohne 2FA (z. B. „admin“), dann unter Administration → Benutzer bei
  den betroffenen Benutzern „2FA zurücksetzen“. Sie richten die 2FA bei der nächsten Anmeldung neu ein (in der App
  den alten Eintrag löschen).

## 6. Prüfung nach dem Zurückspielen

1. Administration → Zustand (oder `/health`): alle Prüfungen in Ordnung, Sicherung zeigt das Datum der
   zurückgespielten Sicherung bzw. die nächste folgt automatisch.
2. Journal bzw. Ereignisprotokoll: keine Meldung „kann nicht entschlüsselt werden“ und keine Fehler zum Schlüsselring.
3. Anmeldung und Objekte vorhanden; die letzten Einträge der Meldungsliste stammen aus der Zeit der Sicherung.
4. Übertragungswege: Die Übertragungseinrichtungen verbinden sich wieder (Übersicht, Lampen der Wege). Bei
   bedarfsgesteuerten Wegen die nächste Testmeldung abwarten oder eine Testmeldung auslösen.
5. E-Mail-Versand: Test-E-Mail senden.
6. Meldungen aus der Zeit zwischen Sicherung und Ausfall fehlen. Wichtige Ereignisse ggf. aus dem Ereignisspeicher
   der Übertragungseinrichtungen bzw. Zentralen nachvollziehen.
