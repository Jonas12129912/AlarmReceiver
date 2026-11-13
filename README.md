# AlarmReceiver

Modularer Empfangsdienst für Meldungen von Alarmübertragungseinrichtungen (AÜE) mit Weboberfläche.
.NET 10, ASP.NET Core / Blazor Server, EF Core mit SQLite, lauffähig als Windows-Dienst oder systemd-Dienst unter Linux (Debian 13).

## Aufbau

| Projekt | Inhalt |
|---|---|
| `src/AlarmReceiver.Core` | Kerndienst: Datenmodell, Meldungsverarbeitung (`AlarmProcessor`), Wegeüberwachung (`PathSupervisor`), Zeitfensterüberwachung (`ArmWindowMonitor`), Feiertage, E-Mail-Versand, Modulverwaltung (`ModuleManager`), Modulschnittstelle (`Modules/Contracts.cs`) |
| `src/AlarmReceiver.AppContracts` | Datenformat der App-API (`/app/v1`), gemeinsam für Dienst und App |
| `src/AlarmReceiver.Modules.Vds2465` | Empfangsmodule VdS 2465-S2 (TCP/IP) und VdS-SecurIP (`SecurIp/`), inkl. ÜE-Simulatoren (`Simulation/`) |
| `AlarmReceiver` | Host: Windows-/systemd-Dienst, Weboberfläche, Anmeldung/Rollen |
| `tests/AlarmReceiver.Tests` | Unit- und Integrationstests (Protokoll, Zeitpläne, Überwachung, Ende-zu-Ende) |
| `tools/AlarmReceiver.Simulator` | Konsolen-AÜE zum Testen |

Weitere Empfangsmodule implementieren `IReceiverModule` und sprechen ausschließlich über `IAlarmCore` mit dem Kerndienst
(Meldungen übergeben, Verbindungsauf-/-abbau und Ausfälle melden). Registrierung im Host wie `AddVds2465Module`.

Der Kerndienst verarbeitet alle Meldungen und Überwachungsaufgaben strikt nacheinander in einer Warteschlange.
Ein Modul quittiert eine Meldung gegenüber der AÜE erst, nachdem sie gespeichert ist; schlägt die Speicherung fehl,
wird negativ quittiert und die AÜE wiederholt.

## VdS 2465-S2

Umgesetzt nach VdS 2465:1999-03, Ergänzungen S1:2001-05 und S2:2006-06 (Abschnittsangaben im Code).

- Empfangsports je Weg (Standard: 4100 = Primärweg, 4101 = Sekundärweg), unter „Empfang“ änderbar.
- Unverschlüsselt (Schlüsselnummer 0, SL = 13 + L ohne Füllbytes) oder AES-128-CBC (Schlüsselnummer + 32-stelliger
  Hex-Schlüssel je Weg, konstante Satzlänge mit zufälligen Füllbytes). Die Kodierung ist gegen eine eigene,
  unabhängig berechnete Telegrammfolge bytegenau getestet (`S2VectorTests`).
- Ablauf (S2 9.5): AE sendet SYNC-Request (IK 01) → ÜE antwortet mit SYNC-Response (IK 02) → Request/Response (IK 03)
  bzw. Daten (IK 04), die AE ist immer Master. Unbekannte IK → IK 05, unbekannte PK → IK 06.
- Fehlerbehandlung (S2 9.4.1): nach t2 unveränderte Wiederholung, nach n1 Wiederholungen Abbau; ungültige Zähler werden
  verworfen, Zähler außerhalb des Bereichs oder Prüfsummenfehler führen zum Abbau. Unbekannte Schlüsselnummer wird
  mit unverschlüsseltem Request/Response und K = FFFF beantwortet (S2 6.3.1).
- Stehende Verbindung: Abfrage im Abstand t1 (Poll-Intervall je Weg); Ausfall nach Überschreiten der Überwachungszeit.
- Bedarfsgesteuerte Verbindung: Überwachung über das Testmeldungsintervall; Satztyp FF wird mit FF bestätigt.
- Quittungen: 02 → 03 (Echo), 40 → 41 (+ Uhrzeit 50), Abfrage 10/55 → unterstützte Satztypen, unbekannter Satztyp →
  11 FF. Nicht identifizierte ÜE erhalten eine Negativquittung (11/03) und eine Abfrage der Identnummer.
- Zuordnung: verschlüsselt über die Schlüsselnummer, sonst über die Identnummer (Satz 56). Schlüsselnummern sind
  objektbezogen und dürfen mehrfach vergeben werden; nutzen mehrere Objekte dieselbe Nummer, gilt der Schlüssel, mit
  dem die SYNC-Response fehlerfrei entschlüsselt (Prüfsumme, RC = TC + 1). Gleiche Nummer mit gleichem Schlüssel wird
  abgelehnt.
  **Liniennummer = Adresse (Meldergruppe)** zuzüglich Adress-Offset (höherwertiges Halbbyte der Adresserweiterung).
  Störungen (Adresserweiterung 10H), Schaltausgänge und Meldungen der gesamten Zentrale (Adresse 0) werden als
  Gerätemeldung gespeichert, nicht als Linie. Meldungsart Bit 7 = Rücksetzung; 61/E1 bzw. 62/E2 = scharf/unscharf.

**Zeiten und Überwachung** (VdS 2471 A.13.7, VdS 2311:2025-06 Tab. 6-16/6-17, DIN EN 50136-1):

| Wert | Vorgabe | Umsetzung |
|---|---|---|
| Abfragezyklus t1 | ≤ 8 s | Poll-Intervall je Weg, max. 8 s, Standard 8 s |
| Antwortüberwachung t2 | < t1 | `ResponseTimeoutSeconds`, automatisch < t1 |
| Funktionsüberwachung t3 | 20 s | Überwachungszeit je Weg, Standard 20 s (max. 180 s = SP4) |
| Wiederholungen n1 | 3 | `Retries` |
| Routinemeldung stehend / bedarfsgesteuert | 25 h / 5 h | Testintervall je Weg |
| DP4 Zweitweg bei Ausfall des Erstwegs | 90 s | „Testmeldungsintervall bei Ausfall des Primärwegs“ (S2); SecurIP: Zweitweg mit Poll/Überwachungszeit des Erstwegs |
| Verfügbarkeit | ≥ 97 % | Auswertung 7/30 Tage je Weg im Objektstatus |

Jede quittierte Meldung gilt als Lebenszeichen (VdS 2471 4.3). Abweichungen von den Vorgaben werden in der
Wege-Konfiguration als Hinweis angezeigt, aber nicht gesperrt.

