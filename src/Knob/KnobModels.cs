using DualRigControl.Localization;

namespace DualRigControl.Knob;

/// <summary>
/// Una manopola VFO che il programma sa usare: marca, modello e componenti. Per aggiungerne un'altra basta un
/// nuovo elemento in <see cref="KnobModels.Supported"/> (e il suo firmware, che parla lo stesso protocollo «K1»).
/// </summary>
public sealed record KnobModel(string Id, string Brand, string Name, string ProductCode, Func<string> Details)
{
    /// <summary>Come si chiama nel selettore.</summary>
    public override string ToString() => Name;

    /// <summary>Le righe che descrivono il modello nella finestra Manopola.</summary>
    public string Describe() =>
        L.F($"Marca: {Brand}") + "\n" + L.F($"Modello: {Name}") + "\n" + L.F($"Nome del prodotto: {ProductCode}") + "\n" + Details();
}

public static class KnobModels
{
    /// <summary>Il CrowPanel da 1,28" (il primo supportato). Il suo codice, «128», è anche quello che il firmware dichiara.</summary>
    public static readonly KnobModel CrowPanel128 = new(
        Id: "128",
        Brand: "Elecrow",
        Name: "CrowPanel 1.28\" HMI ESP32 Rotary Display",
        ProductCode: "CrowPanel 1.28inch-HMI ESP32 Rotary",
        Details: () =>
            L.T("Microcontrollore: ESP32-S3 con 16 MB di flash e USB nativa (identificativo Espressif 303A).") + "\n" +
            L.T("Schermo: rotondo da 1,28\", 240×240, controller GC9A01, con cinque LED RGB.") + "\n" +
            L.T("Tocco: capacitivo, controller CST816D.") + "\n" +
            L.T("Encoder: EC3501 C15H30P3 con pulsante: uno scatto fisico = un passo di sintonia.") + "\n" +
            L.T("Collegamento: cavo USB-C. Il programma carica da solo il firmware (versione qui sotto).") + "\n" +
            L.T("Configurazione: già pronta, il firmware incluso è scritto per questo modello."));

    /// <summary>
    /// Il CrowPanel da 1,46": stessa scheda (stessi collegamenti), schermo più grande e otto LED. Dati dal repository
    /// pubblico di Elecrow. Il firmware è lo stesso sorgente, compilato per questo modello.
    /// </summary>
    public static readonly KnobModel CrowPanel146 = new(
        Id: "146",
        Brand: "Elecrow",
        Name: "CrowPanel 1.46\" HMI ESP32 Rotary Display",
        ProductCode: "CrowPanel 1.46inch-HMI ESP32 Rotary Display",
        Details: () =>
            L.T("Microcontrollore: ESP32-S3R8 con 16 MB di flash, 8 MB di PSRAM e USB nativa (identificativo Espressif 303A).") + "\n" +
            L.T("Schermo: rotondo da 1,46\", 360×360, IPS, controller ST77961, con otto LED RGB.") + "\n" +
            L.T("Tocco: capacitivo, controller CST816T.") + "\n" +
            L.T("Encoder con pulsante (Elecrow non ne indica il modello): il programma impara da solo il livello di riposo.") + "\n" +
            L.T("Collegamento: cavo USB-C. Il programma carica da solo il firmware (versione qui sotto).") + "\n" +
            L.T("Configurazione: scegli questo modello qui sopra. Non provata con la manopola vera: se la sintonia non va bene, usa «Registra la manopola»."));

    /// <summary>I modelli noti: aggiungerne uno qui lo rende riconosciuto e descritto dal programma.</summary>
    public static readonly IReadOnlyList<KnobModel> Supported = [CrowPanel128, CrowPanel146];

    /// <summary>Il modello con questo codice («128», «146»), o null.</summary>
    public static KnobModel? Find(string? id) => Supported.FirstOrDefault(m => m.Id == id);

    /// <summary>Il testo per la finestra: i modelli supportati e come si aggiungerebbero altri.</summary>
    public static string Describe() =>
        string.Join("\n\n", Supported.Select(model => model.Describe())) + "\n\n" + OtherModelsNote();

    private static string OtherModelsNote() =>
        L.T("Altre marche o modelli non sono ancora supportati: il programma parla con la manopola con semplici righe di testo («K1 …») sulla porta USB, quindi un nuovo modello richiede soltanto il suo firmware e una nuova voce in questo elenco.");
}
