namespace Ft8Decoder.Codec;

/// <summary>
/// Codifica JT4 di WSJT-X 3.0.2 (gen4, encode4, interleave4, getmet4, extract4): messaggi da 72 bit di
/// packjt (come JT65/JT9), codice convoluzionale K = 32 r = 1/2 (encode232), interleaving a inversione
/// di bit, 206 simboli a 4 toni (bit di dati = MSB, sequenza pseudocasuale npr = LSB; invertita per
/// i messaggi "OOO"). Decodifica con il Fano sequenziale di fano232 e la tabella metrica di getmet4.
/// </summary>
public static class Jt4Codec
{
    /// <summary>npr del modulo jt4 (207 valori, il primo non si trasmette).</summary>
    public static ReadOnlySpan<byte> Npr =>
    [
        0,0,0,0,1,1,0,0,0,1,1,0,1,1,0,0,1,0,1,0,0,0,0,0,0,0,1,1,0,0,
        0,0,0,0,0,0,0,0,0,0,1,0,1,1,0,1,1,0,1,0,1,1,1,1,1,0,1,0,0,0,
        1,0,0,1,0,0,1,1,1,1,1,0,0,0,1,0,1,0,0,0,1,1,1,1,0,1,1,0,0,1,
        0,0,0,1,1,0,1,0,1,0,1,0,1,0,1,1,1,1,1,0,1,0,1,0,1,1,0,1,0,1,
        0,1,1,1,0,0,1,0,1,1,0,1,1,1,1,0,0,0,0,1,1,0,1,1,0,0,0,1,1,1,
        0,1,1,1,0,1,1,1,0,0,1,0,0,0,1,1,0,1,1,0,0,1,0,0,0,1,1,1,1,1,
        1,0,0,1,1,0,0,0,0,1,1,0,0,0,1,0,1,1,0,1,1,1,1,0,1,0,1,
    ];

    /// <summary>nch del modulo jt4: larghezza dei sottomodi A..G in unita' di 4,375 Hz.</summary>
    public static ReadOnlySpan<int> Nch => [1, 2, 4, 9, 18, 36, 72];

    /// <summary>Spaziatura dei toni del sottomodo 0..6 (A..G) in Hz, come MainWindow.</summary>
    public static double ToneSpacing(int subMode) => Nch[subMode] * 4.375;

    // ------------------------------------------------------------------ getmet4

    private static readonly float[] Xx0 =
    [
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f, 1.000f,
        0.988f, 1.000f, 0.991f, 0.993f, 1.000f, 0.995f, 1.000f, 0.991f,
        1.000f, 0.991f, 0.992f, 0.991f, 0.990f, 0.990f, 0.992f, 0.996f,
        0.990f, 0.994f, 0.993f, 0.991f, 0.992f, 0.989f, 0.991f, 0.987f,
        0.985f, 0.989f, 0.984f, 0.983f, 0.979f, 0.977f, 0.971f, 0.975f,
        0.974f, 0.970f, 0.970f, 0.970f, 0.967f, 0.962f, 0.960f, 0.957f,
        0.956f, 0.953f, 0.942f, 0.946f, 0.937f, 0.933f, 0.929f, 0.920f,
        0.917f, 0.911f, 0.903f, 0.895f, 0.884f, 0.877f, 0.869f, 0.858f,
        0.846f, 0.834f, 0.821f, 0.806f, 0.790f, 0.775f, 0.755f, 0.737f,
        0.713f, 0.691f, 0.667f, 0.640f, 0.612f, 0.581f, 0.548f, 0.510f,
        0.472f, 0.425f, 0.378f, 0.328f, 0.274f, 0.212f, 0.146f, 0.075f,
        0.000f, -0.079f, -0.163f, -0.249f, -0.338f, -0.425f, -0.514f, -0.606f,
        -0.706f, -0.796f, -0.895f, -0.987f, -1.084f, -1.181f, -1.280f, -1.376f,
        -1.473f, -1.587f, -1.678f, -1.790f, -1.882f, -1.992f, -2.096f, -2.201f,
        -2.301f, -2.411f, -2.531f, -2.608f, -2.690f, -2.829f, -2.939f, -3.058f,
        -3.164f, -3.212f, -3.377f, -3.463f, -3.550f, -3.768f, -3.677f, -3.975f,
        -4.062f, -4.098f, -4.186f, -4.261f, -4.472f, -4.621f, -4.623f, -4.608f,
        -4.822f, -4.870f, -4.652f, -4.954f, -5.108f, -5.377f, -5.544f, -5.995f,
        -5.632f, -5.826f, -6.304f, -6.002f, -6.559f, -6.369f, -6.658f, -7.016f,
        -6.184f, -7.332f, -6.534f, -6.152f, -6.113f, -6.288f, -6.426f, -6.313f,
        -9.966f, -6.371f, -9.966f, -7.055f, -9.966f, -6.629f, -6.313f, -9.966f,
        -5.858f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
        -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f, -9.966f,
    ];

    /// <summary>mettab(-128:127, 0:1) di getmet4, indice [s + 128 + 256*bit].</summary>
    internal static readonly int[] MetTab = BuildMetTab();
    internal const int NDelta = 170;   // nint(3.4*50)

    private static int[] BuildMetTab()
    {
        var mt = new int[512];
        const float bias = 0.5f, scale = 50f;
        for (int i = 0; i <= 255; i++)
        {
            float xx = Xx0[i];
            if (i >= 160) xx = Xx0[160] - (i - 160) * 6.822f / 65.3f;
            mt[i] = F.NInt(scale * (xx - bias));                // mettab(i-128,0)
            if (i >= 1) mt[256 + 256 - i] = mt[i];              // mettab(128-i,1) = mettab(i-128,0)
        }
        mt[256] = mt[257];                                      // mettab(-128,1) = mettab(-127,1)
        return mt;
    }

