using DualRigControl.Localization;

namespace DualRigControl.Knob;

/// <summary>
/// Una manopola VFO che il programma sa usare: marca, modello e componenti. Per aggiungerne un'altra basta un
/// nuovo elemento in <see cref="KnobModels.Supported"/> (e il suo firmware, che parla lo stesso protocollo «K1»).
/// </summary>
public sealed record KnobModel(string Brand, string Name, string ProductCode, Func<string> Details)
{
    /// <summary>Le righe che descrivono il modello nella finestra Manopola.</summary>
    public string Describe() =>
        L.F($"Marca: {Brand}") + "\n" + L.F($"Modello: {Name}") + "\n" + L.F($"Nome del prodotto: {ProductCode}") + "\n" + Details();
}

public static class KnobModels
{
    /// <summary>L'unico modello oggi supportato (quello per cui è scritto il firmware incluso).</summary>
    public static readonly KnobModel CrowPanel128 = new(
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

    /// <summary>I modelli noti: aggiungerne uno qui lo rende riconosciuto e descritto dal programma.</summary>
    public static readonly IReadOnlyList<KnobModel> Supported = [CrowPanel128];

    /// <summary>Il testo per la finestra: i modelli supportati e come si aggiungerebbero altri.</summary>
    public static string Describe() =>
        string.Join("\n\n", Supported.Select(model => model.Describe())) + "\n\n" + OtherModelsNote();

    private static string OtherModelsNote() =>
        L.T("Altre marche o modelli non sono ancora supportati: il programma parla con la manopola con semplici righe di testo («K1 …») sulla porta USB, quindi un nuovo modello richiede soltanto il suo firmware e una nuova voce in questo elenco.");
}
