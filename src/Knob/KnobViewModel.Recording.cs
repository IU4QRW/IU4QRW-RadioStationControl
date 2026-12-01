using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.Knob;

/// <summary>
/// «Registra la manopola»: se la sintonia va a scatti o torna indietro, per 15 secondi la manopola annota i
/// segnali dei suoi contatti e il programma ciò che ne fa. Il file serve a trovare la causa sui dati veri.
/// </summary>
public sealed partial class KnobViewModel
{
    /// <summary>La manopola registra per 15 s e poi manda i dati: oltre questo tempo si salva ciò che c'è.</summary>
    public const int RecordTimeoutMs = 40_000;

    private List<string>? _record;
    private List<string>? _recordTurns;
    private long _recordStartedAt;
    private string _recordText = "";

    public ICommand RecordCommand { get; private set; } = null!;
    public bool IsRecording => _record != null;
    public string RecordText { get => _recordText; private set => Set(ref _recordText, value); }
    /// <summary>L'ultimo file salvato ("" se non ce n'è).</summary>
    public string RecordFile { get; private set; } = "";

    public static string RecordFolder => Path.Combine(Store.Folder, "crowpanel");

    private void CreateRecordingCommands() => RecordCommand = new RelayCommand(_ => StartRecording(), _ => !IsRecording && !IsFlashing);

    public void StartRecording()
    {
        if (IsRecording || IsFlashing) return;
        if (_link == null || !IsConnected)
        {
            RecordText = L.T("Prima collega la manopola.");
            return;
        }
        if (!Version.TryParse(_deviceVersion, out var version) || version < KnobProtocol.RecordingFirmware)
        {
            RecordText = L.T("Prima aggiorna il firmware della manopola (qui sopra).");
            return;
        }
        _record = new List<string>();
        _recordTurns = new List<string>();
        _recordStartedAt = Clock();
        _link.Send(KnobProtocol.RecordRequest);
        RecordText = L.T("Registrazione in corso (15 secondi): gira la manopola, prima piano in un verso, poi in fretta, " +
                     "poi avanti e indietro. Poi aspetta il messaggio «salvata».");
        Raise(nameof(IsRecording));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RecordLine(string text)
    {
        if (_record == null) return;
        if (text.StartsWith("END ", StringComparison.Ordinal))
        {
            var expected = int.Parse(text.AsSpan(4), CultureInfo.InvariantCulture);
            FinishRecording(complete: _record.Count == expected);
        }
        else if (_record.Count < 5000) _record.Add(text);
    }

    private void RecordTurn(KnobEvent turn, int factor, long frequencyHz)
    {
        if (_recordTurns is { Count: < 2000 } turns)
            turns.Add(string.Create(CultureInfo.InvariantCulture,
                $"{Clock() - _recordStartedAt} ms  scatti {turn.Steps}  {turn.MillisPerStep} ms/scatto  x{factor}  -> {frequencyHz} Hz"));
    }

    private void CheckRecording(long now)
    {
        if (_record != null && now - _recordStartedAt > RecordTimeoutMs) FinishRecording(complete: false);
    }

    private void FinishRecording(bool complete)
    {
        if (_record is not { } lines) return;
        var turns = _recordTurns ?? new List<string>();
        _record = null;
        _recordTurns = null;
        if (lines.Count == 0 && turns.Count == 0)
        {
            RecordText = L.T("La manopola non ha mandato nessun dato: riprova.");
        }
        else
        {
            var text = new StringBuilder()
                .AppendLine($"Registrazione della manopola — {DateTime.Now:yyyy-MM-dd HH:mm:ss}")
                .AppendLine($"Firmware {_deviceVersion}; accelerazione {(Acceleration ? "accesa" : "spenta")}; radio: {_radio?.Name ?? "nessuna"}; " +
                            $"completa: {(complete ? L.T("sì") : "no")}")
                .AppendLine()
                .AppendLine("# Contatti (microsecondi, AB o passo contato S+/S-)");
            foreach (var line in lines) text.AppendLine(line);
            text.AppendLine().AppendLine("# Ciò che ha fatto il programma");
            foreach (var line in turns) text.AppendLine(line);
            try
            {
                Directory.CreateDirectory(RecordFolder);
                var path = Path.Combine(RecordFolder, $"registrazione-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                File.WriteAllText(path, text.ToString(), Encoding.UTF8);
                RecordFile = path;
                Raise(nameof(RecordFile));
                RecordText = (complete ? L.T("Registrazione salvata: ") : L.T("Registrazione incompleta, salvata comunque: ")) + path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordText = L.T("Non riesco a salvare la registrazione: ") + ex.Message;
            }
        }
        Raise(nameof(IsRecording));
        CommandManager.InvalidateRequerySuggested();
    }
}
