# Praxistest Telenot comXline 1516/2516

Ziel: AlarmReceiver als **Zweitinformationsquelle** mit realer comXline prüfen – zuerst die ÜE allein, danach an einer
EMA, weil sich die Meldungsbelegung dabei unterscheiden kann. Die Seitenangaben beziehen sich auf die Technische
Beschreibung DE-6100092 (03). Die Parametrierung erfolgt mit **compasX**; das Handbuch beschreibt die SecurIP-Felder
(Identifikator, INIT_KEY, AES-256) nicht – dafür die compasX-Hilfe heranziehen.

## Vorbereitung

- [ ] AlarmReceiver starten, Ports 4100/4101 (S2) und 4200/4201 (SecurIP) in der Windows-Firewall freigeben.
- [ ] „Empfang“ → **Diagnose-Mitschnitt** für 8 h einschalten. Er zeigt jedes Telegramm entschlüsselt mit Auswertung
      (Wireshark hilft bei SecurIP nicht, weil die Verschlüsselung über die Telegramme verkettet ist).
- [ ] Optional „Eventcodes“: Tabelle VdS 2465-5 einlesen (Klartexte der Meldungsarten).
- [ ] comXline: Firmware und compasX-Version notieren, Ereignisspeicher auslesen/markieren (S. 79, 83).
- [ ] Die primäre Aufschaltung zur Leitstelle nicht verändern – freien Teilnehmer bzw. Testgerät verwenden.
- [ ] Hinweis Handbuch: SecurIP-Teilnehmer nur **stehend** (S. 21 f.), S2-Teilnehmer („ÜZ …“) stehend oder
      bedarfsgesteuert.

### Einstellungen in compasX (laut compasX-Hilfe)

- SecurIP: Teilnehmer „VdS SecurIP (Ethernet-IP)“, **PK03H** („gemäß VdS“). PK04H (BSI, Schlüssel aus der ÜE mit
  Modul CXK-1) unterstützt AlarmReceiver nicht.
- Ident.-Nr. wird **hexadezimal** eingegeben und auf 12 Stellen mit Nullen aufgefüllt – im Objekt denselben Wert
  eintragen (Reiter „SecurIP“ → Identifikator ändern). Erst- und Zweitweg nutzen dieselbe Ident.-Nr.
- INIT_KEY: in AlarmReceiver erzeugen, die 64 Hex-Zeichen als „AES-Schlüssel“ eintragen, **Prüfsumme in compasX mit
  der Anzeige in AlarmReceiver vergleichen** (Feld „Schlüssel prüfen“ zeigt die Prüfsumme eines eingegebenen
  Schlüssels). Weichen die Prüfsummen bei korrekt eingegebenem Schlüssel ab, beide Werte notieren – dann rechnet
  compasX mit einem anderen Verfahren.
- „Erstinbetriebnahme: Schlüssel verwenden = Ja“, Parametrierung senden.
- Port: frei wählbar, AlarmReceiver-Standard 4200 (Primärweg) / 4201 (Sekundärweg).
- Ab FW 31.xx sendet die ÜE feste 272-Byte-Blöcke – wird vom Empfänger verarbeitet.
- S2: Variante **„ÜZ (Ethernet-IP-1)“** verwenden. Bei „-2“ steht in der Adresserweiterung 02H (Befehl); AlarmReceiver
  wertet das nach Norm als Schaltausgang und speichert Gerätemeldungen statt Linienmeldungen.
- Testmeldung: „Übertragung als Testmeldung (Satztyp 0x40)“. Als 02H-Meldung mit eigener Adresse käme sie als
  normale Linienmeldung an und zählt nicht als Testmeldung.

## A – comXline allein (eigene Meldelinien)

### A1 SecurIP – Erstinbetriebnahme (klärt die offenen Punkte)

