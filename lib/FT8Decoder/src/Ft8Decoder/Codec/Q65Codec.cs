using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Ft8Decoder.Dsp;

namespace Ft8Decoder.Codec;

/// <summary>
/// Codec Q65 (lib/qra/q65: q65.c, qracodes.c, pdmath.c, npfwht.c di Nico Palermo IV3NWV, GPLv3):
/// codice QRA(15,65) su GF(64) "qra15_65_64_irr_e23" con CRC-12 punturato, quindi 13 simboli
/// d'informazione (78 bit) e 63 simboli di parola di codice. Porting istruzione per istruzione,
/// stesse operazioni in singola precisione e stesse funzioni della UCRT (expf, logf, powf, log10f).
/// Non thread-safe (buffer di lavoro interni, come lo "static codec" di q65_subs.c).
/// </summary>
public sealed class Q65Codec
{
    // qra15_65_64_irr_e23
    private const int K = 15, N = 65, Mbits = 6, M = 64, NC = 50, V = 65, C = 116, NMSG = 216, MAXVDEG = 5, MAXCDEG = 3;
    /// <summary>Simboli d'informazione (78 bit) e lunghezza della parola di codice trasmessa.</summary>
    public const int MsgLength = K - 2, CwLength = N - 2;

    public const int DecodeInvParams = -1, DecodeFailed = -2, DecodeCrcMismatch = -3, DecodeLlhLow = -4;
    private const float LlhThreshold = -260.0f;
    private const int FullApListSize = 256;

    private readonly int[] _x = new int[K];
    private readonly int[] _y = new int[N];
    private readonly float[] _v2c = new float[NMSG * M];
    private readonly float[] _c2v = new float[NMSG * M];
    private readonly float[] _ix = new float[N * M];
    private readonly float[] _ex = new float[N * M];
    private readonly float _decoderEsNoMetric;

    // stato del metodo fast-fading (q65_intrinsics_fastfading -> q65_esnodb_fastfading)
    private int _nBinsPerTone, _nBinsPerSymbol, _nWeights;
    private float _ffNoiseVar, _ffEsNoMetric;
    private readonly float[] _ffWeight = new float[65];

    /// <summary>Log-verosimiglianza massima dell'ultima <see cref="DecodeFullApList"/> (q65_llh).</summary>
    public float LastLlh { get; private set; }

    private static readonly float Uniform64 = 1.0f / 64.0f;
    // costanti che gcc calcola in compilazione (MPFR, arrotondamento corretto)
    private static readonly float LogfOf1_09 = (float)Math.Log((double)1.09f);
    private static readonly float LogfOf240 = (float)Math.Log(240.0);

    public Q65Codec()
    {
        const float EbNodBMetric = 2.8f;
        float ebNoMetric = (float)Math.Pow(10, (double)(EbNodBMetric / 10));
        float r = 1.0f * MsgLength / CwLength;
        _decoderEsNoMetric = 1.0f * Mbits * r * ebNoMetric;
    }

    // ---------------------------------------------------------------- codifica

    /// <summary>q65_encode: 13 simboli (dgen) -> 63 simboli della parola di codice.</summary>
    public void Encode(ReadOnlySpan<int> msg, Span<int> codeword)
    {
        for (int i = 0; i < MsgLength; i++) _x[i] = msg[i];
        Crc12(_x.AsSpan(MsgLength), _x, MsgLength);
        QraEncode(_y, _x);
        for (int i = 0; i < MsgLength; i++) codeword[i] = _y[i];
        for (int i = 0; i < N - K; i++) codeword[MsgLength + i] = _y[K + i];
    }

    private static void QraEncode(Span<int> y, ReadOnlySpan<int> x)
    {
        var idx = Q65Tables.AccInputIdx;
        var wlog = Q65Tables.AccInputWlog;
        var gflog = Q65Tables.GfLog;
        var gfexp = Q65Tables.GfExp;
        for (int k = 0; k < K; k++) y[k] = x[k];
        int chk = 0;
        for (int k = 0; k < NC; k++)
        {
            int t = x[idx[k]];
            if (t != 0)
            {
                t = (gflog[t] + wlog[k]) % (M - 1);
                t = gfexp[t];
                chk ^= t;
            }
            y[K + k] = chk;
        }
    }

