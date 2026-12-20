using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ft8Decoder.Audio;

/// <summary>Blocco di campioni catturati; <paramref name="firstSampleUtc"/> e' l'ora stimata del primo.</summary>
public delegate void SamplesHandler(ReadOnlySpan<short> samples, DateTime firstSampleUtc);

/// <summary>
/// Cattura audio con l'API waveIn di Windows (winmm), senza dipendenze esterne: mono, 16 bit,
/// 12000 Hz. La conversione dalla frequenza della scheda la fa il motore audio di Windows.
/// L'ora di ogni blocco si ricava dall'istante in cui il driver lo consegna, meno la sua durata
/// e <see cref="LatencySeconds"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WaveInSource : IDisposable
{
    public const int SampleRate = 12000;
    private const uint WAVE_MAPPER = 0xFFFFFFFF, CALLBACK_EVENT = 0x00050000, WHDR_DONE = 1;

    private readonly uint _device;
    private readonly int _bufferSamples, _bufferCount;
    private nint _handle;
    private WaveHdr* _headers;
    private short* _data;
    private readonly AutoResetEvent _event = new(false);
    private Thread? _thread;
    private volatile bool _running;

    /// <summary>Blocchi catturati (thread di cattura: non bloccare a lungo).</summary>
    public event SamplesHandler? DataAvailable;

    /// <summary>Errore nel thread di cattura.</summary>
    public event Action<Exception>? Error;

    /// <summary>Ritardo fisso tra il suono all'ingresso e la consegna del blocco (s).</summary>
    public double LatencySeconds { get; set; }

    /// <param name="device">Indice da <see cref="Devices"/>; -1 = dispositivo predefinito.</param>
    /// <param name="bufferMilliseconds">Durata di ogni buffer.</param>
    /// <param name="buffers">Numero di buffer in circolo.</param>
    public WaveInSource(int device = -1, int bufferMilliseconds = 50, int buffers = 16)
    {
        _device = device < 0 ? WAVE_MAPPER : (uint)device;
        _bufferSamples = SampleRate * bufferMilliseconds / 1000;
        _bufferCount = buffers;
    }

    /// <summary>Nomi dei dispositivi di ingresso (l'indice e' quello da passare al costruttore).</summary>
    public static IReadOnlyList<string> Devices()
    {
        var list = new List<string>();
        uint n = waveInGetNumDevs();
        for (uint i = 0; i < n; i++)
        {
            WaveInCaps caps;
            if (waveInGetDevCapsW(i, &caps, (uint)sizeof(WaveInCaps)) == 0)
                list.Add(new string(caps.szPname, 0, 32).TrimEnd('\0'));
            else list.Add($"(dispositivo {i})");
        }
        return list;
    }

    /// <summary>Indice del primo dispositivo il cui nome contiene <paramref name="text"/>, oppure -1.</summary>
    public static int FindDevice(string text)
    {
        var d = Devices();
        for (int i = 0; i < d.Count; i++)
            if (d[i].Contains(text, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    public void Start()
    {
        if (_running) return;
        var fmt = new WaveFormatEx
        {
            wFormatTag = 1, nChannels = 1, nSamplesPerSec = SampleRate, nAvgBytesPerSec = 2 * SampleRate,
            nBlockAlign = 2, wBitsPerSample = 16, cbSize = 0
        };
        nint h;
        Check(waveInOpen(&h, _device, &fmt, _event.SafeWaitHandle.DangerousGetHandle(), 0, CALLBACK_EVENT), "waveInOpen");
        _handle = h;
        _headers = (WaveHdr*)NativeMemory.AllocZeroed((nuint)(_bufferCount * sizeof(WaveHdr)));
        _data = (short*)NativeMemory.AllocZeroed((nuint)(_bufferCount * _bufferSamples * 2));
        for (int i = 0; i < _bufferCount; i++)
        {
            var hdr = &_headers[i];
            hdr->lpData = (nint)(_data + i * _bufferSamples);
            hdr->dwBufferLength = (uint)(_bufferSamples * 2);
            Check(waveInPrepareHeader(_handle, hdr, (uint)sizeof(WaveHdr)), "waveInPrepareHeader");
            Check(waveInAddBuffer(_handle, hdr, (uint)sizeof(WaveHdr)), "waveInAddBuffer");
        }
        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "waveIn", Priority = ThreadPriority.Highest };
        _thread.Start();
        Check(waveInStart(_handle), "waveInStart");
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _event.Set();
        _thread?.Join();
        waveInReset(_handle);
        for (int i = 0; i < _bufferCount; i++) waveInUnprepareHeader(_handle, &_headers[i], (uint)sizeof(WaveHdr));
        waveInClose(_handle);
        _handle = 0;
        NativeMemory.Free(_headers); _headers = null;
        NativeMemory.Free(_data); _data = null;
    }

    private long _originEpoch, _counted, _windowStart = -1;
    private double _curMin = double.MaxValue, _prevMin = double.MaxValue;

    private void CaptureLoop()
    {
        int next = 0;
        _originEpoch = DateTime.UtcNow.Ticks;
        _counted = 0; _windowStart = -1;
        _curMin = _prevMin = double.MaxValue;
        Span<int> done = stackalloc int[_bufferCount];
        while (_running)
        {
            _event.WaitOne(200);
            if (!_running) break;
            // tutti i buffer pronti, in ordine; l'ultimo finisce "adesso"
            int nd = 0, total = 0;
            while (nd < _bufferCount && (_headers[next].dwFlags & WHDR_DONE) != 0)
            {
                done[nd++] = next;
                total += (int)(_headers[next].dwBytesRecorded / 2);
                next = (next + 1) % _bufferCount;
            }
            if (nd == 0) continue;
            // Ora del primo campione = origine + campioni contati. L'origine si stima come minimo
            // di (ora di consegna - campioni contati) sulle ultime due finestre di 5 s: il ritardo
            // di consegna e' sempre positivo, il minimo lo toglie quasi tutto e segue la deriva
            // dell'orologio della scheda.
            long nowTicks = DateTime.UtcNow.Ticks;
            double raw = (nowTicks - _originEpoch) / (double)TimeSpan.TicksPerSecond - (double)(_counted + total) / SampleRate;
            if (_windowStart < 0 || _counted - _windowStart >= 5 * SampleRate)
            {
                _prevMin = _curMin;
                _curMin = double.MaxValue;
                _windowStart = _counted;
            }
            _curMin = Math.Min(_curMin, raw);
            double origin = Math.Min(_curMin, _prevMin);
            DateTime t = new DateTime(_originEpoch, DateTimeKind.Utc)
                + TimeSpan.FromSeconds(origin + (double)_counted / SampleRate - LatencySeconds);
            _counted += total;
            for (int q = 0; q < nd; q++)
            {
                var hdr = &_headers[done[q]];
                int n = (int)(hdr->dwBytesRecorded / 2);
                try { DataAvailable?.Invoke(new ReadOnlySpan<short>((void*)hdr->lpData, n), t); }
                catch (Exception ex) { try { Error?.Invoke(ex); } catch { } }
                t += TimeSpan.FromSeconds((double)n / SampleRate);
                hdr->dwBytesRecorded = 0;
                hdr->dwFlags &= ~WHDR_DONE;
                uint r = waveInAddBuffer(_handle, hdr, (uint)sizeof(WaveHdr));
                if (r != 0) { try { Error?.Invoke(new IOException($"waveInAddBuffer: errore MMSYSERR {r}")); } catch { } }
            }
        }
    }

    private static void Check(uint r, string what)
    {
        if (r != 0) throw new IOException($"{what}: errore MMSYSERR {r}");
    }

    public void Dispose()
    {
        Stop();
        _event.Dispose();
    }

    // ------------------------------------------------------------------ winmm

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public nint lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags, dwLoops;
        public nint lpNext, reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct WaveInCaps
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        public fixed char szPname[32];
        public uint dwFormats;
        public ushort wChannels, wReserved1;
    }

    private const string Winmm = "winmm.dll";
    [LibraryImport(Winmm)] private static partial uint waveInGetNumDevs();
    [LibraryImport(Winmm)] private static partial uint waveInGetDevCapsW(nuint id, WaveInCaps* caps, uint size);
    [LibraryImport(Winmm)] private static partial uint waveInOpen(nint* h, uint id, WaveFormatEx* fmt, nint callback, nint instance, uint flags);
    [LibraryImport(Winmm)] private static partial uint waveInPrepareHeader(nint h, WaveHdr* hdr, uint size);
    [LibraryImport(Winmm)] private static partial uint waveInUnprepareHeader(nint h, WaveHdr* hdr, uint size);
    [LibraryImport(Winmm)] private static partial uint waveInAddBuffer(nint h, WaveHdr* hdr, uint size);
    [LibraryImport(Winmm)] private static partial uint waveInStart(nint h);
    [LibraryImport(Winmm)] private static partial uint waveInReset(nint h);
    [LibraryImport(Winmm)] private static partial uint waveInClose(nint h);
}
