using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ft8Decoder.Codec;

/// <summary>Risultato di <see cref="Ldpc174_91Decoder.Decode"/>.</summary>
/// <param name="Type">1 = BP, 2 = OSD, 0 = fallito.</param>
/// <param name="HardErrors">Errori hard rispetto agli LLR; -1 se fallito.</param>
/// <param name="Dmin">Distanza pesata dagli LLR del canale (valida solo se riuscito).</param>
public readonly record struct LdpcResult(int Type, int HardErrors, float Dmin)
{
    public bool Success => HardErrors >= 0 && Type > 0;
}

/// <summary>
/// Decoder ibrido BP + OSD per LDPC(174,91), equivalente bit per bit a
/// lib/ft8/decode174_91.f90 e osd174_91.f90 (WSJT-X 3.0.2).
/// <para>
/// Ottimizzazioni che non cambiano il risultato:
/// BP con array piatti e tabelle di indici precalcolate;
/// OSD con la generatrice come bitset (eliminazione di Gauss per colonne a 128 bit,
/// codifica per linearita' encode(m0^mi) = c0 ^ encode(mi)) e somme in virgola mobile
/// fatte solo sui termini non nulli, nello stesso ordine crescente del Fortran
/// (aggiungere 0 non cambia una somma di valori non negativi).
/// </para>
/// Le istanze non sono thread-safe (buffer interni): usarne una per thread.
/// </summary>
public sealed class Ldpc174_91Decoder
{
    private const int N = Ldpc174_91.N, M = Ldpc174_91.M;
    private const int MaxIterations = 30;

    // ================================================================ tabelle BP
    // Indici 0-based. Nm: bit della check j, slot t -> NmIdx[j*7+t]. Mn: check del bit j, slot i -> MnIdx[j*3+i].
    private static readonly int[] Nrw = new int[M];
    private static readonly int[] NmIdx = new int[M * 7];
    private static readonly int[] MnIdx = new int[N * 3];
    // Prodotto check->bit: per (bit j, slot i) gli indici in tanhtoc (ichk*7+t) con Nm(t,ichk) != j, t crescente.
    private static readonly int[] ProdIdx = new int[N * 3 * 7];
    private static readonly int[] ProdCnt = new int[N * 3];

    static Ldpc174_91Decoder()
    {
        for (int j = 0; j < M; j++)
        {
            Nrw[j] = Ldpc174_91.NrwOf(j + 1);
            for (int t = 0; t < 7; t++) NmIdx[j * 7 + t] = t < Nrw[j] ? Ldpc174_91.Nm(t + 1, j + 1) - 1 : 0;
        }
        for (int j = 0; j < N; j++)
            for (int i = 0; i < 3; i++)
            {
                int ichk = Ldpc174_91.Mn(i + 1, j + 1) - 1;
                MnIdx[j * 3 + i] = ichk;
                int c = 0;
                for (int t = 0; t < Nrw[ichk]; t++)
                    if (NmIdx[ichk * 7 + t] != j) ProdIdx[(j * 3 + i) * 7 + c++] = ichk * 7 + t;
                ProdCnt[j * 3 + i] = c;
            }
    }

    // ================================================================ buffer BP
    private readonly float[] _toc = new float[M * 7], _tanhtoc = new float[M * 7], _tov = new float[N * 3];
    private readonly float[] _zn = new float[N], _zsum = new float[N];
    private readonly float[][] _zsave = [new float[N], new float[N], new float[N], new float[N]];
    private readonly byte[] _cw = new byte[N];

