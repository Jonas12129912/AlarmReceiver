using AlarmReceiver.Core.Services;
using AlarmReceiver.Modules.Vds2465.Simulation;

// AÜE-Simulator für VdS 2465-S2.
// Aufruf: AlarmReceiver.Simulator <host> <port> <identnr> [--standing] [--key <nr> <hex32>] [--verbose]

if (args.Length < 3)
{
    Console.WriteLine("Aufruf: AlarmReceiver.Simulator <host> <port> <identnr> [--standing] [--key <nr> <hex32>] [--verbose]");
    return 1;
}

var host = args[0];
var port = int.Parse(args[1]);
var ident = args[2];
bool standing = args.Contains("--standing");
bool verbose = args.Contains("--verbose");
ushort keyNumber = 0;
byte[]? key = null;
int k = Array.IndexOf(args, "--key");
if (k >= 0)
{
    keyNumber = ushort.Parse(args[k + 1]);
    if (!AesKey.TryParse(args[k + 2], out var parsed)) { Console.WriteLine("Ungültiger Schlüssel."); return 1; }
    key = parsed;
}

Console.WriteLine($"AÜE {ident} → {host}:{port}, {(standing ? "stehend" : "bedarfsgesteuert")}, {(keyNumber == 0 ? "unverschlüsselt" : $"Schlüssel {keyNumber}")}");
Console.WriteLine("Befehle: a <linie> [text] = Alarm | r <linie> = Rücksetzung | s <linie> = scharf | u <linie> = unscharf");
Console.WriteLine("         f <linie> = Störung | t = Testmeldung | m = stumm schalten (Ausfall simulieren) | q = Ende");

TransmitterSimulator? connection = null;

async Task<TransmitterSimulator> ConnectAsync()
{
    var sim = new TransmitterSimulator(ident, keyNumber, key);
    if (verbose) sim.Log += m => Console.WriteLine("   " + m);
    await sim.ConnectAsync(host, port);
    return sim;
}

if (standing) connection = await ConnectAsync();

while (Console.ReadLine() is { } input)
{
    var parts = input.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0) continue;
    if (parts[0] == "q") break;

    try
    {
        if (parts[0] == "m" && connection is not null)
        {
            connection.Mute = !connection.Mute;
            Console.WriteLine(connection.Mute ? "AÜE antwortet nicht mehr." : "AÜE antwortet wieder.");
            continue;
        }

        var sim = standing ? connection ??= await ConnectAsync() : await ConnectAsync();
        if (standing && sim.Closed)
        {
            await sim.DisposeAsync();
            sim = connection = await ConnectAsync();
        }

        int line = parts.Length > 1 ? int.Parse(parts[1]) : 0;
        string? text = parts.Length > 2 ? parts[2] : null;
        bool end = !standing;
        var response = parts[0] switch
        {
            "a" => await sim.SendAlarmAsync(line, 0x22, text, end),
            "r" => await sim.SendAlarmAsync(line, 0xA2, text, end),
            "f" => await sim.SendAlarmAsync(line, 0x30, text, end),
            "s" => await sim.SendAlarmAsync(line, 0x61, text, end),
            "u" => await sim.SendAlarmAsync(line, 0xE1, text, end),
            "t" => await sim.SendTestMessageAsync(end),
            _ => null,
        };
        Console.WriteLine(response is null ? "Unbekannter Befehl." : "Antwort: " + string.Join(" ", response));
        if (!standing) await sim.DisposeAsync();
    }
    catch (Exception ex)
    {
        Console.WriteLine("Fehler: " + ex.Message);
        if (connection is not null) { await connection.DisposeAsync(); connection = null; }
    }
}

if (connection is not null) await connection.DisposeAsync();
return 0;
