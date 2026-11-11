# Push-Benachrichtigungen für die App einrichten

Ab Version 1.0.8 kann der AlarmReceiver Alarme als Push-Benachrichtigung an die Android-App senden, auch wenn die App
geschlossen ist. Die Zustellung läuft über **Firebase Cloud Messaging** (FCM) von Google.

Dafür braucht jede Installation ein **eigenes Firebase-Projekt**. Die App muss mit der Konfiguration dieses Projekts
gebaut werden, und der Server braucht den Schlüssel eines Dienstkontos aus demselben Projekt. Beides ist persönliches
Material und gehört **nicht** ins Repository (die `.gitignore` schließt es aus). Wer kein Firebase-Projekt einrichtet,
baut und betreibt AlarmReceiver und App wie bisher, nur ohne Push.

## Was gepusht wird

- Nur „rote“ Meldungen, nur beim **Auslösen** (keine Rücksetzungen): Überfall, Einbruch, Sabotage, Brand, Wasser, Gas,
  sonstige Alarmlinie, Ausfall aller Übertragungswege, Zeitfensterverletzung.
- Welche davon, stellt jeder Nutzer in der App je Dienst ein. **Voreinstellung: Überfall, Einbruch, Sabotage.**
- Unabhängig von den Benachrichtigungsregeln (E-Mail/SMS): keine Verzögerung, kein Sammeln. Gesendet wird an alle Geräte,
  deren Benutzer aktiv ist, „App erlaubt“ hat und Push für diesen Dienst eingeschaltet hat.
- Die App bleibt **nur lesend**: keine Quittierung aus der App.
- Wird eine Benachrichtigung nicht innerhalb von **einer Stunde** zugestellt, wird sie verworfen. Ein späterer Alarm-Push
  nützt niemandem mehr.

Push ist eine Zusatzinformation und **kein Ersatz** für eine normgerechte Alarmweiterleitung. Die Zustellung hängt von
Google, dem Mobilfunknetz und den Energiespar-Einstellungen des Telefons ab.

## Datenschutz

Beim Einschalten erzeugt die App je Dienst einen zufälligen Schlüssel (AES-256) und übermittelt ihn über die
verschlüsselte App-Verbindung an den Dienst. Der Dienst verschlüsselt jeden Push-Inhalt (Objekt, Linie, Meldungsart,
Zeit) mit diesem Schlüssel (AES-GCM); erst die App entschlüsselt ihn auf dem Gerät. Google sieht nur das Chiffrat, eine
zufällige Kennung der Verbindung und das Registrierungstoken des Geräts.

Die App startet Firebase erst, wenn Push für einen Dienst eingeschaltet wird, und schaltet es wieder ab, wenn kein Dienst
mehr Push nutzt. Google Analytics ist abgeschaltet.

## Was ist geheim?

| Datei | Wohin | Geheim? |
| --- | --- | --- |
| Dienstkonto-Schlüssel (`<projekt>-firebase-adminsdk-….json`) | nur in den AlarmReceiver hochladen (Administration → App) | **Ja.** Damit kann jeder Benachrichtigungen an alle Geräte mit deiner App senden. Nach dem Hochladen löschen oder sicher verwahren. |
| `google-services.json` | beim Bauen der App, außerhalb des Repositorys | Nicht im eigentlichen Sinn (steckt in jeder gebauten APK), aber persönlich – nicht veröffentlichen. |
| Signaturschlüssel der App | wie bisher `%USERPROFILE%\.android-signing\alarmreceiver` | **Ja.** |

Der Server speichert den Dienstkonto-Schlüssel verschlüsselt (wie SMTP- und SMS-Passwörter) und zeigt ihn nie wieder an.

## Einrichtung Schritt für Schritt

### 1. Firebase-Projekt anlegen

1. <https://console.firebase.google.com> öffnen und mit einem Google-Konto anmelden.
2. **Projekt hinzufügen**, Namen vergeben (z. B. `alarmreceiver-push`). **Google Analytics ausschalten**, es wird nicht
   gebraucht. Der kostenlose Tarif (Spark) genügt; FCM ist kostenlos.

### 2. Android-App im Projekt registrieren und `google-services.json` holen

1. Im Projekt auf **Android** („App hinzufügen“) klicken.
2. **Android-Paketname:** `de.tikayevent.alarmreceiver`. Wer die App mit einer eigenen `ApplicationId` baut, trägt
   diese ein. Spitzname beliebig; das SHA-1-Zertifikat wird für Push nicht gebraucht.
3. **`google-services.json` herunterladen.** Die weiteren Schritte des Assistenten (Gradle-Plugin, SDK einbinden)
   überspringen, das erledigt das App-Projekt bereits.
4. Die Datei ablegen unter
   `%USERPROFILE%\.android-signing\alarmreceiver\google-services.json`
   (neben dem Signaturschlüssel; anderer Ort: Umgebungsvariable `ALARMRECEIVER_PUSH_DIR` auf den Ordner setzen).

### 3. App bauen

```bash
dotnet publish app/AlarmReceiver.App/AlarmReceiver.App.csproj -f net10.0-android -c Release
```

Der Build meldet `Push: Firebase-Konfiguration aus … eingebunden.` Steht dort `keine google-services.json`, liegt die
Datei nicht am erwarteten Ort, und die App wird ohne Push gebaut. Die App zeigt das dann auf der Push-Seite an.