| # | Schritt | Erwartung | Ergebnis |
|---|---|---|---|
| A1.1 | In compasX Teilnehmer „VdS SecurIP (Ethernet-IP)“ anlegen. Format von **Identifikator** und **INIT_KEY** notieren (Länge, Hex/Dezimal, Gruppierung, Prüfziffer, wer erzeugt ihn?) | – | |
| A1.2 | Objekt in AlarmReceiver mit Protokoll SecurIP anlegen, Identifikator wie in compasX eintragen. INIT_KEY erzeugen und in compasX eingeben **oder** den von compasX erzeugten im Reiter „SecurIP“ eintragen | Prüfsumme wird akzeptiert | |
| A1.3 | ÜE verbinden lassen | Reiter „SecurIP“: „in Betrieb“, Datum der Erstinbetriebnahme; Meldungen: „Erstinbetriebnahme abgeschlossen“ | |
| A1.4 | Danach Verbindung mit MASTER_KEY | „Verbindung aufgebaut … SESSION_KEY AES-128/256“, Gerät und Uhrzeitabweichung sichtbar | |
| A1.5 | ÜE neu starten | Neuanmeldung ohne INIT_KEY | |

Fehlerbilder:
- „Unbekannter Identifikator XXXXXXXXXXXX“: Der Mitschnitt zeigt den empfangenen Identifikator in Hex. Mit der Eingabe
  in compasX vergleichen (Hex oder Dezimal? Laut Handbuch „max. 12 Stellen“, S. 16).
- „Sync Response nicht entschlüsselbar“: Die Meldung enthält eine **Diagnose** – passt der Schlüssel in umgekehrter
  Bytereihenfolge oder mit anderer IV-Bildung, steht das dort. Mitschnitt aufheben.

### A2 SecurIP – Meldungen

| # | Schritt | Erwartung | Adresse / Erw / Art laut Mitschnitt |
|---|---|---|---|
| A2.1 | ML1–8 je öffnen und schließen (real oder im compasX Online-Mode) | Auslösung/Rücksetzung je Linie, Quittung positiv | |
| A2.2 | Testmeldung (kurzes Routineintervall) | „Testmeldung“, Weg-Testzeit aktualisiert | |
| A2.3 | SVST bzw. NOK (Netz/Akku) | Gerätemeldung oder Linie | |
| A2.4 | Deckelkontakt (Sabotagelinie) | Sabotage | |
| A2.5 | Scharf/Unscharf über Meldelinie (Schaltschloss) | Scharf/Unscharf-Linie, Zeitfensterprüfung | |
| A2.6 | Ethernet an der ÜE ziehen | Wegausfall nach Überwachungszeit, nach Stecken Wiederherstellung | |
| A2.7 | AlarmReceiver beenden | ÜE: Zyklen (ca. 30 s, S. 28), dann „Teilnehmer nicht erreicht“ (STOE) | |

### A3 VdS 2465-S2 (Teilnehmer „ÜZ (Ethernet-IP-…)“)

| # | Schritt | Erwartung | Ergebnis |
|---|---|---|---|
| A3.1 | Unverschlüsselt, bedarfsgesteuert: Identnummer eintragen, Alarm auslösen | Meldung, Abbau mit FF | |
| A3.2 | Mit Schlüsselnummer + 32 Hex-Zeichen (S. 49), stehend | Verbindung „verschlüsselt (Schlüssel n)“. Bei Prüfsummenfehler zeigt die Meldung, ob die umgekehrte Bytereihenfolge passt – **eindeutigster Test der Schlüsselreihenfolge** | |
| A3.3 | A2.1–A2.6 wiederholen | wie SecurIP | |
| A3.4 | Bedeutung der Varianten „-1/-2/-effeff/-NC“ ermitteln | – | |

### A4 SecurIP – Erst- und Zweitweg

AlarmReceiver ordnet den Weg über den **Empfangsport** zu (4200 = Primärweg, 4201 = Sekundärweg). Die ÜE meldet ihren
Weg zusätzlich in Satz 61H. Passen Port und 61H nicht zusammen, steht im Mitschnitt „ÜE meldet Zweitweg, die Verbindung
kam aber auf dem Port des Primärwegs an“.

Vorbereitung:
- Im Objekt Übertragungsweg **Sekundär** aktivieren, stehend, Testintervall und „Testintervall bei Primärausfall“
  notieren. Port 4201 in der Firewall freigeben.
- compasX: im selben SecurIP-Teilnehmer Zweitweg mit **derselben Ident.-Nr.** und Zielport 4201 eintragen. Medium des
  Zweitwegs notieren (Ethernet oder GSM/LTE).
