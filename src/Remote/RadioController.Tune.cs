using System.Globalization;
using System.IO;
using System.Text;
using DualRigControl.Localization;
using DualRigControl.Storage;

namespace DualRigControl.Remote;

/// <summary>
/// L'accordatura della FT-991A. Secondo il manuale CAT (1711-D) «AC002» è «Tuning Start / Tuning Stop»: si manda
/// una volta sola, dopo aver inserito l'accordatore. Mentre accorda si leggono solo trasmissione e strumenti; alla
/// fine, se la radio ha lasciato l'accordatore spento, lo si reinserisce (segnalazione sulla FT-991A collegata al PC).
/// </summary>
public sealed partial class RadioController
{
    /// <summary>Appena avviata l'accordatura, per questo tempo non si chiede nulla alla radio.</summary>
    public const int TuneQuietMs = 700;
    /// <summary>Quanto al massimo si segue l'accordatura.</summary>
    public const int TuneWatchMs = 8000;
    private const int TuneReadEveryMs = 150;
    // Un secondo «AC002» fermerebbe l'accordatura appena avviata (doppio clic).
    private const int TuneRepeatGuardMs = 1000;

    private long _tuneStartedAt = -TuneRepeatGuardMs, _tuneUntil, _quietUntil, _tuneReadAt;
    private bool _tuneSeenTransmit;
    private int _tuneIdle;
    private readonly StringBuilder _tuneLog = new();

    /// <summary>Dove resta scritto che cosa ha risposto la radio all'ultima accordatura.</summary>
    public static string TuneLogPath => Path.Combine(Store.Folder, "accordatura-ft991a.log");

    private void Tune()
    {
        if (Environment.TickCount64 - _tuneStartedAt < TuneRepeatGuardMs) return;
        _tuneStartedAt = Environment.TickCount64;
        _tuneUntil = 0;
        _tuneLog.Clear();
        _tuneLog.AppendLine($"{Common.AppInfo.Version} - {DateTime.Now:yyyy-MM-dd HH:mm:ss} - FT-991A, accordatura");
        Note($"prima: {Query("AC") ?? "-"} {Query("TX") ?? "-"}");
        Write("AC001;");
        Note("> AC001;");
        Thread.Sleep(100);
        try { _link.Discard(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        if (!Write(YaesuCat.StartTune)) return;
        Note("> " + YaesuCat.StartTune);
        var until = Environment.TickCount64 + 300;
        while (Environment.TickCount64 < until && !_closed)
        {
            string? reply;
            try { reply = _link.Read(';', 100); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { break; }
            if (reply == null)
            {
                Thread.Sleep(10);
                continue;
            }
            Note("< " + reply + ";");
            if (reply == "?")
            {
                Notice?.Invoke(L.T("La radio ha rifiutato l'accordatura (per esempio fuori dalle bande dell'accordatore): non è partita."));
                SaveTuneLog();
                return;
            }
        }
        // Il pulsante TUNER resta acceso mentre accorda.
        Update(s => Apply(s, "AC", 1));
        _tuneSeenTransmit = false;
        _tuneIdle = 0;
        _quietUntil = Environment.TickCount64 + TuneQuietMs;
        _tuneReadAt = _quietUntil;
        _tuneUntil = Environment.TickCount64 + TuneWatchMs;
    }

    /// <summary>Un passo mentre la radio accorda: trasmissione, potenza, ROS e ALC.</summary>
    private void TuneStep()
    {
        var now = Environment.TickCount64;
        // Un PTT dell'operatore chiude l'accordatura: si torna alle letture di sempre.
        if (PttWanted || !_identified)
        {
            _tuneUntil = 0;
            SaveTuneLog();
            return;
        }
        if (now < _tuneReadAt)
        {
            _wake.WaitOne(10);
            return;
        }
        _tuneReadAt = now + TuneReadEveryMs;

        var tx = Query("TX");
        var transmitting = tx is "TX1" or "TX2";
        var power = Number("RM5", 3);
        var swr = Number("RM6", 3);
        var alc = Number("RM4", 3);
        Update(s => s with
        {
            Transmitting = tx != null ? transmitting : s.Transmitting,
            PowerMeter = power ?? s.PowerMeter, Swr = swr ?? s.Swr, Alc = alc ?? s.Alc,
        });
        Note($"{tx ?? "-"} PO={power?.ToString(CultureInfo.InvariantCulture) ?? "-"} " +
             $"SWR={swr?.ToString(CultureInfo.InvariantCulture) ?? "-"} ALC={alc?.ToString(CultureInfo.InvariantCulture) ?? "-"}");

        _tuneSeenTransmit |= transmitting;
        _tuneIdle = transmitting ? 0 : _tuneIdle + 1;
        if (now >= _tuneUntil || (_tuneSeenTransmit && _tuneIdle >= 4)) FinishTune();
    }

    private void FinishTune()
    {
        _tuneUntil = 0;
        var reply = Query("AC");
        Note($"fine: {reply ?? "-"}, trasmissione {(_tuneSeenTransmit ? "vista" : "mai vista")}");
        if (reply == "AC000")
        {
            Write("AC001;");
            Note("> AC001;");
            Thread.Sleep(50);
            Notice?.Invoke(L.T("Dopo l'accordatura la radio aveva l'accordatore spento: l'ho reinserito."));
        }
        ReadSetting(YaesuCat.Setting("AC"));
        Note($"dopo: {Query("AC") ?? "-"}");
        SaveTuneLog();
    }

    private void Note(string line) =>
        _tuneLog.AppendLine($"{Environment.TickCount64 - _tuneStartedAt,6} ms  {line}");

    private void SaveTuneLog()
    {
        if (Store.ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Store.Folder);
            File.WriteAllText(TuneLogPath, _tuneLog.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
