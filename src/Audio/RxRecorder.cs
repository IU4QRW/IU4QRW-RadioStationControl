using System.IO;
using System.Runtime.InteropServices;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace DualRigControl.Audio;

/// <summary>
/// Registrazione automatica dell'audio ricevuto, comandata dal segnale: parte quando c'è qualcosa da sentire (squelch
/// della radio aperto, se la radio lo dice, e livello sopra la soglia), tiene anche il secondo precedente per non
/// tagliare l'inizio e si ferma dopo qualche secondo di silenzio. Un file MP3 (mono) per ogni passaggio e per ogni
/// radio: mentre arriva l'audio si scrive un WAV (così un arresto improvviso non lo perde) e alla chiusura lo si
/// converte con il codificatore MP3 di Windows; se non riesce, resta il WAV.
/// I tempi si contano sui campioni ricevuti, non sull'orologio.
/// </summary>
public sealed class RxRecorder : IDisposable
{
    /// <summary>Audio tenuto prima dell'inizio del segnale.</summary>
    public const double PreRollSeconds = 1.0;
    /// <summary>Silenzio dopo il quale il file si chiude.</summary>
    public const double HangSeconds = 3.0;
    /// <summary>Il segnale deve durare almeno così per aprire un file (i colpi brevi non contano).</summary>
    public const double MinSignalSeconds = 0.3;
    /// <summary>Durata massima di un file: poi se ne apre un altro.</summary>
    public const double MaxFileSeconds = 600;
    private const int Mp3BitRate = 64000;

    private readonly object _gate = new();
    private readonly Func<string> _folder;
    private readonly LinkedList<byte[]> _before = new();
    private readonly List<Task> _conversions = new();
    private int _beforeBytes;
    private double _signalRun, _silence, _written, _flushed;
    private WaveFileWriter? _writer;
    private int _rate, _fileRate;
    private double _position;
    private short _previous;
    private bool _enabled;
    private int _threshold = DefaultThreshold;

    public const int DefaultThreshold = 30;

    public RxRecorder(Func<string> folder) => _folder = folder;

    /// <summary>La cartella normale delle registrazioni: Documenti\IU4QRW Radio station Control\Registrazioni.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "IU4QRW Radio station Control", "Registrazioni");

