using System.Globalization;
using Ft8Decoder.Codec;

namespace Ft8Decoder;

/// <summary>Fase del QSO, come i messaggi Tx1..Tx6 di WSJT-X.</summary>
public enum Ft8QsoState
{
    /// <summary>Fermo: non trasmette.</summary>
    Idle,
    /// <summary>Aspetta di sentire il corrispondente per sapere in che periodo trasmette.</summary>
    Hunting,
    /// <summary>Tx6: CQ.</summary>
    CallingCq,
    /// <summary>Tx1: chiama il corrispondente con il locatore.</summary>
    Replying,
    /// <summary>Tx2: rapporto.</summary>
    Report,
    /// <summary>Tx3: R + rapporto.</summary>
    RogerReport,
    /// <summary>Tx4: RR73 (o RRR).</summary>
    Rogers,
    /// <summary>Tx5: 73.</summary>
    SignOff,
}

/// <summary>Un QSO completato, da registrare nel log.</summary>
public sealed record Ft8QsoLog(string DxCall, string? DxGrid, int ReportSent, int? ReportReceived,
                               DateTime StartUtc, DateTime EndUtc, float TxFrequencyHz, float DxFrequencyHz);

/// <summary>Cosa trasmettere nel prossimo periodo.</summary>
public sealed record Ft8TxRequest(string Message, string Step, Ft8Slot Slot, DateTime PeriodStartUtc);

/// <summary>Tipo di un messaggio FT8 standard, per la sequenza del QSO.</summary>
public enum Ft8MessageKind { Other, Cq, Call, Report, RogerReport, Rrr, Rr73, SeventyThree }

/// <summary>Messaggio standard scomposto: destinatario, mittente, contenuto.</summary>
public readonly record struct Ft8ParsedMessage(Ft8MessageKind Kind, string To, string From, string? Grid, int Report)
{
    /// <summary>
    /// Scompone un messaggio decodificato. Riconosce CQ (anche "CQ DX", "CQ POTA"...), chiamate con
    /// locatore, rapporti, R+rapporto, RRR, RR73 e 73. I nominativi tra &lt;&gt; (hash) perdono le parentesi.
    /// </summary>
    public static Ft8ParsedMessage Parse(string message)
    {
        var t = message.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        static string C(string s) => s.Trim('<', '>');
        if (t.Length == 0) return default;
        if (t[0] == "CQ")
        {
            return t.Length switch
            {
                2 => new(Ft8MessageKind.Cq, "CQ", C(t[1]), null, 0),
                3 when IsGrid(t[2]) => new(Ft8MessageKind.Cq, "CQ", C(t[1]), t[2], 0),
                3 => new(Ft8MessageKind.Cq, "CQ", C(t[2]), null, 0),
                4 => new(Ft8MessageKind.Cq, "CQ", C(t[2]), IsGrid(t[3]) ? t[3] : null, 0),
                _ => default,
            };
        }
        if (t.Length is < 2 or > 3 || t[0].EndsWith(';') || t[1].EndsWith(';')) return default;
        string to = C(t[0]), from = C(t[1]);
        if (t.Length == 2) return new(Ft8MessageKind.Call, to, from, null, 0);
        string x = t[2];
        if (x == "RRR") return new(Ft8MessageKind.Rrr, to, from, null, 0);
        if (x == "RR73") return new(Ft8MessageKind.Rr73, to, from, null, 0);
        if (x == "73") return new(Ft8MessageKind.SeventyThree, to, from, null, 0);
        if (IsGrid(x)) return new(Ft8MessageKind.Call, to, from, x, 0);
        if (TryReport(x, out int r)) return new(Ft8MessageKind.Report, to, from, null, r);
        if (x.Length == 4 && x[0] == 'R' && TryReport(x[1..], out r)) return new(Ft8MessageKind.RogerReport, to, from, null, r);
        return new(Ft8MessageKind.Other, to, from, null, 0);
    }

    /// <summary>Locatore di 4 caratteri (RR73 escluso, come in WSJT-X).</summary>
    public static bool IsGrid(string s) =>
        s.Length == 4 && s != "RR73" && s[0] is >= 'A' and <= 'R' && s[1] is >= 'A' and <= 'R' && char.IsAsciiDigit(s[2]) && char.IsAsciiDigit(s[3]);

    private static bool TryReport(string s, out int r)
    {
        r = 0;
        return s.Length == 3 && s[0] is '+' or '-' && char.IsAsciiDigit(s[1]) && char.IsAsciiDigit(s[2]) &&
               int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out r);
    }
}

