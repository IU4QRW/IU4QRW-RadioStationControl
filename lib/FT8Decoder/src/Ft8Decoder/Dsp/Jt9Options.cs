namespace Ft8Decoder.Dsp;

/// <summary>
/// Parametri del decoder JT9 (quelli che la GUI di WSJT-X passa a symspec e a jt9_decode%decode).
/// I valori predefiniti sono quelli di WSJT-X: JT9A, profondita' 3, decodifica dopo 173 mezzi
/// simboli (49,8 s), finestra "Low sidelobes" (Nuttall) negli spettri.
/// </summary>
public sealed record Jt9Options
{
    /// <summary>Limite inferiore della banda di ricerca (Hz), params%nfa.</summary>
    public int Nfa { get; init; } = 200;
    /// <summary>Limite superiore della banda di ricerca (Hz), params%nfb.</summary>
    public int Nfb { get; init; } = 2700;
    /// <summary>Frequenza di ricezione (Hz), params%nfqso (decodificata per prima, con soglie piu' basse).</summary>
    public int NfQso { get; init; } = 1500;
    /// <summary>Tolleranza intorno a <see cref="NfQso"/> (Hz), params%ntol.</summary>
    public int Ntol { get; init; } = 20;
    /// <summary>Sottomodo: 0 = A (gli altri, B..H, usano decode9w e non sono supportati dal port C#).</summary>
    public int SubMode { get; init; }
    /// <summary>Profondita' 1..3 (limite di cicli del Fano 5000/10000/30000 e soglie).</summary>
    public int Depth { get; init; } = 3;
    /// <summary>"Decode" ripetuto (nagain): limite 100000 e soglie piu' basse, solo sulla frequenza RX.</summary>
    public bool Again { get; init; }
    /// <summary>Mezzi simboli (0,288 s) di dati a cui si decodifica: 173 in WSJT-X, 179 con "Decode at 52 s".</summary>
    public int NHSym { get; init; } = 173;
    /// <summary>Finestra di Nuttall negli spettri di symspec ("Low sidelobes", default di WSJT-X).</summary>
    public bool LowSidelobes { get; init; } = true;
}
