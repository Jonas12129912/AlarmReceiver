"""
Erzeugt die Benachrichtigungstöne der App aus denselben Tonfolgen wie die Weboberfläche
(AlarmReceiver/wwwroot/sound.js): Alarm = Zweiklang-Sirene, Zeitfenster = zweimal drei kurze hohe Töne.

    python tools/render-alarm-sounds.py

Ergebnis: app/AlarmReceiver.App/Platforms/Android/Resources/raw/alarm_siren.wav und alarm_arm.wav
(44,1 kHz, 16 Bit, mono). Bei Änderungen in sound.js hier nachziehen.
"""
import math
import os
import struct
import wave

RATE = 44100
OUT = os.path.join(os.path.dirname(__file__), "..", "app", "AlarmReceiver.App", "Platforms", "Android", "Resources", "raw")

# wie sound.js: [Frequenz Hz, Dauer s, Pause s]; Pegel für das Telefon angehoben (Browser: 0,18 bzw. 0,3)
SIREN = ([[880, .25, 0], [660, .25, 0]] * 4, "square", 0.45)
ARM = ([[1200, .12, .08], [1200, .12, .08], [1200, .12, .35], [1200, .12, .08], [1200, .12, .08], [1200, .12, 0]], "sine", 0.8)


def wave_value(kind: str, freq: float, t: float) -> float:
    if kind == "sine":
        return math.sin(2 * math.pi * freq * t)
    # bandbegrenztes Rechteck (ungerade Obertöne bis 10 kHz), klingt wie der Browser-Oszillator ohne Aliasing
    value, k = 0.0, 1
    while freq * k < 10000:
        value += math.sin(2 * math.pi * freq * k * t) / k
        k += 2
    return value * 4 / math.pi


def render(steps, kind, volume):
    samples = []
    for freq, dur, gap in steps:
        n = int(dur * RATE)
        for i in range(n):
            t = i / RATE
            # Hüllkurve wie sound.js: 10 ms ein-, 20 ms ausblenden
            env = min(1.0, t / 0.01, (dur - t) / 0.02)
            samples.append(volume * env * wave_value(kind, freq, t))
        samples.extend([0.0] * int(gap * RATE))
    samples.extend([0.0] * int(0.05 * RATE))
    return samples


def write(name, samples):
    os.makedirs(OUT, exist_ok=True)
    path = os.path.join(OUT, name)
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(b"".join(struct.pack("<h", int(max(-1.0, min(1.0, s)) * 32767)) for s in samples))
    print(os.path.normpath(path))


write("alarm_siren.wav", render(*SIREN))
write("alarm_arm.wav", render(*ARM))
