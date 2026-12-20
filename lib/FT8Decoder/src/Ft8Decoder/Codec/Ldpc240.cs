using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ft8Decoder.Codec;

/// <summary>CRC a 24 bit di FST4/FST4W (lib/fst4/get_crc24.f90).</summary>
public static class Crc24
{
    private static readonly byte[] P = [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 0, 1, 1, 0, 1, 1];

    /// <summary>get_crc24(mc, len): divisione bit a bit; con il CRC in coda restituisce 0 se integro.</summary>
    public static int Get(ReadOnlySpan<byte> mc)
    {
        int len = mc.Length;
        Span<byte> r = stackalloc byte[25];
        mc[..25].CopyTo(r);
        for (int i = 0; i <= len - 25; i++)
        {
            r[24] = mc[i + 24];
            int r1 = r[0];
            for (int j = 0; j < 25; j++) r[j] = (byte)((r[j] + r1 * P[j]) & 1);
            byte first = r[0];                       // cshift(r,1)
            for (int j = 0; j < 24; j++) r[j] = r[j + 1];
            r[24] = first;
        }
        int ncrc = 0;
        for (int j = 0; j < 24; j++) ncrc = (ncrc << 1) | (r[j] & 1);
        return ncrc;
    }
}

/// <summary>Codici LDPC(240,101) di FST4 e LDPC(240,74) di FST4W (lib/fst4/encode240_*.f90).</summary>
public sealed class Ldpc240Code
{
    public const int N = 240, NCW = 3;
    public int K { get; }
    public int M => N - K;
    /// <summary>Massimo numero di bit per check (6 o 5).</summary>
    internal readonly int NMax;
    internal readonly int[] Nrw;
    internal readonly int[] NmIdx;    // [j*NMax+t], 0-based
    internal readonly int[] MnIdx;    // [bit*3+i], 0-based
    internal readonly int[] ProdIdx;  // [(bit*3+i)*NMax+q] indici in tanhtoc
    internal readonly int[] ProdCnt;
    private readonly byte[] _gen;     // gen(M,K) riga per riga

    public static readonly Ldpc240Code C101 = new(101, Ldpc240Tables.Mn101, Ldpc240Tables.Nm101, Ldpc240Tables.Nrw101, Ldpc240Tables.G101);
    public static readonly Ldpc240Code C74 = new(74, Ldpc240Tables.Mn74, Ldpc240Tables.Nm74, Ldpc240Tables.Nrw74, Ldpc240Tables.G74);

    private Ldpc240Code(int k, short[] mn, short[] nm, byte[] nrw, string[] g)
    {
        K = k;
        int m = N - k;
        NMax = nm.Length / m;
        Nrw = new int[m];
        NmIdx = new int[m * NMax];
        MnIdx = new int[N * 3];
        for (int j = 0; j < m; j++)
        {
            Nrw[j] = nrw[j];
            for (int t = 0; t < NMax; t++) NmIdx[j * NMax + t] = t < Nrw[j] ? nm[j * NMax + t] - 1 : 0;
        }
        ProdIdx = new int[N * 3 * NMax];
        ProdCnt = new int[N * 3];
        for (int b = 0; b < N; b++)
            for (int i = 0; i < 3; i++)
            {
                int ichk = mn[b * 3 + i] - 1;
                MnIdx[b * 3 + i] = ichk;
                int c = 0;
                for (int t = 0; t < Nrw[ichk]; t++)
                    if (NmIdx[ichk * NMax + t] != b) ProdIdx[(b * 3 + i) * NMax + c++] = ichk * NMax + t;
                ProdCnt[b * 3 + i] = c;
            }
        _gen = new byte[m * k];
        int nhex = g[0].Length;
        for (int i = 0; i < m; i++)
            for (int j = 0; j < nhex; j++)
            {
                int istr = Convert.ToInt32(g[i][j].ToString(), 16);
                int ibmax = j == nhex - 1 ? k - 4 * (nhex - 1) : 4;
                for (int jj = 1; jj <= ibmax; jj++)
                {
                    int icol = j * 4 + jj;
                    if (((istr >> (4 - jj)) & 1) != 0) _gen[i * k + icol - 1] = 1;
                }
            }
    }

