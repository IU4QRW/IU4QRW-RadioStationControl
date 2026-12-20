using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ft8Decoder.Audio;

/// <summary>
/// Uscita audio con l'API waveOut di Windows (winmm), senza dipendenze esterne: mono, 16 bit,
/// alla frequenza scelta (48000 Hz come WSJT-X). Riproduce un blocco per volta.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WaveOutSink : IDisposable
{
    private const uint WAVE_MAPPER = 0xFFFFFFFF, CALLBACK_EVENT = 0x00050000, WHDR_DONE = 1;

    private readonly uint _device;
    private readonly object _lock = new();
    private readonly AutoResetEvent _event = new(false);
    private nint _handle;
    private volatile bool _stop;

    public int SampleRate { get; }

    /// <param name="device">Indice da <see cref="Devices"/>; -1 = dispositivo predefinito.</param>
    public WaveOutSink(int device = -1, int sampleRate = 48000)
    {
        _device = device < 0 ? WAVE_MAPPER : (uint)device;
        SampleRate = sampleRate;
    }

    /// <summary>Nomi dei dispositivi di uscita (l'indice e' quello da passare al costruttore).</summary>
    public static IReadOnlyList<string> Devices()
    {
        var list = new List<string>();
        uint n = waveOutGetNumDevs();
        for (uint i = 0; i < n; i++)
        {
            WaveOutCaps caps;
            if (waveOutGetDevCapsW(i, &caps, (uint)sizeof(WaveOutCaps)) == 0)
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

    /// <summary>Ritardo fisso tra la scrittura di un blocco e il suono in uscita (s).</summary>
    public double LatencySeconds { get; set; }

    /// <summary>Riproduce subito i campioni (vedi l'altra forma).</summary>
    public bool Play(ReadOnlySpan<short> samples, CancellationToken cancel = default) => Play(samples, null, out _, cancel);

    /// <summary>
    /// Riproduce i campioni e ritorna quando sono finiti o quando viene chiamato
    /// <see cref="Stop"/> (o scatta il token). Il dispositivo si apre e si chiude a ogni blocco.
    /// Con <paramref name="startUtc"/> il primo campione esce a quell'ora (tenendo conto di
    /// <see cref="LatencySeconds"/>); se e' gia' passata, l'inizio si salta.
    /// </summary>
    /// <param name="skippedSeconds">Durata saltata all'inizio per la partenza in ritardo.</param>
    /// <returns>true se riprodotto per intero.</returns>
    public bool Play(ReadOnlySpan<short> samples, DateTime? startUtc, out double skippedSeconds, CancellationToken cancel = default)
    {
        skippedSeconds = 0;
        if (samples.IsEmpty) return true;
        var fmt = new WaveFormatEx
        {
            wFormatTag = 1, nChannels = 1, nSamplesPerSec = (uint)SampleRate, nAvgBytesPerSec = (uint)(2 * SampleRate),
            nBlockAlign = 2, wBitsPerSample = 16, cbSize = 0
        };
        nint h;
        Check(waveOutOpen(&h, _device, &fmt, _event.SafeWaitHandle.DangerousGetHandle(), 0, CALLBACK_EVENT), "waveOutOpen");
        lock (_lock) { _handle = h; _stop = false; }
        if (startUtc is { } st)
        {
            var target = st - TimeSpan.FromSeconds(LatencySeconds);
            if (!PreciseClock.WaitUntil(target, cancel))
            {
                waveOutClose(h);
                lock (_lock) _handle = 0;
                return false;
            }
            double late = (DateTime.UtcNow - target).TotalSeconds;
            if (late > 0.002)
            {
                int skip = (int)Math.Min(samples.Length, Math.Round(late * SampleRate));
                skippedSeconds = (double)skip / SampleRate;
                samples = samples[skip..];
                if (samples.IsEmpty) { waveOutClose(h); lock (_lock) _handle = 0; return false; }
            }
        }
        nint data = (nint)NativeMemory.Alloc((nuint)(samples.Length * 2));
        var hdr = (WaveHdr*)NativeMemory.AllocZeroed((nuint)sizeof(WaveHdr));
        bool complete = false;
        try
        {
            samples.CopyTo(new Span<short>((void*)data, samples.Length));
            hdr->lpData = data;
            hdr->dwBufferLength = (uint)(samples.Length * 2);
            Check(waveOutPrepareHeader(h, hdr, (uint)sizeof(WaveHdr)), "waveOutPrepareHeader");
            Check(waveOutWrite(h, hdr, (uint)sizeof(WaveHdr)), "waveOutWrite");
            using var reg = cancel.Register(Stop);
            while ((hdr->dwFlags & WHDR_DONE) == 0 && !_stop) _event.WaitOne(50);
            complete = !_stop && !cancel.IsCancellationRequested;
            if (!complete) waveOutReset(h);
            while ((hdr->dwFlags & WHDR_DONE) == 0) _event.WaitOne(50);
            waveOutUnprepareHeader(h, hdr, (uint)sizeof(WaveHdr));
        }
        finally
        {
            lock (_lock) _handle = 0;
            waveOutClose(h);
            NativeMemory.Free(hdr);
            NativeMemory.Free((void*)data);
        }
        return complete;
    }

    /// <summary>Interrompe la riproduzione in corso (da qualunque thread).</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stop = true;
            if (_handle != 0) waveOutReset(_handle);
        }
        _event.Set();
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
    private struct WaveOutCaps
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        public fixed char szPname[32];
        public uint dwFormats;
        public ushort wChannels, wReserved1;
        public uint dwSupport;
    }

    private const string Winmm = "winmm.dll";
    [LibraryImport(Winmm)] private static partial uint waveOutGetNumDevs();
    [LibraryImport(Winmm)] private static partial uint waveOutGetDevCapsW(nuint id, WaveOutCaps* caps, uint size);
    [LibraryImport(Winmm)] private static partial uint waveOutOpen(nint* h, uint id, WaveFormatEx* fmt, nint callback, nint instance, uint flags);
    [LibraryImport(Winmm)] private static partial uint waveOutPrepareHeader(nint h, WaveHdr* hdr, uint size);
    [LibraryImport(Winmm)] private static partial uint waveOutUnprepareHeader(nint h, WaveHdr* hdr, uint size);
    [LibraryImport(Winmm)] private static partial uint waveOutWrite(nint h, WaveHdr* hdr, uint size);
    [LibraryImport(Winmm)] private static partial uint waveOutReset(nint h);
    [LibraryImport(Winmm)] private static partial uint waveOutClose(nint h);
}

/// <summary>Attesa fino a un'ora UTC precisa al millisecondo (attesa poi rotazione finale).</summary>
internal static class PreciseClock
{
    /// <returns>false se annullata.</returns>
    public static bool WaitUntil(DateTime utc, CancellationToken cancel)
    {
        while (true)
        {
            if (cancel.IsCancellationRequested) return false;
            var left = utc - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return true;
            if (left > TimeSpan.FromMilliseconds(25))
            {
                if (cancel.WaitHandle.WaitOne(left - TimeSpan.FromMilliseconds(20))) return false;
            }
            else Thread.SpinWait(200);
        }
    }
}