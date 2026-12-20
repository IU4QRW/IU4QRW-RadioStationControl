using Ft8Decoder.Codec;
using Ft8Decoder.Dsp;

namespace Ft8Decoder;

/// <summary>
/// Decoder FT8 interamente in C#: port di lib/ft8_decode.f90 (WSJT-X 3.0.2) con sync8, ft8b,
/// subtractft8, a7 e a8. Riproduce bit per bit il decoder nativo (<see cref="WsjtxFt8Decoder"/>).
/// <para>
/// Ogni istanza ha il proprio stato (come le variabili SAVE e i moduli del Fortran): tabelle
/// hash dei nominativi, decodifiche anticipate del periodo corrente, tabelle a7 dei periodi
/// precedenti. Istanze diverse possono lavorare in parallelo; una singola istanza no.
/// Per avere gli stessi risultati di WSJT-X i periodi vanno passati in ordine.
/// </para>
/// </summary>
public sealed class ManagedFt8Decoder : IDisposable
{
    public const int SampleRate = 12000;
    public const int SamplesPerPeriod = 15 * SampleRate;   // 180000
    private const int NPTS = SamplesPerPeriod, MAXCAND = 1000, MAX_EARLY = 200, MAXDEC = 200, NN = Ft8Tones.NN;

    private readonly MessagePacker77 _packer = new();

    /// <summary>Stato di packjt77 (tabelle hash dei nominativi) accumulato dalle decodifiche.</summary>
    internal MessagePacker77 Packer => _packer;
    private readonly Sync8 _sync8 = new();
    private readonly Ft8b _ft8b;
    private readonly SignalSubtractor _sub = new();
    private readonly Ft8ListDecoder _list;

    // Stato SAVE di ft8_decode
    private readonly float[] _dd = new float[NPTS], _dd1 = new float[NPTS];
    private int _nutc0 = -1, _ndecEarly;
    private readonly int[][] _itoneSave = Enumerable.Range(0, MAX_EARLY + 1).Select(_ => new int[NN]).ToArray();
    private readonly float[] _f1Save = new float[MAX_EARLY + 1], _xdtSave = new float[MAX_EARLY + 1];
    private readonly bool[] _lsubtracted = new bool[MAX_EARLY + 1];
    private readonly string[] _allMessages = new string[MAX_EARLY + 1];
    private float _sync;   // variabile locale 'sync' di decode (usata anche dalle callback a7)

    // Modulo ft8_a7: tabelle (i, j = pari/dispari, k = 0 precedente / 1 corrente)
    private readonly float[,,] _dt0 = new float[MAXDEC + 1, 2, 2], _f0 = new float[MAXDEC + 1, 2, 2];
    private readonly string[,,] _msg0 = new string[MAXDEC + 1, 2, 2];
    private readonly int[,] _ndec = new int[2, 2];
    private int _jseq;

    private readonly Ft8Candidate[] _cand = new Ft8Candidate[MAXCAND];
    private readonly float[] _sbase = new float[1920];
    private readonly int[] _apsym = new int[58], _aph10 = new int[10];
    private readonly float[] _iwave = new float[NPTS];
    private readonly short[] _stage = new short[NPTS];

    /// <summary>Se non null, accumula i millisecondi spesi in ogni modulo (diagnostica).</summary>
    public Dictionary<string, double>? Profile { get; set; }

    private long Tick() => Profile != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
    private void Tock(string key, long t0)
    {
        if (Profile == null) return;
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        Profile[key] = Profile.GetValueOrDefault(key) + ms;
    }

    public ManagedFt8Decoder()
    {
        _ft8b = new Ft8b(_packer);
        _list = new Ft8ListDecoder(_packer);
        string blank = F.Fix("", 37);
        for (int i = 0; i <= MAX_EARLY; i++) _allMessages[i] = blank;
        for (int i = 0; i <= MAXDEC; i++)
            for (int j = 0; j < 2; j++)
                for (int k = 0; k < 2; k++) _msg0[i, j, k] = blank;
    }

