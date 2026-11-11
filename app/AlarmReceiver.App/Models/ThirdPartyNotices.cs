namespace AlarmReceiver.App.Models;

/// <summary>Eine Komponente der App mit Lizenz(en) und Urheberangabe.</summary>
public sealed record LicensedComponent(string Name, string Version, string Copyright, params string[] Licenses)
{
    public string LicenseText => string.Join(", ", Licenses);
}

/// <summary>
/// Lizenzangaben der App und der mitgelieferten Fremdkomponenten (Stand laut SBOM). Die Lizenztexte liegen als
/// Ressourcen unter Resources/Raw/licenses/&lt;SPDX-Kennung&gt;.txt. Bei Paket-Updates mitpflegen.
/// </summary>
public static class ThirdPartyNotices
{
    public static readonly LicensedComponent App =
        new("AlarmReceiver-App", AppInfo.Current.VersionString, "AlarmReceiver-Projekt", "EUPL-1.2");

    public static readonly IReadOnlyList<LicensedComponent> Components =
    [
        new(".NET für Android", "36.1.69", ".NET Foundation und Mitwirkende", "MIT"),
        new(".NET MAUI (Microsoft.Maui.*)", "10.0.110", ".NET Foundation und Mitwirkende", "MIT"),
        new("Microsoft.Extensions.* (Konfiguration, DI, Logging)", "10.0.0", ".NET Foundation und Mitwirkende", "MIT"),
        new("CommunityToolkit.Mvvm", "8.4.2", ".NET Foundation und Mitwirkende", "MIT"),
        new("ZXing.Net.Maui", "0.10.4", "Jonathan Dick (Redth) und Mitwirkende", "MIT"),
        new("ZXing.Net", "0.16.11", "ZXing-Autoren, Michael Jahn", "Apache-2.0"),
        new("AndroidX, Material Components, CameraX (Xamarin-Bindungen)", "diverse", "The Android Open Source Project, Google LLC; Bindungen: Microsoft Corporation", "Apache-2.0", "MIT", "BSD-3-Clause"),
        new("Kotlin Standard Library, kotlinx.coroutines, kotlinx.serialization", "2.2.0 / 1.10.2 / 1.9.0", "JetBrains s.r.o. und Mitwirkende; Bindungen: Microsoft Corporation", "Apache-2.0", "MIT"),
        new("Glide", "4.16.0", "Google LLC; Bindungen: Microsoft Corporation", "BSD-2-Clause", "Apache-2.0", "MIT"),
        new("Gson, Guava ListenableFuture, Tink, Error Prone, AutoValue", "diverse", "Google LLC; Bindungen: Microsoft Corporation", "Apache-2.0", "MIT"),
        new("JSR 305, JetBrains Annotations, JSpecify", "diverse", "jeweilige Autoren; Bindungen: Microsoft Corporation", "Apache-2.0", "MIT"),
        new("Firebase Cloud Messaging, Installations, Common, Datatransport (Xamarin-Bindungen, nur für Push)", "125.1.3 / 119.1.2 / 122.2.1 / diverse",
            "Google LLC; Bindungen: Microsoft Corporation", "Apache-2.0", "MIT"),
        new("Google-Play-Dienste: Basement, Base, Tasks, Cloud Messaging, Stats (Xamarin-Bindungen, nur für Push)", "118.11.0 / 118.10.1 / 118.4.1 / 117.4.0 / 117.1.0",
            "Google LLC; Bindungen: Microsoft Corporation", "LicenseRef-Android-SDK", "MIT"),
        new("Open Sans (Schrift)", "1.10", "Digitized data © 2010–2011 Google Corporation", "Apache-2.0"),
        new("Fluent UI System Icons", "1.1.344", "© 2020 Microsoft Corporation", "MIT"),
    ];

    /// <summary>Alle vorkommenden Lizenzen, eigene zuerst.</summary>
    public static IReadOnlyList<string> AllLicenses { get; } =
        App.Licenses.Concat(Components.SelectMany(c => c.Licenses)).Distinct().ToList();

    /// <summary>Lizenztext aus den App-Ressourcen; harte Zeilenumbrüche innerhalb von Absätzen werden für die
    /// schmale Anzeige aufgehoben, Überschriften, Aufzählungen und eingerückte Zeilen bleiben eigene Zeilen.</summary>
    public static async Task<string> LoadTextAsync(string spdxId)
    {
        await using var stream = await FileSystem.OpenAppPackageFileAsync($"licenses/{spdxId}.txt");
        using var reader = new StreamReader(stream);
        var text = (await reader.ReadToEndAsync()).Replace("\r\n", "\n");
        var paragraphs = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(Reflow)
            .Where(p => p.Length > 0);
        return string.Join("\n\n", paragraphs);
    }

    private static string Reflow(string paragraph)
    {
        var sb = new System.Text.StringBuilder();
        string? previous = null;
        foreach (var raw in paragraph.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (previous is not null)
            {
                bool keepBreak = previous.Length < 45 || previous.EndsWith(':') || raw.StartsWith("    ") || IsListItem(line);
                sb.Append(keepBreak ? '\n' : ' ');
            }
            sb.Append(line);
            previous = line;
        }
        return sb.ToString();
    }

    private static bool IsListItem(string line) =>
        line[0] is '—' or '–' or '-' or '*' or '•'
        || System.Text.RegularExpressions.Regex.IsMatch(line, @"^(\d+\.|\(?[a-z0-9]{1,3}\))\s?\S");
}
