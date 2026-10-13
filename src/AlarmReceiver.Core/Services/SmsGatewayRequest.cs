using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AlarmReceiver.Core.Domain;

namespace AlarmReceiver.Core.Services;

/// <summary>Ergebnis einer Anfrage an einen SMS-Versandweg.</summary>
/// <param name="Request">Gesendete Anfrage zur Anzeige, Passwort bzw. Token unkenntlich gemacht.</param>
/// <param name="StatusCode">HTTP-Status; null, wenn keine Antwort kam.</param>
/// <param name="Response">Antwort der Gegenstelle (gekürzt).</param>
/// <param name="Error">Fehlerbeschreibung; null bei Erfolg.</param>
public sealed record SmsSendResult(bool Success, string Request, int? StatusCode, string? Response, string? Error);

/// <summary>
/// Baut die HTTP-Anfrage eines <see cref="SmsGateway"/> aus seinen Vorlagen und wertet die Antwort aus. Platzhalter
/// werden je nach Stelle passend kodiert: in der Adresse URL-kodiert, im Inhalt gemäß <see cref="SmsBodyFormat"/>,
/// in Kopfzeilen unverändert.
/// </summary>
public static partial class SmsGatewayRequest
{
    public const string Masked = "••••••";
    public const int MaxResponseLength = 2000;

    /// <summary>Verfügbare Platzhalter mit Beschreibung.</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> Placeholders =
    [
        ("Nummer", "Empfängernummer im eingestellten Format"),
        ("Text", "Nachrichtentext (bzw. ein Teil davon)"),
        ("Absender", "Absenderkennung"),
        ("Benutzer", "Benutzername"),
        ("Token", "Passwort bzw. API-Token"),
    ];

    [GeneratedRegex(@"\{\{\s*([A-Za-zÄÖÜäöü]+)\s*\}\}")]
    private static partial Regex PlaceholderRegex();

    private enum Encoding { Raw, Url, Json }

    /// <summary>Prüft Vorlagen und Einstellungen; null = in Ordnung.</summary>
    public static string? Validate(SmsGateway g)
    {
        if (string.IsNullOrWhiteSpace(g.Name)) return "Bitte einen Namen angeben.";
        if (!Uri.TryCreate(Fill(g.Url, SampleValues(g), Encoding.Url), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            return "Die Adresse muss mit http:// oder https:// beginnen.";
        foreach (var (label, text) in new[] { ("Adresse", g.Url), ("Kopfzeilen", g.Headers ?? ""), ("Inhalt", g.Body ?? "") })
        {
            foreach (Match m in PlaceholderRegex().Matches(text))
                if (!Placeholders.Any(p => p.Name.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))
                    return $"{label}: unbekannter Platzhalter {m.Value}.";
        }
        foreach (var line in HeaderLines(g.Headers))
            if (line.IndexOf(':') <= 0) return $"Kopfzeile „{line}“: Format „Name: Wert“ erwartet.";
        if (!PlaceholderRegex().Matches(g.Url + g.Body).Any(m => m.Groups[1].Value.Equals("Nummer", StringComparison.OrdinalIgnoreCase)))
            return "Adresse oder Inhalt muss den Platzhalter {{Nummer}} enthalten.";
        if (!PlaceholderRegex().Matches(g.Url + g.Body).Any(m => m.Groups[1].Value.Equals("Text", StringComparison.OrdinalIgnoreCase)))
            return "Adresse oder Inhalt muss den Platzhalter {{Text}} enthalten.";
        if (g.Method == SmsHttpMethod.Get && g.BodyFormat != SmsBodyFormat.None && !string.IsNullOrWhiteSpace(g.Body))
            return "Bei GET wird kein Inhalt gesendet – Angaben in die Adresse übernehmen oder POST wählen.";
        if (g.BodyFormat == SmsBodyFormat.Json && !string.IsNullOrWhiteSpace(g.Body))
        {
            try { using var _ = JsonDocument.Parse(Fill(g.Body, SampleValues(g), Encoding.Json)); }
            catch (JsonException ex) { return "Der Inhalt ist kein gültiges JSON: " + ex.Message; }
        }
        if (!CountryCodeRegex().IsMatch(g.CountryCode ?? "")) return "Die Landesvorwahl besteht aus 1–3 Ziffern (z. B. 49).";
        if (g.MaxLength is < 0 or > 10000) return "Die Höchstlänge muss zwischen 0 (unbegrenzt) und 10000 liegen.";
        if (!string.IsNullOrWhiteSpace(g.SuccessJsonPath) && g.SuccessJsonValue is null)
            return "Bitte den erwarteten Wert des JSON-Felds angeben.";
        if (!string.IsNullOrWhiteSpace(g.CertificateSha256) && NormalizeFingerprint(g.CertificateSha256) is null)
            return "Der Zertifikat-Fingerabdruck muss ein SHA-256-Wert sein (64 Hex-Zeichen, Trenner erlaubt).";
        return null;
    }

    [GeneratedRegex(@"^[1-9][0-9]{0,2}$")]
    private static partial Regex CountryCodeRegex();

    private static Dictionary<string, string> SampleValues(SmsGateway g) =>
        Values(g, "+491511234567", "Test", "token");

    private static Dictionary<string, string> Values(SmsGateway g, string number, string text, string secret) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Nummer"] = number,
            ["Text"] = text,
            ["Absender"] = g.SenderId ?? "",
            ["Benutzer"] = g.UserName ?? "",
            ["Token"] = secret,
        };

    private static string Fill(string template, IReadOnlyDictionary<string, string> values, Encoding encoding) =>
        PlaceholderRegex().Replace(template, m =>
        {
            var v = values.GetValueOrDefault(m.Groups[1].Value) ?? "";
            return encoding switch
            {
                Encoding.Url => Uri.EscapeDataString(v),
                Encoding.Json => JsonEncode(v),
                _ => v,
            };
        });

    /// <summary>JSON-Zeichenkette ohne die umschließenden Anführungszeichen.</summary>
    private static string JsonEncode(string v)
    {
        var s = JsonSerializer.Serialize(v, JsonOptions);
        return s[1..^1];
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static IEnumerable<string> HeaderLines(string? headers) =>
        (headers ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    /// <summary>
    /// Bringt eine Mobilnummer ins gewünschte Format. Erlaubt sind +…, 00… und nationale Nummern mit führender 0
    /// (dann gilt die Landesvorwahl des Versandwegs); Leerzeichen, Bindestriche, Schrägstriche, Punkte und Klammern
    /// werden entfernt. Liefert null bei ungültiger Nummer.
    /// </summary>
    public static string? NormalizeNumber(string? raw, SmsNumberFormat format, string countryCode)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        // „+49 (0)151 …“: die eingeklammerte 0 gehört nicht zur internationalen Nummer
        s = s.Replace("(0)", "");
        var plus = s.StartsWith('+');
        var digits = new string(s.Where(c => c is not (' ' or '-' or '/' or '.' or '(' or ')' or '+')).ToArray());
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit) || s.Count(c => c == '+') > (plus ? 1 : 0)) return null;

        string international;
        if (plus) international = digits;
        else if (digits.StartsWith("00")) international = digits[2..];
        else if (digits.StartsWith('0')) international = countryCode + digits[1..];
        else return null; // ohne Vorwahl nicht eindeutig
        if (international.Length is < 7 or > 15 || international.StartsWith('0')) return null;

        return format switch
        {
            SmsNumberFormat.Plus => "+" + international,
            SmsNumberFormat.DoubleZero => "00" + international,
            SmsNumberFormat.Digits => international,
            _ => international.StartsWith(countryCode) ? "0" + international[countryCode.Length..] : "00" + international,
        };
    }