    /// <summary>
    /// Decodifica un periodo di 15 s come jt9 su un file: tre passaggi con nzhsym = 41, 47 e 50
    /// (segnale troncato a 41 e 47 simboli, poi completo). Stessa interfaccia di
    /// <see cref="WsjtxFt8Decoder.Decode"/>.
    /// </summary>
    /// <param name="utc">Orario del periodo come hhmmss (determina il periodo pari/dispari).</param>
    public List<Ft8Decode> Decode(ReadOnlySpan<short> samples, int utc, Ft8DecodeOptions? options = null)
    {
        options ??= new Ft8DecodeOptions();
        var results = new List<Ft8Decode>();
        int len = Math.Min(samples.Length, NPTS);
        foreach (int nzhsym in (ReadOnlySpan<int>)[41, 47, 50])
        {
            int n = Math.Min(nzhsym * 3456, len);
            Array.Clear(_stage);
            samples[..n].CopyTo(_stage);
            DecodeStage(_stage, utc, nzhsym, options, results.Add);
        }
        return results;
    }

    /// <summary>
    /// Una chiamata di ft8_decode: <paramref name="iwave"/> contiene i campioni ricevuti finora
    /// (zeri oltre nzhsym*3456 nelle decodifiche anticipate). Per un uso in tempo reale chiamare
    /// con nzhsym = 41, 47 e 50 nello stesso periodo.
    /// </summary>
    public void DecodeStage(ReadOnlySpan<short> iwave, int nutc, int nzhsym, Ft8DecodeOptions options, Action<Ft8Decode> callback)
    {
        long tAll = Tick();
        try { DecodeStageCore(iwave, nutc, nzhsym, options, callback); }
        finally { Tock("totale", tAll); }
    }

