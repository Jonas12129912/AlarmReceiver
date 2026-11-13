# Änderungsprotokoll

Alle nennenswerten Änderungen am AlarmReceiver-Server und an der App. Die Versionsnummer des Servers steht im
Paketnamen (`AlarmReceiver_<rid>.<version>.zip`) und ab 1.0.8.2 auch auf der Zustandsseite; in Klammern steht
jeweils der Commit, aus dem das Paket gebaut wurde.

## [1.0.8.2] – 2026-11-13 (1b7a5f1)

### Geändert
- Administration → Zustand zeigt die Paketversion mit Commit (z. B. „1.0.8.2 (Commit 1b7a5f1)“) statt „1.0.0+…“.
  Gebaut wird dafür mit `-p:Version=<version>`; ohne Angabe erscheint „Entwicklungsstand“.

## [1.0.8.1] – 2026-11-13 (f8f389b)

### Geändert
- **Push-Einrichtung nur noch im Server:** Die App enthält keine Firebase-Konfiguration (`google-services.json`) mehr
  und ist damit für alle Betreiber dieselbe. Sie holt die vier Werte (Projekt, App-ID, API-Schlüssel, Sender-ID) erst
  beim Einschalten von Push über `GET /push` vom Dienst und startet erst dann Firebase. Eine App-Installation nutzt ein
  Firebase-Projekt.
- Administration → App: neben dem Dienstkonto auch die `google-services.json` hochladen (Dateityp wird erkannt; beide
  müssen zum selben Projekt gehören und die Android-App `de.tikayevent.alarmreceiver` enthalten). „Dienstkonto
  entfernen“ heißt jetzt „Push-Einrichtung entfernen“ und entfernt beides.
- App 1.0.3 (Versionscode 4).
- Anleitung `docs/push.md`: kein Bauen der App mit eigener Konfiguration mehr.

### Update von 1.0.8 (bitte beachten)
- Nach dem Update unter Administration → App die `google-services.json` hochladen. Apps 1.0.2 (Konfiguration
  eingebaut) funktionieren auch ohne sie weiter; App 1.0.3 braucht sie.
- Reihenfolge: erst Dienst aktualisieren und Datei hochladen, dann App 1.0.3 installieren und einmal öffnen – dabei
  richtet sie Firebase neu ein. Bis dahin können Benachrichtigungen bei geschlossener App ausbleiben.

## [1.0.8] – 2026-11-11 (7e82e51)

### Neu
- **Push-Benachrichtigungen an die Android-App** über Firebase Cloud Messaging: nur „rote“ Meldungen beim Auslösen
  (Überfall, Einbruch, Sabotage, Brand, Wasser, Gas, Alarm, Ausfall aller Wege, Zeitfensterverletzung), je Gerät in der
  App wählbar, Voreinstellung Überfall, Einbruch, Sabotage. Der Inhalt ist mit einem Schlüssel des Geräts verschlüsselt
  (AES-256-GCM); Google sieht ihn nicht. Nicht zustellbare Benachrichtigungen werden nach einer Stunde verworfen.
- Administration → App: Firebase-Dienstkonto hochladen bzw. entfernen, Push-Zustand je Gerät, Testbenachrichtigung.
- App-API: `GET`/`PUT`/`DELETE /push`, `POST /push/test`.
- Push-Versand in Übersicht, Benachrichtigungen (Kanal „Push (App)“) und `/health`.
- App 1.0.2: Push je Dienst ein-/ausschalten, Meldungsarten wählen, Testbenachrichtigung; Antippen öffnet die Meldungen.
  Ton wie in der Weboberfläche (Sirene bzw. Zeitfenster-Ton), wahlweise auch bei lautlos (Weckerlautstärke) oder stumm.
  Die App startet Firebase erst, wenn Push eingeschaltet wird.
- Anleitung `docs/push.md`: eigenes Firebase-Projekt, `google-services.json` und Dienstkonto-Schlüssel außerhalb des
  Repositorys.

### Geändert
- Die App bleibt nur lesend; neu ist nur, dass ein Gerät seine eigenen Push-Einstellungen beim Dienst ablegt.
- Datenbank: neue Felder für Push (Migration beim ersten Start, vorher automatische Sicherung). Ohne hochgeladenes
  Firebase-Dienstkonto bleibt Push aus; sonst ändert sich am Betrieb nichts.
- Die App wird nicht als fertiges Paket verteilt: Wer Push nutzen will, baut sie mit dem eigenen Firebase-Projekt
  (`docs/push.md`).

## [1.0.7] – 2026-11-04 (d9425e7)