Geräteverhalten (Herstellerunterlagen TAS, Honeywell, Telenot): Die AE gibt das Abfrageintervall vor; eigene Anfragen der
ÜE zwischen zwei Abfragezyklen werden sofort beantwortet; bedarfsgesteuerte Verbindungen gibt die AE nach der
Übertragung mit Satztyp FF frei. Blockstatus (24H/26H) und Status (20H) gleichen Linienzustände ab und erzeugen nur bei
Änderungen ein Ereignis. Die Belegung der Meldungssätze (Adresse, Meldungsart) ist herstellerseitig parametrierbar und
je Gerät mit Testmeldungen zu prüfen.

Schlüssel werden manuell vergeben (Schlüsselnummer + AES-Schlüssel je Weg); „Schlüssel erzeugen“ liefert einen
zufälligen AES-128-Schlüssel zum Eintragen in die ÜE, offensichtlich schwache Schlüssel werden abgelehnt. Die
Schlüsselvergabe über Satztyp 63H setzt einen sicheren Zweitweg voraus, der nicht mehr verfügbar ist.

## VdS-SecurIP

Umgesetzt nach VdS 2465-2 (Protokoll) und VdS 2465-3 (Satztypen). Das Protokoll wird **je Objekt** in den Stammdaten
gewählt; SecurIP-Objekte werden über ihren 6-Byte-Identifikator zugeordnet (Reiter „SecurIP“), eine Identnummer ist
optional. Empfangsports Standard: 4200 = Primärweg, 4201 = Sekundärweg.

- Verbindungsaufbau: Sync Request (IK 01H, unverschlüsselt, mit Prä-IV) → Sync Response (IK 02H) → zufällige
  Verzögerung 2–4 s → SESSION_KEY_SEND/CONFIRM (IK 08H) → Uhrzeitsynchronisation (Satz 50H, Antwort 50H/57H/58H/61H)
  → Polling mit Mitteilung der Überwachungszeit (IK 03H) → Meldungserlaubnis.
- Verschlüsselung immer AES-CBC, über alle Telegramme einer Verbindung verkettet; IV = AES(Prä-IV) mit MASTER_KEY bzw.
  INIT_KEY. Konstante Telegrammlänge der AE (`BlockLength`), mindestens 8 zufällige Füllbytes.
- Erstinbetriebnahme: INIT_KEY im Reiter „SecurIP“ erzeugen (wird einmalig angezeigt, manuell an der ÜE eingeben) oder
  von der ÜE übernehmen (64 Hex-Zeichen + 4 Zeichen RFC 1071-Prüfsumme). Bei der ersten Anmeldung überträgt die AE einen
  zufälligen MASTER_KEY, speichert ihn geschützt und löscht den INIT_KEY.
- SESSION_KEY-Wechsel spätestens nach 7 Tagen bzw. 65 536 Telegrammpaaren, Uhrzeitsynchronisation alle 24 h.
- Meldungen (02H) werden sofort mit 03H quittiert (00H positiv, 03H negativ wenn nicht gespeichert); danach 3–10
  zusätzliche Pollingzyklen. Service Request (IK 07H) der ÜE wird beantwortet, gekreuzte Service Requests verworfen.
- Testmeldung = 02H mit GMA 0, Adresse 0, Adresserweiterung 10H, Meldungsart 02H. Status 20H und Blockstatus 26H
  gleichen Linienzustände ab. Bedarfsgesteuerte Verbindungen werden mit Satztyp FF beendet (AE frühestens nach
  10 Pollingzyklen).
- Unbekannter Identifikator: verzögerter unverschlüsselter Sync Request mit Identifikator FFFFFFFFFFFFH, dann Abbau.
- Mit Telenot comXline (PK03H) am 03.10.2026 verifiziert: Schlüsselbytes in Übertragungsreihenfolge, IV aus dem
  Prä-IV, CBC-Verkettung **je Richtung** (jede Seite setzt ihre eigene Kette fort), Erstinbetriebnahme, SESSION_KEY
  AES-128, stehende Verbindung, Meldungen. Die INIT_KEY-Prüfsumme (RFC 1071) wird wie in compasX mit dem
  niederwertigen Byte zuerst angezeigt.

## Diagnose-Mitschnitt

Unter „Empfang“ lässt sich ein zeitlich begrenzter Mitschnitt aller Telegramme einschalten (`traces/` im
Datenverzeichnis, Download und Anzeige der letzten Zeilen auf derselben Seite). Er enthält die Telegramme im Klartext
nach dem Entschlüsseln mit Auswertung der Sätze, aber keine Schlüssel. Schlägt die Entschlüsselung fehl, prüft der
Empfänger naheliegende Abweichungen (Schlüssel in umgekehrter Bytereihenfolge, andere IV-Bildung) und nennt das
Ergebnis in der Fehlermeldung. Testplan für reale Geräte: `docs/tests/telenot-comxline.md`.

## Eventcodetabelle (VdS 2465-5)

Optional. Unter „Eventcodes“ (Administrator) wird die vom VdS-Verlag veröffentlichte Datei
„VdS 2465-5 Eventcodetabelle.csv“ (oder das ZIP-Archiv, in dem sie veröffentlicht wird) unverändert hochgeladen; sie wird geprüft und kompakt als `eventcodes.json` im
Datenverzeichnis abgelegt (die Datei selbst ist nicht Teil des Repositorys). Damit erscheinen zu jeder übertragenen
Meldungsart (VdS 2465 Teil 1, beide Module) Klartext, Zustand und Kategorie in Meldungsliste, E-Mail und Export (CSV/XLSX/PDF);
die Meldungsart wird je Ereignis gespeichert, sodass auch ältere Meldungen nach dem Einlesen Klartexte zeigen.
Im Reiter „Meldelinien“ werden gemeldete, aber nicht angelegte Linien mit Typ- und Textvorschlag angeboten
(Brand → Brand, Überfall bzw. Einbruch, Sabotage bzw. Störung, Wasser/Gas/Technik, Gerät → Störung,
Sicherungs-/Internbereich → Scharf/Unscharf bzw. Abschaltung, Medizin → Alarm, sonst allgemeine Meldung). Teil 5 ändert das Übertragungsprotokoll nicht.

## Meldungsliste

Filter nach Objekt, Zeitraum, Art, Text und Testmeldungen, „Filter löschen“ setzt alles zurück; „Exportieren“ bietet die
gefilterte Liste als CSV, XLSX (bis 100.000
Meldungen, mit Autofilter und Blatt „Filter“), PDF (A4 quer, bis 5.000 Meldungen; Schrift Liberation Sans ist eingebettet, Lizenz in `AlarmReceiver/Ui/Fonts`)
oder JSON (bis 100.000 Meldungen, alle Felder, Zeitpunkte ISO 8601 mit Zeitzone, mit Filter und Anzahl) an.

