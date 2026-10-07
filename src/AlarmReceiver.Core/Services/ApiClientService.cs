using System.Security.Cryptography;
using System.Text;
using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>Zugang eines authentifizierten API-Clients: welche Objekte er bearbeiten darf.</summary>
public sealed record ApiAccess(int ClientId, string Name, bool AllSites, IReadOnlySet<int> SiteIds, string? Remote = null)
{
    public bool CanAccess(int siteId) => AllSites || SiteIds.Contains(siteId);

    /// <summary>Handelnder für das Protokoll: „API: &lt;Zugang&gt;“ mit IP-Adresse.</summary>
    public AuditActor Actor => AuditActor.Api(Name, Remote);
}

/// <summary>
/// Verwaltung der API-Zugänge. Schlüssel: „ar_“ + 32 Zufallsbytes (Base64url), nur einmal bei Erzeugung sichtbar;
/// gespeichert wird der SHA-256-Hash. Wegen der hohen Entropie genügt ein einfacher Hash (kein Passwort-Hashing).
/// </summary>
public sealed class ApiClientService(IDbContextFactory<AlarmDbContext> dbFactory, TimeProvider time)
{
    public const string TokenPrefix = "ar_";

    /// <summary>Letzte Nutzung höchstens so oft speichern, damit nicht jeder Aufruf schreibt.</summary>
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    public static string NewToken() =>
        TokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Prüft den Schlüssel; null bei unbekanntem, gesperrtem oder abgelaufenem Zugang.</summary>
    public async Task<ApiAccess?> AuthenticateAsync(string token, string? remote, CancellationToken ct = default)
    {
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal) || token.Length > 100) return null;
        var hash = Hash(token);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var client = await db.ApiClients.Include(c => c.Sites).FirstOrDefaultAsync(c => c.TokenHash == hash, ct);
        var now = time.GetUtcNow().UtcDateTime;
        if (client is not { Enabled: true } || client.ExpiresUtc <= now) return null;

        if (client.LastUsedUtc is null || now - client.LastUsedUtc > LastUsedResolution || client.LastUsedFrom != remote)
        {
            client.LastUsedUtc = now;
            client.LastUsedFrom = remote is { Length: > 100 } ? remote[..100] : remote;
            await db.SaveChangesAsync(ct);
        }
        return new ApiAccess(client.Id, client.Name, client.AllSites, client.Sites.Select(s => s.Id).ToHashSet(), remote);
    }

    /// <summary>Legt einen Zugang an bzw. ändert ihn; bei neuem Zugang wird der Schlüssel zurückgegeben (nur dieses eine Mal).</summary>
    public async Task<(int Id, string? Token, string? Error)> SaveAsync(ApiClient input, IReadOnlyCollection<int> siteIds, AuditActor actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) return (0, null, "Bitte einen Namen angeben.");
        if (!input.AllSites && siteIds.Count == 0) return (0, null, "Bitte mindestens ein Objekt freigeben oder „alle Objekte“ wählen.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var name = input.Name.Trim();
        if (await db.ApiClients.AnyAsync(c => c.Name == name && c.Id != input.Id, ct)) return (0, null, "Der Name ist bereits vergeben.");

        ApiClient client;
        string? token = null;
        if (input.Id == 0)
        {
            token = NewToken();
            client = new ApiClient { TokenHash = Hash(token), TokenPrefix = token[..10], CreatedUtc = time.GetUtcNow().UtcDateTime };
            db.ApiClients.Add(client);
        }
        else
        {
            client = await db.ApiClients.Include(c => c.Sites).FirstOrDefaultAsync(c => c.Id == input.Id, ct)
                     ?? throw new InvalidOperationException("API-Zugang nicht gefunden.");
        }

        var oldSites = Scope(client.AllSites, client.Sites);
        client.Name = name;
        client.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        client.Enabled = input.Enabled;
        client.ExpiresUtc = input.ExpiresUtc;
        client.AllSites = input.AllSites;
        client.Sites = input.AllSites ? [] : await db.Sites.Where(s => siteIds.Contains(s.Id)).ToListAsync(ct);
        var newSites = Scope(client.AllSites, client.Sites);
        var scopeText = input.Id == 0 ? $"Freigegebene Objekte: {newSites}" : oldSites != newSites ? $"Freigegebene Objekte: {oldSites} → {newSites}" : null;
        Audit.Add(db, actor, "API-Zugang", input.Id == 0 ? $"API-Zugang „{name}“ angelegt" : $"API-Zugang „{name}“ geändert", time.GetUtcNow().UtcDateTime, extra: scopeText);
        await db.SaveChangesAsync(ct);
        return (client.Id, token, null);
    }

    /// <summary>Erzeugt einen neuen Schlüssel; der bisherige ist sofort ungültig.</summary>
    public async Task<string> RenewTokenAsync(int id, AuditActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var client = await db.ApiClients.FirstAsync(c => c.Id == id, ct);
        var token = NewToken();
        client.TokenHash = Hash(token);
        client.TokenPrefix = token[..10];
        Audit.Add(db, actor, "API-Zugang", $"Schlüssel für API-Zugang „{client.Name}“ erneuert (bisheriger ungültig)", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        return token;
    }

    public async Task DeleteAsync(int id, AuditActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.ApiClients.FirstOrDefaultAsync(c => c.Id == id, ct) is not { } client) return;
        db.ApiClients.Remove(client);
        Audit.Add(db, actor, "API-Zugang", $"API-Zugang „{client.Name}“ gelöscht", time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
    }

    private static string Scope(bool all, IEnumerable<Site> sites) =>
        all ? "alle Objekte" : string.Join(", ", sites.Select(s => s.Name).Order(StringComparer.CurrentCulture)) is { Length: > 0 } list ? list : "keine";
}
