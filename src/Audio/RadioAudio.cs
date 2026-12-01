using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DualRigControl.Net;
using NAudio;
using NAudio.Wave;
using DualRigControl.Localization;

namespace DualRigControl.Audio;

public sealed record AudioDevice(string Name, int Number)
{
    public override string ToString() => Name;
}

/// <summary>Altoparlanti e microfono del PC per una radio collegata in rete (48 kHz, 16 bit, mono).</summary>
public sealed class RadioAudio : IDisposable
{
    private const int MaximumDelayMs = 400;
    private readonly WaveFormat Format;

    /// <summary>48 kHz per le radio Icom in rete; la stazione remota usa 16 kHz.</summary>
    public RadioAudio(int sampleRate = IcomPackets.SampleRate) => Format = new WaveFormat(sampleRate, 16, 1);

    private WaveOutEvent? _output;
    private BufferedWaveProvider? _buffer;
    private WaveInEvent? _input;
    private readonly object _gate = new();

    /// <summary>Volume di ascolto 0…1.</summary>
    public volatile float Volume = 0.8f;
    /// <summary>Guadagno del microfono 0…2.</summary>
    public volatile float MicrophoneGain = 1f;

    public event Action<byte[]>? MicrophoneData;
    /// <summary>Picco 0…1 dell'ultimo blocco del microfono.</summary>
    public event Action<double>? MicrophoneLevel;

    public bool IsMicrophoneOpen => _input != null;

    // ---------- Elenco dei dispositivi ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort Manufacturer;
        public ushort Product;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels;
        public ushort Reserved;
        public uint Support;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveOutGetDevCapsW(IntPtr device, out WaveOutCaps caps, int size);

    private static AudioDevice WindowsDefault => new(L.T("Predefinito di Windows"), -1);

    public static List<AudioDevice> Outputs()
    {
        var list = new List<AudioDevice> { WindowsDefault };
        for (var i = 0; i < waveOutGetNumDevs(); i++)
            if (waveOutGetDevCapsW(i, out var caps, Marshal.SizeOf<WaveOutCaps>()) == 0)
                list.Add(new AudioDevice(caps.Name, i));
        return list;
    }

    public static List<AudioDevice> Inputs()
    {
        var list = new List<AudioDevice> { WindowsDefault };
        try
        {
            for (var i = 0; i < WaveInEvent.DeviceCount; i++)
                list.Add(new AudioDevice(WaveInEvent.GetCapabilities(i).ProductName, i));
        }
        catch (MmException) { }
        return list;
    }

    // ---------- Ascolto ----------

    public void StartPlayback(int device)
    {
        lock (_gate)
        {
            StopPlayback();
            var buffer = new BufferedWaveProvider(Format) { BufferDuration = TimeSpan.FromSeconds(2), DiscardOnBufferOverflow = true };
            var output = new WaveOutEvent { DeviceNumber = device, DesiredLatency = OutputLatencyMs };
            output.Init(buffer);
            output.Play();
            _buffer = buffer;
            _output = output;
        }
    }

    private void StopPlayback()
    {
        _output?.Dispose();
        _output = null;
        _buffer = null;
    }

    private const int OutputLatencyMs = 120;
    private long _playedAt = -10_000;

    public void Play(byte[] pcm)
    {
        var buffer = _buffer;
        if (buffer == null) return;
        // Se il ritardo cresce (orologi diversi, rete irregolare) si riparte da zero.
        if (buffer.BufferedDuration.TotalMilliseconds > MaximumDelayMs) buffer.ClearBuffer();
        var scaled = Scale(pcm, Volume, out _);
        buffer.AddSamples(scaled, 0, scaled.Length);
        _playedAt = Environment.TickCount64;
    }

    /// <summary>Quanto audio deve ancora uscire dalla scheda (coda più il ritardo dell'uscita), in millisecondi.</summary>
    public int PlaybackBacklogMs
    {
        get
        {
            var buffer = _buffer;
            if (buffer == null) return 0;
            var queued = (int)buffer.BufferedDuration.TotalMilliseconds;
            return queued > 0 || Environment.TickCount64 - _playedAt < OutputLatencyMs ? queued + OutputLatencyMs : 0;
        }
    }

    /// <summary>Applica un guadagno ai campioni a 16 bit, senza superare il fondo scala.</summary>
    public static byte[] Scale(ReadOnlySpan<byte> pcm, float gain, out double peak)
    {
        var result = new byte[pcm.Length & ~1];
        var max = 0;
        for (var i = 0; i < result.Length; i += 2)
        {
            var sample = (int)MathF.Round(BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]) * gain);
            sample = Math.Clamp(sample, short.MinValue, short.MaxValue);
            max = Math.Max(max, Math.Abs(sample));
            BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(i), (short)sample);
        }
        peak = max / 32768.0;
        return result;
    }

    // ---------- Microfono ----------

    /// <summary>Il microfono resta aperto solo mentre serve (trasmissione, VOX o prova).</summary>
    public void SetMicrophone(bool open, int device)
    {
        lock (_gate)
        {
            if (open == (_input != null)) return;
            if (!open)
            {
                CloseMicrophone();
                return;
            }
            var input = new WaveInEvent { DeviceNumber = device, WaveFormat = Format, BufferMilliseconds = 20 };
            input.DataAvailable += (_, e) =>
            {
                var scaled = Scale(e.Buffer.AsSpan(0, e.BytesRecorded), MicrophoneGain, out var peak);
                MicrophoneLevel?.Invoke(peak);
                MicrophoneData?.Invoke(scaled);
            };
            try { input.StartRecording(); }
            catch
            {
                input.Dispose();
                throw;
            }
            _input = input;
        }
    }

    private void CloseMicrophone()
    {
        var input = _input;
        _input = null;
        if (input == null) return;
        try { input.StopRecording(); }
        catch (MmException) { }
        input.Dispose();
        MicrophoneLevel?.Invoke(0);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            CloseMicrophone();
            StopPlayback();
        }
    }
}