Unter „Art“ zeigen zwei Filter atypische Schaltfolgen je Objekt und Scharf/Unscharf-Linie (Empfangszeit; wiederholte
Meldungen desselben Zustands zählen nicht als Wechsel):

| Filter | Folge |
|---|---|
| atypische Scharfschaltung | scharf → nach mehr als 1 und weniger als 60 min unscharf → nach weniger als 30 min erneut scharf |
| atypische Unscharfschaltung | unscharf → nach mehr als 1 und weniger als 60 min scharf → nach weniger als 60 min erneut unscharf |

Angezeigt werden die drei Meldungen jeder Folge; Folgen über die Grenze des Zeitraums werden mit erkannt.

## Einsatzzweck

AlarmReceiver dient als **Zweitinformationsquelle**. Die primäre Aufschaltung erfolgt weiterhin auf eine nach
DIN EN 50518 zertifizierte, VdS-anerkannte Alarmempfangsstelle. Für Neuanlagen nach VdS 2311:2025-06 ist dort
VdS-SecurIP (VdS 2465 Teile 2–5) vorgeschrieben.

VdS ist eine eingetragene Marke der VdS Schadenverhütung GmbH. Die Nennung der VdS-Richtlinien und -Protokolle
beschreibt lediglich die Kompatibilität; AlarmReceiver ist weder von VdS zertifiziert oder anerkannt noch mit
VdS verbunden. Die Richtlinien selbst sind nicht Bestandteil dieses Projekts und beim VdS-Verlag zu beziehen.

## Rollen

- **Administrator**: gesamte Konfiguration (Objekte, Wege, Linien, Benachrichtigung, Zeitpläne) und „Administration“ (Empfang, E-Mail-/SMS-Versand, Vorlagen, Eventcodes, Benutzer, API); ausgelöste Meldelinien manuell zurücksetzen (Objekt → Status, z. B. wenn die Zentrale keine Rücksetzung sendet; ohne Benachrichtigung, wird protokolliert)
- **Bediener**: Kalenderabweichungen je Objekt, Feiertage, Ansichten (über „Ansichten verwalten“ in der Übersicht), Benachrichtigungen (Versand und Warteschlange)
- **Nur Lesen**: Übersicht, Objektstatus, Meldungen

Erstanmeldung: `admin` / Passwort aus `AlarmReceiver:InitialAdminPassword` (Standard `admin`); bei dieser ersten Anmeldung
muss ein eigenes Passwort festgelegt werden. Die Zwei-Faktor-Anmeldung ist für `admin` nicht erzwungen; sie liegt in der
Verantwortung des Einrichters.

### Anmeldung

- **Angemeldet bleiben:** dauerhafte Anmeldung für 30 Tage (verlängert sich bei Nutzung), sonst bis zum Schließen des
  Browsers. Änderung von Passwort, Rolle, Status, 2FA-Pflicht oder Pflicht-Passwortwechsel beendet bestehende Anmeldungen,
  auch in bereits geöffneten Browserfenstern (Prüfung jede Minute und bei jeder Änderung).
- **Schutz vor Durchprobieren:** je IP-Adresse höchstens 20 Anmeldeversuche pro Minute (danach HTTP 429); je Benutzername
  nach 10 Fehlversuchen 5 Minuten Sperre, jede weitere Sperre doppelt so lang (höchstens 1 Stunde). Unbekannte
  Benutzernamen werden gleich behandelt. Sperren gelten nur im Speicher; ein Neustart hebt sie auf.
- **Vom Administrator vergebenes Passwort** (neuer Benutzer oder Rücksetzung): Der Benutzer muss bei der nächsten
  Anmeldung ein eigenes Passwort festlegen.
- **Zwei-Faktor-Anmeldung (2FA, TOTP nach RFC 6238):** je Benutzer schaltbar (Administration → Benutzer, für neue
  Benutzer voreingestellt). Ist sie erforderlich und noch nicht eingerichtet, wird sie bei der Anmeldung nach dem
  Passwort(wechsel) eingerichtet: QR-Code mit einer Authenticator-App scannen (z. B. Microsoft/Google Authenticator,
  Aegis, FreeOTP), Code bestätigen, Wiederherstellungscodes sichern. Rein lokal – Schlüssel und QR-Code verlassen den
  Server nicht. Freiwillig und zum Gerätewechsel unter „Mein Konto“; der Administrator kann die 2FA eines Benutzers
  zurücksetzen. Codes gelten ±30 s (Serverzeit per NTP synchron halten) und nur einmal; nach 5 falschen Codes ist die
  Eingabe 5 Minuten gesperrt, bei Wiederholung jeweils doppelt so lang (höchstens 1 Stunde). Der 2FA-Schlüssel ist per Data Protection verschlüsselt (siehe Sicherheit).

## Protokoll (Audit-Log)

Administration → Protokoll zeigt, wer wann was geändert hat – mit Filter nach Zeitraum, Benutzer, Objekt, Bereich und
Text („Filter löschen“) sowie „Exportieren“ als CSV, XLSX, PDF oder JSON. Protokolliert werden:

- alle Konfigurationsänderungen an Objekten (Stammdaten, Übertragungswege, Linien, Sicherungsbereiche, Ansprechpartner,
  Benachrichtigung, Zeitpläne, Kalender), an Benutzern, API-Zugängen, E-Mail-Versand, Vorlagen, Darstellung,
  Empfangsports, Feiertagen, Ansichten und Eventcodes,
- Schlüssel: SecurIP-Identifikator, INIT_KEY, abgeschlossene Erstinbetriebnahme durch die ÜE (System), AES-Schlüssel,
- Änderungen über die Kundenportal-API (Handelnder „API: &lt;Zugang&gt;“),
- Anmeldung (auch fehlgeschlagene), Abmeldung, Passwortänderung, Test-E-Mail, Diagnose-Mitschnitt, Sicherungen.

Jeder Eintrag enthält Zeitpunkt, Handelnden, IP-Adresse, Bereich, Objekt und die geänderten Werte (alt → neu).
Schlüssel, Passwörter und API-Schlüssel erscheinen nur als „gesetzt“/„geändert“. Der Eintrag wird in derselben
Transaktion wie die Änderung gespeichert; Speichern ohne Änderung erzeugt keinen Eintrag. Einträge lassen sich nicht
ändern (Datenbank-Trigger) und werden nach `AlarmReceiver:Audit:RetentionDays` Tagen (Standard 730, 0 = unbegrenzt)
entfernt; die Bereinigung wird selbst protokolliert. Das Protokoll liegt in der Datenbank und damit in jeder
Sicherung.