    private void DecodeStageCore(ReadOnlySpan<short> iwave, int nutc, int nzhsym, Ft8DecodeOptions options, Action<Ft8Decode> callback)
    {
        if (iwave.Length < NPTS) throw new ArgumentException("iwave: servono 180000 campioni");
        _sub.ParallelRefine = MaxDegreeOfParallelism > 1;
        _list.MaxDegreeOfParallelism = MaxDegreeOfParallelism;
        _sync8.MaxDegreeOfParallelism = MaxDegreeOfParallelism;
        var iw = _iwave;
        for (int i = 0; i < NPTS; i++) iw[i] = iwave[i];

        string mycall12 = Call(options.MyCall, 12), hiscall12 = Call(options.HisCall, 12), hisgrid = Call(options.HisGrid, 6);
        int nfqso = options.RxFrequencyHz, nftx = options.RxFrequencyHz;
        int nfa = options.MinFrequencyHz, nfb = options.MaxFrequencyHz;
        int ndepth = options.Depth, nqso = options.QsoProgress;
        bool lft8apon = options.EnableAp, nagain = false, ltryA8 = true;
        const int ncontest = 0;

        var dd = _dd; var dd1 = _dd1;
        bool la8 = true;
        if (nzhsym == 41) _jseq = (nutc / 5) % 2;
        int jseq = _jseq;
        if (nzhsym == 41 || nutc != _nutc0)
        {
            // Nuovo periodo: le decodifiche "a7" salvate passano da k=1 a k=0
            int iz = _ndec[jseq, 1];
            for (int i = 1; i <= Math.Min(iz, MAXDEC); i++)
            {
                _dt0[i, jseq, 0] = _dt0[i, jseq, 1];
                _f0[i, jseq, 0] = _f0[i, jseq, 1];
                _msg0[i, jseq, 0] = _msg0[i, jseq, 1];
            }
            _ndec[jseq, 0] = iz;
            _ndec[jseq, 1] = 0;
            _nutc0 = nutc;
            for (int i = 1; i <= MAXDEC; i++) { _dt0[i, jseq, 1] = 0; _f0[i, jseq, 1] = 0; }
        }

        if (ndepth == 1 && nzhsym < 50) { _ndecEarly = 0; return; }
        if (ndepth == 1 && nzhsym == 50) iw.CopyTo(dd, 0);
        Ft8b.ComputeApSymbols(_packer, mycall12, hiscall12, ncontest, _apsym, _aph10);

        if (nzhsym <= 47)
        {
            iw.CopyTo(dd, 0);
            dd.CopyTo(dd1, 0);
        }

        int ndecodes;
        if (nzhsym == 41)
        {
            ndecodes = 0;
            string blank = F.Fix("", 37);
            for (int i = 0; i <= MAX_EARLY; i++) _allMessages[i] = blank;
        }
        else ndecodes = _ndecEarly;

        bool skipToA7 = false;
        if (nzhsym == 47 && _ndecEarly == 0)
        {
            dd.CopyTo(dd1, 0);
            goto L800;
        }
        if (nzhsym == 47 && _ndecEarly >= 1)
        {
            Array.Clear(_lsubtracted);
            bool lrefinedt = ndepth > 2;
            long tq = Tick();
            PrepareEarlyReferences(i => _xdtSave[i] - 0.5f < 0.396f);
            for (int i = 1; i <= _ndecEarly; i++)
            {
                if (_xdtSave[i] - 0.5f < 0.396f)
                {
                    _sub.Subtract(dd, _earlyCref[i]!, _f1Save[i], _xdtSave[i], lrefinedt);
                    _lsubtracted[i] = true;
                }
            }
            dd.CopyTo(dd1, 0);
            Tock("sub47", tq);
            skipToA7 = true;
        }

        if (!skipToA7)
        {
            if (nzhsym == 50 && _ndecEarly >= 1 && !nagain)
            {
                int n = 47 * 3456;
                Array.Copy(dd1, dd, n);
                Array.Copy(iw, n, dd, n, NPTS - n);
                long tq = Tick();
                PrepareEarlyReferences(i => !_lsubtracted[i]);
                for (int i = 1; i <= _ndecEarly; i++)
                {
                    if (_lsubtracted[i]) continue;
                    _sub.Subtract(dd, _earlyCref[i]!, _f1Save[i], _xdtSave[i], true);
                }
                Tock("sub50", tq);
            }

            int ifa = nfa, ifb = nfb;
            int npass = ndepth == 1 ? 2 : 3;
            for (int ipass = 1; ipass <= npass; ipass++)
            {
                bool newdat = true;
                float syncmin = ndepth <= 2 ? 2.1f : 1.3f;
                int imetric = 1;
                if (ipass == 2) imetric = 2;
                else if (ipass == 3)
                {
                    imetric = 2;
                    if (ndecodes == 0) continue;
                }
                var o = new Ft8bOptions
                {
                    QsoProgress = nqso, RxFrequencyHz = nfqso, TxFrequencyHz = nftx, Depth = ndepth, Nzhsym = nzhsym,
                    ApOn = lft8apon, ApCqOnly = false, ApWidth = 75, Nagain = nagain, Contest = ncontest, Metric = imetric,
                    MyCall = mycall12, HisCall = hiscall12,
                };
                long ts = Tick();
                int ncand = _sync8.Run(dd, ref ifa, ref ifb, syncmin, nfqso, _cand, _sbase);
                Tock("sync8", ts);
                bool parallel = MaxDegreeOfParallelism > 1 && ncand > 1;
                if (parallel)
                {
                    long tp = Tick();
                    SpeculateFt8b(dd, ncand, o);
                    Tock("ft8b", tp);
                }
                for (int icand = 0; icand < ncand; icand++)
                {
                    float sync = _cand[icand].Sync;
                    _sync = sync;
                    float f1 = _cand[icand].FrequencyHz;
                    float xdt = _cand[icand].Dt;
                    float xbase = Xbase(f1);
                    long tb = Tick();
                    Ft8bResult r;
                    float[]? cref = null;
                    if (parallel) r = CommitFt8b(dd, icand, o, ref f1, ref xdt, xbase, out cref);
                    else r = _ft8b.Decode(dd, ref newdat, o, ref f1, ref xdt, xbase, _apsym, _aph10);
                    Tock(parallel ? "ft8b commit" : "ft8b", tb);
                    tb = Tick();
                    if (r.ReachedValid)   // lsubtract
                    {
                        if (cref != null) _sub.Subtract(dd, cref, f1, xdt, false);
                        else _sub.Subtract(dd, r.Tones, f1, xdt, false);
                    }
                    Tock("sub", tb);
                    int nsnr = F.NInt(r.Snr);
                    xdt = xdt - 0.5f;
                    if (r.BadCrc != 0) continue;
                    string msg37 = F.Fix(r.Message, 37);
                    bool ldupe = false;
                    for (int id = 1; id <= ndecodes; id++) if (msg37 == _allMessages[id]) ldupe = true;
                    if (!ldupe)
                    {
                        if (ndecodes >= MAX_EARLY) continue;
                        ndecodes++;
                        _allMessages[ndecodes] = msg37;
                        _f1Save[ndecodes] = f1;
                        _xdtSave[ndecodes] = xdt + 0.5f;
                        Array.Copy(r.Tones, _itoneSave[ndecodes], NN);
                        float qual = 1.0f - (r.HardErrors + r.Dmin) / 60.0f;
                        callback(new Ft8Decode(nsnr, xdt, f1, sync, r.ApType, qual, F.Trim(msg37)));
                        A7Save(jseq, xdt, f1, msg37);
                    }
                }
            }
        }

    L800:
        if (!skipToA7) _ndecEarly = nzhsym < 50 ? ndecodes : 0;

        // a7: messaggi attesi dalle coppie di nominativi decodificate nel periodo precedente
        if (lft8apon && ncontest != 6 && ncontest != 7 && nzhsym == 50 && _ndec[jseq, 0] >= 1)
        {
            long t7 = Tick();
            bool newdat = true;
            int nz = Math.Min(_ndec[jseq, 0], MAXDEC);
            for (int i = 1; i <= nz; i++) if (_f0[i, jseq, 0] == -99.0f) { nz = i - 1; break; }   // -99 non viene mai scritto nel ciclo
            bool par = MaxDegreeOfParallelism > 1 && SpeculateA7(dd, jseq, nz);
            for (int i = 1; i <= nz; i++)
            {
                if (_f0[i, jseq, 0] == -98.0f) continue;
                if (F.Index(_msg0[i, jseq, 0], "<") >= 1) continue;
                var (call1, call2, grid4) = A7Calls(_msg0[i, jseq, 0]);
                float xdt = _dt0[i, jseq, 0];
                float f1 = _f0[i, jseq, 0];
                float xbase = A7Xbase(f1);
                A7Result r;
                if (par) r = CommitA7(i, dd, call1, call2, grid4, ref xdt, ref f1, xbase);
                else r = _list.A7d(dd, ref newdat, call1, call2, grid4, ref xdt, ref f1, xbase);
                if (r.HardErrors >= 0)
                {
                    string m = F.Fix(r.Message, 37);
                    int nsnr = (int)r.Snr;
                    if (F.Index(m, F.Trim(hiscall12)) > 0) la8 = false;
                    callback(new Ft8Decode(nsnr, xdt, f1, _sync, 7, 1.0f, F.Trim(m)));
                    A7Save(jseq, xdt, f1, m);
                }
            }
            Tock("a7", t7);
        }

        // a8: messaggi attesi da DxCall alla frequenza RX
        if (lft8apon && ncontest != 6 && ncontest != 7 && nzhsym == 50 && la8 &&
            F.LenTrim(hiscall12) >= 3 && F.LenTrim(hisgrid) >= 4 && ltryA8)
        {
            long t8 = Tick();
            float f1 = nfqso;
            float xdt = 0f, xsnr = 0f, plog = 0f;
            string m = _list.A8d(dd, mycall12, hiscall12, hisgrid, f1, ref xdt, out float fbest, ref xsnr, ref plog);
            if (m.Length > 0 && m[0] != ' ')
            {
                _sync = 10.0f;
                float qual = plog < -147.0f ? 0.16f : 1.0f;
                callback(new Ft8Decode(F.NInt(xsnr), xdt, fbest, 10.0f, 8, qual, m));
                A7Save(jseq, xdt, f1, F.Fix(m, 37));
            }
            Tock("a8", t8);
        }
    }

