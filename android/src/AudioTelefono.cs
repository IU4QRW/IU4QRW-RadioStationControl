using Android.Media;

namespace IU4QRW.Remoto;

/// <summary>
/// L'audio del telefono: ciò che la radio riceve va all'altoparlante (o alle cuffie), la voce dal microfono parte
/// solo mentre si trasmette. PCM mono a 16 bit, alla frequenza del collegamento (16 kHz stazione, 48 kHz Icom in rete).
/// </summary>
public sealed class PhoneAudio : IDisposable
{
    private readonly int _rate;
    private readonly object _gate = new();
    private AudioTrack? _track;
    private AudioRecord? _record;
    private Thread? _capture;
    private volatile bool _capturing;
    private float _volume = 0.8f;

    public PhoneAudio(int sampleRate)
    {
        _rate = sampleRate;
        var minimum = AudioTrack.GetMinBufferSize(sampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
        // Circa 300 ms di margine: la VPN consegna l'audio a scatti.
        var size = Math.Max(minimum * 2, sampleRate * 2 * 3 / 10);
        _track = new AudioTrack.Builder()
            .SetAudioAttributes(new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Speech)!.Build()!)
            .SetAudioFormat(new AudioFormat.Builder()
                .SetEncoding(Encoding.Pcm16bit)!.SetSampleRate(sampleRate)!.SetChannelMask(ChannelOut.Mono)!.Build()!)
            .SetBufferSizeInBytes(size)
            .SetTransferMode(AudioTrackMode.Stream)
            .Build();
        _track.Play();
    }

    public float Volume
    {
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            lock (_gate) _track?.SetVolume(_volume);
        }
    }

    /// <summary>Guadagno del microfono (1 = com'è).</summary>
    public float MicrophoneGain { get; set; } = 1;

    /// <summary>Il picco (0…1) dell'ultimo blocco del microfono.</summary>
    public float MicrophonePeak { get; private set; }

    /// <summary>Audio ricevuto: se l'altoparlante è indietro si scarta, il ritardo non si accumula.</summary>
    public void Play(byte[] pcm)
    {
        lock (_gate) _track?.Write(pcm, 0, pcm.Length, WriteMode.NonBlocking);
    }

    /// <summary>Apre il microfono e consegna blocchi di 20 ms finché non si chiama <see cref="StopMicrophone"/>.</summary>
    public bool StartMicrophone(Action<byte[]> send)
    {
        if (_capturing) return true;
        var block = _rate / 50 * 2;
        var minimum = AudioRecord.GetMinBufferSize(_rate, ChannelIn.Mono, Encoding.Pcm16bit);
        // «VoiceRecognition»: niente guadagno automatico o soppressione che rovinino la modulazione.
        var record = new AudioRecord(AudioSource.VoiceRecognition, _rate, ChannelIn.Mono, Encoding.Pcm16bit, Math.Max(minimum, block * 4));
        if (record.State != State.Initialized)
        {
            record.Release();
            return false;
        }
        record.StartRecording();
        _record = record;
        _capturing = true;
        _capture = new Thread(() =>
        {
            var buffer = new byte[block];
            while (_capturing)
            {
                var read = record.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                var data = new byte[read];
                var peak = 0;
                for (var i = 0; i + 1 < read; i += 2)
                {
                    var sample = (int)((short)(buffer[i] | buffer[i + 1] << 8) * MicrophoneGain);
                    sample = Math.Clamp(sample, short.MinValue, short.MaxValue);
                    peak = Math.Max(peak, Math.Abs(sample));
                    data[i] = (byte)sample;
                    data[i + 1] = (byte)(sample >> 8);
                }
                MicrophonePeak = Math.Min(1, peak / 32767f);
                if (_capturing) send(data);
            }
        }) { IsBackground = true, Name = "microfono" };
        _capture.Start();
        return true;
    }

    public void StopMicrophone()
    {
        if (!_capturing) return;
        _capturing = false;
        MicrophonePeak = 0;
        try { _record?.Stop(); }
        catch (Java.Lang.IllegalStateException) { }
        _capture?.Join(500);
        _record?.Release();
        _record = null;
    }

    public void Dispose()
    {
        StopMicrophone();
        lock (_gate)
        {
            _track?.Release();
            _track = null;
        }
    }
}
