using System.Runtime.Versioning;

namespace Ft8Decoder.Radio;

/// <summary>Modi operativi Icom (byte del comando 0x01/0x04/0x06).</summary>
public enum IcomMode : byte { Lsb = 0x00, Usb = 0x01, Am = 0x02, Cw = 0x03, Rtty = 0x04, Fm = 0x05, CwR = 0x07, RttyR = 0x08 }

/// <summary>Modo letto dalla radio: modo, filtro (1..3) e modo dati (USB-D...).</summary>
public readonly record struct IcomModeInfo(IcomMode Mode, int Filter, bool Data)
{
    public override string ToString() => $"{Mode.ToString().ToUpperInvariant()}{(Data ? "-D" : "")} FIL{Filter}";
}

/// <summary>Risposta NG (0xFA) della radio a un comando.</summary>
public sealed class IcomCommandRejectedException(string message) : IOException(message);

/// <summary>Una trama CI-V: FE FE destinatario mittente corpo... FD.</summary>
internal sealed record CivFrame(byte To, byte From, byte[] Body)
{
    public const byte Preamble = 0xFE, End = 0xFD, Ok = 0xFB, Ng = 0xFA, Collision = 0xFC;
    public bool IsOk => Body.Length == 1 && Body[0] == Ok;
    public bool IsNg => Body.Length == 1 && Body[0] == Ng;
    public bool StartsWith(ReadOnlySpan<byte> prefix) => Body.AsSpan().StartsWith(prefix);

    public static byte[] Build(byte to, byte from, ReadOnlySpan<byte> body)
    {
        var bytes = new byte[body.Length + 5];
        bytes[0] = Preamble; bytes[1] = Preamble; bytes[2] = to; bytes[3] = from;
        body.CopyTo(bytes.AsSpan(4));
        bytes[^1] = End;
        return bytes;
    }
}

/// <summary>
/// Ricompone le trame dal flusso di byte (come CivFrameParser di IU4QRW-RadioStationControl):
/// FC (collisione) o un FE a meta' trama scartano la trama in corso.
/// </summary>
internal sealed class CivFrameParser
{
    private const int MaxFrame = 2048;
    private readonly List<byte> _buffer = new(256);
    private int _preambles;
    private bool _inFrame;

    public void Feed(ReadOnlySpan<byte> data, Action<CivFrame> onFrame)
    {
        foreach (var b in data)
        {
            if (b == CivFrame.Collision) { _inFrame = false; _buffer.Clear(); _preambles = 0; continue; }
            if (b == CivFrame.Preamble)
            {
                if (_inFrame) { _inFrame = false; _buffer.Clear(); _preambles = 0; }
                _preambles++;
                continue;
            }
            if (!_inFrame)
            {
                if (_preambles >= 2 && b != CivFrame.End) { _inFrame = true; _buffer.Clear(); _buffer.Add(b); }
                _preambles = 0;
                continue;
            }
            if (b == CivFrame.End)
            {
                if (_buffer.Count >= 3) onFrame(new CivFrame(_buffer[0], _buffer[1], _buffer.GetRange(2, _buffer.Count - 2).ToArray()));
                _inFrame = false;
                _buffer.Clear();
                continue;
            }
            _buffer.Add(b);
            if (_buffer.Count > MaxFrame) { _inFrame = false; _buffer.Clear(); }
        }
    }
}

/// <summary>
/// Controllo di una radio Icom con il protocollo CI-V (IC-7300MK2, IC-7300, IC-705, IC-9700,
/// IC-7760...): PTT, frequenza, modo e modo dati. Funziona sia sulla porta USB della radio sia
/// su una porta CAT condivisa (com0com) di IU4QRW-RadioStationControl, che rimanda l'eco dei
/// comandi e fa passare il PTT dalle proprie sicurezze. Un comando per volta; thread-safe.
/// </summary>
public sealed class IcomCiv : IDisposable
{
    /// <summary>Indirizzo del computer: F4h come RadioStationControl (E0h lo usano molti altri programmi).</summary>
    public const byte DefaultController = 0xF4;

