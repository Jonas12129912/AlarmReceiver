namespace AlarmReceiver.Core.Scheduling;

/// <summary>Gesetzliche Feiertage in Deutschland je Bundesland.</summary>
public static class GermanHolidays
{
    public static readonly IReadOnlyDictionary<string, string> Regions = new Dictionary<string, string>
    {
        ["BW"] = "Baden-Württemberg",
        ["BY"] = "Bayern",
        ["BE"] = "Berlin",
        ["BB"] = "Brandenburg",
        ["HB"] = "Bremen",
        ["HH"] = "Hamburg",
        ["HE"] = "Hessen",
        ["MV"] = "Mecklenburg-Vorpommern",
        ["NI"] = "Niedersachsen",
        ["NW"] = "Nordrhein-Westfalen",
        ["RP"] = "Rheinland-Pfalz",
        ["SL"] = "Saarland",
        ["SN"] = "Sachsen",
        ["ST"] = "Sachsen-Anhalt",
        ["SH"] = "Schleswig-Holstein",
        ["TH"] = "Thüringen",
    };

    public static IReadOnlyList<(DateOnly Date, string Name)> For(int year, string? region)
    {
        var r = region?.ToUpperInvariant() ?? "";
        var easter = EasterSunday(year);
        var list = new List<(DateOnly, string)>
        {
            (new DateOnly(year, 1, 1), "Neujahr"),
            (easter.AddDays(-2), "Karfreitag"),
            (easter.AddDays(1), "Ostermontag"),
            (new DateOnly(year, 5, 1), "Tag der Arbeit"),
            (easter.AddDays(39), "Christi Himmelfahrt"),
            (easter.AddDays(50), "Pfingstmontag"),
            (new DateOnly(year, 10, 3), "Tag der Deutschen Einheit"),
            (new DateOnly(year, 12, 25), "1. Weihnachtsfeiertag"),
            (new DateOnly(year, 12, 26), "2. Weihnachtsfeiertag"),
        };

        if (r is "BW" or "BY" or "ST")
            list.Add((new DateOnly(year, 1, 6), "Heilige Drei Könige"));
        if (r is "BE" && year >= 2019 || r is "MV" && year >= 2023)
            list.Add((new DateOnly(year, 3, 8), "Internationaler Frauentag"));
        if (r is "BB")
        {
            list.Add((easter, "Ostersonntag"));
            list.Add((easter.AddDays(49), "Pfingstsonntag"));
        }
        if (r is "BW" or "BY" or "HE" or "NW" or "RP" or "SL")
            list.Add((easter.AddDays(60), "Fronleichnam"));
        if (r is "SL")
            list.Add((new DateOnly(year, 8, 15), "Mariä Himmelfahrt"));
        if (r is "TH" && year >= 2019)
            list.Add((new DateOnly(year, 9, 20), "Weltkindertag"));
        if (r is "BB" or "MV" or "SN" or "ST" or "TH" || (r is "HB" or "HH" or "NI" or "SH" && year >= 2018) || year == 2017)
            list.Add((new DateOnly(year, 10, 31), "Reformationstag"));
        if (r is "BW" or "BY" or "NW" or "RP" or "SL")
            list.Add((new DateOnly(year, 11, 1), "Allerheiligen"));
        if (r is "SN")
            list.Add((BussUndBettag(year), "Buß- und Bettag"));

        return list.DistinctBy(x => x.Item1).OrderBy(x => x.Item1).ToList();
    }

    public static DateOnly EasterSunday(int year)
    {
        // Gaußsche Osterformel (anonymer gregorianischer Algorithmus)
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4;
        int f = (b + 8) / 25, g = (b - f + 1) / 3, h = (19 * a + b - d - g + 15) % 30;
        int i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7;
        int m = (a + 11 * h + 22 * l) / 451;
        int month = (h + l - 7 * m + 114) / 31, day = (h + l - 7 * m + 114) % 31 + 1;
        return new DateOnly(year, month, day);
    }

    private static DateOnly BussUndBettag(int year)
    {
        // Mittwoch vor dem 23. November
        var d = new DateOnly(year, 11, 22);
        while (d.DayOfWeek != DayOfWeek.Wednesday) d = d.AddDays(-1);
        return d;
    }
}
