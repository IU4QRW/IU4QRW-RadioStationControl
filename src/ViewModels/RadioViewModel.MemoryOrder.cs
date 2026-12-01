using System.Collections.Specialized;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

public enum MemoryMove { Top, Up, Down, Bottom }

/// <summary>
/// L'ordine delle memorie sul PC è quello scelto dall'utente e viene salvato così com'è.
/// L'ordinamento per colonna è solo un modo di guardare l'elenco: non lo cambia finché non lo si chiede.
/// </summary>
public sealed partial class RadioViewModel
{
    private static string SortedMessage =>
        L.T("L'elenco è ordinato per colonna: premi «Torna al mio ordine» (o «Tieni quest'ordine») e poi sposta.");

    /// <summary>L'elenco è mostrato ordinato per una colonna.</summary>
    public bool IsPcSorted => PcMemoryView.SortDescriptions.Count > 0;

    private void WatchMemorySorting() =>
        ((INotifyCollectionChanged)PcMemoryView.SortDescriptions).CollectionChanged += (_, _) => Raise(nameof(IsPcSorted));

    private List<PcMemoryItem> VisibleMemories() => PcMemoryView.Cast<PcMemoryItem>().ToList();

    /// <summary>Mette una memoria subito prima (o subito dopo) un'altra.</summary>
    public bool MovePcMemory(PcMemoryItem item, PcMemoryItem target, bool after)
    {
        if (IsPcSorted)
        {
            MemoryStatus = SortedMessage;
            return false;
        }
        var from = PcMemories.IndexOf(item);
        var to = PcMemories.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return false;
        if (after) to++;
        // Togliendo la memoria dal suo posto, quelle che la seguono salgono di uno.
        if (from < to) to--;
        if (to == from) return false;
        PcMemories.Move(from, to);
        SelectedPcMemory = item;
        MemoryStatus = L.F($"«{item.Name}» spostata.");
        return true;
    }

    /// <summary>Sposta di un posto, o in cima o in fondo, rispetto alle memorie che si vedono (anche con «Cerca»).</summary>
    public bool MovePcMemory(PcMemoryItem? item, MemoryMove move)
    {
        if (item == null)
        {
            MemoryStatus = L.T("Scegli prima la memoria da spostare.");
            return false;
        }
        if (IsPcSorted)
        {
            MemoryStatus = SortedMessage;
            return false;
        }
        var visible = VisibleMemories();
        var index = visible.IndexOf(item);
        if (index < 0) return false;
        var target = move switch
        {
            MemoryMove.Top => 0,
            MemoryMove.Up => index - 1,
            MemoryMove.Down => index + 1,
            _ => visible.Count - 1,
        };
        if (target < 0 || target >= visible.Count || target == index) return false;
        return MovePcMemory(item, visible[target], after: target > index);
    }

    /// <summary>Toglie l'ordinamento per colonna: si rivede l'ordine salvato.</summary>
    public void RestoreOwnOrder()
    {
        PcMemoryView.SortDescriptions.Clear();
        MemoryStatus = L.T("Elenco nel tuo ordine.");
    }

    /// <summary>
    /// L'ordine per colonna che si vede diventa quello salvato. Le memorie nascoste da «Cerca»
    /// restano al loro posto.
    /// </summary>
    public void KeepSortedOrder()
    {
        if (!IsPcSorted) return;
        if (!Confirm(L.T("Tenere quest'ordine?"),
                L.T("L'ordine che vedi diventerà il tuo ordine salvato. Quello di prima non si potrà recuperare."))) return;
        var visible = VisibleMemories();
        var wanted = PcMemories.ToList();
        var places = visible.Select(m => PcMemories.IndexOf(m)).OrderBy(i => i).ToList();
        for (var i = 0; i < visible.Count; i++) wanted[places[i]] = visible[i];
        PcMemoryView.SortDescriptions.Clear();
        for (var i = 0; i < wanted.Count; i++)
        {
            var current = PcMemories.IndexOf(wanted[i]);
            if (current != i) PcMemories.Move(current, i);
        }
        MemoryStatus = L.T("Nuovo ordine salvato.");
    }
}