    private static void Crc12(Span<int> y, ReadOnlySpan<int> x, int sz)
    {
        const int Crc12GenPol = 0xF01;
        int sr = 0;
        for (int k = 0; k < sz; k++)
        {
            int t = x[k];
            for (int j = 0; j < 6; j++)
            {
                if (((t ^ sr) & 0x01) != 0) sr = (sr >> 1) ^ Crc12GenPol;
                else sr >>= 1;
                t >>= 1;
            }
        }
        y[0] = sr & 0x3F;
        y[1] = sr >> 6;
    }

    // ---------------------------------------------------------------- metrica fast-fading

    /// <summary>
    /// q65_intrinsics_fastfading: probabilita' intrinseche (64x63) dalle energie
    /// s3(LL,63), LL = 64*(2+2^submode). fadingModel 0 = gaussiano, 1 = lorentziano.
    /// </summary>
    public int IntrinsicsFastFading(Span<float> intrinsics, ReadOnlySpan<float> energies, int submode, float b90Ts, int fadingModel)
    {
        if (submode < 0 || submode > 5) return DecodeInvParams;
        float b90 = (float)(b90Ts / 0.576);
        int hidx = (int)(Crt.Logf(b90) / LogfOf1_09 - 0.499f);
        if (hidx < 0) hidx = 0;
        else if (hidx > 63) hidx = 63;

        int hlen;
        float[] hptr;
        if (fadingModel == 0) { hlen = Q65Tables.GLengauss[hidx]; hptr = Q65Tables.Ggauss[hidx]; }
        else if (fadingModel == 1) { hlen = Q65Tables.GLenlorentz[hidx]; hptr = Q65Tables.Glorentz[hidx]; }
        else return DecodeInvParams;

        float fTemp = 8.0f * Crt.Logf(b90) / LogfOf240;
        float esNoMetric = _decoderEsNoMetric * Crt.Powf(10.0f, fTemp / 10.0f);

        int nBinsPerTone = 1 << submode;
        int nBinsPerSymbol = M * (2 + nBinsPerTone);
        int nBinsPerCodeword = CwLength * nBinsPerSymbol;

        float fNoiseVar = 0;
        for (int k = 0; k < nBinsPerCodeword; k++) fNoiseVar += energies[k];
        fNoiseVar = fNoiseVar / nBinsPerCodeword;
        fNoiseVar = fNoiseVar / (1.0f + esNoMetric / nBinsPerSymbol);

        _ffNoiseVar = fNoiseVar;
        _ffEsNoMetric = esNoMetric;
        _nBinsPerTone = nBinsPerTone;
        _nBinsPerSymbol = nBinsPerSymbol;
        _nWeights = hlen;
        var weight = _ffWeight;
        for (int k = 0; k < hlen; k++)
        {
            fTemp = hptr[k] * esNoMetric;
            weight[k] = fTemp / (1.0f + fTemp) / fNoiseVar;
        }

        int curSym = M;
        int curIx = 0;
        int hhsz = hlen - 1;
        int hlast = 2 * hhsz;
        for (int n = 0; n < CwLength; n++)
        {
            int curBin = curSym - hlen + 1;
            float maxlogp = 0.0f;
            for (int k = 0; k < M; k++)
            {
                fTemp = 0.0f;
                for (int j = 0; j < hhsz; j++)
                    fTemp += weight[j] * (energies[curBin + j] + energies[curBin + hlast - j]);
                fTemp += weight[hhsz] * energies[curBin + hhsz];
                if (fTemp > maxlogp) maxlogp = fTemp;
                intrinsics[curIx + k] = fTemp;
                curBin += nBinsPerTone;
            }
            float sumix = 0.0f;
            for (int k = 0; k < M; k++)
            {
                float x = intrinsics[curIx + k] - maxlogp;
                if (x < -85.0) x = -85.0f;
                if (x > 85.0) x = 85.0f;
                fTemp = Crt.Expf(x);
                intrinsics[curIx + k] = fTemp;
                sumix += fTemp;
            }
            sumix = 1.0f / sumix;
            for (int k = 0; k < M; k++) intrinsics[curIx + k] = intrinsics[curIx + k] * sumix;
            curSym += nBinsPerSymbol;
            curIx += M;
        }
        return 1;
    }

