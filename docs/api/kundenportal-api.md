# AlarmReceiver – Kundenportal-API (v1)

Schnittstelle für das Kundenportal, über die Kunden für ihre Objekte Folgendes pflegen:

- **Ansprechpartner**: Name, Funktion, E-Mail, Rufnummer
- **Benachrichtigungen** je Ereignis: bei Auslösung, bei Rücksetzung, Alarme sammeln
- **Pausen** von Ansprechpartnern, optional mit Enddatum
- **Wochenplan** (Zeitfenster für Scharf/Unscharf) je Sicherungsbereich
- **Ausnahmen** (Kalenderänderungen) je Sicherungsbereich

Andere Einstellungen sind über die API weder lesbar noch änderbar, zum Beispiel Linien, Übertragungswege, Schlüssel oder Benutzer.

Die Maschinenbeschreibung (OpenAPI 3.1) steht unter `GET /api/v1/openapi.json`. Für den Abruf ist ebenfalls ein API-Schlüssel nötig.

---

## 1. Zugang

### 1.1 API-Zugang anlegen (Betreiber)

Ein Administrator legt den Zugang im AlarmReceiver unter **API** an (`/admin/api`):

- **Name**, zum Beispiel „Kundenportal“. Der Name erscheint im Protokoll und als Ersteller von Ausnahmen („API: Kundenportal“).
- **Objekte**: entweder ausgewählte Objekte oder *alle Objekte*, dann auch künftig angelegte.
- **Gültig bis**: optional. Danach wird der Schlüssel abgelehnt.
- **aktiv**: Ein gesperrter Zugang wird sofort abgelehnt.

Beim Anlegen wird der **API-Schlüssel genau einmal angezeigt**. Er hat die Form `ar_` gefolgt von 43 Zeichen. Gespeichert wird nur ein Hash; ein verlorener Schlüssel lässt sich also nicht wieder anzeigen. Mit „Neuen Schlüssel erzeugen“ entsteht ein neuer Schlüssel, und der alte ist **sofort** ungültig.

Der Zugang darf nur die oben genannten Daten der freigegebenen Objekte lesen und ändern. Objekte, die nicht freigegeben sind, verhalten sich wie nicht vorhanden (Antwort `404`).

### 1.2 Authentifizierung

Jeder Aufruf überträgt den Schlüssel im Kopf:

```http
Authorization: Bearer ar_2n4zpDl…
```

Alternativ geht `X-Api-Key: ar_…`. Ohne gültigen Schlüssel, mit gesperrtem oder abgelaufenem Schlüssel antwortet die API mit `401 Unauthorized` und `WWW-Authenticate: Bearer`.

Weitere Regeln:

- Der Schlüssel ist ein Geheimnis des **Portal-Servers**. Er gehört nicht in Browser- oder App-Code, denn das Portal ruft die API serverseitig auf.
- Die Anmeldung an der Weboberfläche (Cookie) gilt für die API nicht, und umgekehrt.
- **Nur über HTTPS betreiben.** Der Schlüssel wird bei jedem Aufruf übertragen. Siehe Abschnitt 6.

### 1.3 Begrenzung

Je IP-Adresse sind höchstens **300 Anfragen pro Minute** erlaubt. Das gilt auch für Anfragen mit ungültigem Schlüssel. Darüber hinaus antwortet die API mit `429 Too Many Requests` und `Retry-After: 60`.

---

## 2. Allgemeines

| | |
|---|---|
| Basis-URL | `https://<server>/api/v1` |
| Format | JSON (UTF-8), `Content-Type: application/json` |
| Feldnamen | camelCase |
| Datum | `YYYY-MM-DD`, zum Beispiel `2026-12-24` |
| Uhrzeit | `HH:mm` (24 h), zum Beispiel `07:30`; Ortszeit des Objekts (Deutschland) |
| Zeitpunkt | ISO 8601 in UTC, zum Beispiel `2026-10-06T19:57:00Z` |
| IDs | Objekte, Ansprechpartner und Ausnahmen haben numerische IDs. Sicherungsbereiche werden über ihre **Nummer** (1, 2, …) angesprochen. |

