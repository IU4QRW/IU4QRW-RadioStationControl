using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Controls;
using DualRigControl.Geo;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>La mappa azimutale dentro la bussola: dove si trova l'antenna di questo rotore e lo zoom.</summary>
public sealed partial class RotatorViewModel
{
    private string _positionText = "";
    private string _pointerText = "";

    /// <summary>La posizione scritta dall'utente (locator o «latitudine, longitudine»): si salva se si capisce.</summary>
    public string PositionText
    {
        get => _positionText;
        set
        {
            if (!Set(ref _positionText, value ?? "")) return;
            if (_positionText.Trim().Length > 0 && Geodesy.ParsePosition(_positionText) == null)
            {
                Raise(nameof(PositionInfo));
                return;
            }
            _rotor.Position = _positionText.Trim();
            Store.Save("impostazioni.json", App);
            RaiseMap();
        }
    }

    private GeoPoint? Site => Geodesy.ParsePosition(_rotor.Position);

    public double Latitude => Site?.Lat ?? double.NaN;
    public double Longitude => Site?.Lon ?? double.NaN;
    public bool HasMap => Site != null;

    public string PositionInfo => _positionText.Trim().Length > 0 && Geodesy.ParsePosition(_positionText) == null
        ? L.T("Non capisco la posizione: scrivi un locator (per esempio JN61fv) o latitudine e longitudine (41.9, 12.5).")
        : Site is { } point
            ? $"{Math.Abs(point.Lat):0.00}° {(point.Lat >= 0 ? "N" : "S")}   {Math.Abs(point.Lon):0.00}° {(point.Lon >= 0 ? "E" : "O")}"
            : L.T("Scrivi il locator di dove si trova l'antenna (per esempio JN61fv) per vedere la mappa.");

    /// <summary>Il raggio della mappa in chilometri.</summary>
    public double MapRange
    {
        get => _rotor.MapRangeKm > 0 ? _rotor.MapRangeKm : Geodesy.HalfWorldKm;
        set
        {
            if (double.IsNaN(value) || value <= 0 || Math.Abs(value - MapRange) < 0.5) return;
            _rotor.MapRangeKm = Math.Min(value, Geodesy.HalfWorldKm);
            Raise();
            Raise(nameof(MapRangeText));
        }
    }

    public string MapRangeText => MapRange > Geodesy.HalfWorldKm - 500 ? L.T("Mondo intero") : L.F($"Raggio {MapRange:N0} km");

    /// <summary>Il punto sotto il mouse: direzione, distanza e stato.</summary>
    public string PointerText { get => _pointerText; set => Set(ref _pointerText, value); }

    // ---------- Puntamento con il locatore ----------

    private string _locatorTargetText = "";
    private bool _longPath;
    private ICommand? _goToLocatorCommand;

    /// <summary>Il locatore (o «latitudine, longitudine») della stazione da puntare.</summary>
    public string LocatorTargetText
    {
        get => _locatorTargetText;
        set
        {
            if (Set(ref _locatorTargetText, value ?? "")) Raise(nameof(LocatorTargetInfo));
        }
    }

    /// <summary>Punta dall'altra parte (percorso lungo): la direzione opposta a quella più breve.</summary>
    public bool LongPath
    {
        get => _longPath;
        set
        {
            if (Set(ref _longPath, value)) Raise(nameof(LocatorTargetInfo));
        }
    }

    public ICommand GoToLocatorCommand => _goToLocatorCommand ??= new RelayCommand(GoToLocator);

    /// <summary>La direzione (0…359) e la distanza per arrivare al locatore scritto, o il motivo per cui non si può.</summary>
    public bool TryLocatorBearing(out int degrees, out double kilometres, out string problem)
    {
        degrees = 0;
        kilometres = 0;
        problem = "";
        var text = _locatorTargetText.Trim();
        if (text.Length == 0)
        {
            problem = L.T("Scrivi il locatore (per esempio JN61fv) o la latitudine e longitudine di chi vuoi puntare.");
            return false;
        }
        if (Geodesy.ParsePosition(text) is not { } target)
        {
            problem = L.T("Non capisco il locatore: scrivi per esempio JN61fv oppure latitudine e longitudine (41.9, 12.5).");
            return false;
        }
        if (Site is not { } antenna)
        {
            problem = L.T("Scrivi prima la posizione dell'antenna (sopra, nella mappa).");
            return false;
        }
        var (bearing, distance) = Geodesy.To(antenna, target);
        if (distance < 1)
        {
            problem = L.T("Il locatore coincide con la posizione dell'antenna: non c'è una direzione.");
            return false;
        }
        if (_longPath)
        {
            bearing = (bearing + 180) % 360;
            distance = 2 * Math.PI * Geodesy.EarthRadiusKm - distance;
        }
        degrees = (int)Math.Round(bearing) % 360;
        kilometres = distance;
        return true;
    }

    /// <summary>Sotto il campo: la direzione che si prenderebbe, o che cosa manca.</summary>
    public string LocatorTargetInfo
    {
        get
        {
            if (!TryLocatorBearing(out var degrees, out var kilometres, out var problem)) return problem;
            var way = _longPath ? L.T("percorso lungo") : L.T("percorso breve");
            return L.F($"Direzione {degrees}° ({way}), distanza {kilometres:N0} km.");
        }
    }

    private void GoToLocator()
    {
        if (!TryLocatorBearing(out var degrees, out _, out var problem))
        {
            Status = problem;
            return;
        }
        GoTo(degrees);
    }

    private ICommand? _worldCommand, _countryCommand;
    public ICommand WorldMapCommand => _worldCommand ??= new RelayCommand(() => MapRange = Geodesy.HalfWorldKm);
    public ICommand CountryMapCommand => _countryCommand ??= new RelayCommand(() => MapRange = Compass.CountryRange);

    private void RaiseMap()
    {
        foreach (var name in new[] { nameof(Latitude), nameof(Longitude), nameof(HasMap), nameof(PositionInfo), nameof(LocatorTargetInfo) }) Raise(name);
    }
}
