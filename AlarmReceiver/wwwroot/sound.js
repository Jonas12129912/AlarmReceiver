// Akustische Signale der Weboberfläche (WebAudio, ohne Audiodateien).
// Browser erlauben Töne erst nach einer Benutzeraktion: Der Schalter in der Kopfzeile bzw. der erste Klick
// auf der Seite gibt die Ausgabe frei. Die Einstellung „Ton an“ gilt je Browser.
window.arSound = (() => {
    const storageKey = "alarmreceiver-sound";
    let ctx = null;

    function enabled() {
        try { return localStorage.getItem(storageKey) === "1"; } catch { return false; }
    }

    function unlock() {
        try {
            if (!ctx) ctx = new (window.AudioContext || window.webkitAudioContext)();
            if (ctx.state === "suspended") ctx.resume();
        } catch { /* kein WebAudio */ }
    }

    // Folge von [Frequenz Hz, Dauer s, Pause s]
    function sequence(steps, wave, volume) {
        unlock();
        if (!ctx) return;
        let t = ctx.currentTime + 0.02;
        for (const [freq, dur, gap] of steps) {
            const osc = ctx.createOscillator();
            const gain = ctx.createGain();
            osc.type = wave;
            osc.frequency.value = freq;
            gain.gain.setValueAtTime(0, t);
            gain.gain.linearRampToValueAtTime(volume, t + 0.01);
            gain.gain.setValueAtTime(volume, t + dur - 0.02);
            gain.gain.linearRampToValueAtTime(0, t + dur);
            osc.connect(gain).connect(ctx.destination);
            osc.start(t);
            osc.stop(t + dur);
            t += dur + gap;
        }
    }

    const patterns = {
        // Alarm: Zweiklang-Sirene, ca. 2 s
        alarm: () => sequence([[880, .25, 0], [660, .25, 0], [880, .25, 0], [660, .25, 0], [880, .25, 0], [660, .25, 0], [880, .25, 0], [660, .25, 0]], "square", .18),
        // Unerlaubte Scharf/Unscharf-Schaltung bzw. Zeitfensterverletzung: zweimal drei kurze hohe Töne
        arm: () => sequence([[1200, .12, .08], [1200, .12, .08], [1200, .12, .35], [1200, .12, .08], [1200, .12, .08], [1200, .12, 0]], "sine", .3),
        // Störung: zwei weiche fallende Töne
        fault: () => sequence([[620, .35, .1], [440, .5, 0]], "triangle", .3),
    };

    document.addEventListener("click", () => { if (enabled()) unlock(); }, { capture: true });

    return {
        enabled,
        // Liefert true, wenn Töne tatsächlich ausgegeben werden können.
        ready: () => enabled() && !!ctx && ctx.state === "running",
        setEnabled(on) {
            try { localStorage.setItem(storageKey, on ? "1" : "0"); } catch { /* ohne Speicher nur für diese Seite */ }
            if (on) { unlock(); patterns.fault(); }
            return on;
        },
        play(kind) {
            if (!enabled() || !patterns[kind]) return false;
            patterns[kind]();
            return true;
        },
        test: kind => patterns[kind] && patterns[kind](),
    };
})();