- Läuft der Zweitweg über Mobilfunk, muss AlarmReceiver aus dem Mobilfunknetz erreichbar sein (öffentliche IP mit
  Portweiterleitung 4201 oder privater APN). Sonst den Zweitweg zunächst ebenfalls über Ethernet testen.

| # | Schritt | Erwartung | Ergebnis |
|---|---|---|---|
| A4.1 | Parametrierung senden | Zweite Verbindung „Sekundärweg“ mit SESSION_KEY, **ohne** neue Erstinbetriebnahme (gleicher MASTER_KEY). 61H = „Zweitweg, stehend“ | |
| A4.2 | Beide Wege stehen lassen (≥ 2 Überwachungszeiten) | Beide Verbindungen bleiben, keine ersetzt die andere. Testmeldungen je Weg, Weg-Testzeit je Weg aktualisiert | |
| A4.3 | Linie auslösen | Über welchen Weg kommt die Meldung? Kommt sie doppelt (auf beiden Wegen)? Notieren | |
| A4.4 | Erstweg unterbrechen (Ethernet ziehen bzw. Port 4200 in der Firewall sperren) | Primärweg gestört nach Überwachungszeit, Sekundärweg nun mit „Testintervall bei Primärausfall“. ÜE meldet Störung Übertragungsweg über den Zweitweg (Adr 0/Erw 10, Art 34?) | |
| A4.5 | Linie auslösen, während Erstweg gestört | Meldung über Zweitweg, Quittung positiv | |
| A4.6 | Erstweg wiederherstellen | Primärweg wieder in Betrieb, Rücksetzung Störung (Bit 7), Sekundärweg zurück auf normales Testintervall | |
| A4.7 | Zweitweg unterbrechen (Port 4201 sperren / Antenne ab) | Sekundärweg gestört. ÜE meldet über den Erstweg „Fehler Übertragung Zweitweg“ bzw. Art 34 – Belegung notieren | |
| A4.8 | Beide Wege unterbrechen, dann einzeln wiederherstellen | „Gesamtausfall“, danach Wiederherstellung je Weg | |
| A4.9 | Optional: dasselbe mit S2 (Ports 4100/4101) | wie A4.1–A4.6 | |

## B – comXline an einer EMA

Die Belegung bestimmt hier die EMZ: Bei Anbindung über **com2BUS** werden die Anwahlfolgen in der EMZ-Parametrierung
zugeordnet (S. 32, 67), mit Klartext (Satz 54H). Bei Parallelanbindung über S1/ST19 gilt die Belegung der ÜE (S. 61).

| # | Schritt | Erwartung | Adresse / Bereich / Erw / Art |
|---|---|---|---|
| B1 | Parallel über S1: Einbruch, Überfall, Sabotage, Störung, Scharf/Unscharf | wie A2, keine Klartexte | |
| B2 | com2BUS (complex/hiplex): dieselben Ereignisse | Adressen/Bereiche aus der EMZ, Klartext Melder-/Transpondername | |
| B3 | Mehrere Bereiche scharf/unscharf | Zuordnung Bereich → Linie dokumentieren | |
| B4 | Sammelmeldungen, Rücksetzung, Revision | Verhalten notieren | |
| B5 | com2BUS trennen | Störungsmeldung der ÜE | |
| B6 | Status/Blockstatus (20H/26H) nach Wiederanlauf | Linienzustände werden abgeglichen | |

B jeweils mit SecurIP (vorhandener MASTER_KEY) und S2 durchführen. Abweichungen gegenüber A in der Spalte festhalten –
daraus ergibt sich, ob die Linienkonfiguration je Anbindungsart unterschiedlich angelegt werden muss.

## Rückmeldung

Für die Auswertung: Mitschnittdatei(en) unter „Empfang“ herunterladen (enthalten keine Schlüssel, aber
Meldungsinhalte), dazu Fotos/Screenshots der compasX-Masken für Identifikator und INIT_KEY.

## Ergebnisse 03.10.2026 – comXline 1516 GSM, FW 33.77, allein (Teil A)

