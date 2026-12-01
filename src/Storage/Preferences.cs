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
    public string UpdateRepository { get; set; } = Update.UpdateService.DefaultRepository;

    /// <summary>La scelta della 1.12, letta solo per riportarla in <see cref="UpdateMode"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InstallUpdatesAutomatically { get; set; }

    public static Preferences Load() => Migrate(Store.Load<Preferences>(FileName) ?? new Preferences());

    public static Preferences Migrate(Preferences preferences)
    {
        if (preferences.InstallUpdatesAutomatically) preferences.UpdateMode = UpdateMode.Automatic;
        preferences.InstallUpdatesAutomatically = false;
        // L'archivio proposto dalla 1.12 non è mai stato pubblicato.
        if (preferences.UpdateRepository == "IU4QRW/IU4QRW-RadioStationControl-public")
            preferences.UpdateRepository = Update.UpdateService.DefaultRepository;
        return preferences;
    }

    public bool Save() => Store.Save(FileName, this);
}