    /// <summary>q65_esnodb_fastfading: Es/No (dB) della parola decodificata (dopo IntrinsicsFastFading).</summary>
    public float EsNodBFastFading(ReadOnlySpan<int> ydec, ReadOnlySpan<float> energies)
    {
        int nBinsPerTone = _nBinsPerTone, nBinsPerSymbol = _nBinsPerSymbol, nWeights = _nWeights;
        int nTotWeights = 2 * nWeights - 1;
        float esPlusWNo = 0.0f;
        int curSym = M;
        for (int n = 0; n < CwLength; n++)
        {
            int curBin = curSym + ydec[n] * nBinsPerTone - nWeights + 1;
            for (int j = 0; j < nTotWeights; j++) esPlusWNo += energies[curBin + j];
            curSym += nBinsPerSymbol;
        }
        esPlusWNo = esPlusWNo / CwLength;
        float u = esPlusWNo / (_ffNoiseVar * (1 + _ffEsNoMetric / nBinsPerSymbol));
        float minu = nTotWeights + 0.316f;
        if (u < minu) u = minu;
        u = (u - nTotWeights) / (1.0f - u / nBinsPerSymbol);
        return 10.0f * Crt.Log10f(u);
    }

    // ---------------------------------------------------------------- decodifica

    /// <summary>
    /// q65_decode: decodifica a scambio di messaggi con informazione a priori (apMask/apSymbols
    /// 13 simboli, maschere di bit). Restituisce il numero di iterazioni (>=0) o un codice d'errore.
    /// </summary>
    public int Decode(Span<int> ydec, Span<int> xdec, ReadOnlySpan<float> intrinsics, ReadOnlySpan<int> apMask,
        ReadOnlySpan<int> apSymbols, int maxiters)
    {
        var ix = _ix;
        intrinsics[..(MsgLength * M)].CopyTo(ix);
        ix.AsSpan(MsgLength * M, M).Fill(Uniform64);
        ix.AsSpan((MsgLength + 1) * M, M).Fill(Uniform64);
        intrinsics.Slice(MsgLength * M, (CwLength - MsgLength) * M).CopyTo(ix.AsSpan((MsgLength + 2) * M));

        if (!apMask.IsEmpty)
        {
            for (int k = 0; k < MsgLength; k++)
            {
                int smask = apMask[k];
                if (smask != 0)
                {
                    var row = ix.AsSpan(k * M, M);
                    for (int kk = 0; kk < M; kk++)
                        if (((kk ^ apSymbols[k]) & smask) != 0) row[kk] = 0f;
                    PdNorm(row);
                }
            }
        }

        int rc = QraExtrinsic(_ex, ix, maxiters);
        if (rc < 0) return DecodeFailed;

        // qra_mapdecode
        for (int k = 0; k < K; k++)
        {
            var e = _ex.AsSpan(k * M, M);
            var i = ix.AsSpan(k * M, M);
            for (int j = 0; j < M; j++) e[j] *= i[j];
            _x[k] = PdArgmax(e);
        }

        Span<int> crc = stackalloc int[2];
        Crc12(crc, _x, MsgLength);
        if (crc[0] != _x[MsgLength] || crc[1] != _x[MsgLength + 1]) return DecodeCrcMismatch;

        for (int k = 0; k < MsgLength; k++) xdec[k] = _x[k];

        QraEncode(_y, _x);
        for (int k = 0; k < MsgLength; k++) ydec[k] = _y[k];
        for (int k = 0; k < N - K; k++) ydec[MsgLength + k] = _y[K + k];

        if (!CheckLlh(out _, ydec, intrinsics)) return DecodeLlhLow;
        return rc;
    }

    /// <summary>
    /// q65_decode_fullaplist: sceglie, tra <paramref name="ncw"/> parole di codice note (63 simboli
    /// ciascuna, consecutive), quella piu' verosimile sopra soglia. Restituisce l'indice o un errore.
    /// </summary>
    public int DecodeFullApList(Span<int> ydec, Span<int> xdec, ReadOnlySpan<float> intrinsics, ReadOnlySpan<int> codewords, int ncw)
    {
        if (ncw < 1 || ncw > FullApListSize) return DecodeInvParams;
        float llhThreshold = LlhThreshold + Crt.Logf(1.0f * ncw / 3);
        float maxllh = llhThreshold;
        int maxcw = -1;
        for (int k = 0; k < ncw; k++)
        {
            var cw = codewords.Slice(k * CwLength, CwLength);
            if (CheckLlh(out float llh, cw, intrinsics) && llh > maxllh)
            {
                maxllh = llh;
                maxcw = k;
            }
        }
        LastLlh = maxllh;
        if (maxcw < 0) return DecodeFailed;
        var best = codewords.Slice(maxcw * CwLength, CwLength);
        best.CopyTo(ydec);
        best[..MsgLength].CopyTo(xdec);
        return maxcw;
    }

