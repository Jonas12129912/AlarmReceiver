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
        new("Open Sans (Schrift)", "1.10", "Digitized data © 2010–2011 Google Corporation", "Apache-2.0"),
        new("Fluent UI System Icons", "1.1.344", "© 2020 Microsoft Corporation", "MIT"),
    ];

    /// <summary>Alle vorkommenden Lizenzen, eigene zuerst.</summary>
    public static IReadOnlyList<string> AllLicenses { get; } =
        App.Licenses.Concat(Components.SelectMany(c => c.Licenses)).Distinct().ToList();

    /// <summary>Lizenztext aus den App-Ressourcen; harte Zeilenumbrüche innerhalb von Absätzen werden für die
    /// schmale Anzeige aufgehoben.</summary>
    public static async Task<string> LoadTextAsync(string spdxId)
    {
        await using var stream = await FileSystem.OpenAppPackageFileAsync($"licenses/{spdxId}.txt");
        using var reader = new StreamReader(stream);
        var text = (await reader.ReadToEndAsync()).Replace("\r\n", "\n");
        var paragraphs = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(p => string.Join(' ', p.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)))
            .Where(p => p.Length > 0);
        return string.Join("\n\n", paragraphs);
    }
}