## Kundenportal-API

REST-API unter `/api/v1` für ein externes Kundenportal. Freigegeben sind nur folgende Daten der freigegebenen Objekte:

- Ansprechpartner (Name, Funktion, E-Mail, Rufnummer)
- Benachrichtigung je Ereignis (Auslösung, Rücksetzung, Alarme sammeln)
- Pause mit optionalem Enddatum
- Wochenplan und Kalenderänderungen je Sicherungsbereich

Zugänge legt ein Administrator unter „API“ an. Pro Zugang gibt es einen Schlüssel `ar_…` als Bearer-Token (nur der SHA-256-Hash wird gespeichert), die Freigabe für einzelne oder alle Objekte, ein optionales Ablaufdatum und eine Sperre. Je IP-Adresse sind 300 Anfragen pro Minute erlaubt. Jede Änderung wird mit dem Namen des Zugangs protokolliert. Die API nur über HTTPS bereitstellen.

Dokumentation für die Portalentwicklung: [`docs/api/kundenportal-api.md`](docs/api/kundenportal-api.md), OpenAPI unter `/api/v1/openapi.json`.

## App-Funktion

Nur lesender Einblick in Übersicht, Meldungen und Objekte für die AlarmReceiver-App, über einen **eigenen HTTPS-Port**
(Standard 5444) mit eigener API unter `/app/v1`; dort ist nichts anderes erreichbar. Schaltbar insgesamt unter
Administration → App (Port, öffentliche URL, Reverse Proxys, Zertifikat anheften; Port und Ein/Aus wirken nach Neustart des
Dienstes) und je Benutzer („App erlaubt“). Benutzer verbinden Geräte unter „Mein Konto“ per QR-Code (Einmalcode,
10 Minuten gültig, keine Zugangsdaten in der App), höchstens 3 je Benutzer; nach 180 Tagen ohne Nutzung wird eine
Verbindung gelöscht. Hinter einem Reverse Proxy dessen Adresse eintragen, sonst wird `X-Forwarded-For` ignoriert.
Dokumentation und Proxy-Beispiel: [`docs/api/app-api.md`](docs/api/app-api.md).

**Push-Benachrichtigungen** (ab 1.0.8, Android): „rote“ Meldungen beim Auslösen, je Gerät nach gewählten Meldungsarten
(Voreinstellung Überfall, Einbruch, Sabotage), über Firebase Cloud Messaging mit Ende-zu-Ende-verschlüsseltem Inhalt.
Jede Installation braucht ein eigenes Firebase-Projekt, eingerichtet nur im Server: Dienstkonto-Schlüssel und
`google-services.json` unter Administration → App hochladen. Die App enthält keine Firebase-Konfiguration; sie bekommt
sie vom Dienst, wenn Push eingeschaltet wird. Anleitung: [`docs/push.md`](docs/push.md).

### App (`app/AlarmReceiver.App`, .NET MAUI)

Eigene Projektmappe `AlarmReceiver.App.slnx`, damit Server-Build und Tests ohne MAUI auskommen. Reiter Übersicht (Ansicht
wählen, Objekte mit Alarm/Störung oben, Aktualisierung alle 15 s), Meldungen (Filter wie in der Weboberfläche, Filter
löschen, Nachladen beim Scrollen), Objekte
(Suche, Details mit Wegen, Linien, letzten Meldungen und Sprung zu allen Meldungen) und Dienste (mehrere AlarmReceiver, wechseln, entfernen,
Push je Dienst ein-/ausschalten und Meldungsarten wählen; eine angetippte Benachrichtigung öffnet die Meldungen des Dienstes).
Kopplung per QR-Code (Scanner in der App, ZXing, rein lokal) oder über den Link `alarmreceiver://pair…`, den die
Kamera-App öffnet. Geräteschlüssel im geschützten Speicher des Geräts; wird das Gerät im Dienst entfernt, zeigt die App
die Verbindung als getrennt.

Voraussetzungen: Workload `maui-mobile` (`dotnet workload install maui-mobile`), Android-SDK und JDK 21 (z. B. mit
Visual Studio). iOS nur auf einem Mac mit Xcode.

```bash
dotnet build app/AlarmReceiver.App/AlarmReceiver.App.csproj -f net10.0-android -t:Run   # auf angeschlossenes Gerät
adb reverse tcp:5444 tcp:5444   # Test: App-Port des Entwicklungsrechners als https://localhost:5444 auf dem Gerät
```

Release-APK zur Weitergabe (signiert mit dem eigenen Schlüssel, zusätzlich AAB für einen späteren Play Store):

```bash
dotnet publish app/AlarmReceiver.App/AlarmReceiver.App.csproj -f net10.0-android -c Release
# Ergebnis: app/AlarmReceiver.App/bin/Release/net10.0-android/publish/de.tikayevent.alarmreceiver-Signed.apk
```

Der Signaturschlüssel liegt außerhalb des Repositorys in `%USERPROFILE%\.android-signing\alarmreceiver`
(`alarmreceiver-release.keystore`, Passwort in `keystore.password`; abweichender Ort über `ALARMRECEIVER_SIGNING_DIR`).
Fehlt er, warnt der Build und signiert nur mit dem Debug-Schlüssel. **Schlüssel und Passwort sichern:** Ohne sie lassen
sich installierte Apps nicht mehr aktualisieren; eine neue Signatur erfordert Deinstallation und Neukopplung.

## Meldelinien und Einstufung

Linienarten: Einbruch, Überfall, Sabotage, Brand, Wasser, Gas, Alarm (rot); Störung, technische Meldung, Abschaltung
(gelb); allgemeine Meldung (neutral); Scharf/Unscharf.

Meldungsarten ohne Zustand, für die keine Rücksetzung folgt – Abschaltung (51H), Rücksetzen (52H),
Neustart/Wiederanlauf (53H) – ändern keinen Linienzustand:

- auf einer Meldelinie (z. B. Notschärfung: 51H auf einer frei gewählten Linie, etwa „Notschärfung“ als Art
  „Abschaltung“): Eintrag und Benachrichtigung wie eine Auslösung dieser Linie (Einstufung nach Linienart, Haken „A“
  der Linie im Reiter Benachrichtigung), die Linie bleibt aber in Ruhe; eine etwaige Rücksetzung (D1H) erscheint
  neutral,
