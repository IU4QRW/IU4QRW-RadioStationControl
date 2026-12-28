using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DualRigControl.Storage;

public sealed class CwMacro
{
    public string Label { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>Una porta CAT ausiliaria, a disposizione di un altro programma.</summary>
public sealed class CatPortSettings
{
    /// <summary>Descrizione libera, per riconoscere la porta.</summary>
    public string Program { get; set; } = "";
    /// <summary>La COM che il programma esterno deve scegliere ("" per le porte di altri strumenti).</summary>
    public string ProgramPort { get; set; } = "";
    /// <summary>La porta aperta da questa app (l'altra estremità va al programma esterno).</summary>
    public string Port { get; set; } = "";
    /// <summary>38400 baud e eco attiva sono i valori predefiniti.</summary>
    public int BaudRate { get; set; } = 38400;
    public bool Echo { get; set; } = true;
    public bool Enabled { get; set; }
}

/// <summary>La scheda «Log4OM»: le porte CAT su cui un programma legge frequenza e modo della radio selezionata.</summary>
public sealed class FollowSettings
{
    public List<CatPortSettings> CatPorts { get; set; } = new();
    /// <summary>
    /// Il server TCI che segue la radio selezionata (Log4OM: «CAT Engine» TCIProtocol): acceso, e la porta. Di base 40100:
    /// la 50001 proposta da Log4OM è usata da AnyDesk.
    /// </summary>
    public bool TciEnabled { get; set; } = true;
    public int TciPort { get; set; } = DefaultTciPort;

    public const int DefaultTciPort = 40100;
}

public sealed class RadioSettings : IStationAddress
{
    // Radio collegata via USB a una stazione remota (Port = "STAZIONE").
    public string StationHost { get; set; } = "";
    public string StationUser { get; set; } = Remote.RemoteProtocol.DefaultUser;
    public int StationPort { get; set; } = Remote.RemoteProtocol.DefaultPort;
    public string StationSecret { get; set; } = "";
    public string StationDevice { get; set; } = "";
    public List<CatPortSettings> CatPorts { get; set; } = new();
    /// <summary>I programmi esterni possono mandare la radio in trasmissione.</summary>
    public bool CatAllowPtt { get; set; } = true;
    /// <summary>"" = simulatore (demo), "LAN" = rete, altrimenti nome della porta COM.</summary>
    public string Port { get; set; } = "";
    // Collegamento di rete
    public string NetHost { get; set; } = "";
    public int NetPort { get; set; } = 50001;
    /// <summary>Porte CI-V (seriale) e audio; 0 = le due successive a quella di controllo.</summary>
    public int NetCivPort { get; set; }
    public int NetAudioPort { get; set; }
    public string NetUser { get; set; } = "";
    /// <summary>Password protetta con DPAPI: leggibile solo dallo stesso utente Windows su questo PC.</summary>
    public string NetSecret { get; set; } = "";
    public string AudioOutput { get; set; } = "";
    public string AudioInput { get; set; } = "";
    public int RxVolume { get; set; } = 80;
    public int MicGain { get; set; } = 100;
    public bool RxMuted { get; set; }
    /// <summary>Silenzia da solo l'audio di questa radio quando la sua scheda non è quella aperta.</summary>
    public bool AutoMuteUnselected { get; set; }
    /// <summary>Si usano altoparlante e microfono della radio, non quelli del PC: l'audio del PC non si ascolta e il microfono del PC non va in aria (di base no).</summary>
    public bool UseRadioAudio { get; set; }
    /// <summary>Registrazione automatica dell'audio ricevuto quando c'è segnale (di base no) e la sua soglia (0-100).</summary>
    public bool RecordAuto { get; set; }
    public int RecordThreshold { get; set; } = 30;
    /// <summary>Modi digitali: cavi virtuali e server TCI (di base spenti).</summary>
    public Digital.DigitalSettings Digital { get; set; } = new();
    /// <summary>Chiudendo il programma la radio viene spenta (di base no).</summary>
    public bool PowerOffOnExit { get; set; }
    /// <summary>Con il cavo USB: imposta da solo nel menu della radio l'audio USB e alla fine rimette le voci com'erano (di base no).</summary>
    public bool AutoMenuAudio { get; set; }
    /// <summary>Alla chiusura (o scollegandosi) il menu della radio torna al microfono della radio (MOD Input = MIC), qualunque cosa ci fosse prima. Di base acceso.</summary>
    public bool MicOnExit { get; set; } = true;
    /// <summary>Le schede audio USB della radio (collegata con il cavo USB): da dove arriva l'audio ricevuto e dove va la voce.</summary>
    public string UsbAudioInput { get; set; } = "";
    public string UsbAudioOutput { get; set; } = "";
    public int FromRadioLevel { get; set; } = 100;
    public int ToRadioLevel { get; set; } = 50;
    public int BaudRate { get; set; } = 115200;
    public int Address { get; set; }
    /// <summary>Modello per cui valgono queste impostazioni: se cambia, l'indirizzo torna quello previsto.</summary>
    public string Model { get; set; } = "";
    public bool AutoConnect { get; set; } = true;
    /// <summary>Passo in Hz; 0 = automatico secondo il modo.</summary>
    public int TuneStep { get; set; }
    public bool PeakHold { get; set; }
    public int Averaging { get; set; } = 1;
    public string Palette { get; set; } = "Classico";
    public double SpectrumRatio { get; set; } = 0.36;
    public bool SingleClickTunes { get; set; }
    public Dictionary<string, long> LastFrequency { get; set; } = new();
    public Dictionary<string, int> LastMode { get; set; } = new();
    public List<CwMacro> CwMacros { get; set; } = new();
}

/// <summary>La gestione dell'antenna Ultrabeam.</summary>
public sealed class AntennaSettings : IStationAddress
{
    // Centralina collegata a una stazione remota (Port = "STAZIONE").
    public string StationHost { get; set; } = "";
    public string StationUser { get; set; } = Remote.RemoteProtocol.DefaultUser;
    public int StationPort { get; set; } = Remote.RemoteProtocol.DefaultPort;
    public string StationSecret { get; set; } = "";
    public string StationDevice { get; set; } = "";
    /// <summary>«no» = non usata, "" = simulata, altrimenti la porta COM della centralina.</summary>
    public string Port { get; set; } = "no";
    /// <summary>La radio collegata all'antenna: "7300", "9700" oppure "" (solo comandi a mano).</summary>
    public string Radio { get; set; } = "7300";
    public bool Follow { get; set; }
    /// <summary>Differenza di frequenza (kHz) oltre la quale l'antenna si sposta da sola.</summary>
    public int StepKHz { get; set; } = 10;
    public int MinKHz { get; set; } = 6900;
    public int MaxKHz { get; set; } = 54000;
    public bool BlockTransmit { get; set; } = true;
    /// <summary>Chiudendo il programma ritira gli elementi (di base no: l'antenna non si muove da sola).</summary>
    public bool RetractOnExit { get; set; }
    /// <summary>Collega la centralina da sola all'avvio del programma (come il pulsante «Auto» delle altre schede).</summary>
    public bool AutoConnect { get; set; } = true;
}

/// <summary>Una direzione preferita del rotore.</summary>
public sealed class RotorPreset
{
    public string Name { get; set; } = "";
    public int Degrees { get; set; }
}

/// <summary>Come si raggiunge un apparato che non ha una rete propria.</summary>
public enum LinkKind
{
    /// <summary>Porta COM (USB) di questo PC.</summary>
    Com,
    /// <summary>Collegato a un PC con la «Stazione remota».</summary>
    Station,
    /// <summary>Apparato simulato, per provare.</summary>
    Demo,
    /// <summary>Direttamente in rete (il controller del rotore). In fondo: i numeri salvati non cambiano.</summary>
    Network,
}

/// <summary>Un apparato che si raggiunge anche direttamente in rete.</summary>
public interface INetworkLinkSettings
{
    string NetHost { get; set; }
    int NetPort { get; set; }
}

/// <summary>Le impostazioni di collegamento comuni a FT-991A e rotore.</summary>
public interface ILinkSettings
{
    LinkKind Link { get; set; }
    bool AutoConnect { get; set; }
    string ComPort { get; set; }
    int ComBaud { get; set; }
    string Host { get; set; }
    int Port { get; set; }
    string Secret { get; set; }
}

/// <summary>Una FT-991A.</summary>
public sealed class YaesuSettings : ILinkSettings, IStationAddress
{
    public string RemoteDevice { get; set; } = "";
    string IStationAddress.StationHost { get => Host; set => Host = value; }
    int IStationAddress.StationPort { get => Port; set => Port = value; }
    string IStationAddress.StationSecret { get => Secret; set => Secret = value; }
    string IStationAddress.StationDevice { get => RemoteDevice; set => RemoteDevice = value; }
    public string User { get; set; } = Remote.RemoteProtocol.DefaultUser;
    string IStationAddress.StationUser { get => User; set => User = value; }
    /// <summary>Porte CAT per altri programmi (Log4OM, WSJT-X…).</summary>
    public List<CatPortSettings> CatPorts { get; set; } = new();
    public bool CatAllowPtt { get; set; } = true;

    public LinkKind Link { get; set; } = LinkKind.Com;
    public bool AutoConnect { get; set; }
    // Porta COM di questo PC (porta «Enhanced» della radio) e sua scheda audio USB.
    public string ComPort { get; set; } = "";
    public int ComBaud { get; set; } = Remote.YaesuCat.DefaultBaudRate;
    public bool ComRts { get; set; }
    public string RadioInput { get; set; } = "";
    public string RadioOutput { get; set; } = "";
    public int FromRadioLevel { get; set; } = 100;
    public int ToRadioLevel { get; set; } = 50;
    /// <summary>
    /// Con la radio su questo PC: collegandosi il programma imposta da solo, nel menu della radio, l'ingresso e la porta
    /// audio USB per il modo in uso, e scollegandosi (o chiudendo) rimette com'erano le voci che ha cambiato. Di base no.
    /// </summary>
    public bool AutoUsbAudio { get; set; }
    // Stazione remota.
    public string Host { get; set; } = "";
    public int Port { get; set; } = Remote.RemoteProtocol.DefaultPort;
    /// <summary>Password della stazione, protetta con DPAPI.</summary>
    public string Secret { get; set; } = "";
    // Altoparlanti e microfono dell'operatore.
    public string AudioOutput { get; set; } = "";
    public string AudioInput { get; set; } = "";
    public int RxVolume { get; set; } = 80;
    public int MicGain { get; set; } = 100;
    public bool RxMuted { get; set; }
    /// <summary>Silenzia da solo l'audio di questa radio quando la sua scheda non è quella aperta.</summary>
    public bool AutoMuteUnselected { get; set; }
    /// <summary>Si usano altoparlante e microfono della radio, non quelli del PC: l'audio del PC non si ascolta e il microfono del PC non va in aria (di base no).</summary>
    public bool UseRadioAudio { get; set; }
    /// <summary>Registrazione automatica dell'audio ricevuto quando c'è segnale (di base no) e la sua soglia (0-100).</summary>
    public bool RecordAuto { get; set; }
    public int RecordThreshold { get; set; } = 30;
    /// <summary>Modi digitali: cavi virtuali e server TCI (di base spenti).</summary>
    public Digital.DigitalSettings Digital { get; set; } = new();
    /// <summary>Chiudendo il programma la radio viene spenta (di base no).</summary>
    public bool PowerOffOnExit { get; set; }
    /// <summary>Alla chiusura (o scollegandosi) il menu della radio torna al microfono della radio (SSB, AM e FM), qualunque cosa ci fosse prima. Di base acceso.</summary>
    public bool MicOnExit { get; set; } = true;
    /// <summary>Passo di sintonia in Hz.</summary>
    public int TuneStep { get; set; } = 100;
    /// <summary>Usato solo per leggere le impostazioni della versione 1.1 (il rotore ora è un dispositivo).</summary>
    public List<RotorPreset>? Presets { get; set; }
}

/// <summary>Un rotore con protocollo Yaesu GS-232.</summary>
public sealed class RotorSettings : ILinkSettings, IStationAddress, INetworkLinkSettings
{
    /// <summary>Indirizzo del controller in rete (collegamento diretto).</summary>
    public string NetHost { get; set; } = "";
    public int NetPort { get; set; } = Remote.RotorWeb.DefaultPort;
    public string RemoteDevice { get; set; } = "";
    string IStationAddress.StationHost { get => Host; set => Host = value; }
    int IStationAddress.StationPort { get => Port; set => Port = value; }
    string IStationAddress.StationSecret { get => Secret; set => Secret = value; }
    string IStationAddress.StationDevice { get => RemoteDevice; set => RemoteDevice = value; }
    public string User { get; set; } = Remote.RemoteProtocol.DefaultUser;
    string IStationAddress.StationUser { get => User; set => User = value; }

    public LinkKind Link { get; set; } = LinkKind.Com;
    public bool AutoConnect { get; set; }
    public string ComPort { get; set; } = "";
    public int ComBaud { get; set; } = Remote.Gs232.StationBaudRate;
    public string Host { get; set; } = "";
    public int Port { get; set; } = Remote.RemoteProtocol.DefaultPort;
    public string Secret { get; set; } = "";
    /// <summary>Null finché l'elenco non viene modificato: valgono le direzioni di esempio.</summary>
    public List<RotorPreset>? Presets { get; set; }
    /// <summary>La direzione di parcheggio dell'antenna; null finché non è impostata.</summary>
    public int? ParkDegrees { get; set; }
    /// <summary>Chiudendo il programma il rotore va nella posizione di parcheggio (di base no).</summary>
    public bool ParkOnExit { get; set; }
    /// <summary>Log4OM comanda questo rotore (l'app risponde al posto di PstRotator); di base no.</summary>
    public bool Log4OmEnabled { get; set; }
    /// <summary>La porta UDP per Log4OM; 0 = quella proposta.</summary>
    public int Log4OmPort { get; set; }
    /// <summary>Gli id delle radio associate a questo rotore: nella loro scheda compare il widget di puntamento.</summary>
    public List<string> RadioIds { get; set; } = new();
    /// <summary>Dove si trova l'antenna di questo rotore, per la mappa: un locator o «latitudine, longitudine».</summary>
    public string Position { get; set; } = "";
    /// <summary>Lo zoom della mappa: raggio in km (0 = il mondo intero).</summary>
    public double MapRangeKm { get; set; }
}

/// <summary>Un apparato condiviso dalla stazione remota.</summary>
public sealed class SharedDeviceSettings
{
    public string Id { get; set; } = "";
    public DeviceKind Kind { get; set; }
    public string Name { get; set; } = "";
    /// <summary>"" = non scelta, "sim" = simulato, altrimenti la porta COM.</summary>
    public string Port { get; set; } = "";
    public int Baud { get; set; }
    /// <summary>Indirizzo CI-V (radio Icom).</summary>
    public int CivAddress { get; set; }
    /// <summary>RTS alto (solo FT-991A, e solo se la radio lo richiede).</summary>
    public bool Rts { get; set; }
    /// <summary>FT-991A: porta «Standard» per il PTT con RTS/DTR. "" = trovata da sola, "off" = solo CAT.</summary>
    public string PttPort { get; set; } = "";
    /// <summary>
    /// FT-991A: mentre la base è collegata l'audio USB del modo in uso si imposta da solo nel menu, e torna
    /// com'era quando si scollega.
    /// </summary>
    public bool AutoUsbAudio { get; set; } = true;
    /// <summary>Scheda audio USB della radio: ricezione (ingresso) e trasmissione (uscita).</summary>
    public string AudioInput { get; set; } = "";
    public string AudioOutput { get; set; } = "";
    public int FromRadioLevel { get; set; } = 100;
    public int ToRadioLevel { get; set; } = 50;
    public bool AllowTransmit { get; set; } = true;
}

/// <summary>Lato PC remoto (file stazione.json).</summary>
public sealed class StationSettings
{
    /// <summary>Null solo nelle impostazioni delle versioni 1.1 e 1.2.</summary>
    public List<SharedDeviceSettings>? Devices { get; set; }
    public int TcpPort { get; set; } = Remote.RemoteProtocol.DefaultPort;
    /// <summary>La password unica delle versioni fino alla 1.13: diventa quella dell'utente «operatore».</summary>
    public string Secret { get; set; } = "";
    public List<StationUserSettings> Users { get; set; } = new();
    public int TxTimeoutSeconds { get; set; } = 180;
    /// <summary>Avvia la stazione appena si apre il programma.</summary>
    public bool AutoStart { get; set; }

    // Versioni 1.1 e 1.2 (una FT-991A e un rotore): si leggono per convertirle, poi si tolgono.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CatPort { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CatBaud { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CatRts { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RotatorPort { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RotatorBaud { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RadioInput { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RadioOutput { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FromRadioLevel { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ToRadioLevel { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AllowTransmit { get; set; }
}

/// <summary>Come si usa questo PC.</summary>
public sealed class ModeSettings
{
    /// <summary>«base» (da qui opera l'operatore) o «remota» (qui sono collegati gli apparati).</summary>
    public string Mode { get; set; } = "";
}

/// <summary>Dove si trova un apparato che sta su una stazione remota.</summary>
public interface IStationAddress
{
    string StationHost { get; set; }
    int StationPort { get; set; }
    string StationSecret { get; set; }
    /// <summary>L'identificativo dell'apparato sulla stazione ("" = l'unico del suo tipo).</summary>
    string StationDevice { get; set; }
    /// <summary>Il nome utente con cui collegarsi alla stazione (dalla 1.14).</summary>
    string StationUser { get; set; }
}

/// <summary>Un utente della stazione remota (file stazione.json).</summary>
public sealed class StationUserSettings
{
    public string Name { get; set; } = "";
    /// <summary>Password protetta con DPAPI.</summary>
    public string Secret { get; set; } = "";
    /// <summary>Accesso completo (può trasmettere e muovere rotore e antenna); spento = sola ricezione.</summary>
    public bool FullAccess { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>Password protette con DPAPI: leggibili solo dallo stesso utente Windows su questo PC.</summary>
public static class Secrets
{
    public static string Protect(string text) => string.IsNullOrEmpty(text)
        ? ""
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));

    public static string Unprotect(string secret)
    {
        if (secret.Length == 0) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(secret), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "";
        }
    }
}

/// <summary>La manopola VFO CrowPanel collegata via USB al PC della stazione base.</summary>
public sealed class KnobSettings
{
    public bool Enabled { get; set; }
    /// <summary>"" = la prima porta USB di Espressif trovata.</summary>
    public string Port { get; set; } = "";
    /// <summary>Girando in fretta ogni scatto vale più passi. Spento all'inizio: uno scatto, un passo.</summary>
    public bool Acceleration { get; set; }
    /// <summary>Il modello di manopola: «128» (CrowPanel 1,28") o «146» (CrowPanel 1,46"). Il firmware lo dichiara da solo.</summary>
    public string Model { get; set; } = "128";
}

public sealed class AppSettings
{
    /// <summary>I dispositivi configurati, uno per scheda. Null solo nelle impostazioni fino alla versione 1.1.</summary>
    public List<DeviceSettings>? Devices { get; set; }

