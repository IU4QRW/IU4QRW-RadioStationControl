using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Ft8Decoder;

/// <summary>
/// Decoder FT8 che usa il codice originale di WSJT-X 3.0.2 compilato in ft8wsjtx.dll.
/// Produce gli stessi risultati di <c>jt9 -8</c> su un file WAV.
/// </summary>
/// <remarks>
/// Il decoder nativo ha stato globale (tabelle hash dei nominativi, decodifiche del
/// periodo precedente per a7): le chiamate sono serializzate con un lock di processo.
/// Per la decodifica parallela servira' il port in C#.
/// </remarks>
public static unsafe class WsjtxFt8Decoder
{
    public const int SampleRate = 12000;
    public const int SamplesPerPeriod = 15 * SampleRate;   // 180000

    private static readonly Lock Gate = new();

    /// <summary>Versione dell'API nativa (30002 = WSJT-X 3.0.2).</summary>
    public static int NativeVersion => NativeMethods.Version();

    /// <summary>FFTW planning: 0=ESTIMATE, 1=ESTIMATE_PATIENT (default jt9), 2=MEASURE, 3=PATIENT.</summary>
    public static void SetFftPatience(int patience) { lock (Gate) NativeMethods.SetFftPatience(patience); }

    /// <summary>
    /// Decodifica un periodo di 15 s. <paramref name="samples"/> e' audio mono 12 kHz;
    /// se piu' corto viene completato con zeri, se piu' lungo viene troncato.
    /// </summary>
    /// <param name="utc">Orario del periodo come hhmmss (determina il periodo pari/dispari).</param>
    public static List<Ft8Decode> Decode(ReadOnlySpan<short> samples, int utc, Ft8DecodeOptions? options = null)
    {
        options ??= new Ft8DecodeOptions();
        var wave = new short[SamplesPerPeriod];
        samples[..Math.Min(samples.Length, SamplesPerPeriod)].CopyTo(wave);

        var results = new List<Ft8Decode>();
        var handle = GCHandle.Alloc(results);
        try
        {
            byte[] my = CString(options.MyCall, 12), his = CString(options.HisCall, 12), grid = CString(options.HisGrid, 6);
            lock (Gate)
            {
                fixed (short* pw = wave)
                fixed (byte* pmy = my, phis = his, pgrid = grid)
                {
                    NativeMethods.Decode(pw, utc, options.RxFrequencyHz, options.MinFrequencyHz, options.MaxFrequencyHz,
                        options.Depth, options.EnableAp ? 1 : 0, options.QsoProgress, pmy, phis, pgrid,
                        &OnDecode, GCHandle.ToIntPtr(handle));
                }
            }
        }
        finally { handle.Free(); }
        return results;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDecode(IntPtr user, int snr, float dt, float freq, float sync, int nap, float qual, byte* msg)
    {
        var list = (List<Ft8Decode>)GCHandle.FromIntPtr(user).Target!;
        var text = Encoding.ASCII.GetString(msg, 37).TrimEnd(' ', '\0');
        list.Add(new Ft8Decode(snr, dt, freq, sync, nap, qual, text));
    }

    private static byte[] CString(string s, int max)
    {
        s = (s ?? "").Trim().ToUpperInvariant();
        if (s.Length > max) s = s[..max];
        var b = new byte[max + 1];
        Encoding.ASCII.GetBytes(s, b);
        return b;
    }
}