    private static bool CheckLlh(out float llh, ReadOnlySpan<int> ydec, ReadOnlySpan<float> intrin)
    {
        float t = 0;
        for (int k = 0; k < CwLength; k++)
        {
            float x = intrin[k * M + ydec[k]];
            if (x < 1.0e-36) x = 1.0e-36f;
            t += Crt.Logf(x);
        }
        llh = t;
        return t >= LlhThreshold;
    }

    /// <summary>
    /// qra_extrinsic: scambio di messaggi sul grafo del codice. Le operazioni elemento per elemento
    /// (prodotti, butterfly della WHT, scalature, copie) sono vettorizzate: ogni elemento subisce le
    /// stesse operazioni nello stesso ordine del C, quindi il risultato e' identico al bit; le somme
    /// (pd_norm) restano sequenziali.
    /// </summary>
    private unsafe int QraExtrinsic(float[] pex, float[] pix, int maxiter)
    {
        int rc = -1;
        float* msgout = stackalloc float[M + 8];
        fixed (int* vdeg = Q65Tables.VDeg, cdeg = Q65Tables.CDeg, v2cmidx = Q65Tables.V2CMIdx, c2vmidx = Q65Tables.C2VMIdx,
               pmat = Q65Tables.GfPMat, msgw = Q65Tables.MsgW)
        fixed (float* v2c = _v2c, c2v = _c2v, px = pix, pe = pex)
        {
            Copy64N(c2v, px, V);
            for (int nv = 0; nv < V; nv++)
            {
                int ndeg = vdeg[nv];
                int msgbase = nv * MAXVDEG;
                for (int k = 1; k < ndeg; k++)
                    Copy64N(v2c + v2cmidx[msgbase + k] * M, px + nv * M, 1);
            }

            for (int nit = 0; nit < maxiter; nit++)
            {
                for (int nc = V; nc < C; nc++)
                {
                    int ndeg = cdeg[nc];
                    if (ndeg == 1) return -2;
                    int* mi = c2vmidx + nc * MAXCDEG;
                    for (int k = 0; k < ndeg; k++) Fwht64(v2c + mi[k] * M);
                    for (int k = 0; k < ndeg; k++)
                    {
                        Fill64(msgout, Uniform64);
                        for (int kk = 0; kk < ndeg; kk++)
                            if (kk != k) Imul64(msgout, v2c + mi[kk] * M);
                        msgout[0] += 1E-7f;
                        Fwht64(msgout);
                        int omsg = mi[k];
                        int wmsg = msgw[omsg];
                        float* dst = c2v + omsg * M;
                        if (wmsg == 0) Copy64N(dst, msgout, 1);
                        else
                        {
                            int* perm = pmat + wmsg * M;
                            for (int i = M - 1; i >= 0; i--) dst[perm[i]] = msgout[i];
                        }
                    }
                }

                for (int nv = 0; nv < V; nv++)
                {
                    int ndeg = vdeg[nv];
                    int* mi = v2cmidx + nv * MAXVDEG;
                    for (int k = 0; k < ndeg; k++)
                    {
                        Fill64(msgout, Uniform64);
                        for (int kk = 0; kk < ndeg; kk++)
                            if (kk != k) Imul64(msgout, c2v + mi[kk] * M);
                        PdNorm64(msgout);
                        int omsg = mi[k];
                        int wmsg = msgw[omsg];
                        float* dst = v2c + omsg * M;
                        if (wmsg == 0) Copy64N(dst, msgout, 1);
                        else
                        {
                            int* perm = pmat + wmsg * M;
                            for (int i = M - 1; i >= 0; i--) dst[i] = msgout[perm[i]];
                        }
                    }
                }

                float totex = 0;
                for (int nv = 0; nv < V; nv++) totex += PdMax64(v2c + nv * M);
                if (totex > (1.0 * V - 0.01))
                {
                    rc = nit;
                    break;
                }
            }

            Copy64N(pe, v2c, V);
        }
        return rc;
    }

