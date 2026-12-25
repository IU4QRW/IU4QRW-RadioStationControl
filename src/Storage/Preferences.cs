using System.Text.Json.Serialization;

namespace DualRigControl.Storage;

/// <summary>Che cosa fare quando c'è una versione nuova.</summary>
public enum UpdateMode
{
    /// <summary>Solo avvisare (di base).</summary>
    Notify,
    /// <summary>Scaricare da soli e chiedere se installare.</summary>
    DownloadThenAsk,
    /// <summary>Scaricare e installare da soli.</summary>
    Automatic,
}

/// <summary>Le scelte valide per tutto il programma, sia come stazione base sia come stazione remota.</summary>
public sealed class Preferences
{
    public const string FileName = "preferenze.json";

    /// <summary>«it» (di base) o «en».</summary>
    public string Language { get; set; } = "it";
    public bool CheckUpdatesAtStartup { get; set; } = true;
    public UpdateMode UpdateMode { get; set; } = UpdateMode.Notify;
    /// <summary>Anche le versioni beta. Di base spento: solo le versioni stabili (verificate).</summary>
    public bool IncludeBetaVersions { get; set; }
    /// <summary>La persona ha scelto da sé se ricevere le beta. Finché no, e finché su GitHub non c'è nessuna versione stabile, le beta vengono proposte lo stesso.</summary>
    public bool IncludeBetaChosen { get; set; }
    public string UpdateRepository { get; set; } = Update.UpdateService.DefaultRepository;
    /// <summary>Scorta (ms) dell'ascolto di una stazione remota, da 100 a 1000: più è alta, meno interruzioni con la rete irregolare e più ritardo.</summary>
    public int RemoteAudioReserveMs { get; set; } = 300;
    /// <summary>Quando il programma ha cercato l'ultima volta una versione nuova (ora universale), per far vedere che i controlli periodici avvengono.</summary>
    public DateTime? LastUpdateCheckUtc { get; set; }

    /// <summary>Le scelte possibili per ogni quante ore la stazione remota cerca una versione nuova (0 = solo all'avvio).</summary>
    public static readonly int[] UpdateCheckHoursChoices = { 0, 1, 2, 3, 6, 12, 24, 48 };
    public const int DefaultUpdateCheckHours = 6;

    /// <summary>Ogni quante ore la stazione remota, sempre accesa, cerca una versione nuova; 0 = solo all'avvio.</summary>
    public int UpdateCheckHours { get; set; } = DefaultUpdateCheckHours;

    /// <summary>La scelta della 1.12, letta solo per riportarla in <see cref="UpdateMode"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InstallUpdatesAutomatically { get; set; }

    public static Preferences Load() => Migrate(Store.Load<Preferences>(FileName) ?? new Preferences());

    public static Preferences Migrate(Preferences preferences)
    {
        if (preferences.InstallUpdatesAutomatically) preferences.UpdateMode = UpdateMode.Automatic;
        preferences.InstallUpdatesAutomatically = false;
        // Un valore che non è fra le scelte (file modificato a mano) torna a quello di base: mai meno di un'ora.
        if (!UpdateCheckHoursChoices.Contains(preferences.UpdateCheckHours)) preferences.UpdateCheckHours = DefaultUpdateCheckHours;
        // L'archivio proposto dalla 1.12 non è mai stato pubblicato.
        if (preferences.UpdateRepository == "IU4QRW/IU4QRW-RadioStationControl-public")
            preferences.UpdateRepository = Update.UpdateService.DefaultRepository;
        return preferences;
    }

    public bool Save() => Store.Save(FileName, this);
}