    /// <summary>Decodifica 174 LLR.</summary>
    /// <param name="llr">LLR del canale (positivo = bit 1), 174 elementi.</param>
    /// <param name="keff">Bit usati per il rilevamento errori in OSD (77..91; FT8 usa 91).</param>
    /// <param name="maxosd">&lt;0 solo BP; 0 OSD sugli LLR del canale; 1..3 OSD sulle uscite BP salvate.</param>
    /// <param name="norder">Profondita' OSD (0..6).</param>
    /// <param name="apmask">1 = bit noto a priori (174 elementi).</param>
    /// <param name="message91">Uscita: 91 bit (77 messaggio + CRC14).</param>
    /// <param name="codeword">Uscita: 174 bit.</param>
    public LdpcResult Decode(ReadOnlySpan<float> llr, int keff, int maxosd, int norder,
        ReadOnlySpan<byte> apmask, Span<byte> message91, Span<byte> codeword)
    {
        if (llr.Length < N || apmask.Length < N || codeword.Length < N || message91.Length < 91)
            throw new ArgumentException("llr/apmask/codeword: 174 elementi, message91: 91");
        llr = llr[..N]; apmask = apmask[..N];

        int nosd;
        if (maxosd > 3) maxosd = 3;
        if (maxosd == 0) { nosd = 1; llr.CopyTo(_zsave[1]); }
        else if (maxosd > 0) nosd = maxosd;
        else nosd = 0;

        var toc = _toc; var tanhtoc = _tanhtoc; var tov = _tov; var zn = _zn; var zsum = _zsum; var cw = _cw;
        Array.Clear(toc); Array.Clear(tov); Array.Clear(tanhtoc); Array.Clear(zsum);
        for (int j = 0; j < M; j++)
            for (int i = 0; i < Nrw[j]; i++) toc[j * 7 + i] = llr[NmIdx[j * 7 + i]];

        int ncnt = 0, nclast = 0;
        Span<byte> m96 = stackalloc byte[96];

        for (int iter = 0; iter <= MaxIterations; iter++)
        {
            for (int i = 0; i < N; i++)
            {
                if (apmask[i] != 1)
                {
                    float s = 0f;
                    s += tov[i * 3]; s += tov[i * 3 + 1]; s += tov[i * 3 + 2];
                    zn[i] = llr[i] + s;
                }
                else zn[i] = llr[i];
            }
            for (int i = 0; i < N; i++) zsum[i] += zn[i];
            if (iter > 0 && iter <= maxosd) zsum.CopyTo(_zsave[iter], 0);

            for (int i = 0; i < N; i++) cw[i] = (byte)(zn[i] > 0f ? 1 : 0);
            int ncheck = 0;
            for (int j = 0; j < M; j++)
            {
                int synd = 0, b = j * 7;
                for (int t = 0; t < Nrw[j]; t++) synd += cw[NmIdx[b + t]];
                ncheck += synd & 1;
            }
            if (ncheck == 0)
            {
                m96.Clear();
                cw.AsSpan(0, 77).CopyTo(m96);
                cw.AsSpan(77, 14).CopyTo(m96[82..]);   // m96(83:96)=cw(78:91)
                if (Crc14.GetCrc14(m96) == 0)
                {
                    int nharderror = 0;
                    for (int i = 0; i < N; i++) if ((2 * cw[i] - 1) * llr[i] < 0f) nharderror++;
                    cw.AsSpan().CopyTo(codeword);
                    codeword[..91].CopyTo(message91);
                    return new LdpcResult(1, nharderror, Dmin(llr, codeword));
                }
            }

            if (iter > 0)
            {
                if (ncheck - nclast < 0) ncnt = 0; else ncnt++;
                if (ncnt >= 5 && iter >= 10 && ncheck > 15) break;
            }
            nclast = ncheck;

            // bit -> check
            for (int j = 0; j < M; j++)
                for (int i = 0; i < Nrw[j]; i++)
                {
                    int ibj = NmIdx[j * 7 + i];
                    float t = zn[ibj];
                    for (int kk = 0; kk < 3; kk++)
                        if (MnIdx[ibj * 3 + kk] == j) t -= tov[ibj * 3 + kk];
                    toc[j * 7 + i] = t;
                }

            // check -> bit
            for (int j = 0; j < M; j++)
                for (int t = 0; t < Nrw[j]; t++) tanhtoc[j * 7 + t] = MathF.Tanh(-toc[j * 7 + t] / 2f);

            for (int e = 0; e < N * 3; e++)
            {
                float tmn = 1f;
                int b = e * 7, n = ProdCnt[e];
                for (int q = 0; q < n; q++) tmn *= tanhtoc[ProdIdx[b + q]];
                tov[e] = 2f * Platanh(-tmn);
            }
        }

        for (int i = 1; i <= nosd; i++)
        {
            int nh = Osd174_91(_zsave[i], keff, apmask, norder, message91, codeword, out _);
            if (nh > 0) return new LdpcResult(2, nh, Dmin(llr, codeword));
        }
        return new LdpcResult(0, -1, 0f);
    }

