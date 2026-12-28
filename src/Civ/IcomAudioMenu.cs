using DualRigControl.Localization;

namespace DualRigControl.Civ;

/// <summary>
/// Una voce del menu della radio (comando CI-V 1A 05) che serve all'audio USB.
/// I codici e i valori vengono dai manuali CI-V Icom dell'IC-7300, IC-7300MK2, IC-9700, IC-705 e IC-7760.
/// </summary>
public sealed record AudioMenuItem(string Name, byte[] Code, byte Wanted, byte[] Accepted, string[] Values)
{
    public string Describe(int value) => value >= 0 && value < Values.Length ? Values[value] : value.ToString("X2");
    public bool IsAccepted(int value) => Array.IndexOf(Accepted, (byte)value) >= 0;
}

/// <summary>Come è andato il controllo del menu audio.</summary>
public sealed record AudioMenuResult(bool Answered, IReadOnlyList<string> Wrong, IReadOnlyList<string> Changed, IReadOnlyList<string> Failed, bool LevelZero)
{
    public static readonly AudioMenuResult NoAnswer = new(false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false);
    public bool AllGood => Answered && Wrong.Count == 0 && Failed.Count == 0 && !LevelZero;
}

/// <summary>
/// Controlla (e, se la persona lo chiede, imposta) le voci del menu di una radio Icom che servono all'audio USB:
/// ingresso modulazione USB e uscita audio USB «AF». Chi cambia una voce se la ricorda e la rimette com'era.
/// Solo i modelli di cui si hanno i codici dai manuali: sugli altri il menu non si tocca.
/// </summary>
public sealed class IcomAudioMenu
{
    private static readonly string[] AfIf = { "AF", "IF" };

    /// <summary>IC-7300MK2: 1A 05 00 84 e 00 85 (0 MIC, 1 USB, 2 ACC, 3 MIC+USB, 4 MIC+ACC, 5 LAN), 00 69 uscita AF/IF, 00 70 livello.</summary>
    private static readonly AudioMenuItem[] Mk2 =
    {
        new("MOD Input > DATA OFF MOD", new byte[] { 0x1A, 0x05, 0x00, 0x84 }, 1, new byte[] { 1, 3 }, new[] { "MIC", "USB", "ACC", "MIC,USB", "MIC,ACC", "LAN" }),
        new("MOD Input > DATA MOD", new byte[] { 0x1A, 0x05, 0x00, 0x85 }, 1, new byte[] { 1, 3 }, new[] { "MIC", "USB", "ACC", "MIC,USB", "MIC,ACC", "LAN" }),
        new("USB AF/IF Output > Output Select", new byte[] { 0x1A, 0x05, 0x00, 0x69 }, 0, new byte[] { 0 }, AfIf),
    };

    /// <summary>IC-9700: 1A 05 01 15 e 01 16 (0 MIC, 1 ACC, 2 MIC+ACC, 3 USB, 4 MIC+USB, 5 LAN), 01 05 uscita AF/IF, 01 06 livello.</summary>
    private static readonly AudioMenuItem[] Ic9700 =
    {
        new("MOD Input > DATA OFF MOD", new byte[] { 0x1A, 0x05, 0x01, 0x15 }, 3, new byte[] { 3, 4 }, new[] { "MIC", "ACC", "MIC,ACC", "USB", "MIC,USB", "LAN" }),
        new("MOD Input > DATA MOD", new byte[] { 0x1A, 0x05, 0x01, 0x16 }, 3, new byte[] { 3, 4 }, new[] { "MIC", "ACC", "MIC,ACC", "USB", "MIC,USB", "LAN" }),
        new("USB AF/IF Output > Output Select", new byte[] { 0x1A, 0x05, 0x01, 0x05 }, 0, new byte[] { 0 }, AfIf),
    };

