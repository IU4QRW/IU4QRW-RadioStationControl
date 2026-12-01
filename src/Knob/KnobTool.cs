using System.IO;
using System.Text;

namespace DualRigControl.Knob;

/// <summary>L'opzione «--manopola»: controlla o carica il CrowPanel scrivendo un rapporto su file.</summary>
public static class KnobTool
{
    private sealed class Report : IProgress<FlashProgress>
    {
        private readonly string _path;
        private string _lastText = "";
        private long _lastAt = -10_000;

        public Report(string path)
        {
            _path = path;
            File.WriteAllText(_path, "", Encoding.UTF8);
        }

        public void Line(string text) => File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss}  {text}{Environment.NewLine}", Encoding.UTF8);

        void IProgress<FlashProgress>.Report(FlashProgress value)
        {
            // Una riga ogni dieci secondi, più quelle che cambiano fase.
            var phase = value.Text.Split(':')[0];
            if (phase == _lastText && Environment.TickCount64 - _lastAt < 10_000) return;
            _lastText = phase;
            _lastAt = Environment.TickCount64;
            Line($"{value.Fraction:P0}  {value.Text}");
        }
    }

    public static int Run(string action, string reportPath, string? wanted)
    {
        var report = new Report(reportPath);
        try
        {
            var ports = EspPorts.Present();
            var port = wanted == null ? ports.Count == 1 ? ports[0] : null
                : ports.FirstOrDefault(p => p.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (port == null)
            {
                report.Line($"Porte USB di Espressif presenti: {(ports.Count == 0 ? "nessuna" : string.Join(", ", ports))}. " +
                            "Indica con --porta quella del CrowPanel.");
                return 2;
            }
            report.Line($"Porta {port}.");
            switch (action)
            {
                case "info":
                    Describe(port, report);
                    return 0;
                case "installa":
                    var package = FirmwarePackage.Embedded;
                    report.Line($"Installo il firmware {package.Version} (prima la copia di quello presente, se manca).");
                    new KnobFlasher(() => new EspSerialPort(port)).Install(package, alreadyOurs: false, new SyncProgress(report));
                    report.Line("Finito.");
                    return 0;
                case "prova":
                    return Try(port, report);
                case "registra":
                    return Record(port, report);
                default:
                    report.Line("Azione sconosciuta: usa info, installa, prova o registra.");
                    return 2;
            }
        }
        catch (Exception ex) when (ex is EspException or IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            report.Line("ERRORE: " + ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Parla con il firmware della manopola senza nessuna radio: mostra una schermata di esempio in ricezione e
    /// poi una in trasmissione (solo disegnata), e annota ciò che la manopola manda.
    /// </summary>
    private static int Try(string port, Report report)
    {
        var received = new Dictionary<string, int>();
        var version = "";
        var encoder = "";
        var turned = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long lastAt = -1, longestGap = 0;
        using (var link = new SerialKnobTransport(port))
        {
            link.Line += line =>
            {
                if (line.StartsWith("K1 SELFTEST ", StringComparison.Ordinal))
                {
                    lock (received) encoder = line["K1 SELFTEST ".Length..].Trim();
                    return;
                }
                var message = KnobProtocol.Parse(line);
                if (message == null) return;
                lock (received)
                {
                    if (message.Kind == KnobEventKind.Turn) turned += message.Steps;
                    // La pausa più lunga fra due messaggi, passato l'inizio (dove arrivano quelli in coda).
                    var now = clock.ElapsedMilliseconds;
                    if (lastAt >= 1000) longestGap = Math.Max(longestGap, now - lastAt);
                    lastAt = now;
                    received[message.Kind.ToString()] = received.GetValueOrDefault(message.Kind.ToString()) + 1;
                    if (message.Kind == KnobEventKind.Hello) version = message.Version;
                }
            };
            link.Start();
            link.Send(KnobProtocol.HelloRequest);
            var rx = new KnobRadioState(true, false, "PROVA - nessuna radio", 14_200_000, "USB", "Auto 100 Hz", 0.55, "S9", 0, "", 0, "", false);
            var tx = rx with { Transmitting = true, Power = 0.6, PowerText = "50%", Swr = 0.2, SwrText = "1.5" };
            // Trenta secondi, con la frequenza che cambia come girando la manopola.
            for (var i = 0; i < 300; i++)
            {
                if (i == 20) link.Send(KnobProtocol.HelloRequest);
                // Il firmware prova da sé la lettura dell'encoder, con un encoder finto.
                if (i == 30) link.Send("K1 SELFTEST?");
                var state = i is >= 100 and < 150 ? tx : rx;
                link.Send(KnobProtocol.Show(state with { FrequencyHz = 14_200_000 + i * 100 }, i < 100 ? "Schermata di prova" : ""));
                Thread.Sleep(100);
            }
        }
        lock (received)
        {
            report.Line(version.Length > 0 ? $"La manopola risponde: firmware {version}." : "La manopola non si è presentata.");
            report.Line("Messaggi ricevuti: " + (received.Count == 0 ? "nessuno" : string.Join(", ", received.Select(p => $"{p.Key} {p.Value}"))));
            report.Line($"Pausa più lunga fra due messaggi: {longestGap} ms (il programma ferma la trasmissione oltre {KnobViewModel.SilenceMs} ms).");
            report.Line("Autoverifica del firmware (encoder e gesto sullo schermo): " +(encoder.Length > 0 ? encoder : "nessuna risposta (firmware precedente alla 1.1.0?)"));
            report.Line($"Scatti ricevuti girando la manopola durante la prova: {turned}.");
            return version.Length > 0 && longestGap < KnobViewModel.SilenceMs && encoder == "ok" ? 0 : 1;
        }
    }

    /// <summary>Chiede alla manopola una registrazione dell'encoder (15 s) e controlla che arrivi tutta.</summary>
    private static int Record(string port, Report report)
    {
        var lines = new List<string>();
        var ended = new ManualResetEventSlim();
        var expected = -1;
        using (var link = new SerialKnobTransport(port))
        {
            link.Line += line =>
            {
                if (KnobProtocol.Parse(line) is not { Kind: KnobEventKind.Record } message) return;
                lock (lines)
                {
                    if (message.Text.StartsWith("END ", StringComparison.Ordinal))
                    {
                        expected = int.Parse(message.Text[4..], System.Globalization.CultureInfo.InvariantCulture);
                        ended.Set();
                    }
                    else lines.Add(message.Text);
                }
            };
            link.Start();
            link.Send(KnobProtocol.RecordRequest);
            // La manopola resta collegata finché le si parla, come quando c'è il programma.
            for (var i = 0; i < 400 && !ended.IsSet; i++)
            {
                link.Send(KnobProtocol.Show(new KnobRadioState(true, false, "PROVA - registro", 14_200_000, "USB", "100 Hz",
                    0.4, "S7", 0, "", 0, "", false), "REGISTRO: gira"));
                ended.Wait(100);
            }
        }
        lock (lines)
        {
            report.Line($"Righe registrate ricevute: {lines.Count}; annunciate dalla manopola: {(expected < 0 ? "nessuna fine" : expected)}.");
            foreach (var line in lines.Take(20)) report.Line("  " + line);
            return expected >= 0 && expected == lines.Count ? 0 : 1;
        }
    }

    private sealed class SyncProgress : IProgress<FlashProgress>
    {
        private readonly IProgress<FlashProgress> _report;
        public SyncProgress(Report report) => _report = report;
        public void Report(FlashProgress value) => _report.Report(value);
    }

    /// <summary>Solo lettura: che chip è, e com'è divisa la sua memoria. Alla fine lo riavvia.</summary>
    private static void Describe(string port, Report report)
    {
        using var serial = new EspSerialPort(port);
        var loader = new EspLoader(serial);
        loader.Connect();
        report.Line("Bootloader raggiunto.");
        var chip = loader.Identify();
        report.Line($"Chip {chip.ChipId} (9 = ESP32-S3), avvio sicuro: {chip.SecureBoot}, memoria cifrata: {chip.Encrypted}, " +
                    $"copia presente: {File.Exists(new KnobFlasher(() => serial).BackupPath(chip.DeviceKey))}.");
        if (chip.ChipId == EspLoader.ChipEsp32S3)
        {
            loader.PauseWatchdogs();
            loader.AttachFlash();
            var table = new byte[4096];
            loader.Read(0x8000, table);
            var verified = loader.Md5(0x8000, table.Length).AsSpan().SequenceEqual(System.Security.Cryptography.MD5.HashData(table));
            report.Line($"Lettura della memoria verificata con MD5: {verified}.");
            for (var i = 0; i + 32 <= table.Length && table[i] == 0xAA && table[i + 1] == 0x50; i += 32)
            {
                var name = Encoding.ASCII.GetString(table, i + 12, 16).TrimEnd('\0');
                report.Line($"  zona «{name}» da 0x{BitConverter.ToUInt32(table, i + 4):X} lunga {BitConverter.ToUInt32(table, i + 8) / 1024} KB");
            }
            var used = 0;
            var empty = System.Security.Cryptography.MD5.HashData(Enumerable.Repeat((byte)0xFF, 65536).ToArray());
            for (var address = 0; address < EspLoader.FlashSize; address += 65536)
                if (!loader.Md5(address, 65536).AsSpan().SequenceEqual(empty)) used++;
            report.Line($"Blocchi di 64 KB non vuoti: {used} su 256.");
        }
        loader.Restart();
        report.Line("CrowPanel riavviato. Nulla è stato scritto nella memoria flash.");
    }
}