    /// <summary>Distingue questa stazione base: una stazione remota ne accetta una alla volta.</summary>
    public string BaseId { get; set; } = "";

    /// <summary>La manopola CrowPanel, accessorio facoltativo.</summary>
    public KnobSettings Knob { get; set; } = new();

    // Impostazioni fino alla versione 1.1 (una sola radio per tipo): si leggono per convertirle, poi si tolgono.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public YaesuSettings? Ft991 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AntennaSettings? Antenna { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RadioSettings? Ic7300 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RadioSettings? Ic9700 { get; set; }

    public int SelectedTab { get; set; }
    public double Width { get; set; } = 1500;
    public double Height { get; set; } = 940;
    public bool Maximized { get; set; }
    public double MemoryPanelHeight { get; set; } = 250;
    /// <summary>Sicurezza: ritorno in ricezione dopo questi secondi di trasmissione (0 = mai).</summary>
    public int TxTimeoutSeconds { get; set; } = 180;
}

public sealed class PcMemory
{
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public long FrequencyHz { get; set; }
    public int Mode { get; set; } = 1;
    public int Filter { get; set; } = 1;
    public bool DataMode { get; set; }
    public int Duplex { get; set; }
    public long OffsetHz { get; set; }
    public int ToneType { get; set; }
    public double ToneHz { get; set; } = 88.5;
    public string Notes { get; set; } = "";
    /// <summary>Squelch, filtri, shift e le altre impostazioni salvate con la sintonia; null nelle memorie vecchie.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? Settings { get; set; }
}

/// <summary>Salvataggio in %AppData%\DualRigControl. In modalità controllo non scrive nulla.</summary>
public static class Store
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static bool ReadOnly { get; set; }