    /// <summary>IC-7300 (prima versione), dal suo manuale: 1A 05 00 66 e 00 67 (0 MIC, 1 ACC, 2 MIC+ACC, 3 USB, 4 MIC+USB), 00 59 uscita AF/IF, 00 60 livello.</summary>
    private static readonly AudioMenuItem[] Ic7300Old =
    {
        new("MOD Input > DATA OFF MOD", new byte[] { 0x1A, 0x05, 0x00, 0x66 }, 3, new byte[] { 3, 4 }, new[] { "MIC", "ACC", "MIC,ACC", "USB", "MIC,USB" }),
        new("MOD Input > DATA MOD", new byte[] { 0x1A, 0x05, 0x00, 0x67 }, 3, new byte[] { 3, 4 }, new[] { "MIC", "ACC", "MIC,ACC", "USB", "MIC,USB" }),
        new("ACC/USB Output Select", new byte[] { 0x1A, 0x05, 0x00, 0x59 }, 0, new byte[] { 0 }, AfIf),
    };

    private static readonly byte[] Ic7300OldLevel = { 0x1A, 0x05, 0x00, 0x60 };
    private static readonly byte[] Mk2Level = { 0x1A, 0x05, 0x00, 0x70 };
    private static readonly byte[] Ic9700Level = { 0x1A, 0x05, 0x01, 0x06 };

    /// <summary>IC-705: 1A 05 01 18 e 01 19 (0 MIC, 1 USB, 2 MIC+USB, 3 WLAN), 01 09 uscita AF/IF, 01 10 livello.</summary>
    private static readonly AudioMenuItem[] Ic705 =
    {
        new("MOD Input > DATA OFF MOD", new byte[] { 0x1A, 0x05, 0x01, 0x18 }, 1, new byte[] { 1, 2 }, new[] { "MIC", "USB", "MIC,USB", "WLAN" }),
        new("MOD Input > DATA MOD", new byte[] { 0x1A, 0x05, 0x01, 0x19 }, 1, new byte[] { 1, 2 }, new[] { "MIC", "USB", "MIC,USB", "WLAN" }),
        new("USB AF/IF Output > Output Select", new byte[] { 0x1A, 0x05, 0x01, 0x09 }, 0, new byte[] { 0 }, AfIf),
    };

    private static readonly byte[] Ic705Level = { 0x1A, 0x05, 0x01, 0x10 };

    private static readonly string[] Ic7760Inputs =
        { "MIC", "USB", "LINE-IN", "ACC", "MIC,USB", "MIC,LINE-IN", "MIC,ACC", "MIC,USB,ACC", "MIC,LINE-IN,ACC", "LAN" };

    /// <summary>
    /// IC-7760: 1A 05 01 29 (DATA OFF MOD) e 01 30 (DATA1 MOD): 0 MIC, 1 USB, 2 LINE-IN, 3 ACC, 4 MIC+USB … 9 LAN;
    /// 01 03 uscita USB AF/IF (0 AF), 01 05 livello dell'uscita AF.
    /// </summary>
    private static readonly AudioMenuItem[] Ic7760 =
    {
        new("MOD Input > DATA OFF MOD", new byte[] { 0x1A, 0x05, 0x01, 0x29 }, 1, new byte[] { 1, 4, 7 }, Ic7760Inputs),
        new("MOD Input > DATA1 MOD", new byte[] { 0x1A, 0x05, 0x01, 0x30 }, 1, new byte[] { 1, 4, 7 }, Ic7760Inputs),
        new("USB AF/IF Output > Output Select", new byte[] { 0x1A, 0x05, 0x01, 0x03 }, 0, new byte[] { 0 }, AfIf),
    };

    private static readonly byte[] Ic7760Level = { 0x1A, 0x05, 0x01, 0x05 };

    /// <summary>IC-7760: 1A 05 01 28, «LAN MOD Level».</summary>
    private static readonly byte[] Ic7760LanLevel = { 0x1A, 0x05, 0x01, 0x28 };

    /// <summary>IC-7300MK2: 1A 05 00 83, «LAN MOD Level».</summary>
    private static readonly byte[] Mk2LanLevel = { 0x1A, 0x05, 0x00, 0x83 };

    private readonly AudioMenuItem[] _items;
    private readonly byte[]? _levelCode;
    private readonly List<(AudioMenuItem Item, byte Original)> _saved = new();

    private IcomAudioMenu(AudioMenuItem[] items, byte[]? levelCode, bool network = false)
    {
        _items = items;
        _levelCode = levelCode;
        IsNetwork = network;
    }

