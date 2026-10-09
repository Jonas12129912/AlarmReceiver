using System.Globalization;
using AlarmReceiver.AppContracts;

namespace AlarmReceiver.App.Services;

/// <summary>Filter der Meldungsliste wie in der Weboberfläche (Objekt, Zeitraum, Art, Text, Testmeldungen).</summary>
public sealed record EventFilter(
    int? SiteId = null, AppEventCategory Category = AppEventCategory.All, DateOnly? From = null, DateOnly? To = null,
    string? Text = null, bool IncludeTests = false)
{
    public static EventFilter None { get; } = new();

    public bool IsEmpty => this == None;

    /// <summary>Abfrageparameter für GET /app/v1/events.</summary>
    public string Query()
    {
        var p = new List<string> { $"category={Category}" };
        if (SiteId is { } s) p.Add($"siteId={s}");
        if (From is { } f) p.Add($"from={f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (To is { } t) p.Add($"to={t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrWhiteSpace(Text)) p.Add($"text={Uri.EscapeDataString(Text.Trim())}");
        if (IncludeTests) p.Add("includeTests=true");
        return string.Join('&', p);
    }
}