### Neu
- SMS-Versand über frei konfigurierbare HTTP-Versandwege: Vorlagen für Adresse, Kopfzeilen und Inhalt, optional
  Basic-Anmeldung, Nummernformat, Aufteilen/Kürzen, Erfolgsprüfung und Zertifikats-Fingerabdruck. Mehrere Versandwege
  werden der Reihe nach versucht. Vorlagen für cm.com und LANCOM-Router, Testversand, Status in Übersicht und `/health`.
- Quittierung von Auslösungen: Alarm- und Störungslinien sowie Zeitfensterverletzungen bleiben bis zur Quittierung
  signalisiert (Übersicht je Objekt, Objektstatus je Linie). Quittierungen stehen in Meldungsliste und Protokoll.
- Speichernde Meldelinien bleiben bis zur Quittierung ausgelöst, auch wenn die ÜE vorher zurücksetzt.
- App-API: `Acknowledged` je Objekt, `Unacknowledged` je Linie.

### Geändert (bitte vor dem Update beachten)
- **HTTP-Port 5080 beantwortet nur noch `/health`** und leitet alles andere auf HTTPS 5443 um. Hinter einem Reverse
  Proxy mit HTTP-Weitergabe muss `AlarmReceiver__AllowHttp=true` gesetzt werden.
- Neue Installationen: Der Benutzer `admin` muss beim ersten Anmelden das Passwort ändern.
- VdS-SecurIP: Unverschlüsselte Telegramme werden abgewiesen, sobald ein Schlüssel hinterlegt ist. Der INIT_KEY bleibt
  bis zur ersten Anmeldung mit dem MASTER_KEY erhalten.
- VdS 2465-S2: Eine Schlüsselnummer, die nur auf dem anderen Weg gilt, wird abgewiesen. Geräte-Zeitstempel außerhalb
  der Jahre 2000–2199 werden ignoriert.
- Verbindungsgrenzen für noch nicht angemeldete Verbindungen: S2 30 s, SecurIP 60 s, höchstens 20 je IP-Adresse.
- Windows: Die Datenbank-Initialisierung läuft erst nach der Anmeldung beim Dienstmanager; die Firewall-Regeln gelten
  nur noch für die Profile Domäne und Privat.
- Zeitfenster dürfen über Mitternacht bzw. mehrere Tage reichen.
- Installationsskripte robuster, systemd-Watchdog mit Toleranz.

### Behoben
- Befunde der Vollprüfung vom 13.10.2026 in Anmeldung (Sperren, 2FA), HTTPS, Startinitialisierung, `/health`,
  SecurIP-Verschlüsselung, Quittungen und Wiederholungen sowie in der S2-Empfangssitzung.
- App: Speicherleck beim Abfragen behoben.
- Zeitfensterüberwachung: Lang andauernde Verletzungen (z. B. übers Wochenende „nicht scharf“) bremsen die
  Meldungsverarbeitung nicht mehr; je Prüflauf wird nur noch die Zeit seit dem vorigen Lauf durchsucht.
- Stehende Verbindung: War die Testmeldung während eines Verbindungsausfalls fällig, ist der Weg mit dem Wiederaufbau
  wieder in Ordnung, statt bis zur nächsten Meldung gestört zu bleiben.
- SMS in Teilen: Nach einem Fehlschlag wird nur der noch nicht versendete Rest gesendet, auch über einen anderen
  Versandweg – keine doppelten Teile mehr.
- SMS: Eine ungültige Mobilnummer wird auch nach dem Ausfall eines Versandwegs sofort aufgegeben; ist sie nur für einen
  Versandweg ungültig (Ländervorwahl, Nummernformat), wird der nächste versucht.
- SMS-Versandweg: Zeigt die Adresse auf einen anderen Server, muss das gespeicherte Passwort bzw. Token für Speichern
  und Testversand neu eingegeben werden.
- „Speichernd“ abschalten bei bereits zurückgesetzter Linie: Noch verzögerte Benachrichtigungen entfallen, die
  Rücksetzung steht in der Meldungsliste.
- Weg deaktivieren bzw. entfernen beendet eine Wegstörung jetzt mit Benachrichtigung und beendet auch einen
  Gesamtausfall; die Änderung läuft in der Verarbeitungswarteschlange.

## [1.0.6] – 2026-10-10 (997a6b6)

Programmcode wie 1.0.5; erstmals für linux-x64, linux-arm64 und win-x64 gebaut.

### Neu
- Windows-Installationspaket mit `install.ps1`/`install.cmd`: Installation, Update und Rollback als Dienst.
- Lizenz EUPL-1.2; `LICENSE` und der Lizenztext der eingebetteten PDF-Schrift liegen den Paketen bei.
- SBOM (CycloneDX) zum Paket.