- auf die Zentrale bzw. Linie 0 (z. B. Wiederanlage der Standverbindung, 53H): neutrale Gerätemeldung, Linie 0 bleibt
  frei, Benachrichtigung über die Zeile „Gerätemeldungen ÜE/Zentrale“. Übertragungswege: Bei mehreren Wegen ist der Ausfall eines Wegs
eine Störung (gelb), der Ausfall aller Wege zusätzlich ein „Gesamtausfall“ (Alarm, rot); bei nur einem Weg ist der
Ausfall ein Alarm. Die Weboberfläche gibt je Browser schaltbar Signaltöne aus: Alarm (Sirene), Zeitfensterverletzung
(Pieptöne), Störung (Doppelton).

**Quittierung:** Auslösungen von Alarm- und Störungslinien (auch Linie 0) sowie Zeitfensterverletzungen gelten bis zur
Quittierung als nicht quittiert. Rote Linien blinken nur so lange; das Objekt steht nur so lange im Bereich
„Alarm / Störung“ der Übersicht, außer ein Übertragungsweg ist gestört. Quittiert wird in der Übersicht je Objekt
oder im Objektstatus je Linie (Bediener und Administratoren); die Linie behält dabei ihren Zustand und ihre Farbe.
Jede neue Auslösung bzw. Verletzung wird erneut signalisiert, auch wenn die vorige noch nicht quittiert ist. Die
Quittierung steht mit Benutzer in der Meldungsliste („Quittiert“) und im Protokoll. Allgemeine Meldungen und
Scharf/Unscharf-Schaltungen werden nicht quittiert. Setzt die ÜE eine nicht speichernde Linie zurück, endet die
Signalisierung ohne Quittierung.

**Speichernde Linien** (Reiter „Linien“, Spalte „speichernd“): Eine Auslösung bleibt bis zur Quittierung stehen, auch
wenn die ÜE vorher zurücksetzt. Die Rücksetzung wird protokolliert und benachrichtigt wie sonst, die Linie geht aber
erst mit der Quittierung in Ruhe; ein Zustandsabgleich ändert daran nichts. Ereignisse ohne Zustand (z. B. 51H auf einer
Notschärfungslinie) halten eine speichernde Linie ebenso bis zur Quittierung. Wird „speichernd“ abgeschaltet, gilt
eine bereits eingegangene Rücksetzung sofort.

## Sicherungsbereiche und Scharf/Unscharf-Zeitfenster

Jedes Objekt hat einen oder mehrere Sicherungsbereiche mit eigenem Wochenplan, Kalender, Überwachungsschalter und
Toleranz. Meldelinien gehören zu einem Bereich oder zu allen; eine bereichsübergreifende Scharf/Unscharf-Linie wird
gegen die Zeitfenster aller Bereiche geprüft.

Je Wochentag und für Feiertage: „keine Überwachung“, „ganztägig scharf“ oder „Zeitfenster“ mit optional
„unscharf zulässig von–bis“ (außerhalb muss scharf sein) und optional „muss unscharf von–bis“ (darin darf nicht scharf
sein); überwacht wird nur, was angegeben ist.
Vorrang: Einzeltag-Abweichung → Zeitraum-Abweichung (kürzester zuerst) → Feiertag (gesetzlich je Bundesland oder eigener) → Wochentag.
Gemeldet werden Unscharf- bzw. Scharfschaltung zur unzulässigen Zeit und nicht rechtzeitiges Scharf- bzw.
Unscharfschalten (nach Toleranz).

## Benachrichtigung

Matrix aus Ereigniszeilen (Störung Primär-/Sekundärweg, Gesamtausfall, Zeitfensterverletzung je Bereich,
Gerätemeldungen, jede Meldelinie) und Ansprechpartnern, je Kanal bei Auslösung (A) und Rücksetzung (R). Je Zeile ist
eine Verzögerung einstellbar: Ist das Ereignis vor Ablauf zurückgesetzt, entfallen beide Nachrichten. Ansprechpartner
lassen sich pausieren (optional bis zu einem Datum). SMS gehen an die Mobilnummer des
Ansprechpartners (siehe „SMS-Versand“).

**Vorlagen** (Administration → Vorlagen): Es gibt je Versandweg (E-Mail, SMS) und Meldungstyp eine eigene Vorlage mit Betreff und Text. Meldungstypen sind:

- Alarm, sonstige Auslösung, Rücksetzung
- scharf/unscharf
- Wegstörung, Gesamtausfall, Zeitfensterverletzung und Gerätemeldung, jeweils mit ihrem Ende
- Sammelbenachrichtigung

Regeln für die Vorlagen:

- Platzhalter werden als `{{Name}}` geschrieben.
- `[[ … ]]` markiert einen optionalen Abschnitt.
- Zeilen, deren Platzhalter alle leer sind, entfallen.
- Ohne Anpassung gelten die eingebauten Standardvorlagen (`NotificationTemplates`).

Versendete und wartende Benachrichtigungen aller Versandwege listet die Seite „Benachrichtigungen“.

**E-Mail-Format** (Administration → E-Mail-Versand): E-Mail-Vorlagen und Signatur werden als **HTML** gepflegt, die Textfassung entsteht automatisch (`HtmlText`).

- Wahlweise als HTML-Mail (multipart/alternative mit Textfassung) oder als reine Textmail.
- Die HTML-Mail hat einen Rahmen in der Akzentfarbe, das Logo als eingebettetes Bild (CID, kein externer Abruf) und die Signatur am Ende.
- Werte in Vorlagen werden für HTML maskiert. Ältere, als Text gespeicherte Vorlagen werden automatisch als HTML übernommen.

**Darstellung** (Administration → Darstellung): Logo (PNG, JPEG oder GIF, höchstens 1 MB) sowie Akzentfarbe, Hintergrund und Schrift der Kopfzeile, Standard jeweils `#164194` bzw. weiß.

- Das Logo erscheint in der Kopfzeile, auf der Anmeldeseite und in HTML-Mails.
- Ohne eigenes Logo gilt das Platzhalterlogo (`src/AlarmReceiver.Core/Branding/logo-placeholder.png`, Quelle `.svg`).
- Gespeichert wird beides in der Datenbank. Das Logo ist unter `/branding/logo` abrufbar.

**Alarmmeldungen sammeln** (je Ansprechpartner, `AlarmCollector`): Nach der ersten Auslösung einer Alarmlinie ohne Verzögerung wird 90 s gewartet. Jede weitere Alarmmeldung verlängert um 15 s, höchstens bis 240 s nach der ersten.

