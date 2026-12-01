using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

public enum FrameType : byte
{
    Challenge = 1,
    Response = 2,
    Accepted = 3,
    Refused = 4,
    State = 5,
    Command = 6,
    Audio = 7,
    Alive = 8,
    /// <summary>Dopo l'accesso: quale apparato aprire (vuoto = solo l'elenco).</summary>
    Open = 9,
    Opened = 10,
    /// <summary>Byte della porta seriale di un apparato (radio Icom e antenna).</summary>
    Serial = 11,
    /// <summary>Comando CAT Yaesu di un programma (Log4OM, WSJT-X) e la sua risposta.</summary>
    CatRequest = 12,
    CatReply = 13,
}

/// <summary>Un ordine dall'app di casa alla stazione remota.</summary>
public sealed record StationCommand(string Name, string? Text = null, int Value = 0);

/// <summary>Quale apparato aprire. <paramref name="BaseId"/> distingue una stazione base dall'altra.</summary>
public sealed record OpenRequest(string DeviceId, string BaseId);

/// <summary>Un apparato condiviso da una stazione remota.</summary>
public sealed record SharedDeviceInfo(string Id, DeviceKind Kind, string Name, int CivAddress = 0);

public sealed record OpenReply(bool Ok, string Error = "", SharedDeviceInfo? Device = null, List<SharedDeviceInfo>? Devices = null);

public sealed record CatMessageFrame(int Id, string? Text);

/// <summary>Quello che la stazione remota sa di radio e rotore.</summary>
public sealed record StationState
{
    public bool RadioOnline { get; init; }
    /// <summary>La stazione sa accendere e spegnere la FT-991A (dalla versione 1.7).</summary>
    public bool PowerControl { get; init; }
    public bool PoweringOn { get; init; }
    // Controllo della modulazione (dalla versione 1.8): la stazione misura l'audio che manda alla radio.
    public bool ReportsTransmitAudio { get; init; }
    /// <summary>La stazione ha aperto l'uscita audio verso la radio.</summary>
    public bool HasAudioToRadio { get; init; }
    /// <summary>Il picco (0…100) dell'audio mandato alla radio nell'ultimo mezzo secondo di trasmissione.</summary>
    public int AudioToRadioPeak { get; init; }
    /// <summary>L'uscita audio di Windows scelta nella stazione per la radio ("" se non si sa).</summary>
    public string AudioToRadioDevice { get; init; } = "";
    /// <summary>La stazione legge i menu audio e sceglie il PTT (dalla 1.9.0).</summary>
    public bool ReportsAudioMenu { get; init; }
    /// <summary>FT-991A: le voci del menu audio per il modo in uso, lette dalla radio ("" se non si sanno).</summary>
    public string RadioAudioMenu { get; init; } = "";
    /// <summary>FT-991A: come la stazione manda in trasmissione (CAT, o la linea RTS/DTR e la porta).</summary>
    public string PttMethod { get; init; } = "";
    /// <summary>Un problema dell'audio di trasmissione visto dalla stazione, o "".</summary>
    public string AudioWarning { get; init; } = "";
    /// <summary>La stazione può cambiare le voci audio del menu se la base lo chiede (dalla 1.10.0).</summary>
    public bool AudioMenuControl { get; init; }
    /// <summary>Il gruppo di modi delle voci audio: SSB, AM, DATA, FM ("" se non si sa).</summary>
    public string AudioGroup { get; init; } = "";
    public bool CanUseUsbAudio { get; init; }
    public bool CanUseRadioMic { get; init; }
    /// <summary>La stazione imposta da sola l'audio USB mentre la base è collegata.</summary>
    public bool AutoUsbAudio { get; init; }
    public long FrequencyA { get; init; }
    public long FrequencyB { get; init; }
    public char Mode { get; init; } = '2';
    public bool Transmitting { get; init; }
    /// <summary>La radio trasmette per un comando partito da casa.</summary>
    public bool RemotePtt { get; init; }
    public int SMeter { get; init; }
    public int PowerMeter { get; init; }
    public int Swr { get; init; }
    public int Alc { get; init; }
    public int Power { get; init; }
    public int AfGain { get; init; }
    public int RfGain { get; init; }
    public int Squelch { get; init; }
    public int Agc { get; init; }
    public int Preamp { get; init; }
    public bool Attenuator { get; init; }
    public bool NoiseBlanker { get; init; }
    public bool NoiseReduction { get; init; }
    public bool Narrow { get; init; }
    public int Comp { get; init; }
    /// <summary>Le altre impostazioni della FT-991A, con la chiave del comando CAT (vedi <see cref="YaesuCat.Settings"/>).</summary>
    public IReadOnlyDictionary<string, int>? Values { get; init; }
    // Dal comando «IF»: clarifier, VFO o memoria («0» = VFO), canale, frequenza e modo mostrati dalla radio.
    public int ClarifierHz { get; init; }
    public bool RxClarifier { get; init; }
    public bool TxClarifier { get; init; }
    public char VfoMemory { get; init; } = '0';
    public int MemoryChannel { get; init; }
    public long ShownFrequency { get; init; }
    public char ShownMode { get; init; } = '2';
    public bool RotatorEnabled { get; init; }
    public bool RotatorOnline { get; init; }
    public int Azimuth { get; init; }
    public bool RotatorMoving { get; init; }
    public int? RotatorTarget { get; init; }
    /// <summary>Chi ha questo collegamento (dalla 1.14): «operator», «tune» (sola ricezione che può
    /// sintonizzare) o «listen».</summary>
    public string Role { get; init; } = "";
    /// <summary>La versione del programma della stazione (dalla 1.15); "" se è una versione che non la dice.</summary>
    public string AppVersion { get; init; } = "";
    /// <summary>Ultimo avviso della stazione (per esempio perché ha fermato la trasmissione).</summary>
    public string Notice { get; init; } = "";
    public int NoticeNumber { get; init; }
}

