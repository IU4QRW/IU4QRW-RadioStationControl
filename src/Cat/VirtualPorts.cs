using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using DualRigControl.Storage;
using Microsoft.Win32;
using DualRigControl.Localization;

namespace DualRigControl.Cat;

/// <summary>
/// Una coppia di porte virtuali collegate fra loro: una la usa questa app, l'altra il programma esterno.
/// <paramref name="Index"/> è il numero della coppia in com0com (serve per eliminarla).
/// </summary>
public sealed record VirtualPair(string AppSide, string ProgramSide, int Index = -1)
{
    public bool Contains(string port) => Same(AppSide, port) || Same(ProgramSide, port);

    /// <summary>L'altra estremità: se il programma usa <paramref name="port"/>, l'app usa questa.</summary>
    public string Other(string port) => Same(AppSide, port) ? ProgramSide : AppSide;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Una porta da creare: il numero che vedrà il programma e quello che userà l'app.</summary>
public sealed record PairRequest(int Program, int App);

/// <summary>
/// Porte COM virtuali. Windows le consente solo tramite un driver firmato, che un normale programma non
/// può contenere né sostituire: si usa il driver di com0com (gratuito, da installare una sola volta) e
/// tutto il resto — creare, numerare, eliminare le porte — lo fa questa app.
/// </summary>
public static class VirtualPorts
{
    /// <summary>La porta usata dall'app ha il numero del programma più questo scarto.</summary>
    public const int AppSideOffset = 100;
    public const int HighestComNumber = 255;
    /// <summary>Opzione con cui il programma si riavvia come amministratore solo per gestire le porte.</summary>
    public const string HelperOption = "--porte-virtuali";

    // com0com chiama le due estremità della coppia N «\Device\com0com1N» e «\Device\com0com2N».
    private static readonly Regex DeviceName = new(@"com0com([12])(\d+)$", RegexOptions.IgnoreCase);
    private static readonly Regex CreateItem = new(@"^(\d{1,3}):(\d{1,3})$");

    /// <summary>Se impostata, sostituisce la ricerca nel sistema (prove e immagine di controllo).</summary>
    public static IReadOnlyList<VirtualPair>? Override { get; set; }

    public static int ComNumber(string port) =>
        port.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    public static IReadOnlyList<VirtualPair> ParsePairs(IEnumerable<(string Device, string Port)> entries)
    {
        var sides = new SortedDictionary<int, string?[]>();
        foreach (var (device, port) in entries)
        {
            var match = DeviceName.Match(device);
            if (!match.Success || !int.TryParse(match.Groups[2].Value, out var index)) continue;
            if (!sides.TryGetValue(index, out var pair)) sides[index] = pair = new string?[2];
            pair[match.Groups[1].Value == "1" ? 0 : 1] = port;
        }
        return sides
            .Where(p => p.Value[0] != null && p.Value[1] != null)
            .Select(p =>
            {
                string first = p.Value[0]!, second = p.Value[1]!;
                // Nelle coppie create dall'app la porta «alta» (da 101 in su) è quella dell'app.
                return ComNumber(second) > AppSideOffset && ComNumber(first) is > 0 and <= AppSideOffset
                    ? new VirtualPair(second, first, p.Key)
                    : new VirtualPair(first, second, p.Key);
            })
            .ToList();
    }

