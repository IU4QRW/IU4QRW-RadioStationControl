using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Console CI-V: invio di comandi manuali e registro dei messaggi.</summary>
public sealed partial class RadioViewModel
{
    private const int LogLimit = 300;
    private volatile bool _logAll;
    private string _consoleInput = "19 00";

    public ObservableCollection<string> ConsoleLog { get; } = new();

    /// <summary>Se attivo registra tutto il traffico, comprese le letture periodiche.</summary>
    public bool LogAllTraffic
    {
        get => _logAll;
        set
        {
            _logAll = value;
            Raise();
        }
    }

    public string ConsoleInput
    {
        get => _consoleInput;
        set => Set(ref _consoleInput, value);
    }

    private void AddLog(string text)
    {
        ConsoleLog.Add($"{DateTime.Now:HH:mm:ss.fff}  {text}");
        while (ConsoleLog.Count > LogLimit) ConsoleLog.RemoveAt(0);
    }

    private void LogTraffic(CivClient source, bool sent, byte[] bytes)
    {
        if (!_logAll) return;
        var text = (sent ? "TX → " : "RX ← ") + CivBcd.Hex(bytes);
        OnUi(source, () => AddLog(text));
    }

    /// <summary>Legge "1A 05 00 71" o "1A050071"; accetta anche il messaggio completo FE FE … FD.</summary>
    public static byte[]? ParseHex(string text)
    {
        var digits = new string((text ?? "").Where(c => !char.IsWhiteSpace(c) && c != ',' && c != '-').ToArray());
        if (digits.Length == 0 || digits.Length % 2 != 0 || digits.Length > 160) return null;
        var bytes = new byte[digits.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
            if (!byte.TryParse(digits.AsSpan(i * 2, 2), NumberStyles.HexNumber, null, out bytes[i]))
                return null;
        if (bytes.Length > 5 && bytes[0] == CivFrame.Preamble && bytes[1] == CivFrame.Preamble && bytes[^1] == CivFrame.End)
            bytes = bytes[4..^1];
        // FD e FE sono separatori del protocollo e non possono comparire nel comando.
        return bytes.Any(b => b is CivFrame.Preamble or CivFrame.End) ? null : bytes;
    }

    private async Task SendConsoleAsync()
    {
        var body = ParseHex(ConsoleInput);
        if (body == null)
        {
            AddLog(L.T("Comando non valido: scrivi i byte in esadecimale, per esempio 14 01 oppure 19 00."));
            return;
        }
        var client = _client;
        if (client == null)
        {
            AddLog(L.T("La radio non è collegata."));
            return;
        }
        // Anche dalla console non si trasmette con l'antenna in movimento.
        var keys = body is [0x1C, 0x00, 0x01] or [0x1C, 0x01, 0x02] or [0x17, not 0xFF, ..] or [0x28, 0x00, not 0x00];
        if (keys && TransmitBlock() is { } blocked)
        {
            AddLog(blocked);
            return;
        }
        // Comandi che trasmettono o spengono la radio: si chiede conferma.
        var risky = body[0] is 0x17 or 0x18 or 0x28 || (body.Length > 2 && body[0] == 0x1C) || body[0] is 0x09 or 0x0B ||
                    (body.Length > 2 && body[0] == 0x1A && body[1] is 0x00 or 0x01 or 0x02 or 0x05);
        if (risky && !Confirm(L.T("Inviare il comando?"),
                L.F($"{CivBcd.Hex(body)}\n\nQuesto comando può trasmettere, spegnere la radio o modificarne memorie e impostazioni."))) return;
        AddLog("TX → " + CivBcd.Hex(body));
        var reply = await client.RequestAsync(body);
        AddLog(reply == null ? L.T("(nessuna risposta)")
            : reply.IsOk ? L.T("RX ← FB (accettato)")
            : reply.IsNg ? L.T("RX ← FA (rifiutato)")
            : "RX ← " + CivBcd.Hex(reply.Body));
    }

    public ICommand SendConsoleCommand { get; private set; } = null!;
    public ICommand ClearConsoleCommand { get; private set; } = null!;

    private void CreateConsoleCommands()
    {
        SendConsoleCommand = new RelayCommand(async () => await SendConsoleAsync());
        ClearConsoleCommand = new RelayCommand(ConsoleLog.Clear);
    }
}