    private static float Dmin(ReadOnlySpan<float> llr, ReadOnlySpan<byte> cw)
    {
        float dmin = 0f;
        for (int i = 0; i < N; i++)
        {
            int hdec = llr[i] >= 0f ? 1 : 0;
            dmin += (hdec ^ cw[i]) * MathF.Abs(llr[i]);
        }
        return dmin;
    }

    /// <summary>Approssimazione lineare a tratti di atanh (lib/platanh.f90).</summary>
    internal static float Platanh(float x)
    {
        int isign = 1;
        float z = x;
        if (x < 0) { isign = -1; z = MathF.Abs(x); }
        if (z <= 0.664f) return x / 0.83f;
        if (z <= 0.9217f) return isign * (z - 0.4064f) / 0.322f;
        if (z <= 0.9951f) return isign * (z - 0.8378f) / 0.0524f;
        if (z <= 0.9998f) return isign * (z - 0.9914f) / 0.0012f;
        return isign * 7.0f;
    }

    // ======================================================================= OSD

    /// <summary>Insieme di posizioni 1..174 (bit p-1).</summary>
    private struct B174
    {
        public ulong A, B, C;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B174 operator ^(in B174 x, in B174 y) => new() { A = x.A ^ y.A, B = x.B ^ y.B, C = x.C ^ y.C };
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B174 operator &(in B174 x, in B174 y) => new() { A = x.A & y.A, B = x.B & y.B, C = x.C & y.C };
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B174 operator |(in B174 x, in B174 y) => new() { A = x.A | y.A, B = x.B | y.B, C = x.C | y.C };

