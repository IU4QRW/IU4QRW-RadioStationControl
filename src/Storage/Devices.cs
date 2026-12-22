using System.IO;
using DualRigControl.Localization;

namespace DualRigControl.Storage;

// Nelle impostazioni i tipi sono salvati come numeri: i nuovi si aggiungono solo in fondo.
public enum DeviceKind { Ic9700, Ic7300Mk2, Ic7300, Ft991a, Ultrabeam, Rotator, Ic705, Ic7760, DigitalModes, Log4OmFollow }

/// <summary>Un dispositivo configurato: ha la sua scheda, il suo nome e le sue impostazioni.</summary>
public sealed class DeviceSettings
{
    public string Id { get; set; } = "";
    public DeviceKind Kind { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Nome dei file di dati del dispositivo (memorie sul PC).</summary>
    public string DataKey { get; set; } = "";
    // Solo quello del tipo giusto è presente.
    public RadioSettings? Radio { get; set; }
    public YaesuSettings? Yaesu { get; set; }
    public AntennaSettings? Antenna { get; set; }
    public RotorSettings? Rotor { get; set; }
    public Digital.DigitalModesSettings? DigitalModes { get; set; }
    public FollowSettings? Follow { get; set; }
}

public sealed record DeviceKindInfo(DeviceKind Kind, string Title, string DefaultName, string DataKey, string Connections)
{
    public override string ToString() => $"{Title} — {Connections}";
}

/// <summary>Stazione base o stazione remota: la scelta resta salvata in modo.json.</summary>
public static class AppMode
{
    public const string Base = "base";
    public const string Station = "remota";
    public const string FileName = "modo.json";

    /// <summary>
    /// La modalità da usare: quella chiesta all'avvio, altrimenti quella salvata; chi usava già il programma
    /// resta com'era. Null se bisogna chiederla.
    /// </summary>
    public static string? Decide(string[] arguments)
    {
        if (arguments.Contains("--stazione")) return Station;
        if (arguments.Contains("--base")) return Base;
        if (Store.Load<ModeSettings>(FileName)?.Mode is Base or Station) return Store.Load<ModeSettings>(FileName)!.Mode;
        if (File.Exists(Path.Combine(Store.Folder, "impostazioni.json"))) return Base;
        return File.Exists(Path.Combine(Store.Folder, "stazione.json")) ? Station : null;
    }

    public static void Remember(string mode) => Store.Save(FileName, new ModeSettings { Mode = mode });
}

/// <summary>L'elenco dei tipi di dispositivo e come se ne aggiunge uno.</summary>
public static class DeviceCatalog
{
    public static readonly IReadOnlyList<DeviceKindInfo> Kinds = new DeviceKindInfo[]
    {
        new(DeviceKind.Ic9700, "Icom IC-9700", "IC-9700", "ic9700", L.T("porta COM o rete")),
        // «ic7300» è il nome dei dati della MK2 dalle prime versioni: non si cambia.
        new(DeviceKind.Ic7300Mk2, "Icom IC-7300MK2", "IC-7300MK2", "ic7300", L.T("porta COM o rete")),
        new(DeviceKind.Ic7300, "Icom IC-7300", "IC-7300", "ic7300old", L.T("porta COM")),
        new(DeviceKind.Ic705, "Icom IC-705", "IC-705", "ic705", L.T("porta COM o rete Wi-Fi")),
        new(DeviceKind.Ic7760, "Icom IC-7760", "IC-7760", "ic7760", L.T("porta COM o rete")),
        new(DeviceKind.Ft991a, "Yaesu FT-991A", "FT-991A", "ft991a", L.T("porta COM")),
        new(DeviceKind.Ultrabeam, L.T("Antenna Ultrabeam (RCU-06)"), L.T("Antenna"), "ultrabeam", L.T("porta COM")),
        new(DeviceKind.Rotator, L.T("Rotore (Yaesu GS-232 o RemoteQTH)"), L.T("Rotore"), "rotore", L.T("porta COM o rete")),
        new(DeviceKind.DigitalModes, L.T("Modi digitali (FT8, FT4, JT65, MSK144…, come WSJT-X)"), L.T("Modi digitali"), "digitali", L.T("usa una radio già configurata")),
        new(DeviceKind.Log4OmFollow, L.T("Log4OM segue la radio selezionata (porta CAT virtuale)"), "Log4OM", "log4om", L.T("frequenza e modo della radio della scheda aperta")),
    };

