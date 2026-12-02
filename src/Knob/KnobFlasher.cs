using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.Knob;

public sealed record FirmwarePart(string Name, int Address, byte[] Data);

/// <summary>Il firmware della manopola incluso nel programma (cartella firmware/pacchetto).</summary>
public sealed record FirmwarePackage(string Version, IReadOnlyList<FirmwarePart> Parts)
{
    public int Size => Parts.Sum(p => p.Data.Length);

    /// <summary>Legge il pacchetto e controlla le impronte di ogni parte.</summary>
    public static FirmwarePackage Load(Func<string, byte[]?> open)
    {
        var text = open("descrizione.json") ?? throw new EspException(L.T("Il programma non contiene il firmware della manopola."));
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;
        if (root.GetProperty("chip").GetString() != "ESP32-S3" || root.GetProperty("flashByte").GetInt32() != EspLoader.FlashSize)
            throw new EspException(L.T("Il pacchetto del firmware è per un altro dispositivo."));
        var parts = new List<FirmwarePart>();
        foreach (var item in root.GetProperty("parti").EnumerateArray())
        {
            var name = item.GetProperty("file").GetString()!;
            var address = item.GetProperty("indirizzo").GetInt32();
            var data = open(name) ?? throw new EspException(L.F($"Nel firmware manca {name}."));
            if (data.Length != item.GetProperty("byte").GetInt32() ||
                !Convert.ToHexString(SHA256.HashData(data)).Equals(item.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new EspException(L.F($"La parte {name} del firmware è danneggiata."));
            if (address < 0 || address % 4096 != 0 || (long)address + data.Length > EspLoader.FlashSize)
                throw new EspException(L.F($"La parte {name} ha un indirizzo non valido."));
            parts.Add(new FirmwarePart(name, address, data));
        }
        var ordered = parts.OrderBy(p => p.Address).ToList();
        for (var i = 1; i < ordered.Count; i++)
            if (ordered[i].Address < ordered[i - 1].Address + (ordered[i - 1].Data.Length + 4095) / 4096 * 4096)
                throw new EspException(L.T("Le parti del firmware si sovrappongono."));
        if (ordered.Count == 0) throw new EspException(L.T("Il pacchetto del firmware è vuoto."));
        return new FirmwarePackage(root.GetProperty("versione").GetString()!, ordered);
    }

    private static FirmwarePackage? _embedded;

    /// <summary>Il firmware del CrowPanel 1,28" (il primo modello).</summary>
    public static FirmwarePackage Embedded => _embedded ??= LoadEmbedded("");

    private static FirmwarePackage? _embedded146;

    /// <summary>Il firmware incluso per il modello di manopola indicato.</summary>
    public static FirmwarePackage For(KnobModel model) => model.Id == KnobModels.CrowPanel146.Id
        ? _embedded146 ??= LoadEmbedded("146/")
        : Embedded;

    private static FirmwarePackage LoadEmbedded(string folder) => Load(name =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("firmware/" + folder + name);
        if (stream == null) return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    });
}

/// <summary>A che punto è il lavoro: frazione da 0 a 1 e descrizione.</summary>
public sealed record FlashProgress(double Fraction, string Text);

/// <summary>
/// Le tre operazioni sul CrowPanel: copia completa del firmware presente, installazione del firmware della
/// manopola e ripristino della copia. La copia di fabbrica si fa una volta sola, prima della prima scrittura, e
/// non viene mai sovrascritta; se non riesce, non si scrive nulla.
/// </summary>
public sealed class KnobFlasher
{
    private const int Block = 64 * 1024, SectorSize = 4096;
    private static readonly byte[] EmptyBlockMd5 = MD5.HashData(Filled(Block));
    private static readonly byte[] EmptySectorMd5 = MD5.HashData(Filled(SectorSize));

    private readonly Func<IEspPort> _openPort;
    private readonly string _folder;

    public KnobFlasher(Func<IEspPort> openPort, string? folder = null)
    {
        _openPort = openPort;
        _folder = folder ?? BackupFolder;
    }

    public static string BackupFolder => Path.Combine(Store.Folder, "crowpanel");

    /// <summary>Pause delle sequenze di riavvio (ridotte nelle prove).</summary>
    public int PauseMs { get; set; } = 100;

    /// <summary>Quanta memoria si copia (nelle prove meno di 16 MB, per far presto).</summary>
    public int BackupLength { get; set; } = EspLoader.FlashSize;

    public string BackupPath(string deviceKey) => Path.Combine(_folder, $"firmware-originale-{deviceKey}.bin");

    /// <summary>Esiste almeno una copia di un firmware di fabbrica.</summary>
    public bool HasAnyBackup() => Directory.Exists(_folder) && Directory.EnumerateFiles(_folder, "firmware-originale-*.bin").Any();

    private static byte[] Filled(int length)
    {
        var data = new byte[length];
        Array.Fill(data, (byte)0xFF);
        return data;
    }

    private T Run<T>(IProgress<FlashProgress> progress, Func<EspLoader, EspChip, T> work)
    {
        progress.Report(new FlashProgress(0, L.T("Metto il CrowPanel in modalità di caricamento…")));
        using var port = _openPort();
        var loader = new EspLoader(port) { PauseMs = PauseMs };
        loader.Connect();
        var chip = loader.Identify();
        if (chip.ChipId != EspLoader.ChipEsp32S3)
            throw new EspException(L.T("Il dispositivo collegato non è un ESP32-S3: non è il CrowPanel. Non è stato scritto nulla."));
        if (chip.SecureBoot || chip.Encrypted)
            throw new EspException(L.T("Questo dispositivo ha protezioni attive (avvio sicuro o memoria cifrata): non si tocca."));
        loader.PauseWatchdogs();
        loader.AttachFlash();
        var result = work(loader, chip);
        loader.Restart();
        return result;
    }

