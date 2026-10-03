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

**Offen:** Die Timerwerte t1, t2, t3 und n1 legt VdS 2471 Anhang A13 fest; die Richtlinie lag nicht vor. Die Werte
sind einstellbar (Poll-Intervall/Überwachungszeit je Weg, t2/n1 in `appsettings.json` unter `Modules:Vds2465`) und
vor dem Produktivbetrieb gegen VdS 2471 und die eingesetzten ÜE-Typen zu prüfen. Die Schlüsselvergabe über Satztyp 63H
(sicherer Zweitweg) ist nicht umgesetzt; Schlüssel werden manuell eingetragen (S2 10.1, optionales Verfahren).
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