Unbekannte Felder im Request werden ignoriert. Es wird nichts teilweise gespeichert: Entweder ist die ganze Anfrage gültig, oder es ändert sich nichts.

### Fehler

Fehler kommen als *Problem Details* (RFC 9457):

```json
{ "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1", "title": "Ungültige Eingabe", "status": 400,
  "detail": "Bitte E-Mail-Adresse und/oder Rufnummer angeben." }
```

| Status | Bedeutung |
|---|---|
| `200` / `201` / `204` | erfolgreich (gelesen bzw. geändert / angelegt / gelöscht) |
| `400` | ungültige Eingabe oder fehlerhaftes JSON; `detail` enthält einen deutschen Klartext, der dem Kunden angezeigt werden kann |
| `401` | Schlüssel fehlt, ist ungültig, gesperrt oder abgelaufen |
| `404` | Objekt, Sicherungsbereich, Ansprechpartner oder Ausnahme existiert nicht oder ist für diesen Zugang nicht freigegeben |
| `429` | zu viele Anfragen |

---

## 3. Objekte

### `GET /sites`

Liefert die für den Zugang freigegebenen Objekte.

```json
[ { "id": 1, "name": "Demo-Lager", "siteNumber": "D-001", "enabled": true } ]
```

`enabled = false` heißt: Das Objekt ist im AlarmReceiver deaktiviert, und es wird nicht benachrichtigt. Die Daten lassen sich trotzdem pflegen.

### `GET /sites/{siteId}`

```json
{ "id": 1, "name": "Demo-Lager", "siteNumber": "D-001", "enabled": true,
  "address": "Musterstraße 1, 12345 Musterstadt",
  "areas": [ { "number": 1, "name": "Lager", "monitoringEnabled": true, "toleranceMinutes": 5 } ] }
```

`areas` sind die Sicherungsbereiche. Bei `monitoringEnabled = false` wird der Wochenplan des Bereichs gespeichert, aber nicht überwacht. Die Überwachung selbst schaltet der Betreiber ein.

### `GET /sites/{siteId}/notification-targets`

Liefert die Ereignisse, für die Benachrichtigungen eingerichtet werden können. Der Wert `key` wird in `notifications[].target` verwendet.

```json
[
  { "key": "path-primary",  "group": "system", "label": "Störung Primärweg", "lineType": null, "areaNumber": null, "collectable": false },
  { "key": "total-failure", "group": "system", "label": "Gesamtausfall (alle Wege)", "lineType": null, "areaNumber": null, "collectable": false },
  { "key": "arm-window:1",  "group": "system", "label": "Zeitfensterverletzung SB 1 Lager", "lineType": null, "areaNumber": 1, "collectable": false },
  { "key": "device",        "group": "system", "label": "Gerätemeldungen ÜE/Zentrale", "lineType": null, "areaNumber": null, "collectable": false },
  { "key": "line:1",        "group": "line",   "label": "1 – Einbruch Halle", "lineType": "burglary", "areaNumber": 1, "collectable": true },
  { "key": "line:5",        "group": "line",   "label": "5 – Sicherungsbereich 1", "lineType": "armState", "areaNumber": 1, "collectable": false }
]
```

| Key | Ereignis | „Auslösung“ / „Rücksetzung“ bedeutet |
|---|---|---|
| `path-primary`, `path-secondary` | Störung des Primär- bzw. Sekundärwegs (nur vorhandene Wege) | Ausfall / wiederhergestellt |
| `total-failure` | Ausfall aller Übertragungswege | Ausfall / Ende |
| `arm-window:{n}` | Zeitfensterverletzung im Sicherungsbereich n | Verletzung / Ende |
| `device` | Gerätemeldungen der ÜE bzw. Zentrale | Auslösung / Rücksetzung |
| `line:{n}` | Meldelinie n | Auslösung / Rücksetzung; bei `armState`-Linien: scharf / unscharf |