    private readonly ICivTransport _port;
    private readonly CivFrameParser _parser = new();
    private readonly object _lock = new();
    private readonly List<CivFrame> _frames = [];
    private bool _disposed, _pttUsed;

    /// <summary>Indirizzo CI-V della radio (B6h IC-7300MK2, 94h IC-7300...).</summary>
    public byte Address { get; private set; }

    /// <summary>Indirizzo del controller.</summary>
    public byte ControllerAddress { get; }

    /// <summary>Attesa massima di una risposta (2 s come RadioStationControl: attraverso una porta condivisa i tempi crescono).</summary>
    public int TimeoutMilliseconds { get; set; } = 2000;

    /// <summary>Ulteriori tentativi se la radio non risponde.</summary>
    public int Retries { get; set; } = 1;

    /// <summary>
    /// Apre la porta seriale (8N1, DTR e RTS spenti). Se <paramref name="address"/> e' null
    /// l'indirizzo della radio si cerca con il comando di sola lettura 0x19 0x00.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public IcomCiv(string port, int baud = 38400, byte? address = null, byte controller = DefaultController)
        : this(new Win32SerialPort(port, baud), address, controller) { }

    internal IcomCiv(ICivTransport transport, byte? address, byte controller = DefaultController)
    {
        _port = transport;
        ControllerAddress = controller;
        try { Address = address ?? DetectAddress(); }
        catch { _port.Dispose(); throw; }
    }

    /// <summary>Nome del modello per gli indirizzi predefiniti, altrimenti l'indirizzo.</summary>
    public string ModelName => Address switch
    {
        0xB6 => "IC-7300MK2",
        0x94 => "IC-7300",
        0xA4 => "IC-705",
        0xA2 => "IC-9700",
        0xB2 => "IC-7760",
        0x98 => "IC-7610",
        0x88 => "IC-7100",
        _ => $"radio Icom {Address:X2}h",
    };

    // ------------------------------------------------------------------ comandi

    /// <summary>Frequenza del VFO in Hz (comando 03).</summary>
    public long ReadFrequencyHz()
    {
        var r = Request([0x03]);
        if (r.Length < 6) throw new IOException("risposta di frequenza troppo corta");
        return FromBcd(r.AsSpan(1, 5));
    }

    /// <summary>Imposta la frequenza del VFO (comando 05).</summary>
    public void SetFrequencyHz(long hz)
    {
        if (hz <= 0 || hz >= 10_000_000_000) throw new ArgumentOutOfRangeException(nameof(hz));
        var cmd = new byte[6];
        cmd[0] = 0x05;
        ToBcd(hz, cmd.AsSpan(1, 5));
        Command(cmd);
    }

    /// <summary>Modo e filtro (04) e modo dati (1A 06).</summary>
    public IcomModeInfo ReadMode()
    {
        var r = Request([0x04]);
        if (r.Length < 3) throw new IOException("risposta di modo troppo corta");
        bool data = false;
        try
        {
            var d = Request([0x1A, 0x06]);
            data = d.Length >= 3 && d[2] != 0;
        }
        catch (IcomCommandRejectedException) { /* radio senza modo dati */ }
        return new IcomModeInfo((IcomMode)r[1], r[2], data);
    }

    /// <summary>Imposta modo e filtro (06) e modo dati (1A 06). Per FT8: USB con dati (USB-D).</summary>
    public void SetMode(IcomMode mode, bool data, int filter = 1)
    {
        if (filter is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(filter));
        Command([0x06, (byte)mode, (byte)filter]);
        Command([0x1A, 0x06, (byte)(data ? 0x01 : 0x00), (byte)(data ? filter : 0x00)]);
    }

    /// <summary>Stato di trasmissione (1C 00).</summary>
    public bool ReadPtt()
    {
        var r = Request([0x1C, 0x00]);
        return r.Length >= 3 && r[2] != 0;
    }

