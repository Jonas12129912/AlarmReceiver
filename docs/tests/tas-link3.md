# Praxistest TAS-Link III (TLIII-IP/MOBILE)

## Ergebnisse 04.10.2026 – FW 8.93.11, VdS-SecurIP, Erstweg Ethernet / Zweitweg Mobilfunk

| Test | Ergebnis |
|---|---|
| Erstinbetriebnahme | i. O. INIT_KEY aus AlarmReceiver, MASTER_KEY übernommen (12:18 UTC), Neuverbindung mit MASTER_KEY. |
| Anmeldung | i. O. Sync mit AES-256 (MASTER_KEY), die ÜE fordert SESSION_KEY AES-128 an. 57H: „TAS Moenchengladbach TLIII-IP/MOBILE (SN 00465049, FW 8.93.11)“. Kein 59H; Klartext 54H erst nach Parametrierung (siehe unten). |
| Erst-/Zweitweg | i. O. 61H Erstweg `900101` (leitungsgebunden, stehend) auf 4200, Zweitweg `910201` (Funk, stehend) auf 4201. Beide Wege parallel stehend, Testmeldung je Weg. |
| Meldungen | i. O. GMA 0, Bereich 0, Adresse = Eingang, Erw 01: Adr 1 Meldung (00/80), Adr 2 Überfall (21/A1), Adr 3 und 4 Einbruch (22/A2), Adr 5 Sabotage (23/A3), Adr 6 Störung (30/B0) als Eingang, Adr 7 und 8 Scharf/Unscharf (61/E1). Alle positiv quittiert. |
| Service Request | Kreuzt gelegentlich unser Poll – wird verworfen, die Meldung folgt im nächsten Zyklus. |
| Uhrzeit | **Abweichung:** Die ÜE übernimmt die Uhrzeit der AE (50H, VdS 2465-2 6.9) nicht, sie geht konstant ca. 175 s nach – auch nach Neustart. Zeitquelle in der TAS-Parametrierung prüfen. |
| Neustart | Beide Wege bauen ab; Erstweg nach ca. 14 s, Zweitweg (Mobilfunk) nach ca. 70 s wieder da. Ausfall eines Wegs = Störung, kein Gesamtausfall. |
| Klartext 54H | i. O. nach Parametrierung: Text je Eingang („Einbruch“, „Sabotage“, „Störungsmeldung“, „Überfall“, „Alarm“); Scharf/Unscharf-Eingänge senden für beide Zustände denselben Text („scharf“). |
| Wiederholung | Bricht die Mobilfunkverbindung nach unserer Quittung ab, wiederholt die ÜE die Meldung mit **gleichem Ereigniszähler**, auch über den Erstweg (Sabotage Ereignis 42, Meldung Ereignis 27). AlarmReceiver verarbeitet seitdem gleiche Zähler mit gleichem Inhalt innerhalb von 15 min nur einmal (Zähler 0 ausgenommen). |

Offen: Linien anlegen (Vorschläge im Reiter „Meldelinien“), Ausfall einzelner Wege gezielt testen, Uhrzeit nach Umstellung der Zeitquelle.