Mögliche Werte für `lineType`: `burglary` (Einbruch), `holdUp` (Überfall), `tamper` (Sabotage), `fire` (Brand), `water` (Wasser), `gas` (Gas), `alarm` (Alarm), `fault` (Störung), `technical` (technische Meldung), `shutdown` (Abschaltung), `general` (allgemeine Meldung), `armState` (Scharf/Unscharf).

`collectable = true` kennzeichnet Alarmlinien. Deren Auslösungen werden bei `collectAlarms` gesammelt, siehe Abschnitt 4.2.

Welche Ereignisse es gibt, legt der Betreiber fest (Linien, Wege). Die Liste kann sich ändern; das Portal sollte sie deshalb nicht dauerhaft zwischenspeichern.

---

## 4. Ansprechpartner

Je Objekt sind höchstens **10** Ansprechpartner möglich.

### 4.1 Datenformat

```json
{
  "id": 3,
  "name": "Max Mustermann",
  "function": "Hausmeister",
  "email": "max@example.org",
  "mobilePhone": "+49 170 1234567",
  "collectAlarms": true,
  "paused": false,
  "pausedUntil": null,
  "notifications": [
    { "target": "line:1",       "onActivation": true, "onRestore": true },
    { "target": "arm-window:1", "onActivation": true, "onRestore": false }
  ]
}
```

| Feld | Pflicht | Regeln |
|---|---|---|
| `name` | ja | höchstens 200 Zeichen |
| `function` | nein | höchstens 100 Zeichen |
| `email` | eines von beiden | gültige Adresse; **für Benachrichtigungen erforderlich** |
| `mobilePhone` | eines von beiden | Ziffern, Leerzeichen, `+ ( ) / -`, mindestens 5 Ziffern |
| `collectAlarms` | nein (Standard `false`) | Alarme sammeln, siehe 4.2 |
| `paused`, `pausedUntil` | nein | siehe 4.3 |
| `notifications` | nein | Liste je Ereignis (`target` aus `notification-targets`, jedes nur einmal) |

Über die API werden ausschließlich **E-Mail**-Benachrichtigungen verwaltet. SMS-Benachrichtigungen richtet der Betreiber in der Oberfläche ein; sie werden über die API weder gelesen noch geändert. Ein Ansprechpartner nur mit Rufnummer kann gespeichert werden, darf dann aber keine (E-Mail-)Benachrichtigungen haben.

Ereignisse ohne `onActivation` und ohne `onRestore` werden nicht gespeichert und fehlen in der Antwort.

Eine Verzögerung je Ereignis stellt der Betreiber ein. Sie gilt für alle Ansprechpartner des Objekts und wird über die API weder gelesen noch geändert.

### 4.2 Alarme sammeln (`collectAlarms`)

Ist das Feld gesetzt, verschickt der AlarmReceiver Auslösungen von Alarmlinien (`collectable = true`) nicht einzeln, sondern gesammelt:

- Nach der ersten Auslösung wird **90 s** gewartet. Jede weitere Alarmmeldung verlängert die Wartezeit um **15 s**, höchstens bis **240 s** nach der ersten.
- Die Nachricht beginnt mit einer Zusammenfassung je Linientext mit Anzahl. Danach folgt die Liste aller Meldungen mit Eingangszeit, Linientext und übertragenem Text.
- Wird die Höchstdauer erreicht, steht in der Nachricht ein Hinweis, dass weitere Meldungen vorhanden sein können.
- Rücksetzungen gesammelter Linien werden bis zum Versand der Sammelnachricht zurückgehalten.
- Ansprechpartner ohne `collectAlarms` werden unverändert sofort benachrichtigt.

### 4.3 Pause

Ein pausierter Ansprechpartner erhält keine Benachrichtigungen; seine Einstellungen bleiben erhalten.

- `pausedUntil` ist der **letzte Tag** der Pause. Danach endet sie automatisch.
- `null` bedeutet: pausiert bis zur Aufhebung.
- `paused` in der Antwort gibt den **aktuellen** Zustand wieder. Nach Ablauf von `pausedUntil` steht dort also `false`.

### 4.4 Endpunkte

