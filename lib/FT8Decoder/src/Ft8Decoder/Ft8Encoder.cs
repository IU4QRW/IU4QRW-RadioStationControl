using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

namespace Ft8Decoder;

/// <summary>Un messaggio FT8 pronto da trasmettere.</summary>
/// <param name="Message">Testo richiesto.</param>
/// <param name="Sent">Testo effettivamente codificato (come "msgsent" di WSJT-X); se il messaggio
/// non e' codificabile vale "*** bad message ***".</param>
/// <param name="Bits">77 bit del messaggio.</param>
/// <param name="Tones">FT8: 79 toni (0..7), Costas 7x7 + 58 simboli dati. FT4: 103 toni (0..3), 4 Costas 4x4 + 87 simboli dati.
/// Q65: 85 toni (0 = sincronismo nei 22 simboli fissi, 1..64 = 63 simboli dati).
/// FST4/FST4W: 160 toni (0..3), 5 blocchi di sincronismo da 8 simboli.</param>
public sealed record Ft8TxMessage(string Message, string Sent, bool IsValid, int I3, int N3, byte[] Bits, int[] Tones)
{
    /// <summary>Modo del messaggio (determina toni, forma d'onda e tempi di trasmissione).</summary>
    public DigitalMode Mode { get; init; }

    /// <summary>Q65, FST4, FST4W: periodo T/R in secondi.</summary>
    public int TrPeriod { get; init; }

    /// <summary>Q65: sottomodo 0..4 = A..E (spaziatura dei toni 2^SubMode volte il baud).</summary>
    public int SubMode { get; init; }

    public override string ToString() => IsValid ? Sent : $"{Message} (non codificabile)";
}

/// <summary>
/// Codifica e sintesi FT8 per la trasmissione, come WSJT-X: genft8 (pack77, LDPC, mappa Gray,
/// Costas) e gen_ft8wave in modalita' reale (GFSK, BT = 2, rampe sul primo e sull'ultimo
/// simbolo). A 48000 Hz la forma d'onda coincide bit per bit con quella di WSJT-X 3.0.2.
/// </summary>
public sealed class Ft8Encoder
{
    /// <summary>Frequenza di campionamento usata da WSJT-X per trasmettere.</summary>
    public const int TxSampleRate = 48000;
    public const int SymbolCount = Ft8Tones.NN;   // 79
    /// <summary>Durata del segnale: 79 simboli da 0,16 s.</summary>
    public const double SignalSeconds = 79 * 0.16;

    private readonly MessagePacker77 _packer = new();
    private readonly object _lock = new();

    private readonly Q65Codec? _q65;
    private int _iwspr;

    /// <param name="mode">Modo dei messaggi.</param>
    /// <param name="trPeriod">Q65, FST4: periodo T/R in secondi (0 = 60); FST4W: 120..1800 s (0 = 120).</param>
    /// <param name="subMode">Q65: sottomodo 0..4 = A..E; JT65: 0..2 = A..C.</param>
    public Ft8Encoder(DigitalMode mode = DigitalMode.Ft8, int trPeriod = 0, int subMode = 0)
    {
        Mode = mode;
        if (mode == DigitalMode.Q65)
        {
            TrPeriod = (int)Ft8Period.PeriodSeconds(mode, trPeriod);
            if (subMode is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(subMode), "sottomodo Q65 0..4 (A..E)");
            SubMode = subMode;
            _q65 = new Q65Codec();
        }
        else if (mode is DigitalMode.Fst4 or DigitalMode.Fst4W)
        {
            TrPeriod = (int)Ft8Period.PeriodSeconds(mode, trPeriod);
            _iwspr = mode == DigitalMode.Fst4W ? 1 : 0;
        }
        else if (mode == DigitalMode.Wspr) TrPeriod = (int)Ft8Period.PeriodSeconds(mode, trPeriod);
        else if (mode == DigitalMode.Jt65)
        {
            TrPeriod = (int)Ft8Period.PeriodSeconds(mode, trPeriod);
            if (subMode is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(subMode), "sottomodo JT65 0..2 (A..C)");
            SubMode = subMode;
        }
        else if (mode is DigitalMode.Jt9 or DigitalMode.Msk144) TrPeriod = (int)Ft8Period.PeriodSeconds(mode, trPeriod);
        else if (mode == DigitalMode.Jt4)
        {
            TrPeriod = (int)Ft8Period.PeriodSeconds(mode, trPeriod);
            if (subMode is < 0 or > 6) throw new ArgumentOutOfRangeException(nameof(subMode), "sottomodo JT4 0..6 (A..G)");
            SubMode = subMode;
        }
    }

