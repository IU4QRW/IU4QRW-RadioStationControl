using System.IO;
using System.Security.Cryptography;
using DualRigControl.Audio;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

// La parte che vale solo sul PC con la radio (scheda audio di Windows e stazione interna): l'app Android non la usa.

/// <summary>La scheda audio USB di una radio collegata a questo PC: porta l'audio da e verso la stazione.</summary>
public sealed class RadioCodec : IDisposable
{
    private readonly RadioAudio _audio;

    private RadioCodec(RadioAudio audio) => _audio = audio;

    public float FromRadio { set => _audio.MicrophoneGain = value; }
    public float ToRadio { set => _audio.Volume = value; }

    /// <summary>
    /// La scelta salvata, altrimenti la scheda «USB Audio CODEC» se ce n'è una sola. Mai quella predefinita
    /// per caso; con due radio bisogna scegliere.
    /// </summary>
    public static AudioDevice? Choose(IEnumerable<AudioDevice> devices, string saved)
    {
        if (saved.Length > 0) return devices.FirstOrDefault(d => d.Name == saved);
        var codecs = devices.Where(d => d.Name.Contains("USB Audio CODEC", StringComparison.OrdinalIgnoreCase)).ToList();
        return codecs.Count == 1 ? codecs[0] : null;
    }

    /// <summary>Null se l'audio non parte; il motivo è in <paramref name="problem"/>.</summary>
    public static RadioCodec? Start(StationShare share, AudioDevice? input, AudioDevice? output, int fromLevel, int toLevel, out string problem)
    {
        if (input == null || output == null)
        {
            problem = L.T("Scegli le due schede audio USB della radio.");
            return null;
        }
        var audio = new RadioAudio(MuLaw.SampleRate) { MicrophoneGain = fromLevel / 100f, Volume = toLevel / 100f };
        try
        {
            audio.StartPlayback(output.Number);
            audio.MicrophoneData += share.SendAudio;
            audio.SetMicrophone(true, input.Number);
            // L'audio dell'operatore arriva alla radio solo mentre la stazione sta trasmettendo.
            share.TransmitOutputName = output.Name;
            share.TransmitBacklogMs = () => audio.PlaybackBacklogMs;
            share.TransmitAudio += audio.Play;
        }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException)
        {
            audio.Dispose();
            problem = ex.Message;
            return null;
        }
        problem = "";
        return new RadioCodec(audio);
    }

    public void Dispose() => _audio.Dispose();
}

/// <summary>
/// Per un apparato collegato a questo PC (via COM o simulato): una stazione interna, raggiungibile solo da
/// questo computer. Così valgono le stesse protezioni della stazione remota.
/// </summary>
public sealed class LocalStationLink : IStationLink
{
    private readonly StationHost _host;
    private readonly StationClient _client = new();
    private DemoAudio? _demo;
    private RadioCodec? _codec;
    private bool _disposed;

    private LocalStationLink(StationHost host, StationShare share)
    {
        _host = host;
        Share = share;
        _client.StateReceived += state => StateReceived?.Invoke(state);
        _client.AudioReceived += pcm => AudioReceived?.Invoke(pcm);
        _client.Failed += message => Failed?.Invoke(message);
    }

    public Task Ready { get; private set; } = Task.CompletedTask;
    public event Action<StationState>? StateReceived;
    public event Action<byte[]>? AudioReceived;
    public event Action<string>? Failed;

    public StationHost Host => _host;
    public StationShare Share { get; }

    /// <summary>Apre l'apparato (errori compresi) e avvia il collegamento interno.</summary>
    public static LocalStationLink Open(StationShare share, bool demoAudio = false)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var host = new StationHost(new StationOptions { Shares = new[] { share }, Password = password, Port = 0, LoopbackOnly = true });
        var problems = host.Start();
        if (problems.Count > 0)
        {
            host.Dispose();
            throw new IOException(problems[0]);
        }
        var link = new LocalStationLink(host, share);
        if (demoAudio) link._demo = new DemoAudio(share.SendAudio);
        link.Ready = link._client.ConnectAsync("127.0.0.1", host.Port, password, share.Id, "locale");
        return link;
    }

    public void AttachCodec(RadioCodec codec) => _codec = codec;
    public RadioCodec? Codec => _codec;

    public void Send(string name, string? text = null, int value = 0) => _client.Send(name, text, value);
    public void SendAudio(byte[] pcm) => _client.SendAudio(pcm);
    public Task<string?> CatRequestAsync(string command) => _client.CatRequestAsync(command);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.Dispose();
        _demo?.Dispose();
        // Chiudendo la stazione interna la radio torna in ricezione e il rotore si ferma.
        _host.Dispose();
        _codec?.Dispose();
    }
}