### 4. Dienstkonto-Schlüssel erzeugen und im AlarmReceiver hinterlegen

1. In der Firebase-Konsole: Zahnrad → **Projekteinstellungen → Dienstkonten → Neuen privaten Schlüssel generieren**.
   Es wird eine JSON-Datei heruntergeladen.
2. Im AlarmReceiver als Administrator: **Administration → App → Push-Benachrichtigungen → Dienstkonto-Datei hochladen**.
   Die Seite zeigt danach das Firebase-Projekt an.
3. Die heruntergeladene Datei löschen oder sicher verwahren (z. B. im Passwortmanager).

Die „Firebase Cloud Messaging API (V1)“ ist in neuen Projekten eingeschaltet. Falls der Versand mit „Berechtigung“ oder
403 scheitert: Projekteinstellungen → Cloud Messaging prüfen, ob die API aktiviert ist.

### 5. In der App einschalten

1. App installieren (bzw. aktualisieren), Reiter **Dienste**.
2. Beim gewünschten Dienst auf **„Push: aus“** tippen.
3. Meldungsarten wählen und **„Übernehmen“**. Ab Android 13 fragt das Telefon einmal, ob die App Benachrichtigungen
   anzeigen darf.
4. **„Testbenachrichtigung senden“**: Nach wenigen Sekunden erscheint eine Benachrichtigung.

Ein Administrator kann unter Administration → App ebenfalls eine Testbenachrichtigung an ein Gerät schicken. Versand
und Fehler stehen unter **Benachrichtigungen** (Kanal „Push (App)“).

**Ton** (auf der Push-Seite, gilt für alle Dienste):

- **Alarmton** – dieselben Töne wie in der Weboberfläche: Sirene für Alarme, zweimal drei kurze hohe Töne für
  Zeitfensterverletzungen. Folgt der Benachrichtigungslautstärke (bei lautlos stumm).
- **Alarmton auch bei lautlos** – über die Weckerlautstärke; klingelt auch, wenn das Telefon lautlos ist.
- **Stumm** – nur Anzeige und Vibration.

Technisch ist jede Tonwahl ein eigener Android-Benachrichtigungskanal („Alarme“, „Alarme (auch bei lautlos)“,
„Zeitfensterverletzungen …“, „Alarme (stumm)“), weil Android den Ton eines Kanals nachträglich nicht ändern lässt. Ob
Alarme auch bei „Nicht stören“ durchkommen, stellt man je Kanal in Android ein: Einstellungen → Apps → AlarmReceiver →
Benachrichtigungen. Die Tondateien erzeugt `tools/render-alarm-sounds.py` aus den Tonfolgen der Weboberfläche.

## Schlüssel wechseln oder widerrufen

- **Dienstkonto-Schlüssel:** In der Google Cloud Console (IAM → Dienstkonten → `firebase-adminsdk-…` → Schlüssel) den
  alten Schlüssel löschen, in Firebase einen neuen erzeugen und im AlarmReceiver hochladen. Die Geräte müssen nichts tun.
- **Anderes Firebase-Projekt:** neue `google-services.json`, App neu bauen und installieren, neue Dienstkonto-Datei
  hochladen und Push in der App einmal aus- und wieder einschalten.

## Fehlerbilder

| Anzeige | Ursache und Abhilfe |
| --- | --- |
| App: „ohne Firebase-Konfiguration gebaut“ | `google-services.json` lag beim Bauen nicht am erwarteten Ort (Schritt 2–3). |
| App: „Der Dienst ist nicht für Push eingerichtet“ | Dienstkonto-Datei fehlt (Schritt 4). |
| „…mit dem Firebase-Projekt X gebaut, dieser Dienst ist für Y eingerichtet“ | App und Server gehören zu verschiedenen Projekten. Push geht nur, wenn beide aus demselben Projekt stammen. |
| „Das Gerät ist bei Firebase nicht mehr registriert“ | App deinstalliert oder Daten gelöscht. Der Dienst meldet das Gerät für Push ab; in der App Push neu einschalten. |
| „Anmeldung des Firebase-Dienstkontos abgelehnt“ | Schlüssel widerrufen oder Projekt gelöscht: neue Dienstkonto-Datei hochladen. |
| Benachrichtigung kommt verspätet oder gar nicht | Energiesparfunktionen des Herstellers (App von der Akku-Optimierung ausnehmen), keine Google-Play-Dienste auf dem Gerät (z. B. Huawei, Custom ROMs ohne Play-Dienste), kein Netz. |

Status und Fehler des Push-Versands zeigen auch `/health` („Push-Versand (App)“) und die Übersicht, sobald
Benachrichtigungen wiederholt oder verworfen werden.

## Grenzen

- **iOS** ist vorbereitet (Datenformat, Verschlüsselung), aber noch nicht umgesetzt. Dafür braucht es Apples Push-Dienst
  (APNs) und einen Mac zum Bauen.
- Ein Gerät, dessen App 180 Tage lang nicht geöffnet wurde, löscht der Dienst wie bisher, und damit auch seine
  Push-Registrierung. Beim Öffnen frischt die App die Registrierung jedes Mal auf.