| Test | Ergebnis |
|---|---|
| A1 SecurIP Erstinbetriebnahme | i. O. nach Korrektur: CBC-Verkettung **je Richtung** (vorher gekreuzt angenommen). Schlüssel-Bytereihenfolge und IV-Bildung wie angenommen. INIT_KEY-Prüfsumme zeigt compasX mit niederwertigem Byte zuerst. SESSION_KEY von der ÜE als AES-128 angefordert. |
| A2 SecurIP Meldungen | i. O. Adresse = ML-Nummer, GMA 0, Bereich 0, Erw 01; Meldungsart wie in compasX parametriert; Text 54H bei jeder Meldung. Testmeldung als 02H (Adr 0, Erw 10, Art 02). ÜE-Störungen auf Adr 0/Erw 10: Netz 32, Akku 33, Übertragungsweg 34 (Bit 7 = Rücksetzung). Zusätzlich 55H, 57H, 59H (MAC/IMEI/SIM), 61H. |
| A3.1 S2 unverschlüsselt, stehend | i. O. nach Korrektur: ÜE hängt FF an jede Datensendung und sendet weiter – bei stehender Verbindung kein Abbau mehr. Blockstatus 24H mit Startadresse 0 = ab ML1 (vorher um eins verschoben). Neustart als 02H Art 53, Testmeldung als 40H. |
| A3.2 S2 verschlüsselt (Schlüsselnummer 1) | i. O. beim ersten Versuch – Schlüssel-Bytereihenfolge bestätigt. |
| Linie 0 (Störungen ÜE) | i. O. |

Verbindungsabbrüche während des Tests stammten von Parametrieränderungen (Neustart der ÜE).

## Ergebnisse 04.10.2026 – SecurIP Erst- und Zweitweg (A4), Zweitweg über Mobilfunk

Erstweg Ethernet (Port 4200), Zweitweg LTE über öffentliche IP mit Portweiterleitung (Port 4201).

| Test | Ergebnis |
|---|---|
| A4.1 Anmeldung Zweitweg | i. O. Gleicher MASTER_KEY, keine neue Erstinbetriebnahme. 61H: Erstweg `900101` (TCP/IP leitungsgebunden, stehend), Zweitweg `910201` (TCP/IP Funk, stehend) – passt zum Port, keine Warnung. Neue Mobilfunk-IP nach Neustart der ÜE problemlos. |
| A4.2 Beide Wege stehend | i. O. Beide Verbindungen parallel, keine ersetzt die andere. Testmeldung je Weg (Art 02). |
| A4.3 Meldung bei zwei stehenden Wegen | i. O. (09:39–09:41) ML1–8, Scharf/Unscharf, Störung Akku nur über den Erstweg, keine Doppelmeldungen. Ereignisnummern lückenlos (E3–E20). Bei gestörtem Erstweg springt die Ereignisnummer je Meldung um 2 – die ÜE zählt den vergeblichen Versuch auf dem Erstweg mit. Der Zweitweg führt bei stehendem Erstweg nur eigene Testmeldungen. |
| A4.4 Erstweg gestört | i. O. ÜE meldet über den Zweitweg Adr 0/Erw 10 **Art 34**, Text 54H „Störung Ethernet“ – noch bevor AlarmReceiver den Primärweg als ausgefallen erkennt. Sekundärweg danach mit „Testintervall bei Primärausfall“ (90 s) überwacht. Die ÜE sendet dann Testmeldungen etwa jede Minute über den Zweitweg. |
| A4.5 Meldungen über Zweitweg | i. O. ML1–8: Einbruch, Sabotage, Überfall, Meldung, Scharf/Unscharf, alle positiv quittiert, Weg „Sekundär“. |
| A4.6 Erstweg zurück | i. O. Rücksetzung Art B4 „Ethernet okay“ über Zweitweg, danach Neuanmeldung Erstweg. |
| A4.7 Zweitweg gestört | i. O. (09:44, Zweitweg nach Neustart der AE noch nicht verbunden): ÜE meldet über den Erstweg **Art 34**, Text „Störung Mobilfunk“, Rücksetzung B4 „Mobilfunk okay“. Die Meldung pendelte dreimal, bis der Zweitweg um 09:46 stand – „okay“ heißt also nicht, dass die Verbindung zur AE steht. Früherer Versuch: um 09:13:42 brach der Zweitweg ab, 4 s später baute die ÜE auch den Erstweg ab und startete neu. Eine Meldung über den Ausfall des Zweitwegs auf dem Erstweg kam nicht. |
| A4.8 Gesamtausfall | Meldung „Gesamtausfall“ erzeugt. **Auffällig:** 09:11:08 „Testmeldung ausgeblieben (Intervall 90 s) – Gesamtausfall“, obwohl der Zweitweg stand und jedes Poll beantwortet wurde. Die ÜE sendete in dieser Phase keine Testmeldungen über den Zweitweg (vor der Umparametrierung um 09:13). Ursache: Im Objekt war das S2-Verhalten eingestellt (Testintervall 90 s bei Primärausfall). Bei SecurIP gelten stattdessen Abfragezyklus und Überwachungszeit des Erstwegs für den Zweitweg (VdS 2465-2 8.6), die Testmeldungen bleiben unverändert – seit 1525e29 so umgesetzt. |
| Störung Akku | Art 33 „Störung Akku“ über Zweitweg, Rücksetzung B3 über den wiederhergestellten Erstweg. Linie 0 zeigt korrekt „weiterhin 1 Störung(en) aktiv“. |

