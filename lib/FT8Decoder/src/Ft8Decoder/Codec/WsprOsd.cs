using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ft8Decoder.Codec;

/// <summary>
/// Decodificatore a statistiche ordinate per il codice convoluzionale WSPR troncato a (162,50)
/// (lib/wsprd/osdwspr.f90 di WSJT-X 3.0.2). Indici 1-based come in WSJT-X.
/// </summary>
public sealed class WsprOsd
{
    private const int N = 162, K = 50;

    /// <summary>Insieme di posizioni 1..162 (bit p-1).</summary>
    private struct B192
    {
        public ulong A, B, C;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B192 operator ^(in B192 x, in B192 y) => new() { A = x.A ^ y.A, B = x.B ^ y.B, C = x.C ^ y.C };
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B192 operator &(in B192 x, in B192 y) => new() { A = x.A & y.A, B = x.B & y.B, C = x.C & y.C };
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static B192 operator |(in B192 x, in B192 y) => new() { A = x.A | y.A, B = x.B | y.B, C = x.C | y.C };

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

        public static B192 Bit(int p) { var b = default(B192); b.Set(p); return b; }

        public static B192 Range(int lo, int hi)
        {
            var b = default(B192);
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

    /// <summary>Colonne di gen(K,N): bit r-1 se gen(r,c)=1.</summary>
    private static readonly ulong[] GenCols = BuildGen();

    private static ulong[] BuildGen()
    {
        ReadOnlySpan<byte> gg =
        [
            1,1,0,1,0,1,0,0,1,0,0,0,1,1,0,0,1,0,1,0,0,1,0,1,1,1,0,1,1,0,0,0,
            0,1,0,0,0,0,0,0,1,0,0,1,1,1,1,0,0,0,1,0,0,1,0,0,1,0,1,1,1,1,1,1,
        ];
        var cols = new ulong[N + 1];
        // gen(1,1:64)=gg; gen(i,:)=cshift(gen(i-1,:),-2) -> gen(i,c)=gg(c-2(i-1)) (senza giro per K=50)
        for (int r = 1; r <= K; r++)
            for (int j = 1; j <= 64; j++)
            {
                int c = j + 2 * (r - 1);
                if (c > N) c -= N;
                if (gg[j - 1] == 1) cols[c] |= 1UL << (r - 1);
            }
        return cols;
    }

    private readonly ulong[] _cols = new ulong[N + 1];
    private readonly B192[] _rows = new B192[K + 1];
    private readonly int[] _indices = new int[N + 1], _indx = new int[N + 1], _rowPat = new int[K + 1];
    private readonly byte[] _hdec = new byte[N + 1], _misub = new byte[K + 1], _btmp = new byte[N + 1];
    private readonly float[] _absrx = new float[N + 1], _ftmp = new float[N + 1], _rx = new float[N + 1];
    private readonly int[] _bIdx1 = new int[4001], _bIdx2 = new int[4001], _np = new int[4001];
    private int[] _fp = [];
    private int _lastpat, _inext;

    /// <summary>
    /// osdwspr(ss,apmask=0,ndeep,cw,nhardmin,dmin): ss sono i 162 simboli soft deinterleaved
    /// (symbols-128); cw riceve la parola di codice (0/1) nell'ordine ricevuto.
    /// </summary>
    public void Decode(ReadOnlySpan<float> ss, ref int ndeep, Span<byte> cwOut, out int nhardmin, out float dmin)
    {
        var cols = _cols; var rows = _rows;
        var hdec = _hdec; var absrx = _absrx; var rx = _rx; var indices = _indices;
        for (int i = 1; i <= N; i++)
        {
            rx[i] = ss[i - 1] / 127.0f;
            hdec[i] = (byte)(rx[i] >= 0f ? 1 : 0);
            absrx[i] = MathF.Abs(rx[i]);
        }
        Ldpc174_91Decoder.Indexx(absrx, N, _indx);
        for (int i = 1; i <= N; i++)
        {
            int src = _indx[N + 1 - i];
            cols[i] = GenCols[src];
            indices[i] = src;
        }
        for (int id = 1; id <= K; id++)
        {
            ulong bid = 1UL << (id - 1);
            for (int icol = id; icol <= K + 20; icol++)
            {
                if ((cols[icol] & bid) == 0) continue;
                if (icol != id)
                {
                    (cols[id], cols[icol]) = (cols[icol], cols[id]);
                    (indices[id], indices[icol]) = (indices[icol], indices[id]);
                }
                ulong others = cols[id] & ~bid;
                if (others != 0)
                    for (int c = 1; c <= N; c++)
                        if ((cols[c] & bid) != 0) cols[c] ^= others;
                break;
            }
        }
        for (int r = 1; r <= K; r++) rows[r] = default;
        for (int c = 1; c <= N; c++)
            for (ulong x = cols[c]; x != 0; x &= x - 1)
                rows[BitOperations.TrailingZeroCount(x) + 1].Set(c);

        Permute(hdec, indices, _btmp); Permute(absrx, indices, _ftmp); Permute(rx, indices, _ftmp);

        B192 hdecB = default, c0 = default;
        for (int i = 1; i <= N; i++) if (hdec[i] == 1) hdecB.Set(i);
        for (int i = 1; i <= K; i++) if (hdec[i] == 1) c0 ^= rows[i];
        B192 nxor = c0 ^ hdecB;
        nhardmin = nxor.PopCount;
        dmin = nxor.Sum(absrx);
        B192 cw = c0;

        if (ndeep > 0)
        {
            if (ndeep > 5) ndeep = 5;
            int nord, npre1, npre2, nt = 66, ntheta, ntau = 16;
            switch (ndeep)
            {
                case 1: nord = 1; npre1 = 0; npre2 = 0; ntheta = 16; break;
                case 2: nord = 1; npre1 = 1; npre2 = 0; ntheta = 22; break;
                case 3: nord = 1; npre1 = 1; npre2 = 1; ntheta = 22; break;
                case 4: nord = 2; npre1 = 1; npre2 = 1; ntheta = 22; break;
                default: nord = 3; npre1 = 1; npre2 = 1; ntheta = 22; break;
            }
            B192 parity = B192.Range(K + 1, N);
            B192 ntMask = B192.Range(K + 1, K + nt);
            var misub = _misub;
            for (int iorder = 1; iorder <= nord; iorder++)
            {
                for (int i = 1; i <= K - iorder; i++) misub[i] = 0;
                for (int i = K - iorder + 1; i <= K; i++) misub[i] = 1;
                int iflag = K - iorder + 1;
                while (iflag >= 0)
                {
                    int iend = (iorder == nord && npre1 == 0) ? iflag : 1;
                    B192 msB = default, encMs = default;
                    for (int i = 1; i <= K; i++) if (misub[i] == 1) { msB.Set(i); encMs ^= rows[i]; }
                    B192 ceS = c0 ^ encMs;
                    B192 e2sub = (ceS ^ hdecB) & parity;
                    float d1 = msB.Sum(absrx);
                    int nd1 = (e2sub & ntMask).PopCount + 1;
                    if (nd1 <= ntheta)
                    {
                        float dd = d1 + e2sub.Sum(absrx);
                        if (dd < dmin) { dmin = dd; cw = ceS; nhardmin = (ceS ^ hdecB).PopCount; }
                    }
                    for (int n1 = iflag - 1; n1 >= iend; n1--)
                    {
                        ref readonly B192 g = ref rows[n1];
                        B192 e2 = e2sub ^ (g & parity);
                        if ((e2 & ntMask).PopCount + 2 > ntheta) continue;
                        B192 ce = ceS ^ g;
                        float dd = d1 + (ce.Get(n1) ^ hdec[n1]) * absrx[n1] + e2.Sum(absrx);
                        if (dd < dmin) { dmin = dd; cw = ce; nhardmin = (ce ^ hdecB).PopCount; }
                    }
                    NextPat(misub, K, iorder, ref iflag);
                }
            }

            if (npre2 == 1)
            {
                var rowPat = _rowPat;
                for (int r = 1; r <= K; r++) rowPat[r] = Pattern(rows[r], ntau);
                bool reset = true;
                int ntotal = 0;
                for (int i1 = K; i1 >= 1; i1--)
                    for (int i2 = i1 - 1; i2 >= 1; i2--)
                        BoxIt(ref reset, rowPat[i1] ^ rowPat[i2], ntau, ++ntotal, i1, i2);
                reset = true;
                for (int i = 1; i <= K - nord; i++) misub[i] = 0;
                for (int i = K - nord + 1; i <= K; i++) misub[i] = 1;
                int iflag = K - nord + 1;
                int minWeight = nord + npre1 + npre2;
                while (iflag >= 0)
                {
                    B192 msB = default, encMs = default;
                    for (int i = 1; i <= K; i++) if (misub[i] == 1) { msB.Set(i); encMs ^= rows[i]; }
                    B192 ceS = c0 ^ encMs;
                    int e2pat = Pattern(ceS ^ hdecB, ntau);
                    for (int i2 = 0; i2 <= ntau; i2++)
                    {
                        int ipat = i2 > 0 ? e2pat ^ (1 << (ntau - i2)) : e2pat;
                        while (true)
                        {
                            FetchIt(ref reset, ipat, out int in1, out int in2);
                            if (!(in1 > 0 && in2 > 0)) break;
                            B192 mi = msB | B192.Bit(in1) | B192.Bit(in2);
                            if (mi.PopCount < minWeight) break;   // 'cycle' -> prossimo i2
                            B192 ce = ceS ^ rows[in1] ^ rows[in2];
                            float dd = (ce ^ hdecB).Sum(absrx);
                            if (dd < dmin) { dmin = dd; cw = ce; nhardmin = (ce ^ hdecB).PopCount; }
                        }
                    }
                    NextPat(misub, K, nord, ref iflag);
                }
            }
        }

        for (int i = 1; i <= N; i++) cwOut[indices[i] - 1] = (byte)cw.Get(i);
    }

    private static int Pattern(in B192 x, int ntau)
    {
        int ipat = 0;
        for (int i = 1; i <= ntau; i++) ipat = (ipat << 1) | x.Get(K + i);
        return ipat;
    }

    private static void Permute<T>(T[] a, int[] indices, T[] tmp)
    {
        for (int i = 1; i <= N; i++) tmp[i] = a[indices[i]];
        Array.Copy(tmp, 1, a, 1, N);
    }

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