    /// <summary>Modo dei messaggi prodotti da <see cref="Encode"/>.</summary>
    public DigitalMode Mode { get; }

    /// <summary>Q65, FST4, FST4W: periodo T/R (s).</summary>
    public int TrPeriod { get; }

    /// <summary>Q65: sottomodo 0..4 = A..E; JT65: 0..2 = A..C.</summary>
    public int SubMode { get; }

    /// <summary>Il proprio nominativo (usato per i nominativi abbreviati e tra &lt;&gt;).</summary>
    public string MyCall { get { lock (_lock) return _packer.MyCall; } set { lock (_lock) _packer.MyCall = value; } }

    /// <summary>Il nominativo del corrispondente.</summary>
    public string DxCall { get { lock (_lock) return _packer.DxCall; } set { lock (_lock) _packer.DxCall = value; } }

    /// <summary>
    /// Codifica un messaggio (max 37 caratteri, maiuscole come in WSJT-X): genft8 in FT8, genft4 in
    /// FT4 (in FT4 <see cref="Ft8TxMessage.Bits"/> sono i 77 bit gia' rimescolati con rvec, come msgbits di genft4).
    /// </summary>
    public Ft8TxMessage Encode(string message)
    {
        var bits = new byte[77];
        string sent;
        int i3, n3;
        if (Mode == DigitalMode.Q65)
        {
            // genq65: 85 toni (0 = sincronismo, 1..64 = dati); i 77 bit dai 13 simboli d'informazione
            var qt = new int[Q65Tones.NN];
            Span<int> dgen = stackalloc int[13];
            bool okq;
            lock (_lock)
            {
                string m = message.ToUpperInvariant();
                bool tone = m.TrimStart().StartsWith('@');   // tono singolo di prova: non e' un messaggio
                i3 = -1; n3 = -1;
                sent = tone ? "*** bad message ***" : Q65Tones.GenQ65(_packer, _q65!, m, qt, out i3, out n3, dgen);
                okq = !tone && !_packer.LastPackUndefined && !Q65Tones.LastC77NotBinary;
            }
            for (int i = 0; i < 12; i++) for (int b = 0; b < 6; b++) bits[6 * i + b] = (byte)((dgen[i] >> (5 - b)) & 1);
            for (int b = 0; b < 5; b++) bits[72 + b] = (byte)(((dgen[12] / 2) >> (4 - b)) & 1);
            if (!okq) sent = "*** bad message ***";
            return new Ft8TxMessage(message, F.Trim(sent), okq, i3, n3, bits, qt) { Mode = Mode, TrPeriod = TrPeriod, SubMode = SubMode };
        }
        if (Mode is DigitalMode.Fst4 or DigitalMode.Fst4W)
        {
            // genfst4: FST4W (iwspr=1) 50 bit + CRC24, FST4 77 bit + CRC24; Bits = msgbits (101 o 74 bit)
            var mb = new byte[101];
            var ft = new int[160];
            int iw;
            lock (_lock)
            {
                iw = Mode == DigitalMode.Fst4W ? 1 : 0;
                sent = Fst4Tones.GenFst4(_packer, message.ToUpperInvariant(), false, mb, ft, ref iw);
            }
            bool okf = !sent.StartsWith("*** bad message ***", StringComparison.Ordinal) && !_packer.LastPackUndefined && !Fst4Tones.LastC77NotBinary &&
                       (Mode == DigitalMode.Fst4 || iw == 1);   // in FST4W genfst4 rimette iwspr=0 se il messaggio non e' WSPR
            int nb = Mode == DigitalMode.Fst4W ? 74 : 101;
            return new Ft8TxMessage(message, okf ? F.Trim(sent) : "*** bad message ***", okf, -1, -1, mb[..nb], ft) { Mode = Mode, TrPeriod = TrPeriod };
        }
        if (Mode == DigitalMode.Wspr)
        {
            // genwspr: 162 toni (0..3); Bits = i 50 bit del messaggio (pack50); il testo inviato e' il messaggio stesso
            string m = message.ToUpperInvariant().Trim();
            var wt = new int[162];
            var data0 = new byte[11];
            bool okw = m.Length <= 22 && WsprMessage.GenWspr(m, wt) && WsprMessage.WqEncode(F.Fix(m, 22), out _, data0);
            var wb = new byte[50];
            for (int i = 0; i < 50; i++) wb[i] = (byte)((data0[i >> 3] >> (7 - (i & 7))) & 1);
            return new Ft8TxMessage(message, okw ? string.Join(' ', m.Split(' ', StringSplitOptions.RemoveEmptyEntries)) : "*** bad message ***",
                okw, -1, -1, wb, wt) { Mode = Mode, TrPeriod = TrPeriod };
        }
        if (Mode == DigitalMode.Jt65)
        {
            // gen65: 126 toni (0 = sincronismo, 2..65 dati; messaggi brevi RO/RRR/73 a 0/20/30/40);
            // Bits = i 72 bit del messaggio (12 simboli da 6 bit di packmsg), vuoti per i messaggi brevi
            var jt = new int[126];
            Span<int> dgen = stackalloc int[12];
            Jt65Codec.Gen65(message.ToUpperInvariant(), jt, out string js, out int itype, dgen);
            byte[] jb = [];
            if (itype != 7)
            {
                jb = new byte[72];
                for (int i = 0; i < 12; i++) for (int b = 0; b < 6; b++) jb[6 * i + b] = (byte)((dgen[i] >> (5 - b)) & 1);
            }
            bool okj = message.Trim().Length > 0 && !message.TrimStart().StartsWith('@');
            return new Ft8TxMessage(message, okj ? js.TrimEnd() : "*** bad message ***", okj, itype, -1, jb, jt)
                { Mode = Mode, TrPeriod = TrPeriod, SubMode = SubMode };
        }
        if (Mode == DigitalMode.Jt9)
        {
            // gen9: 85 toni (0 = sincronismo, 1..8 dati); Bits = i 72 bit del messaggio (packmsg)
            var t9 = new int[85];
            Span<int> dgen = stackalloc int[12];
            Jt9Codec.Gen9(message.ToUpperInvariant(), t9, out string s9, out int itype, dgen);
            var b9 = new byte[72];
            for (int i = 0; i < 12; i++) for (int b = 0; b < 6; b++) b9[6 * i + b] = (byte)((dgen[i] >> (5 - b)) & 1);
            bool ok9 = message.Trim().Length > 0 && !message.TrimStart().StartsWith('@');
            return new Ft8TxMessage(message, ok9 ? s9.TrimEnd() : "*** bad message ***", ok9, itype, -1, b9, t9) { Mode = Mode, TrPeriod = TrPeriod };
        }
        if (Mode == DigitalMode.Jt4)
        {
            // gen4: 206 toni 0..3 (bit di dati*2 + sequenza npr; invertita con "OOO"); Bits = i 72 bit (packmsg)
            var t4 = new int[206];
            string m4 = message.ToUpperInvariant();
            bool ok4 = message.Trim().Length > 0 && !m4.TrimStart().StartsWith('@') && m4.Trim().Length <= 22;
            Jt4Codec.Gen4(m4, 0, t4, out string s4, out int it4);
            Span<int> dg = stackalloc int[12];
            Jt65Message.PackMsg(Jt65Message.FmtMsg(F.Fix(m4, 22)), dg, out _);
            var b4 = new byte[72];
            for (int i = 0; i < 12; i++) for (int b = 0; b < 6; b++) b4[6 * i + b] = (byte)((dg[i] >> (5 - b)) & 1);
            return new Ft8TxMessage(message, ok4 ? s4.TrimEnd() : "*** bad message ***", ok4, it4, -1, b4, t4)
                { Mode = Mode, TrPeriod = TrPeriod, SubMode = SubMode };
        }
        if (Mode == DigitalMode.Msk144)
        {
            // genmsk_128_90: 144 toni 0/1 (MSK144) o 40 (MSK40, messaggi brevi "<CALL1 CALL2> R+03": Tones[40] = -40)
            var mt = new int[144];
            string ms;
            int itype;
            lock (_lock) ms = Msk144Codec.Gen(_packer, message.ToUpperInvariant(), 0, mt, out itype);
            bool okm = itype >= 0 && !_packer.LastPackUndefined && message.Trim().Length > 0;
            return new Ft8TxMessage(message, okm ? F.Trim(ms) : "*** bad message ***", okm, itype, -1, [], mt) { Mode = Mode, TrPeriod = TrPeriod };
        }
        var tones = new int[Mode == DigitalMode.Ft4 ? Ft4Tones.NN : SymbolCount];
        lock (_lock)
            sent = Mode == DigitalMode.Ft4
                ? Ft4Tones.GenFt4(_packer, message.ToUpperInvariant(), bits, tones, out i3, out n3)
                : Ft8ListDecoder.GenFt8(_packer, message.ToUpperInvariant(), bits, tones, out i3, out n3, null);
        bool ok = !sent.StartsWith("*** bad message ***", StringComparison.Ordinal);
        return new Ft8TxMessage(message, F.Trim(sent), ok, i3, n3, bits, tones) { Mode = Mode };
    }