/// <summary>
/// Sequenza automatica del QSO FT8, come "Auto Seq" di WSJT-X: dai messaggi ricevuti sceglie il
/// prossimo da trasmettere (Tx1..Tx6), tiene il conto delle ripetizioni e segnala i QSO completati.
/// Non usa audio ne' radio: <see cref="OnDecode"/> riceve le decodifiche, <see cref="Next"/> va chiamato
/// all'inizio di ogni periodo e restituisce il messaggio da trasmettere (o null).
/// </summary>
public sealed class Ft8QsoSequencer
{
    private readonly object _lock = new();
    private readonly List<(Ft8ParsedMessage Msg, int Snr, float Freq)> _callers = [];
    private (Ft8ParsedMessage Msg, int Snr, float Freq, DateTime Period)? _dxMsg;
    private DateTime? _lastTxPeriod;
    private int _repeats;
    private bool _logged, _fromCq, _finished;
    private int? _sentReport, _rcvdReport;
    private DateTime _startUtc;

    public Ft8QsoSequencer(string myCall, string myGrid)
    {
        MyCall = myCall.Trim().ToUpperInvariant();
        MyGrid = myGrid.Trim().ToUpperInvariant() is { Length: >= 4 } g ? g[..4] : "";
        if (MyCall.Length == 0) throw new ArgumentException("nominativo mancante", nameof(myCall));
    }

    /// <summary>Modo (durata dei periodi); in FT4 WSJT-X usa sempre RR73.</summary>
    public DigitalMode Mode { get; init; }

    /// <summary>Q65: periodo T/R in secondi (0 = 60 s).</summary>
    public int TrPeriod { get; init; }

    public string MyCall { get; }
    public string MyGrid { get; }

    /// <summary>Tx4 = RR73 (predefinito) oppure RRR, che si ripete finche' non arriva 73.</summary>
    public bool UseRR73 { get; set; } = true;

    /// <summary>
    /// Il rapporto da mandare scelto dall'operatore (il «Rapporto» di WSJT-X); null = quello misurato sul segnale ricevuto.
    /// </summary>
    public int? ReportOverride { get; set; }

    /// <summary>Trasmissioni uguali senza risposta prima di rinunciare (come il limite di WSJT-X).</summary>
    public int MaxRepeats { get; set; } = 5;

    /// <summary>Dopo un QSO nato da un CQ si torna a chiamare CQ.</summary>
    public bool ContinueCq { get; set; } = true;

    /// <summary>Frequenza audio di trasmissione (Hz), solo per il log.</summary>
    public float TxFrequencyHz { get; set; } = 1500;

    public Ft8QsoState State { get; private set; }
    public string? DxCall { get; private set; }
    public string? DxGrid { get; private set; }
    public float? DxFrequencyHz { get; private set; }

    /// <summary>Periodo in cui si trasmette (null finche' non e' noto).</summary>
    public Ft8Slot? Slot { get; private set; }

    /// <summary>Stato del QSO 0..5 per la decodifica AP (Ft8DecodeOptions.QsoProgress).</summary>
    public int QsoProgress => State switch
    {
        Ft8QsoState.Replying => 1,
        Ft8QsoState.Report => 2,
        Ft8QsoState.RogerReport => 3,
        Ft8QsoState.Rogers => 4,
        Ft8QsoState.SignOff => 5,
        _ => 0,
    };

