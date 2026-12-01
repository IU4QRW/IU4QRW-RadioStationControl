using System.Text.Json;
using System.Text.RegularExpressions;

namespace DualRigControl.Update;

/// <summary>
/// Il file «ultima-versione.json» che «Crea installer.cmd» scrive nella cartella «download» accanto
/// all'installer. Ogni valore è controllato: da qui dipende ciò che il programma scarica ed esegue.
/// </summary>
public sealed record UpdateManifest(Version Version, string FileName, long Size, string Sha256, string NotesItalian, string NotesEnglish)
{
    public const string ManifestName = "ultima-versione.json";
    public const int MaxManifestBytes = 64 * 1024;
    public const long MaxInstallerBytes = 200L * 1024 * 1024;

    /// <summary>L'unico nome accettato per l'installer di una versione.</summary>
    public static string InstallerName(Version version) => $"IU4QRW-RadioStationControl-{version.ToString(3)}-Setup.exe";

    /// <summary>Null se il contenuto non è quello atteso.</summary>
    public static UpdateManifest? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
            var number = Text("version");
            if (!Regex.IsMatch(number, @"^\d{1,4}\.\d{1,4}\.\d{1,4}$") || !System.Version.TryParse(number, out var version)) return null;
            var file = Text("file");
            if (!string.Equals(file, InstallerName(version), StringComparison.Ordinal)) return null;
            if (!root.TryGetProperty("size", out var sizeValue) || !sizeValue.TryGetInt64(out var size) ||
                size <= 0 || size > MaxInstallerBytes) return null;
            var sha = Text("sha256").ToLowerInvariant();
            if (!Regex.IsMatch(sha, "^[0-9a-f]{64}$")) return null;
            string Note(string language) =>
                root.TryGetProperty("notes", out var notes) && notes.ValueKind == JsonValueKind.Object &&
                notes.TryGetProperty(language, out var note) && note.ValueKind == JsonValueKind.String
                    ? Short(note.GetString() ?? "") : "";
            return new UpdateManifest(version, file, size, sha, Note("it"), Note("en"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Short(string text) => text.Length > 2000 ? text[..2000] + "…" : text.Trim();
}
