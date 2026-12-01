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

    private ICommand? _worldCommand, _countryCommand;
    public ICommand WorldMapCommand => _worldCommand ??= new RelayCommand(() => MapRange = Geodesy.HalfWorldKm);
    public ICommand CountryMapCommand => _countryCommand ??= new RelayCommand(() => MapRange = Compass.CountryRange);

    private void RaiseMap()
    {
        foreach (var name in new[] { nameof(Latitude), nameof(Longitude), nameof(HasMap), nameof(PositionInfo) }) Raise(name);
    }
}