| Methode | Pfad | Body | Antwort |
|---|---|---|---|
| `GET` | `/sites/{siteId}/contacts` | – | `200` Liste |
| `GET` | `/sites/{siteId}/contacts/{contactId}` | – | `200` Ansprechpartner |
| `POST` | `/sites/{siteId}/contacts` | Ansprechpartner ohne `id` | `201` + `Location`, angelegter Ansprechpartner |
| `PUT` | `/sites/{siteId}/contacts/{contactId}` | Ansprechpartner ohne `id` | `200` geänderter Ansprechpartner |
| `DELETE` | `/sites/{siteId}/contacts/{contactId}` | – | `204` |
| `PUT` | `/sites/{siteId}/contacts/{contactId}/pause` | `{ "until": "2026-12-31" }` oder `{}` | `200` Ansprechpartner |
| `DELETE` | `/sites/{siteId}/contacts/{contactId}/pause` | – | `200` Ansprechpartner |

Zu `PUT /contacts/{id}`:

- Die Stammdaten werden **vollständig** ersetzt. Felder, die fehlen, werden geleert bzw. auf `false` gesetzt.
- `notifications` weggelassen oder `null`: Die Benachrichtigungen bleiben unverändert. Das eignet sich für reine Adressänderungen.
- `notifications: []`: Alle Benachrichtigungen des Ansprechpartners werden entfernt.

**Beispiel: anlegen**

```bash
curl -X POST https://<server>/api/v1/sites/1/contacts \
  -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
  -d '{"name":"Max Mustermann","email":"max@example.org","mobilePhone":"+49 170 1234567","collectAlarms":true,
       "notifications":[{"target":"line:1","onActivation":true,"onRestore":true}]}'
```

**Beispiel: Urlaub bis Jahresende**

```bash
curl -X PUT https://<server>/api/v1/sites/1/contacts/3/pause \
  -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" -d '{"until":"2026-12-31"}'
```

---

## 5. Zeitfenster und Ausnahmen

Für jeden Sicherungsbereich gibt es einen **Wochenplan** mit einer Regel je Wochentag und optional einer Regel für Feiertage. **Ausnahmen** (Kalenderänderungen) überschreiben den Plan für einen Tag oder einen Zeitraum.

Welche Regel gilt, wird in dieser Reihenfolge entschieden:

1. Ausnahme; bei mehreren gilt die kürzeste, bei gleicher Länge die zuletzt angelegte.
2. Feiertag (gesetzlich nach Bundesland des Objekts oder vom Betreiber eingetragen), sofern eine Feiertagsregel besteht.
3. Wochentag.

### 5.1 Tagesregel

```json
{ "mode": "window", "disarmFrom": "07:00", "armBy": "18:00", "mustDisarmFrom": "09:00", "mustDisarmUntil": "17:00" }
```

| `mode` | Bedeutung |
|---|---|
| `window` | Zeitfenster. **Unscharf zulässig** von `disarmFrom` bis `armBy`; außerhalb muss scharf sein. Optional **muss unscharf** von `mustDisarmFrom` bis `mustDisarmUntil`, zum Beispiel während der Öffnungszeit. Mindestens eines der beiden Paare ist anzugeben. |
| `closed` | ganztägig geschlossen: Das Objekt muss den ganzen Tag scharf sein |
| `unmonitored` | keine Überwachung |

Regeln für die Zeiten:

- Jedes Paar besteht aus Beginn und Ende; das Ende liegt nach dem Beginn (keine Fenster über Mitternacht).
- „Muss unscharf“ muss innerhalb von „unscharf zulässig“ liegen, wenn beides angegeben ist.
- Bei `closed` und `unmonitored` werden Zeiten ignoriert und nicht zurückgegeben.
- Verstöße meldet der AlarmReceiver als Zeitfensterverletzung, nach Ablauf der Toleranz des Bereichs (`toleranceMinutes`).

### 5.2 Wochenplan

