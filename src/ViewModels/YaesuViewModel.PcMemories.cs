using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Input;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Le memorie sul PC, con gli stessi comandi delle schede Icom.</summary>
public sealed partial class YaesuViewModel
{
    public ObservableCollection<YaesuMemory> Memories { get; } = new();
    public ICollectionView PcMemoryView { get; private set; } = null!;

    private YaesuMemory? _selectedMemory;
    private string _search = "";

    public ICommand AddMemoryCommand { get; private set; } = null!;
    public ICommand RecallMemoryCommand { get; private set; } = null!;
    public ICommand UpdateMemoryCommand { get; private set; } = null!;
    public ICommand DeleteMemoryCommand { get; private set; } = null!;
    public ICommand BackToVfoCommand { get; private set; } = null!;
    public ICommand CopyRadioToPcCommand { get; private set; } = null!;

    private void CreatePcMemories()
    {
        foreach (var memory in Store.Load<List<YaesuMemory>>(_memoryFile) ?? new()) Hook(memory);
        PcMemoryView = CollectionViewSource.GetDefaultView(Memories);
        PcMemoryView.Filter = item => _search.Length == 0 || item is YaesuMemory m &&
            $"{m.Name} {m.Group} {m.Notes} {m.FrequencyText} {m.ModeText}".Contains(_search, StringComparison.OrdinalIgnoreCase);
        AddMemoryCommand = new RelayCommand(AddMemory);
        RecallMemoryCommand = new RelayCommand(() => Recall(SelectedMemory));
        UpdateMemoryCommand = new RelayCommand(() => UpdateMemory(SelectedMemory));
        DeleteMemoryCommand = new RelayCommand(() => DeleteMemory(SelectedMemory));
        BackToVfoCommand = new RelayCommand(BackToVfo);
        CopyRadioToPcCommand = new RelayCommand(() => CopyRadioChannelsToPc());
    }

    public YaesuMemory? SelectedMemory
    {
        get => _selectedMemory;
        set => Set(ref _selectedMemory, value);
    }

    public string Search
    {
        get => _search;
        set
        {
            if (Set(ref _search, value ?? "")) PcMemoryView.Refresh();
        }
    }

    private void Hook(YaesuMemory memory)
    {
        memory.Edited += SaveMemories;
        Memories.Add(memory);
    }

    private void AddMemory()
    {
        if (!HasState)
        {
            Status = L.T("Collega la radio per salvare la frequenza attuale.");
            return;
        }
        Search = "";
        var memory = new YaesuMemory
        {
            Name = $"{ModeBadge} {Scales.FormatFrequency(_frequency)}", FrequencyHz = _frequency, Mode = DisplayedMode,
            Settings = CaptureSettings(DisplayedMode),
        };
        Hook(memory);
        SelectedMemory = memory;
        SaveMemories();
        Status = L.T("Sintonia salvata sul PC. Doppio clic sul nome per cambiarlo.");
    }

    /// <summary>Le impostazioni che la radio ha detto fin qui, per il modo dato.</summary>
    private Dictionary<string, int>? CaptureSettings(char mode)
    {
        var result = new Dictionary<string, int>();
        foreach (var key in YaesuMemorySettings.Keys)
            if (YaesuMemorySettings.Applies(key, mode) && YaesuControl.Reading(State, key) is { } value) result[key] = value;
        if (State.Values != null)
        {
            result["RT"] = State.RxClarifier ? 1 : 0;
            result["XT"] = State.TxClarifier ? 1 : 0;
            if (State.RxClarifier || State.TxClarifier) result[YaesuMemorySettings.Clarifier] = State.ClarifierHz;
        }
        return result.Count == 0 ? null : result;
    }

    /// <summary>Rimette le impostazioni di una memoria. Con la sola sintonia (stazione condivisa) non si mandano.</summary>
    private void ApplySettings(YaesuMemory memory)
    {
        if (memory.Settings is not { } settings || State.Role is "tune" or "listen") return;
        foreach (var key in YaesuMemorySettings.Keys)
        {
            if (!settings.TryGetValue(key, out var value) || !YaesuMemorySettings.Applies(key, memory.Mode)) continue;
            if (key is "RT" or "XT") Send(key, key + (value != 0 ? "1;" : "0;"));
            else if (key != YaesuMemorySettings.Clarifier)
                Send(key, YaesuCat.Setting(key).Command(YaesuMemorySettings.ForCommand(key, value)));
        }
        if (!settings.TryGetValue(YaesuMemorySettings.Clarifier, out var hz)) return;
        SendCat("RC;");
        if (hz != 0) SendCat((hz > 0 ? "RU" : "RD") + Math.Min(Math.Abs(hz), 9999).ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + ";");
    }