/// <summary>
/// Il collegamento fra casa e stazione remota, su TCP: messaggi «lunghezza, tipo, contenuto».
/// La password non viaggia mai: ognuno dimostra di conoscerla firmando numeri casuali.
/// I dati NON sono cifrati: va usato solo dentro la VPN o in una rete privata.
/// </summary>
public static class RemoteProtocol
{
    public const int DefaultPort = 7388;
    public const int MinimumPasswordLength = 8;
    public const int MaximumFrame = 64 * 1024;
    private const int KeyIterations = 100_000;
    // Il numero cambia quando le due parti non si capirebbero più (1.1 e 1.2 usavano «RS1», 1.3 «RS2»,
    // dalla 1.4 alla 1.13 «RS3»; con più utenti, dalla 1.14, «RS4»).
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("IU4QRW-RS4");
    /// <summary>L'utente proposto, e quello a cui passa la password della stazione delle versioni precedenti.</summary>
    public const string DefaultUser = "operatore";
    public const int MaximumUserNameBytes = 64;

    public static byte[] Json<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value);
    public static T? FromJson<T>(byte[] data) => JsonSerializer.Deserialize<T>(data);

    public static byte[] Frame(FrameType type, ReadOnlySpan<byte> body)
    {
        var frame = new byte[5 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length + 1);
        frame[4] = (byte)type;
        body.CopyTo(frame.AsSpan(5));
        return frame;
    }

    public static async Task<(FrameType Type, byte[] Body)> ReadFrameAsync(Stream stream, CancellationToken cancel)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancel);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > MaximumFrame) throw new InvalidDataException(L.T("Messaggio non valido."));
        var body = new byte[length - 1];
        await stream.ReadExactlyAsync(body, cancel);
        return ((FrameType)header[4], body);
    }

    private static byte[] Key(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, KeyIterations, HashAlgorithmName.SHA256, 32);

    private static byte[] Proof(byte[] key, string who, byte[] first, byte[] second) =>
        HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(who).Concat(first).Concat(second).ToArray());

    /// <summary>
    /// Lato stazione: sfida il programma di casa, che risponde con il nome dell'utente e la prova di conoscerne
    /// la password. Restituisce il nome dichiarato e, se la prova è giusta, la risposta da mandare nel
    /// messaggio «Accepted» (altrimenti null). Un utente sconosciuto è trattato come una password sbagliata.
    /// </summary>
    /// <param name="passwordFor">La password dell'utente, o null se non esiste o è disattivato.</param>
    public static async Task<(string User, byte[]? Proof)> AcceptAsync(Stream stream, Func<string, string?> passwordFor,
        CancellationToken cancel)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        await stream.WriteAsync(Frame(FrameType.Challenge, Magic.Concat(salt).Concat(serverNonce).ToArray()), cancel);
        var (type, body) = await ReadFrameAsync(stream, cancel);
        if (type != FrameType.Response || body.Length <= 64 || body.Length > 64 + MaximumUserNameBytes) return ("?", null);
        var clientNonce = body[..32];
        var userBytes = body[64..];
        var user = Encoding.UTF8.GetString(userBytes);
        var password = passwordFor(user);
        // La chiave si calcola comunque, così il tempo di risposta non dice se l'utente esiste.
        var key = Key(password ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), salt);
        var expected = Proof(key, "client", serverNonce, clientNonce.Concat(userBytes).ToArray());
        if (!CryptographicOperations.FixedTimeEquals(body.AsSpan(32, 32), expected) || password == null) return (user, null);
        return (user, Proof(key, "server", clientNonce, serverNonce));
    }

    /// <summary>Lato casa: risponde alla sfida e controlla che dall'altra parte ci sia davvero la propria stazione.</summary>
    public static async Task LoginAsync(Stream stream, string user, string password, CancellationToken cancel)
    {
        var userBytes = Encoding.UTF8.GetBytes(user.Trim());
        if (userBytes.Length is 0 or > MaximumUserNameBytes) throw new InvalidDataException(L.T("Scrivi il nome utente della stazione."));
        var (type, body) = await ReadFrameAsync(stream, cancel);
        if (type == FrameType.Refused) throw new InvalidDataException(Encoding.UTF8.GetString(body));
        if (type != FrameType.Challenge || body.Length != Magic.Length + 48 || !body.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException(L.T("A questo indirizzo non risponde una stazione remota compatibile: installa la stessa versione del programma sui due PC."));
        var salt = body[Magic.Length..(Magic.Length + 16)];
        var serverNonce = body[(Magic.Length + 16)..];
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var key = Key(password, salt);
        var proof = Proof(key, "client", serverNonce, clientNonce.Concat(userBytes).ToArray());
        await stream.WriteAsync(Frame(FrameType.Response, clientNonce.Concat(proof).Concat(userBytes).ToArray()), cancel);
        (type, body) = await ReadFrameAsync(stream, cancel);
        if (type != FrameType.Accepted)
            throw new InvalidDataException(type == FrameType.Refused ? Encoding.UTF8.GetString(body) : L.T("Accesso non riuscito."));
        if (!CryptographicOperations.FixedTimeEquals(body, Proof(key, "server", clientNonce, serverNonce)))
            throw new InvalidDataException(L.T("La stazione non ha dimostrato di conoscere la password."));
    }

    /// <summary>Solo reti private e VPN: un indirizzo pubblico di Internet viene respinto.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || (address.GetAddressBytes()[0] & 0xFE) == 0xFC;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) ||
               (b[0] == 100 && b[1] is >= 64 and <= 127) || (b[0] == 169 && b[1] == 254);
    }
}

