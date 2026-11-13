# AlarmReceiver – App-API (v1)

Schnittstelle für die AlarmReceiver-App. Sie bietet **nur lesenden** Einblick in:

- **Übersicht**: Ansichten mit dem Zustand der Objekte (Wege, Linien, Gesamtzustand)
- **Meldungen**: Meldungsliste mit Filtern, seitenweise
- **Objekte**: Zustand, Sicherungsbereiche, Übertragungsprotokoll

Die App kann nichts ändern, unabhängig von der Rolle des Benutzers – einzige Ausnahme sind die eigenen
Push-Einstellungen des Geräts (Abschnitt 4). Kontaktdaten, Benachrichtigungen, Schlüssel und Einstellungen sind über die
App-API nicht lesbar.

Die Datenstrukturen stehen in `src/AlarmReceiver.AppContracts` (gemeinsam genutzt von Dienst und App). JSON mit
`camelCase`; Aufzählungen als Text (`"Alarm"`, `"Primary"` …); Zeitpunkte in UTC (`…Z`).

---

## 1. Betrieb

### 1.1 Einschalten (Administrator)

Unter **Administration → App** (`/admin/app`):

- **App-Funktion eingeschaltet** – insgesamt. Aus: Der eigene Port wird nach dem nächsten Neustart nicht mehr geöffnet;
  bestehende Verbindungen werden sofort abgewiesen.
- **HTTPS-Port der App-API** (Standard 5444). Auf diesem Port ist **nur** `/app/v1` erreichbar; die Weboberfläche und die
  Kundenportal-API nicht. Umgekehrt ist `/app/v1` auf den Ports der Weboberfläche nicht erreichbar. Ports der Weboberfläche
  und Empfangsports werden abgelehnt. Ist der Port beim Start belegt, bleibt nur die App-Funktion aus (Fehler im Log).
- **Öffentliche URL** – so erreicht die App den Dienst, z. B. `https://alarm.example.org:8443` (Reverse Proxy) oder
  `https://alarmreceiver.firma.local:5444` (direkt). Steht im QR-Code.
- **Reverse Proxys** – IP-Adressen, von denen `X-Forwarded-For`/`-Proto` übernommen werden (Protokoll, Ratenbegrenzung).
  Ohne Eintrag wird `X-Forwarded-For` ignoriert.
- **Zertifikat in der App anheften** – nur bei Direktzugriff ohne Proxy: Der QR-Code enthält den Fingerabdruck des
  selbstsignierten Dienstzertifikats, die App akzeptiert dann nur dieses. Mit Reverse Proxy ausgeschaltet lassen; die App
  prüft dann das (öffentlich gültige) Zertifikat des Proxys normal.

Port, Ein/Aus und Reverse Proxys werden nach einem **Neustart des Dienstes** wirksam. Unter systemd bietet die Seite dafür
einen Knopf; sonst `systemctl restart alarmreceiver` bzw. Dienste → AlarmReceiver.

Je Benutzer: **Administration → Benutzer → „App erlaubt“** (Standard: ja). Ohne Freigabe bzw. bei deaktiviertem
Benutzer werden seine Geräte sofort abgewiesen.

### 1.2 Reverse Proxy

Der Proxy leitet `/app/v1/` unverändert an den App-Port weiter (HTTPS, selbstsigniertes Zertifikat des Dienstes). Beispiel
nginx:

```nginx
server {
    listen 8443 ssl;
    server_name alarm.example.org;
    ssl_certificate     /etc/letsencrypt/live/alarm.example.org/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/alarm.example.org/privkey.pem;

    location /app/v1/ {
        proxy_pass https://10.0.0.5:5444;          # AlarmReceiver, App-Port
        proxy_ssl_verify off;                      # selbstsigniertes Dienstzertifikat (oder proxy_ssl_trusted_certificate)
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
    location / { return 404; }
}
```

In AlarmReceiver dann die Adresse des Proxys unter „Reverse Proxys“ eintragen (läuft er auf demselben Server: `127.0.0.1`).

### 1.3 Gerät verbinden (Benutzer)

