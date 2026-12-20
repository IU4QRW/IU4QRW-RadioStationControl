// Ft8Listen - esempio d'uso di Ft8RealtimeDecoder: decodifica FT8 dalla scheda audio
// (come la finestra Band Activity di WSJT-X) oppure da file WAV riprodotti come flusso.
using System.Globalization;
using Ft8Decoder;
using Ft8Decoder.Audio;
using Ft8Decoder.Radio;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        Ft8Listen - decodifica FT8/FT4/Q65/FST4/FST4W/WSPR/JT65/JT9/MSK144 in tempo reale

          Ft8Listen devices
              Elenca i dispositivi di ingresso audio.

          Ft8Listen listen [--device N|nome] [--depth 3] [--rx 1500] [--mycall X] [--hiscall Y]
                           [--hisgrid JN54] [--latency 0.0] [--threads N] [--log file.txt] [-v]
              Cattura dalla scheda audio (12 kHz mono) e decodifica ogni periodo a 41/47/50
              simboli, come WSJT-X. L'orologio del PC deve essere sincronizzato (NTP).

          Ft8Listen play <cartella|file.wav ...> [--speed 1] [--depth 3] [-v]
              Riproduce i WAV come un flusso continuo, con l'ora presa dal nome del file
              (..._hhmmss.wav). --speed 1 = tempo reale, 0 = il piu' veloce possibile.

          Ft8Listen tx "<messaggio>" [--freq 1500] [--slot even|odd] [--device N|nome] [--level 0.5]
                       [--txdelay 0.2] [--mycall X] [--dxcall Y] [--wav periodo.wav]
              Trasmette il messaggio nel prossimo periodo della sequenza (pari = :00/:30,
              dispari = :15/:45), con l'audio a 0,5 s dall'inizio come WSJT-X. Senza --cat il
              PTT va comandato dal VOX della radio (gli istanti di PTT vengono solo stampati).
              Con --wav scrive invece un periodo di 15 s a 12 kHz, senza usare l'audio.

          Ft8Listen tune [--freq 1500] [--seconds 10] [--device N|nome] [--level 0.5]
              Tono fisso per regolare livello e ALC.

          Ft8Listen cat --cat COM7 [--cat-baud 38400] [--cat-addr B6] [--dial 14074000] [--usbd]
              Legge dalla radio Icom (CI-V) modello, frequenza, modo e PTT. Con --dial imposta
              la frequenza, con --usbd il modo USB-D per FT8. Non trasmette.

          Ft8Listen qso --mycall X --mygrid JN54 (--cq [--slot even|odd] | --call DXCALL)
                        [--in N|nome] [--out N|nome] [--freq 1500] [--level 0.3] [--max-qso 1]
                        [--watchdog 6] [--repeats 5] [--rrr] [--adif log.adi] [--dry-run] [opzioni CAT]
              Sequenza automatica del QSO come "Auto Seq" di WSJT-X (Tx1..Tx6). Con --cq chiama
              CQ e risponde al chiamante piu' forte; con --call aspetta di sentire DXCALL e lo
              chiama nel periodo opposto. Si ferma dopo --max-qso QSO, dopo --repeats
              trasmissioni senza risposta (--call) o, fuori da un QSO, dopo --watchdog minuti.
              --dry-run decodifica e mostra cosa trasmetterebbe, senza audio ne' PTT.

          Opzioni CAT per tx e tune: --cat COM7 [--cat-baud 38400] [--cat-addr B6] [--dial Hz] [--usbd] [--usbmod]
              PTT tramite CI-V (1C 00); --dial e --usbd impostano la radio prima di trasmettere.
              --usbmod porta il menu DATA MOD su USB (es. da LAN) e lo rimette com'era alla fine.
              Il PTT viene sempre rilasciato alla fine, anche con Ctrl+C o in caso di errore.

        --mode ft4 (listen, play, tx, qso) usa FT4: periodi di 7,5 s, decodifica a 6,048 s, audio
        di trasmissione a 0,3 s dall'inizio del periodo e RR73 sempre, come WSJT-X. Default ft8.
        --mode q65 [--period 15|30|60|120|300] [--submode A..E] usa Q65 (default Q65-60A): decodifica
        a 13,8/27,6/56,4/117,5/296,6 s, audio a 0,5 s (periodi fino a 30 s) o 1 s. In ricezione anche
        --ntol 50 (tolleranza in Hz intorno a --rx), --avg (media dei periodi, azzerata dopo una
        decodifica sulla frequenza RX), --drift N (ricerca della deriva fino a N Hz; 50 = anche q5).
        --mode fst4 [--period 15|30|60|120|300|900|1800] usa FST4 (default FST4-60): decodifica alla fine
        del segnale come WSJT-X, nella banda --flow 600 .. --fhigh 1400 Hz, --ntol 100 intorno a --rx per le
        ipotesi a priori, --nb 0 (soppressore di disturbi in %, -1 = automatico), --single (solo --rx).
        --mode fst4w [--period 120|300|900|1800] usa FST4W (default 120 s, --rx 1500 --ntol 100); in
        trasmissione messaggi WSPR ("IU4QRW JN54 30"). Audio a 1 s dall'inizio (0,5 s in FST4-15).
        --mode wspr usa WSPR-2 (periodi di 120 s): decodifica wsprd a 114 s (--depth 1 = -qB, 2 = -C 500 -o 4,
        3 = anche -d, come WSJT-X), --dial Hz per la frequenza RF dei risultati; in trasmissione --freq e' il
        centro del segnale (la "Tx" di WSJT-X, 1400..1600 Hz) e il messaggio e' "IU4QRW JN54 30",
        "PJ4/IU4QRW 30" o "<IU4QRW> JN54AP 30". Audio a 1 s dall'inizio dei minuti pari o dispari.
        --mode jt65 [--submode A..C] usa JT65 (periodi di 60 s): decodifica a 50,1 s come WSJT-X nella banda
        --flow 200 .. --fhigh 2700 Hz (--rx e --ntol 20 per la decodifica singola con --single); in trasmissione
        --freq e' il tono di sincronismo (la "Tx" di WSJT-X), audio a 1 s dall'inizio del minuto.
        --mode jt9 usa JT9A (periodi di 60 s): decodifica a 49,8 s come WSJT-X, prima intorno a --rx (--ntol 20)
        poi nella banda --flow 200 .. --fhigh 2700 Hz; in trasmissione --freq e' il tono di sincronismo.
        --mode msk144 [--period 5|10|15|30] usa MSK144 (meteor scatter, default 15 s): decodifica ogni 0,3 s
        intorno a --rx (default 1500, --ntol 50), --short per i messaggi brevi MSK40 ("<IU4QRW K1ABC> R+03"),
        --swl per la modalita' SWL; in trasmissione il frame si ripete per tutto il periodo (toni 1000/2000 Hz).
        --mode jt4 [--submode A..G] usa JT4 (periodi di 60 s): decodifica a 50,7 s come WSJT-X un solo segnale
        intorno a --rx (--ntol 50), --avg per la media dei periodi, --deep per la ricerca profonda (con
        --mycall/--hiscall/--hisgrid e CALL3.TXT di --datadir); in trasmissione --freq e' il tono piu' basso.
        -v mostra anche la durata di ogni passaggio. 'devices' elenca ingressi e uscite.
        """);
    return 0;
}

var o = ParseOptions(args.Skip(1).ToArray(), out var positional);
try
{
    return args[0] switch
    {
        "devices" => ListDevices(),
        "listen" => Listen(o),
        "play" => Play(positional, o),
        "tx" => Transmit(positional, o),
        "tune" => Tune(o),
        "cat" => CatStatus(o),
        "qso" => Qso(o),
        _ => Fail($"comando sconosciuto: {args[0]}")
    };
}
catch (Exception ex) when (ex is IOException or ArgumentException or FileNotFoundException or InvalidDataException or TimeoutException)
{
    return Fail(ex.Message);
}

static int ListDevices()
{
    Console.WriteLine("Ingressi (listen --device):");
    var d = WaveInSource.Devices();
    if (d.Count == 0) Console.WriteLine("  nessuno");
    for (int i = 0; i < d.Count; i++) Console.WriteLine($"{i,3}  {d[i]}");
    Console.WriteLine("Uscite (tx/tune --device):");
    d = WaveOutSink.Devices();
    if (d.Count == 0) Console.WriteLine("  nessuna");
    for (int i = 0; i < d.Count; i++) Console.WriteLine($"{i,3}  {d[i]}");
    return 0;
}

static DigitalMode ModeOf(Dictionary<string, string> o) => o.GetValueOrDefault("mode", "ft8").ToLowerInvariant() switch
{
    "ft8" => DigitalMode.Ft8,
    "ft4" => DigitalMode.Ft4,
    "q65" => DigitalMode.Q65,
    "fst4" => DigitalMode.Fst4,
    "fst4w" => DigitalMode.Fst4W,
    "wspr" => DigitalMode.Wspr,
    "jt65" => DigitalMode.Jt65,
    "jt9" => DigitalMode.Jt9,
    "msk144" => DigitalMode.Msk144,
    "jt4" => DigitalMode.Jt4,
    var x => throw new ArgumentException($"--mode {x}: usare ft8, ft4, q65, fst4, fst4w, wspr, jt65, jt9, msk144 o jt4"),
};

// Q65, FST4, FST4W, WSPR: periodo T/R (0 negli altri modi; default 60 s, 120 s in FST4W e WSPR); Q65: sottomodo A..E
static int TrOf(Dictionary<string, string> o) => ModeOf(o) is not (DigitalMode.Q65 or DigitalMode.Fst4 or DigitalMode.Fst4W or DigitalMode.Wspr or DigitalMode.Jt65 or DigitalMode.Jt9 or DigitalMode.Msk144 or DigitalMode.Jt4) ? 0 :
    (int)Ft8Period.PeriodSeconds(ModeOf(o), int.Parse(o.GetValueOrDefault("period", "0")));

static int SubOf(Dictionary<string, string> o)
{
    string s = o.GetValueOrDefault("submode", "A").ToUpperInvariant();
    char last = ModeOf(o) switch { DigitalMode.Jt65 => 'C', DigitalMode.Jt4 => 'G', _ => 'E' };
    int k = s.Length == 1 && s[0] >= 'A' && s[0] <= last ? s[0] - 'A' : -1;
    return k >= 0 ? k : throw new ArgumentException($"--submode {s}: usare A..{last}");
}

static string ModeName(DigitalMode mode, int tr, int sub) => mode switch
{
    DigitalMode.Q65 => $"Q65-{tr}{(char)('A' + sub)}",
    DigitalMode.Fst4 or DigitalMode.Fst4W => $"{mode.ToString().ToUpperInvariant()}-{tr}",
    DigitalMode.Jt65 => $"JT65{(char)('A' + sub)}",
    DigitalMode.Msk144 => $"MSK144-{tr}",
    DigitalMode.Jt4 => $"JT4{(char)('A' + sub)}",
    _ => mode.ToString().ToUpperInvariant(),
};

static int OutputDevice(Dictionary<string, string> o)
{
    if (!o.TryGetValue("device", out var dv)) return -1;
    int dev = int.TryParse(dv, out int di) ? di : WaveOutSink.FindDevice(dv);
    if (dev < 0) throw new ArgumentException($"uscita non trovata: {dv} (vedi 'Ft8Listen devices')");
    return dev;
}

// ---------------------------------------------------------------- CAT (Icom CI-V)

static IcomCiv? OpenCat(Dictionary<string, string> o)
{
    if (!o.TryGetValue("cat", out var port)) return null;
    int baud = int.Parse(o.GetValueOrDefault("cat-baud", "38400"));
    byte? addr = o.TryGetValue("cat-addr", out var a) ? byte.Parse(a.TrimEnd('h', 'H'), NumberStyles.HexNumber) : null;
    var civ = new IcomCiv(port, baud, addr);
    // chiusura del programma (anche dalla X della finestra): la radio torna in ricezione
    AppDomain.CurrentDomain.ProcessExit += (_, _) => civ.Dispose();
    Console.WriteLine($"CAT: {civ.ModelName} (CI-V {civ.Address:X2}h) su {port} a {baud} baud");
    if (o.TryGetValue("dial", out var dial))
    {
        civ.SetFrequencyHz(long.Parse(dial));
        Console.WriteLine($"CAT: frequenza impostata a {civ.ReadFrequencyHz() / 1e6:0.000000} MHz");
    }
    if (o.ContainsKey("usbd"))
    {
        civ.SetMode(IcomMode.Usb, data: true);
        Console.WriteLine($"CAT: modo {civ.ReadMode()}");
    }
    if (o.TryGetValue("power", out var pw))
    {
        double before = civ.ReadRfPowerPercent();
        civ.SetRfPowerPercent(double.Parse(pw, CultureInfo.InvariantCulture));
        Console.WriteLine($"CAT: potenza RF {before:0}% -> {civ.ReadRfPowerPercent():0}% (verra' rimessa com'era alla fine)");
    }
    if (o.TryGetValue("setmode", out var sm))
    {
        // --setmode MODO[-D][:filtro], es. fm:2, usb-d, lsb:3 (per rimettere la radio com'era)
        var parts = sm.Split(':');
        string mn = parts[0].ToUpperInvariant();
        bool data = mn.EndsWith("-D");
        if (data) mn = mn[..^2];
        if (!Enum.TryParse<IcomMode>(mn.Replace("-", ""), true, out var im)) throw new ArgumentException($"--setmode {sm}: modo sconosciuto");
        civ.SetMode(im, data, parts.Length > 1 ? int.Parse(parts[1]) : 1);
        Console.WriteLine($"CAT: modo {civ.ReadMode()}");
    }
    if (o.ContainsKey("usbmod"))
    {
        var change = civ.SelectUsbDataModulation();
        Console.WriteLine(change == null ? "CAT: DATA MOD gia' su USB" : $"CAT: {change} (verra' rimesso com'era alla fine)");
    }
    return civ;
}

static int CatStatus(Dictionary<string, string> o)
{
    if (!o.ContainsKey("cat")) return Fail("specificare la porta: --cat COM7");
    using var civ = OpenCat(o)!;
    Console.WriteLine($"Frequenza: {civ.ReadFrequencyHz() / 1e6:0.000000} MHz");
    Console.WriteLine($"Modo:      {civ.ReadMode()}");
    Console.WriteLine($"PTT:       {(civ.ReadPtt() ? "TRASMISSIONE" : "ricezione")}");
    try { Console.WriteLine($"Potenza:   {civ.ReadRfPowerPercent():0}%"); } catch (IOException) { }
    if (civ.KnowsDataModulation) Console.WriteLine($"DATA MOD:  {civ.ReadDataModulation()}{(civ.ReadDataModulation() is "USB" or "MIC,USB" ? "" : "   (l'audio USB non modula in USB-D: usare --usbmod)")}");
    return 0;
}

static Ft8Transmitter CreateTransmitter(Dictionary<string, string> o, IcomCiv? civ)
{
    int dev = OutputDevice(o);
    var tx = new Ft8Transmitter(new WaveOutSink(dev, Ft8Encoder.TxSampleRate), disposeSink: true)
    {
        Level = double.Parse(o.GetValueOrDefault("level", "0.5")),
        TxDelaySeconds = double.Parse(o.GetValueOrDefault("txdelay", "0.2")),
    };
    tx.Ptt += on =>
    {
        civ?.SetPtt(on);    // un errore su PTT ON interrompe la trasmissione
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff}  PTT {(on ? "ON" : "OFF")}{(civ != null ? " (CAT)" : "")}");
    };
    tx.PttError += ex => Console.Error.WriteLine($"ATTENZIONE: rilascio del PTT non riuscito ({ex.Message}): controllare la radio!");
    Console.WriteLine($"Uscita: {(dev < 0 ? "dispositivo predefinito" : WaveOutSink.Devices()[dev])}, livello {tx.Level:0.00}");
    return tx;
}

static int Transmit(List<string> pos, Dictionary<string, string> o)
{
    if (pos.Count < 1) return Fail("specificare il messaggio tra virgolette");
    var mode = ModeOf(o);
    int tr = TrOf(o), sub = mode is DigitalMode.Q65 or DigitalMode.Jt65 or DigitalMode.Jt4 ? SubOf(o) : 0;
    var enc = new Ft8Encoder(mode, tr, sub) { MyCall = o.GetValueOrDefault("mycall", ""), DxCall = o.GetValueOrDefault("dxcall", "") };
    var msg = enc.Encode(string.Join(' ', pos));
    if (!msg.IsValid) return Fail($"messaggio non codificabile: {msg.Message}");
    float freq = float.Parse(o.GetValueOrDefault("freq", "1500"));
    Ft8Slot? slot = o.GetValueOrDefault("slot") switch { "even" => Ft8Slot.Even, "odd" => Ft8Slot.Odd, null => null, var x => throw new ArgumentException($"--slot {x}: usare even o odd") };
    Console.WriteLine($"Messaggio {ModeName(mode, tr, sub)}: {msg.Sent}   ({(msg.I3 >= 0 ? (msg.N3 >= 0 ? $"tipo {msg.I3}.{msg.N3}, " : $"tipo {msg.I3}, ") : "")}{freq:0} Hz)");
    Console.WriteLine($"Toni: {(mode is DigitalMode.Q65 or DigitalMode.Jt65 ? string.Join(' ', msg.Tones) : mode == DigitalMode.Msk144 ? string.Concat(msg.Tones.Take(Ft8Encoder.Msk144FrameSymbols(msg.Tones))) : string.Concat(msg.Tones))}");
    if (string.Join(' ', msg.Message.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)) != msg.Sent)
        Console.WriteLine($"Attenzione: verra' trasmesso \"{msg.Sent}\" (testo richiesto: \"{msg.Message}\")");

    if (o.TryGetValue("wav", out var wavPath))
    {
        // un periodo (15 s FT8, 7,5 s FT4, T/R Q65) a 12 kHz con DT = 0, come lo riceverebbe WSJT-X:
        // FT8 dal campione 6000 (0,5 s); FT4 con il primo simbolo dati a 0,5 s (rampa a 0,452 s);
        // Q65 a 0,5 s (periodi fino a 30 s) o 1 s; FST4/FST4W a 1 s (0,5 s in FST4-15)
        var wave = Ft8Encoder.Synthesize(msg, freq, 12000);
        var pcm = new short[(int)(Ft8Period.PeriodSeconds(mode, tr) * 12000)];
        var sig = Ft8Encoder.ToPcm16(wave, double.Parse(o.GetValueOrDefault("level", "0.5")));
        int at = mode switch { DigitalMode.Ft4 => 6000 - 576, DigitalMode.Ft8 => 6000, _ => (int)(Ft8Period.TxAudioDelaySeconds(mode, tr) * 12000) };
        sig.AsSpan(0, Math.Min(sig.Length, pcm.Length - at)).CopyTo(pcm.AsSpan(at));
        WavFile.WritePcm16Mono(wavPath, pcm, 12000);
        Console.WriteLine($"Scritto {wavPath}");
        return 0;
    }

    using var civ = OpenCat(o);
    using var tx = CreateTransmitter(o, civ);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    var start = tx.NextTransmitPeriod(slot, mode, tr);
    Console.WriteLine($"Trasmissione nel periodo {start:HH:mm:ss} UTC  -  Ctrl+C per interrompere");
    try
    {
        var r = tx.TransmitAsync(msg, freq, slot, cts.Token).GetAwaiter().GetResult();
        Console.WriteLine(r.Completed
            ? $"Trasmesso: periodo {r.PeriodStartUtc:HH:mm:ss}, audio dalle {r.AudioStartUtc:HH:mm:ss.fff}" + (r.SkippedSeconds > 0 ? $" (saltati {r.SkippedSeconds:0.00} s iniziali)" : "")
            : "Interrotto.");
    }
    catch (OperationCanceledException) { Console.WriteLine("Interrotto."); }
    return 0;
}

static int Tune(Dictionary<string, string> o)
{
    float freq = float.Parse(o.GetValueOrDefault("freq", "1500"));
    double secs = double.Parse(o.GetValueOrDefault("seconds", "10"));
    using var civ = OpenCat(o);
    using var tx = CreateTransmitter(o, civ);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    Console.WriteLine($"Tono a {freq:0} Hz per {secs:0} s  -  Ctrl+C per interrompere");
    try { tx.TuneAsync(freq, TimeSpan.FromSeconds(secs), cts.Token).GetAwaiter().GetResult(); }
    catch (OperationCanceledException) { }
    return 0;
}

static Ft8DecodeOptions DecodeOptions(Dictionary<string, string> o)
{
    var d = new Ft8DecodeOptions
    {
        Depth = int.Parse(o.GetValueOrDefault("depth", "3")),
        RxFrequencyHz = int.Parse(o.GetValueOrDefault("rx", "1500")),
        MyCall = o.GetValueOrDefault("mycall", ""),
        HisCall = o.GetValueOrDefault("hiscall", ""),
        HisGrid = o.GetValueOrDefault("hisgrid", ""),
    };
    // FST4: banda di decodifica F Low .. F High (default di WSJT-X 600..1400 Hz)
    if (ModeOf(o) == DigitalMode.Fst4)
        d = d with { MinFrequencyHz = int.Parse(o.GetValueOrDefault("flow", "600")), MaxFrequencyHz = int.Parse(o.GetValueOrDefault("fhigh", "1400")) };
    // JT65: banda di ricerca nfa..nfb (default di WSJT-X 200..2700 Hz in HF)
    if (ModeOf(o) is DigitalMode.Jt65 or DigitalMode.Jt9)
        d = d with { MinFrequencyHz = int.Parse(o.GetValueOrDefault("flow", "200")), MaxFrequencyHz = int.Parse(o.GetValueOrDefault("fhigh", "2700")) };
    return d;
}

// Collega l'uscita del decoder alla console (e al log)
static Ft8RealtimeDecoder CreateDecoder(Dictionary<string, string> o, TextWriter? log)
{
    var mode = ModeOf(o);
    Ft8Decoder.Dsp.Q65DecodeOptions? q65 = null;
    if (mode == DigitalMode.Q65)
    {
        q65 = new Ft8Decoder.Dsp.Q65DecodeOptions
        {
            TrPeriod = TrOf(o),
            SubMode = SubOf(o),
            Ntol = int.Parse(o.GetValueOrDefault("ntol", "50")),
            MaxDrift = int.Parse(o.GetValueOrDefault("drift", "0")),
            Depth = o.ContainsKey("avg") ? 16 | 128 : 0,   // + profondita' 1..3 da --depth
        };
        Console.WriteLine($"Modo {ModeName(mode, q65.TrPeriod, q65.SubMode)}: decodifica a {Ft8RealtimeDecoder.Q65DecodeAtSeconds(q65.TrPeriod):0.0} s" +
                          (o.ContainsKey("avg") ? ", media dei periodi attiva" : ""));
    }
    Ft8Decoder.Dsp.Fst4DecodeOptions? fst4 = null;
    if (mode is DigitalMode.Fst4 or DigitalMode.Fst4W)
    {
        fst4 = new Ft8Decoder.Dsp.Fst4DecodeOptions
        {
            TrPeriod = TrOf(o),
            Ntol = int.Parse(o.GetValueOrDefault("ntol", "100")),
            NoiseBlanker = int.Parse(o.GetValueOrDefault("nb", "0")),
            SingleDecode = o.ContainsKey("single"),
        };
        var dop = DecodeOptions(o);
        Console.WriteLine($"Modo {ModeName(mode, fst4.TrPeriod, 0)}: decodifica a {Ft8RealtimeDecoder.Fst4DecodeAtBlocks(fst4.TrPeriod) * 0.288:0.0} s, " +
                          (mode == DigitalMode.Fst4W ? $"{dop.RxFrequencyHz} +/- {fst4.Ntol} Hz" : $"banda {dop.MinFrequencyHz}..{dop.MaxFrequencyHz} Hz"));
    }
    Ft8Decoder.Dsp.Jt65Options? jt65 = null;
    if (mode == DigitalMode.Jt65)
    {
        jt65 = new Ft8Decoder.Dsp.Jt65Options
        {
            SubMode = SubOf(o),
            Ntol = int.Parse(o.GetValueOrDefault("ntol", "20")),
            NExpDecode = o.ContainsKey("single") ? 32 : 0,
        };
        var dop = DecodeOptions(o);
        Console.WriteLine($"Modo {ModeName(mode, 60, jt65.SubMode)}: decodifica a {Ft8RealtimeDecoder.Jt65DecodeAtBlocks * 0.288:0.0} s, " +
                          (o.ContainsKey("single") ? $"{dop.RxFrequencyHz} +/- {jt65.Ntol} Hz" : $"banda {dop.MinFrequencyHz}..{dop.MaxFrequencyHz} Hz"));
    }
    Ft8Decoder.Dsp.Jt9Options? jt9 = null;
    if (mode == DigitalMode.Jt9)
    {
        jt9 = new Ft8Decoder.Dsp.Jt9Options { Ntol = int.Parse(o.GetValueOrDefault("ntol", "20")) };
        var dop = DecodeOptions(o);
        Console.WriteLine($"Modo JT9A: decodifica a {jt9.NHSym * 0.288:0.0} s, {dop.RxFrequencyHz} +/- {jt9.Ntol} Hz e banda {dop.MinFrequencyHz}..{dop.MaxFrequencyHz} Hz");
    }
    Ft8Decoder.Dsp.Msk144Options? msk = null;
    if (mode == DigitalMode.Msk144)
    {
        msk = new Ft8Decoder.Dsp.Msk144Options
        {
            Ntol = int.Parse(o.GetValueOrDefault("ntol", "50")),
            ShortMessages = o.ContainsKey("short"),
            Swl = o.ContainsKey("swl"),
        };
        var dop = DecodeOptions(o);
        Console.WriteLine($"Modo {ModeName(mode, TrOf(o), 0)}: decodifica ogni 0,3 s, {dop.RxFrequencyHz} +/- {msk.Ntol} Hz" +
                          (msk.ShortMessages ? ", messaggi brevi" : "") + (msk.Swl ? ", SWL" : ""));
    }
    Ft8Decoder.Dsp.Jt4Options? jt4 = null;
    if (mode == DigitalMode.Jt4)
    {
        jt4 = new Ft8Decoder.Dsp.Jt4Options
        {
            SubMode = SubOf(o),
            Ntol = int.Parse(o.GetValueOrDefault("ntol", "50")),
            Depth = (o.ContainsKey("avg") ? 16 : 0) | (o.ContainsKey("deep") ? 32 : 0),   // + profondita' 1..3 da --depth
            DataDir = o.GetValueOrDefault("datadir"),
        };
        var dop = DecodeOptions(o);
        Console.WriteLine($"Modo {ModeName(mode, 60, jt4.SubMode)}: decodifica a {Ft8RealtimeDecoder.Jt4DecodeAtBlocks * 0.288:0.0} s, {dop.RxFrequencyHz} +/- {jt4.Ntol} Hz" +
                          (o.ContainsKey("avg") ? ", media dei periodi" : "") + (o.ContainsKey("deep") ? ", ricerca profonda" : ""));
    }
    var rt = new Ft8RealtimeDecoder(DecodeOptions(o), mode: mode, q65: q65, fst4: fst4, jt65: jt65, jt9: jt9,
        msk144: msk, mskTrPeriod: mode == DigitalMode.Msk144 ? TrOf(o) : 15, jt4: jt4);
    if (mode == DigitalMode.Wspr)
    {
        rt.WsprDialMHz = o.TryGetValue("dial", out var dh) ? long.Parse(dh) / 1e6 : 0;
        var wo = Ft8Decoder.Dsp.WsprOptions.ForDepth(rt.Options.Depth, rt.WsprDialMHz);
        Console.WriteLine($"Modo WSPR: decodifica a {Ft8RealtimeDecoder.WsprDecodeAtBlocks * 0.288:0.0} s, wsprd {string.Join(' ', wo.ToArgs())}");
    }
    if (o.TryGetValue("threads", out var th)) rt.MaxDegreeOfParallelism = int.Parse(th);
    bool verbose = o.ContainsKey("v");
    var outLock = new object();
    rt.Decoded += d =>
    {
        if (d.Wspr is { } w)
        {
            // come la finestra WSPR di WSJT-X: UTC dB DT Freq(MHz) Drift Messaggio (con -v la riga di ALL_WSPR.TXT)
            lock (outLock)
            {
                Console.WriteLine(verbose ? w.AllWsprLine() : w.ConsoleLine());
                log?.WriteLine(w.AllWsprLine());
                log?.Flush();
            }
            return;
        }
        if (d.Jt4 is { } j4)
        {
            // come WSJT-X in JT4: hhmm dB DT Freq $* Messaggio flag (d = ricerca profonda, cifra = qualita'/periodi)
            string l4 = d.ToString().TrimEnd();
            lock (outLock)
            {
                Console.WriteLine(l4);
                log?.WriteLine(l4);
                log?.Flush();
            }
            return;
        }
        if (d.Msk144 is { } mk)
        {
            // come WSJT-X in MSK144: hhmmss dB T Freq & Messaggio
            lock (outLock)
            {
                Console.WriteLine(mk.ConsoleLine().TrimEnd());
                log?.WriteLine(mk.ConsoleLine().TrimEnd());
                log?.Flush();
            }
            return;
        }
        string dt = verbose ? $"{d.Decode.Dt,5:0.00}" : $"{d.Decode.Dt,4:0.0}";
        // come la Band Activity di WSJT-X: FT8 '~', FT4 '+', Q65 ':' con il tipo q0..q5 (+ periodi mediati), FST4 '`'
        string sep = d.Q65 != null ? ":" : d.Fst4 != null ? "`" : d.Jt65 != null ? "#" : d.Jt9 != null ? "@" : rt.Mode == DigitalMode.Ft4 ? "+" : "~";
        string flags = d.Q65 is { } q ? " " + q.Flags : d.Decode.ApType > 0 ? $" a{d.Decode.ApType}" : "";
        string line = $"{d.PeriodStartUtc:HHmmss} {d.Decode.Snr,3} {dt} {d.Decode.FrequencyHz,4:0} {sep}  " +
                      $"{(d.Fst4 is { } f4 ? f4.DisplayMessage : d.Decode.Message),-37}{flags}";
        lock (outLock)
        {
            Console.WriteLine(line);
            log?.WriteLine(line);
            log?.Flush();
        }
    };
    rt.StageCompleted += s =>
    {
        if (!verbose) return;
        lock (outLock)
            Console.WriteLine($"         passaggio {s.Stage}: {s.Decodes} nuove, decodifica {s.DecodeTime.TotalMilliseconds:0} ms" +
                              (s.QueueDelay.TotalMilliseconds >= 1 ? $", attesa {s.QueueDelay.TotalMilliseconds:0} ms" : ""));
    };
    rt.Error += ex => { lock (outLock) Console.Error.WriteLine($"errore: {ex.Message}"); };
    rt.PeriodStarted += t => { lock (outLock) Console.WriteLine(rt.Mode == DigitalMode.Ft4 ? $"------ {t:HH:mm:ss.f}" : $"------ {t:HH:mm:ss}"); };
    return rt;
}

static int Listen(Dictionary<string, string> o)
{
    int device = -1;
    if (o.TryGetValue("device", out var dv))
    {
        device = int.TryParse(dv, out int di) ? di : WaveInSource.FindDevice(dv);
        if (device < 0) return Fail($"dispositivo non trovato: {dv} (vedi 'Ft8Listen devices')");
    }
    var devices = WaveInSource.Devices();
    Console.WriteLine($"Ingresso: {(device < 0 ? "dispositivo predefinito" : devices[device])}  -  Ctrl+C per uscire");

    using var log = o.TryGetValue("log", out var lp) ? new StreamWriter(lp, append: true) : null;
    using var rt = CreateDecoder(o, log);
    using var src = new WaveInSource(device) { LatencySeconds = double.Parse(o.GetValueOrDefault("latency", "0")) };

    // potenza media d'ingresso del periodo in dB (0 dB = 1 unita' rms dei campioni a 16 bit)
    double sumSq = 0; long count = 0;
    DateTime? prev = null;
    var levelLock = new object();
    rt.PeriodStarted += t =>
    {
        lock (levelLock)
        {
            if (count > 0 && prev != null) Console.WriteLine($"       livello del periodo {prev:HHmmss}: {10 * Math.Log10(sumSq / count + 1e-9):0} dB");
            sumSq = 0; count = 0; prev = t;
        }
    };
    src.DataAvailable += (samples, t) =>
    {
        double s = 0;
        foreach (short v in samples) s += (double)v * v;
        lock (levelLock) { sumSq += s; count += samples.Length; }
        rt.Write(samples, t);
    };
    src.Error += ex => Console.Error.WriteLine($"audio: {ex.Message}");

    var quit = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
    src.Start();
    quit.Wait();
    src.Stop();
    return 0;
}

// ---------------------------------------------------------------- QSO automatico

static int Qso(Dictionary<string, string> o)
{
    string my = o.GetValueOrDefault("mycall", "").ToUpperInvariant();
    string grid = o.GetValueOrDefault("mygrid", "").ToUpperInvariant();
    if (my.Length == 0) return Fail("specificare --mycall");
    bool dry = o.ContainsKey("dry-run");
    float freq = float.Parse(o.GetValueOrDefault("freq", "1500"));
    int maxQso = int.Parse(o.GetValueOrDefault("max-qso", "1"));
    double watchdog = double.Parse(o.GetValueOrDefault("watchdog", "6"));
    Ft8Slot slot = o.GetValueOrDefault("slot", "even") switch { "even" => Ft8Slot.Even, "odd" => Ft8Slot.Odd, var x => throw new ArgumentException($"--slot {x}: usare even o odd") };
    var mode = ModeOf(o);
    if (mode == DigitalMode.Wspr) return Fail("WSPR non prevede QSO: usare listen e tx");
    if (mode is DigitalMode.Jt65 or DigitalMode.Jt9 or DigitalMode.Msk144 or DigitalMode.Jt4) return Fail($"QSO automatico {mode.ToString().ToUpperInvariant()} non ancora disponibile: usare listen e tx");
    int tr = TrOf(o), sub = mode == DigitalMode.Q65 ? SubOf(o) : 0;
    double periodSec = Ft8Period.PeriodSeconds(mode, tr);
    if (mode == DigitalMode.Ft4 && o.ContainsKey("rrr")) Console.WriteLine("FT4: --rrr ignorato (WSJT-X usa sempre RR73)");

    var seq = new Ft8QsoSequencer(my, grid)
    {
        Mode = mode,
        TrPeriod = tr,
        TxFrequencyHz = freq,
        UseRR73 = mode == DigitalMode.Ft4 || !o.ContainsKey("rrr"),
        MaxRepeats = int.Parse(o.GetValueOrDefault("repeats", "5")),
    };
    bool cqMode = o.ContainsKey("cq");
    if (cqMode) seq.CallCq(slot);
    else if (o.TryGetValue("call", out var dxArg)) seq.Call(dxArg);
    else return Fail("specificare --cq oppure --call NOMINATIVO");

    int inDev = -1;
    if (o.TryGetValue("in", out var iv))
    {
        inDev = int.TryParse(iv, out int ii) ? ii : WaveInSource.FindDevice(iv);
        if (inDev < 0) return Fail($"ingresso non trovato: {iv} (vedi 'Ft8Listen devices')");
    }
    Console.WriteLine($"Ingresso: {(inDev < 0 ? "dispositivo predefinito" : WaveInSource.Devices()[inDev])}");

    // radio e trasmettitore (non in prova)
    using var civ = dry ? null : OpenCat(o);
    long? dial = civ?.ReadFrequencyHz() ?? (o.TryGetValue("dial", out var d0) ? long.Parse(d0) : null);
    var txo = new Dictionary<string, string>(o);
    txo.Remove("device");
    if (o.TryGetValue("out", out var ov)) txo["device"] = ov;
    if (!txo.ContainsKey("level")) txo["level"] = "0.3";
    using var tx = dry ? null : CreateTransmitter(txo, civ);
    var enc = new Ft8Encoder(mode, tr, sub) { MyCall = my };

    var outLock = new object();
    void Say(string text) { lock (outLock) Console.WriteLine(text); }
    seq.Info += m => Say($"{DateTime.UtcNow:HHmmss}  ** {m}");
    int logged = 0;
    StreamWriter? adif = null;
    if (o.TryGetValue("adif", out var adifPath))
    {
        bool isNew = !File.Exists(adifPath) || new FileInfo(adifPath).Length == 0;
        adif = new StreamWriter(adifPath, append: true);
        if (isNew) adif.WriteLine("Ft8Listen ADIF export <adif_ver:5>3.1.4 <programid:9>Ft8Listen <eoh>");
    }
    using var adifOwner = adif;
    seq.QsoLogged += q =>
    {
        logged++;
        Say($"{DateTime.UtcNow:HHmmss}  ** LOG: {q.DxCall} {q.DxGrid} inviato {q.ReportSent:+00;-00} ricevuto {(q.ReportReceived is int r ? r.ToString("+00;-00") : "-")}" +
            $"  {q.StartUtc:HH:mm}-{q.EndUtc:HH:mm} UTC");
        if (adif != null) { adif.WriteLine(AdifRecord(q, dial, my, grid, mode)); adif.Flush(); }
    };

    using var rt = CreateDecoder(o, null);
    rt.Decoded += d => seq.OnDecode(d.PeriodStartUtc, d.Decode);
    DateTime lastDecoded = DateTime.MinValue;
    var stageDone = new AutoResetEvent(false);
    rt.StageCompleted += st =>
    {
        if (st.Stage != rt.FinalStage) return;
        lock (outLock) if (st.PeriodStartUtc > lastDecoded) lastDecoded = st.PeriodStartUtc;
        stageDone.Set();
    };
    using var src = new WaveInSource(inDev);
    src.DataAvailable += (samples, t) => rt.Write(samples, t);
    src.Error += ex => Say($"audio: {ex.Message}");

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    Say(cqMode ? $"CQ da {my} {grid} nei periodi {(slot == Ft8Slot.Even ? "pari" : "dispari")} a {freq:0} Hz" : $"Attendo di sentire {seq.DxCall}...");
    if (dry) Say("PROVA: nessuna trasmissione.");
    Say("Ctrl+C per fermare.");
    src.Start();

    var started = DateTime.UtcNow;
    Task<Ft8TxResult>? txTask = null;
    long periodTicks = TimeSpan.FromSeconds(periodSec).Ticks;
    long period = (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / periodTicks;
    // ultimo istante utile per decidere: FT8 0,6 s dopo l'inizio (audio a 0,5 s); FT4 0,2 s (audio a 0,3 s);
    // Q65, FST4, FST4W 0,1 s dopo la partenza dell'audio (0,5 o 1 s)
    double decideBy = mode switch { DigitalMode.Ft4 => 0.2, DigitalMode.Ft8 => 0.6, _ => Ft8Period.TxAudioDelaySeconds(mode, tr) + 0.1 };
    try
    {
        while (!cts.IsCancellationRequested)
        {
            period++;
            var start = new DateTime(DateTime.UnixEpoch.Ticks + period * periodTicks, DateTimeKind.Utc);
            var prev = start.AddSeconds(-periodSec);
            // si decide appena il periodo precedente e' decodificato per intero (al massimo decideBy s dopo l'inizio)
            while (!cts.IsCancellationRequested && DateTime.UtcNow < start.AddSeconds(decideBy))
            {
                bool ready;
                lock (outLock) ready = lastDecoded >= prev;
                if (ready && DateTime.UtcNow >= start.AddSeconds(-1)) break;
                stageDone.WaitOne(50);
            }
            if (cts.IsCancellationRequested) break;
            if (DateTime.UtcNow > start.AddSeconds(mode == DigitalMode.Ft4 ? 1 : 2)) continue;    // periodo perso (pausa del sistema?)

            bool inQso = seq.State is Ft8QsoState.Report or Ft8QsoState.RogerReport or Ft8QsoState.Rogers or Ft8QsoState.SignOff;
            if (logged >= maxQso && !inQso) { Say($"{maxQso} QSO completati: fine."); break; }
            if (!cqMode && seq.State == Ft8QsoState.Idle) { Say("Sequenza terminata."); break; }
            if (!inQso && (DateTime.UtcNow - started).TotalMinutes > watchdog) { Say($"Watchdog: {watchdog} minuti, fine (--watchdog per cambiarlo)."); break; }

            rt.Options = rt.Options with
            {
                MyCall = my,
                HisCall = seq.DxCall ?? "",
                HisGrid = seq.DxGrid ?? "",
                QsoProgress = seq.QsoProgress,
                RxFrequencyHz = (int)Math.Round(seq.DxFrequencyHz ?? freq),
            };
            var req = seq.Next(start);
            if (req == null) continue;
            // il QSO appena chiuso ha raggiunto il limite: niente nuovo CQ
            if (req.Step == "Tx6" && logged >= maxQso) { Say($"{maxQso} QSO completati: fine."); break; }
            enc.DxCall = seq.DxCall ?? "";
            var m = enc.Encode(req.Message);
            Say($"{start:HHmmss}  >> {req.Step}  {m.Sent,-30} deciso a {(DateTime.UtcNow - start).TotalSeconds:+0.00;-0.00} s{(dry ? "   (prova: non trasmesso)" : "")}");
            if (!m.IsValid) { Say($"messaggio non codificabile: {req.Message}; fine."); break; }
            if (tx == null) continue;
            txTask?.Wait();
            txTask = tx.TransmitAsync(m, freq, req.Slot, cts.Token);
            _ = txTask.ContinueWith(t =>
            {
                if (t.IsFaulted) { Say($"errore di trasmissione: {t.Exception!.GetBaseException().Message}"); cts.Cancel(); }
            }, TaskScheduler.Default);
        }
    }
    finally
    {
        seq.Stop();
        try { txTask?.Wait(); } catch (AggregateException) { }
        src.Stop();
    }
    Say($"QSO completati: {logged}");
    return 0;
}

static string AdifRecord(Ft8QsoLog q, long? dialHz, string my, string grid, DigitalMode mode = DigitalMode.Ft8)
{
    static string F(string name, string? v) => string.IsNullOrEmpty(v) ? "" : $"<{name}:{v.Length}>{v} ";
    string? band = null, freqMhz = null;
    if (dialHz is long d)
    {
        double mhz = (d + q.TxFrequencyHz) / 1e6;
        freqMhz = mhz.ToString("0.000000", CultureInfo.InvariantCulture);
        band = mhz switch
        {
            < 2 => "160m", < 4 => "80m", < 5.5 => "60m", < 7.3 => "40m", < 10.2 => "30m", < 14.4 => "20m", < 18.2 => "17m",
            < 21.5 => "15m", < 25 => "12m", < 30 => "10m", < 54 => "6m", < 71 => "4m", < 148 => "2m", _ => "70cm",
        };
    }
    // ADIF: FT4, Q65, FST4 e FST4W sono sottomodi di MFSK
    string modeTag = mode switch
    {
        DigitalMode.Ft4 => F("mode", "MFSK") + F("submode", "FT4"),
        DigitalMode.Q65 => F("mode", "MFSK") + F("submode", "Q65"),
        DigitalMode.Fst4 => F("mode", "MFSK") + F("submode", "FST4"),
        DigitalMode.Fst4W => F("mode", "MFSK") + F("submode", "FST4W"),
        _ => F("mode", "FT8"),
    };
    return F("call", q.DxCall) + F("gridsquare", q.DxGrid) + modeTag +
           F("rst_sent", q.ReportSent.ToString("+00;-00")) + F("rst_rcvd", q.ReportReceived?.ToString("+00;-00")) +
           F("qso_date", q.StartUtc.ToString("yyyyMMdd")) + F("time_on", q.StartUtc.ToString("HHmmss")) +
           F("qso_date_off", q.EndUtc.ToString("yyyyMMdd")) + F("time_off", q.EndUtc.ToString("HHmmss")) +
           F("band", band) + F("freq", freqMhz) + F("station_callsign", my) + F("my_gridsquare", grid) + "<eor>";
}

static int Play(List<string> pos, Dictionary<string, string> o)
{
    var wavs = new List<string>();
    foreach (var p in pos)
    {
        if (Directory.Exists(p)) wavs.AddRange(Directory.GetFiles(p, "*.wav").OrderBy(f => f));
        else if (File.Exists(p)) wavs.Add(p);
        else return Fail($"non trovato: {p}");
    }
    if (wavs.Count == 0) return Fail("nessun file WAV");
    double speed = double.Parse(o.GetValueOrDefault("speed", "1"));

    using var rt = CreateDecoder(o, null);
    var mode = rt.Mode;
    double periodSec = Ft8Period.PeriodSeconds(mode, rt.TrPeriod);
    var day = DateTime.UtcNow.Date;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    double streamSeconds = 0;
    const int block = 600;   // 50 ms
    foreach (var w in wavs)
    {
        var pcm = WavFile.ReadPcm16Mono12k(w);
        int utc = WavFile.UtcFromFileName(w);
        var start = day + new TimeSpan(utc / 10000, utc / 100 % 100, utc % 100);
        // FT4: WSJT-X tronca i secondi nel nome (..._000007 per il periodo delle 00:00:07,5)
        if (mode == DigitalMode.Ft4) start = Ft8Period.StartOf(start.AddSeconds(0.6), mode);
        int n = Math.Min(pcm.Length, (int)(Ft8RealtimeDecoder.SampleRate * periodSec));
        for (int i = 0; i < n; i += block)
        {
            int len = Math.Min(block, n - i);
            rt.Write(pcm.AsSpan(i, len), start.AddSeconds((double)i / Ft8RealtimeDecoder.SampleRate));
            if (speed > 0)
            {
                streamSeconds += (double)len / Ft8RealtimeDecoder.SampleRate;
                double wait = streamSeconds / speed - sw.Elapsed.TotalSeconds;
                if (wait > 0.002) Thread.Sleep(TimeSpan.FromSeconds(wait));
            }
        }
        if (speed > 0) { streamSeconds = Math.Ceiling(streamSeconds / periodSec) * periodSec; }   // eventuale coda del periodo
    }
    rt.Flush();
    rt.WaitIdle();
    return 0;
}

static Dictionary<string, string> ParseOptions(string[] a, out List<string> positional)
{
    var d = new Dictionary<string, string>();
    positional = [];
    for (int i = 0; i < a.Length; i++)
    {
        if (a[i] == "-v") d["v"] = "1";
        else if (a[i].StartsWith("--"))
        {
            string k = a[i][2..];
            if (k is not ("usbd" or "usbmod" or "cq" or "rrr" or "dry-run" or "avg" or "single") && i + 1 < a.Length && !a[i + 1].StartsWith("--")) d[k] = a[++i];
            else d[k] = "1";
        }
        else positional.Add(a[i]);
    }
    return d;
}

static int Fail(string msg)
{
    Console.Error.WriteLine(msg);
    return 1;
}
