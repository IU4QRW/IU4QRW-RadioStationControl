using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Security.Cryptography;
using System.Text;
using DualRigControl.Localization;

namespace DualRigControl.Knob;

/// <summary>La porta seriale usata per caricare il firmware.</summary>
public interface IEspPort : IDisposable
{
    void Write(byte[] data);
    /// <summary>Un byte ricevuto, oppure -1 se entro il tempo indicato non arriva nulla.</summary>
    int ReadByte(int timeoutMs);
    void SetDtr(bool on);
    void SetRts(bool on);
    void DiscardInput();
    /// <summary>Riapre la porta se un riavvio l'ha fatta sparire per un momento.</summary>
    void Reopen();
}

public sealed class EspSerialPort : IEspPort
{
    private readonly string _name;
    private SerialPort _port;
    private readonly byte[] _buffer = new byte[4096];
    private int _count, _next;

    public EspSerialPort(string name)
    {
        _name = name;
        _port = Open();
    }

    private SerialPort Open()
    {
        var port = new SerialPort(_name, 115200) { DtrEnable = false, RtsEnable = false, WriteTimeout = 3000 };
        port.Open();
        return port;
    }

    public void Write(byte[] data) => _port.Write(data, 0, data.Length);

    public int ReadByte(int timeoutMs)
    {
        if (_next < _count) return _buffer[_next++];
        _port.ReadTimeout = Math.Max(1, timeoutMs);
        try
        {
            _count = _port.Read(_buffer, 0, _buffer.Length);
            _next = 0;
        }
        catch (TimeoutException) { return -1; }
        return _count > 0 ? _buffer[_next++] : -1;
    }

    public void SetDtr(bool on) => _port.DtrEnable = on;
    public void SetRts(bool on) => _port.RtsEnable = on;

    public void DiscardInput()
    {
        _count = _next = 0;
        _port.DiscardInBuffer();
    }

    public void Reopen()
    {
        try { _port.Dispose(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                _port = Open();
                _count = _next = 0;
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && clock.ElapsedMilliseconds < 5000)
            {
                Thread.Sleep(250);
            }
        }
    }