- Danach geht an den Empfänger eine Nachricht mit Zusammenfassung je Linientext (Anzahl) und Liste aller Meldungen (Eingang, ML-Text, übertragener Text).
- Ist die Höchstdauer erreicht, weist die Nachricht auf möglicherweise weitere Meldungen hin; spätere Meldungen beginnen eine neue Sammlung.
- Rücksetzungen gesammelter Linien werden bis zum Versand der Sammelnachricht zurückgehalten.
- Ansprechpartner ohne Sammeln werden unverändert sofort benachrichtigt.

**SMS-Versand** (Administration → SMS-Versand, `SmsSender`): Kein Anbieter ist fest eingebaut. Ein Versandweg ist ein frei konfigurierbarer HTTP-Aufruf, wie ihn SMS-Anbieter und Mobilfunkrouter anbieten (`SmsGateway`, `SmsGatewayRequest`).

- Adresse, Kopfzeilen und Inhalt (JSON, Formular, Text oder keiner) sind Vorlagen mit den Platzhaltern `{{Nummer}}`, `{{Text}}`, `{{Absender}}`, `{{Benutzer}}` und `{{Token}}`. Platzhalter werden je Stelle passend kodiert: in der Adresse und im Formular URL-kodiert, in JSON als Zeichenkette, in Kopfzeilen unverändert.
- Optional HTTP-Basic-Anmeldung. Passwort bzw. Token wird verschlüsselt gespeichert und in Anzeige und Protokoll unkenntlich gemacht.
- Die Mobilnummer wird ins gewünschte Format gebracht (+49…, 0049…, 49… oder national). Nummern ohne internationale Vorwahl erhalten die Landesvorwahl des Versandwegs; ungültige Nummern werden sofort aufgegeben.
- Mit Höchstlänge je Anfrage wird ein längerer Text auf mehrere SMS aufgeteilt oder gekürzt.
- Erfolg setzt HTTP 2xx voraus; zusätzlich lässt sich ein JSON-Feld (z. B. `errorCode` = `0`) oder ein Text der Antwort prüfen.
- Für Geräte mit selbstsigniertem Zertifikat kann der SHA-256-Fingerabdruck hinterlegt werden; sonst gilt die normale Zertifikatsprüfung.
- Aktive Versandwege werden in der Reihenfolge der Liste versucht, bis einer annimmt; die Benachrichtigungsliste zeigt, über welchen. Scheitern alle, wird wie bei der E-Mail bis zu 24 h wiederholt. Störungen erscheinen in der Übersicht und unter `/health` („sms“).
- Vorlagen für **cm.com** (Business Messaging, JSON mit Product Token im Header `X-CM-PRODUCTTOKEN`) und **LANCOM-Router** (`GET /sms/?DestinationAddress=…&Content=…&oldauth` mit Basic-Anmeldung, höchstens 160 Zeichen je SMS) füllen die Felder nur vor. Weitere Anbieter lassen sich ohne Programmänderung einrichten.
- Der Testversand zeigt die gesendete Anfrage (ohne Passwort bzw. Token) und die vollständige Antwort an.

## Betrieb

Gilt für Windows und Linux:

- **Weboberfläche:** `https://<server>:5443` (Kestrel-Endpunkte in `appsettings.json`). Der HTTP-Endpunkt
  `http://<server>:5080` beantwortet nur `/health`; alle anderen Anfragen leitet er auf den HTTPS-Endpunkt um (307, bei
  POST usw. 308), und Cookies werden nur über HTTPS gesendet. Für den Betrieb hinter einem Reverse Proxy mit
  TLS-Terminierung `AlarmReceiver:AllowHttp` auf `true` setzen (`appsettings.json` oder Umgebungsvariable
  `AlarmReceiver__AllowHttp=true`); wertet die App X-Forwarded-Proto aus (`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`),
  gelten dort als HTTPS gemeldete Anfragen auch ohne diese Einstellung als HTTPS. Für HTTPS erzeugt die App beim ersten Start ein selbstsigniertes Zertifikat (50 Jahre gültig, für den
  Rechnernamen, `localhost` und die Loopback-Adressen) unter `<Datenverzeichnis>/https/selbstsigniert.pfx`;
  Browser warnen dafür. Für den Produktivbetrieb ein eigenes Zertifikat hinterlegen, das dann Vorrang hat:
  `Kestrel:Certificates:Default:Path` (PFX) und ggf. `:Password`. Wer nur HTTPS anbieten will, entfernt den
  Endpunkt `Http` (dann für Prüfungen `/health` über HTTPS abfragen).
- **Zustand:** `GET /health` (ohne Anmeldung) liefert JSON mit dem Gesamtzustand und den Prüfungen `verarbeitung`
  (Meldungsverarbeitung und Datenbank antworten), `empfang` (alle Empfangsmodule lauschen) und `email`
  (keine aufgegebenen oder wiederholt fehlschlagenden E-Mails). HTTP 200 bei `Healthy`/`Degraded`, 503 bei
  `Unhealthy` – geeignet für externe Überwachung. Die Antwort enthält nur Zustände und Zähler, keine Objektdaten.
  Je IP-Adresse höchstens 60 Abfragen pro Minute (danach 429); das Ergebnis der Verarbeitungsprüfung gilt 5 s.
- **Verbindungsgrenzen der Empfangsmodule** (`Modules:Vds2465` bzw. `Modules:SecurIp`): Noch nicht angemeldete
  Verbindungen haben ein eigenes Kontingent (`MaxUnidentifiedConnections`, Standard 250) und eine Grenze je
  Absender-IP (`MaxUnidentifiedConnectionsPerAddress`, Standard 20); wer sich nicht innerhalb von
  `UnidentifiedTimeoutSeconds` anmeldet (S2 30 s, SecurIP 60 s), wird getrennt, bei S2 außerdem nach
  `UnidentifiedMaxTelegrams` (30) Telegrammen ohne Identifikation. Angemeldete ÜE werden davon nicht verdrängt;
  `MaxConnections` (1000) begrenzt alle Verbindungen eines Moduls. Liegen viele ÜE hinter einer gemeinsamen
  öffentlichen IP (NAT), die sich gleichzeitig neu verbinden, die Grenze je IP erhöhen.
- **Datenbanksicherung bei Updates:** Stehen beim Start Datenbankmigrationen an, wird die Datenbank vorher nach
  `<Datenverzeichnis>/backups/vor-migration-<Zeit>-<Migration>.db` gesichert; schlägt das fehl, startet der Dienst
  nicht. Diese Sicherungen werden nicht automatisch gelöscht.