    /// <summary>Installa il firmware, facendo prima la copia di quello presente se serve.</summary>
    /// <param name="alreadyOurs">Il dispositivo sta già eseguendo il firmware della manopola.</param>
    public void Install(FirmwarePackage package, bool alreadyOurs, IProgress<FlashProgress> progress) =>
        Run(progress, (loader, chip) =>
        {
            var backup = BackupPath(chip.DeviceKey);
            var needsBackup = !alreadyOurs && !File.Exists(backup);
            var share = needsBackup ? 0.85 : 0;
            if (needsBackup) Backup(loader, backup, new Scaled(progress, 0, share));
            var done = 0;
            foreach (var part in package.Parts)
            {
                loader.Write(part.Address, part.Data, n =>
                {
                    done += n;
                    progress.Report(new FlashProgress(share + (1 - share) * done / package.Size,
                        L.F($"Scrivo il firmware {package.Version}: {done / 1024} di {package.Size / 1024} KB")));
                });
            }
            progress.Report(new FlashProgress(1, L.T("Firmware scritto e controllato. Riavvio il CrowPanel…")));
            return true;
        });

    /// <summary>Rimette la copia del firmware che il dispositivo aveva prima.</summary>
    public void Restore(IProgress<FlashProgress> progress) =>
        Run(progress, (loader, chip) =>
        {
            var path = BackupPath(chip.DeviceKey);
            if (!File.Exists(path))
                throw new EspException(L.T("Non c'è una copia del firmware di fabbrica di questo dispositivo su questo PC."));
            var image = File.ReadAllBytes(path);
            var recorded = File.Exists(path + ".sha256") ? File.ReadAllText(path + ".sha256").Trim() : "";
            if (image.Length != BackupLength || !recorded.Equals(Convert.ToHexString(SHA256.HashData(image)), StringComparison.OrdinalIgnoreCase))
                throw new EspException(L.T("La copia del firmware sul PC è incompleta o modificata: non la scrivo."));
            for (var address = 0; address < image.Length; address += Block)
            {
                var length = Math.Min(Block, image.Length - address);
                var part = image.AsSpan(address, length);
                progress.Report(new FlashProgress((double)address / image.Length, L.F($"Ripristino: {address / 1024} di {image.Length / 1024} KB")));
                // Si riscrivono solo le zone diverse.
                if (loader.Md5(address, length).AsSpan().SequenceEqual(MD5.HashData(part))) continue;
                loader.Write(address, part);
            }
            progress.Report(new FlashProgress(1, L.T("Firmware di prima ripristinato e controllato. Riavvio il CrowPanel…")));
            return true;
        });

    private void Backup(EspLoader loader, string path, IProgress<FlashProgress> progress)
    {
        var image = Filled(BackupLength);
        var what = L.T("Copio il firmware presente (una volta sola)");
        // Prima si trovano le zone non vuote: quelle vuote non serve leggerle.
        var sectors = new List<int>();
        for (var address = 0; address < BackupLength; address += Block)
        {
            progress.Report(new FlashProgress(0.1 * address / BackupLength, what + L.T(": cerco le zone usate…")));
            var length = Math.Min(Block, BackupLength - address);
            if (length == Block && loader.Md5(address, Block).AsSpan().SequenceEqual(EmptyBlockMd5)) continue;
            for (var sector = address; sector < address + length; sector += SectorSize)
                if (!loader.Md5(sector, SectorSize).AsSpan().SequenceEqual(EmptySectorMd5)) sectors.Add(sector);
        }
        var total = Math.Max(1, sectors.Count * SectorSize);
        var done = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var reported = -1000L;
        foreach (var sector in sectors)
        {
            var span = image.AsSpan(sector, SectorSize);
            loader.Read(sector, span, n =>
            {
                done += n;
                if (clock.ElapsedMilliseconds - reported < 250) return;
                reported = clock.ElapsedMilliseconds;
                var left = done > 0 ? clock.Elapsed.TotalSeconds * (total - done) / done : 0;
                progress.Report(new FlashProgress(0.1 + 0.85 * done / total,
                    L.F($"{what}: {done / 1024} di {total / 1024} KB") + (done > 32 * 1024 ? L.F($", circa {Duration(left)} ancora") : "")));
            });
            if (!loader.Md5(sector, SectorSize).AsSpan().SequenceEqual(MD5.HashData(span)))
                throw new EspException(L.F($"La copia non corrisponde alla memoria (indirizzo 0x{sector:X}). Non è stato scritto nulla: riprova."));
        }
        // Un controllo finale sull'intera copia.
        progress.Report(new FlashProgress(0.97, what + L.T(": controllo finale…")));
        if (!loader.Md5(0, BackupLength).AsSpan().SequenceEqual(MD5.HashData(image)))
            throw new EspException(L.T("La copia completa non corrisponde alla memoria. Non è stato scritto nulla: riprova."));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, image);
        File.WriteAllText(path + ".sha256", Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant());
        File.Move(temporary, path);
        progress.Report(new FlashProgress(1, L.T("Copia del firmware salvata sul PC.")));
    }

    private static string Duration(double seconds) =>
        seconds < 90 ? $"{Math.Ceiling(seconds / 10) * 10:0} s" : $"{Math.Ceiling(seconds / 60):0} min";

    private sealed class Scaled : IProgress<FlashProgress>
    {
        private readonly IProgress<FlashProgress> _target;
        private readonly double _from, _length;

        public Scaled(IProgress<FlashProgress> target, double from, double length) =>
            (_target, _from, _length) = (target, from, length);

        public void Report(FlashProgress value) => _target.Report(value with { Fraction = _from + _length * value.Fraction });
    }
}