Unter **Mein Konto → App → „App verbinden …“** erscheint ein QR-Code. Er ist **10 Minuten** gültig, nur **einmal**
verwendbar und wird ungültig, sobald ein neuer angezeigt oder die Anzeige geschlossen wird. Höchstens **3 Geräte** je
Benutzer. Unter „Mein Konto“ (eigene) und unter Administration → App (alle) lassen sich Geräte entfernen. Ein Gerät, das
**180 Tage** nicht genutzt wurde, wird automatisch gelöscht; danach ist eine neue Verbindung nötig. Alles wird protokolliert.

---

## 2. Kopplung

### 2.1 QR-Code

```
alarmreceiver://pair?url=<Basis-URL>&code=<Einmalcode>[&pin=<Pin>]
```

- `url`: öffentliche Basis-URL ohne `/app/v1` (immer `https`)
- `code`: Einmalcode (Base64url)
- `pin`: optional, Base64 von SHA-256 über den öffentlichen Schlüssel (SubjectPublicKeyInfo) des Dienstzertifikats.
  Ist er gesetzt, akzeptiert die App ausschließlich ein Zertifikat mit diesem Schlüssel (auch selbstsigniert).

`AppPairingLink.TryParse` liest den Inhalt; Fremdcodes ergeben `null`.

### 2.2 `POST /app/v1/pair` (ohne Anmeldung)

```json
{ "code": "…", "deviceName": "T Phone 3 (Max)", "platform": "Android 15", "appVersion": "1.0.0" }
```

Antwort `200`:

```json
{
  "token": "ara_…",
  "session": { "instanceId": "9c4b…", "serverName": "Leitstelle", "userName": "mmuster", "displayName": "Max Muster",
               "deviceId": 4, "deviceName": "T Phone 3 (Max)", "serverTimeUtc": "2026-10-09T18:41:06Z" }
}
```

Der Geräteschlüssel wird **nur hier** übertragen; die App speichert ihn im geschützten Schlüsselspeicher des Geräts.
`instanceId` kennzeichnet die Installation (doppelte Verbindungen erkennen). Fehler (Problem Details):
`400` Code ungültig/abgelaufen/verbraucht, `403` nicht freigegeben, `409` bereits 3 Geräte, `429` zu viele Versuche
(10 je Minute und IP-Adresse).

---

## 3. Abfragen

Alle mit `Authorization: Bearer ara_…`. Ungültige, entfernte oder gesperrte Geräte erhalten `401` – die App sollte die
Verbindung dann als getrennt anzeigen und eine neue Kopplung anbieten. Begrenzung: 300 Anfragen je Minute und IP-Adresse
(`429` mit `Retry-After`).

| Aufruf | Antwort |
| --- | --- |
| `GET /me` | `AppSession` |
| `DELETE /me` | `204`; trennt dieses Gerät (z. B. beim Löschen der Verbindung in der App) |
| `GET /logo` | Logo (PNG/JPEG/SVG) aus Administration → Darstellung |
| `GET /dashboards` | `AppDashboardSummary[]` in der eingestellten Reihenfolge |
| `GET /dashboards/{id}` | `AppDashboard`: Objekte in der eingestellten Reihenfolge; `pinAbnormalSites` = Objekte mit Alarm/Störung oben absetzen (wie in der Weboberfläche) |
| `GET /sites` | `AppSiteStatus[]`, nach Name |
| `GET /sites/{id}` | `AppSiteDetail` |
| `GET /events` | `AppEventPage` |

`GET /events` – Parameter (alle optional):

| Parameter | Bedeutung |
| --- | --- |
| `siteId` | nur dieses Objekt |
| `category` | `All`, `Critical`, `Lines`, `ArmState`, `Paths`, `System`, `AtypicalArm`, `AtypicalDisarm` |
| `from`, `to` | Datum `yyyy-MM-dd` (Ortszeit des Dienstes, `to` einschließlich) |
| `text` | Suche in Objekt, Linientext, übertragenem Text, Details |
| `includeTests` | Testmeldungen einschließen (Standard `false`) |
| `take` | Anzahl, 1–200 (Standard 50) |
| `before` | Fortsetzung: `nextBefore` der vorherigen Seite |