    /// <summary>Text in Teile höchstens der Höchstlänge zerlegen (bevorzugt an Leerzeichen bzw. Zeilenumbrüchen) bzw. kürzen.</summary>
    public static IReadOnlyList<string> SplitText(string text, int maxLength, SmsLongText mode)
    {
        text = text.Trim();
        if (maxLength <= 0 || text.Length <= maxLength) return [text];
        if (mode == SmsLongText.Truncate) return [text[..(maxLength - 1)].TrimEnd() + "…"];

        var parts = new List<string>();
        var rest = text;
        while (rest.Length > maxLength)
        {
            var cut = rest.LastIndexOfAny([' ', '\n'], maxLength);
            if (cut < maxLength / 2) cut = maxLength;
            parts.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0) parts.Add(rest);
        return parts;
    }

    /// <summary>Baut die Anfrage für eine Nachricht (Nummer bereits normalisiert, Text höchstens Höchstlänge).</summary>
    public static HttpRequestMessage Build(SmsGateway g, string number, string text, string secret)
    {
        var values = Values(g, number, text, secret);
        var request = new HttpRequestMessage(g.Method == SmsHttpMethod.Get ? HttpMethod.Get : HttpMethod.Post, Fill(g.Url, values, Encoding.Url));
        if (g.Method == SmsHttpMethod.Post && g.BodyFormat != SmsBodyFormat.None)
        {
            var body = g.Body ?? "";
            request.Content = g.BodyFormat switch
            {
                SmsBodyFormat.Json => new StringContent(Fill(body, values, Encoding.Json), System.Text.Encoding.UTF8, "application/json"),
                SmsBodyFormat.Form => new StringContent(Fill(body, values, Encoding.Url), System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
                _ => new StringContent(Fill(body, values, Encoding.Raw), System.Text.Encoding.UTF8, "text/plain"),
            };
            // Manche Gegenstellen lehnen „; charset=utf-8“ beim Formular ab; UTF-8 ist dort ohnehin Standard.
            if (g.BodyFormat == SmsBodyFormat.Form) request.Content.Headers.ContentType!.CharSet = null;
        }
        foreach (var line in HeaderLines(g.Headers))
        {
            var i = line.IndexOf(':');
            var name = line[..i].Trim();
            var value = Fill(line[(i + 1)..].Trim(), values, Encoding.Raw);
            if (!request.Headers.TryAddWithoutValidation(name, value))
                request.Content?.Headers.TryAddWithoutValidation(name, value);
        }
        if (g.BasicAuth)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{g.UserName}:{secret}")));
        return request;
    }

    /// <summary>
    /// Anfrage als Text zur Anzeige (Testversand, Fehlermeldung); Passwort bzw. Token unkenntlich. Die Adresse erscheint
    /// so, wie sie aus der Vorlage entstand (<see cref="Uri.OriginalString"/>): <see cref="Uri.ToString"/> hebt die
    /// Kodierung teilweise auf, ein Geheimnis wie „x y+z“ stünde dann in keiner der unkenntlich gemachten Formen da.
    /// </summary>
    public static async Task<string> DescribeAsync(HttpRequestMessage request, string secret, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append(request.Method).Append(' ').AppendLine(request.RequestUri?.OriginalString);
        foreach (var h in request.Headers)
            sb.Append(h.Key).Append(": ").AppendLine(h.Key == "Authorization" ? "Basic " + Masked : string.Join(", ", h.Value));
        if (request.Content is { } c)
        {
            foreach (var h in c.Headers) sb.Append(h.Key).Append(": ").AppendLine(string.Join(", ", h.Value));
            sb.AppendLine().Append(await c.ReadAsStringAsync(ct));
        }
        var text = sb.ToString().TrimEnd();
        if (secret.Length > 0)
        {
            // alle Formen, in denen Fill das Geheimnis einsetzt (roh, URL-kodiert, JSON); längste zuerst, damit keine Reste bleiben
            var forms = new[] { secret, Uri.EscapeDataString(secret), JsonEncode(secret) }
                .Where(f => f.Length > 0).Distinct().OrderByDescending(f => f.Length);
            foreach (var form in forms) text = text.Replace(form, Masked);
        }
        return text;
    }

    /// <summary>Wertet die Antwort aus; null = Erfolg, sonst Fehlerbeschreibung.</summary>
    public static string? Evaluate(SmsGateway g, HttpStatusCode status, string response)
    {
        var code = (int)status;
        if (code is < 200 or > 299) return $"HTTP {code} {status}" + Excerpt(response);
        if (!string.IsNullOrWhiteSpace(g.SuccessJsonPath))
        {
            string? actual;
            try
            {
                using var doc = JsonDocument.Parse(response);
                actual = JsonValue(doc.RootElement, g.SuccessJsonPath.Trim());
            }
            catch (JsonException)
            {
                return "Antwort ist kein JSON" + Excerpt(response);
            }
            if (actual is null) return $"Feld „{g.SuccessJsonPath}“ fehlt in der Antwort" + Excerpt(response);
            if (!string.Equals(actual, g.SuccessJsonValue?.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"Feld „{g.SuccessJsonPath}“ = „{actual}“ statt „{g.SuccessJsonValue}“" + Excerpt(response);
        }
        if (!string.IsNullOrEmpty(g.SuccessContains) && !response.Contains(g.SuccessContains, StringComparison.OrdinalIgnoreCase))
            return $"Antwort enthält nicht „{g.SuccessContains}“" + Excerpt(response);
        return null;
    }

    private static string Excerpt(string response)
    {
        var r = response.Trim().ReplaceLineEndings(" ");
        return r.Length == 0 ? "" : ": " + (r.Length > 300 ? r[..300] + "…" : r);
    }

    /// <summary>Wert eines Felds nach Pfad mit Punkten, Array-Elemente über ihre Nummer (z. B. „messages.0.status“).</summary>
    public static string? JsonValue(JsonElement root, string path)
    {
        var e = root;
        foreach (var part in path.Split('.'))
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(part, out var child)) e = child;
            else if (e.ValueKind == JsonValueKind.Object
                     && e.EnumerateObject().FirstOrDefault(p => p.Name.Equals(part, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: not JsonValueKind.Undefined } p)
                e = p.Value;
            else if (e.ValueKind == JsonValueKind.Array && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < e.GetArrayLength())
                e = e[i];
            else return null;
        }
        return e.ValueKind switch
        {
            JsonValueKind.String => e.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => e.GetRawText(),
        };
    }

    /// <summary>SHA-256-Fingerabdruck als 64 Hex-Zeichen (Großbuchstaben) oder null.</summary>
    public static string? NormalizeFingerprint(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var hex = new string(input.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '-').ToArray()).ToUpperInvariant();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex : null;
    }
}