/// <summary>Audio compresso G.711 µ-law: a 16 kHz occupa 128 kbit/s per direzione.</summary>
public static class MuLaw
{
    public const int SampleRate = 16_000;
    private const int Bias = 0x84, Clip = 32635;

    public static byte Encode(short sample)
    {
        var value = (int)sample;
        var sign = value < 0 ? 0x80 : 0;
        value = Math.Min(Math.Abs(value), Clip) + Bias;
        var exponent = 7;
        for (var mask = 0x4000; (value & mask) == 0 && exponent > 0; mask >>= 1) exponent--;
        return (byte)~(sign | exponent << 4 | ((value >> (exponent + 3)) & 0x0F));
    }

    public static short Decode(byte data)
    {
        var value = ~data & 0xFF;
        var magnitude = ((((value & 0x0F) << 3) + Bias) << ((value >> 4) & 0x07)) - Bias;
        return (short)((value & 0x80) != 0 ? -magnitude : magnitude);
    }

    public static byte[] Compress(ReadOnlySpan<byte> pcm)
    {
        var result = new byte[pcm.Length / 2];
        for (var i = 0; i < result.Length; i++) result[i] = Encode(BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]));
        return result;
    }

    public static byte[] Expand(ReadOnlySpan<byte> data)
    {
        var pcm = new byte[data.Length * 2];
        for (var i = 0; i < data.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), Decode(data[i]));
        return pcm;
    }
}

/// <summary>
/// Coda di invio con un solo scrittore. Se la rete rallenta si buttano i blocchi audio più vecchi
/// (per non accumulare ritardo); comandi e stato non si perdono.
/// </summary>
public sealed class FrameSender : IDisposable
{
    private const int MaximumAudioBacklog = 15;
    private readonly Stream _stream;
    private readonly LinkedList<(bool Audio, byte[] Frame)> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cancel = new();
    private int _audioQueued;

    public FrameSender(Stream stream, Action onFailure)
    {
        _stream = stream;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await _signal.WaitAsync(_cancel.Token);
                    byte[]? frame = null;
                    lock (_queue)
                    {
                        if (_queue.First is { } first)
                        {
                            frame = first.Value.Frame;
                            if (first.Value.Audio) _audioQueued--;
                            _queue.RemoveFirst();
                        }
                    }
                    if (frame != null) await _stream.WriteAsync(frame, _cancel.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { onFailure(); }
        });
    }

    public void Send(FrameType type, ReadOnlySpan<byte> body)
    {
        if (_cancel.IsCancellationRequested) return;
        var audio = type == FrameType.Audio;
        lock (_queue)
        {
            if (audio && _audioQueued >= MaximumAudioBacklog)
                for (var node = _queue.First; node != null; node = node.Next)
                    if (node.Value.Audio)
                    {
                        _queue.Remove(node);
                        _audioQueued--;
                        break;
                    }
            _queue.AddLast((audio, RemoteProtocol.Frame(type, body)));
            if (audio) _audioQueued++;
        }
        _signal.Release();
    }

    /// <summary>Attende per poco che la coda si svuoti (chiusura ordinata).</summary>
    public void Flush(int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            lock (_queue)
                if (_queue.Count == 0) break;
            Thread.Sleep(10);
        }
    }

    public void Dispose() => _cancel.Cancel();
}