    /// <summary>
    /// Forma d'onda di trasmissione del modo dato. FT4: gen_ft4wave reale (GFSK BT = 1, 105 simboli
    /// con le rampe), uguale bit per bit a WSJT-X a 48000 Hz; la frequenza di campionamento deve
    /// dare un numero intero di campioni per simbolo (multipla di 125 Hz: 48000, 24000, 12000...).
    /// </summary>
    public static float[] Synthesize(DigitalMode mode, ReadOnlySpan<int> tones, float frequencyHz, int sampleRate = TxSampleRate)
    {
        if (mode is DigitalMode.Q65 or DigitalMode.Fst4 or DigitalMode.Fst4W or DigitalMode.Jt65 or DigitalMode.Jt9 or DigitalMode.Msk144 or DigitalMode.Jt4)
            throw new ArgumentException($"{mode}: usare Synthesize(messaggio, ...), SynthesizeQ65, SynthesizeFst4, SynthesizeJt65 o SynthesizeJt9", nameof(mode));
        if (mode == DigitalMode.Wspr) return SynthesizeWspr(tones, frequencyHz, sampleRate);
        if (mode == DigitalMode.Ft8) return Synthesize(tones, frequencyHz, sampleRate);
        if (tones.Length < Ft4Tones.NN) throw new ArgumentException("servono 103 toni", nameof(tones));
        if (sampleRate <= 0 || sampleRate % 125 != 0) throw new ArgumentException("frequenza di campionamento non multipla di 125 Hz", nameof(sampleRate));
        int nsps = sampleRate * 576 / 12000;   // 0,048 s
        int nwave = (Ft4Tones.NN + 2) * nsps;
        var wave = new float[nwave];
        Ft4Wave.GenerateReal(tones, Ft4Tones.NN, nsps, sampleRate, frequencyHz, wave, nwave);
        return wave;
    }

