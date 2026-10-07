using System.Runtime.CompilerServices;
using AlarmReceiver.Core.Data;

namespace AlarmReceiver.Tests;

internal static class TestSetup
{
    /// <summary>Abfragen, die im Betrieb EF-Warnungen erzeugen würden, lassen Tests scheitern.</summary>
    [ModuleInitializer]
    internal static void StrictQueries() => AlarmDbContext.StrictQueryWarnings = true;
}
