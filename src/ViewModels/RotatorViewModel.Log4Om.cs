using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DualRigControl.Digital;
using DualRigControl.Geo;
using DualRigControl.Localization;
using DualRigControl.Storage;

namespace DualRigControl.ViewModels;

/// <summary>
/// Il rotore comandato da Log4OM: l'app risponde al posto di PstRotator (vedi <see cref="PstRotatorListener"/>).
/// È spento finché non lo si accende; STOP e le protezioni del rotore restano quelle di sempre.
/// </summary>
public sealed partial class RotatorViewModel
{
    /// <summary>La porta che Log4OM usa per PstRotator in questa stazione (PstRotator da solo userebbe la 12000).</summary>
    public const int Log4OmDefaultPort = 12040;

    private PstRotatorListener? _pst;
    private string _log4OmStatus = "";

    public bool Log4Om
    {
        get => _rotor.Log4OmEnabled;
        set
        {
            if (value == _rotor.Log4OmEnabled && value == (_pst != null)) return;
            _rotor.Log4OmEnabled = value;
            if (value) StartLog4Om();
            else StopLog4Om();
            Raise();
            Store.Save("impostazioni.json", App);
        }
    }

    public int Log4OmPort => _rotor.Log4OmPort is > 0 and < 65535 ? _rotor.Log4OmPort : Log4OmDefaultPort;

    public string Log4OmPortText
    {
        get => Log4OmPort.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (!int.TryParse(value, out var port) || port is < 1024 or > 65534) port = 0;
            _rotor.Log4OmPort = port == Log4OmDefaultPort ? 0 : port;
            Raise();
            Store.Save("impostazioni.json", App);
            if (_pst != null) StartLog4Om();
        }
    }

    public string Log4OmStatus { get => _log4OmStatus; private set => Set(ref _log4OmStatus, value); }

    private void StartLog4Om()
    {
        StopLog4Om();
        var listener = new PstRotatorListener();
        try
        {
            listener.Start(Log4OmPort);
        }
        catch (SocketException)
        {
            listener.Dispose();
            _rotor.Log4OmEnabled = false;
            Raise(nameof(Log4Om));
            Log4OmStatus = L.F($"La porta {Log4OmPort} è già usata (PstRotator aperto, o un altro rotore): chiudilo o cambia porta.");
            return;
        }
        listener.Received += (message, from) => _dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(listener, _pst) && HandlePst(message) is { } reply) listener.Reply(reply, from);
        });
        _pst = listener;
        Log4OmStatus = L.F($"In ascolto sulla porta {listener.Port}.");
    }

    private void StopLog4Om()
    {
        var listener = _pst;
        _pst = null;
        listener?.Dispose();
        Log4OmStatus = "";
    }

    /// <summary>Esegue i comandi di un messaggio; restituisce la risposta se il messaggio chiede la posizione.</summary>
    public string? HandlePst(string message)
    {
        var commands = PstRotatorListener.Parse(message);
        var answer = "";
        // La richiesta di posizione si ripete spesso: nel registro restano gli altri messaggi.
        if (commands.Count == 0 || commands.Any(c => c.Name is not ("AZ?" or "TGA?")))
            SmallLog.Write("log4om-rotore.log", $"[{Log4OmPort}] {Name}: {message}");
        var hasAzimuth = commands.Any(c => c.Name == "AZIMUTH");
        foreach (var (name, value) in commands)
        {
            switch (name)
            {
                case "STOP" when value != "0":
                    StopRotor();
                    Note(L.T("STOP"));
                    break;
                case "PARK" when value != "0":
                    Park();
                    Note(Status);
                    break;
                case "AZIMUTH":
                    if (double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var azimuth) &&
                        azimuth is >= 0 and <= 360)
                        TurnFor((int)Math.Round(azimuth) % 360);
                    break;
                case "QRA" when !hasAzimuth:
                    if (Site is { } antenna && Geodesy.ParsePosition(value) is { } target && Geodesy.To(antenna, target) is var (bearing, km) && km >= 1)
                        TurnFor((int)Math.Round(bearing) % 360);
                    else
                        Note(L.T("il locatore non basta: scrivi la posizione dell'antenna (sopra, nella mappa)."));
                    break;
                case "AZ?" when !double.IsNaN(Azimuth):
                    answer += $"AZ:{(int)Azimuth}\r";
                    break;
                case "TGA?" when !double.IsNaN(Azimuth):
                    answer += $"TGA:{(int)(double.IsNaN(RotatorTarget) ? Azimuth : RotatorTarget)}\r";
                    break;
            }
        }
        return answer.Length > 0 ? answer : null;
    }

    private void TurnFor(int degrees)
    {
        if (!RotatorReady)
        {
            Status = RotatorStatus;
            Note(L.F($"chiede {degrees}°, ma il rotore non è pronto."));
            return;
        }
        GoTo(degrees);
        Note(L.F($"vai a {degrees}°"));
    }

    private void Note(string what) => Log4OmStatus = L.F($"{DateTime.Now:HH:mm:ss}  da Log4OM: {what}");
}