- **Tägliche Sicherung:** Jeden Tag um 02:30 Uhr (Ortszeit) entsteht `<Datenverzeichnis>/backups/sicherung-<Zeit>.zip`
  mit einer konsistenten Kopie der Datenbank (im laufenden Betrieb), dem Schlüsselring, dem HTTPS-Zertifikat und der
  Eventcodetabelle; Diagnose-Mitschnitte nicht. Die letzten 14 Sicherungen bleiben erhalten. War der Dienst zur
  Sicherungszeit nicht aktiv, wird zwei Minuten nach dem Start nachgesichert. `/health` (Prüfung `sicherung`) meldet
  eine fehlgeschlagene oder über 26 Stunden alte Sicherung. Einstellungen:

  ```json
  "AlarmReceiver": { "Backup": { "Enabled": true, "Time": "02:30", "Keep": 14, "Directory": "" } }
  ```

  Unter Administration → Zustand lassen sich die Sicherungen einsehen, sofort erstellen („Jetzt sichern“) oder sofort
  erstellen und herunterladen – das Herunterladen nur für Administratoren, nur über HTTPS und mit Eintrag im Log
  (Benutzer, IP-Adresse), da die Datei alle Daten einschließlich Schlüsselring enthält.
  `Directory` leer = `backups` im Datenverzeichnis. Die Sicherungen liegen auf demselben Datenträger wie die Daten –
  für den Ausfall des Servers einen anderen Datenträger als `Directory` wählen oder den Ordner regelmäßig auf ein
  anderes System kopieren.
- **Wiederherstellung im Notfall:** Schritt-für-Schritt-Anleitung für denselben oder einen neuen Server und für die
  Rückkehr nach einem fehlgeschlagenen Update in [docs/notfall-wiederherstellung.md](docs/notfall-wiederherstellung.md);
  sie liegt jeder Veröffentlichung als `NOTFALL-WIEDERHERSTELLUNG.md` bei. Wichtig vorab: Der Schlüsselring ist unter
  Windows per DPAPI an den Rechner gebunden, unter Linux gegebenenfalls an das Schlüsselring-Zertifikat – für einen
  neuen Linux-Server die Sicherungskopie des Zertifikats bereithalten.

## Betrieb unter Windows

Auf dem Build-Rechner eigenständig veröffentlichen (keine .NET-Installation auf dem Server nötig); das
Installationsskript wird unter `deploy\windows` mitgeliefert:

```powershell
dotnet publish AlarmReceiver -c Release -r win-x64 --self-contained -o out -p:Version=1.0.8.1   # Version wie im Paketnamen
```

Auf dem Server den Ordner (bzw. das ZIP-Paket entpackt) bereitstellen und `deploy\windows\install.cmd` per
Doppelklick starten (fordert Administratorrechte an) oder in einer PowerShell als Administrator:

```powershell
.\deploy\windows\install.ps1                 # Installation bzw. Update
.\deploy\windows\install.ps1 -Rollback       # vorherige Programmversion wiederherstellen
.\deploy\windows\install.ps1 -NoFirewall     # ohne Firewall-Regeln
.\deploy\windows\install.ps1 -FirewallPublic # Firewall-Regeln auch für das Profil „Öffentlich“
.\deploy\windows\install.ps1 -InstallDir D:\AlarmReceiver   # anderer Programmordner (nur Neuinstallation)
```

Das Skript kopiert das Programm nach `%ProgramFiles%\AlarmReceiver` (bei einem Update in den Ordner des
vorhandenen Dienstes; die bisherige Version bleibt als `…\AlarmReceiver.prev` erhalten, `appsettings.Production.json`
wird übernommen), legt den Dienst `AlarmReceiver` an (LocalSystem, automatisch verzögert, Neustart nach Absturz),
gibt die Standardports 5080/5443 und 4100/4101/4200/4201 in der Windows-Firewall frei (Profile Domäne und Privat)
und prüft den Start über `/health`. Ist die installierte Version nie gesund gestartet (z. B. erneuter Versuch nach
einem fehlgeschlagenen Update), bleibt die vorhandene `.prev` als Rückfallversion erhalten.

- Daten (Datenbank, Schlüsselring): `%ProgramData%\AlarmReceiver` bzw. `AlarmReceiver:DataDirectory`.
  AES-Schlüssel, SMTP-Passwort und 2FA-Schlüssel sind per ASP.NET Data Protection (DPAPI, Maschinenebene) geschützt – Schlüsselring mitsichern.
- Rechte: Beim Start erhält das Datenverzeichnis eigene, nicht von `%ProgramData%` geerbte Rechte – nur SYSTEM,
  Administratoren und das Dienstkonto (sonst könnten alle angemeldeten Benutzer Datenbank und Schlüsselring lesen
  und, da DPAPI auf Maschinenebene schützt, auch AES-Schlüssel und SMTP-Passwort entschlüsseln). Gelingt das nicht,
  steht eine Warnung im Ereignisprotokoll.
- Die Windows-Dienststeuerung startet den Dienst nur nach einem Absturz neu; eine hängende Meldungsverarbeitung zeigt
  `/health` an (für externe Überwachung).
- Firewall: Das Installationsskript gibt die Standardports für die Profile Domäne und Privat frei (`-FirewallPublic`
  zusätzlich für „Öffentlich“); abweichende Empfangsports und den App-Port (Standard 5444) selbst freigeben.

## Betrieb unter Linux (Debian 13)

Auf dem Build-Rechner eigenständig veröffentlichen (keine .NET-Installation auf dem Server nötig). Die
Veröffentlichung enthält unter `deploy/linux` das Installationsskript und die Unit-Datei:

```bash
dotnet publish AlarmReceiver -c Release -r linux-x64 --self-contained -o out -p:Version=1.0.8.1   # Version wie im Paketnamen
```

Den Ordner `out` auf den Server kopieren und dort als root ausführen:

```bash
bash out/deploy/linux/install.sh                  # Installation bzw. Update
bash out/deploy/linux/install.sh --keyring-cert   # zusätzlich Zertifikat für den Schlüsselring (siehe unten)
bash out/deploy/linux/install.sh --rollback       # vorherige Programmversion wiederherstellen
journalctl -u alarmreceiver -f
```

Voraussetzung ist systemd ab Version 254 (Debian 13); das Skript bricht sonst ab. Es installiert bei Bedarf
`libicu`, legt den Dienstbenutzer `alarmreceiver` an, kopiert das Programm nach `/opt/alarmreceiver` (bei einem
Update bleibt die bisherige Version als `/opt/alarmreceiver.prev` erhalten, sofern sie gesund gestartet war; eine
eigene `appsettings.Production.json` wird übernommen und erhält `root:alarmreceiver`, Rechte 0640), richtet die Unit
ein, startet den Dienst und wartet, bis `/health` antwortet (`HEALTH_URL` überschreibt die geprüfte Adresse).
Startet die neue Version nicht, zeigt es das Journal und nennt den Befehl für den Rollback.

