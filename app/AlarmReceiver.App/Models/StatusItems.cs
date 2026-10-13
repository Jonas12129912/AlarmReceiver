using AlarmReceiver.AppContracts;

namespace AlarmReceiver.App.Models;

/// <summary>Zustandsfarben wie in der Weboberfläche.</summary>
public static class StatusColors
{
    public static readonly Color Red = Color.FromArgb("#DC2626");
    public static readonly Color RedBg = Color.FromArgb("#FDE8E8");
    public static readonly Color RedTint = Color.FromArgb("#FFF7F7");
    public static readonly Color Green = Color.FromArgb("#16A34A");
    public static readonly Color Yellow = Color.FromArgb("#EAB308");
    public static readonly Color YellowBg = Color.FromArgb("#FEF9C3");
    public static readonly Color YellowTint = Color.FromArgb("#FFFDF0");
    public static readonly Color YellowText = Color.FromArgb("#422006");
    public static readonly Color AmberBg = Color.FromArgb("#FEF3C7");
    public static readonly Color Blue = Color.FromArgb("#2563EB");
    public static readonly Color Text = Color.FromArgb("#1F2933");
    public static readonly Color Muted = Color.FromArgb("#6B7280");
    public static readonly Color Card = Colors.White;

    public static bool IsRed(AppSeverity s) => s is AppSeverity.Alarm or AppSeverity.ArmViolation;

    public static Color Of(AppSeverity s) => IsRed(s) ? Red : s == AppSeverity.Fault ? Yellow : Green;
}

/// <summary>Linienlampe: Nummer, bei Scharf/Unscharf-Linien mit Vorhängeschloss (geschlossen = scharf).</summary>
public sealed class LineItem
{
    public LineItem(AppLineStatus l)
    {
        Number = l.Number.ToString();
        IsArm = l.State is AppLineState.Armed or AppLineState.Disarmed;
        Armed = l.State == AppLineState.Armed;
        var color = l.State == AppLineState.Active && l.Severity == AppSeverity.Normal
            ? StatusColors.Blue                                   // ausgelöste allgemeine Meldung
            : StatusColors.Of(l.Severity);
        if (l.State == AppLineState.Disarmed && !StatusColors.IsRed(l.Severity))
        {
            Fill = Colors.White;
            Foreground = color;
            Stroke = color;
        }
        else
        {
            Fill = color;
            Foreground = l.Severity == AppSeverity.Fault ? StatusColors.YellowText : Colors.White;
            Stroke = color;
        }
        Opacity = l.Known ? 1 : 0.6;
        Description = $"Linie {l.Number} ({l.Type}){(string.IsNullOrWhiteSpace(l.Text) ? "" : $": {l.Text}")}";
        State = l.State switch
        {
            AppLineState.Armed => "scharf",
            AppLineState.Disarmed => "unscharf",
            AppLineState.Active => "ausgelöst",
            _ => "Ruhe",
        } + (l.ArmViolation ? " – Zeitfensterverletzung" : "");
        LastChange = l.LastChangeUtc is { } t ? t.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") : "noch keine Meldung";
        Area = l.Area;
    }

    public string Number { get; }
    public bool IsArm { get; }
    public bool Armed { get; }
    public bool ShowClosedLock => IsArm && Armed;
    public bool ShowOpenLock => IsArm && !Armed;
    public Color Fill { get; }
    public Color Foreground { get; }
    public Color Stroke { get; }
    public Brush StrokeBrush => new SolidColorBrush(Stroke);
    public Brush ForegroundBrush => new SolidColorBrush(Foreground);
    public double Opacity { get; }
    public string Description { get; }
    public string State { get; }
    public string LastChange { get; }
    public string? Area { get; }

    /// <summary>Für die gemeinsame Lampenvorlage an Stellen mit einem einzelnen Element.</summary>
    public IReadOnlyList<LineItem> AsList => [this];
}

/// <summary>Lampe eines Übertragungswegs (P/S); hohl bei stehender Verbindung ohne Verbindung.</summary>
public sealed class PathItem
{
    public PathItem(AppPathStatus p)
    {
        Label = p.Role == AppPathRole.Primary ? "P" : "S";
        var color = StatusColors.Of(p.Severity);
        var hollow = p.Standing && !p.Connected;
        Fill = hollow ? Colors.White : color;
        Foreground = hollow ? color : (p.Severity == AppSeverity.Fault ? StatusColors.YellowText : Colors.White);
        Stroke = color;
        Name = p.Role == AppPathRole.Primary ? "Primärweg" : "Sekundärweg";
        var details = new List<string> { p.Standing ? "stehend" : "bedarfsgesteuert" };
        if (p.Encrypted) details.Add("verschlüsselt");
        if (p.Standing) details.Add(p.Connected ? "Verbindung besteht" : "keine Verbindung");
        Details = string.Join(", ", details);
        State = p.Failed ? $"GESTÖRT seit {Local(p.FailedSinceUtc)}" : "in Ordnung";
        StateColor = p.Failed ? color : StatusColors.Green;
        LastActivity = $"Letzte Meldung: {Local(p.LastActivityUtc)}";
    }

