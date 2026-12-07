using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using DualRigControl.Audio;

namespace DualRigControl.Digital;

/// <summary>
/// Un server TCI (Transceiver Control Interface, la specifica pubblica di Expert Electronics) per una radio, per i
/// programmi che lo usano (JTDX, MSHV…): comandi e audio su un solo collegamento WebSocket, senza cavi virtuali né
/// porte COM. Ascolta solo su questo PC (127.0.0.1 e ::1) e rifiuta le pagine web (intestazione Origin).
/// La trasmissione segue le stesse regole delle porte CAT: «PTT dai programmi», STOP TX, antenna in movimento,
/// tempo massimo; se il programma si scollega, la radio torna in ricezione.
/// </summary>
public sealed class TciServer : IDisposable
{
    private const int MaxClients = 4, MaxMessage = 256 * 1024;
    private const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly ITciRadio _radio;
    private readonly Dispatcher _dispatcher;
    private readonly List<TcpListener> _listeners = new();
    private readonly ConcurrentDictionary<Client, byte> _clients = new();
    private readonly CancellationTokenSource _stop = new();
    private System.Threading.Timer? _poll;
    private Snapshot? _last;
    private Client? _keyer;
    private volatile bool _programAudioTx;

    public TciServer(ITciRadio radio, Dispatcher dispatcher)
    {
        _radio = radio;
        _dispatcher = dispatcher;
        _radio.ProgramRxAudio += OnRadioAudio;
        // STOP TX blocca anche il PTT dei programmi collegati via TCI.
        _radio.Cat.OtherLinks = () => !_clients.IsEmpty;
    }

    public int Port { get; private set; }
    public int ClientCount => _clients.Count;
    /// <summary>Cambia il numero dei programmi collegati (da qualunque thread).</summary>
    public event Action? Changed;

    /// <summary>Apre le porte; lancia SocketException se la porta è occupata.</summary>
    public void Start(int port)
    {
        var v4 = new TcpListener(IPAddress.Loopback, port);
        v4.Start();
        _listeners.Add(v4);
        Port = ((IPEndPoint)v4.LocalEndpoint).Port;
        try
        {
            var v6 = new TcpListener(IPAddress.IPv6Loopback, Port);
            v6.Start();
            _listeners.Add(v6);
        }
        catch (SocketException) { }   // senza IPv6 basta 127.0.0.1
        foreach (var listener in _listeners) _ = AcceptAsync(listener);
        _poll = new System.Threading.Timer(_ => _dispatcher.BeginInvoke(Publish), null, 100, 100);
    }

