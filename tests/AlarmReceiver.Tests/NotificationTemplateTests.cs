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
    public void Default_email_is_html_with_readable_text_version()
    {
        var values = NotificationTemplates.EventValues(Site, Event(), Contact, TimeZoneInfo.Utc, null, 0);
        var (subject, body) = NotificationTemplates.TemplateSet.Defaults.Render(NotificationChannel.Email, NotificationTemplateKind.LineAlarm, values);

        Assert.Equal("Einbruch: Lager Nord – SB 1 Lager – Linie 3 Einbruch Halle", subject);
        Assert.Contains("<tr><td>Ereignis:</td><td><strong>Einbruch</strong></td></tr>", body);
        Assert.DoesNotContain("Meldungsart", body); // leere Zeilen entfallen
        Assert.Equal("""
            Hallo Wache,

            für das Objekt „Lager Nord“ wurde folgendes Ereignis empfangen:

            Ereignis:           Einbruch
            Sicherungsbereich:  SB 1 Lager
            Linie:              3
            Linientext:         Einbruch Halle
            Übertragener Text:  BWM 1
            Übertragungsweg:    Primär
            Empfangen:          06.10.2026 04:12:03

            Objekt:
            Lager Nord (4711)
            Hafenstraße 12, 47051 Duisburg

            Diese Nachricht wurde automatisch vom AlarmReceiver erzeugt.
            """.ReplaceLineEndings("\n"), HtmlText.ToText(body));
    }

    [Fact]
    public void Values_are_escaped_in_html_templates()
    {
        var ev = Event();
        ev.TransmittedText = "<script>x</script> & Co";
        var values = NotificationTemplates.EventValues(Site, ev, Contact, TimeZoneInfo.Utc, null, 0);
        var (_, body) = NotificationTemplates.TemplateSet.Defaults.Render(NotificationChannel.Email, NotificationTemplateKind.LineAlarm, values);
        Assert.Contains("&lt;script&gt;x&lt;/script&gt; &amp; Co", body);
        Assert.DoesNotContain("<script>", body);
        var (_, sms) = NotificationTemplates.TemplateSet.Defaults.Render(NotificationChannel.Sms, NotificationTemplateKind.LineAlarm, values);
        Assert.Contains("<script>x</script> & Co", sms); // SMS ist Text
    }

    [Fact]
    public void Legacy_text_template_is_used_as_html()
    {
        Assert.Equal("Linie 1<br>\nA &amp; B", NotificationTemplates.AsHtmlTemplate("Linie 1\nA & B"));
        Assert.Equal("<p>x</p>", NotificationTemplates.AsHtmlTemplate("<p>x</p>"));
    }

    [Fact]
    public void Html_to_text_handles_paragraphs_lists_links_and_tables()
    {
        var text = HtmlText.ToText("""
            <h2>Titel</h2><p>Erste   Zeile<br>zweite&nbsp;Zeile</p>
            <ul><li>eins</li><li>zwei</li></ul>
            <p><a href="https://example.org">Webseite</a> · <a href="mailto:a@b.de">a@b.de</a></p>
            <table><tr><td>A:</td><td>1</td></tr><tr><td>Langer Wert:</td><td>2</td></tr></table>
            <style>p{color:red}</style><img src="x.png" alt="Logo">
            """);
        Assert.Equal("Titel\n\nErste Zeile\nzweite Zeile\n\n- eins\n- zwei\n\nWebseite (https://example.org) · a@b.de\n\nA:            1\nLanger Wert:  2", text);
    }

    [Fact]
    public void Html_mail_has_text_alternative_logo_and_signature()
    {
        var smtp = new SmtpSettings { FromAddress = "alarm@example.org", SubjectPrefix = "[Alarm]", HtmlMail = true, SignatureHtml = "<p><strong>Leitstelle</strong><br>Tel. 0203 123</p>" };
        var brand = BrandingService.Build(new BrandingSettings());
        var msg = EmailSender.BuildMessage(smtp, brand, "wache@example.org", "Test", "<p>Hallo <b>Welt</b></p>", isHtml: true);

        Assert.Equal("[Alarm] Test", msg.Subject);
        Assert.Contains("Hallo Welt\n\n-- \nLeitstelle\nTel. 0203 123", msg.TextBody!.ReplaceLineEndings("\n"));
        Assert.Contains("<b>Welt</b>", msg.HtmlBody);
        Assert.Contains("#164194", msg.HtmlBody);
        Assert.Contains("<strong>Leitstelle</strong>", msg.HtmlBody);
        var logo = Assert.Single(msg.BodyParts.OfType<MimeKit.MimePart>(), p => p.ContentType.MediaType == "image");
        Assert.Contains("cid:" + logo.ContentId, msg.HtmlBody);
        Assert.Contains("width=\"180\" height=\"48\"", msg.HtmlBody); // Platzhalterlogo 720×192

        smtp.HtmlMail = false;
        var plain = EmailSender.BuildMessage(smtp, brand, "wache@example.org", "Test", "<p>Hallo <b>Welt</b></p>", isHtml: true);
        Assert.Null(plain.HtmlBody);
        Assert.StartsWith("Hallo Welt", plain.TextBody);
        Assert.DoesNotContain(plain.BodyParts.OfType<MimeKit.MimePart>(), p => p.ContentType.MediaType == "image");
    }

    [Fact]
    public void Plain_text_signature_keeps_line_breaks()
    {
        Assert.Null(EmailSender.SignatureAsHtml("  "));
        Assert.Equal("Leitstelle Nord<br>\nTelefon 0203 &amp; 0204", EmailSender.SignatureAsHtml("Leitstelle Nord\nTelefon 0203 & 0204\n"));
        Assert.Equal("<p><b>x</b></p>", EmailSender.SignatureAsHtml("<p><b>x</b></p>"));

        var smtp = new SmtpSettings { FromAddress = "alarm@example.org", HtmlMail = true, SignatureHtml = "Leitstelle Nord\nTelefon 0203 123" };
        var msg = EmailSender.BuildMessage(smtp, BrandingService.Build(new BrandingSettings()), "wache@example.org", "Test", "<p>Hallo</p>", isHtml: true);
        Assert.Contains("Leitstelle Nord<br>\nTelefon 0203 123", msg.HtmlBody!.ReplaceLineEndings("\n"));
        Assert.EndsWith("-- \nLeitstelle Nord\nTelefon 0203 123", msg.TextBody!.ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public void Branding_derives_colors_and_detects_images()
    {
        var b = BrandingService.Build(new BrandingSettings { AccentColor = "#164194" });
        Assert.Equal("#164194", b.Accent);
        Assert.False(b.CustomLogo);
        Assert.Equal(("image/png", 720, 192), (b.LogoContentType, b.LogoWidth, b.LogoHeight));
        Assert.Equal("#ffffff", BrandingService.Mix("#164194", "#ffffff", 1));
        Assert.Null(BrandingService.NormalizeColor("blau"));
        Assert.Equal("#abcdef", BrandingService.NormalizeColor("ABCDEF"));
        Assert.Null(BrandingService.DetectImage("<svg></svg>"u8));
        Assert.Equal(("image/gif", 2, 3), BrandingService.DetectImage([(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 2, 0, 3, 0]));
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