    /// <summary>encode240_101 / encode240_74: codeword = [messaggio][parita'].</summary>
    public void Encode(ReadOnlySpan<byte> message, Span<byte> codeword)
    {
        int k = K, m = M;
        for (int i = 0; i < m; i++)
        {
            int nsum = 0, b = i * k;
            for (int j = 0; j < k; j++) nsum += message[j] * _gen[b + j];
            codeword[k + i] = (byte)(nsum & 1);
        }
        message[..k].CopyTo(codeword);
    }
}

/// <summary>
/// Decoder ibrido BP + OSD per i codici LDPC(240,*) di FST4/FST4W, equivalente bit per bit a
/// lib/fst4/decode240_101.f90 + osd240_101.f90 e decode240_74.f90 + fastosd240_74.f90.
/// OSD con insiemi di bit e codifica per linearita' (encode(m0^mi) = encode(m0) ^ encode(mi));
/// le somme in virgola mobile restano sequenziali sugli indici crescenti (i termini nulli che il
/// Fortran aggiunge non cambiano una somma di valori non negativi). Non thread-safe.
/// </summary>
public sealed class Ldpc240Decoder
{
    private const int N = Ldpc240Code.N, MaxIter = 30;

    private readonly float[] _toc = new float[139 * 6], _tanhtoc = new float[139 * 6], _tov = new float[N * 3];
    private readonly float[] _zn = new float[N], _zsum = new float[N];
    private readonly float[][] _zsave = [new float[N], new float[N], new float[N], new float[N]];
    private readonly byte[] _cw = new byte[N], _m = new byte[101];