    /// <summary>Forma d'onda del messaggio nel suo modo (Q65 con periodo e sottomodo del messaggio).</summary>
    public static float[] Synthesize(Ft8TxMessage message, float frequencyHz, int sampleRate = TxSampleRate) =>
        message.Mode switch
        {
            DigitalMode.Q65 => SynthesizeQ65(message.Tones, message.TrPeriod, message.SubMode, frequencyHz, sampleRate),
            DigitalMode.Fst4 or DigitalMode.Fst4W => SynthesizeFst4(message.Mode, message.Tones, message.TrPeriod, frequencyHz, 1, sampleRate),
            DigitalMode.Wspr => SynthesizeWspr(message.Tones, frequencyHz, sampleRate),
            DigitalMode.Jt65 => SynthesizeJt65(message.Tones, message.SubMode, frequencyHz, sampleRate),
            DigitalMode.Jt9 => SynthesizeJt9(message.Tones, frequencyHz, sampleRate),
            DigitalMode.Msk144 => SynthesizeMsk144(message.Tones, message.TrPeriod, sampleRate),
            DigitalMode.Jt4 => SynthesizeJt4(message.Tones, message.SubMode, frequencyHz, sampleRate),
            _ => Synthesize(message.Mode, message.Tones, frequencyHz, sampleRate),
        };