    public string Label { get; }
    public Color Fill { get; }
    public Color Foreground { get; }
    public Color Stroke { get; }
    public Brush StrokeBrush => new SolidColorBrush(Stroke);
    public string Name { get; }
    public string Details { get; }
    public string State { get; }
    public Color StateColor { get; }
    public string LastActivity { get; }

    public IReadOnlyList<PathItem> AsList => [this];

    internal static string Local(DateTime? utc) => utc is { } t ? t.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") : "–";
}

public sealed record LineGroup(string? Label, IReadOnlyList<LineItem> Lines)
{
    public bool HasLabel => Label is not null;
}

/// <summary>Objektzeile der Übersicht.</summary>
public sealed class SiteItem
{
    public SiteItem(AppSiteStatus s)
    {
        Id = s.Id;
        Name = s.Name;
        Subtitle = string.Join(" · ", new[] { s.SiteNumber, s.Address }.Where(x => !string.IsNullOrWhiteSpace(x)));
        Severity = s.Severity;
        Acknowledged = s.Acknowledged;
        Lamp = StatusColors.Of(s.Severity);
        Accent = StatusColors.IsRed(s.Severity) ? StatusColors.Red : s.Severity == AppSeverity.Fault ? StatusColors.Yellow : Colors.Transparent;
        Background = StatusColors.IsRed(s.Severity) ? StatusColors.RedTint : s.Severity == AppSeverity.Fault ? StatusColors.YellowTint : StatusColors.Card;
        Opacity = s.Enabled ? 1 : 0.55;
        Enabled = s.Enabled;
        Paths = s.Paths.Select(p => new PathItem(p)).ToList();
        LineGroups = s.Lines.GroupBy(l => l.Area)
            .OrderBy(g => g.Key is null || g.Key == "Alle" ? "" : g.Key, StringComparer.Ordinal)
            .Select(g => new LineGroup(g.Key, g.Select(l => new LineItem(l)).ToList()))
            .ToList();
    }

    public int Id { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public bool HasSubtitle => Subtitle.Length > 0;
    public AppSeverity Severity { get; }
    public bool Abnormal => Enabled && Severity != AppSeverity.Normal && !Acknowledged;
    public bool Acknowledged { get; }
    public bool Enabled { get; }
    public Color Lamp { get; }
    public Brush LampBrush => new SolidColorBrush(Lamp);
    public Color Accent { get; }
    public Color Background { get; }
    public double Opacity { get; }
    public IReadOnlyList<PathItem> Paths { get; }
    public IReadOnlyList<LineGroup> LineGroups { get; }

    public IReadOnlyList<SiteItem> AsList => [this];
}

/// <summary>Zeile der Meldungsliste; Farben wie die Zeilen der Weboberfläche.</summary>
public sealed class EventItem
{
    public EventItem(AppEvent e)
    {
        Id = e.Id;
        Time = e.ReceivedUtc.ToLocalTime().ToString("dd.MM.yy HH:mm:ss");
        Site = e.SiteName ?? "";
        Line = e.LineNumber is { } n ? $"Linie {n}" : "";
        Status = e.Status;
        Text = string.Join(" · ", new[] { e.MessageType, e.LineText, e.TransmittedText, e.Area, e.Details }.Where(x => !string.IsNullOrWhiteSpace(x)));
        (Background, StatusColor, Bold) = e.Style switch
        {
            AppEventStyle.Critical => (StatusColors.RedBg, StatusColors.Red, true),
            AppEventStyle.Fault => (StatusColors.YellowBg, Color.FromArgb("#854D0E"), true),
            AppEventStyle.Warning => (StatusColors.AmberBg, StatusColors.Text, false),
            AppEventStyle.Restore => (StatusColors.Card, StatusColors.Green, false),
            AppEventStyle.Info => (StatusColors.Card, StatusColors.Muted, false),
            _ => (StatusColors.Card, StatusColors.Text, false),
        };
    }

    public long Id { get; }
    public string Time { get; }
    public string Site { get; }
    public string Line { get; }
    public string Status { get; }
    public string Text { get; }
    public bool HasText => Text.Length > 0;
    public Color Background { get; }
    public Color StatusColor { get; }
    public bool Bold { get; }
    public FontAttributes StatusFont => Bold ? FontAttributes.Bold : FontAttributes.None;
}