    /// <summary>I tipi che una stazione remota può condividere: gli apparati veri, non le schede del programma.</summary>
    public static IReadOnlyList<DeviceKindInfo> SharableKinds { get; } =
        Kinds.Where(k => k.Kind is not (DeviceKind.DigitalModes or DeviceKind.Log4OmFollow)).ToArray();

    public static DeviceKindInfo Info(DeviceKind kind) => Kinds.First(k => k.Kind == kind);

    /// <summary>Un dispositivo nuovo, con nome e file di dati che non si sovrappongono a quelli presenti.</summary>
    public static DeviceSettings Create(DeviceKind kind, IReadOnlyCollection<DeviceSettings> existing)
    {
        var info = Info(kind);
        string Free(string wanted, string separator, Func<DeviceSettings, string> used)
        {
            var value = wanted;
            for (var number = 2; existing.Any(d => string.Equals(used(d), value, StringComparison.OrdinalIgnoreCase)); number++)
                value = wanted + separator + number;
            return value;
        }

        var device = new DeviceSettings
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Kind = kind,
            Name = Free(info.DefaultName, " ", d => d.Name),
            // Togliendo un dispositivo e rimettendolo, ritrova le sue memorie.
            DataKey = Free(info.DataKey, "-", d => d.DataKey),
        };
        Complete(device);
        return device;
    }

    /// <summary>Garantisce che ci siano le impostazioni del tipo giusto.</summary>
    public static void Complete(DeviceSettings device)
    {
        switch (device.Kind)
        {
            case DeviceKind.Ft991a: device.Yaesu ??= new YaesuSettings(); break;
            case DeviceKind.Ultrabeam: device.Antenna ??= new AntennaSettings { Radio = "" }; break;
            case DeviceKind.Rotator: device.Rotor ??= new RotorSettings(); break;
            case DeviceKind.DigitalModes: device.DigitalModes ??= new Digital.DigitalModesSettings(); break;
            case DeviceKind.Log4OmFollow: device.Follow ??= new FollowSettings(); break;
            default: device.Radio ??= new RadioSettings(); break;
        }
        if (device.Id.Length == 0) device.Id = Guid.NewGuid().ToString("N")[..12];
        if (device.Name.Length == 0) device.Name = Info(device.Kind).DefaultName;
        if (device.DataKey.Length == 0) device.DataKey = Info(device.Kind).DataKey;
    }

    /// <summary>
    /// Converte le impostazioni fino alla versione 1.1 nell'elenco dei dispositivi. Con impostazioni nuove
    /// l'elenco parte vuoto. Restituisce vero se c'era qualcosa da convertire.
    /// </summary>
    public static bool Migrate(AppSettings settings)
    {
        if (settings.Devices != null)
        {
            settings.Devices.RemoveAll(d => d == null || !Enum.IsDefined(d.Kind));
            foreach (var device in settings.Devices) Complete(device);
            return false;
        }
        var devices = new List<DeviceSettings>();
        var old = settings.Ic9700 != null || settings.Ic7300 != null || settings.Ft991 != null || settings.Antenna != null;

        DeviceSettings Add(DeviceKind kind, Action<DeviceSettings> fill)
        {
            var device = Create(kind, devices);
            fill(device);
            devices.Add(device);
            return device;
        }

        var ic9700 = settings.Ic9700 is { } nine ? Add(DeviceKind.Ic9700, d => d.Radio = nine) : null;
        var mk2 = settings.Ic7300 is { } mark ? Add(DeviceKind.Ic7300Mk2, d => d.Radio = mark) : null;

        // La FT-991A e il rotore, solo se la stazione remota era stata configurata.
        if (settings.Ft991 is { Host.Length: > 0 } yaesu)
        {
            yaesu.Link = LinkKind.Station;
            var presets = yaesu.Presets;
            yaesu.Presets = null;
            Add(DeviceKind.Ft991a, d => d.Yaesu = yaesu);
            Add(DeviceKind.Rotator, d => d.Rotor = new RotorSettings
            {
                Link = LinkKind.Station, Host = yaesu.Host, Port = yaesu.Port, Secret = yaesu.Secret, Presets = presets,
            });
        }

        if (settings.Antenna is { } antenna && antenna.Port != "no")
        {
            antenna.Radio = antenna.Radio switch { "7300" => mk2?.Id ?? "", "9700" => ic9700?.Id ?? "", _ => "" };
            Add(DeviceKind.Ultrabeam, d => d.Antenna = antenna);
        }

        settings.Devices = devices;
        settings.Ic9700 = null;
        settings.Ic7300 = null;
        settings.Ft991 = null;
        settings.Antenna = null;
        settings.SelectedTab = Math.Clamp(settings.SelectedTab, 0, Math.Max(0, devices.Count - 1));
        return old;
    }