    private static (string, string, string) A7Calls(string msg37)
    {
        int i1 = F.Index(msg37, " ");
        int i2 = F.Index(F.Sub(msg37, i1 + 1, 37), " ") + i1;
        string call1 = F.Fix(F.Sub(msg37, 1, i1 - 1), 12);
        string call2 = F.Fix(F.Sub(msg37, i1 + 1, i2 - 1), 12);
        string grid4 = F.Sub(msg37, i2 + 1, i2 + 4);
        if (grid4 == "RR73" || grid4.Contains('+') || grid4.Contains('-')) grid4 = "    ";
        return (call1, call2, grid4);
    }

    private float A7Xbase(float f1) => MathF.Pow(10.0f, 0.1f * (_sbase[Math.Max(1, F.NInt(f1 / 3.125f)) - 1] - 40.0f));

    // ------------------------------------------------------------ a7 in parallelo

    private sealed class A7Worker : IDisposable
    {
        public readonly MessagePacker77 Packer = new();
        public readonly Ft8ListDecoder List;
        public A7Worker() => List = new Ft8ListDecoder(Packer);
        public void Dispose() => List.Dispose();
    }

    private sealed class A7Spec
    {
        public A7Result Result;
        public float Xdt, F1;
        public readonly List<Ft8ListDecoder.PackerCall> Log = [];
    }