    /// <summary>QSO completato: rapporti scambiati (come il "Log QSO" di WSJT-X).</summary>
    public event Action<Ft8QsoLog>? QsoLogged;

    /// <summary>Messaggi informativi (nuovo corrispondente, rinuncia...).</summary>
    public event Action<string>? Info;

    // ------------------------------------------------------------------ comandi

    /// <summary>Chiama CQ nel periodo indicato e risponde a chi chiama.</summary>
    public void CallCq(Ft8Slot slot)
    {
        lock (_lock)
        {
            Reset();
            Slot = slot;
            _fromCq = true;
            State = Ft8QsoState.CallingCq;
        }
    }

    /// <summary>
    /// Chiama una stazione (Tx1). Se <paramref name="slot"/> e' null si aspetta di sentirla per
    /// trasmettere nel periodo opposto al suo.
    /// </summary>
    public void Call(string dxCall, Ft8Slot? slot = null, string? dxGrid = null)
    {
        lock (_lock)
        {
            Reset();
            DxCall = dxCall.Trim().ToUpperInvariant();
            DxGrid = dxGrid;
            Slot = slot;
            State = slot == null ? Ft8QsoState.Hunting : Ft8QsoState.Replying;
            _startUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Risponde a un CQ decodificato (come il doppio clic di WSJT-X).</summary>
    public bool AnswerCq(DateTime periodStartUtc, Ft8Decode cq)
    {
        var p = Ft8ParsedMessage.Parse(cq.Message);
        if (p.Kind != Ft8MessageKind.Cq || p.From == MyCall) return false;
        Call(p.From, Opposite(Ft8Period.SlotOf(periodStartUtc, Mode, TrPeriod)), p.Grid);
        lock (_lock) DxFrequencyHz = cq.FrequencyHz;
        return true;
    }

    /// <summary>Ferma la sequenza (non trasmette piu').</summary>
    public void Stop()
    {
        lock (_lock) { Reset(); }
    }

    private void Reset()
    {
        State = Ft8QsoState.Idle;
        DxCall = DxGrid = null;
        DxFrequencyHz = null;
        Slot = null;
        _callers.Clear();
        _dxMsg = null;
        _lastTxPeriod = null;
        _repeats = 0;
        _logged = _fromCq = false;
        _sentReport = _rcvdReport = null;
    }

    private static Ft8Slot Opposite(Ft8Slot s) => s == Ft8Slot.Even ? Ft8Slot.Odd : Ft8Slot.Even;

    // ------------------------------------------------------------------ ricezione

    /// <summary>Una decodifica del periodo che inizia a <paramref name="periodStartUtc"/>.</summary>
    public void OnDecode(DateTime periodStartUtc, Ft8Decode d)
    {
        var p = Ft8ParsedMessage.Parse(d.Message);
        if (p.Kind == Ft8MessageKind.Other || p.From.Length == 0 || p.From == MyCall) return;
        lock (_lock)
        {
            var slot = Ft8Period.SlotOf(periodStartUtc, Mode, TrPeriod);
            if (State == Ft8QsoState.Hunting && p.From == DxCall)
            {
                Slot = Opposite(slot);
                DxGrid ??= p.Grid;
                DxFrequencyHz = d.FrequencyHz;
                State = Ft8QsoState.Replying;
                Info?.Invoke($"{DxCall} sentito nel periodo {(slot == Ft8Slot.Even ? "pari" : "dispari")}: lo chiamo");
            }
            if (Slot == null || slot == Slot) return;               // periodo nostro (o sequenza ferma)
            if (p.To != MyCall) return;
            if (State == Ft8QsoState.CallingCq)
            {
                if (p.Kind is Ft8MessageKind.Call or Ft8MessageKind.Report) _callers.Add((p, d.Snr, d.FrequencyHz));
                return;
            }
            if (DxCall != null && p.From == DxCall)
            {
                // a parita' di periodo vale il messaggio piu' avanzato nel QSO
                if (_dxMsg is not { } old || old.Period != periodStartUtc || Rank(p.Kind) >= Rank(old.Msg.Kind))
                    _dxMsg = (p, d.Snr, d.FrequencyHz, periodStartUtc);
            }
        }
    }

    private static int Rank(Ft8MessageKind k) => k switch
    {
        Ft8MessageKind.Call => 1,
        Ft8MessageKind.Report => 2,
        Ft8MessageKind.RogerReport => 3,
        Ft8MessageKind.Rrr or Ft8MessageKind.Rr73 => 4,
        Ft8MessageKind.SeventyThree => 5,
        _ => 0,
    };

    // ------------------------------------------------------------------ trasmissione

    /// <summary>
    /// Da chiamare all'inizio di ogni periodo (dopo le decodifiche del periodo precedente): restituisce
    /// il messaggio da trasmettere in quel periodo, o null.
    /// </summary>
    public Ft8TxRequest? Next(DateTime periodStartUtc)
    {
        lock (_lock)
        {
            if (State is Ft8QsoState.Idle or Ft8QsoState.Hunting || Slot != Ft8Period.SlotOf(periodStartUtc, Mode, TrPeriod)) return null;
            var prevPeriod = periodStartUtc.AddSeconds(-Ft8Period.PeriodSeconds(Mode, TrPeriod));
            bool heard = false, advanced = false;

            if (State == Ft8QsoState.CallingCq && _callers.Count > 0)
            {
                // chi risponde al CQ: il segnale piu' forte (con il rapporto, salta la chiamata)
                var c = _callers.OrderByDescending(x => x.Msg.Kind == Ft8MessageKind.Report).ThenByDescending(x => x.Snr).First();
                DxCall = c.Msg.From;
                DxGrid = c.Msg.Grid;
                DxFrequencyHz = c.Freq;
                _startUtc = periodStartUtc;
                _sentReport = c.Snr;
                if (c.Msg.Kind == Ft8MessageKind.Report) { _rcvdReport = c.Msg.Report; State = Ft8QsoState.RogerReport; }
                else State = Ft8QsoState.Report;
                heard = advanced = true;
                Info?.Invoke($"risponde {DxCall}{(DxGrid != null ? " " + DxGrid : "")} ({c.Snr:+0;-0} dB)" +
                             (_callers.Count > 1 ? $"; altri {_callers.Count - 1} chiamanti in attesa" : ""));
            }
            else if (_dxMsg is { } m && m.Period == prevPeriod)
            {
                DxFrequencyHz = m.Freq;
                var before = State;
                _finished = false;
                heard = Advance(m.Msg, m.Snr, periodStartUtc);
                if (_finished) return Restart(periodStartUtc);   // QSO chiuso dal suo 73
                advanced = State != before;
            }
            _callers.Clear();
            _dxMsg = null;

            if (!advanced && _lastTxPeriod != null)
            {
                // nessuna risposta: con RR73 o 73 gia' trasmessi il QSO e' finito. Se invece il
                // corrispondente ripete il suo messaggio non ci ha sentiti: si ripete il nostro.
                if (!heard && (State == Ft8QsoState.SignOff || (State == Ft8QsoState.Rogers && UseRR73)))
                {
                    Finish(periodStartUtc, gaveUp: false);
                    return Restart(periodStartUtc);
                }
                if (State != Ft8QsoState.CallingCq && ++_repeats >= MaxRepeats)
                {
                    if (State == Ft8QsoState.Rogers) Finish(periodStartUtc, gaveUp: false);   // RRR senza 73: QSO comunque valido
                    else Finish(periodStartUtc, gaveUp: true);
                    return Restart(periodStartUtc);
                }
            }
            else _repeats = 0;

            // Si registra solo con la conferma del corrispondente: RRR o RR73 ricevuto (SignOff), oppure il suo 73
            // o il silenzio dopo il nostro RR73 (vedi Advance e Finish). Trasmettere RR73 non basta.
            if (State == Ft8QsoState.SignOff) Log(periodStartUtc);
            _lastTxPeriod = periodStartUtc;
            return Request(periodStartUtc);
        }
    }

    /// <summary>Applica il messaggio del corrispondente; true se lo stato e' avanzato o il messaggio va rifatto.</summary>
    private bool Advance(Ft8ParsedMessage m, int snr, DateTime now)
    {
        switch (m.Kind)
        {
            case Ft8MessageKind.Call:            // ci chiama (Tx1): rapporto
                if (State <= Ft8QsoState.Report) { _sentReport ??= snr; State = Ft8QsoState.Report; }
                DxGrid ??= m.Grid;
                break;
            case Ft8MessageKind.Report:          // rapporto (Tx2): R + rapporto
                _rcvdReport = m.Report;
                if (State <= Ft8QsoState.RogerReport) { _sentReport ??= snr; State = Ft8QsoState.RogerReport; }
                break;
            case Ft8MessageKind.RogerReport:     // R + rapporto (Tx3): RR73
                _rcvdReport = m.Report;
                _sentReport ??= snr;
                if (State <= Ft8QsoState.Rogers) State = Ft8QsoState.Rogers;
                break;
            case Ft8MessageKind.Rrr:
            case Ft8MessageKind.Rr73:            // RRR / RR73 (Tx4): 73
                _sentReport ??= snr;
                if (State == Ft8QsoState.SignOff) return false;      // 73 gia' trasmesso: fine
                State = Ft8QsoState.SignOff;
                break;
            case Ft8MessageKind.SeventyThree:    // 73: fine, senza trasmettere
                if (State >= Ft8QsoState.RogerReport) { Finish(now, gaveUp: false, logIt: _sentReport != null); return true; }
                return false;
            default:
                return false;                    // CQ o altro: nessuna risposta per noi
        }
        return true;
    }

    private void Log(DateTime now)
    {
        if (_logged || DxCall == null || _sentReport == null) return;
        _logged = true;
        QsoLogged?.Invoke(new Ft8QsoLog(DxCall, DxGrid, ReportOverride ?? _sentReport.Value, _rcvdReport, _startUtc, now.AddSeconds(Ft8Period.PeriodSeconds(Mode, TrPeriod)),
                                        TxFrequencyHz, DxFrequencyHz ?? 0));
    }

    private void Finish(DateTime now, bool gaveUp, bool logIt = true)
    {
        if (gaveUp) Info?.Invoke($"{DxCall ?? "CQ"}: nessuna risposta dopo {MaxRepeats} trasmissioni, rinuncio");
        else if (logIt) Log(now);
        if (!gaveUp) Info?.Invoke($"QSO con {DxCall} terminato");
        var slot = Slot;
        bool cq = _fromCq && ContinueCq;
        Reset();
        _finished = true;
        if (cq) { Slot = slot; _fromCq = true; State = Ft8QsoState.CallingCq; }
    }

    private Ft8TxRequest? Restart(DateTime periodStartUtc)
    {
        if (State != Ft8QsoState.CallingCq) return null;
        _lastTxPeriod = periodStartUtc;
        return Request(periodStartUtc);
    }

    private Ft8TxRequest Request(DateTime periodStartUtc)
    {
        var (msg, step) = Compose(State, DxCall ?? "", _sentReport ?? 0);
        return new Ft8TxRequest(msg, step, Slot!.Value, periodStartUtc);
    }

    /// <summary>I messaggi Tx1..Tx6 come sarebbero trasmessi ora (vuoti se manca il corrispondente), per mostrarli all'operatore.</summary>
    public IReadOnlyList<(string Step, Ft8QsoState State, string Message)> Preview()
    {
        lock (_lock)
        {
            var dx = DxCall ?? "";
            var report = _sentReport ?? _dxMsg?.Snr ?? 0;
            var states = new[]
            {
                Ft8QsoState.Replying, Ft8QsoState.Report, Ft8QsoState.RogerReport,
                Ft8QsoState.Rogers, Ft8QsoState.SignOff, Ft8QsoState.CallingCq,
            };
            return states.Select(s =>
            {
                if (dx.Length == 0 && s != Ft8QsoState.CallingCq) return (StepName(s), s, "");
                var (msg, step) = Compose(s, dx, report);
                return (step, s, msg);
            }).ToList();
        }
    }

    /// <summary>Il nome WSJT-X (Tx1..Tx6) di una fase.</summary>
    public static string StepName(Ft8QsoState state) => state switch
    {
        Ft8QsoState.Replying => "Tx1",
        Ft8QsoState.Report => "Tx2",
        Ft8QsoState.RogerReport => "Tx3",
        Ft8QsoState.Rogers => "Tx4",
        Ft8QsoState.SignOff => "Tx5",
        Ft8QsoState.CallingCq => "Tx6",
        _ => "",
    };

    /// <summary>
    /// L'operatore sceglie a mano la fase da trasmettere (come i pulsanti Tx1..Tx6 di WSJT-X). Serve il corrispondente,
    /// tranne per Tx6 (CQ). Se il periodo non è ancora noto vale <paramref name="slotIfUnknown"/>. La sequenza poi
    /// prosegue da sola da quella fase.
    /// </summary>
    public bool SetStep(Ft8QsoState state, Ft8Slot slotIfUnknown)
    {
        lock (_lock)
        {
            if (state is Ft8QsoState.Idle or Ft8QsoState.Hunting) return false;
            if (state != Ft8QsoState.CallingCq && DxCall == null) return false;
            Slot ??= slotIfUnknown;
            State = state;
            _fromCq = state == Ft8QsoState.CallingCq;
            _repeats = 0;
            _lastTxPeriod = null;
            _callers.Clear();
            _dxMsg = null;
            return true;
        }
    }

    private (string Msg, string Step) Compose(Ft8QsoState state, string dx, int sentReport)
    {
        string me = MyCall;
        sentReport = ReportOverride ?? sentReport;
        static string R(int r) => Math.Clamp(r, -50, 49).ToString("+00;-00", CultureInfo.InvariantCulture);
        bool myStd = IsStandardCall(me);
        bool compound = !myStd || (dx.Length > 0 && !IsStandardCall(dx));
        string grid = myStd ? MyGrid : "";
        // Con un nominativo composto (WSJT-X genStdMsgs): nei messaggi di tipo 4 (Tx1, Tx4, Tx5) il
        // composto va per intero e l'altro tra <>; nei rapporti (tipo 1, Tx2, Tx3) il contrario.
        // Niente locatore.
        string t4 = compound ? (myStd ? $"{dx} <{me}>" : $"<{dx}> {me}") : $"{dx} {me}";
        string t1 = compound ? (myStd ? $"<{dx}> {me}" : $"{dx} <{me}>") : $"{dx} {me}";
        return state switch
        {
            Ft8QsoState.CallingCq => ($"CQ {me} {grid}".TrimEnd(), "Tx6"),
            Ft8QsoState.Replying => (compound ? t4 : $"{t4} {grid}".TrimEnd(), "Tx1"),
            Ft8QsoState.Report => ($"{t1} {R(sentReport)}", "Tx2"),
            Ft8QsoState.RogerReport => ($"{t1} R{R(sentReport)}", "Tx3"),
            Ft8QsoState.Rogers => ($"{t4} {(UseRR73 ? "RR73" : "RRR")}", "Tx4"),
            Ft8QsoState.SignOff => ($"{t4} 73", "Tx5"),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>
    /// Nominativo che entra nei messaggi standard (tipi 1 e 2: anche /P e /R); altrimenti e' un
    /// nominativo composto (PJ4/K1ABC, K1ABC/QRP...) che viaggia nei messaggi di tipo 4 e come hash.
    /// </summary>
    public static bool IsStandardCall(string call)
    {
        call = call.Trim().ToUpperInvariant();
        MessagePacker77.ChkCall(call, out string bc, out bool ok);
        bc = bc.Trim();
        return ok && (call == bc || call == bc + "/P" || call == bc + "/R");
    }
}
