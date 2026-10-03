# AlarmReceiver

Modularer Empfangsdienst für Meldungen von Alarmübertragungseinrichtungen (AÜE) mit Weboberfläche.
.NET 10, ASP.NET Core / Blazor Server, EF Core mit SQLite, lauffähig als Windows-Dienst.

## Aufbau

| Projekt | Inhalt |
|---|---|
| `src/AlarmReceiver.Core` | Kerndienst: Datenmodell, Meldungsverarbeitung (`AlarmProcessor`), Wegeüberwachung (`PathSupervisor`), Zeitfensterüberwachung (`ArmWindowMonitor`), Feiertage, E-Mail-Versand, Modulverwaltung (`ModuleManager`), Modulschnittstelle (`Modules/Contracts.cs`) |
| `src/AlarmReceiver.Modules.Vds2465` | Empfangsmodul VdS 2465-S2 (TCP/IP), inkl. AÜE-Simulator (`Simulation/`) |
| `AlarmReceiver` | Host: Windows-Dienst, Weboberfläche, Anmeldung/Rollen |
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
  Hex-Schlüssel je Weg, konstante Satzlänge mit zufälligen Füllbytes). Die Kodierung ist gegen die Telegrammbeispiele
  aus S2 Abschnitt 11.3 bytegenau getestet.
- Ablauf (S2 9.5): AE sendet SYNC-Request (IK 01) → ÜE antwortet mit SYNC-Response (IK 02) → Request/Response (IK 03)
  bzw. Daten (IK 04), die AE ist immer Master. Unbekannte IK → IK 05, unbekannte PK → IK 06.
- Fehlerbehandlung (S2 9.4.1): nach t2 unveränderte Wiederholung, nach n1 Wiederholungen Abbau; ungültige Zähler werden
  verworfen, Zähler außerhalb des Bereichs oder Prüfsummenfehler führen zum Abbau. Unbekannte Schlüsselnummer wird
  mit unverschlüsseltem Request/Response und K = FFFF beantwortet (S2 6.3.1).
- Stehende Verbindung: Abfrage im Abstand t1 (Poll-Intervall je Weg); Ausfall nach Überschreiten der Überwachungszeit.
- Bedarfsgesteuerte Verbindung: Überwachung über das Testmeldungsintervall; Satztyp FF wird mit FF bestätigt.
- Quittungen: 02 → 03 (Echo), 40 → 41 (+ Uhrzeit 50), Abfrage 10/55 → unterstützte Satztypen, unbekannter Satztyp →
  11 FF. Nicht identifizierte ÜE erhalten eine Negativquittung (11/03) und eine Abfrage der Identnummer.
- Zuordnung: verschlüsselt über die Schlüsselnummer, sonst über die Identnummer (Satz 56).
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
| DP4 Zweitweg bei Ausfall des Erstwegs | 90 s | „Überwachung bei Ausfall des Primärwegs“ |
| Verfügbarkeit | ≥ 97 % | Auswertung 7/30 Tage je Weg im Objektstatus |

Jede quittierte Meldung gilt als Lebenszeichen (VdS 2471 4.3). Abweichungen von den Vorgaben werden in der
Wege-Konfiguration als Hinweis angezeigt, aber nicht gesperrt.

Geräteverhalten (Herstellerunterlagen TAS, Honeywell, Telenot): Die AE gibt das Abfrageintervall vor; eigene Anfragen der
ÜE zwischen zwei Abfragezyklen werden sofort beantwortet; bedarfsgesteuerte Verbindungen gibt die AE nach der
Übertragung mit Satztyp FF frei. Blockstatus (24H/26H) und Status (20H) gleichen Linienzustände ab und erzeugen nur bei
Änderungen ein Ereignis. Die Belegung der Meldungssätze (Adresse, Meldungsart) ist herstellerseitig parametrierbar und
je Gerät mit Testmeldungen zu prüfen.

Schlüssel werden ausschließlich manuell vergeben (Schlüsselnummer + AES-Schlüssel je Weg); die Schlüsselvergabe über
Satztyp 63H setzt einen sicheren Zweitweg voraus, der nicht mehr verfügbar ist.

## Einsatzzweck

AlarmReceiver dient als **Zweitinformationsquelle**. Die primäre Aufschaltung erfolgt weiterhin auf eine nach
DIN EN 50518 zertifizierte, VdS-anerkannte Alarmempfangsstelle. Für Neuanlagen nach VdS 2311:2025-06 ist dort
VdS-SecurIP (VdS 2465 Teile 2–5) vorgeschrieben.
## Rollen

- **Administrator**: gesamte Konfiguration (Objekte, Wege, Linien, Benachrichtigung, Zeitpläne, Ports, E-Mail, Benutzer)
- **Bediener**: Kalenderabweichungen je Objekt, Feiertage, Ansichten
- **Nur Lesen**: Übersicht, Objektstatus, Meldungen

Erstanmeldung: `admin` / Passwort aus `AlarmReceiver:InitialAdminPassword` (Standard `admin`) – sofort unter „Mein Konto“ ändern.

## Scharf/Unscharf-Zeitfenster

Je Wochentag und für Feiertage: Zeitfenster, in dem unscharf sein darf („ganztägig scharf“ / „keine Überwachung“ möglich).
Vorrang: Einzeltag-Abweichung → Zeitraum-Abweichung (kürzester zuerst) → Feiertag (gesetzlich je Bundesland oder eigener) → Wochentag.
Gemeldet werden Unscharfschaltung außerhalb des Fensters und nicht rechtzeitige Scharfschaltung (nach Toleranz).

## Betrieb

```powershell
dotnet publish AlarmReceiver -c Release -o C:\AlarmReceiver
sc.exe create AlarmReceiver binPath= "C:\AlarmReceiver\AlarmReceiver.exe" start= delayed-auto
sc.exe failure AlarmReceiver reset= 86400 actions= restart/5000/restart/5000/restart/30000
sc.exe start AlarmReceiver
```

- Daten (Datenbank, Schlüsselring): `%ProgramData%\AlarmReceiver` bzw. `AlarmReceiver:DataDirectory`.
  AES-Schlüssel und SMTP-Passwort sind per ASP.NET Data Protection (DPAPI, Maschinenebene) geschützt – Schlüsselring mitsichern.
- Weboberfläche: `http://<server>:5080` (Kestrel-Konfiguration in `appsettings.json`; für HTTPS ein Zertifikat hinterlegen oder Reverse-Proxy nutzen).
- Firewall: Web-Port sowie die VdS-Empfangsports freigeben.

## Entwicklung

```powershell
dotnet run --project AlarmReceiver            # legt in App_Data ein Demo-Objekt an (Identnr. 123456)
dotnet test
# AÜE simulieren (stehend, Primärweg):
dotnet run --project tools/AlarmReceiver.Simulator -- 127.0.0.1 4100 123456 --standing
# Befehle: a 1 Text | r 1 | s 5 | u 5 | f 3 | t | m (Ausfall simulieren) | q
```

Migrationen: `dotnet ef migrations add <Name> --project src/AlarmReceiver.Core --startup-project AlarmReceiver --output-dir Data/Migrations`
