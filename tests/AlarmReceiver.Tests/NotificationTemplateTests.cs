using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;

namespace AlarmReceiver.Tests;

public class NotificationTemplateTests
{
    private static readonly Site Site = new() { Name = "Lager Nord", SiteNumber = "4711", Street = "Hafenstraße", HouseNumber = "12", PostalCode = "47051", City = "Duisburg" };
    private static readonly Contact Contact = new() { Name = "Wache" };

    private static AlarmEvent Event() => new()
    {
        Kind = EventKind.LineActivated, LineType = LineType.Burglary, Severity = EventSeverity.Alarm, LineNumber = 3, AreaName = "SB 1 Lager",
        ConfiguredText = "Einbruch Halle", TransmittedText = "BWM 1", Path = PathRole.Primary,
        ReceivedUtc = new DateTime(2026, 10, 6, 4, 12, 3, DateTimeKind.Utc),
    };

    [Fact]
    public void Default_email_matches_previous_fixed_text()
    {
        var values = NotificationTemplates.EventValues(Site, Event(), Contact, TimeZoneInfo.Utc, null, 0);
        var (subject, body) = NotificationTemplates.TemplateSet.Defaults.Render(NotificationChannel.Email, NotificationTemplateKind.LineAlarm, values);

        Assert.Equal("Einbruch: Lager Nord – SB 1 Lager – Linie 3 Einbruch Halle", subject);
        Assert.Equal("""
            Hallo Wache,

            für das Objekt "Lager Nord" wurde folgendes Ereignis empfangen:

            Ereignis:          Einbruch
            Sicherungsbereich: SB 1 Lager
            Linie:             3
            Linientext:        Einbruch Halle
            Übertragener Text: BWM 1
            Übertragungsweg:   Primär
            Empfangen:         06.10.2026 04:12:03

            Objekt:
              Lager Nord (4711)
              Hafenstraße 12, 47051 Duisburg

            Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.

            """.ReplaceLineEndings("\n"), body);
    }

    [Fact]
    public void Optional_sections_and_empty_lines_are_removed()
    {
        var v = new Dictionary<string, string?> { ["Objekt"] = "Lager", ["Objektnummer"] = null, ["Linie"] = "", ["Text"] = "x" };
        Assert.Equal("Lager\n", NotificationTemplates.Render("{{Objekt}}[[ ({{Objektnummer}})]]\nLinie: {{Linie}}\n", v));
        Assert.Equal("a\n\nb\n", NotificationTemplates.Render("a\n\n{{Linie}}\n\nb", v));
        Assert.Equal("Lager x", NotificationTemplates.RenderLine("{{Objekt}}\n[[{{Linie}}]] {{Text}}", v));
        Assert.Equal("Lager – nur Text", NotificationTemplates.RenderLine("{{Objekt}} – nur Text", v));
    }

    [Fact]
    public void Validation_rejects_unknown_placeholders_and_broken_syntax()
    {
        Assert.Null(NotificationTemplates.Validate(NotificationChannel.Email, NotificationTemplateKind.LineAlarm, "{{Objekt}}", "{{Linientext}} [[{{Text}}]]"));
        Assert.Contains("{{Zusammenfassung}}", NotificationTemplates.Validate(NotificationChannel.Email, NotificationTemplateKind.LineAlarm, "x", "{{Zusammenfassung}}"));
        Assert.Null(NotificationTemplates.Validate(NotificationChannel.Email, NotificationTemplateKind.CollectedAlarms, "x", "{{Zusammenfassung}}"));
        Assert.Contains("Betreff", NotificationTemplates.Validate(NotificationChannel.Email, NotificationTemplateKind.LineAlarm, "", "x"));
        Assert.Null(NotificationTemplates.Validate(NotificationChannel.Sms, NotificationTemplateKind.LineAlarm, null, "{{Objekt}}"));
        Assert.Contains("paarweise", NotificationTemplates.Validate(NotificationChannel.Sms, NotificationTemplateKind.LineAlarm, null, "[[{{Objekt}}"));
        Assert.Contains("ungültiger Platzhalter", NotificationTemplates.Validate(NotificationChannel.Sms, NotificationTemplateKind.LineAlarm, null, "{{Ob jekt}}"));
    }

    [Fact]
    public void All_default_templates_are_valid_and_render_with_sample_values()
    {
        foreach (var ch in Enum.GetValues<NotificationChannel>())
        foreach (var kind in Enum.GetValues<NotificationTemplateKind>())
        {
            var (subject, body) = NotificationTemplates.Default(ch, kind);
            Assert.Null(NotificationTemplates.Validate(ch, kind, subject, body));
            var (s, b) = NotificationTemplates.TemplateSet.Defaults.Render(ch, kind, NotificationTemplates.SampleValues(kind));
            Assert.Contains("Lager Nord", ch == NotificationChannel.Email ? s : b);
            Assert.DoesNotContain("{{", b);
        }
    }

    [Theory]
    [InlineData(NotificationCategory.Line, EventKind.LineActivated, EventSeverity.Alarm, true, NotificationTemplateKind.LineAlarm)]
    [InlineData(NotificationCategory.Line, EventKind.LineActivated, EventSeverity.Fault, true, NotificationTemplateKind.LineOther)]
    [InlineData(NotificationCategory.Line, EventKind.LineRestored, EventSeverity.Normal, false, NotificationTemplateKind.LineRestored)]
    [InlineData(NotificationCategory.Line, EventKind.Armed, EventSeverity.Normal, true, NotificationTemplateKind.Armed)]
    [InlineData(NotificationCategory.Line, EventKind.Disarmed, EventSeverity.Normal, false, NotificationTemplateKind.Disarmed)]
    [InlineData(NotificationCategory.PathSecondary, EventKind.PathRestored, EventSeverity.Normal, false, NotificationTemplateKind.PathRestored)]
    [InlineData(NotificationCategory.TotalFailure, EventKind.TotalPathFailure, EventSeverity.Alarm, true, NotificationTemplateKind.TotalFailure)]
    [InlineData(NotificationCategory.ArmWindow, EventKind.DisarmOutsideWindow, EventSeverity.ArmViolation, true, NotificationTemplateKind.ArmWindowViolation)]
    [InlineData(NotificationCategory.Device, EventKind.DeviceMessage, EventSeverity.Fault, false, NotificationTemplateKind.DeviceRestored)]
    public void Event_is_mapped_to_template_kind(NotificationCategory category, EventKind kind, EventSeverity severity, bool activation, NotificationTemplateKind expected) =>
        Assert.Equal(expected, NotificationTemplates.KindOf(category, new AlarmEvent { Kind = kind, Severity = severity }, activation));

    [Fact]
    public void Custom_template_overrides_default_per_channel_and_kind()
    {
        var set = new NotificationTemplates.TemplateSet(
        [
            new NotificationTemplate { Channel = NotificationChannel.Email, Kind = NotificationTemplateKind.LineAlarm, Subject = "ALARM {{Objekt}}", Body = "{{Linientext}} / {{Text}}" },
        ]);
        var values = NotificationTemplates.EventValues(Site, Event(), Contact, TimeZoneInfo.Utc, null, 0);
        Assert.Equal(("ALARM Lager Nord", "Einbruch Halle / BWM 1"), set.Render(NotificationChannel.Email, NotificationTemplateKind.LineAlarm, values));
        Assert.StartsWith("Einbruch: Lager Nord", set.Render(NotificationChannel.Email, NotificationTemplateKind.LineOther, values).Subject);
    }
}
