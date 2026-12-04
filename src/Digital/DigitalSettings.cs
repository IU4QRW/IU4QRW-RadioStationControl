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

public sealed class PreviousAudio
{
    public string Output { get; set; } = "";
    public string Input { get; set; } = "";
    public bool Muted { get; set; }
    public bool AutoMute { get; set; }
    public bool RadioAudio { get; set; }
    public int MicGain { get; set; } = 100;
}