    /// <summary>decode240_101 (Keff 77..101) o decode240_74 secondo la lunghezza di <paramref name="message"/> (101 o 74).</summary>
    /// <returns>Tipo (1 BP, 2.. OSD, 0 fallito), errori hard (-1 se fallito), dmin (solo se riuscito).</returns>
    public LdpcResult Decode(ReadOnlySpan<float> llr, int keff, int maxosd, int norder, ReadOnlySpan<byte> apmask,
        Span<byte> message, Span<byte> codeword)
    {
        bool c101 = message.Length == 101;
        var code = c101 ? Ldpc240Code.C101 : Ldpc240Code.C74;
        int M = code.M, nmax = code.NMax, K = code.K;
        int maxiterations = !c101 && keff == 50 ? 1 : MaxIter;

        int nosd;
        if (maxosd > 3) maxosd = 3;
        if (maxosd == 0) { nosd = 1; llr[..N].CopyTo(_zsave[1]); }
        else if (maxosd > 0) nosd = maxosd;
        else nosd = 0;

        var cw = _cw;
        if (c101 || maxosd != 0)
        {
            var toc = _toc; var tanhtoc = _tanhtoc; var tov = _tov; var zn = _zn; var zsum = _zsum;
            Array.Clear(toc); Array.Clear(tov); Array.Clear(tanhtoc); Array.Clear(zsum);
            for (int j = 0; j < M; j++)
                for (int i = 0; i < code.Nrw[j]; i++) toc[j * nmax + i] = llr[code.NmIdx[j * nmax + i]];
            int ncnt = 0, nclast = 0;
            for (int iter = 0; iter <= maxiterations; iter++)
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
                    int synd = 0, b = j * nmax;
                    for (int t = 0; t < code.Nrw[j]; t++) synd += cw[code.NmIdx[b + t]];
                    ncheck += synd & 1;
                }
                if (ncheck == 0)
                {
                    var m = _m.AsSpan(0, K);
                    cw.AsSpan(0, K).CopyTo(m);
                    if (Crc24.Get(m) == 0)
                    {
                        cw.AsSpan(0, K).CopyTo(message);
                        cw.AsSpan().CopyTo(codeword);
                        Hard(llr, cw, out int nh, out float dm);
                        return new LdpcResult(1, nh, dm);
                    }
                }
                if (iter > 0)
                {
                    if (ncheck - nclast < 0) ncnt = 0; else ncnt++;
                    if (ncnt >= 5 && iter >= 10 && ncheck > 15) break;
                }
                nclast = ncheck;

                for (int j = 0; j < M; j++)
                    for (int i = 0; i < code.Nrw[j]; i++)
                    {
                        int ibj = code.NmIdx[j * nmax + i];
                        float t = zn[ibj];
                        for (int kk = 0; kk < 3; kk++)
                            if (code.MnIdx[ibj * 3 + kk] == j) t -= tov[ibj * 3 + kk];
                        toc[j * nmax + i] = t;
                    }
                for (int j = 0; j < M; j++)
                    for (int t = 0; t < nmax; t++) tanhtoc[j * nmax + t] = MathF.Tanh(-toc[j * nmax + t] / 2f);
                for (int e = 0; e < N * 3; e++)
                {
                    float tmn = 1f;
                    int b = e * nmax, n = code.ProdCnt[e];
                    for (int q = 0; q < n; q++) tmn *= tanhtoc[code.ProdIdx[b + q]];
                    tov[e] = 2f * Ldpc174_91Decoder.Platanh(-tmn);
                }
            }
        }

        for (int i = 1; i <= nosd; i++)
        {
            int nh = c101 ? Osd101(_zsave[i], keff, apmask, norder, message, codeword)
                          : FastOsd74(_zsave[i], keff, norder, message, codeword);
            if (nh > 0)
            {
                Hard(llr, codeword, out nh, out float dm);
                return new LdpcResult(1 + i, nh, dm);
            }
        }
        if (nosd == 0) cw.AsSpan().CopyTo(codeword);
        return new LdpcResult(0, -1, 0f);
    }

    private static void Hard(ReadOnlySpan<float> llr, ReadOnlySpan<byte> cw, out int nh, out float dmin)
    {
        nh = 0; dmin = 0f;
        for (int i = 0; i < N; i++)
        {
            int x = (llr[i] >= 0f ? 1 : 0) ^ cw[i];
            nh += x;
            dmin += x * MathF.Abs(llr[i]);
        }
    }

    // ============================================================== insiemi di bit

    /// <summary>Insieme di posizioni 1..240 (bit p-1).</summary>
    private struct B256
    {
        public ulong A, B, C, D;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B256 operator ^(in B256 x, in B256 y) => new() { A = x.A ^ y.A, B = x.B ^ y.B, C = x.C ^ y.C, D = x.D ^ y.D };
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B256 operator &(in B256 x, in B256 y) => new() { A = x.A & y.A, B = x.B & y.B, C = x.C & y.C, D = x.D & y.D };
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B256 operator |(in B256 x, in B256 y) => new() { A = x.A | y.A, B = x.B | y.B, C = x.C | y.C, D = x.D | y.D };

        public readonly bool IsZero => (A | B | C | D) == 0;
        public readonly int PopCount => BitOperations.PopCount(A) + BitOperations.PopCount(B) + BitOperations.PopCount(C) + BitOperations.PopCount(D);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly int Get(int p)
        {
            int q = p - 1;
            ulong w = q < 64 ? A : q < 128 ? B : q < 192 ? C : D;
            return (int)((w >> (q & 63)) & 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(int p)
        {
            int q = p - 1;
            ulong bit = 1UL << (q & 63);
            if (q < 64) A |= bit; else if (q < 128) B |= bit; else if (q < 192) C |= bit; else D |= bit;
        }

        public void Flip(int p)
        {
            int q = p - 1;
            ulong bit = 1UL << (q & 63);
            if (q < 64) A ^= bit; else if (q < 128) B ^= bit; else if (q < 192) C ^= bit; else D ^= bit;
        }

        public static B256 Bit(int p) { var b = default(B256); b.Set(p); return b; }

        public static B256 Range(int lo, int hi)
        {
            var b = default(B256);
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
            for (ulong x = D; x != 0; x &= x - 1) s += w[BitOperations.TrailingZeroCount(x) + 193];
            return s;
        }
    }

    // buffer OSD (1-based)
    private readonly UInt128[] _cols = new UInt128[N + 1];
    private readonly B256[] _rows = new B256[102], _rtmp = new B256[102];
    private readonly int[] _indices = new int[N + 1], _indx = new int[N + 1], _rowPat = new int[102], _indices2 = new int[N + 1], _itmp = new int[N + 1];
    private readonly byte[] _hdec = new byte[N + 1], _apmaskr = new byte[N + 1], _misub = new byte[102], _btmp = new byte[N + 1];
    private readonly float[] _rx = new float[N + 1], _absrx = new float[N + 1], _ftmp = new float[N + 1];
    private readonly int[] _bIdx1 = new int[5001], _bIdx2 = new int[5001], _np = new int[5001];
    private int[] _fp = [];
    private int _lastpat, _inext;

    private static readonly ConcurrentDictionary<int, UInt128[]> Gen101Cols = new();
    private static readonly ConcurrentDictionary<int, B256[]> Gen74Rows = new();

    /// <summary>Colonne di gen(k,N) di osd240_101: cols[c] ha il bit r-1 se gen(r,c)=1.</summary>
    private static UInt128[] GetGen101(int k) => Gen101Cols.GetOrAdd(k, static k =>
    {
        var cols = new UInt128[N + 1];
        Span<byte> m = stackalloc byte[101];
        Span<byte> cw = stackalloc byte[N];
        for (int i = 1; i <= k; i++)
        {
            m.Clear();
            m[i - 1] = 1;
            if (i <= 77)
            {
                int ncrc = Crc24.Get(m);
                for (int b = 0; b < 24; b++) m[77 + b] = (byte)((ncrc >> (23 - b)) & 1);
                for (int b = 78; b <= k; b++) m[b - 1] = 0;
            }
            Ldpc240Code.C101.Encode(m, cw);
            for (int c = 1; c <= N; c++) if (cw[c - 1] != 0) cols[c] |= UInt128.One << (i - 1);
        }
        return cols;
    });

    /// <summary>Righe di gen(k,N) di fastosd240_74 come insiemi di colonne.</summary>
    private static B256[] GetGen74(int k) => Gen74Rows.GetOrAdd(k, static k =>
    {
        var rows = new B256[k + 1];
        Span<byte> m = stackalloc byte[74];
        Span<byte> cw = stackalloc byte[N];
        for (int i = 1; i <= k; i++)
        {
            m.Clear();
            m[i - 1] = 1;
            if (i <= 50)
            {
                int ncrc = Crc24.Get(m);
                for (int b = 0; b < 24; b++) m[50 + b] = (byte)((ncrc >> (23 - b)) & 1);
                for (int b = 51; b <= k; b++) m[b - 1] = 0;
            }
            Ldpc240Code.C74.Encode(m, cw);
            for (int c = 1; c <= N; c++) if (cw[c - 1] != 0) rows[i].Set(c);
        }
        return rows;
    });

    /// <summary>osd240_101. Restituisce nhardmin (negativo se il CRC24 non torna).</summary>
    private int Osd101(ReadOnlySpan<float> llr, int k, ReadOnlySpan<byte> apmask, int ndeep, Span<byte> message101, Span<byte> cwOut)
    {
        var genCols = GetGen101(k);
        var cols = _cols; var rows = _rows;
        var hdec = _hdec; var absrx = _absrx; var rx = _rx; var apmaskr = _apmaskr; var indices = _indices;
        for (int i = 1; i <= N; i++)
        {
            rx[i] = llr[i - 1];
            apmaskr[i] = apmask[i - 1];
            hdec[i] = (byte)(rx[i] >= 0f ? 1 : 0);
            absrx[i] = MathF.Abs(rx[i]);
        }
        Ldpc174_91Decoder.Indexx(absrx, N, _indx);
        for (int i = 1; i <= N; i++)
        {
            int src = _indx[N + 1 - i];
            cols[i] = genCols[src];
            indices[i] = src;
        }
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
        for (int r = 1; r <= k; r++) rows[r] = default;
        for (int c = 1; c <= N; c++)
            for (UInt128 x = cols[c]; x != UInt128.Zero; x &= x - UInt128.One)
                rows[(int)UInt128.TrailingZeroCount(x) + 1].Set(c);

        Permute(hdec, indices, _btmp); Permute(absrx, indices, _ftmp); Permute(rx, indices, _ftmp); Permute(apmaskr, indices, _btmp);

        B256 hdecB = default, apB = default, c0 = default;
        for (int i = 1; i <= N; i++) if (hdec[i] == 1) hdecB.Set(i);
        for (int i = 1; i <= k; i++)
        {
            if ((apmaskr[i] & 1) == 1) apB.Set(i);
            if (hdec[i] == 1) c0 ^= rows[i];
        }
        B256 nxor = c0 ^ hdecB;
        int nhardmin = nxor.PopCount;
        float dmin = nxor.Sum(absrx);
        B256 cw = c0;

        if (ndeep != 0)
        {
            if (ndeep > 6) ndeep = 6;
            int nord, npre1, npre2, nt, ntheta, ntau = 0;
            switch (ndeep)
            {
                case 1: nord = 1; npre1 = 0; npre2 = 0; nt = 40; ntheta = 12; break;
                case 2: nord = 1; npre1 = 1; npre2 = 0; nt = 40; ntheta = 12; break;
                case 3: nord = 1; npre1 = 1; npre2 = 1; nt = 40; ntheta = 12; ntau = 14; break;
                case 4: nord = 2; npre1 = 1; npre2 = 1; nt = 40; ntheta = 12; ntau = 17; break;
                case 5: nord = 3; npre1 = 1; npre2 = 1; nt = 40; ntheta = 12; ntau = 15; break;
                default: nord = 4; npre1 = 1; npre2 = 1; nt = 95; ntheta = 12; ntau = 15; break;
            }
            int nk = N - k;
            B256 parity = B256.Range(k + 1, N);
            B256 ntMask = B256.Range(k + 1, k + Math.Min(nt, nk));
            var misub = _misub;
            for (int iorder = 1; iorder <= nord; iorder++)
            {
                for (int i = 1; i <= k - iorder; i++) misub[i] = 0;
                for (int i = k - iorder + 1; i <= k; i++) misub[i] = 1;
                int iflag = k - iorder + 1;
                while (iflag >= 0)
                {
                    int iend = (iorder == nord && npre1 == 0) ? iflag : 1;
                    B256 msB = default, encMs = default;
                    for (int i = 1; i <= k; i++) if (misub[i] == 1) { msB.Set(i); encMs ^= rows[i]; }
                    if ((msB & apB).IsZero)
                    {
                        B256 ceS = c0 ^ encMs;
                        B256 e2sub = (ceS ^ hdecB) & parity;
                        float d1 = msB.Sum(absrx);
                        int nd1 = (e2sub & ntMask).PopCount + 1;
                        if (nd1 <= ntheta)
                        {
                            float dd = d1 + e2sub.Sum(absrx);
                            if (dd < dmin) { dmin = dd; cw = ceS; nhardmin = (ceS ^ hdecB).PopCount; }
                        }
                        for (int n1 = iflag - 1; n1 >= iend; n1--)
                        {
                            if ((apmaskr[n1] & 1) == 1) continue;
                            ref readonly B256 g = ref rows[n1];
                            B256 e2 = e2sub ^ (g & parity);
                            if ((e2 & ntMask).PopCount + 2 > ntheta) continue;
                            B256 ce = ceS ^ g;
                            float dd = d1 + (ce.Get(n1) ^ hdec[n1]) * absrx[n1] + e2.Sum(absrx);
                            if (dd < dmin) { dmin = dd; cw = ce; nhardmin = (ce ^ hdecB).PopCount; }
                        }
                    }
                    NextPat(misub, k, iorder, ref iflag);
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
                        BoxIt(ref reset, rowPat[i1] ^ rowPat[i2], ntau, ++ntotal, i1, i2);
                reset = true;
                for (int i = 1; i <= k - nord; i++) misub[i] = 0;
                for (int i = k - nord + 1; i <= k; i++) misub[i] = 1;
                int iflag = k - nord + 1;
                int minWeight = nord + npre1 + npre2;
                while (iflag >= 0)
                {
                    B256 msB = default, encMs = default;
                    for (int i = 1; i <= k; i++) if (misub[i] == 1) { msB.Set(i); encMs ^= rows[i]; }
                    B256 ceS = c0 ^ encMs;
                    int e2pat = Pattern(ceS ^ hdecB, k, ntau);
                    for (int i2 = 0; i2 <= ntau; i2++)
                    {
                        int ipat = i2 > 0 ? e2pat ^ (1 << (ntau - i2)) : e2pat;
                        while (true)
                        {
                            FetchIt(ref reset, ipat, out int in1, out int in2);
                            if (!(in1 > 0 && in2 > 0)) break;
                            B256 mi = msB | B256.Bit(in1) | B256.Bit(in2);
                            if (mi.PopCount < minWeight || !(mi & apB).IsZero) break;   // 'cycle' -> prossimo i2
                            B256 ce = ceS ^ rows[in1] ^ rows[in2];
                            float dd = (ce ^ hdecB).Sum(absrx);
                            if (dd < dmin) { dmin = dd; cw = ce; nhardmin = (ce ^ hdecB).PopCount; }
                        }
                    }
                    NextPat(misub, k, nord, ref iflag);
                }
            }
        }

        for (int i = 1; i <= N; i++) cwOut[indices[i] - 1] = (byte)cw.Get(i);
        cwOut[..101].CopyTo(message101);
        if (Crc24.Get(message101[..101]) != 0) nhardmin = -nhardmin;
        return nhardmin;
    }

    /// <summary>fastosd240_74 (due basi). Restituisce nhardmin (negativo se il CRC24 non torna).</summary>
    private int FastOsd74(ReadOnlySpan<float> llr, int k, int ndeep, Span<byte> message74, Span<byte> cwOut)
    {
        var gen = GetGen74(k);
        var rows = _rows; var hdec = _hdec; var absrx = _absrx; var indices = _indices; var indices2 = _indices2;
        const int nswap = 20, np = 32;
        int nhardmin = 0;
        for (int ibasis = 1; ibasis <= 2; ibasis++)
        {
            for (int i = 1; i <= N; i++)
            {
                hdec[i] = (byte)(llr[i - 1] >= 0f ? 1 : 0);
                absrx[i] = MathF.Abs(llr[i - 1]);
            }
            Ldpc174_91Decoder.Indexx(absrx, N, _indx);
            // genmrb(1:k,i)=gen(1:k,indx(N+1-i)): righe come insiemi di colonne permutate
            for (int i = 1; i <= N; i++) indices[i] = _indx[N + 1 - i];
            if (ibasis == 2)
                for (int i = k - nswap + 1; i <= k; i++)
                    (indices[i], indices[i + nswap]) = (indices[i + nswap], indices[i]);
            for (int r = 1; r <= k; r++)
            {
                B256 row = default;
                for (int i = 1; i <= N; i++) if (gen[r].Get(indices[i]) == 1) row.Set(i);
                rows[r] = row;
            }

            int icol = 1, nskipped = 0;
            Array.Clear(indices2);
            for (int id = 1; id <= k; id++)
            {
                int iflag = 0;
                while (iflag == 0)
                {
                    if (rows[id].Get(icol) != 1)
                    {
                        for (int j = id + 1; j <= k; j++)
                            if (rows[j].Get(icol) == 1)
                            {
                                (rows[id], rows[j]) = (rows[j], rows[id]);
                                iflag = 1;
                            }
                        if (iflag == 0)
                        {
                            nskipped++;
                            indices2[k + nskipped] = icol;
                            icol++;
                        }
                    }
                    else iflag = 1;
                }
                indices2[id] = icol;
                for (int j = 1; j <= k; j++)
                    if (id != j && rows[j].Get(icol) == 1) rows[j] ^= rows[id];
                icol++;
            }
            for (int i = k + nskipped + 1; i <= N; i++) indices2[i] = i;
            // genmrb(1:k,:)=genmrb(1:k,indices2); indices=indices(indices2)
            for (int r = 1; r <= k; r++)
            {
                B256 row = default;
                for (int c = 1; c <= N; c++) if (rows[r].Get(indices2[c]) == 1) row.Set(c);
                rows[r] = row;
            }
            for (int i = 1; i <= N; i++) _itmp[i] = indices[indices2[i]];
            Array.Copy(_itmp, 1, indices, 1, N);

            Permute(hdec, indices, _btmp);
            for (int i = 1; i <= N; i++) absrx[i] = MathF.Abs(llr[i - 1]);
            Permute(absrx, indices, _ftmp);

            B256 hdecB = default, c0 = default;
            for (int i = 1; i <= N; i++) if (hdec[i] == 1) hdecB.Set(i);
            for (int i = 1; i <= k; i++) if (hdec[i] == 1) c0 ^= rows[i];
            B256 nxor = c0 ^ hdecB;
            nhardmin = nxor.PopCount;
            float dmin = nxor.Sum(absrx);
            B256 cw = c0;

            if (ndeep != 0)
            {
                if (ndeep > 4) ndeep = 4;
                int nord = 0, nsyndmax = 0;
                float xlambda = 0f;
                switch (ndeep)
                {
                    case 1: nord = 1; xlambda = 0f; nsyndmax = np; break;
                    case 2: nord = 2; xlambda = 0f; nsyndmax = np; break;
                    case 3: nord = 3; xlambda = 4.0f; nsyndmax = 11; break;
                    case 4: nord = 4; xlambda = 3.4f; nsyndmax = 12; break;
                }
                float s1 = 0f, s2 = 0f;
                for (int i = 1; i <= k; i++) s1 += absrx[i];
                for (int i = k + 1; i <= N; i++) s2 += absrx[i];
                float rho = s1 / (s1 + xlambda * s2);
                float rhodmin = rho * dmin;
                B256 spMask = B256.Range(k, k + np - 1);
                var mi = _misub;
                for (int iorder = 1; iorder <= nord; iorder++)
                {
                    for (int i = 1; i <= k - iorder; i++) mi[i] = 0;
                    for (int i = k - iorder + 1; i <= k; i++) mi[i] = 1;
                    int iflag = k - iorder + 1;
                    while (iflag >= 0)
                    {
                        B256 miB = default, encMi = default;
                        for (int i = 1; i <= k; i++) if (mi[i] == 1) { miB.Set(i); encMi ^= rows[i]; }
                        float d1 = miB.Sum(absrx);
                        if (d1 > rhodmin) break;
                        B256 ce = c0 ^ encMi;
                        B256 x = ce ^ hdecB;
                        int nwhsp = (x & spMask).PopCount;
                        if (nwhsp <= nsyndmax)
                        {
                            float dd = x.Sum(absrx);
                            if (dd < dmin)
                            {
                                dmin = dd;
                                rhodmin = rho * dmin;
                                cw = ce;
                                nhardmin = x.PopCount;
                            }
                        }
                        NextPat(mi, k, iorder, ref iflag);
                    }
                }
            }
            for (int i = 1; i <= N; i++) cwOut[indices[i] - 1] = (byte)cw.Get(i);
            cwOut[..74].CopyTo(message74);
            if (Crc24.Get(message74[..74]) == 0) break;
            nhardmin = -nhardmin;
        }
        return nhardmin;
    }

    private static int Pattern(in B256 x, int k, int ntau)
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

    /// <summary>nextpat101 / nextpat74.</summary>
    private static void NextPat(byte[] mi, int k, int iorder, ref int iflag)
    {
        int ind = -1;
        for (int i = 1; i <= k - 1; i++) if (mi[i] == 0 && mi[i + 1] == 1) ind = i;
        if (ind < 0) { iflag = ind; return; }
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

    private void BoxIt(ref bool reset, int ipat, int ntau, int npindex, int i1, int i2)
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

    private void FetchIt(ref bool reset, int ipat, out int i1, out int i2)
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
}
