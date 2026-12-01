// Strumento per le traduzioni di IU4QRW Radio station Control. Si avvia dalla cartella del progetto:
//   dotnet run --project strumenti\Traduzioni -- verifica .        controlla che ogni testo abbia l'inglese
//   dotnet run --project strumenti\Traduzioni -- chiavi . out.txt  elenco numerato dei testi senza inglese
//   dotnet run --project strumenti\Traduzioni -- unisci . out.txt tradotti1.txt ...   aggiunge «numero|inglese»
//   dotnet run --project strumenti\Traduzioni -- analizza . cartella      testi non ancora marcati
//   dotnet run --project strumenti\Traduzioni -- avvolgi . cartella scelte.txt        marca i testi scelti
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Traduzioni;

Console.OutputEncoding = Encoding.UTF8;
if (args.Length < 2)
{
    Console.WriteLine("uso: verifica|chiavi|unisci|analizza|avvolgi <cartella del progetto> ...");
    return 2;
}
var radice = Path.GetFullPath(args[1]);
var dizionario = Path.Combine(radice, "src", "Localization", "en.json");

Dictionary<string, string> Leggi() => File.Exists(dizionario)
    ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(dizionario)) ?? new()
    : new();

List<(string Chiave, string Dove)> Tutte() =>
    CodiceCSharp.Chiavi(radice).Concat(CodiceXaml.Chiavi(radice)).GroupBy(k => k.Chiave, StringComparer.Ordinal)
        .Select(g => g.First()).ToList();

static string Linea(string s) => s.Replace("\\", "\\\\").Replace("\r", "").Replace("\n", "\\n");
// Molte frasi sono pezzi uniti uno all'altro: spazi e a capo all'inizio e alla fine devono restare quelli dell'italiano.
static string ConSpazi(string italiano, string inglese) => italiano.Trim().Length == 0 ? italiano
    : italiano[..^italiano.TrimStart().Length] + inglese.Trim() + italiano[italiano.TrimEnd().Length..];
static string DaLinea(string s) =>Regex.Replace(s, @"\\(.)", m => m.Groups[1].Value == "n" ? "\n" : m.Groups[1].Value);
static string Segnaposto(string s) =>
    string.Join(",", Regex.Matches(s.Replace("{{", "").Replace("}}", ""), @"\{(\d+)[^}]*\}").Select(m => m.Groups[1].Value).OrderBy(x => x));