    /// <summary>Le coppie com0com presenti (sola lettura dell'elenco delle porte seriali di Windows).</summary>
    public static IReadOnlyList<VirtualPair> Pairs()
    {
        if (Override != null) return Override;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key == null) return Array.Empty<VirtualPair>();
            return ParsePairs(key.GetValueNames().Select(n => (n, key.GetValue(n) as string ?? "")).Where(e => e.Item2.Length > 0));
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return Array.Empty<VirtualPair>();
        }
    }

    private static string? Tool(string file) =>
        new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(f => Path.Combine(Environment.GetFolderPath(f), "com0com", file))
            .FirstOrDefault(File.Exists);

    public static bool IsDriverInstalled => Tool("setupc.exe") != null;

    // ---------- Comandi per com0com ----------

    /// <summary>
    /// «COM#» mette la porta fra le porte COM normali di Windows, visibile a tutti i programmi, e
    /// RealPortName ne sceglie il numero. EmuOverrun evita che un lato si blocchi se l'altro è chiuso.
    /// </summary>
    public static string InstallArguments(PairRequest request) =>
        $"install PortName=COM#,RealPortName=COM{request.Program},EmuOverrun=yes " +
        $"PortName=COM#,RealPortName=COM{request.App},EmuOverrun=yes";

    public static string RemoveArguments(int index) => $"remove {index}";

    /// <summary>
    /// Traduce gli argomenti della modalità amministratore («crea 21:121 …» oppure «elimina 3») nei comandi
    /// per com0com. Accetta soltanto numeri: nient'altro può arrivare a un comando con privilegi elevati.
    /// </summary>
    public static IReadOnlyList<string>? ParseHelper(IReadOnlyList<string> arguments)
    {
        if (arguments.Count < 2) return null;
        if (arguments[0] == "elimina")
            return arguments.Count == 2 && int.TryParse(arguments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index <= 9999
                ? new[] { RemoveArguments(index) }
                : null;
        if (arguments[0] != "crea" || arguments.Count > 33) return null;
        var commands = new List<string>();
        foreach (var item in arguments.Skip(1))
        {
            var match = CreateItem.Match(item);
            if (!match.Success) return null;
            int program = int.Parse(match.Groups[1].Value), app = int.Parse(match.Groups[2].Value);
            if (program is < 1 or > HighestComNumber || app is < 1 or > HighestComNumber || program == app) return null;
            commands.Add(InstallArguments(new PairRequest(program, app)));
        }
        return commands;
    }

    private static string HelperLog => Path.Combine(Store.Folder, "porte-virtuali.log");

    /// <summary>Eseguita dalla copia del programma avviata come amministratore. Restituisce il codice d'uscita.</summary>
    public static int RunHelper(IReadOnlyList<string> arguments)
    {
        var commands = ParseHelper(arguments);
        var tool = Tool("setupc.exe");
        if (commands == null) return 2;
        if (tool == null) return 3;
        var log = new StringBuilder($"{DateTime.Now:dd/MM/yyyy HH:mm:ss}{Environment.NewLine}");
        var result = 0;
        foreach (var command in commands)
        {
            log.AppendLine("setupc " + command);
            try
            {
                using var process = Process.Start(new ProcessStartInfo(tool, command)
                {
                    // setupc cerca i propri file nella cartella corrente.
                    WorkingDirectory = Path.GetDirectoryName(tool)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                })!;
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
                {
                    log.AppendLine(L.T("com0com non ha terminato in tempo."));
                    result = 4;
                    break;
                }
                log.AppendLine(output.Result + errors.Result).AppendLine($"codice {process.ExitCode}");
                if (process.ExitCode != 0) result = 1;
            }
            catch (Win32Exception ex)
            {
                log.AppendLine(ex.Message);
                result = 1;
                break;
            }
        }
        try
        {
            Directory.CreateDirectory(Store.Folder);
            File.WriteAllText(HelperLog, log.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    /// <summary>Crea le porte richieste con una sola richiesta di autorizzazione. Null se è andata bene.</summary>
    public static Task<string?> CreateAsync(IReadOnlyList<PairRequest> requests) =>
        ElevateAsync(new[] { "crea" }.Concat(requests.Select(r => $"{r.Program}:{r.App}")));

    public static Task<string?> RemoveAsync(int index) =>
        ElevateAsync(new[] { "elimina", index.ToString(CultureInfo.InvariantCulture) });

    private static async Task<string?> ElevateAsync(IEnumerable<string> arguments)
    {
        if (!IsDriverInstalled) return L.T("Il driver com0com non è installato su questo PC.");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, HelperOption + " " + string.Join(' ', arguments))
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            if (process == null) return L.T("Non è stato possibile avviare la gestione delle porte.");
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            await process.WaitForExitAsync(limit.Token);
            return process.ExitCode == 0 ? null : L.F($"com0com ha segnalato un problema (dettagli in {HelperLog}).");
        }
        catch (Win32Exception ex)
        {
            return ex.NativeErrorCode == 1223
                ? L.T("Operazione annullata: senza l'autorizzazione di Windows le porte non vengono modificate.")
                : L.T("Non è stato possibile gestire le porte: ") + ex.Message;
        }
        catch (OperationCanceledException)
        {
            return L.T("com0com non ha terminato in tempo: controlla le finestre aperte.");
        }
    }
}