    // ---------------------------------------------------------------- pdmath / npfwht

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Copy64N(float* dst, float* src, int n) =>
        Buffer.MemoryCopy(src, dst, (long)n * M * sizeof(float), (long)n * M * sizeof(float));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Fill64(float* p, float v)
    {
        var b = Vector256.Create(v);
        for (int i = 0; i < M; i += 8) Vector256.Store(b, p + i);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Imul64(float* dst, float* src)
    {
        for (int i = 0; i < M; i += 8) Vector256.Store(Vector256.Load(dst + i) * Vector256.Load(src + i), dst + i);
    }

    /// <summary>pd_norm64 con somma sequenziale e scalatura vettoriale.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void PdNorm64(float* p)
    {
        float t = p[0];
        for (int i = 1; i < M; i++) t += p[i];
        if (t <= 0)
        {
            Fill64(p, Uniform64);
            return;
        }
        var s = Vector256.Create(1.0f / t);
        for (int i = 0; i < M; i += 8) Vector256.Store(Vector256.Load(p + i) * s, p + i);
    }

    /// <summary>pd_max: il massimo non dipende dall'ordine (lo 0 iniziale come nel C, esatto anche col segno).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe float PdMax64(float* p)
    {
        // per corsia: sostituisce solo se strettamente maggiore (un NaN non viene mai preso, come nel C)
        var m = Vector256<float>.Zero;
        for (int i = 0; i < M; i += 8)
        {
            var v = Vector256.Load(p + i);
            m = Vector256.ConditionalSelect(Vector256.GreaterThan(v, m), v, m);
        }
        float r = 0;
        for (int i = 0; i < 8; i++) if (m[i] > r) r = m[i];
        if (r == 0) return PdMax(new ReadOnlySpan<float>(p, M));   // casi degeneri (tutti <= 0): stessa scansione del C
        return r;
    }

    /// <summary>np_fwht64 in place, passi 32, 16, ..., 1 come nel C (a+c, a-c per ogni coppia).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Fwht64(float* x)
    {
        for (int h = 32; h >= 8; h >>= 1)
            for (int b = 0; b < M; b += 2 * h)
                for (int j = b; j < b + h; j += 8)
                {
                    var a = Vector256.Load(x + j);
                    var c = Vector256.Load(x + j + h);
                    Vector256.Store(a + c, x + j);
                    Vector256.Store(a - c, x + j + h);
                }
        for (int b = 0; b < M; b += 8)
        {
            var a = Vector128.Load(x + b);
            var c = Vector128.Load(x + b + 4);
            Vector128.Store(a + c, x + b);
            Vector128.Store(a - c, x + b + 4);
        }
        var sgn2 = Vector128.Create(1f, 1f, -1f, -1f);
        var sgn1 = Vector128.Create(1f, -1f, 1f, -1f);
        for (int b = 0; b < M; b += 4)
        {
            // h = 2: [a0 a1 c0 c1] -> [a0+c0, a1+c1, a0-c0, a1-c1]; a + (-c) == a - c esattamente
            var v = Vector128.Load(x + b);
            v = Vector128.Shuffle(v, Vector128.Create(0, 1, 0, 1)) + Vector128.Shuffle(v, Vector128.Create(2, 3, 2, 3)) * sgn2;
            // h = 1: [a c a' c'] -> [a+c, a-c, a'+c', a'-c']
            v = Vector128.Shuffle(v, Vector128.Create(0, 0, 2, 2)) + Vector128.Shuffle(v, Vector128.Create(1, 1, 3, 3)) * sgn1;
            Vector128.Store(v, x + b);
        }
    }

    /// <summary>pd_norm64: somma sequenziale, poi moltiplica per 1/t (uniforme se t &lt;= 0).</summary>
    internal static float PdNorm(Span<float> ppd)
    {
        float t = ppd[0];
        for (int i = 1; i < M; i++) t += ppd[i];
        if (t <= 0)
        {
            ppd.Fill(Uniform64);
            return t;
        }
        float to = t;
        t = 1.0f / t;
        for (int i = 0; i < M; i++) ppd[i] *= t;
        return to;
    }

    private static float PdMax(ReadOnlySpan<float> src)
    {
        float cmax = 0;
        for (int n = src.Length - 1; n >= 0; n--)
        {
            float cval = src[n];
            if (cval >= cmax) cmax = cval;
        }
        return cmax;
    }

    private static int PdArgmax(ReadOnlySpan<float> src)
    {
        float cmax = 0;
        int idx = -1;
        for (int n = src.Length - 1; n >= 0; n--)
        {
            float cval = src[n];
            if (cval >= cmax) { cmax = cval; idx = n; }
        }
        return idx;
    }

    /// <summary>np_fwht64 in place (stessi butterfly: distanze 32, 16, ..., 1).</summary>
    internal static void Fwht64(Span<float> x)
    {
        for (int h = 32; h >= 1; h >>= 1)
            for (int b = 0; b < M; b += 2 * h)
                for (int j = b; j < b + h; j++)
                {
                    float a = x[j], c = x[j + h];
                    x[j] = a + c;
                    x[j + h] = a - c;
                }
    }
}