switch (args[0])
{
    case "analizza":
    {
        var cartella = Directory.CreateDirectory(args[2]).FullName;
        var (candidati, esclusi) = CodiceCSharp.Analizza(radice);
        var numero = 0;
        File.WriteAllLines(Path.Combine(cartella, "candidati.tsv"),
            candidati.Select(c => $"{++numero}\t{(c.Dubbio ? "?" : "")}\t{c.File}:{c.Riga}\t{Testi.Riga(c.Testo, 110)}"));
        File.WriteAllLines(Path.Combine(cartella, "esclusi.tsv"),
            esclusi.Select(c => $"{c.Contesto}\t{c.File}:{c.Riga}\t{Testi.Riga(c.Testo, 90)}"));
        var (convertiti, daGuardare) = CodiceXaml.Converti(radice, scrivi: false, new HashSet<string>());
        File.WriteAllLines(Path.Combine(cartella, "xaml.tsv"), convertiti);
        File.WriteAllLines(Path.Combine(cartella, "xaml-da-guardare.txt"), daGuardare);
        // Testi esclusi perché confrontati, ma che altrove verrebbero tradotti: da controllare a mano.
        var marcati = candidati.Select(c => c.Testo).ToHashSet(StringComparer.Ordinal);
        File.WriteAllLines(Path.Combine(cartella, "conflitti.txt"), esclusi.Where(e => marcati.Contains(e.Testo))
            .Select(e => $"{e.Contesto}\t{e.File}:{e.Riga}\t{Testi.Riga(e.Testo)}"));
        Console.WriteLine($"candidati {candidati.Count} (dubbi {candidati.Count(c => c.Dubbio)}), esclusi {esclusi.Count}, XAML {convertiti.Count}");
        return 0;
    }
    case "avvolgi":
    {
        // Il file delle scelte: «salta: 3 7 12-20», «aggiungi: 40» (per i dubbi), «xaml-salta: testo».
        var (candidati, _) = CodiceCSharp.Analizza(radice);
        var salta = new HashSet<int>();
        var aggiungi = new HashSet<int>();
        var xamlSalta = new HashSet<string>(StringComparer.Ordinal);
        foreach (var riga in File.ReadAllLines(args[3]))
        {
            if (riga.StartsWith("xaml-salta:", StringComparison.Ordinal)) { xamlSalta.Add(riga["xaml-salta:".Length..].Trim()); continue; }
            var due = riga.Split(':', 2);
            if (due.Length != 2) continue;
            var elenco = due[0] == "salta" ? salta : due[0] == "aggiungi" ? aggiungi : null;
            if (elenco == null) continue;
            foreach (var pezzo in due[1].Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var estremi = pezzo.Split('-').Select(int.Parse).ToArray();
                for (var n = estremi[0]; n <= estremi[^1]; n++) elenco.Add(n);
            }
        }
        var scelti = candidati.Select((c, i) => (c, n: i + 1))
            .Where(x => x.c.Dubbio ? aggiungi.Contains(x.n) : !salta.Contains(x.n)).Select(x => x.c).ToList();
        var quanti = CodiceCSharp.Avvolgi(radice, scelti);
        var (convertiti, _) = CodiceXaml.Converti(radice, scrivi: true, xamlSalta);
        Console.WriteLine($"marcati {quanti} testi nel codice e {convertiti.Count} nei file XAML");
        return 0;
    }
    case "chiavi":
    {
        var inglese = Leggi();
        var mancanti = Tutte().Where(k => !inglese.ContainsKey(k.Chiave)).ToList();
        File.WriteAllLines(args[2], mancanti.Select((k, i) => $"{i + 1}|{Linea(k.Chiave)}"));
        File.WriteAllText(args[2] + ".json", JsonSerializer.Serialize(mancanti.Select(k => k.Chiave).ToList()));
        File.WriteAllLines(args[2] + ".dove", mancanti.Select((k, i) => $"{i + 1}|{k.Dove}"));
        Console.WriteLine($"testi senza inglese: {mancanti.Count}");
        return 0;
    }
    case "unisci":
    {
        var numerati = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(args[2] + ".json"))!;
        var inglese = Leggi();
        var errori = 0;
        foreach (var file in args.Skip(3))
            foreach (var riga in File.ReadAllLines(file).Where(r => r.Length > 0))
            {
                var due = riga.Split('|', 2);
                if (due.Length != 2 || !int.TryParse(due[0], out var n) || n < 1 || n > numerati.Count)
                {
                    Console.WriteLine($"riga non valida in {Path.GetFileName(file)}: {riga}");
                    errori++;
                    continue;
                }
                var chiave = numerati[n - 1];
                // «=» vuol dire: in inglese è uguale.
                var testo = due[1] == "=" ? chiave : DaLinea(due[1]);
                if (Segnaposto(chiave) != Segnaposto(testo))
                {
                    Console.WriteLine($"segnaposto diversi al numero {n}: {Testi.Riga(testo)}");
                    errori++;
                    continue;
                }
                inglese[chiave] = testo;
            }
        var usate = Tutte().Select(k => k.Chiave).ToHashSet(StringComparer.Ordinal);
        var ordinato = new SortedDictionary<string, string>(
            inglese.Where(k => usate.Contains(k.Key)).ToDictionary(k => k.Key, k => ConSpazi(k.Key, k.Value)), StringComparer.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(dizionario)!);
        File.WriteAllText(dizionario, JsonSerializer.Serialize(ordinato, new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n", new UTF8Encoding(false));
        Console.WriteLine($"en.json: {ordinato.Count} testi; mancano {usate.Count - ordinato.Count}; errori {errori}");
        return errori == 0 ? 0 : 1;
    }
    case "verifica":
    {
        var inglese = Leggi();
        var tutte = Tutte();
        var problemi = 0;
        foreach (var (chiave, dove) in tutte)
        {
            if (!inglese.TryGetValue(chiave, out var testo)) { Console.WriteLine($"manca ({dove}): {Testi.Riga(chiave)}"); problemi++; }
            else if (Segnaposto(chiave) != Segnaposto(testo)) { Console.WriteLine($"segnaposto ({dove}): {Testi.Riga(chiave)}"); problemi++; }
            else if (ConSpazi(chiave, testo) != testo) { Console.WriteLine($"spazi all'inizio o alla fine ({dove}): {Testi.Riga(chiave)}"); problemi++; }
        }
        var usate = tutte.Select(k => k.Chiave).ToHashSet(StringComparer.Ordinal);
        foreach (var inutile in inglese.Keys.Where(k => !usate.Contains(k))) { Console.WriteLine("non più usato: " + Testi.Riga(inutile)); problemi++; }
        Console.WriteLine($"{tutte.Count} testi, {problemi} problemi");
        return problemi == 0 ? 0 : 1;
    }
    default:
        Console.WriteLine("comando sconosciuto: " + args[0]);
        return 2;
}