| Methode | Pfad | Body | Antwort |
|---|---|---|---|
| `GET` | `/sites/{siteId}/areas/{areaNumber}/schedule` | – | `200` Wochenplan |
| `PUT` | `/sites/{siteId}/areas/{areaNumber}/schedule` | Wochenplan | `200` gespeicherter Wochenplan |

```json
{
  "weekdays": {
    "monday":    { "mode": "window", "disarmFrom": "06:00", "armBy": "20:00" },
    "tuesday":   { "mode": "window", "disarmFrom": "06:00", "armBy": "20:00" },
    "wednesday": { "mode": "window", "disarmFrom": "06:00", "armBy": "20:00" },
    "thursday":  { "mode": "window", "disarmFrom": "06:00", "armBy": "20:00" },
    "friday":    { "mode": "window", "disarmFrom": "06:00", "armBy": "16:00" },
    "saturday":  { "mode": "closed" },
    "sunday":    { "mode": "closed" }
  },
  "holiday": { "mode": "closed" }
}
```

`PUT` ersetzt den kompletten Plan: **Alle sieben Wochentage** sind anzugeben. `holiday: null` bedeutet, dass an Feiertagen die Regel des Wochentags gilt. In der `GET`-Antwort stehen nicht gesetzte Felder als `null`.

### 5.3 Ausnahmen

| Methode | Pfad | Body | Antwort |
|---|---|---|---|
| `GET` | `/sites/{siteId}/areas/{areaNumber}/overrides` | – | `200` aktuelle und künftige Ausnahmen; `?includePast=true` liefert auch abgelaufene |
| `POST` | `/sites/{siteId}/areas/{areaNumber}/overrides` | Ausnahme | `201` + `Location`, angelegte Ausnahme |
| `DELETE` | `/sites/{siteId}/areas/{areaNumber}/overrides/{overrideId}` | – | `204` |

Request:

```json
{ "startDate": "2026-12-24", "endDate": "2026-12-26", "mode": "closed", "comment": "Betriebsferien" }
```

- `endDate` weggelassen bedeutet: nur der Tag `startDate`.
- Ein Zeitraum umfasst höchstens ein Jahr und darf nicht vollständig in der Vergangenheit liegen.
- Für die Tagesregel gelten dieselben Felder wie in 5.1.
- `comment` hat höchstens 500 Zeichen.

Antwort:

```json
{ "id": 5, "startDate": "2026-12-24", "endDate": "2026-12-26", "mode": "closed",
  "disarmFrom": null, "armBy": null, "mustDisarmFrom": null, "mustDisarmUntil": null,
  "comment": "Betriebsferien", "createdBy": "API: Kundenportal", "createdUtc": "2026-10-06T19:57:00Z" }
```

Ausnahmen lassen sich nicht ändern, sondern nur löschen und neu anlegen. Die Liste enthält auch Ausnahmen, die der Betreiber in der Oberfläche eingetragen hat (`createdBy` = Benutzername); auch diese kann das Portal löschen.

---

## 6. Betrieb (Betreiber)

- **HTTPS**: Den AlarmReceiver entweder hinter einem Reverse Proxy mit TLS betreiben, der nur `/api/v1` nach außen freigibt, oder in `appsettings.json` unter `Kestrel:Endpoints` einen HTTPS-Endpunkt mit Zertifikat eintragen. Die Weboberfläche sollte nicht öffentlich erreichbar sein.
- **Reverse Proxy**: Die Begrenzung (1.3) zählt je IP-Adresse. Hinter einem Proxy sieht der AlarmReceiver alle Anfragen von der Adresse des Proxys; die Begrenzung gilt dann gemeinsam für alle Aufrufer.
- **Protokoll**: Jede Änderung über die API wird mit dem Namen des Zugangs protokolliert (Windows-Ereignisprotokoll bzw. Konsole). Abgelehnte Schlüssel werden mit der IP-Adresse als Warnung protokolliert.
- **Letzte Nutzung**: Zeitpunkt und IP-Adresse der letzten Nutzung stehen je Zugang unter **API**.

## 7. Änderungen

| Version | Datum | Änderung |
|---|---|---|
| v1 | 2026-10-06 | erste Fassung |