    /// <summary>Un apparato nuovo da condividere nella stazione remota.</summary>
    public static SharedDeviceSettings CreateShared(DeviceKind kind, IReadOnlyCollection<SharedDeviceSettings> existing)
    {
        var info = Info(kind);
        var name = info.DefaultName;
        for (var number = 2; existing.Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)); number++)
            name = $"{info.DefaultName} {number}";
        return new SharedDeviceSettings
        {
            Id = Guid.NewGuid().ToString("N")[..12], Kind = kind, Name = name,
            Baud = DefaultBaud(kind),
            CivAddress = IsIcom(kind) ? Civ.RadioProfile.For(kind).DefaultAddress : 0,
        };
    }

    public static bool IsIcom(DeviceKind kind) =>
        kind is DeviceKind.Ic9700 or DeviceKind.Ic7300Mk2 or DeviceKind.Ic7300 or DeviceKind.Ic705 or DeviceKind.Ic7760;
    public static bool IsRadio(DeviceKind kind) => IsIcom(kind) || kind == DeviceKind.Ft991a;

    public static int DefaultBaud(DeviceKind kind) => kind switch
    {
        DeviceKind.Ft991a => Remote.YaesuCat.DefaultBaudRate,
        DeviceKind.Rotator => Remote.Gs232.StationBaudRate,
        DeviceKind.Ultrabeam => Antenna.UltrabeamProtocol.BaudRate,
        _ => 115200,
    };

    /// <summary>Converte le impostazioni della stazione remota delle versioni 1.1 e 1.2.</summary>
    public static void MigrateStation(StationSettings settings)
    {
        if (settings.Devices == null)
        {
            var devices = new List<SharedDeviceSettings>();
            if (settings.CatPort is { Length: > 0 } cat)
            {
                var radio = CreateShared(DeviceKind.Ft991a, devices);
                radio.Port = cat;
                radio.Baud = settings.CatBaud ?? radio.Baud;
                radio.Rts = settings.CatRts ?? false;
                radio.AudioInput = settings.RadioInput ?? "";
                radio.AudioOutput = settings.RadioOutput ?? "";
                radio.FromRadioLevel = settings.FromRadioLevel ?? 100;
                radio.ToRadioLevel = settings.ToRadioLevel ?? 50;
                radio.AllowTransmit = settings.AllowTransmit ?? true;
                devices.Add(radio);
            }
            if (settings.RotatorPort is { Length: > 0 } rotator)
            {
                var rotor = CreateShared(DeviceKind.Rotator, devices);
                rotor.Port = rotator;
                rotor.Baud = settings.RotatorBaud ?? rotor.Baud;
                devices.Add(rotor);
            }
            settings.Devices = devices;
        }
        settings.Devices.RemoveAll(d => d == null || !Enum.IsDefined(d.Kind));
        foreach (var device in settings.Devices)
        {
            if (device.Id.Length == 0) device.Id = Guid.NewGuid().ToString("N")[..12];
            if (device.Name.Length == 0) device.Name = Info(device.Kind).DefaultName;
            if (device.Baud <= 0) device.Baud = DefaultBaud(device.Kind);
        }
        settings.CatPort = settings.RotatorPort = settings.RadioInput = settings.RadioOutput = null;
        settings.CatBaud = settings.RotatorBaud = settings.FromRadioLevel = settings.ToRadioLevel = null;
        settings.CatRts = settings.AllowTransmit = null;
    }

    /// <summary>All'avvio: legge le impostazioni e, se sono di una versione precedente, le converte tenendone una copia.</summary>
    public static AppSettings LoadSettings(string name)
    {
        var settings = Store.Load<AppSettings>(name) ?? new AppSettings();
        if (settings.Devices == null && !Store.ReadOnly)
        {
            var path = Path.Combine(Store.Folder, name);
            var copy = Path.Combine(Store.Folder, "impostazioni.prima-dei-dispositivi.json");
            try
            {
                if (File.Exists(path) && !File.Exists(copy)) File.Copy(path, copy);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Migrate(settings);
        return settings;
    }
}