        public readonly bool IsZero => (A | B | C) == 0;
        public readonly int PopCount => BitOperations.PopCount(A) + BitOperations.PopCount(B) + BitOperations.PopCount(C);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly int Get(int p)
        {
            int q = p - 1;
            ulong w = q < 64 ? A : q < 128 ? B : C;
            return (int)((w >> (q & 63)) & 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(int p)
        {
            int q = p - 1;
            ulong bit = 1UL << (q & 63);
            if (q < 64) A |= bit; else if (q < 128) B |= bit; else C |= bit;
        }

        public static B174 Bit(int p) { var b = default(B174); b.Set(p); return b; }

        /// <summary>Posizioni lo..hi incluse.</summary>
        public static B174 Range(int lo, int hi)
        {
            var b = default(B174);
            for (int p = lo; p <= hi; p++) b.Set(p);
            return b;
        }

        /// <summary>Somma di w[p] sulle posizioni presenti, in ordine crescente (w 1-based).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly float Sum(float[] w)
        {
            float s = 0f;
            for (ulong x = A; x != 0; x &= x - 1) s += w[BitOperations.TrailingZeroCount(x) + 1];
            for (ulong x = B; x != 0; x &= x - 1) s += w[BitOperations.TrailingZeroCount(x) + 65];
            for (ulong x = C; x != 0; x &= x - 1) s += w[BitOperations.TrailingZeroCount(x) + 129];
            return s;
        }
    }

    private static readonly ConcurrentDictionary<int, UInt128[]> GenColsByK = new();

    /// <summary>
    /// Colonne della matrice generatrice gen(k,N) del codice con CRC parziale:
    /// cols[c] ha il bit r-1 se gen(r,c)=1 (r = 1..k, c = 1..N).
    /// </summary>
    private static UInt128[] GetGenCols(int k) => GenColsByK.GetOrAdd(k, static k =>
    {
        var cols = new UInt128[N + 1];
        Span<byte> message91 = stackalloc byte[91];
        Span<byte> m96 = stackalloc byte[96];
        Span<byte> cw = stackalloc byte[N];
        for (int i = 1; i <= k; i++)
        {
            message91.Clear();
            message91[i - 1] = 1;
            if (i <= 77)
            {
                m96.Clear();
                message91.CopyTo(m96);
                int ncrc14 = Crc14.GetCrc14(m96);
                for (int b = 0; b < 14; b++) message91[77 + b] = (byte)((ncrc14 >> (13 - b)) & 1);
                for (int b = 78; b <= k; b++) message91[b - 1] = 0;
            }
            Ldpc174_91.EncodeNoCrc(message91, cw);
            for (int c = 1; c <= N; c++) if (cw[c - 1] != 0) cols[c] |= UInt128.One << (i - 1);
        }
        return cols;
    });

    // buffer OSD (1-based)
    private readonly UInt128[] _cols = new UInt128[N + 1];
    private readonly B174[] _rows = new B174[92];
    private readonly int[] _indices = new int[N + 1], _indx = new int[N + 1], _rowPat = new int[92];
    private readonly byte[] _hdec = new byte[N + 1], _apmaskr = new byte[N + 1], _misub = new byte[92], _btmp = new byte[N + 1];
    private readonly float[] _rx = new float[N + 1], _absrx = new float[N + 1], _ftmp = new float[N + 1];
    // boxit/fetchit (common /boxes/)
    private readonly int[] _bIdx1 = new int[5001], _bIdx2 = new int[5001], _np = new int[5001];
    private int[] _fp = [];
    private int _lastpat, _inext;

    /// <summary>
    /// Ordered Statistics Decoder (osd174_91). Restituisce nhardmin (negativo se il CRC
    /// non torna). <paramref name="llr"/> 174 elementi.
    /// </summary>
    public int Osd174_91(ReadOnlySpan<float> llr, int k, ReadOnlySpan<byte> apmask, int ndeep,
        Span<byte> message91, Span<byte> cwOut, out float dmin)
    {
        if (k < 1 || k > 91) throw new ArgumentOutOfRangeException(nameof(k));
        var genCols = GetGenCols(k);
        var cols = _cols; var rows = _rows;
        var hdec = _hdec; var absrx = _absrx; var rx = _rx; var apmaskr = _apmaskr; var indices = _indices;

        for (int i = 1; i <= N; i++)
        {
            rx[i] = llr[i - 1];
            apmaskr[i] = apmask[i - 1];
            hdec[i] = (byte)(rx[i] >= 0f ? 1 : 0);
            absrx[i] = MathF.Abs(rx[i]);
        }
        Indexx(absrx, N, _indx);

        for (int i = 1; i <= N; i++)
        {
            int src = _indx[N + 1 - i];
            cols[i] = genCols[src];
            indices[i] = src;
        }

        // Eliminazione di Gauss sulle colonne piu' affidabili, per colonne:
        // "riga ii ^= riga id per ogni ii != id con genmrb(ii,id)=1" equivale a
        // "cols[c] ^= S per ogni colonna c con il bit id", S = righe con il bit in cols[id] escluso id.
        for (int id = 1; id <= k; id++)
        {
            UInt128 bid = UInt128.One << (id - 1);
            for (int icol = id; icol <= k + 20; icol++)
            {
                if ((cols[icol] & bid) == UInt128.Zero) continue;
                if (icol != id)
                {
                    (cols[id], cols[icol]) = (cols[icol], cols[id]);
                    (indices[id], indices[icol]) = (indices[icol], indices[id]);
                }
                UInt128 others = cols[id] & ~bid;
                if (others != UInt128.Zero)
                    for (int c = 1; c <= N; c++)
                        if ((cols[c] & bid) != UInt128.Zero) cols[c] ^= others;
                break;
            }
        }

        // Righe g2(:,r) come insiemi di posizioni 1..N
        for (int r = 1; r <= k; r++) rows[r] = default;
        for (int c = 1; c <= N; c++)
            for (UInt128 x = cols[c]; x != UInt128.Zero; x &= x - UInt128.One)
                rows[(int)UInt128.TrailingZeroCount(x) + 1].Set(c);

        // Permutazione: hdec=hdec(indices) ecc.
        Permute(hdec, indices, _btmp); Permute(absrx, indices, _ftmp); Permute(rx, indices, _ftmp); Permute(apmaskr, indices, _btmp);

        B174 hdecB = default, apB = default, c0 = default;
        for (int i = 1; i <= N; i++) if (hdec[i] == 1) hdecB.Set(i);
        for (int i = 1; i <= k; i++)
        {
            if ((apmaskr[i] & 1) == 1) apB.Set(i);
            if (hdec[i] == 1) c0 ^= rows[i];            // c0 = encode(m0), m0 = hdec(1:k)
        }

        B174 nxor = c0 ^ hdecB;
        int nhardmin = nxor.PopCount;
        dmin = nxor.Sum(absrx);
        B174 cw = c0;

        if (ndeep != 0)
        {
            if (ndeep > 6) ndeep = 6;
            int nord, npre1, npre2, nt, ntheta, ntau = 0;
            switch (ndeep)
            {
                case 1: nord = 1; npre1 = 0; npre2 = 0; nt = 40; ntheta = 12; break;
                case 2: nord = 1; npre1 = 1; npre2 = 0; nt = 40; ntheta = 10; break;
                case 3: nord = 1; npre1 = 1; npre2 = 1; nt = 40; ntheta = 12; ntau = 14; break;
                case 4: nord = 2; npre1 = 1; npre2 = 1; nt = 40; ntheta = 12; ntau = 17; break;
                case 5: nord = 3; npre1 = 1; npre2 = 1; nt = 40; ntheta = 12; ntau = 15; break;
                default: nord = 4; npre1 = 1; npre2 = 1; nt = 95; ntheta = 12; ntau = 15; break;
            }

            int nk = N - k;
            B174 parity = B174.Range(k + 1, N);
            B174 ntMask = B174.Range(k + 1, k + Math.Min(nt, nk));
            var misub = _misub;

            for (int iorder = 1; iorder <= nord; iorder++)
            {
                for (int i = 1; i <= k - iorder; i++) misub[i] = 0;
                for (int i = k - iorder + 1; i <= k; i++) misub[i] = 1;
                int iflag = k - iorder + 1;
                while (iflag >= 0)
                {
                    int iend = (iorder == nord && npre1 == 0) ? iflag : 1;
                    B174 msB = default, encMs = default;
                    for (int i = 1; i <= k; i++) if (misub[i] == 1) { msB.Set(i); encMs ^= rows[i]; }
                    // Con n1 = iflag mi = misub; per n1 < iflag mi = misub + n1. Se misub tocca
                    // un bit AP, tutti i mi del pattern sono mascherati.
                    if ((msB & apB).IsZero)
                    {
                        B174 ceS = c0 ^ encMs;                       // encode(m0 ^ misub)
                        B174 e2sub = (ceS ^ hdecB) & parity;
                        float d1 = msB.Sum(absrx);                   // (me ^ hdec)(1:k) = mi
                        int nd1 = (e2sub & ntMask).PopCount + 1;
                        if (nd1 <= ntheta)
                        {
                            float dd = d1 + e2sub.Sum(absrx);
                            if (dd < dmin) { dmin = dd; cw = ceS; nhardmin = (ceS ^ hdecB).PopCount; }
                        }
                        for (int n1 = iflag - 1; n1 >= iend; n1--)
                        {
                            if ((apmaskr[n1] & 1) == 1) continue;
                            ref readonly B174 g = ref rows[n1];
                            B174 e2 = e2sub ^ (g & parity);
                            if ((e2 & ntMask).PopCount + 2 > ntheta) continue;
                            B174 ce = ceS ^ g;
                            float dd = d1 + (ce.Get(n1) ^ hdec[n1]) * absrx[n1] + e2.Sum(absrx);
                            if (dd < dmin) { dmin = dd; cw = ce; nhardmin = (ce ^ hdecB).PopCount; }
                        }
                    }
                    NextPat91(misub, k, iorder, ref iflag);
                }
            }

            if (npre2 == 1)
            {
                var rowPat = _rowPat;
                for (int r = 1; r <= k; r++) rowPat[r] = Pattern(rows[r], k, ntau);
                bool reset = true;
                int ntotal = 0;
                for (int i1 = k; i1 >= 1; i1--)
                    for (int i2 = i1 - 1; i2 >= 1; i2--)
                        BoxIt91(ref reset, rowPat[i1] ^ rowPat[i2], ntau, ++ntotal, i1, i2);

                reset = true;
                for (int i = 1; i <= k - nord; i++) misub[i] = 0;
                for (int i = k - nord + 1; i <= k; i++) misub[i] = 1;
                int iflag = k - nord + 1;
                int minWeight = nord + npre1 + npre2;
                while (iflag >= 0)
                {
                    B174 msB = default, encMs = default;
                    for (int i = 1; i <= k; i++) if (misub[i] == 1) { msB.Set(i); encMs ^= rows[i]; }
                    B174 ceS = c0 ^ encMs;
                    int e2pat = Pattern(ceS ^ hdecB, k, ntau);
                    for (int i2 = 0; i2 <= ntau; i2++)
                    {
                        int ipat = i2 > 0 ? e2pat ^ (1 << (ntau - i2)) : e2pat;
                        while (true)
                        {
                            FetchIt91(ref reset, ipat, out int in1, out int in2);
                            if (!(in1 > 0 && in2 > 0)) break;
                            B174 mi = msB | B174.Bit(in1) | B174.Bit(in2);
                            if (mi.PopCount < minWeight || !(mi & apB).IsZero) break;   // 'cycle' -> prossimo i2
                            // encode(m0 ^ mi) = c0 ^ encode(mi); qui mi = misub + in1 + in2 (tutti distinti)
                            B174 ce = ceS ^ rows[in1] ^ rows[in2];
                            float dd = (ce ^ hdecB).Sum(absrx);
                            if (dd < dmin) { dmin = dd; cw = ce; nhardmin = (ce ^ hdecB).PopCount; }
                        }
                    }
                    NextPat91(misub, k, nord, ref iflag);
                }
            }
        }

        // 998: riordino [messaggio][parita']
        for (int i = 1; i <= N; i++) cwOut[indices[i] - 1] = (byte)cw.Get(i);
        cwOut[..91].CopyTo(message91);
        if (!Crc14.Check91(message91)) nhardmin = -nhardmin;
        return nhardmin;
    }

    /// <summary>Bit delle posizioni k+1..k+ntau come intero, k+1 piu' significativo (boxit91/fetchit91).</summary>
    private static int Pattern(in B174 x, int k, int ntau)
    {
        int ipat = 0;
        for (int i = 1; i <= ntau; i++) ipat = (ipat << 1) | x.Get(k + i);
        return ipat;
    }

    private static void Permute<T>(T[] a, int[] indices, T[] tmp)
    {
        for (int i = 1; i <= N; i++) tmp[i] = a[indices[i]];
        Array.Copy(tmp, 1, a, 1, N);
    }

    private static void NextPat91(byte[] mi, int k, int iorder, ref int iflag)
    {
        int ind = -1;
        for (int i = 1; i <= k - 1; i++) if (mi[i] == 0 && mi[i + 1] == 1) ind = i;
        if (ind < 0) { iflag = ind; return; }
        // ms(1:ind-1)=mi(1:ind-1), ms(ind)=1, ms(ind+1)=0, resto 0; poi nz uni in coda
        int s = 1;
        for (int i = 1; i <= ind - 1; i++) s += mi[i];
        mi[ind] = 1;
        for (int i = ind + 1; i <= k; i++) mi[i] = 0;
        if (ind + 1 < k)
        {
            int nz = iorder - s;
            for (int i = k - nz + 1; i <= k; i++) mi[i] = 1;
        }
        for (int i = 1; i <= k; i++) if (mi[i] == 1) { iflag = i; break; }
    }

    private void BoxIt91(ref bool reset, int ipat, int ntau, int npindex, int i1, int i2)
    {
        if (reset)
        {
            if (_fp.Length < (1 << ntau)) _fp = new int[1 << ntau];
            Array.Fill(_fp, -1); Array.Fill(_np, -1); Array.Fill(_bIdx1, -1); Array.Fill(_bIdx2, -1);
            reset = false;
        }
        _bIdx1[npindex] = i1; _bIdx2[npindex] = i2;
        int ip = _fp[ipat];
        if (ip == -1) _fp[ipat] = npindex;
        else
        {
            while (_np[ip] != -1) ip = _np[ip];
            _np[ip] = npindex;
        }
    }

    private void FetchIt91(ref bool reset, int ipat, out int i1, out int i2)
    {
        if (reset) { _lastpat = -1; reset = false; }
        int index = _fp[ipat];
        if (_lastpat != ipat && index > 0)
        {
            i1 = _bIdx1[index]; i2 = _bIdx2[index]; _inext = _np[index];
        }
        else if (_lastpat == ipat && _inext > 0)
        {
            i1 = _bIdx1[_inext]; i2 = _bIdx2[_inext]; _inext = _np[_inext];
        }
        else { i1 = -1; i2 = -1; _inext = -1; }
        _lastpat = ipat;
    }

    /// <summary>Port di lib/indexx.f90 (Numerical Recipes): indx 1-based, ordine crescente.</summary>
    internal static void Indexx(float[] arr, int n, int[] indx)
    {
        const int Mq = 7, NStack = 50;
        Span<int> istack = stackalloc int[NStack + 1];
        for (int j = 1; j <= n; j++) indx[j] = j;
        int jstack = 0, l = 1, ir = n;
        while (true)
        {
            if (ir - l < Mq)
            {
                for (int j = l + 1; j <= ir; j++)
                {
                    int indxt = indx[j];
                    float a = arr[indxt];
                    int i;
                    for (i = j - 1; i >= 1; i--)
                    {
                        if (arr[indx[i]] <= a) break;
                        indx[i + 1] = indx[i];
                    }
                    if (i < 1) i = 0;
                    indx[i + 1] = indxt;
                }
                if (jstack == 0) return;
                ir = istack[jstack];
                l = istack[jstack - 1];
                jstack -= 2;
            }
            else
            {
                int k = (l + ir) / 2;
                (indx[k], indx[l + 1]) = (indx[l + 1], indx[k]);
                if (arr[indx[l + 1]] > arr[indx[ir]]) (indx[l + 1], indx[ir]) = (indx[ir], indx[l + 1]);
                if (arr[indx[l]] > arr[indx[ir]]) (indx[l], indx[ir]) = (indx[ir], indx[l]);
                if (arr[indx[l + 1]] > arr[indx[l]]) (indx[l + 1], indx[l]) = (indx[l], indx[l + 1]);
                int ii = l + 1, jj = ir;
                int indxt = indx[l];
                float a = arr[indxt];
                while (true)
                {
                    do ii++; while (arr[indx[ii]] < a);
                    do jj--; while (arr[indx[jj]] > a);
                    if (jj < ii) break;
                    (indx[ii], indx[jj]) = (indx[jj], indx[ii]);
                }
                indx[l] = indx[jj];
                indx[jj] = indxt;
                jstack += 2;
                if (jstack > NStack) throw new InvalidOperationException("NSTACK too small in indexx");
                if (ir - ii + 1 >= jj - l) { istack[jstack] = ir; istack[jstack - 1] = ii; ir = jj - 1; }
                else { istack[jstack] = jj - 1; istack[jstack - 1] = l; l = ii; }
            }
        }
    }
}