Zustände: `severity` `Normal` (grün/neutral), `Fault` (gelb), `Alarm` und `ArmViolation` (rot). Linien: `state` `Idle`,
`Active`, `Armed`, `Disarmed`; `known = false`, solange noch keine Meldung zur Linie empfangen wurde; `unacknowledged`:
Auslösung bzw. Zeitfensterverletzung noch nicht quittiert. Objekte: `acknowledged = true`, wenn alles quittiert und
kein Weg gestört ist – das Objekt behält seine Farbe, gehört aber nicht in den Bereich „Alarm / Störung“. Meldungen: `style`
entspricht der Zeilenfarbe der Meldungsliste (`Critical`, `Fault`, `Restore`, `Info`, `Warning`, `Normal`).

Die App fragt den Stand regelmäßig ab (z. B. alle 10–30 s, solange sie im Vordergrund ist). Im Hintergrund erhält sie
Alarme als Push-Benachrichtigung (Abschnitt 4).

---

## 4. Push-Benachrichtigungen

Einrichtung (Firebase-Projekt, Dienstkonto, `google-services.json`): [`docs/push.md`](../push.md). Gepusht werden nur „rote“
Meldungen beim Auslösen, je Gerät nach den gewählten Meldungsarten (`AppPushType`: `Burglary`, `HoldUp`, `Tamper`,
`Fire`, `Water`, `Gas`, `Alarm`, `TotalFailure`, `ArmWindow`; Voreinstellung `HoldUp`, `Burglary`, `Tamper`).

| Aufruf | Antwort |
| --- | --- |
| `GET /push` | `AppPushStatus`: `serverReady` (Dienstkonto hinterlegt), `projectId` (Firebase-Projekt des Dienstes), `registered`, `types`, `problem` (letzter dauerhafter Zustellfehler), `firebase` (`projectId`, `applicationId`, `apiKey`, `senderId` aus der hinterlegten `google-services.json`, sonst `null`; damit startet die App Firebase, wenn Push eingeschaltet wird) |
| `PUT /push` | Body `AppPushRegistration`; registriert bzw. ändert Token und Meldungsarten. `200` mit `AppPushStatus`, `409` mit Klartext (nicht eingerichtet, anderes Firebase-Projekt, ungültige Angaben) |
| `DELETE /push` | `204`; Push für dieses Gerät aus |
| `POST /push/test` | `202`; Testbenachrichtigung an dieses Gerät, `409` wenn nicht registriert |

```json
PUT /app/v1/push
{ "provider": "fcm", "projectId": "alarmreceiver-push", "token": "<FCM-Registrierungstoken>",
  "key": "<32 Byte, Base64>", "handle": "<16–64 Zeichen a–z, 0–9>", "types": ["HoldUp", "Burglary", "Tamper"] }
```

Die App erzeugt `key` und `handle` je Verbindung selbst und registriert bei jedem Start sowie nach einem neuen Token
erneut (gleicher Schlüssel). Der Dienst speichert den Schlüssel geschützt.

**Nachricht:** eine FCM-Datennachricht (Priorität hoch, Lebensdauer 1 Stunde) mit den Feldern `v` = `"1"`, `h` = Handle,
`n` = Nonce (12 Byte, Base64) und `d` = Chiffrat mit 16 Byte Tag (Base64), AES-256-GCM mit dem Geräteschlüssel, der Handle
(UTF-8) als zusätzlich authentisierte Daten (`AppPushCrypto` in den Contracts). Klartext ist `AppPushMessage` als JSON:

```json
{ "eventId": 4711, "timeUtc": "2026-11-11T20:15:03Z", "type": "Burglary", "title": "Einbruch – Lager Nord",
  "text": "Linie 3 Halle hinten · SB 1 Lager · 11.11.2026 21:15:03", "siteId": 12, "serverName": "Leitstelle", "test": false }
```

`eventId` ist die Meldung in `GET /events` (0 bei einer Testbenachrichtigung). Meldet Firebase das Token als nicht mehr
registriert oder zu einem anderen Projekt gehörig, meldet der Dienst das Gerät für Push ab und nennt den Grund in `problem`.