- Daten (Datenbank, Schlüsselring, Mitschnitte, HTTPS-Zertifikat, Sicherungen): `/var/lib/alarmreceiver` (legt
  systemd mit Rechten 0700 für den Dienstbenutzer an) bzw. `AlarmReceiver:DataDirectory`. Die Unit ist gehärtet;
  außer dem Datenverzeichnis ist das Dateisystem für den Dienst schreibgeschützt.
- Watchdog: Der Dienst meldet sich alle 20 s (ein Drittel von `WatchdogSec=` in der Unit) bei systemd, solange die
  Meldungsverarbeitung antwortet; erst nach zwei gestörten Prüfungen in Folge bleibt die Meldung aus. Bleibt sie
  60 s aus (auch bei hängendem Prozess), beendet systemd den Dienst und startet ihn neu.
- Eigener Sicherungsordner außerhalb von `/var/lib/alarmreceiver`: Die Unit erlaubt nur dort Schreibzugriffe; den
  Ordner per `systemctl edit alarmreceiver` freigeben, z. B.
  `Environment=AlarmReceiver__Backup__Directory=/srv/sicherung` und `ReadWritePaths=/srv/sicherung`
  (Ordner vorher anlegen, Eigentümer `alarmreceiver`, Rechte 0700).
- Einstellungen nicht in `/opt/alarmreceiver/appsettings.json` ändern (wird beim Update überschrieben), sondern in
  `/opt/alarmreceiver/appsettings.Production.json` oder per `systemctl edit alarmreceiver` als Umgebungsvariable,
  z. B. `Environment=Kestrel__Endpoints__Http__Url=http://0.0.0.0:8080`.
- Schlüsselring: Ohne weitere Einrichtung sind die Schlüssel nur über die Dateirechte geschützt. Für einen Schutz wie
  DPAPI unter Windows ein Zertifikat als systemd-Credential ablegen (verschlüsselt mit TPM2, falls vorhanden, sonst
  mit dem Host-Schlüssel in `/var/lib/systemd/credential.secret`). Das erledigt `install.sh --keyring-cert`; die
  Sicherungskopie des Zertifikats liegt danach unter `/root/alarmreceiver-keyring-<Zeit>.pfx`. Von Hand:

  ```bash
  umask 077
  openssl req -x509 -newkey rsa:3072 -nodes -days 36500 -subj "/CN=AlarmReceiver Schlüsselring" \
    -keyout keyring.key -out keyring.crt
  openssl pkcs12 -export -inkey keyring.key -in keyring.crt -passout pass: -out keyring.pfx
  mkdir -p /etc/credstore.encrypted
  systemd-creds encrypt --name=alarmreceiver-keyring.pfx keyring.pfx /etc/credstore.encrypted/alarmreceiver-keyring.pfx
  systemctl restart alarmreceiver
  ```

  `keyring.pfx` sicher außerhalb des Servers aufbewahren und danach mit `keyring.key`/`keyring.crt` löschen: Ohne
  dieses Zertifikat sind gespeicherte AES-Schlüssel und SMTP-Passwort nach einem Serverwechsel nicht mehr lesbar.
  Bereits vorhandene unverschlüsselte Schlüssel bleiben gültig, neue werden verschlüsselt. Fehlt das Zertifikat
  später, obwohl verschlüsselte Schlüssel vorliegen, bricht der Dienst den Start mit einer Meldung im Journal ab.
  Ohne systemd lässt sich das Zertifikat mit `AlarmReceiver:KeyCertificate` (Pfad zur PFX-Datei) und optional
  `AlarmReceiver:KeyCertificatePassword` angeben.
- Firewall (z. B. nftables/ufw): Web-Ports (5080, 5443) sowie die VdS-Empfangsports freigeben.

## Entwicklung

```powershell
dotnet run --project AlarmReceiver            # legt in App_Data ein Demo-Objekt an (Identnr. 123456)
dotnet test
# AÜE simulieren (stehend, Primärweg):
dotnet run --project tools/AlarmReceiver.Simulator -- 127.0.0.1 4100 123456 --standing
# Befehle: a 1 Text | r 1 | s 5 | u 5 | f 3 | t | m (Ausfall simulieren) | q

# VdS-SecurIP-ÜE: Objekt mit Protokoll SecurIP anlegen, im Reiter „SecurIP“ INIT_KEY erzeugen, dann
dotnet run --project tools/AlarmReceiver.Simulator -- securip 127.0.0.1 4200 <Identifikator> --init "<INIT_KEY>" --keyfile sim-key.txt --standing
# Erstinbetriebnahme, danach Neuverbindung mit dem MASTER_KEY (in sim-key.txt gespeichert, nur Testschlüssel).
# Weitere Starts: ... securip 127.0.0.1 4200 <Identifikator> --keyfile sim-key.txt --standing
```

Migrationen: `dotnet ef migrations add <Name> --project src/AlarmReceiver.Core --startup-project AlarmReceiver --output-dir Data/Migrations`

### Symbole

Weboberfläche und App verwenden ausgewählte [Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons)
von Microsoft (MIT-Lizenz, Paket `@fluentui/svg-icons`; Lizenztext in `AlarmReceiver/wwwroot/icons` bzw.
`app/AlarmReceiver.App/Resources`). Im Web: `<Icon Name="…" />` mit einer SVG-Datei aus `wwwroot/icons` (Größe 20,
„regular“), das Symbol übernimmt die Textfarbe. Weitere Symbole aus dem Paket in denselben Ordner kopieren.

## Lizenz

AlarmReceiver (Server, App und Werkzeuge) steht unter der **European Union Public Licence v. 1.2** (EUPL-1.2), siehe
[LICENSE](LICENSE). Die EUPL liegt in allen Amtssprachen der EU in gleichermaßen verbindlichen Fassungen vor, die
deutsche Fassung im Amtsblatt der EU L 128 vom 19.05.2017, S. 59 ff., und unter
<https://interoperable-europe.ec.europa.eu/collection/eupl/eupl-text-eupl-12>.

Mitgelieferte Fremdkomponenten behalten ihre eigenen Lizenzen (u. a. Liberation Sans: SIL OFL 1.1, Open Sans: Apache-2.0, Fluent UI System
Icons: MIT; NuGet-Pakete laut SBOM). Die App zeigt ihre Lizenz und die Fremdkomponenten unter „Dienste“ →
„Lizenzen und Rechtliches“.
