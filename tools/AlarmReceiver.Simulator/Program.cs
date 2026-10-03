using AlarmReceiver.Core.Services;
using AlarmReceiver.Modules.Vds2465.Protocol;
using AlarmReceiver.Modules.Vds2465.SecurIp;
using AlarmReceiver.Modules.Vds2465.Simulation;

// ÜE-Simulator für VdS 2465-S2 und VdS-SecurIP.
const string Usage = """
    Aufruf:
      VdS 2465-S2:  AlarmReceiver.Simulator <host> <port> <identnr> [--standing] [--key <nr> <hex32>] [--verbose]
      VdS-SecurIP:  AlarmReceiver.Simulator securip <host> <port> <identifikator-hex12>
                        (--init <INIT_KEY 68 Hex> | --master <hex64>) [--keyfile <datei>]
                        [--standing] [--aes128] [--verbose]

    SecurIP: Mit --init wird die Erstinbetriebnahme durchgeführt; der von der AE vergebene MASTER_KEY wird
    angezeigt, mit --keyfile gespeichert und für die folgenden Verbindungen verwendet. Existiert die Schlüsseldatei
    bereits, wird der MASTER_KEY daraus gelesen.
    """;

if (args.Length < 3)
{
    Console.WriteLine(Usage);
    return 1;
}

ISimulatedTransmitter transmitter;
bool standing = args.Contains("--standing");
bool verbose = args.Contains("--verbose");
try
{
    transmitter = args[0].Equals("securip", StringComparison.OrdinalIgnoreCase)
        ? SecurIpTransmitter.FromArgs(args, standing, verbose)
        : S2Transmitter.FromArgs(args, verbose);
}
catch (ArgumentException ex)
{
    Console.WriteLine(ex.Message);
    Console.WriteLine(Usage);
    return 1;
}

Console.WriteLine($"{transmitter.Description}, {(standing ? "stehend" : "bedarfsgesteuert")}");
Console.WriteLine("Befehle: a <linie> [text] = Alarm | r <linie> = Rücksetzung | s <linie> = scharf | u <linie> = unscharf");
Console.WriteLine("         f <linie> = Störung | t = Testmeldung | m = stumm schalten (Ausfall simulieren) | q = Ende");

if (standing) await transmitter.EnsureConnectedAsync();

while (Console.ReadLine() is { } input)
{
    var parts = input.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0) continue;
    if (parts[0] == "q") break;

    try
    {
        if (parts[0] == "m")
        {
            Console.WriteLine(transmitter.ToggleMute() ? "ÜE antwortet nicht mehr." : "ÜE antwortet wieder.");
            continue;
        }

        byte? code = parts[0] switch
        {
            "a" => 0x22, "r" => 0xA2, "f" => 0x30, "s" => 0x61, "u" => 0xE1, "t" => null,
            _ => throw new FormatException("Unbekannter Befehl."),
        };
        int line = parts.Length > 1 ? int.Parse(parts[1]) : 0;
        string? text = parts.Length > 2 ? parts[2] : null;

        await transmitter.EnsureConnectedAsync();
        var response = await transmitter.SendAsync(code, line, text, endConnection: !standing).WaitAsync(TimeSpan.FromSeconds(30));
        Console.WriteLine("Antwort: " + response);
        if (!standing) await transmitter.DisconnectAsync();
    }
    catch (Exception ex)
    {
        Console.WriteLine("Fehler: " + ex.Message);
        await transmitter.DisconnectAsync();
    }
}

await transmitter.DisconnectAsync();
return 0;

/// <summary>Gemeinsame Bedienung der Protokoll-Simulatoren.</summary>
internal interface ISimulatedTransmitter
{
    string Description { get; }
    Task EnsureConnectedAsync();
    /// <param name="code">Meldungsart; null = Testmeldung.</param>
    Task<string> SendAsync(byte? code, int line, string? text, bool endConnection);
    bool ToggleMute();
    Task DisconnectAsync();
}