    // ------------------------------------------------------------------ codifica

    /// <summary>
    /// encode4: chkmsg (che toglie " OOO" da <paramref name="message"/>, 22 caratteri, come in WSJT-X),
    /// packmsg, entail, encode232 (206 bit), interleave4. ncode[206] = bit codificati 0/1.
    /// </summary>
    public static void Encode4(ref string message, Span<int> ncode)
    {
        message = F.Fix(message, 22);
        Jt65Message.ChkMsg(ref message, out _, out _, out _);
        Span<int> dgen = stackalloc int[12];
        Jt65Message.PackMsg(message, dgen, out _);
        Span<byte> data0 = stackalloc byte[13];
        Jt9Codec.Entail(dgen, data0);
        Span<sbyte> symbol = stackalloc sbyte[216];
        Jt9Codec.Encode232(data0, 206, symbol);
        Span<sbyte> tmp = stackalloc sbyte[206];
        Jt9Codec.Interleave9(symbol[..206], 1, tmp);             // interleave4 = stessa permutazione di interleave9
        for (int i = 0; i < 206; i++) ncode[i] = tmp[i];
    }

    /// <summary>
    /// gen4: itone[206] (0..3), messaggio come verra' ricevuto e itype di packmsg. Con "@freq" (es. "@1500")
    /// itone[0] = frequenza del tono singolo, msgsent = messaggio e itype = -1. Con ichk != 0 non tocca itone.
    /// </summary>
    public static void Gen4(string msg0, int ichk, Span<int> itone, out string msgsent, out int itype)
    {
        msg0 = F.Fix(msg0, 22);
        if (msg0[0] == '@')
        {
            itone[0] = F.ListReadInt(F.Sub(msg0, 2, 5), out int nfreq) ? nfreq : 1000;
            msgsent = msg0;
            itype = -1;
            return;
        }
        string message = Jt65Message.FmtMsg(msg0);
        Span<int> dgen = stackalloc int[12];
        Jt65Message.PackMsg(message, dgen, out itype);
        msgsent = Jt65Message.UnpackMsg(dgen);
        if (ichk != 0) return;
        Encode4(ref message, itone);
        int i1 = F.Index(message, "-");
        char c = F.Ch(message, i1 + 1);
        bool inv = i1 >= 9 && c >= '0' && c <= '3';             // sincronismo invertito '#'
        var npr = Npr;
        for (int i = 0; i < 206; i++) itone[i] = 2 * itone[i] + (inv ? 1 - npr[i + 1] : npr[i + 1]);
    }

    // ------------------------------------------------------------------ decodifica

    /// <summary>
    /// extract4: normalizza i 207 simboli soft, li quantizza (amp 30, +/-127), toglie l'interleaving e
    /// decodifica con Fano (limite 10000 cicli per bit). ncount = 0 se decodificato, -1 altrimenti.
    /// </summary>
    public static string Extract4(ReadOnlySpan<float> sym0, out int ncount)
    {
        const float amp = 30.0f;
        const int limit = 10000, nbits = 72;
        float s = 0f;
        for (int j = 0; j < 207; j++) s += sym0[j];
        float ave0 = s / 207.0f;
        Span<float> sym = stackalloc float[207];
        for (int j = 0; j < 207; j++) sym[j] = sym0[j] - ave0;
        float sq = 0f;
        for (int j = 0; j < 207; j++) sq += sym[j] * sym[j];
        float rms0 = MathF.Sqrt(sq / 206.0f);
        Span<sbyte> symbol = stackalloc sbyte[207];
        for (int j = 0; j < 207; j++)
        {
            sym[j] = sym[j] / rms0;
            int n = NIntX86(amp * sym[j]);
            if (n < -127) n = -127;
            if (n > 127) n = 127;
            symbol[j] = (sbyte)n;
        }
        Span<sbyte> deint = stackalloc sbyte[206];
        Jt9Codec.Interleave9(symbol[1..], -1, deint);
        Span<byte> data1 = stackalloc byte[13];
        int ncycles = Jt9Codec.Fano232(deint, nbits + 31, limit, data1, out _, MetTab, NDelta);
        ncount = ncycles - 1 >= limit * (nbits + 31) ? -1 : 0;   // ierr: i >= maxcycles*nbits
        string decoded = new(' ', 22);
        if (ncount >= 0)
        {
            Span<int> w = stackalloc int[12];
            int bit = 0;
            for (int i = 0; i < 12; i++)
            {
                int n = 0;
                for (int j = 0; j < 6; j++, bit++) n = (n << 1) | ((data1[bit >> 3] >> (7 - (bit & 7))) & 1);
                w[i] = n;
            }
            decoded = F.Fix(Jt65Message.UnpackMsg(w), 22);
            if (decoded.StartsWith("000AAA", StringComparison.Ordinal))
            {
                decoded = new string(' ', 22);
                ncount = -1;
            }
        }
        return decoded;
    }

    /// <summary>nint di gfortran su x86-64 (NaN e fuori scala -> INT_MIN).</summary>
    internal static int NIntX86(float x)
    {
        if (float.IsNaN(x)) return int.MinValue;
        double r = Math.Round(x, MidpointRounding.AwayFromZero);
        return r >= 2147483648.0 || r < -2147483648.0 ? int.MinValue : (int)r;
    }
}
