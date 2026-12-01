using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using DualRigControl.Storage;

namespace DualRigControl.Localization;

/// <summary>
/// Le lingue del programma. I testi nel codice sono in italiano (la lingua di base) e fanno da chiave: in
/// inglese si cercano in «en.json». Lo strumento «strumenti/Traduzioni» controlla che non ne manchi nessuno.
/// La lingua si legge una volta all'avvio: per cambiarla si riapre il programma.
/// </summary>
public static class L
{
    public const string Italian = "it";
    public const string English = "en";

    private static IReadOnlyDictionary<string, string>? _english;

    public static string Language { get; private set; } = Initial(System.Environment.GetCommandLineArgs());

    public static bool IsEnglish => Language == English;

    /// <summary>
    /// «--lingua en» sulla riga di comando, altrimenti la scelta salvata. Prove automatiche e immagini di
    /// controllo partono sempre in italiano e non leggono le preferenze della persona.
    /// </summary>
    private static string Initial(string[] arguments)
    {
        var index = System.Array.IndexOf(arguments, "--lingua");
        if (index >= 0 && index + 1 < arguments.Length) return arguments[index + 1] == English ? English : Italian;
        if (arguments.Contains("--selftest") || arguments.Contains("--screenshot")) return Italian;
        return Preferences.Load().Language == English ? English : Italian;
    }

    /// <summary>Per le prove: cambia lingua per i testi creati da qui in poi.</summary>
    public static void Use(string language) => Language = language == English ? English : Italian;

    /// <summary>Le traduzioni in inglese: testo italiano → testo inglese.</summary>
    public static IReadOnlyDictionary<string, string> EnglishTexts => _english ??= Load("lingue/en.json");

    private static IReadOnlyDictionary<string, string> Load(string resource)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("Traduzioni non incluse nel programma: " + resource);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new Dictionary<string, string>();
    }

    /// <summary>Il testo nella lingua scelta; se manca la traduzione, resta in italiano.</summary>
    public static string T(string italian) =>
        Language == English && EnglishTexts.TryGetValue(italian, out var english) ? english : italian;

    /// <summary>Come <see cref="T"/>, per i testi con valori dentro (<c>L.F($"Canale {numero}")</c>).</summary>
    public static string F(System.FormattableString text) =>
        Language == English && EnglishTexts.TryGetValue(text.Format, out var english)
            ? string.Format(CultureInfo.CurrentCulture, english, text.GetArguments())
            : text.ToString(CultureInfo.CurrentCulture);

    /// <summary>
    /// Segna un testo italiano che è anche un valore salvato nelle impostazioni: non cambia, si traduce solo
    /// quando si mostra (con <see cref="TranslateConverter"/> o <see cref="T"/>).
    /// </summary>
    public static string N(string identifier) => identifier;
}
