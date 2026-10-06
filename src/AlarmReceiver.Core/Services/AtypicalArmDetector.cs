using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Erkennt atypische Schaltfolgen je Objekt und Scharf/Unscharf-Linie (Sicherungsbereich):
/// <list type="bullet">
/// <item>Scharfschaltung: scharf → nach mehr als 1 und weniger als 60 Minuten unscharf → nach weniger als 30 Minuten erneut scharf.</item>
/// <item>Unscharfschaltung: unscharf → nach mehr als 1 und weniger als 60 Minuten scharf → nach weniger als 60 Minuten erneut unscharf.</item>
/// </list>
/// Wiederholte Meldungen desselben Zustands zählen nicht als Wechsel; maßgeblich ist der Empfangszeitpunkt.
/// </summary>
public static class AtypicalArmDetector
{
    public static readonly TimeSpan MinFirstPhase = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxFirstPhase = TimeSpan.FromMinutes(60);
    public static readonly TimeSpan MaxReArm = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxReDisarm = TimeSpan.FromMinutes(60);

    /// <summary>Längste mögliche Dauer einer Folge (Vorlauf/Nachlauf beim Laden eines Zeitraums).</summary>
    public static readonly TimeSpan MaxSpan = MaxFirstPhase + MaxReDisarm;

    public readonly record struct ArmEvent(long Id, int? SiteId, int? LineNumber, bool Armed, DateTime ReceivedUtc);

    /// <summary>Ids aller Meldungen, die zu einer atypischen Folge gehören (<paramref name="arm"/>: Scharf- bzw. Unscharfschaltung).</summary>
    public static HashSet<long> Find(IEnumerable<ArmEvent> events, bool arm)
    {
        var result = new HashSet<long>();
        var maxSecond = arm ? MaxReArm : MaxReDisarm;
        foreach (var group in events.GroupBy(e => (e.SiteId, e.LineNumber)))
        {
            // nur Zustandswechsel
            var changes = new List<ArmEvent>();
            foreach (var e in group.OrderBy(e => e.ReceivedUtc).ThenBy(e => e.Id))
                if (changes.Count == 0 || changes[^1].Armed != e.Armed) changes.Add(e);

            for (int i = 0; i + 2 < changes.Count; i++)
            {
                var (a, b, c) = (changes[i], changes[i + 1], changes[i + 2]);
                if (a.Armed != arm) continue;
                var first = b.ReceivedUtc - a.ReceivedUtc;
                var second = c.ReceivedUtc - b.ReceivedUtc;
                if (first > MinFirstPhase && first < MaxFirstPhase && second < maxSecond)
                {
                    result.Add(a.Id);
                    result.Add(b.Id);
                    result.Add(c.Id);
                }
            }
        }
        return result;
    }
}
