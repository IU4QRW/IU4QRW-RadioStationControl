namespace Ft8Decoder;

/// <summary>Modo digitale WSJT-X.</summary>
public enum DigitalMode
{
    /// <summary>FT8: periodi di 15 s, 79 simboli da 0,16 s.</summary>
    Ft8,
    /// <summary>FT4: periodi di 7,5 s, 103 simboli (piu' 2 di rampa) da 0,048 s.</summary>
    Ft4,
    /// <summary>Q65: periodi di 15, 30, 60, 120 o 300 s, 85 simboli a 65 toni, sottomodi A..E.</summary>
    Q65,
    /// <summary>FST4: periodi da 15 a 1800 s, 160 simboli a 4 toni, LDPC(240,101) con CRC24.</summary>
    Fst4,
    /// <summary>FST4W: come FST4 (periodi da 120 s) con messaggi WSPR a 50 bit, LDPC(240,74).</summary>
    Fst4W,
    /// <summary>WSPR: periodi di 120 s, 162 simboli a 4 toni da 8192/12000 s, codice convoluzionale K=32 (Fano/OSD).</summary>
    Wspr,
    /// <summary>JT65: periodi di 60 s, 126 simboli a 65 toni da 4096/11025 s, Reed-Solomon (63,12); sottomodi A, B, C.</summary>
    Jt65,
    /// <summary>JT9: periodi di 60 s, 85 simboli a 9 toni da 6912/12000 s, codice convoluzionale K=32 (Fano); solo JT9A.</summary>
    Jt9,
    /// <summary>MSK144: meteor scatter, periodi di 5/10/15/30 s, frame di 72 ms ripetuti (144 bit, LDPC 128/90);
    /// decodifica continua ogni 0,3 s. Messaggi brevi MSK40 ("&lt;CALL1 CALL2&gt; R+03").</summary>
    Msk144,
    /// <summary>JT4: periodi di 60 s, 206 simboli a 4 toni da 2520/11025 s, sottomodi A..G (4,375 Hz x 1..72);
    /// codice convoluzionale K = 32 con Fano, messaggi da 72 bit come JT65/JT9. Un solo segnale per periodo.</summary>
    Jt4,
}

/// <summary>Un messaggio FT8 decodificato.</summary>
/// <param name="Snr">SNR stimato in dB (banda di riferimento 2500 Hz).</param>
/// <param name="Dt">Scostamento temporale in secondi.</param>
/// <param name="FrequencyHz">Frequenza audio del tono 0.</param>
/// <param name="Sync">Metrica di sincronizzazione del candidato.</param>
/// <param name="ApType">0 = decodifica pura; 1..6 = ipotesi a priori; 7 = a7; 8 = a8.</param>
/// <param name="Quality">0..1 (1 - (errori hard + dmin)/60).</param>
/// <param name="Message">Testo del messaggio (max 37 caratteri).</param>
public readonly record struct Ft8Decode(int Snr, float Dt, float FrequencyHz, float Sync, int ApType, float Quality, string Message)
{
    public override string ToString() =>
        $"{Snr,3} {Dt,5:0.0} {FrequencyHz,5:0} {(ApType > 0 ? $"a{ApType}" : "  ")}  {Message}";
}

/// <summary>Un messaggio Q65 decodificato.</summary>
/// <param name="Snr">SNR stimato in dB (banda di riferimento 2500 Hz).</param>
/// <param name="SyncSnr">SNR relativo della curva di sincronismo (snr1).</param>
/// <param name="Dt">Scostamento temporale in secondi.</param>
/// <param name="FrequencyHz">Frequenza audio del tono di sincronismo.</param>
/// <param name="DecodeType">idec: 0 senza AP, 1..6 tipo AP, 3 anche lista "q3", 5 lista con deriva.</param>
/// <param name="NUsed">Periodi mediati (1 = periodo singolo).</param>
/// <param name="Message">Testo del messaggio (max 37 caratteri).</param>
public readonly record struct Q65Decode(int Snr, float SyncSnr, float Dt, float FrequencyHz, int DecodeType, int NUsed, string Message)
{
    /// <summary>Indicatore WSJT-X: "q" + idec (+ periodi mediati se >= 2).</summary>
    public string Flags => DecodeType < 0 ? "" : "q" + DecodeType + (NUsed >= 2 ? NUsed.ToString() : "");

    public override string ToString() =>
        $"{Snr,3} {Dt,5:0.0} {FrequencyHz,5:0}  {Message,-37} {Flags}";
}

/// <summary>Un messaggio FST4 o FST4W decodificato.</summary>
/// <param name="Snr">SNR stimato in dB (banda di riferimento 2500 Hz).</param>
/// <param name="Dt">Scostamento temporale in secondi.</param>
/// <param name="FrequencyHz">Frequenza audio del tono 0.</param>
/// <param name="ApType">0 senza AP, 1..6 tipo di ipotesi a priori (solo FST4).</param>
/// <param name="Quality">Sempre 0 in WSJT-X 3.0.2: con AP la riga riceve '?'.</param>
/// <param name="Message">Testo del messaggio (max 37 caratteri).</param>
public readonly record struct Fst4Decode(int Snr, float Dt, float FrequencyHz, int ApType, float Quality, string Message)
{
    /// <summary>Testo come nella Band Activity di WSJT-X: con AP e qualita' &lt; 0,17 la colonna 37 diventa '?'.</summary>
    public string DisplayMessage => ApType != 0 && Quality < 0.17f ? Message.PadRight(36)[..36] + "?" : Message;

    public override string ToString() =>
        $"{Snr,3} {Dt,5:0.0} {FrequencyHz,5:0} `  {DisplayMessage,-37} {(ApType > 0 ? $"a{ApType}" : "")}";
}

/// <summary>Parametri di decodifica (equivalenti alle impostazioni di WSJT-X).</summary>
public sealed record Ft8DecodeOptions
{
    /// <summary>Frequenza RX (Hz): priorita' e finestra AP.</summary>
    public int RxFrequencyHz { get; init; } = 1500;
    public int MinFrequencyHz { get; init; } = 200;
    public int MaxFrequencyHz { get; init; } = 4000;
    /// <summary>1 = Fast, 2 = Normal, 3 = Deep.</summary>
    public int Depth { get; init; } = 3;
    /// <summary>Decodifica a priori (AP, a7, a8).</summary>
    public bool EnableAp { get; init; } = true;
    /// <summary>Stato del QSO 0..5 (CALLING, REPLYING, REPORT, ROGER_REPORT, ROGERS, SIGNOFF).</summary>
    public int QsoProgress { get; init; }
    public string MyCall { get; init; } = "";
    public string HisCall { get; init; } = "";
    public string HisGrid { get; init; } = "";
}