    public void Recall(YaesuMemory? memory)
    {
        if (memory == null) return;
        if (Link == null)
        {
            Status = L.T("Collega la radio per richiamare una memoria.");
            return;
        }
        LeaveMemory();
        SendCat(YaesuCat.Mode(memory.Mode));
        SetFrequency(memory.FrequencyHz);
        ApplySettings(memory);
    }

    /// <summary>«Aggiorna»: la memoria scelta prende la sintonia attuale; nome, gruppo e note restano.</summary>
    public void UpdateMemory(YaesuMemory? memory)
    {
        if (memory == null)
        {
            Status = L.T("Scegli prima la memoria da aggiornare.");
            return;
        }
        if (!HasState)
        {
            Status = L.T("Collega la radio per prendere la sintonia attuale.");
            return;
        }
        var hz = _frequency;
        var mode = DisplayedMode;
        if (!Confirm(L.T("Aggiornare la memoria?"),
                L.F($"«{memory.Name}» ({memory.FrequencyText} {memory.ModeText}) prenderà la sintonia attuale ") +
                $"{Scales.FormatFrequency(hz)} {YaesuCat.ModeName(mode)}.")) return;
        memory.Retune(hz, mode, CaptureSettings(mode));
    }

    public void DeleteMemory(YaesuMemory? memory)
    {
        if (memory == null) return;
        if (!Confirm(L.T("Eliminare la memoria?"), $"«{memory.Name}»  {memory.FrequencyText} MHz")) return;
        if (Memories.Remove(memory)) SaveMemories();
    }

    /// <summary>Mette una memoria subito prima (o subito dopo) un'altra.</summary>
    public bool MovePcMemory(YaesuMemory item, YaesuMemory target, bool after)
    {
        var from = Memories.IndexOf(item);
        var to = Memories.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return false;
        if (after) to++;
        // Togliendo la memoria dal suo posto, quelle che la seguono salgono di uno.
        if (from < to) to--;
        if (to == from) return false;
        Memories.Move(from, to);
        SelectedMemory = item;
        SaveMemories();
        Status = L.F($"«{item.Name}» spostata.");
        return true;
    }

