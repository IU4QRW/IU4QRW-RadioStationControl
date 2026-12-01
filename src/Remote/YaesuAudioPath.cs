using System.IO;
using System.IO.Ports;
using Microsoft.Win32;

namespace DualRigControl.Remote;

/// <summary>Come si manda in trasmissione la radio.</summary>
public enum PttKind { Cat, Rts, Dtr }

/// <summary>
/// Le voci del menu della FT-991A che decidono da dove prende l'audio in trasmissione e come ci si va, per un
/// gruppo di modi. Dai manuali Yaesu: «MIC SELECT» (0 MIC, 1 REAR), «PTT SELECT» (0 DAKY, 1 RTS, 2 DTR),
/// «PORT SELECT» (DATA o USB). RTS e DTR sono le linee delle porte USB virtuali della radio. Il valore di
/// «PORT SELECT» per USB è 1 per SSB e AM, 2 per DATA e FM (manuale CAT FT-991A 1711-D).
/// </summary>
public sealed record YaesuAudioGroup(string Name, int MicItem, int PttItem, int PortItem, int UsbValue)
{
    /// <summary>
    /// Il gruppo del modo, o null per i modi che non trasmettono audio del PC (CW, RTTY, C4FM). Le voci SSB
    /// hanno due numerazioni: 106/108/109 nel firmware recente (manuale CAT 1711-D), 108/110/111 in quello
    /// precedente (manuale d'uso 1705-F).
    /// </summary>
    public static YaesuAudioGroup? For(char mode, bool olderNumbering) => mode switch
    {
        '1' or '2' => olderNumbering ? new("SSB", 108, 110, 111, 1) : new("SSB", 106, 108, 109, 1),
        '5' or 'D' => new("AM", 45, 47, 48, 1),
        '8' or 'C' => new("DATA", 70, 71, 72, 2),
        '4' or 'B' or 'A' => new("FM", 74, 76, 77, 2),
        _ => null,
    };

    /// <summary>
    /// Il PTT da usare: la linea scelta nella radio solo se per quel modo la radio prende l'audio dalla USB e
    /// vuole RTS o DTR; altrimenti il comando CAT.
    /// </summary>
    public PttKind Choose(int mic, int ptt, int port) =>
        mic == 1 && port == UsbValue ? ptt switch { 1 => PttKind.Rts, 2 => PttKind.Dtr, _ => PttKind.Cat } : PttKind.Cat;

    public string Describe(int mic, int ptt, int port) =>
        $"{(Name == "DATA" ? "DATA IN" : $"{Name} MIC")} SELECT = {(mic == 1 ? "REAR" : "MIC")}, " +
        $"PTT = {ptt switch { 0 => "DAKY", 1 => "RTS", 2 => "DTR", _ => "?" }}, " +
        $"PORT = {(port == UsbValue ? "USB" : "DATA")}";
}

/// <summary>La seconda porta USB della radio, usata solo per il PTT con le linee RTS o DTR.</summary>
public interface IPttLine : IDisposable
{
    string Name { get; }
    /// <summary>Alza o abbassa la linea. Null se riesce, altrimenti il problema.</summary>
    string? Set(PttKind kind, bool on);
    /// <summary>Abbassa entrambe le linee (ricezione).</summary>
    void Release();
}

/// <summary>
/// La porta si apre solo la prima volta che serve per trasmettere, con le due linee basse, e resta aperta:
/// chiudendola (anche se il programma si interrompe) le linee tornano basse.
/// </summary>
public sealed class SerialPttLine : IPttLine
{
    private SerialPort? _port;

    public SerialPttLine(string name) => Name = name;

    public string Name { get; }