    /// <summary>PTT: true trasmette, false riceve (1C 00 01 / 1C 00 00).</summary>
    public void SetPtt(bool transmit)
    {
        if (transmit) _pttUsed = true;
        Command([0x1C, 0x00, (byte)(transmit ? 0x01 : 0x00)]);
    }

    // ------------------------------------------------------------------ potenza RF

    private int? _savedRfPower;

    /// <summary>Potenza RF (14 0A, 0..255 in BCD) in percento della potenza massima (0..100).</summary>
    public double ReadRfPowerPercent() => ReadRfPowerRaw() * 100.0 / 255.0;

    private int ReadRfPowerRaw()
    {
        var r = Request([0x14, 0x0A]);
        if (r.Length < 4) throw new IOException("risposta CI-V 14 0A troppo corta");
        return FromBcd(r[2]) * 100 + FromBcd(r[3]);
    }

    /// <summary>
    /// Imposta la potenza RF in percento (0..100) e ricorda il valore di prima, che
    /// <see cref="RestoreRfPower"/> (o Dispose) rimette. Non cambia nulla con la radio in trasmissione.
    /// </summary>
    public void SetRfPowerPercent(double percent)
    {
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent), "potenza 0..100 %");
        if (ReadPtt()) throw new InvalidOperationException("la radio e' in trasmissione: la potenza non si cambia");
        int old = ReadRfPowerRaw();
        int v = (int)Math.Round(percent * 255.0 / 100.0);
        WriteRfPowerRaw(v);
        if (ReadRfPowerRaw() != v)
        {
            try { WriteRfPowerRaw(old); } catch { }
            throw new IOException("la radio non ha accettato la potenza RF");
        }
        _savedRfPower ??= old;
    }

    /// <summary>Rimette la potenza RF com'era prima di <see cref="SetRfPowerPercent"/>; false se non c'era nulla da rimettere.</summary>
    public bool RestoreRfPower()
    {
        if (_savedRfPower is not int v) return false;
        WriteRfPowerRaw(v);
        _savedRfPower = null;
        return true;
    }

    private void WriteRfPowerRaw(int v) => Command([0x14, 0x0A, ToBcd(v / 100), ToBcd(v % 100)]);

    private static int FromBcd(byte b) => (b >> 4) * 10 + (b & 0x0F);
    private static byte ToBcd(int v) => (byte)(((v / 10) << 4) | (v % 10));

    // ------------------------------------------------------------------ ingresso modulazione dati

    /// <summary>
    /// Voce di menu "MOD Input > DATA MOD" per modello (dai manuali CI-V Icom, come IcomAudioMenu di
    /// IU4QRW-RadioStationControl): codice 1A 05 xx xx, valore che vuol dire USB, valori accettati, nomi.
    /// </summary>
    private (byte Hi, byte Lo, byte Usb, byte[] Accepted, string[] Names)? DataModItem => Address switch
    {
        0xB6 => (0x00, 0x85, 1, [1, 3], ["MIC", "USB", "ACC", "MIC,USB", "MIC,ACC", "LAN"]),                       // IC-7300MK2
        0x94 => (0x00, 0x67, 3, [3, 4], ["MIC", "ACC", "MIC,ACC", "USB", "MIC,USB"]),                              // IC-7300
        0xA2 => (0x01, 0x16, 3, [3, 4], ["MIC", "ACC", "MIC,ACC", "USB", "MIC,USB", "LAN"]),                       // IC-9700
        0xA4 => (0x01, 0x19, 1, [1, 2], ["MIC", "USB", "MIC,USB", "WLAN"]),                                        // IC-705
        0xB2 => (0x01, 0x30, 1, [1, 4, 7], ["MIC", "USB", "LINE-IN", "ACC", "MIC,USB", "MIC,LINE-IN", "MIC,ACC", "MIC,USB,ACC", "MIC,LINE-IN,ACC", "LAN"]), // IC-7760
        _ => null,
    };

    private byte? _savedDataMod;

    /// <summary>Si conosce la voce DATA MOD di questo modello.</summary>
    public bool KnowsDataModulation => DataModItem != null;

    /// <summary>Sorgente della modulazione in modo dati (USB-D): "USB", "LAN", "MIC"...; null se il modello non e' noto.</summary>
    public string? ReadDataModulation()
    {
        if (DataModItem is not { } it) return null;
        byte v = ReadDataModValue(it.Hi, it.Lo);
        return v < it.Names.Length ? it.Names[v] : $"{v:X2}h";
    }

    /// <summary>
    /// Fa arrivare l'audio USB alla modulazione in USB-D: se DATA MOD non comprende USB lo imposta a USB e
    /// ricorda il valore di prima, che <see cref="RestoreDataModulation"/> (o Dispose) rimette. Non cambia
    /// nulla con la radio in trasmissione. Restituisce la descrizione del cambio, o null se non serviva.
    /// </summary>
    public string? SelectUsbDataModulation()
    {
        if (DataModItem is not { } it) throw new NotSupportedException($"voce DATA MOD non nota per {ModelName}: impostarla dal menu della radio");
        byte v = ReadDataModValue(it.Hi, it.Lo);
        if (Array.IndexOf(it.Accepted, v) >= 0) return null;
        if (ReadPtt()) throw new InvalidOperationException("la radio e' in trasmissione: DATA MOD non si cambia");
        Command([0x1A, 0x05, it.Hi, it.Lo, it.Usb]);
        byte again = ReadDataModValue(it.Hi, it.Lo);
        if (again != it.Usb)
        {
            try { Command([0x1A, 0x05, it.Hi, it.Lo, v]); } catch { }
            throw new IOException("la radio non ha accettato DATA MOD = USB");
        }
        _savedDataMod ??= v;
        return $"DATA MOD {Name(it, v)} -> {Name(it, again)}";
    }

    /// <summary>Rimette DATA MOD com'era prima di <see cref="SelectUsbDataModulation"/>. Null se non c'era nulla da rimettere.</summary>
    public string? RestoreDataModulation()
    {
        if (_savedDataMod is not byte v || DataModItem is not { } it) return null;
        Command([0x1A, 0x05, it.Hi, it.Lo, v]);
        _savedDataMod = null;
        return $"DATA MOD -> {Name(it, v)}";
    }

    private static string Name((byte Hi, byte Lo, byte Usb, byte[] Accepted, string[] Names) it, byte v) => v < it.Names.Length ? it.Names[v] : $"{v:X2}h";

    private byte ReadDataModValue(byte hi, byte lo)
    {
        var r = Request([0x1A, 0x05, hi, lo]);
        if (r.Length < 5) throw new IOException("risposta DATA MOD troppo corta");
        return r[4];
    }

    // ------------------------------------------------------------------ dialogo

    private byte DetectAddress()
    {
        // Prima gli indirizzi predefiniti (B6h = IC-7300MK2, poi IC-7300 e le altre), poi il
        // broadcast 00h. 19 00 e' un comando di sola lettura; la radio risponde col proprio indirizzo.
        int savedTimeout = TimeoutMilliseconds, savedRetries = Retries;
        byte? rejecting = null;
        try
        {
            TimeoutMilliseconds = Math.Min(TimeoutMilliseconds, 400);
            Retries = 0;
            foreach (byte to in (ReadOnlySpan<byte>)[0xB6, 0x94, 0xA4, 0xA2, 0xB2, 0x98, 0x88, 0x00])
            {
                try
                {
                    var r = Exchange(to, [0x19, 0x00], anySource: to == 0x00);
                    if (r.Length >= 3) return r[2];
                }
                catch (TimeoutException) { }
                catch (IcomCommandRejectedException) { rejecting ??= to; }
            }
        }
        finally { TimeoutMilliseconds = savedTimeout; Retries = savedRetries; }
        // Un'Icom spenta ma con l'USB collegato risponde NG a tutto, anche alla richiesta di ID
        if (rejecting is byte r0 && r0 != 0x00)
            throw new IcomCommandRejectedException($"la radio Icom {r0:X2}h risponde ma rifiuta i comandi: e' spenta (in standby con l'USB collegato)?");
        if (rejecting != null)
            throw new IcomCommandRejectedException("una radio Icom risponde ma rifiuta i comandi: e' spenta (in standby con l'USB collegato)?");
        throw new TimeoutException("nessuna radio Icom risponde (radio spenta, porta o velocita' sbagliate, porta occupata da un altro programma?)");
    }

    /// <summary>Comando che si aspetta OK (FB).</summary>
    private void Command(byte[] body)
    {
        var r = Exchange(Address, body, anySource: false, expectOk: true);
        if (!(r.Length == 1 && r[0] == CivFrame.Ok)) throw new IOException($"risposta inattesa al comando {body[0]:X2}");
    }

    /// <summary>Lettura: la risposta inizia con il comando inviato.</summary>
    private byte[] Request(byte[] body) => Exchange(Address, body, anySource: false);

    /// <summary>
    /// Invia una trama e attende la risposta della radio: OK/NG per i comandi, una trama il cui
    /// corpo inizia con il comando inviato per le letture. Si ignorano l'eco dei propri comandi,
    /// le trame per altri controller e quelle spontanee (transceive, destinatario 00h).
    /// </summary>
    private byte[] Exchange(byte to, byte[] body, bool anySource, bool expectOk = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var frame = CivFrame.Build(to, ControllerAddress, body);
        Span<byte> buf = stackalloc byte[512];
        lock (_lock)
        {
            for (int attempt = 0; ; attempt++)
            {
                _frames.Clear();
                _port.DiscardInput();
                _port.Write(frame);
                long deadline = Environment.TickCount64 + TimeoutMilliseconds;
                while (true)
                {
                    long left = deadline - Environment.TickCount64;
                    if (left <= 0) break;
                    int n = _port.Read(buf, (int)Math.Min(left, 50));
                    if (n > 0) _parser.Feed(buf[..n], _frames.Add);
                    foreach (var f in _frames)
                    {
                        if (f.From == ControllerAddress) continue;                 // eco
                        if (f.To != ControllerAddress) continue;                   // spontanee o per altri
                        if (!anySource && f.From != to) continue;                  // altre radio sul bus
                        if (f.IsNg) throw new IcomCommandRejectedException($"la radio ha rifiutato il comando {body[0]:X2} (NG)");
                        if (f.IsOk) { if (expectOk) return f.Body; continue; }
                        if (!expectOk && f.StartsWith(body)) return f.Body;
                    }
                    _frames.Clear();
                }
                if (attempt >= Retries)
                    throw new TimeoutException($"nessuna risposta CI-V al comando {body[0]:X2} (indirizzo {to:X2}h)");
            }
        }
    }

    // ------------------------------------------------------------------ BCD

    /// <summary>Frequenza in BCD: byte meno significativo prima, due cifre per byte.</summary>
    internal static void ToBcd(long hz, Span<byte> bcd)
    {
        for (int i = 0; i < bcd.Length; i++)
        {
            int lo = (int)(hz % 10); hz /= 10;
            int hi = (int)(hz % 10); hz /= 10;
            bcd[i] = (byte)(hi << 4 | lo);
        }
    }

    internal static long FromBcd(ReadOnlySpan<byte> bcd)
    {
        long v = 0;
        for (int i = bcd.Length - 1; i >= 0; i--)
        {
            int hi = bcd[i] >> 4, lo = bcd[i] & 0x0F;
            if (hi > 9 || lo > 9) throw new IOException("frequenza BCD non valida");
            v = v * 100 + hi * 10 + lo;
        }
        return v;
    }

    public void Dispose()
    {
        if (_disposed) return;
        // sicurezza: se si e' mai andati in trasmissione, si chiude sempre in ricezione
        if (_pttUsed)
        {
            try { SetPtt(false); } catch { /* radio non raggiungibile: niente da fare */ }
        }
        // il menu della radio torna com'era (dopo il PTT: non si cambia in trasmissione)
        try { RestoreDataModulation(); } catch { }
        try { RestoreRfPower(); } catch { }
        _disposed = true;
        _port.Dispose();
    }
}