internal sealed class S2Transmitter(string host, int port, string ident, ushort keyNumber, byte[]? key, bool verbose) : ISimulatedTransmitter
{
    private TransmitterSimulator? _sim;

    public static S2Transmitter FromArgs(string[] args, bool verbose)
    {
        ushort keyNumber = 0;
        byte[]? key = null;
        int k = Array.IndexOf(args, "--key");
        if (k >= 0)
        {
            if (k + 2 >= args.Length || !ushort.TryParse(args[k + 1], out keyNumber) || !AesKey.TryParse(args[k + 2], out var parsed))
                throw new ArgumentException("Ungültige Angabe bei --key (Schlüsselnummer und 32 Hex-Zeichen).");
            key = parsed;
        }
        return new S2Transmitter(args[0], ParsePort(args[1]), args[2], keyNumber, key, verbose);
    }

    public string Description =>
        $"VdS 2465-S2, AÜE {ident} → {host}:{port}, {(keyNumber == 0 ? "unverschlüsselt" : $"Schlüssel {keyNumber}")}";

    public async Task EnsureConnectedAsync()
    {
        if (_sim is { Closed: false }) return;
        await DisconnectAsync();
        var sim = new TransmitterSimulator(ident, keyNumber, key);
        if (verbose) sim.Log += m => Console.WriteLine("   " + m);
        await sim.ConnectAsync(host, port);
        _sim = sim;
    }

    public async Task<string> SendAsync(byte? code, int line, string? text, bool endConnection)
    {
        var response = code is { } c
            ? await _sim!.SendAlarmAsync(line, c, text, endConnection)
            : await _sim!.SendTestMessageAsync(endConnection);
        return string.Join(" ", response);
    }

    public bool ToggleMute() => _sim is not null && (_sim.Mute = !_sim.Mute);

    public async Task DisconnectAsync()
    {
        if (_sim is not null) await _sim.DisposeAsync();
        _sim = null;
    }

    internal static int ParsePort(string s) =>
        int.TryParse(s, out var p) && p is > 0 and < 65536 ? p : throw new ArgumentException($"Ungültiger Port: {s}");
}