    private readonly System.Collections.Concurrent.ConcurrentBag<A7Worker> _a7Workers = [];
    private readonly A7Spec[] _a7Spec = Enumerable.Range(0, MAXDEC + 1).Select(_ => new A7Spec()).ToArray();

    /// <summary>
    /// Le chiamate a ft8_a7d del ciclo a7 leggono dd (che nel ciclo non cambia) e il packer:
    /// si calcolano tutte in parallelo con copie del packer, registrando le chiamate a
    /// pack77/unpack77; <see cref="CommitA7"/> le rigioca in ordine e rifa' in sequenza i casi
    /// in cui l'esito differisce. Le voci marcate -98 durante il ciclo vengono saltate al commit.
    /// </summary>
    private bool SpeculateA7(float[] dd, int jseq, int nz)
    {
        var todo = new List<int>();
        for (int i = 1; i <= nz; i++)
            if (_f0[i, jseq, 0] != -98.0f && F.Index(_msg0[i, jseq, 0], "<") < 1) todo.Add(i);
        if (todo.Count < 2) return false;
        _spectrum ??= new Ft8Downsampler();
        _spectrum.ComputeSpectrum(dd);
        Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism },
            () =>
            {
                if (!_a7Workers.TryTake(out var w)) w = new A7Worker();
                w.Packer.CopyFrom(_packer);
                w.List.SharedSpectrum = _spectrum;
                return w;
            },
            (i, _, w) =>
            {
                var sp = _a7Spec[i];
                sp.Log.Clear();
                var (c1, c2, g4) = A7Calls(_msg0[i, jseq, 0]);
                float xdt = _dt0[i, jseq, 0], f1 = _f0[i, jseq, 0];
                bool nd = false;
                w.List.Log = sp.Log;
                sp.Result = w.List.A7d(dd, ref nd, c1, c2, g4, ref xdt, ref f1, A7Xbase(f1));
                w.List.Log = null;
                sp.Xdt = xdt; sp.F1 = f1;
                return w;
            },
            w => _a7Workers.Add(w));
        return true;
    }

    private A7Result CommitA7(int i, float[] dd, string call1, string call2, string grid4, ref float xdt, ref float f1, float xbase)
    {
        var sp = _a7Spec[i];
        _packerSnapshot ??= new MessagePacker77();
        _packerSnapshot.CopyFrom(_packer);
        if (Ft8ListDecoder.Replay(_packer, sp.Log) && !ForceSpeculationMiss)
        {
            xdt = sp.Xdt; f1 = sp.F1;
            return sp.Result;
        }
        _packer.CopyFrom(_packerSnapshot);
        SpeculationMisses++;
        _list.SharedSpectrum = _spectrum;
        try
        {
            bool nd = false;
            return _list.A7d(dd, ref nd, call1, call2, grid4, ref xdt, ref f1, xbase);
        }
        finally { _list.SharedSpectrum = null; }
    }

    private float Xbase(float f1) => MathF.Pow(10.0f, 0.1f * (_sbase[F.NInt(f1 / 3.125f) - 1] - 40.0f));

    // ------------------------------------------------------------ ft8b in parallelo

    /// <summary>Un thread di demodulazione: ft8b con packer proprio, FFT lunga condivisa.</summary>
    private sealed class Ft8bWorker : IDisposable
    {
        public readonly MessagePacker77 Packer = new();
        public readonly Ft8b Ft8b;
        public Ft8bWorker() => Ft8b = new Ft8b(Packer);
        public void Dispose() => Ft8b.Dispose();
    }

    private sealed class Speculation
    {
        public Ft8bResult Result = null!;
        public float F1, Xdt;
        public readonly List<(string C77, string Msg, bool Ok)> Log = [];
        public float[]? Cref;
    }

    private readonly float[]?[] _earlyCref = new float[]?[MAX_EARLY + 1];

    /// <summary>Riferimenti cref delle decodifiche anticipate da sottrarre, calcolati in parallelo.</summary>
    private void PrepareEarlyReferences(Func<int, bool> needed)
    {
        var idx = Enumerable.Range(1, _ndecEarly).Where(needed).ToArray();
        foreach (int i in idx) _earlyCref[i] ??= new float[SignalSubtractor.ReferenceLength];
        Parallel.ForEach(idx, new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism },
            i => SignalSubtractor.GenerateReference(_itoneSave[i], _f1Save[i], _earlyCref[i]!));
    }

    private readonly System.Collections.Concurrent.ConcurrentBag<Ft8bWorker> _workers = [];
    private Ft8Downsampler? _spectrum;
    private Speculation[] _spec = [];
    private MessagePacker77? _packerSnapshot;

    /// <summary>Numero massimo di thread per i moduli parallelizzati (1 = tutto sequenziale).</summary>
    public int MaxDegreeOfParallelism { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Dentro una passata ft8b legge i dati solo tramite la FFT lunga calcolata al primo
    /// candidato (newdat): le sottrazioni fatte nel frattempo non la cambiano. Quindi tutti i
    /// candidati si possono demodulare in parallelo sui dati di inizio passata. L'unico stato
    /// condiviso e' quello di packjt77 (tabelle hash), usato da unpack77: ogni worker usa una
    /// copia e registra le chiamate, che <see cref="CommitFt8b"/> rigioca in ordine.
    /// </summary>
    private void SpeculateFt8b(float[] dd, int ncand, Ft8bOptions o)
    {
        _spectrum ??= new Ft8Downsampler();
        _spectrum.ComputeSpectrum(dd);
        if (_spec.Length < ncand)
            _spec = Enumerable.Range(0, Math.Max(ncand, 2 * _spec.Length)).Select(_ => new Speculation()).ToArray();
        var spec = _spec;
        var cand = _cand;
        Parallel.For(0, ncand, new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism },
            () =>
            {
                if (!_workers.TryTake(out var w)) w = new Ft8bWorker();
                w.Packer.CopyFrom(_packer);
                w.Ft8b.SharedSpectrum = _spectrum;
                return w;
            },
            (icand, _, w) =>
            {
                var s = spec[icand];
                s.Log.Clear();
                float f1 = cand[icand].FrequencyHz, xdt = cand[icand].Dt;
                bool nd = false;
                w.Ft8b.UnpackLog = s.Log;
                s.Result = w.Ft8b.Decode(dd, ref nd, o, ref f1, ref xdt, Xbase(cand[icand].FrequencyHz), _apsym, _aph10);
                w.Ft8b.UnpackLog = null;
                s.F1 = f1; s.Xdt = xdt;
                if (s.Result.ReachedValid)
                {
                    // riferimento per la sottrazione, valido se la speculazione regge
                    s.Cref ??= new float[SignalSubtractor.ReferenceLength];
                    SignalSubtractor.GenerateReference(s.Result.Tones, f1, s.Cref);
                }
                return w;
            },
            w => _workers.Add(w));
    }

    /// <summary>
    /// Applica il risultato speculativo del candidato icand al packer vero, rigiocando in ordine
    /// le chiamate a unpack77. Se un esito differisce (la tabella hash del worker era diversa),
    /// ripristina lo stato e rifa' ft8b in sequenza: il risultato e' quello del codice seriale.
    /// </summary>
    private Ft8bResult CommitFt8b(float[] dd, int icand, Ft8bOptions o, ref float f1, ref float xdt, float xbase, out float[]? cref)
    {
        var s = _spec[icand];
        cref = s.Result.ReachedValid ? s.Cref : null;
        _packer.DxCall = F.Fix(o.HisCall, 12);
        _packer.MyCall = F.Fix(o.MyCall, 12);
        if (s.Log.Count == 0 && !ForceSpeculationMiss)
        {
            f1 = s.F1; xdt = s.Xdt;
            return s.Result;
        }
        _packerSnapshot ??= new MessagePacker77();
        _packerSnapshot.CopyFrom(_packer);
        bool same = true;
        foreach (var e in s.Log)
        {
            string m = _packer.Unpack77(e.C77, 1, out bool ok);
            if (m != e.Msg || ok != e.Ok) { same = false; break; }
        }
        if (same && !ForceSpeculationMiss)
        {
            f1 = s.F1; xdt = s.Xdt;
            return s.Result;
        }
        _packer.CopyFrom(_packerSnapshot);
        SpeculationMisses++;
        cref = null;
        _ft8b.SharedSpectrum = _spectrum;
        try
        {
            bool nd = false;
            return _ft8b.Decode(dd, ref nd, o, ref f1, ref xdt, xbase, _apsym, _aph10);
        }
        finally { _ft8b.SharedSpectrum = null; }
    }

    /// <summary>Candidati rifatti in sequenza perche' la speculazione su unpack77 non reggeva (diagnostica).</summary>
    public int SpeculationMisses { get; private set; }

    /// <summary>Solo per i test: scarta sempre le speculazioni e rifa' tutto in sequenza.</summary>
    internal bool ForceSpeculationMiss { get; set; }

    /// <summary>ft8_a7_save(jseq, dt, f, msg): registra la decodifica nella tabella a7 del periodo.</summary>
    private void A7Save(int j, float dt, float f, string msg)
    {
        if (F.Index(msg, "/") >= 1 || F.Index(msg, "<") >= 1) return;
        var w = new string[20];
        msg = F.Fix(msg, 37);
        int nwords = MessagePacker77.Split77(ref msg, w);
        if (nwords < 1) return;
        if (F.Sub(w[1], 1, 3) == "CQ_") return;

        _ndec[j, 1]++;
        int i = _ndec[j, 1];
        if (i > MAXDEC) return;
        _dt0[i, j, 1] = dt;
        _f0[i, j, 1] = f;
        string m = F.Trim(w[1]) + " " + F.Trim(w[2]);
        if (F.Sub(w[1], 1, 3) == "CQ " && F.LenTrim(w[2]) <= 2) m = "CQ " + F.Trim(w[2]) + " " + F.Trim(w[3]);
        if (IsGrid4(F.Sub(w[nwords], 1, 4))) m = F.Trim(m) + " " + F.Trim(w[nwords]);
        string m37 = F.Fix(m, 37);
        MessagePacker77.Split77(ref m37, w);
        _msg0[i, j, 1] = F.Fix(m37, 37);

        // Una trasmissione "call_1 call_2" alla stessa frequenza nel periodo precedente e' gia'
        // stata decodificata e sottratta: non usarla per a7.
        string key = " " + F.Trim(w[2]);
        for (int q = 1; q <= Math.Min(_ndec[j, 0], MAXDEC); q++)
        {
            if (_f0[q, j, 0] <= -98.0f) continue;
            int i2 = F.Index(_msg0[q, j, 0], key);
            if (MathF.Abs(f - _f0[q, j, 0]) <= 3.0f && i2 >= 3) _f0[q, j, 0] = -98.0f;
        }
    }

    private static bool IsGrid4(string g4) =>
        F.LenTrim(g4) == 4 && g4[0] >= 'A' && g4[0] <= 'R' && g4[1] >= 'A' && g4[1] <= 'R' &&
        g4[2] >= '0' && g4[2] <= '9' && g4[3] >= '0' && g4[3] <= '9';

    private static string Call(string? s, int max)
    {
        s = (s ?? "").Trim().ToUpperInvariant();
        return F.Fix(s.Length > max ? s[..max] : s, max);
    }

    public void Dispose()
    {
        _sync8.Dispose();
        _ft8b.Dispose();
        _sub.Dispose();
        _list.Dispose();
        _spectrum?.Dispose();
        while (_workers.TryTake(out var w)) w.Dispose();
        while (_a7Workers.TryTake(out var w7)) w7.Dispose();
    }
}