    // ---------- Collegamenti ----------

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = ServeAsync(tcp);
        }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        Client? client = null;
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                if (!await HandshakeAsync(stream, limit.Token).ConfigureAwait(false) || _clients.Count >= MaxClients) return;
            }
            var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) });
            client = new Client(socket);
            _clients[client] = 0;
            Changed?.Invoke();
            var sender = client.SendLoopAsync(_stop.Token);
            await _dispatcher.InvokeAsync(() => Welcome(client));
            await ReceiveAsync(client).ConfigureAwait(false);
            client.Close();
            await Task.WhenAny(sender, Task.Delay(500)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        finally
        {
            if (client != null)
            {
                _clients.TryRemove(client, out _);
                // Chi se ne va mentre trasmetteva lascia la radio in ricezione.
                if (ReferenceEquals(client, _keyer)) _ = _dispatcher.InvokeAsync(() => Unkey(client));
                client.Close();
                Changed?.Invoke();
            }
            tcp.Dispose();
        }
    }

    private static async Task<bool> HandshakeAsync(NetworkStream stream, CancellationToken cancel)
    {
        var request = new StringBuilder();
        var one = new byte[1];
        while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (request.Length > 8192 || await stream.ReadAsync(one, cancel).ConfigureAwait(false) == 0) return false;
            request.Append((char)one[0]);
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in request.ToString().Split("\r\n").Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        // Una pagina aperta nel browser manda sempre Origin: non deve poter comandare la radio.
        var origin = headers.GetValueOrDefault("Origin", "");
        if (origin.StartsWith("http", StringComparison.OrdinalIgnoreCase) || origin == "null")
        {
            await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cancel).ConfigureAwait(false);
            return false;
        }
        if (!headers.TryGetValue("Sec-WebSocket-Key", out var key) ||
            !headers.GetValueOrDefault("Upgrade", "").Equals("websocket", StringComparison.OrdinalIgnoreCase)) return false;
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + AcceptGuid)));
        var reply = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), cancel).ConfigureAwait(false);
        return true;
    }

    private async Task ReceiveAsync(Client client)
    {
        var buffer = new byte[32 * 1024];
        using var message = new MemoryStream();
        while (client.Socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
        {
            var result = await client.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), _stop.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (message.Length + result.Count > MaxMessage) return;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            var data = message.ToArray();
            message.SetLength(0);
            if (result.MessageType == WebSocketMessageType.Binary) TransmitAudio(client, data);
            else
            {
                foreach (var command in Encoding.UTF8.GetString(data).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    await _dispatcher.InvokeAsync(() => Handle(client, command));
            }
        }
    }

    // ---------- Comandi ----------

    private sealed record Snapshot(long Frequency, long Other, bool Split, string Mode, int Drive, bool Transmitting, bool Online);

    private Snapshot Read() => new(_radio.Frequency, _radio.OtherFrequency > 0 ? _radio.OtherFrequency : _radio.Frequency, _radio.Split,
        _radio.TciMode, _radio.Drive, _radio.IsTransmitting, _radio.IsOnline);

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Safe(string text) => new((text ?? "radio").Select(c => c is ':' or ',' or ';' or ' ' ? '_' : c).ToArray());

    private void Welcome(Client client)
    {
        var s = Read();
        _last ??= s;
        foreach (var line in new[]
                 {
                     "protocol:ExpertSDR3,1.9;", $"device:{Safe(_radio.Name)};", "receive_only:false;", "trx_count:1;", "channels_count:2;",
                     "vfo_limits:30000,1300000000;", "if_limits:-24000,24000;", "modulations_list:lsb,usb,cw,am,nfm,digl,digu;",
                     "iq_samplerate:48000;", "audio_samplerate:48000;", "audio_stream_sample_type:float32;", "audio_stream_channels:2;",
                     "audio_stream_samples:2048;", "tx_stream_audio_buffering:50;",
                     $"dds:0,{s.Frequency};", "if:0,0,0;", "if:0,1,0;", $"vfo:0,0,{s.Frequency};", $"vfo:0,1,{s.Other};",
                     $"modulation:0,{s.Mode};", "rx_enable:0,true;", "rx_channel_enable:0,1,false;", $"split_enable:0,{Flag(s.Split)};",
                     $"tx_enable:0,{Flag(s.Online)};", $"trx:0,{Flag(s.Transmitting)};", "tune:0,false;", $"drive:0,{s.Drive};",
                     $"tune_drive:0,{s.Drive};", "rit_enable:0,false;", "xit_enable:0,false;", "rit_offset:0,0;", "xit_offset:0,0;",
                     "rx_filter_band:0,100,2900;", "volume:0;", "mute:false;", "ready;", "start;",
                 })
            client.Send(line);
    }

    /// <summary>I cambiamenti fatti sulla radio o dal programma arrivano a tutti i collegati.</summary>
    private void Publish()
    {
        if (_stop.IsCancellationRequested) return;
        if (_keyer != null && !_radio.IsTransmitting && Environment.TickCount64 - _keyer.KeyedAt > 200)
        {
            // Fermata da altro (STOP TX, tempo massimo, la radio): non si chiede più audio.
            EndProgramTx(_keyer);
            _keyer = null;
            _programAudioTx = false;
        }
        if (_clients.IsEmpty)
        {
            _last = null;
            return;
        }
        var now = Read();
        var before = _last;
        _last = now;
        if (before == null || before == now) return;
        if (now.Frequency != before.Frequency)
        {
            Broadcast($"dds:0,{now.Frequency};");
            Broadcast($"vfo:0,0,{now.Frequency};");
        }
        if (now.Other != before.Other) Broadcast($"vfo:0,1,{now.Other};");
        if (now.Split != before.Split) Broadcast($"split_enable:0,{Flag(now.Split)};");
        if (now.Mode != before.Mode) Broadcast($"modulation:0,{now.Mode};");
        if (now.Drive != before.Drive) Broadcast($"drive:0,{now.Drive};");
        if (now.Transmitting != before.Transmitting) Broadcast($"trx:0,{Flag(now.Transmitting)};");
        if (now.Online != before.Online) Broadcast($"tx_enable:0,{Flag(now.Online)};");
    }

    private void Broadcast(string line)
    {
        foreach (var client in _clients.Keys) client.Send(line);
    }

    private void Handle(Client client, string command)
    {
        if (_stop.IsCancellationRequested || command.Length > 200) return;
        var colon = command.IndexOf(':');
        var name = (colon < 0 ? command : command[..colon]).Trim().ToLowerInvariant();
        var args = colon < 0 ? Array.Empty<string>() : command[(colon + 1)..].Split(',').Select(a => a.Trim().ToLowerInvariant()).ToArray();

        long Number(int index) => args.Length > index && long.TryParse(args[index], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : -1;
        bool? Boolean(int index) => args.Length > index ? args[index] switch { "true" => true, "false" => false, _ => null } : null;
        var channel = Number(1) == 1 ? 1 : 0;
        // Nel registro restano le richieste che cambiano qualcosa (non le sole domande).
        if (name is "trx" or "modulation" or "drive" or "split_enable" or "audio_start" or "audio_stop" or "audio_samplerate"
                or "audio_stream_sample_type" or "audio_stream_channels" or "audio_stream_samples" && args.Length > 0 ||
            name == "vfo" && args.Length >= 3)
            TciLog.Write($"[{Port}] programma: {command}");

        switch (name)
        {
            case "vfo" when args.Length >= 3 && Number(2) > 0:
                if (channel == 1) _radio.TciSetOtherFrequency(Number(2));
                else _radio.TciSetFrequency(Number(2));
                Broadcast($"vfo:0,{channel},{(channel == 1 ? _radio.OtherFrequency : _radio.Frequency)};");
                break;
            case "vfo":
                client.Send($"vfo:0,{channel},{(channel == 1 ? Read().Other : _radio.Frequency)};");
                break;
            case "dds":
                if (args.Length >= 2 && Number(1) > 0) _radio.TciSetFrequency(Number(1));
                client.Send($"dds:0,{_radio.Frequency};");
                break;
            case "if":
                client.Send($"if:0,{channel},0;");
                break;
            case "modulation":
                if (args.Length >= 2) _radio.TciSetMode(args[1]);
                Broadcast($"modulation:0,{_radio.TciMode};");
                break;
            case "split_enable":
                if (Boolean(1) is { } split) _radio.TciSetSplit(split);
                Broadcast($"split_enable:0,{Flag(_radio.Split)};");
                break;
            case "drive" or "tune_drive":
                if (name == "drive" && args.Length >= 2 && Number(1) is >= 0 and <= 100) _radio.TciSetDrive((int)Number(1));
                client.Send($"{name}:0,{_radio.Drive};");
                break;
            case "trx":
                if (Boolean(1) is { } transmit) Key(client, transmit, args.Length > 2 && args[2] == "tci");
                else client.Send($"trx:0,{Flag(_radio.IsTransmitting)};");
                break;
            case "tune":
                // L'accordatura con portante non si fa da qui: i programmi digitali usano il loro tono con TRX.
                client.Send("tune:0,false;");
                break;
            case "audio_start":
                client.Audio = true;
                client.Send("audio_start:0;");
                break;
            case "audio_stop":
                client.Audio = false;
                client.Send("audio_stop:0;");
                break;
            case "audio_samplerate":
                if (Number(0) is 8000 or 12000 or 24000 or 48000) client.SetRate((int)Number(0));
                client.Send($"audio_samplerate:{client.Rate};");
                break;
            case "audio_stream_sample_type":
                client.Format = args.FirstOrDefault() switch
                {
                    "int16" => TciStream.Int16, "int24" => TciStream.Int24, "int32" => TciStream.Int32,
                    "float32" => TciStream.Float32, _ => client.Format,
                };
                client.Send($"audio_stream_sample_type:{client.Format switch { 0 => "int16", 1 => "int24", 2 => "int32", _ => "float32" }};");
                break;
            case "audio_stream_channels":
                if (Number(0) > 0) client.Channels = (int)Math.Clamp(Number(0), 1, 2);
                client.Send($"audio_stream_channels:{client.Channels};");
                break;
            case "audio_stream_samples":
                if (Number(0) > 0) client.Samples = (int)Math.Clamp(Number(0), 100, 2048);
                client.Send($"audio_stream_samples:{client.Samples};");
                break;
            case "tx_stream_audio_buffering":
                if (Number(0) > 0) client.BufferingMs = (int)Math.Clamp(Number(0), 50, 500);
                client.Send($"tx_stream_audio_buffering:{client.BufferingMs};");
                break;
            case "start" or "stop":
                client.Send(name + ";");
                break;
            case "rx_enable":
                client.Send("rx_enable:0,true;");
                break;
            case "rit_enable" or "xit_enable":
                client.Send($"{name}:0,false;");
                break;
            case "rit_offset" or "xit_offset":
                client.Send($"{name}:0,0;");
                break;
            case "rx_channel_enable":
                client.Send($"rx_channel_enable:0,{channel},{Flag(channel == 0)};");
                break;
        }
    }

    // ---------- Trasmissione ----------

    private void Key(Client client, bool transmit, bool fromProgramAudio)
    {
        if (!transmit)
        {
            // Solo chi ha trasmesso (o nessuno) può riportare in ricezione con TCI.
            if (_keyer == null || ReferenceEquals(_keyer, client)) Unkey(client);
            client.Send($"trx:0,{Flag(_radio.IsTransmitting)};");
            return;
        }
        if (_keyer != null && !ReferenceEquals(_keyer, client))
        {
            client.Send($"trx:0,{Flag(false)};");
            return;
        }
        if (!_radio.TciPtt(true, fromProgramAudio))
        {
            TciLog.Write($"[{Port}] trasmissione rifiutata (PTT dai programmi, STOP TX, antenna in movimento o radio non pronta)");
            _keyer = null;
            _programAudioTx = false;
            client.Send($"trx:0,{Flag(false)};");
            return;
        }
        var alreadyPacing = ReferenceEquals(_keyer, client) && _programAudioTx;
        if (fromProgramAudio && !alreadyPacing) client.StartTx();
        _keyer = client;
        client.KeyedAt = Environment.TickCount64;
        _programAudioTx = fromProgramAudio;
        client.Send("trx:0,true;");
        if (fromProgramAudio && !alreadyPacing) _ = PaceAsync(client);
    }

    /// <summary>A fine trasmissione con l'audio del programma, che cosa è arrivato.</summary>
    private void EndProgramTx(Client client)
    {
        if (!client.TxOpen) return;
        client.TxOpen = false;
        TciLog.Write($"[{Port}] fine trasmissione: audio chiesto {client.TxAsked} volte, ricevuti {client.TxBlocks} blocchi " +
                     $"({(client.TxShape.Length > 0 ? client.TxShape : "nessuno")}), picco {client.TxPeak * 100:0}%, " +
                     $"mandati alla radio {client.TxSent} campioni a {_radio.ProgramAudioRate} Hz, potenza {_radio.Drive}%");
    }

    private void Unkey(Client client)
    {
        if (_keyer != null && !ReferenceEquals(_keyer, client)) return;
        EndProgramTx(client);
        _keyer = null;
        _programAudioTx = false;
        _radio.TciPtt(false, false);
    }

    /// <summary>I «TX_CHRONO» al ritmo dell'audio: il programma risponde a ognuno con un blocco da trasmettere.</summary>
    private async Task PaceAsync(Client client)
    {
        var clock = Stopwatch.StartNew();
        var due = -client.BufferingMs / 1000.0;
        var count = 0;
        while (!_stop.IsCancellationRequested && _programAudioTx && ReferenceEquals(_keyer, client) && _clients.ContainsKey(client))
        {
            var samples = client.Samples;
            var channels = client.Channels;
            while (clock.Elapsed.TotalSeconds >= due)
            {
                client.SendBinary(TciStream.Build(
                    new TciStream.Header(0, client.Rate, client.Format, samples, TciStream.TxChrono, channels, count++), ReadOnlySpan<float>.Empty), droppable: false);
                client.TxAsked = count;
                due += samples / (double)channels / client.Rate;
            }
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private void TransmitAudio(Client client, byte[] data)
    {
        if (!_programAudioTx || !ReferenceEquals(client, _keyer)) return;
        if (TciStream.Parse(data) is not { Type: TciStream.TxAudio } header) return;
        var radioRate = _radio.ProgramAudioRate;
        var rate = header.SampleRate is 8000 or 12000 or 24000 or 48000 ? header.SampleRate : client.Rate;
        // I programmi derivati da JTDX (anche WSJT-X Improved) non scrivono il numero dei canali e mandano audio
        // stereo in un blocco più lungo del dichiarato: se non è chiaro, vale ciò che abbiamo chiesto.
        var exact = data.Length - TciStream.HeaderBytes == (long)header.Length * TciStream.BytesPerValue(header.Format);
        var channels = header.Channels == 2 || (header.Channels == 1 && exact) ? header.Channels : client.Channels;
        var mono = TciStream.Mono(data, header with { Channels = channels });
        client.TxBlocks++;
        if (client.TxShape.Length == 0)
            client.TxShape = $"{rate} Hz, formato {header.Format}, lunghezza {header.Length}, canali scritti {header.Channels}, usati {channels}, byte {data.Length}";
        foreach (var value in mono) client.TxPeak = Math.Max(client.TxPeak, Math.Abs(value));
        if (mono.Length == 0 || radioRate <= 0) return;
        if (client.TxResampler == null || !client.TxResampler.Matches(rate, radioRate)) client.TxResampler = new Resampler(rate, radioRate);
        client.TxPending.AddRange(client.TxResampler.Process(mono));
        // Alla radio a pezzi di 20 ms, come il microfono.
        var chunk = radioRate / 50;
        while (client.TxPending.Count >= chunk)
        {
            var part = client.TxPending.GetRange(0, chunk).ToArray();
            client.TxPending.RemoveRange(0, chunk);
            _radio.SendProgramAudio(Resampler.ToPcm16(part));
            client.TxSent += part.Length;
        }
    }

    // ---------- Ricezione ----------

    private void OnRadioAudio(byte[] pcm, int rate)
    {
        if (_clients.IsEmpty || (_programAudioTx && _radio.IsTransmitting)) return;
        float[]? input = null;
        foreach (var client in _clients.Keys)
        {
            if (!client.Audio) continue;
            input ??= Resampler.FromPcm16(pcm);
            lock (client.RxGate)
            {
                var target = client.Rate;
                if (client.RxResampler == null || !client.RxResampler.Matches(rate, target)) client.RxResampler = new Resampler(rate, target);
                client.RxPending.AddRange(client.RxResampler.Process(input));
                var channels = client.Channels;
                var samples = client.Samples;
                var frames = samples / channels;
                while (client.RxPending.Count >= frames)
                {
                    var values = new float[frames * channels];
                    for (var i = 0; i < frames; i++)
                        for (var c = 0; c < channels; c++) values[i * channels + c] = client.RxPending[i];
                    client.RxPending.RemoveRange(0, frames);
                    client.SendBinary(TciStream.Build(
                        new TciStream.Header(0, target, client.Format, values.Length, TciStream.RxAudio, channels, client.RxCount++), values), droppable: true);
                }
            }
        }
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _radio.ProgramRxAudio -= OnRadioAudio;
        _radio.Cat.OtherLinks = () => false;
        if (_keyer != null) Unkey(_keyer);
        _stop.Cancel();
        _poll?.Dispose();
        foreach (var listener in _listeners) listener.Stop();
        foreach (var client in _clients.Keys) client.Close();
        _clients.Clear();
    }

    /// <summary>Un programma collegato: ciò che ha chiesto per l'audio e la coda di ciò che gli si manda.</summary>
    private sealed class Client
    {
        private readonly ConcurrentQueue<(byte[] Data, bool Text, bool Droppable)> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private volatile bool _closed;

        public Client(WebSocket socket) => Socket = socket;

        public WebSocket Socket { get; }
        public volatile bool Audio;
        public int Rate = 48000, Format = TciStream.Float32, Channels = 2, Samples = 2048, BufferingMs = 50;
        public long KeyedAt;
        public readonly object RxGate = new();
        public Resampler? RxResampler, TxResampler;
        public readonly List<float> RxPending = new(), TxPending = new();
        public int RxCount;

        // La trasmissione in corso con l'audio del programma, per il registro.
        public volatile bool TxOpen;
        public int TxAsked, TxBlocks;
        public long TxSent;
        public float TxPeak;
        public string TxShape = "";

        public void StartTx()
        {
            // Nessun avanzo della trasmissione precedente.
            TxPending.Clear();
            TxResampler = null;
            TxAsked = 0;
            TxBlocks = 0;
            TxSent = 0;
            TxPeak = 0;
            TxShape = "";
            TxOpen = true;
        }

        public void SetRate(int rate)
        {
            Rate = rate;
            Samples = rate switch { 8000 => 256, 12000 => 512, 24000 => 1024, _ => 2048 };
        }

        public void Send(string line) => Enqueue(Encoding.UTF8.GetBytes(line), true, false);
        public void SendBinary(byte[] data, bool droppable) => Enqueue(data, false, droppable);

        private void Enqueue(byte[] data, bool text, bool droppable)
        {
            // Un programma che non legge perde audio, non fa crescere la memoria.
            if (_closed || (droppable && _queue.Count > 100) || _queue.Count > 2000) return;
            _queue.Enqueue((data, text, droppable));
            _signal.Release();
        }

        public async Task SendLoopAsync(CancellationToken stop)
        {
            try
            {
                while (!_closed && Socket.State == WebSocketState.Open)
                {
                    await _signal.WaitAsync(stop).ConfigureAwait(false);
                    if (!_queue.TryDequeue(out var item)) continue;
                    await Socket.SendAsync(item.Data, item.Text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, stop).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }

        public void Close()
        {
            if (_closed) return;
            _closed = true;
            _signal.Release();
            try { Socket.Abort(); }
            catch (ObjectDisposedException) { }
        }
    }
}