    /// <summary>Se impostata, i dati vengono letti e scritti qui (usata dalle prove).</summary>
    public static string? FolderOverride { get; set; }

    public static string Folder => FolderOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DualRigControl");

    private static string PathOf(string name) => Path.Combine(Folder, name);

    public static T? Load<T>(string name) where T : class
    {
        var path = PathOf(name);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Il file illeggibile viene messo da parte, mai sovrascritto in silenzio.
            if (!ReadOnly)
                try { File.Copy(path, path + ".illeggibile", true); }
                catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            return null;
        }
    }

    public static bool Save<T>(string name, T value)
    {
        if (ReadOnly) return true;
        try
        {
            Directory.CreateDirectory(Folder);
            var temporary = PathOf(name + ".tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Options));
            File.Move(temporary, PathOf(name), true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Esportazione e importazione CSV (separatore ';', adatto a Excel in italiano).</summary>
public static class MemoryCsv
{
    private const string Header = "Nome;Gruppo;FrequenzaHz;Modo;Filtro;Dati;Duplex;OffsetHz;TipoTono;TonoHz;Note;Impostazioni";

    public static void Export(string path, IEnumerable<PcMemory> memories, Func<int, string> modeName)
    {
        var text = new StringBuilder(Header).AppendLine();
        foreach (var m in memories)
        {
            text.AppendLine(string.Join(';',
                Quote(m.Name), Quote(m.Group), m.FrequencyHz, modeName(m.Mode), m.Filter, m.DataMode ? 1 : 0,
                m.Duplex, m.OffsetHz, m.ToneType, m.ToneHz.ToString("0.0", CultureInfo.InvariantCulture), Quote(m.Notes),
                string.Join(' ', m.Settings?.Select(p => $"{p.Key}={p.Value.ToString(CultureInfo.InvariantCulture)}") ?? Enumerable.Empty<string>())));
        }
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(true));
    }

    public static List<PcMemory> Import(string path, Func<string, int?> modeCode)
    {
        var result = new List<PcMemory>();
        foreach (var line in File.ReadAllLines(path).Skip(1))
        {
            var f = Split(line);
            if (f.Count < 4 || !long.TryParse(f[2], out var hz) || modeCode(f[3]) is not { } mode) continue;
            int Int(int i, int fallback) => i < f.Count && int.TryParse(f[i], out var v) ? v : fallback;
            var tone = 88.5;
            if (f.Count > 9 && double.TryParse(f[9].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) tone = t;
            result.Add(new PcMemory
            {
                Name = f[0], Group = f[1], FrequencyHz = hz, Mode = mode, Filter = Int(4, 1), DataMode = Int(5, 0) != 0,
                Duplex = Int(6, 0), OffsetHz = Int(7, 0), ToneType = Int(8, 0), ToneHz = tone,
                Notes = f.Count > 10 ? f[10] : "", Settings = f.Count > 11 ? ReadSettings(f[11]) : null,
            });
        }
        return result;
    }

    /// <summary>La colonna «Impostazioni»: coppie chiave=valore separate da spazi.</summary>
    private static Dictionary<string, int>? ReadSettings(string text)
    {
        var result = new Dictionary<string, int>();
        foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals > 0 && int.TryParse(part.AsSpan(equals + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                result[part[..equals]] = value;
        }
        return result.Count == 0 ? null : result;
    }

    private static string Quote(string value) =>
        value.IndexOfAny(new[] { ';', '"', '\n', '\r' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"").Replace('\r', ' ').Replace('\n', ' ') + "\"";

    private static List<string> Split(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c != '"') current.Append(c);
                else if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ';') { fields.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        fields.Add(current.ToString());
        return fields;
    }
}