    public string? Set(PttKind kind, bool on)
    {
        if (kind == PttKind.Cat) return null;
        try
        {
            if (_port is not { IsOpen: true })
            {
                _port?.Dispose();
                _port = new SerialPort(Name, 9600, Parity.None, 8, StopBits.One)
                {
                    DtrEnable = false, RtsEnable = false, Handshake = Handshake.None,
                };
                _port.Open();
            }
            if (kind == PttKind.Rts) _port.RtsEnable = on;
            else _port.DtrEnable = on;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Drop();
            return SerialLine.Explain(ex);
        }
    }

    public void Release()
    {
        if (_port is not { IsOpen: true }) return;
        try
        {
            _port.RtsEnable = false;
            _port.DtrEnable = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Se non si riesce ad abbassarle, chiudere la porta le abbassa.
            Drop();
        }
    }

    private void Drop()
    {
        try { _port?.Dispose(); }
        catch (IOException) { }
        _port = null;
    }

    public void Dispose()
    {
        Release();
        Drop();
    }
}

/// <summary>Una porta USB della radio come la vede Windows.</summary>
public sealed record UsbSerialPort(string FriendlyName, string InstanceId, string PortName);

/// <summary>Trova la porta «Standard» della radio che sta accanto alla «Enhanced» usata per il CAT.</summary>
public static class YaesuStandardPort
{
    /// <summary>
    /// La FT-991A ha un convertitore Silicon Labs a due porte: «Enhanced» (CAT) e «Standard» (PTT). Si
    /// riconoscono dal nome; con due radio si prende quella dello stesso convertitore. Null se non è sicura.
    /// </summary>
    public static string? Find(string catPort, IReadOnlyCollection<UsbSerialPort> ports)
    {
        var standard = ports.Where(p => p.FriendlyName.Contains("Standard COM Port", StringComparison.OrdinalIgnoreCase) &&
                                        !p.PortName.Equals(catPort, StringComparison.OrdinalIgnoreCase)).ToList();
        var cat = ports.FirstOrDefault(p => p.PortName.Equals(catPort, StringComparison.OrdinalIgnoreCase));
        if (cat == null || !cat.FriendlyName.Contains("Enhanced", StringComparison.OrdinalIgnoreCase)) return null;
        var sameDevice = standard.Where(p => Parent(p.InstanceId) == Parent(cat.InstanceId)).ToList();
        return sameDevice.Count == 1 ? sameDevice[0].PortName : standard.Count == 1 ? standard[0].PortName : null;
    }

    // Le due interfacce di un convertitore hanno lo stesso identificativo, tranne l'ultimo numero.
    private static string Parent(string instanceId)
    {
        var cut = instanceId.LastIndexOf('&');
        return (cut < 0 ? instanceId : instanceId[..cut]).ToUpperInvariant();
    }

    /// <summary>Le porte USB Silicon Labs a due porte presenti ora (lettura del registro di Windows).</summary>
    public static List<UsbSerialPort> Present()
    {
        var result = new List<UsbSerialPort>();
        try
        {
            var present = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb == null) return result;
            foreach (var device in usb.GetSubKeyNames().Where(n => n.StartsWith("VID_10C4&PID_EA70", StringComparison.OrdinalIgnoreCase)))
            {
                using var key = usb.OpenSubKey(device);
                foreach (var instance in key?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    using var item = key!.OpenSubKey(instance);
                    using var parameters = item?.OpenSubKey("Device Parameters");
                    if (item?.GetValue("FriendlyName") is string name && parameters?.GetValue("PortName") is string port &&
                        present.Contains(port))
                        result.Add(new UsbSerialPort(name, instance, port));
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return result;
    }

    /// <summary>La linea PTT secondo l'impostazione: "" automatica, "off" solo CAT, altrimenti la porta scelta.</summary>
    public static IPttLine? LineFor(string setting, string catPort)
    {
        if (setting == "off") return null;
        var port = setting.Length > 0 ? setting : Find(catPort, Present());
        return port == null || port.Equals(catPort, StringComparison.OrdinalIgnoreCase) ? null : new SerialPttLine(port);
    }
}