    /// <summary>
    /// Con la radio in rete: l'ingresso di modulazione deve essere la rete (LAN, o WLAN sull'IC-705), altrimenti la
    /// radio va in trasmissione ma non esce potenza. Null per i modelli senza rete o senza i codici dal manuale.
    /// </summary>
    public static IcomAudioMenu? ForNetwork(RadioProfile profile)
    {
        static AudioMenuItem[] Lan(AudioMenuItem[] usb, byte lan, string name) => usb.Take(2)
            .Select(i => i with { Wanted = lan, Accepted = new[] { lan }, Values = i.Values.Length > lan ? i.Values : i.Values.Append(name).ToArray() })
            .ToArray();
        return profile.Id switch
        {
            "ic7300" => new IcomAudioMenu(Lan(Mk2, 5, "LAN"), Mk2LanLevel, true),
            "ic9700" => new IcomAudioMenu(Lan(Ic9700, 5, "LAN"), null, true),
            "ic705" => new IcomAudioMenu(Lan(Ic705, 3, "WLAN"), null, true),
            "ic7760" => new IcomAudioMenu(Lan(Ic7760, 9, "LAN"), Ic7760LanLevel, true),
            _ => null,
        };
    }

    public bool IsNetwork { get; }

    /// <summary>La voce parte dal microfono del PC. Con il microfono della radio «DATA OFF MOD» non si tocca.</summary>
    public bool VoiceFromPc { get; set; } = true;

    /// <summary>Il menu audio di questo modello, o null se i codici non sono stati verificati sul manuale Icom del modello.</summary>
    public static IcomAudioMenu? For(RadioProfile profile) => profile.Id switch
    {
        "ic7300" => new IcomAudioMenu(Mk2, Mk2Level),
        "ic7300old" => new IcomAudioMenu(Ic7300Old, Ic7300OldLevel),
        "ic9700" => new IcomAudioMenu(Ic9700, Ic9700Level),
        "ic705" => new IcomAudioMenu(Ic705, Ic705Level),
        "ic7760" => new IcomAudioMenu(Ic7760, Ic7760Level),
        _ => null,
    };

    public IReadOnlyList<AudioMenuItem> Items => _items;

    /// <summary>Il comando del livello (uscita audio USB, o ingresso dalla rete); solo lettura, null se non si sa.</summary>
    public byte[]? LevelCode => _levelCode;

    /// <summary>Quanto aspettare, con la radio in trasmissione, prima di rinunciare a cambiare una voce (20 s).</summary>
    public int WaitWhileTransmittingMs { get; set; } = 20_000;

    /// <summary>Ci sono voci cambiate da rimettere com'erano.</summary>
    public bool HasSaved => _saved.Count > 0;

    /// <summary>Le voci cambiate e il valore che avevano prima (per le prove).</summary>
    public IReadOnlyList<(AudioMenuItem Item, byte Original)> Saved => _saved;

    private static async Task<byte[]?> ReadAsync(CivClient client, byte[] code)
    {
        var reply = await client.RequestAsync(code, 800);
        if (reply == null || reply.IsNg || reply.IsOk) return null;
        var body = reply.Body;
        return body.Length > code.Length && body.AsSpan(0, code.Length).SequenceEqual(code) ? body[code.Length..] : null;
    }