    /// <summary>
    /// Forma d'onda WSPR come il Modulator di WSJT-X (in WSPR non c'e' un'onda precalcolata):
    /// FSK a fase continua in doppia precisione, 162 simboli da 8192/12000 s, toni a
    /// <paramref name="frequencyHz"/> - 1,5*12000/8192 + tono*12000/8192*<paramref name="toneSpacingFactor"/>
    /// (<paramref name="frequencyHz"/> e' il centro del segnale, la "Tx" di WSJT-X), con la chiusura
    /// esponenziale (0,98 a campione) negli ultimi 0,017 simboli. Riproduce riga per riga il
    /// Modulator (C++, non presente nella DLL di riferimento); i campioni a 16 bit esatti del
    /// Modulator (livello 0 dB) sono in <see cref="SynthesizeWsprPcm16"/>.
    /// La frequenza di campionamento deve essere multipla di 375 Hz (48000, 12000...).
    /// </summary>
    /// <param name="toneSpacingFactor">1, oppure 2 o 4 (le opzioni "x2/x4 Tone Spacing" di WSJT-X).</param>
    public static float[] SynthesizeWspr(ReadOnlySpan<int> tones, float frequencyHz, int sampleRate = TxSampleRate, int toneSpacingFactor = 1)
    {
        if (tones.Length < 162) throw new ArgumentException("servono 162 toni", nameof(tones));
        if (sampleRate <= 0 || sampleRate % 375 != 0) throw new ArgumentException("frequenza di campionamento non multipla di 375 Hz", nameof(sampleRate));
        if (toneSpacingFactor is not (1 or 2 or 4)) throw new ArgumentOutOfRangeException(nameof(toneSpacingFactor));
        var pcm = WsprModulator(tones, frequencyHz, sampleRate, toneSpacingFactor);
        var wave = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) wave[i] = (float)(pcm[i] / 32767.0);
        return wave;
    }

    // Modulator::readData di WSJT-X 3.0.2 per WSPR (nsps = 8192, frameRate 48000 -> 4*nsps campioni a simbolo),
    // generalizzato alla frequenza di campionamento: restituisce m_amp*qSin(m_phi) in doppia precisione.
    internal static double[] WsprModulator(ReadOnlySpan<int> tones, double txFrequencyHz, int sampleRate, int toneSpacingFactor) =>
        Modulator(tones, 162, 8192.0, txFrequencyHz - 1.5 * 12000 / 8192, 12000.0 / 8192.0 * toneSpacingFactor, sampleRate);

    /// <summary>
    /// Modulator::readData di WSJT-X 3.0.2 (modi senza onda precalcolata: WSPR, JT65, JT9, JT4):
    /// nsym simboli da nsps campioni a 12 kHz, tono k a frequency + k*spacing, m_amp*qSin(m_phi) in doppia
    /// precisione con la chiusura esponenziale degli ultimi 0,017 simboli.
    /// </summary>
    internal static double[] Modulator(ReadOnlySpan<int> tones, int nsym, double nsps, double frequency, double spacing, int sampleRate)
    {
        const double twoPi = 2.0 * 3.141592653589793238462;
        double framesPerSymbol = sampleRate == 48000 ? 4.0 * nsps : nsps * sampleRate / 12000.0;   // 4*nsps a 48 kHz
        uint i0 = (uint)((nsym - 0.017) * framesPerSymbol);
        uint i1 = (uint)(nsym * framesPerSymbol);
        var w = new double[i1];                                   // il campione i1 ha m_amp = 0
        double phi = 0, dphi = 0, amp = 32767.0;
        uint isym0 = uint.MaxValue;
        for (uint ic = 0; ic < i1; ic++)
        {
            uint isym = (uint)(ic / framesPerSymbol);
            if (isym != isym0)
            {
                double tf = frequency + tones[(int)isym] * spacing;
                dphi = twoPi * tf / sampleRate;
                isym0 = isym;
            }
            phi += dphi;
            if (phi > twoPi) phi -= twoPi;
            if (ic > i0) amp = 0.98 * amp;
            w[ic] = amp * Dsp.Crt.Sin(phi);
        }
        return w;
    }

    /// <summary>
    /// Forma d'onda JT65 come il Modulator di WSJT-X: FSK a fase continua, 126 simboli da 4096/11025 s,
    /// tono di sincronismo (0) a <paramref name="frequencyHz"/> (la "Tx" di WSJT-X), spaziatura
    /// 11025/4096 Hz per 1, 2, 4 nei sottomodi A, B, C. I campioni a 16 bit esatti del Modulator sono in
    /// <see cref="SynthesizeJt65Pcm16"/>. Va bene qualsiasi frequenza di campionamento (il Modulator usa gia'
    /// una durata di simbolo non intera: 4458,23 campioni a 12 kHz); a 48000 Hz coincide con WSJT-X.
    /// </summary>
    public static float[] SynthesizeJt65(ReadOnlySpan<int> tones, int subMode, float frequencyHz, int sampleRate = TxSampleRate)
    {
        var pcm = Jt65Modulator(tones, subMode, frequencyHz, sampleRate);
        var wave = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) wave[i] = (float)(pcm[i] / 32767.0);
        return wave;
    }

    /// <summary>Campioni a 16 bit del Modulator di WSJT-X per JT65 (qRound(m_amp*sin), livello 0 dB).</summary>
    public static short[] SynthesizeJt65Pcm16(ReadOnlySpan<int> tones, int subMode, float frequencyHz, int sampleRate = TxSampleRate)
    {
        var w = Jt65Modulator(tones, subMode, frequencyHz, sampleRate);
        var pcm = new short[w.Length];
        for (int i = 0; i < w.Length; i++) pcm[i] = QRound(w[i]);
        return pcm;
    }

    private static double[] Jt65Modulator(ReadOnlySpan<int> tones, int subMode, double frequencyHz, int sampleRate)
    {
        if (tones.Length < 126) throw new ArgumentException("servono 126 toni", nameof(tones));
        if (subMode is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(subMode));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        // MainWindow: sendMessage(m_mode, 126, 4096.0*12000.0/11025.0, TxFreq, toneSpacing = 11025/4096 * 2^nSubMode)
        return Modulator(tones, 126, 4096.0 * 12000.0 / 11025.0, frequencyHz, (1 << subMode) * (11025.0 / 4096.0), sampleRate);
    }

    /// <summary>
    /// Forma d'onda JT9A come il Modulator di WSJT-X: FSK a fase continua, 85 simboli da 6912/12000 s,
    /// tono di sincronismo (0) a <paramref name="frequencyHz"/> (la "Tx" di WSJT-X), spaziatura 12000/6912 Hz.
    /// I campioni a 16 bit esatti del Modulator sono in <see cref="SynthesizeJt9Pcm16"/>.
    /// </summary>
    public static float[] SynthesizeJt9(ReadOnlySpan<int> tones, float frequencyHz, int sampleRate = TxSampleRate)
    {
        var pcm = Jt9Modulator(tones, frequencyHz, sampleRate);
        var wave = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) wave[i] = (float)(pcm[i] / 32767.0);
        return wave;
    }

    /// <summary>Campioni a 16 bit del Modulator di WSJT-X per JT9 (qRound(m_amp*sin), livello 0 dB).</summary>
    public static short[] SynthesizeJt9Pcm16(ReadOnlySpan<int> tones, float frequencyHz, int sampleRate = TxSampleRate)
    {
        var w = Jt9Modulator(tones, frequencyHz, sampleRate);
        var pcm = new short[w.Length];
        for (int i = 0; i < w.Length; i++) pcm[i] = QRound(w[i]);
        return pcm;
    }

    private static double[] Jt9Modulator(ReadOnlySpan<int> tones, double frequencyHz, int sampleRate)
    {
        if (tones.Length < 85) throw new ArgumentException("servono 85 toni", nameof(tones));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        // MainWindow: sendMessage(m_mode, 85, m_nsps = 6912, TxFreq, m_toneSpacing = 12000/6912)
        return Modulator(tones, 85, 6912.0, frequencyHz, 12000.0 / 6912.0, sampleRate);
    }

    /// <summary>
    /// Forma d'onda MSK144/MSK40 come il Modulator di WSJT-X in modo "fast" (m_nsps = 6): il frame (144 o 40
    /// simboli da 1/2000 s, toni 1000 e 2000 Hz: la frequenza TX non conta) si ripete dall'inizio del periodo
    /// fino a 0,5 s prima della fine, con la chiusura esponenziale degli ultimi 816 campioni a 48 kHz.
    /// Va trasmessa dall'inizio del periodo (nessun ritardo). I campioni a 16 bit esatti sono in
    /// <see cref="SynthesizeMsk144Pcm16"/>; a 48000 Hz coincide con WSJT-X.
    /// </summary>
    public static float[] SynthesizeMsk144(ReadOnlySpan<int> tones, int trPeriod = 15, int sampleRate = TxSampleRate)
    {
        var pcm = Msk144Modulator(tones, trPeriod, sampleRate);
        var wave = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) wave[i] = (float)(pcm[i] / 32767.0);
        return wave;
    }

    /// <summary>Campioni a 16 bit del Modulator di WSJT-X per MSK144 (qRound(m_amp*sin), livello 0 dB).</summary>
    public static short[] SynthesizeMsk144Pcm16(ReadOnlySpan<int> tones, int trPeriod = 15, int sampleRate = TxSampleRate)
    {
        var w = Msk144Modulator(tones, trPeriod, sampleRate);
        var pcm = new short[w.Length];
        for (int i = 0; i < w.Length; i++) pcm[i] = QRound(w[i]);
        return pcm;
    }

    /// <summary>Simboli trasmessi in un frame MSK: 40 se Tones[40] &lt; 0 (MSK40), altrimenti 144.</summary>
    public static int Msk144FrameSymbols(ReadOnlySpan<int> tones) => tones.Length > 40 && tones[40] < 0 ? 40 : 144;

    private static double[] Msk144Modulator(ReadOnlySpan<int> tones, int trPeriod, int sampleRate)
    {
        if (tones.Length < 144) throw new ArgumentException("servono 144 toni", nameof(tones));
        if (sampleRate <= 0 || sampleRate % 2000 != 0) throw new ArgumentException("frequenza di campionamento non multipla di 2000 Hz", nameof(sampleRate));
        int tr = (int)Ft8Period.PeriodSeconds(DigitalMode.Msk144, trPeriod);
        // MainWindow: m_nsps = 6, toneSpacing = 6000/6 = 1000, nsym = 144 (40 se itone(41) < 0); readData forza 1000 Hz
        const double twoPi = 2.0 * 3.141592653589793238462;
        int nsym = Msk144FrameSymbols(tones);
        long sps = 6L * sampleRate / 12000;                   // 24 a 48 kHz
        long i1 = (long)trPeriod_(tr, sampleRate);
        long i0 = i1 - 816L * sampleRate / 48000;
        var w = new double[i1 + 1];                           // m_ic = 0 .. i1
        double phi = 0, dphi = 0, amp = 32767.0;
        long isym0 = -1;
        for (long ic = 0; ic <= i1; ic++)
        {
            long isym = ic / sps % nsym;
            if (isym != isym0)
            {
                dphi = twoPi * (1000.0 + tones[(int)isym] * 1000.0) / sampleRate;
                isym0 = isym;
            }
            phi += dphi;
            if (phi > twoPi) phi -= twoPi;
            if (ic > i0) amp = 0.98 * amp;
            w[ic] = amp * Dsp.Crt.Sin(phi);
        }
        return w;

        static double trPeriod_(int tr, int sr) => tr * (double)sr - sr / 2.0;   // i1 = TRperiod*48000 - 24000
    }

    /// <summary>
    /// Forma d'onda JT4 come il Modulator di WSJT-X: FSK a fase continua, 206 simboli da 2520/11025 s, tono 0 a
    /// <paramref name="frequencyHz"/> (la "Tx" di WSJT-X), spaziatura 4,375 Hz x 1, 2, 4, 9, 18, 36, 72 nei sottomodi
    /// A..G. I campioni a 16 bit esatti del Modulator sono in <see cref="SynthesizeJt4Pcm16"/>.
    /// </summary>
    public static float[] SynthesizeJt4(ReadOnlySpan<int> tones, int subMode, float frequencyHz, int sampleRate = TxSampleRate)
    {
        var pcm = Jt4Modulator(tones, subMode, frequencyHz, sampleRate);
        var wave = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) wave[i] = (float)(pcm[i] / 32767.0);
        return wave;
    }

    /// <summary>Campioni a 16 bit del Modulator di WSJT-X per JT4 (qRound(m_amp*sin), livello 0 dB).</summary>
    public static short[] SynthesizeJt4Pcm16(ReadOnlySpan<int> tones, int subMode, float frequencyHz, int sampleRate = TxSampleRate)
    {
        var w = Jt4Modulator(tones, subMode, frequencyHz, sampleRate);
        var pcm = new short[w.Length];
        for (int i = 0; i < w.Length; i++) pcm[i] = QRound(w[i]);
        return pcm;
    }

    private static double[] Jt4Modulator(ReadOnlySpan<int> tones, int subMode, double frequencyHz, int sampleRate)
    {
        if (tones.Length < 206) throw new ArgumentException("servono 206 toni", nameof(tones));
        if (subMode is < 0 or > 6) throw new ArgumentOutOfRangeException(nameof(subMode));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        // MainWindow: sendMessage(m_mode, NUM_JT4_SYMBOLS = 206, 2520*12000/11025, TxFreq, toneSpacing = 4.375*nch)
        return Modulator(tones, 206, 2520.0 * 12000.0 / 11025.0, frequencyHz, Jt4Codec.ToneSpacing(subMode), sampleRate);
    }

    /// <summary>Campioni a 16 bit del Modulator di WSJT-X per WSPR (qRound(m_amp*sin), livello 0 dB).</summary>
    public static short[] SynthesizeWsprPcm16(ReadOnlySpan<int> tones, float frequencyHz, int sampleRate = TxSampleRate, int toneSpacingFactor = 1)
    {
        var w = WsprModulator(tones, frequencyHz, sampleRate, toneSpacingFactor);
        var pcm = new short[w.Length];
        for (int i = 0; i < w.Length; i++) pcm[i] = QRound(w[i]);
        return pcm;
    }

    // qRound(double) di Qt 5: d >= 0 ? int(d + 0.5) : int(d - double(int(d - 1)) + 0.5) + int(d - 1)
    private static short QRound(double d) =>
        (short)(d >= 0.0 ? (int)(d + 0.5) : (int)(d - (double)(int)(d - 1) + 0.5) + (int)(d - 1));

    /// <summary>
    /// Forma d'onda FST4/FST4W (gen_fst4wave di WSJT-X): GFSK BT = 2, 160 simboli, rampe di nsps/4
    /// campioni, tono 0 a <paramref name="frequencyHz"/> (come la frequenza TX di WSJT-X), spaziatura
    /// hmod*baud. A 48000 Hz coincide bit per bit con WSJT-X 3.0.2.
    /// </summary>
    public static float[] SynthesizeFst4(DigitalMode mode, ReadOnlySpan<int> tones, int trPeriod, float frequencyHz, int hmod = 1, int sampleRate = TxSampleRate)
    {
        if (tones.Length < 160) throw new ArgumentException("servono 160 toni", nameof(tones));
        if (hmod is not (1 or 2 or 4 or 8)) throw new ArgumentOutOfRangeException(nameof(hmod));
        int trp = (int)Ft8Period.PeriodSeconds(mode, trPeriod);
        int nsps12 = Fst4DecodeOptions.NspsOf(trp);
        if (sampleRate <= 0 || (long)nsps12 * sampleRate % 12000 != 0)
            throw new ArgumentException("frequenza di campionamento non compatibile con la durata del simbolo FST4", nameof(sampleRate));
        int nsps = (int)((long)nsps12 * sampleRate / 12000);
        int nwave = (160 + 2) * nsps;
        var wave = new float[nwave];
        float f0 = frequencyHz + 1.5f * hmod * sampleRate / nsps;
        Fst4Wave.Generate(tones[..160], nsps, nwave, sampleRate, hmod, f0, default, wave);
        return wave[..(160 * nsps)];   // oltre la rampa finale sono tutti zeri
    }

    /// <summary>
    /// Forma d'onda Q65 (genwave di WSJT-X): FSK a fase continua, 85 simboli, il tono 0 (sincronismo)
    /// a <paramref name="frequencyHz"/>, spaziatura 2^subMode * 12000/nsps Hz. A 48000 Hz coincide
    /// bit per bit con genwave di WSJT-X 3.0.2.
    /// </summary>
    public static float[] SynthesizeQ65(ReadOnlySpan<int> tones, int trPeriod, int subMode, float frequencyHz, int sampleRate = TxSampleRate)
    {
        if (tones.Length < Q65Tones.NN) throw new ArgumentException("servono 85 toni", nameof(tones));
        int trp = (int)Ft8Period.PeriodSeconds(DigitalMode.Q65, trPeriod);
        int nsps12 = Q65DecodeOptions.NspsOf(trp);
        if (sampleRate <= 0 || (long)nsps12 * sampleRate % 12000 != 0)
            throw new ArgumentException("frequenza di campionamento non compatibile con la durata del simbolo Q65", nameof(sampleRate));
        int nsps = (int)((long)nsps12 * sampleRate / 12000);
        double spacing = (1 << subMode) * 12000.0 / nsps12;
        var wave = new float[Q65Tones.NN * nsps];
        FskWave.Generate(tones[..Q65Tones.NN], Q65Tones.NN, nsps, sampleRate, spacing, frequencyHz, wave);
        return wave;
    }

    /// <summary>
    /// Forma d'onda reale (ampiezza 1) di <see cref="SignalSeconds"/> secondi con il tono 0 a
    /// <paramref name="frequencyHz"/>. La frequenza di campionamento deve dare un numero intero
    /// di campioni per simbolo (multipla di 25 Hz: 48000, 44100, 12000...).
    /// </summary>
    public static float[] Synthesize(ReadOnlySpan<int> tones, float frequencyHz, int sampleRate = TxSampleRate)
    {
        if (tones.Length < SymbolCount) throw new ArgumentException("servono 79 toni", nameof(tones));
        if (sampleRate <= 0 || sampleRate % 25 != 0) throw new ArgumentException("frequenza di campionamento non multipla di 25 Hz", nameof(sampleRate));
        int nsps = sampleRate / 25 * 4;   // 0,16 s
        int nwave = SymbolCount * nsps;
        var wave = new float[nwave];
        Ft8Wave.GenerateReal(tones, SymbolCount, nsps, 2.0f, sampleRate, frequencyHz, wave, nwave);
        return wave;
    }

    /// <summary>Converte in campioni a 16 bit con l'ampiezza <paramref name="level"/> (0..1) del fondo scala.</summary>
    public static short[] ToPcm16(ReadOnlySpan<float> wave, double level)
    {
        level = Math.Clamp(level, 0, 1);
        var pcm = new short[wave.Length];
        for (int i = 0; i < wave.Length; i++) pcm[i] = (short)Math.Round(32767.0 * level * wave[i]);
        return pcm;
    }
}