    public void Dispose()
    {
        try { _port.Dispose(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
    }
}

public sealed class EspException : Exception
{
    public EspException(string message) : base(message) { }
}

/// <summary>Che cosa risponde il microprocessore collegato.</summary>
public sealed record EspChip(uint ChipId, bool SecureBoot, bool Encrypted, string DeviceKey);

/// <summary>
/// Il dialogo con il bootloader scritto nella ROM dell'ESP32-S3, secondo il «Serial Protocol» documentato da
/// Espressif: messaggi SLIP, sincronizzazione, lettura, scrittura e controllo MD5 della memoria flash. Il
/// bootloader in ROM non si può cancellare: se un caricamento si interrompe, si può sempre ripetere.
/// </summary>
public sealed class EspLoader
{
    public const uint ChipEsp32S3 = 9;
    public const int FlashSize = 16 * 1024 * 1024;
    public const int WriteBlock = 0x400;
    public const int ReadBlock = 64;
    private const int Sector = 4096;

    private const byte FlashBegin = 0x02, FlashData = 0x03, Sync = 0x08, WriteRegister = 0x09, ReadRegister = 0x0A,
        SpiSetParameters = 0x0B, SpiAttach = 0x0D, ReadFlashSlow = 0x0E, FlashMd5 = 0x13, GetSecurityInfo = 0x14;

    // Registri RTC dell'ESP32-S3 (dai file di Espressif): richiesta di restare nel bootloader e timer di sicurezza.
    public const uint RtcOption1 = 0x6000812C, WatchdogConfig0 = 0x60008098, WatchdogConfig1 = 0x6000809C,
        WatchdogProtect = 0x600080B0, WatchdogKey = 0x50D83AA1,
        SuperWatchdogConfig = 0x600080B4, SuperWatchdogProtect = 0x600080B8, SuperWatchdogKey = 0x8F1D312A;
    /// <summary>
    /// Timer acceso, primo stadio «riavvio di tutto il chip»: lo stesso valore usato dallo strumento di Espressif,
    /// verificato sul CrowPanel (il solo riavvio dell'area RTC lo lasciava nel bootloader).
    /// </summary>
    public const uint WatchdogRestartChip = 0xD0000102;

    // Registri eFuse dell'ESP32-S3 con l'indirizzo di fabbrica del dispositivo: serve solo a riconoscerlo.
    private const uint MacLow = 0x60007044, MacHigh = 0x60007048;

    private readonly IEspPort _port;

    public EspLoader(IEspPort port) => _port = port;

    /// <summary>Pause delle sequenze di riavvio (azzerate nelle prove).</summary>
    public int PauseMs { get; set; } = 100;

    /// <summary>Mette il microprocessore in modalità di caricamento e si sincronizza.</summary>
    public void Connect()
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                // L'ultimo tentativo non riavvia: vale per chi ha acceso tenendo premuto BOOT.
                if (attempt < 3) EnterBootloader();
                if (TrySync()) return;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                _port.Reopen();
                if (TrySync()) return;
            }
        }
        throw new EspException(L.T("Il CrowPanel non entra in modalità di caricamento. Stacca il cavo USB, tieni premuto " +
                               "il pulsante BOOT sul retro, ricollega il cavo, rilascia BOOT e riprova."));
    }

    // Sequenza di riavvio in modalità di caricamento per la USB seriale interna dell'ESP32-S3: DTR e RTS vi fanno
    // le veci dei pulsanti BOOT e RESET. (Windows applica DTR solo quando si scrive anche RTS.)
    private void EnterBootloader()
    {
        _port.SetRts(false);
        _port.SetDtr(false);
        Thread.Sleep(PauseMs);
        _port.SetDtr(true);
        _port.SetRts(false);
        Thread.Sleep(PauseMs);
        _port.SetRts(true);
        _port.SetDtr(false);
        _port.SetRts(true);
        Thread.Sleep(PauseMs);
        _port.SetDtr(false);
        _port.SetRts(false);
        Thread.Sleep(PauseMs * 3);
    }

    /// <summary>
    /// Riavvia il microprocessore perché esegua il programma caricato. Sulla USB interna dell'ESP32-S3 il solo
    /// RTS può lasciarlo nel bootloader: si usa il timer di sicurezza (watchdog) dell'RTC, che lo riavvia come
    /// all'accensione.
    /// </summary>
    public void Restart()
    {
        try
        {
            SetRegister(RtcOption1, 0, 1);              // nessuna richiesta di restare nel bootloader
            SetRegister(WatchdogProtect, WatchdogKey);  // sblocca il timer
            SetRegister(WatchdogConfig1, 2000);         // scade quasi subito
            SetRegister(WatchdogConfig0, WatchdogRestartChip);
            SetRegister(WatchdogProtect, 0);
            Thread.Sleep(PauseMs * 6);
        }
        catch (Exception ex) when (ex is EspException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Il riavvio può arrivare prima dell'ultima risposta; per sicurezza si prova anche con RTS.
            try { HardReset(); }
            catch (Exception again) when (again is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Durante il lavoro i timer di sicurezza del chip non devono riavviarlo (la copia di fabbrica dura minuti).
    /// </summary>
    public void PauseWatchdogs()
    {
        SetRegister(WatchdogProtect, WatchdogKey);
        SetRegister(WatchdogConfig0, 0);
        SetRegister(WatchdogProtect, 0);
        SetRegister(SuperWatchdogProtect, SuperWatchdogKey);
        SetRegister(SuperWatchdogConfig, Register(SuperWatchdogConfig) | (1u << 31));  // si ricarica da solo
        SetRegister(SuperWatchdogProtect, 0);
    }

    private void SetRegister(uint address, uint value, uint mask = 0xFFFFFFFF) =>
        Command(WriteRegister, Words(address, value, mask, 0), 0, 0, 1000);

    private void HardReset()
    {
        _port.SetDtr(false);
        _port.SetRts(true);
        Thread.Sleep(PauseMs * 2);
        _port.SetRts(false);
        _port.SetDtr(false);
        Thread.Sleep(PauseMs * 2);
    }

    private bool TrySync()
    {
        var data = new byte[36];
        new byte[] { 0x07, 0x07, 0x12, 0x20 }.CopyTo(data, 0);
        Array.Fill(data, (byte)0x55, 4, 32);
        _port.DiscardInput();
        for (var i = 0; i < 7; i++)
        {
            Send(Sync, data, 0);
            if (Receive(Sync, 150) == null) continue;
            // La ROM risponde più volte alla sincronizzazione: le altre risposte si buttano.
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 600 && Receive(Sync, 80) != null) { }
            return true;
        }
        return false;
    }

    public EspChip Identify()
    {
        var security = Command(GetSecurityInfo, Array.Empty<byte>(), 0, 20, 2000).Data;
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(security);
        var cryptCount = security[4];
        var chip = BinaryPrimitives.ReadUInt32LittleEndian(security.AsSpan(12));
        if (chip != ChipEsp32S3) return new EspChip(chip, false, false, "");
        var mac = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(mac, Register(MacLow));
        BinaryPrimitives.WriteUInt32LittleEndian(mac.AsSpan(4), Register(MacHigh) & 0xFFFF);
        var key = Convert.ToHexString(SHA256.HashData(mac))[..12].ToLowerInvariant();
        return new EspChip(chip, (flags & 1) != 0, int.PopCount(cryptCount) % 2 == 1, key);
    }

    private uint Register(uint address) => Command(ReadRegister, Words(address), 0, 0, 2000).Value;

    /// <summary>Prepara la memoria flash (da fare dopo la sincronizzazione).</summary>
    public void AttachFlash()
    {
        Command(SpiAttach, new byte[8], 0, 0, 3000);
        Command(SpiSetParameters, Words(0, FlashSize, 64 * 1024, Sector, 256, 0xFFFF), 0, 0, 3000);
    }

    /// <summary>L'MD5 calcolato dal microprocessore su una parte della sua memoria flash.</summary>
    public byte[] Md5(int address, int length)
    {
        var timeout = 3000 + length / 1024 * 8;
        var reply = Command(FlashMd5, Words((uint)address, (uint)length, 0, 0), 0, 32, timeout).Data;
        try { return Convert.FromHexString(Encoding.ASCII.GetString(reply, 0, 32)); }
        catch (FormatException) { throw new EspException(L.T("Risposta MD5 non valida.")); }
    }

    /// <summary>Legge una parte della memoria flash, a blocchi di 64 byte (lento ma disponibile nella ROM).</summary>
    public void Read(int address, Span<byte> destination, Action<int>? progress = null)
    {
        for (var done = 0; done < destination.Length; done += ReadBlock)
        {
            var length = Math.Min(ReadBlock, destination.Length - done);
            var reply = Command(ReadFlashSlow, Words((uint)(address + done), (uint)length), 0, ReadBlock, 3000, atLeast: length);
            reply.Data.AsSpan(0, length).CopyTo(destination[done..]);
            progress?.Invoke(length);
        }
    }

    /// <summary>Cancella la zona e vi scrive i dati; poi controlla l'MD5.</summary>
    public void Write(int address, ReadOnlySpan<byte> data, Action<int>? progress = null)
    {
        if (address < 0 || address % Sector != 0 || data.Length == 0 || (long)address + data.Length > FlashSize)
            throw new EspException(L.T("Zona della memoria non valida."));
        var blocks = (data.Length + WriteBlock - 1) / WriteBlock;
        var erase = (data.Length + Sector - 1) / Sector * Sector;
        // La cancellazione richiede tempo: fino a 30 s per ogni MB.
        Command(FlashBegin, Words((uint)erase, (uint)blocks, WriteBlock, (uint)address, 0), 0, 0, 10_000 + erase / 1024 * 30);
        var block = new byte[WriteBlock];
        for (var sequence = 0; sequence < blocks; sequence++)
        {
            Array.Fill(block, (byte)0xFF);
            var offset = sequence * WriteBlock;
            var length = Math.Min(WriteBlock, data.Length - offset);
            data.Slice(offset, length).CopyTo(block);
            var message = new byte[16 + WriteBlock];
            Words(WriteBlock, (uint)sequence, 0, 0).CopyTo(message, 0);
            block.CopyTo(message, 16);
            Command(FlashData, message, Checksum(block), 0, 5000);
            progress?.Invoke(length);
        }
        var expected = MD5.HashData(data);
        if (!Md5(address, data.Length).AsSpan().SequenceEqual(expected))
            throw new EspException(L.F($"Il controllo della memoria dopo la scrittura non torna (indirizzo 0x{address:X}). Riprova."));
    }

    public static uint Checksum(ReadOnlySpan<byte> data)
    {
        byte sum = 0xEF;
        foreach (var value in data) sum ^= value;
        return sum;
    }

    private static byte[] Words(params uint[] words)
    {
        var result = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(i * 4), words[i]);
        return result;
    }

    private sealed record Reply(uint Value, byte[] Data);

    private Reply Command(byte command, byte[] data, uint checksum, int payload, int timeoutMs, int atLeast = -1)
    {
        Send(command, data, checksum);
        var reply = Receive(command, timeoutMs)
                    ?? throw new EspException(L.F($"Il CrowPanel non risponde (comando 0x{command:X2}). Ricollega il cavo e riprova."));
        // In coda ai dati ci sono due byte (o quattro) con l'esito: il primo diverso da zero è un errore.
        if (reply.Data.Length >= 2 && reply.Data.Length <= 4 && reply.Data[0] != 0)
            throw new EspException(L.F($"Il CrowPanel rifiuta il comando 0x{command:X2} (errore 0x{reply.Data[1]:X2})."));
        var needed = atLeast >= 0 ? atLeast : payload;
        if (reply.Data.Length < needed + 2)
            throw new EspException(L.F($"Risposta incompleta al comando 0x{command:X2}."));
        var status = reply.Data.Length >= payload + 2 ? payload : needed;
        if (reply.Data[status] != 0)
            throw new EspException(L.F($"Il CrowPanel rifiuta il comando 0x{command:X2} (errore 0x{reply.Data[status + 1]:X2})."));
        return reply;
    }

    private void Send(byte command, byte[] data, uint checksum)
    {
        var packet = new byte[8 + data.Length];
        packet[1] = command;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), checksum);
        data.CopyTo(packet, 8);
        _port.Write(SlipEncode(packet));
    }

    private Reply? Receive(byte command, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var frame = ReadFrame(timeoutMs - (int)clock.ElapsedMilliseconds);
            if (frame == null) return null;
            if (frame.Length < 8 || frame[0] != 0x01 || frame[1] != command) continue;
            var size = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(2));
            if (frame.Length != 8 + size) continue;
            return new Reply(BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4)), frame[8..]);
        }
    }

    private byte[]? ReadFrame(int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        var frame = new List<byte>(128);
        var started = false;
        var escaped = false;
        while (true)
        {
            var left = timeoutMs - (int)clock.ElapsedMilliseconds;
            if (left <= 0) return null;
            var value = _port.ReadByte(left);
            if (value < 0) return null;
            if (value == 0xC0)
            {
                if (started && frame.Count > 0) return frame.ToArray();
                started = true;
                frame.Clear();
                escaped = false;
                continue;
            }
            // Testo fuori dai messaggi (per esempio le scritte di avvio) si ignora.
            if (!started) continue;
            if (escaped)
            {
                frame.Add(value == 0xDC ? (byte)0xC0 : value == 0xDD ? (byte)0xDB : (byte)value);
                escaped = false;
            }
            else if (value == 0xDB) escaped = true;
            else if (frame.Count < 8192) frame.Add((byte)value);
            else started = false;
        }
    }

    public static byte[] SlipEncode(ReadOnlySpan<byte> data)
    {
        var result = new List<byte>(data.Length + 8) { 0xC0 };
        foreach (var value in data)
        {
            if (value == 0xC0) { result.Add(0xDB); result.Add(0xDC); }
            else if (value == 0xDB) { result.Add(0xDB); result.Add(0xDD); }
            else result.Add(value);
        }
        result.Add(0xC0);
        return result.ToArray();
    }
}
