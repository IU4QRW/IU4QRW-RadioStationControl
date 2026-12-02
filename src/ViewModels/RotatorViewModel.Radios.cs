using System.Collections.ObjectModel;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Localization;
using DualRigControl.Storage;

namespace DualRigControl.ViewModels;

/// <summary>Le radio associate al rotore: nella loro scheda compare un piccolo widget per cambiare il puntamento.</summary>
public sealed partial class RotatorViewModel
{
    private ICommand? _nudgeCommand;

    /// <summary>Le radio fra cui scegliere (Icom e FT-991A), con la spunta di quelle associate.</summary>
    public ObservableCollection<RotorRadioLink> RadioLinks { get; } = new();

    public bool HasRadios => RadioLinks.Count > 0;

    /// <summary>Chi sa dire quali radio ci sono (id e nome della scheda); lo imposta la stazione base.</summary>
    public Func<IEnumerable<(string Id, string Name)>> RadiosProvider { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>Le associazioni sono cambiate: le schede delle radio devono mostrare o togliere il widget.</summary>
    public event Action? RadioLinksChanged;

    public bool IsAssociatedWith(string radioId) => radioId.Length > 0 && _rotor.RadioIds.Contains(radioId);

    /// <summary>Rilegge l'elenco delle radio (dopo aver aggiunto, tolto o rinominato dispositivi).</summary>
    public void RefreshRadioLinks()
    {
        var radios = RadiosProvider().ToList();
        // Le radio tolte non contano più: si toglie anche l'associazione.
        var gone = _rotor.RadioIds.Where(id => radios.All(r => r.Id != id)).ToList();
        if (gone.Count > 0)
        {
            foreach (var id in gone) _rotor.RadioIds.Remove(id);
            Store.Save("impostazioni.json", App);
        }
        RadioLinks.Clear();
        foreach (var (id, name) in radios) RadioLinks.Add(new RotorRadioLink(id, name, _rotor.RadioIds.Contains(id), LinkChanged));
        Raise(nameof(HasRadios));
    }

    private void LinkChanged(RotorRadioLink link, bool linked)
    {
        if (linked && !_rotor.RadioIds.Contains(link.Id)) _rotor.RadioIds.Add(link.Id);
        if (!linked) _rotor.RadioIds.Remove(link.Id);
        Store.Save("impostazioni.json", App);
        RadioLinksChanged?.Invoke();
    }

    /// <summary>Sposta il puntamento di qualche grado dalla direzione attuale (o da quella a cui sta andando).</summary>
    public ICommand NudgeCommand => _nudgeCommand ??= new RelayCommand(p =>
    {
        if (p is string text && int.TryParse(text, out var delta)) Nudge(delta);
    });

    public void Nudge(int degrees)
    {
        var from = IsMoving && !double.IsNaN(RotatorTarget) ? RotatorTarget : Azimuth;
        if (double.IsNaN(from))
        {
            Status = L.T("Collega il rotore per cambiare il puntamento.");
            return;
        }
        GoTo((((int)Math.Round(from) + degrees) % 360 + 360) % 360);
    }
}
