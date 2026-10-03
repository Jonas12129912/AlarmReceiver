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

- Empfangsports je Weg (Standard: 4100 = Primärweg, 4101 = Sekundärweg), unter „Empfang“ änderbar.
- Unverschlüsselt (Schlüsselnummer 0) oder AES-128-CBC (Schlüsselnummer + 32-stelliger Hex-Schlüssel je Weg).
- Ablauf: IK1 Sync-Anforderung → IK2 Sync-Antwort → IK3/IK4 Poll/Daten mit der Empfangsseite als Master; IK7 (Service-Anforderung) wird mit sofortigen Polls bedient.
- Stehende Verbindung: Poll im eingestellten Intervall; unbeantwortete Telegramme werden wiederholt, danach bzw. nach Ablauf der Überwachungszeit gilt der Weg als ausgefallen.
- Bedarfsgesteuerte Verbindung: Überwachung über das Testmeldungsintervall; Satz FF beendet die Verbindung.
- Quittungen: Satz 02 → 03 (Echo), Testmeldung 40 → 41 + Uhrzeit (50). Nicht identifizierte AÜE erhalten eine Negativquittung (11/03) und eine Abfrage der Identnummer.
- Zuordnung: verschlüsselt über die Schlüsselnummer, sonst über die Identnummer (Satz 56). **Liniennummer = Adresse** im Meldungssatz.
  Meldungsart Bit 7 = Rücksetzung; 61/E1 bzw. 62/E2 = scharf/unscharf.

Die Bytestruktur wurde anhand öffentlich verfügbarer Implementierungen und der VdS 2465-1/-2 abgeleitet; die Originalnorm
VdS 2465-S2 lag nicht vor. Vor dem Produktivbetrieb mit den konkreten AÜE-Typen testen (Poll-Intervall/Überwachungszeit
je Weg einstellbar, Protokollparameter in `appsettings.json` unter `Modules:Vds2465`).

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
