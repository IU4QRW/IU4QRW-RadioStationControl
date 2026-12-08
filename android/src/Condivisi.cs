namespace DualRigControl.Storage;

/// <summary>
/// Le poche preferenze che il codice condiviso con Windows si aspetta: sul telefono l'app è in italiano.
/// </summary>
public sealed class Preferences
{
    public string Language { get; set; } = "it";

    public static Preferences Load() => new();
}
