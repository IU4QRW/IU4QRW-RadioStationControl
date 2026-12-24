using System.Collections.Generic;

namespace DualRigControl.Digital;

/// <summary>Modi digitali di una radio: il pulsante «Modi digitali» e il server TCI.</summary>
public sealed class DigitalSettings
{
    /// <summary>«Modi digitali» acceso: l'audio del PC passa dai cavi virtuali.</summary>
    public bool CablesOn { get; set; }
    /// <summary>Com'era la barra audio prima di accenderlo, per rimetterla.</summary>
    public PreviousAudio? Previous { get; set; }
    public bool TciEnabled { get; set; }
    /// <summary>La porta TCI (0 = quella proposta per il modello).</summary>
    public int TciPort { get; set; }
}

/// <summary>La scheda «Modi digitali» (FT8 e FT4 come WSJT-X): quale radio usare e le scelte dell'operatore.</summary>
public sealed class DigitalModesSettings
{
    /// <summary>L'identificativo del dispositivo (la radio) che la scheda usa; vuoto = nessuna.</summary>
    public string Radio { get; set; } = "";
    /// <summary>FT8 o FT4.</summary>
    public string Mode { get; set; } = "FT8";
    public string MyCall { get; set; } = "";
    public string MyGrid { get; set; } = "";
    /// <summary>Frequenza audio di ricezione e di trasmissione (Hz).</summary>
    public int RxHz { get; set; } = 1500;
    public int TxHz { get; set; } = 1500;
    /// <summary>La decodifica era accesa: si riaccende all'avvio.</summary>
    public bool Monitor { get; set; }
    /// <summary>Trasmette nei periodi pari (:00, :30 in FT8) quando chiama CQ.</summary>
    public bool TxEven { get; set; } = true;
    /// <summary>Dopo un QSO nato da un CQ si torna a chiamare CQ.</summary>
    public bool ContinueCq { get; set; }
    /// <summary>Livello dell'audio trasmesso, da 1 a 100.</summary>
    public int TxLevel { get; set; } = 50;
    /// <summary>Alla scelta di una banda la radio va sulla frequenza dei modi digitali, in USB-D.</summary>
    public bool SetRadio { get; set; } = true;
    /// <summary>Minuti senza risposta dopo i quali la trasmissione si ferma (il «Tx watchdog» di WSJT-X); 0 = mai.</summary>
    public int WatchdogMinutes { get; set; } = 6;
    /// <summary>Anticipo del PTT sull'audio, in millisecondi.</summary>
    public int TxDelayMs { get; set; } = 200;
    /// <summary>La regione IARU (1, 2 o 3): decide le bande e i loro limiti.</summary>
    public int Region { get; set; } = 1;
    /// <summary>Con il doppio clic su un messaggio si va subito in trasmissione; spento, si aspetta «Abilita TX».</summary>
    public bool AutoTx { get; set; } = true;
    /// <summary>FT8 e FT4: con il doppio clic su un messaggio anche la frequenza di trasmissione va su quella del corrispondente. Spento (di base) cambia solo la ricezione.</summary>
    public bool MoveTx { get; set; }
    /// <summary>Ogni QSO registrato va anche a Log4OM (o a un altro registro) con i messaggi UDP di WSJT-X.</summary>
    public bool Log4Om { get; set; }
    public string Log4OmHost { get; set; } = "127.0.0.1";
    public int Log4OmPort { get; set; } = 2237;
    /// <summary>Il waterfall: contrasto e luminosità, da 0 a 100.</summary>
    public int WaterfallContrast { get; set; } = 65;
    public int WaterfallBrightness { get; set; } = 50;
    /// <summary>Per modo (FT8, Q65…): periodo T/R in secondi, sottomodo (0 = A) e tolleranza in frequenza «F Tol» scelti; senza voce, quelli di partenza.</summary>
    public Dictionary<string, int> TrPeriods { get; set; } = new();
    public Dictionary<string, int> SubModes { get; set; } = new();
    public Dictionary<string, int> FTols { get; set; } = new();
    /// <summary>Il rapporto da mandare (il «Rapporto» di WSJT-X); senza valore si manda quello misurato sul segnale.</summary>
    public int? Report { get; set; }
    /// <summary>MSK144: decodifica anche i messaggi brevi (MSK40, «Sh») e quelli fra altre stazioni («SWL»).</summary>
    public bool ShortMessages { get; set; } = true;
    public bool Swl { get; set; }
}

public sealed class PreviousAudio
{
    public string Output { get; set; } = "";
    public string Input { get; set; } = "";
    public bool Muted { get; set; }
    public bool AutoMute { get; set; }
    public bool RadioAudio { get; set; }
    public int MicGain { get; set; } = 100;
}