internal sealed class SecurIpTransmitter(string host, int port, long identifier, byte[]? initKey, byte[]? masterKey,
    string? keyFile, byte sessionKeyType, bool verbose) : ISimulatedTransmitter
{
    private SecurIpTransmitterSimulator? _sim;
    private byte[]? _masterKey = masterKey;

    public static SecurIpTransmitter FromArgs(string[] args, bool standing, bool verbose)
    {
        if (args.Length < 4) throw new ArgumentException("Für SecurIP fehlen Host, Port oder Identifikator.");
        var idText = args[3];
        if (idText.Length is 0 or > 12 || !idText.All(Uri.IsHexDigit))
            throw new ArgumentException("Der Identifikator besteht aus bis zu 12 Hex-Zeichen.");
        long identifier = Convert.ToInt64(idText, 16);

        string? keyFile = Option(args, "--keyfile");
        byte[]? master = null, init = null;
        if (Option(args, "--master") is { } m) master = ParseHexKey(m);
        else if (keyFile is not null && File.Exists(keyFile)) master = ParseHexKey(File.ReadAllText(keyFile).Trim());

        if (master is null)
        {
            if (Option(args, "--init") is not { } i) throw new ArgumentException("--init oder --master (bzw. vorhandene --keyfile) angeben.");
            if (!SecurIpCrypto.TryParseInitKey(i, out var parsed))
                throw new ArgumentException("INIT_KEY ungültig (64 Hex-Zeichen + 4 Hex-Zeichen Prüfsumme, Leerzeichen erlaubt).");
            init = parsed;
        }

        var type = args.Contains("--aes128") ? EncryptionType.Aes128 : EncryptionType.Aes256;
        return new SecurIpTransmitter(args[1], S2Transmitter.ParsePort(args[2]), identifier, init, master, keyFile, type, verbose);
    }

    private static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        if (i < 0) return null;
        if (i + 1 >= args.Length) throw new ArgumentException($"Wert für {name} fehlt.");
        // INIT_KEY darf in Vierergruppen mit Leerzeichen angegeben werden („…“ in Anführungszeichen).
        return args[i + 1];
    }

    private static byte[] ParseHexKey(string text)
    {
        var hex = new string(text.Where(Uri.IsHexDigit).ToArray());
        return hex.Length is 32 or 64 ? Convert.FromHexString(hex) : throw new ArgumentException("MASTER_KEY: 32 oder 64 Hex-Zeichen erwartet.");
    }

    public string Description =>
        $"VdS-SecurIP, ÜE {identifier:X12} → {host}:{port}, " +
        (_masterKey is not null ? "MASTER_KEY vorhanden" : "Erstinbetriebnahme mit INIT_KEY") +
        $", SESSION_KEY AES-{(sessionKeyType == EncryptionType.Aes128 ? 128 : 256)}";

    public async Task EnsureConnectedAsync()
    {
        if (_sim is { Closed: false }) return;
        await DisconnectAsync();

        if (_masterKey is null)
        {
            await CommissionAsync();
        }

        var sim = Create(_masterKey!, commissioning: false);
        await sim.ConnectAsync(host, port);
        _sim = sim;
        if (verbose) Console.WriteLine("   Verbunden, Sitzungsschlüssel und Uhrzeitsynchronisation laufen …");
    }

    /// <summary>Erstinbetriebnahme: Anmeldung mit INIT_KEY, MASTER_KEY übernehmen, Verbindung wird von der ÜE abgebaut.</summary>
    private async Task CommissionAsync()
    {
        Console.WriteLine("Erstinbetriebnahme mit INIT_KEY …");
        await using var sim = Create(initKey!, commissioning: true);
        await sim.ConnectAsync(host, port);
        await sim.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        if (sim.Rejected) throw new InvalidOperationException("Die AE kennt den Identifikator nicht (FFFFFFFFFFFFH).");
        _masterKey = sim.MasterKey ?? throw new InvalidOperationException("Kein MASTER_KEY erhalten – INIT_KEY in der AE prüfen.");

        Console.WriteLine($"MASTER_KEY erhalten: {Convert.ToHexString(_masterKey)}");
        if (keyFile is not null)
        {
            await File.WriteAllTextAsync(keyFile, Convert.ToHexString(_masterKey));
            Console.WriteLine($"MASTER_KEY gespeichert in {keyFile} (nur Testschlüssel des Simulators).");
        }
    }

    private SecurIpTransmitterSimulator Create(byte[] key, bool commissioning)
    {
        var sim = new SecurIpTransmitterSimulator(identifier, key, commissioning, sessionKeyType);
        if (verbose) sim.Log += m => Console.WriteLine("   " + m);
        return sim;
    }

    public async Task<string> SendAsync(byte? code, int line, string? text, bool endConnection)
    {
        var response = code is { } c
            ? await _sim!.SendAlarmAsync(line, c, text, endConnection)
            : await _sim!.SendTestMessageAsync(endConnection);
        return string.Join(" ", response.Select(Describe));
    }

    private static string Describe(VdsRecord r) => r.Type == SecurIpRecordType.Acknowledge && r.Data.Length > 0
        ? $"03H Quittung {(r.Data[0] == AckCode.Positive ? "positiv" : $"negativ ({r.Data[0]:X2}H)")}"
        : $"{r.Type:X2}H {Convert.ToHexString(r.Data)}";

    public bool ToggleMute() => _sim is not null && (_sim.Mute = !_sim.Mute);

    public async Task DisconnectAsync()
    {
        if (_sim is not null) await _sim.DisposeAsync();
        _sim = null;
    }
}