    /// <summary>Sposta di un posto, o in cima o in fondo, rispetto alle memorie che si vedono (anche con «Cerca»).</summary>
    public bool MovePcMemory(YaesuMemory? item, MemoryMove move)
    {
        if (item == null)
        {
            Status = L.T("Scegli prima la memoria da spostare.");
            return false;
        }
        var visible = PcMemoryView.Cast<YaesuMemory>().ToList();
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

    private void SaveMemories()
    {
        if (!Store.Save(_memoryFile, Memories.ToList())) Status = L.T("Non riesco a salvare le memorie sul PC.");
    }

    /// <summary>«Torna a VFO», come nelle schede Icom.</summary>
    private void BackToVfo()
    {
        if (!IsOnline) Status = L.T("La radio non è collegata.");
        else if (!InMemoryMode) Status = L.T("La radio è già in VFO.");
        else LeaveMemory();
    }

    /// <summary>I canali letti dalla radio, aggiunti alle memorie sul PC (senza doppioni).</summary>
    public int CopyRadioChannelsToPc()
    {
        var added = 0;
        foreach (var row in RadioMemories)
        {
            if (row.Channel is not { } channel) continue;
            var name = channel.Tag.Length > 0 ? channel.Tag : L.F($"Canale {row.Label}");
            if (Memories.Any(m => m.FrequencyHz == channel.FrequencyHz && m.Mode == channel.Mode && m.Name == name)) continue;
            Hook(new YaesuMemory
            {
                Name = name, Group = L.T("Dalla radio"), FrequencyHz = channel.FrequencyHz, Mode = channel.Mode,
                Settings = ChannelSettings(channel),
            });
            added++;
        }
        if (added > 0) SaveMemories();
        MemoryProgress = added == 0 ? L.T("Niente di nuovo da copiare (leggi prima i canali dalla radio).")
            : L.F($"Copiati {added} canali nell'archivio del PC.");
        return added;
    }

    /// <summary>Ciò che un canale della radio dice di sé: clarifier e, in FM, tipo di tono e ripetitore.</summary>
    private static Dictionary<string, int> ChannelSettings(YaesuChannel channel)
    {
        // Clarifier a zero: come spento.
        var shifted = channel.ClarifierHz != 0;
        var result = new Dictionary<string, int>
        {
            ["RT"] = shifted && channel.RxClarifier ? 1 : 0, ["XT"] = shifted && channel.TxClarifier ? 1 : 0,
        };
        if (shifted && (channel.RxClarifier || channel.TxClarifier)) result[YaesuMemorySettings.Clarifier] = channel.ClarifierHz;
        if (YaesuCat.IsFm(channel.Mode))
        {
            result["CT0"] = Math.Clamp(channel.ToneMode - '0', 0, 4);
            result["OS0"] = Math.Clamp(channel.Shift - '0', 0, 2);
        }
        return result;
    }

    // ---------- CSV, nello stesso formato delle schede Icom ----------

    /// <summary>Come le Icom chiamano i modi: nome e «modo dati».</summary>
    private static (string Name, bool Data) CsvMode(char mode) => YaesuCat.ModeName(mode) switch
    {
        "CW-U" => ("CW", false),
        "CW-L" => ("CW-R", false),
        "RTTY-L" => ("RTTY", false),
        "RTTY-U" => ("RTTY-R", false),
        "DATA-U" => ("USB", true),
        "DATA-L" => ("LSB", true),
        "DATA-FM" => ("FM", true),
        var name => (name, false),
    };

    private static char? ModeFromCsv(string name, bool data)
    {
        foreach (var mode in YaesuCat.Modes)
        {
            var (csv, isData) = CsvMode(mode.Code);
            if (isData == data && csv.Equals(name, StringComparison.OrdinalIgnoreCase)) return mode.Code;
        }
        // Anche i nomi della FT-991A («CW-U», «DATA-U») sono accettati.
        return YaesuCat.Modes.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Code;
    }

    public bool ExportPcMemories(string path)
    {
        // Il «modo» passato a MemoryCsv è il codice CAT della FT-991A.
        var list = Memories.Select(m => new PcMemory
        {
            Name = m.Name, Group = m.Group, Notes = m.Notes, FrequencyHz = m.FrequencyHz, Mode = m.Mode,
            DataMode = CsvMode(m.Mode).Data, Settings = m.Settings,
        }).ToList();
        try
        {
            MemoryCsv.Export(path, list, code => CsvMode((char)code).Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = L.T("Esportazione non riuscita: ") + ex.Message;
            return false;
        }
        Status = L.F($"Esportate {list.Count} memorie.");
        return true;
    }

    public bool ImportPcMemories(string path)
    {
        List<PcMemory> imported;
        try
        {
            // MemoryCsv dà il nome del modo; il «modo dati» arriva dopo, quindi qui si passa solo un indice al nome.
            var names = new List<string>();
            imported = MemoryCsv.Import(path, name =>
            {
                if (ModeFromCsv(name, false) == null && ModeFromCsv(name, true) == null) return null;
                names.Add(name);
                return names.Count - 1;
            });
            foreach (var memory in imported) memory.Mode = ModeFromCsv(names[memory.Mode], memory.DataMode) ?? ModeFromCsv(names[memory.Mode], false) ?? 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = L.T("Importazione non riuscita: ") + ex.Message;
            return false;
        }
        var usable = imported.Where(m => m.Mode != 0 && m.FrequencyHz >= YaesuCat.MinimumHz && m.FrequencyHz <= YaesuCat.MaximumHz).ToList();
        foreach (var memory in usable)
            Hook(new YaesuMemory
            {
                Name = memory.Name, Group = memory.Group, Notes = memory.Notes, FrequencyHz = memory.FrequencyHz,
                Mode = (char)memory.Mode, Settings = memory.Settings,
            });
        if (usable.Count > 0) SaveMemories();
        Status = L.F($"Importate {usable.Count} memorie") +
                 (usable.Count < imported.Count ? L.F($" ({imported.Count - usable.Count} non adatte a questa radio ignorate).") : ".");
        return true;
    }
}