    /// <summary>Cambia lo stato (file aperto, chiuso, convertito o errore). Può arrivare dal thread dell'audio.</summary>
    public event Action? Changed;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) Stop();
            else
            {
                Error = "";
                Changed?.Invoke();
            }
        }
    }

    /// <summary>Soglia del livello, da 0 (molto sensibile) a 100: da -70 a -10 dB rispetto al massimo.</summary>
    public int Threshold
    {
        get => _threshold;
        set => _threshold = Math.Clamp(value, 0, 100);
    }

    public static double ThresholdDb(int threshold) => -70 + 0.6 * threshold;

    public bool IsRecording
    {
        get { lock (_gate) return _writer != null; }
    }

    /// <summary>Il file in corso o l'ultimo scritto ("" se nessuno): WAV mentre si registra, poi MP3.</summary>
    public string LastFile { get; private set; } = "";

    /// <summary>Perché la registrazione non riesce ("" se va tutto bene).</summary>
    public string Error { get; private set; } = "";

    /// <summary>Perché l'ultimo file è rimasto in WAV invece che in MP3 ("" se è andata).</summary>
    public string Warning { get; private set; } = "";

    /// <summary>La frequenza del file: l'MP3 di Windows accetta 32000, 44100 e 48000 Hz.</summary>
    public static int FileRate(int sampleRate) => sampleRate is 32000 or 44100 or 48000 ? sampleRate : sampleRate < 32000 ? 32000 : 48000;

    /// <summary>Il livello efficace di un blocco di campioni a 16 bit, in dB rispetto al massimo (-100 = silenzio).</summary>
    public static double LevelDb(ReadOnlySpan<byte> pcm)
    {
        var samples = pcm.Length / 2;
        if (samples == 0) return -100;
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            double s = (short)(pcm[2 * i] | pcm[2 * i + 1] << 8);
            sum += s * s;
        }
        var rms = Math.Sqrt(sum / samples) / 32768;
        return rms <= 0.00001 ? -100 : 20 * Math.Log10(rms);
    }

    /// <summary>
    /// Un blocco di audio ricevuto. <paramref name="squelchOpen"/> è lo stato dello squelch detto dalla radio
    /// (null se non si sa: decide il livello). <paramref name="label"/> serve al nome del file.
    /// </summary>
    public void Feed(byte[] pcm, int sampleRate, bool? squelchOpen, Func<string> label)
    {
        if (!_enabled || pcm.Length < 2 || sampleRate <= 0) return;
        var changed = false;
        lock (_gate)
        {
            if (!_enabled) return;
            try
            {
                if (sampleRate != _rate)
                {
                    changed = Close();
                    Forget();
                    _rate = sampleRate;
                }
                var seconds = pcm.Length / 2.0 / sampleRate;
                var signal = squelchOpen != false && LevelDb(pcm) > ThresholdDb(_threshold);
                if (_writer == null)
                {
                    var copy = (byte[])pcm.Clone();
                    _before.AddLast(copy);
                    _beforeBytes += copy.Length;
                    _signalRun = signal ? _signalRun + seconds : 0;
                    var keep = (int)((PreRollSeconds + _signalRun) * sampleRate) * 2;
                    while (_before.Count > 1 && _beforeBytes - _before.First!.Value.Length >= keep)
                    {
                        _beforeBytes -= _before.First.Value.Length;
                        _before.RemoveFirst();
                    }
                    if (_signalRun >= MinSignalSeconds - 1e-9)
                    {
                        Open(sampleRate, label);
                        foreach (var block in _before) Write(block);
                        Forget();
                        changed = true;
                    }
                }
                else
                {
                    Write(pcm);
                    _silence = signal ? 0 : _silence + seconds;
                    if (_silence >= HangSeconds - 1e-9 || _written >= MaxFileSeconds) changed |= Close();
                    else if (_written - _flushed >= 5)
                    {
                        // L'intestazione del file resta giusta anche se il programma si chiudesse di colpo.
                        _writer.Flush();
                        _flushed = _written;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Error = ex.Message;
                Close();
                Forget();
                _enabled = false;
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    private void Open(int sampleRate, Func<string> label)
    {
        var folder = _folder();
        Directory.CreateDirectory(folder);
        var name = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + Safe(label());
        var path = Path.Combine(folder, name + ".wav");
        FileStream? stream = null;
        // Due radio possono aprire un file nello stesso secondo: ognuna ne ha uno suo, mai sovrascritto.
        for (var n = 2; stream == null; n++)
        {
            if (!File.Exists(path) && !File.Exists(Path.ChangeExtension(path, ".mp3")))
            {
                try
                {
                    stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    break;
                }
                catch (IOException) when (File.Exists(path)) { }
            }
            path = Path.Combine(folder, $"{name}_{n}.wav");
        }
        _fileRate = FileRate(sampleRate);
        _writer = new WaveFileWriter(stream!, new WaveFormat(_fileRate, 16, 1));
        _position = 1;
        _previous = 0;
        LastFile = path;
        _written = _flushed = _silence = 0;
        Error = "";
        Warning = "";
    }

    /// <summary>Un nome di file senza caratteri vietati.</summary>
    public static string Safe(string text)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string((text ?? "").Select(c => bad.Contains(c) || c == ' ' ? '_' : c).ToArray()).Trim('_', '.');
        return clean.Length == 0 ? "radio" : clean.Length > 60 ? clean[..60] : clean;
    }

    /// <summary>I campioni portati alla frequenza del file (interpolazione lineare, continua da un blocco all'altro).</summary>
    private byte[] Resample(byte[] block)
    {
        var count = block.Length / 2;
        if (_fileRate == _rate || count == 0) return block;
        var step = (double)_rate / _fileRate;
        var output = new List<byte>((int)(count / step + 2) * 2);
        // La posizione 0 è l'ultimo campione del blocco precedente, 1 il primo di questo.
        short At(int i) => i == 0 ? _previous : (short)(block[2 * i - 2] | block[2 * i - 1] << 8);
        while (_position <= count)
        {
            var i = (int)_position;
            var part = _position - i;
            var value = (short)Math.Round(part <= 0 ? At(i) : At(i) * (1 - part) + At(i + 1) * part);
            output.Add((byte)value);
            output.Add((byte)(value >> 8));
            _position += step;
        }
        _previous = At(count);
        _position -= count;
        return output.ToArray();
    }

    private void Write(byte[] block)
    {
        var samples = Resample(block);
        _writer!.Write(samples, 0, samples.Length & ~1);
        _written += block.Length / 2.0 / _rate;
    }

    private bool Close()
    {
        var writer = _writer;
        if (writer == null) return false;
        _writer = null;
        try { writer.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
            return true;
        }
        var wav = LastFile;
        _conversions.RemoveAll(t => t.IsCompleted);
        _conversions.Add(Task.Run(() => ToMp3(wav)));
        return true;
    }

    /// <summary>Converte in MP3 un WAV finito e toglie il WAV; se non riesce, il WAV resta.</summary>
    private void ToMp3(string wav)
    {
        var mp3 = Path.ChangeExtension(wav, ".mp3");
        // Si lavora su un nome provvisorio: l'MP3 compare solo se è completo.
        var partial = Path.ChangeExtension(wav, ".parziale.mp3");
        try
        {
            MediaFoundationApi.Startup();
            using (var reader = new WaveFileReader(wav)) MediaFoundationEncoder.EncodeToMp3(reader, partial, Mp3BitRate);
            File.Move(partial, mp3);
            File.Delete(wav);
            if (LastFile == wav) LastFile = mp3;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
                                       or NotSupportedException or COMException or DllNotFoundException)
        {
            Warning = ex.Message;
        }
        Changed?.Invoke();
    }

    /// <summary>Le conversioni in MP3 ancora in corso (per chiudere il programma e per le prove).</summary>
    public Task Conversions
    {
        get { lock (_gate) return Task.WhenAll(_conversions.ToArray()); }
    }

    private void Forget()
    {
        _before.Clear();
        _beforeBytes = 0;
        _signalRun = 0;
    }

    /// <summary>Chiude il file in corso (scollegando o spegnendo la registrazione).</summary>
    public void Stop()
    {
        bool changed;
        lock (_gate)
        {
            changed = Close();
            Forget();
        }
        if (changed || !_enabled) Changed?.Invoke();
    }

    public void Dispose()
    {
        Stop();
        // Chiudendo il programma si lasciano finire le conversioni (se non basta, resta il WAV).
        Conversions.Wait(TimeSpan.FromSeconds(15));
    }
}