| A4.4 erneut mit 1525e29 (09:52), Ausfalltestmeldung der ÜE abgeschaltet | i. O. 0,5 s nach Abbruch des Erstwegs pollt AlarmReceiver den Zweitweg mit den Zeiten des Erstwegs. Kein Wechsel des Testintervalls, kein falscher Gesamtausfall, Zweitweg bleibt stabil. |

Art 34 unterscheidet nicht nach Weg; welcher Weg gestört ist, steht nur im Text 54H.

## Ergebnisse 04.10.2026 – comXline 3516-2 GSM (FW 32.75) an complex, com2BUS, S2 verschlüsselt (Teil B)

| Test | Ergebnis |
|---|---|
| Verbindung | i. O. Stehend, Schlüssel 1000, FF bei stehender Verbindung ohne Abbau. Neustart als Zentrale 02H Art 53, Testmeldung 40H. |
| B2 Ereignisse | i. O. Sabotage (Adr 5, „DK-Zentrale“), Einbruch (Adr 3, „BWM EMZ“), Überfall (Adr 2, „ueFT Tresor“), Brand (Adr 1, „Brandalarm“), Akkustörung Zentrale (Adr 0, Art 33/B3) – jeweils Bereich 1, Erw 01, Klartext 54H aus der EMZ. |
| Mehrfachauslösung | i. O. Drei Überfallmeldungen mit eigenem Zähler, jede gespeichert und benachrichtigt. Ob eine Linie erneut meldet, regelt die EMZ (Alarmwiederholung); AlarmReceiver verarbeitet jede Meldung und filtert keine Wiederholungen. |
| Unscharf unter Bedrohung | „US+A“: Unscharf und Überfall in derselben Sekunde mit gleichem Text. |
| B3 Scharf/Unscharf | i. O. Bereich = Sicherungsbereich, Scharf/Unscharf über Transponder auf Adr 7 („Transp. ECF4A“). Die Meldung auf Adr 1 („Berechtigung 002“, 11:15) entstand vor der Konfiguration der Aufschaltung und gehört nicht zum Test. Scharf/Unscharf-Meldungen mit Bereich > 0 werden der Scharf/Unscharf-Linie des gleichnamigen Sicherungsbereichs (bzw. der bereichsübergreifenden) zugeordnet, nie einer Linie anderer Art – Grundlage für mehrere Sicherungsbereiche. |
| B6 Blockstatus | 24H wird jeder Meldung angehängt (Bits je Adresse, ohne Meldungsart). Keine Überschneidung beobachtet; der Zustandsabgleich bleibt an. Falls sich bei einer Parametrierung Adressen verschiedener Meldungsarten überschneiden, lässt er sich in den Stammdaten abschalten. |

Folgerung: Bei der EMZ kommt der Sicherungsbereich im Bereichsfeld; Scharf/Unscharf wird je Sicherungsbereich zugeordnet. Mehrere Sicherungsbereiche (SB 2) noch zu testen.