    /// <summary>
    /// Legge le voci; con <paramref name="apply"/> imposta quelle che non vanno bene (mai durante la trasmissione) e
    /// ricorda come erano. <paramref name="current"/> dice se il collegamento è ancora quello di prima.
    /// </summary>
    public async Task<AudioMenuResult> CheckAsync(CivClient client, bool apply, Func<bool> isTransmitting, Func<bool> current)
    {
        var wrong = new List<(string Name, string Text)>();
        var fixedNames = new HashSet<string>();
        var changed = new List<string>();
        var failed = new List<string>();
        var answered = false;
        foreach (var item in _items)
        {
            if (IsNetwork && !VoiceFromPc && item.Name.EndsWith("DATA OFF MOD", StringComparison.Ordinal)) continue;
            var data = await ReadAsync(client, item.Code);
            if (!current()) return AudioMenuResult.NoAnswer;
            if (data == null || data.Length < 1)
            {
                failed.Add(item.Name);
                continue;
            }
            answered = true;
            var value = data[0];
            if (item.IsAccepted(value)) continue;
            wrong.Add((item.Name, $"{item.Name} = {item.Describe(value)}"));
            if (!apply) continue;
            for (var waited = 0; isTransmitting() && waited < WaitWhileTransmittingMs; waited += 50) await Task.Delay(50);
            if (isTransmitting() || !current()) continue;
            var written = await client.RequestAsync(item.Code.Append(item.Wanted).ToArray(), 1200);
            if (written == null || !written.IsOk)
            {
                failed.Add(item.Name);
                continue;
            }
            var again = await ReadAsync(client, item.Code);
            if (!current()) return AudioMenuResult.NoAnswer;
            if (again is { Length: >= 1 } && item.IsAccepted(again[0]))
            {
                if (_saved.All(s => s.Item != item)) _saved.Add((item, value));
                changed.Add($"{item.Name}: {item.Describe(value)} → {item.Describe(again[0])}");
                fixedNames.Add(item.Name);
            }
            else
            {
                // Non accettato: si rimette il valore di prima per non lasciare la radio a metà.
                await client.RequestAsync(item.Code.Append(value).ToArray(), 1200);
                failed.Add(item.Name);
            }
        }

        var level = answered && _levelCode != null ? await ReadAsync(client, _levelCode) : null;
        var zero = level is { Length: >= 2 } && CivBcd.DecodeBigEndian(level.AsSpan(0, 2)) == 0;
        return new AudioMenuResult(answered, wrong.Where(w => !fixedNames.Contains(w.Name)).Select(w => w.Text).ToList(), changed, failed, zero);
    }

    /// <summary>0 = MIC nella voce «DATA OFF MOD» di tutti i modelli (manuali CI-V Icom).</summary>
    public const byte MicrophoneValue = 0;

    /// <summary>
    /// Alla chiusura: rimette «DATA OFF MOD» sul microfono della radio, qualunque valore avesse (anche LAN o USB lasciati da
    /// una sessione precedente), così la voce con il microfono della radio esce. Solo la voce: i modi DATA non si toccano.
    /// I comandi partono in coda: chi chiude aspetta con Flush. Falso se il menu non ha la voce.
    /// </summary>
    public bool RestoreRadioMicrophone(CivClient client)
    {
        var item = _items.FirstOrDefault(i => i.Name.EndsWith("DATA OFF MOD", StringComparison.Ordinal));
        if (item == null) return false;
        client.Post(item.Code.Append(MicrophoneValue).ToArray());
        return true;
    }

    /// <summary>Rimette com'erano le voci cambiate. I comandi partono in coda: chi chiude aspetta con Flush.</summary>
    public int Restore(CivClient client)
    {
        var count = _saved.Count;
        foreach (var (item, original) in _saved) client.Post(item.Code.Append(original).ToArray());
        _saved.Clear();
        return count;
    }

    /// <summary>Testo per la persona: che cosa non va, in una riga.</summary>
    public static string Summary(AudioMenuResult result, bool apply, bool network = false)
    {
        if (!result.Answered) return L.T("Menu audio della radio non letto: non cambio nulla.");
        if (result.Changed.Count > 0 && result.Failed.Count == 0)
            return L.T("Menu audio impostato (tornerà com'era quando ti scolleghi): ") + string.Join("; ", result.Changed);
        if (result.Failed.Count > 0)
            return L.T("La radio non ha accettato: ") + string.Join(", ", result.Failed) + L.T(". Impostalo dal menu della radio.");
        if (result.Wrong.Count > 0)
            return (network ? L.T("Menu della radio da correggere per l'audio di rete: ") : L.T("Menu della radio da correggere per l'audio USB: ")) +
                   string.Join("; ", result.Wrong) + (apply ? "" : L.T(" (oppure accendi «Menu audio auto»)"));
        if (result.LevelZero)
            return network ? L.T("Il livello «LAN MOD Level» della radio è a zero: alzalo nel menu (Connectors > MOD Input).")
                : L.T("Il livello di uscita audio USB della radio è a zero: alzalo nel menu (USB AF/IF Output).");
        return "";
    }
}