### Geändert
- Eigene S2-Testtelegramme statt Beispielen aus der Richtlinie; Markenhinweis zu VdS im README.

## [1.0.5] – 2026-10-09 (405a4c5)

### Neu
- Exportieren mit Formatauswahl, zusätzlich als JSON; „Filter löschen“.
- Symbole (Fluent UI System Icons) in der Weboberfläche.
- Erweiterungen der App-API für die AlarmReceiver-App.

### Geändert
- Administration neu sortiert.

## [1.0.4] – 2026-10-09 (5ec6026)

### Neu
- App-Funktion (Serverseite): eigener HTTPS-Port (Standard 5444) mit App-API `/app/v1`, Kopplung per QR-Code unter
  „Mein Konto“, höchstens drei Geräte je Benutzer, global und je Benutzer abschaltbar.

## [1.0.3] – 2026-10-09 (3c2c8d6)

### Neu
- Zwei-Faktor-Anmeldung (TOTP) und erzwungener Passwortwechsel.
- Anmeldung: „Angemeldet bleiben“.
- Übersicht: Objekte mit Alarm oder Störung oben absetzen (je Ansicht schaltbar).

### Geändert
- Scharf/Unscharf-Linien werden als Vorhängeschloss angezeigt, größere Statuslampen der Meldelinien.

## [1.0.2] – 2026-10-07 (2633b7f)

### Neu
- Ausgelöste Meldelinien manuell zurücksetzen (nur Administratoren, mit Eintrag in Meldungsliste und Protokoll).

## [1.0.1] – 2026-10-07 (744f223)

### Geändert
- Abschaltung (51H) wird wie 52H/53H als Meldung ohne Zustand behandelt, z. B. eine Notschärfung auf frei gewählter
  Meldelinie: Eintrag und Benachrichtigung wie eine Auslösung, der Linienzustand bleibt unverändert.

### Behoben
- Migration gibt durch 51H hängengebliebene Linien frei.

## [1.0.0] – 2026-10-07 (a7ade20)

Erste ausgelieferte Version.

### Empfang und Auswertung
- Empfangsmodule für VdS 2465-S2 und VdS-SecurIP (verschlüsselt, Erst- und Zweitweg), Protokollwahl je Objekt.
- Wegeüberwachung nach VdS 2471/2311, Zweitweg wird bei Ausfall des Erstwegs mit dessen Zeiten gepollt.
- Eventcodetabelle VdS 2465-5 (auch als ZIP einlesbar), objektbezogene S2-Schlüsselnummern mit Schlüsselgenerator.
- Sicherungsbereiche, Linienarten, Einstufung gelb/rot; Scharf/Unscharf über den Bereich; Linie 0 als Sammellinie für
  Störungen von ÜE und Zentrale; Neustart (53H) und Rücksetzen (52H) als Information.
- Wiederholte Meldungen (gleicher Ereigniszähler) werden nur einmal verarbeitet.
- Geräteinformation und Uhrzeitabweichung im Objektstatus; Diagnose-Mitschnitt und Schlüsseldiagnose.
- Konsolen-Simulator für VdS-SecurIP.

### Benachrichtigung und Oberfläche
- Benachrichtigung per E-Mail mit Verzögerung, Sammeln je Ansprechpartner, Vorlagen, HTML-Mails mit Signatur.
- Kundenportal-API: Ansprechpartner, Benachrichtigung, Pause, Wochenplan und Ausnahmen.
- Meldungsliste mit Export als XLSX und PDF, Filter für atypische Scharf-/Unscharfschaltungen.
- Protokoll (Audit-Log) für Benutzer-, API- und Systemaktionen mit Export als CSV, XLSX und PDF.
- Darstellung anpassbar (Logo, Farben), Signalton.

### Betrieb
- Linux (Debian 13): systemd-Dienst mit Watchdog, Installationsskript mit Update und Rollback, Schlüsselringschutz.
- Windows: Datenverzeichnis nur für SYSTEM, Administratoren und Dienstkonto.
- HTTPS mit selbst erzeugtem Zertifikat (Port 5443), `/health`.
- Sicherung vor Migrationen, tägliche Sicherung, Sofort-Sicherung und Notfallanleitung
  (`docs/notfall-wiederherstellung.md`).

---

## App (Android)

### [1.0.1] – 2026-10-10 (4fa748b), Versionscode 2
- Lizenzseite mit EUPL-1.2, Fremdkomponenten und Lizenztexten.

### [1.0.0] – 2026-10-09 (ae5ac80)
- Erste Version (.NET MAUI): Übersicht, Meldungen und Objekte, mehrere AlarmReceiver-Dienste, Kopplung per QR-Code,
  signierte Release-APK.
