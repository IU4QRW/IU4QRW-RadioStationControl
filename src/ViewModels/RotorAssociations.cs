using System.Collections.ObjectModel;
using DualRigControl.Common;

namespace DualRigControl.ViewModels;

/// <summary>I rotori associati a una radio: la scheda della radio mostra per ognuno un piccolo widget di puntamento.</summary>
public sealed class RotorAssociations : ObservableObject
{
    public ObservableCollection<RotatorViewModel> Items { get; } = new();

    public bool HasAny => Items.Count > 0;

    /// <summary>Allinea l'elenco a quello voluto, senza ricostruirlo se è già uguale.</summary>
    public void Set(IReadOnlyList<RotatorViewModel> wanted)
    {
        if (Items.SequenceEqual(wanted)) return;
        Items.Clear();
        foreach (var rotor in wanted) Items.Add(rotor);
        Raise(nameof(HasAny));
    }
}

/// <summary>Una radio con rotori associati (Icom e FT-991A).</summary>
public interface IRotorAssociated
{
    RotorAssociations Rotors { get; }
}

/// <summary>Una radio fra cui scegliere nella scheda del rotore: spuntata se è associata a quel rotore.</summary>
public sealed class RotorRadioLink : ObservableObject
{
    private bool _linked;
    private readonly Action<RotorRadioLink, bool> _changed;

    public RotorRadioLink(string id, string name, bool linked, Action<RotorRadioLink, bool> changed)
    {
        Id = id;
        Name = name;
        _linked = linked;
        _changed = changed;
    }

    public string Id { get; }
    public string Name { get; }

    public bool IsLinked
    {
        get => _linked;
        set
        {
            if (!Set(ref _linked, value)) return;
            _changed(this, value);
        }
    }
}
