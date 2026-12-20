namespace Ft8Decoder.Dsp;

/// <summary>
/// Parametri del decoder JT65 (gli stessi che WSJT-X passa a jt65_decode%decode da decoder.f90).
/// I valori predefiniti sono quelli di WSJT-X in HF: JT65A, profondita' 3, 1000 tentativi del
/// decoder soft Reed-Solomon (nranera 6), senza media, senza "deep search" e senza AP.
/// </summary>
public sealed record Jt65Options
{
    /// <summary>Limite inferiore della banda di ricerca (Hz), params%nfa.</summary>
    public int Nfa { get; init; } = 200;
    /// <summary>Limite superiore della banda di ricerca (Hz), params%nfb.</summary>
    public int Nfb { get; init; } = 2700;
    /// <summary>Frequenza di ricezione (Hz), params%nfqso.</summary>
    public int NfQso { get; init; } = 1270;
    /// <summary>Tolleranza in frequenza (Hz), params%ntol.</summary>
    public int Ntol { get; init; } = 20;
    /// <summary>Sottomodo: 0 = A, 1 = B, 2 = C.</summary>
    public int SubMode { get; init; }
    public int MinSync { get; init; }
    /// <summary>Profondita': bit 0-2 = 1..3; +16 media dei periodi; +32 "deep search" (hint65, CALL3.TXT).</summary>
    public int Depth { get; init; } = 3;
    /// <summary>Tentativi del decoder Franke-Taylor (solo con le funzioni VHF; in HF il decoder usa 100/1000).</summary>
    public int NTrials { get; init; } = 1000;
    public int Aggressive { get; init; } = 4;
    public bool TwoPass { get; init; } = true;
    public bool Again { get; init; }
    public bool ClearAverage { get; init; }
    public float EmeDelay { get; init; }
    /// <summary>params%nexp_decode: +32 decodifica singola sulla frequenza Rx, +64 funzioni VHF/UHF.</summary>
    public int NExpDecode { get; init; }
    public int QsoProgress { get; init; }
    /// <summary>Decodifica a priori (ljt65apon).</summary>
    public bool ApEnabled { get; init; }
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
    public string HisGrid { get; init; } = "";
}
