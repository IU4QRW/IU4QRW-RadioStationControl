using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Storage;
using Microsoft.Win32;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Memorie della radio (canali interni) e archivio illimitato sul PC.</summary>
public sealed partial class RadioViewModel
{
    private MemoryGroupDef _memoryGroup = null!;
    private readonly Dictionary<int, List<RadioMemoryRow>> _rowsByGroup = new();
    private CancellationTokenSource? _memoryTask;
    private bool _memoryBusy;
    private double _memoryProgress;
    private string _memoryStatus = L.T("Premi «Leggi dalla radio» per vedere i canali.");
    private string _search = "";
    private RadioMemoryRow? _selectedRadioMemory;
    private PcMemoryItem? _selectedPcMemory;
    private DispatcherTimer? _saveTimer;
    private bool _memoriesDirty;

    public MemoryGroupDef[] MemoryGroups => Profile.MemoryGroups;
    public bool HasMemoryGroups => Profile.MemoryGroups.Length > 1;
    public ObservableCollection<RadioMemoryRow> RadioMemories { get; } = new();
    public ObservableCollection<PcMemoryItem> PcMemories { get; } = new();
    public ICollectionView PcMemoryView { get; private set; } = null!;

    public MemoryGroupDef SelectedMemoryGroup
    {
        get => _memoryGroup;
        set
        {
            if (value == null || MemoryBusy || !Set(ref _memoryGroup, value)) return;
            ShowGroup();
        }
    }

    public RadioMemoryRow? SelectedRadioMemory
    {
        get => _selectedRadioMemory;
        set
        {
            if (Set(ref _selectedRadioMemory, value)) ChannelName = value?.Name ?? "";
        }
    }

    private string _channelName = "";

    /// <summary>Nome da scrivere nel canale della radio.</summary>
    public string ChannelName
    {
        get => _channelName;
        set => Set(ref _channelName, value ?? "");
    }

    public int ChannelNameLength => Profile.MemoryNameLength;

    public PcMemoryItem? SelectedPcMemory
    {
        get => _selectedPcMemory;
        set => Set(ref _selectedPcMemory, value);
    }

    public bool MemoryBusy
    {
        get => _memoryBusy;
        private set
        {
            if (!Set(ref _memoryBusy, value)) return;
            Raise(nameof(MemoryIdle));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool MemoryIdle => !MemoryBusy;

    public double MemoryProgress
    {
        get => _memoryProgress;
        private set => Set(ref _memoryProgress, value);
    }

    public string MemoryStatus
    {
        get => _memoryStatus;
        private set => Set(ref _memoryStatus, value);
    }

    public string Search
    {
        get => _search;
        set
        {
            if (Set(ref _search, value ?? "")) PcMemoryView.Refresh();
        }
    }

    private string MemoryFile => $"memorie-{Device.DataKey}.json";

    private string ModeNameOf(int code) => Profile.ModeName((byte)code);

    private void CreateMemories()
    {
        _memoryGroup = Profile.MemoryGroups[0];
        ShowGroup();

        var saved = Store.ReadOnly ? null : Store.Load<List<PcMemory>>(MemoryFile);
        foreach (var memory in saved ?? ExampleMemories()) AddPcItem(memory);
        PcMemoryView = CollectionViewSource.GetDefaultView(PcMemories);
        PcMemoryView.Filter = o =>
        {
            if (_search.Length == 0 || o is not PcMemoryItem m) return true;
            return $"{m.Name} {m.Group} {m.Notes} {m.FrequencyText} {m.ModeText}".Contains(_search, StringComparison.OrdinalIgnoreCase);
        };
        PcMemories.CollectionChanged += (_, _) => MarkDirty();
        WatchMemorySorting();
        _memoriesDirty = false;
    }

    /// <summary>Esempi mostrati al primo avvio: frequenze di chiamata comuni, da modificare a piacere.</summary>
    private List<PcMemory> ExampleMemories()
    {
        PcMemory M(string name, string group, long hz, int mode, bool data = false) =>
            new() { Name = name, Group = group, FrequencyHz = hz, Mode = mode, DataMode = data };

        if (!Profile.IsVhfUhf)
            return new()
            {
                M("FT8 40 m", L.T("Digitali"), 7_074_000, 0x01, true),
                M("FT8 20 m", L.T("Digitali"), 14_074_000, 0x01, true),
                M(L.T("CW QRP 20 m"), "CW", 14_060_000, 0x03),
                M(L.T("SSB QRP 20 m"), L.T("Fonia"), 14_285_000, 0x01),
                M(L.T("6 m chiamata SSB"), L.T("Fonia"), 50_150_000, 0x01),
            };

        var repeater = M(L.T("Ripetitore (esempio)"), L.T("Ripetitori"), 145_600_000, 0x05);
        repeater.Duplex = 1;
        repeater.OffsetHz = 600_000;
        repeater.ToneType = 1;
        return new()
        {
            M(L.T("2 m SSB chiamata"), L.T("Fonia"), 144_300_000, 0x01),
            M(L.T("2 m FM chiamata"), "FM", 145_500_000, 0x05),
            M(L.T("70 cm SSB chiamata"), L.T("Fonia"), 432_200_000, 0x01),
            M(L.T("70 cm FM chiamata"), "FM", 433_500_000, 0x05),
            M(L.T("23 cm SSB"), L.T("Fonia"), 1_296_200_000, 0x01),
            repeater,
        };
    }

    private PcMemoryItem AddPcItem(PcMemory memory)
    {
        var item = new PcMemoryItem(memory, ModeNameOf, DescribeSettings);
        item.Edited += MarkDirty;
        PcMemories.Add(item);
        return item;
    }

    private void MarkDirty()
    {
        _memoriesDirty = true;
        _saveTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) => SaveMemories(), _dispatcher);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveMemories()
    {
        _saveTimer?.Stop();
        if (!_memoriesDirty) return;
        if (Store.Save(MemoryFile, PcMemories.Select(m => m.Data).ToList())) _memoriesDirty = false;
        else MemoryStatus = L.T("Non riesco a salvare le memorie sul disco.");
    }

    // ---------- Canali della radio ----------

    private List<RadioMemoryRow> RowsFor(MemoryGroupDef group)
    {
        if (_rowsByGroup.TryGetValue(group.Code, out var rows)) return rows;
        var channels = group.Labels is { } labels
            ? labels.Select((label, number) => (Number: number, Label: label))
            : Enumerable.Range(Profile.FirstMemoryChannel, Profile.LastMemoryChannel - Profile.FirstMemoryChannel + 1)
                .Select(number => (Number: number, Label: Profile.ChannelLabel(number)));
        rows = channels
            .Select(c => new RadioMemoryRow { Group = group.Code, Channel = c.Number, Label = c.Label, ModeName = Profile.ModeName })
            .ToList();
        _rowsByGroup[group.Code] = rows;
        return rows;
    }

    private void ShowGroup()
    {
        RadioMemories.Clear();
        foreach (var row in RowsFor(_memoryGroup)) RadioMemories.Add(row);
        SelectedRadioMemory = RadioMemories.FirstOrDefault();
    }

    private bool ReadyForMemory()
    {
        if (_client != null && LinkState == LinkState.Online && !MemoryBusy) return true;
        if (!MemoryBusy) MemoryStatus = L.T("La radio non è collegata.");
        return false;
    }

    private void CancelMemoryTask() => _memoryTask?.Cancel();

    private async Task<MemoryRecord?> ReadChannelAsync(CivClient client, int group, int channel)
    {
        var request = new byte[] { 0x1A, 0x00 }.Concat(MemoryRecord.Address(Profile, group, channel)).ToArray();
        var reply = await client.RequestAsync(request);
        return reply == null || reply.IsNg ? null : MemoryRecord.Parse(Profile, reply.Body);
    }

    private static async Task<bool> AcceptedAsync(CivClient client, params byte[] body) =>
        (await client.RequestAsync(body))?.IsOk == true;

    public async Task ReadRadioMemoriesAsync()
    {
        if (!ReadyForMemory()) return;
        var client = _client!;
        var group = _memoryGroup;
        var rows = RowsFor(group);
        using var cancel = new CancellationTokenSource();
        _memoryTask = cancel;
        MemoryBusy = true;
        var used = 0;
        var failures = 0;
        try
        {
            for (var i = 0; i < rows.Count && !cancel.IsCancellationRequested; i++)
            {
                MemoryStatus = L.F($"Lettura canale {rows[i].Label}…");
                MemoryProgress = (i + 1) * 100.0 / rows.Count;
                var record = await ReadChannelAsync(client, group.Code, rows[i].Channel);
                if (record == null)
                {
                    if (++failures >= 5) break;
                    continue;
                }
                failures = 0;
                rows[i].Record = record;
                if (!record.Empty) used++;
            }
            MemoryStatus = failures >= 5 ? L.T("La radio non risponde alla lettura delle memorie.")
                : cancel.IsCancellationRequested ? L.T("Lettura annullata.")
                : L.F($"Lettura completata: {used} canali occupati su {rows.Count}.");
        }
        finally
        {
            _memoryTask = null;
            MemoryBusy = false;
            MemoryProgress = 0;
        }
    }

    // Vero mentre il richiamo di un canale sta cambiando lo stato della radio:
    // sintonia, modo e trasmissione restano bloccati.
    private bool _radioSequence;

    private void BeginRecall()
    {
        MemoryBusy = true;
        SetTransmit(false);
        _radioSequence = true;
    }

    private async Task SelectRadioChannelAsync(CivClient client, RadioMemoryRow row)
    {
        // Prima il gruppo: un byte sull'IC-9700, due sull'IC-705.
        if (Profile.MemoryGroupBytes == 1) await client.RequestAsync(new byte[] { 0x08, 0xA0, CivBcd.ToByte(row.Group) });
        else if (Profile.MemoryGroupBytes == 2)
            await client.RequestAsync(new byte[] { 0x08, 0xA0 }.Concat(CivBcd.EncodeLevel(row.Group)).ToArray());
        var number = CivBcd.EncodeLevel(row.Channel);
        if (!await AcceptedAsync(client, 0x08, number[0], number[1]))
            throw new InvalidOperationException(L.T("la radio ha rifiutato la selezione del canale"));
    }

    public async Task RecallRadioMemoryAsync(RadioMemoryRow? row)
    {
        if (row == null || !ReadyForMemory()) return;
        var client = _client!;
        BeginRecall();
        try
        {
            await SelectRadioChannelAsync(client, row);
            _radioSequence = false;
            MemoryMode = true;
            MemoryLabel = $"MEM {row.Label}";
            _userTunedAt = _userModeAt = -10_000;
            RereadOperatingState();
            MemoryStatus = L.F($"Radio in modo memoria sul canale {row.Label}.");
        }
        catch (InvalidOperationException ex)
        {
            MemoryStatus = L.F($"Richiamo non riuscito: {ex.Message}.");
        }
        finally
        {
            _radioSequence = false;
            MemoryBusy = false;
        }
    }

    private void BackToVfo()
    {
        MemoryMode = false;
        Send(0x07);
        _userTunedAt = _userModeAt = -10_000;
        RereadOperatingState();
    }

    private async Task MemoryToVfoAsync()
    {
        if (!ReadyForMemory() || !MemoryMode) return;
        await _client!.RequestAsync(new byte[] { 0x0A });
        BackToVfo();
        MemoryStatus = L.T("Contenuto della memoria copiato nel VFO.");
    }

    /// <summary>
    /// Scrive la sintonia attuale in un canale della radio con un unico messaggio 1A 00:
    /// il VFO non viene toccato. Poi rilegge il canale per verificare.
    /// </summary>
    public async Task WriteRadioMemoryAsync(RadioMemoryRow? row)
    {
        if (row == null || !ReadyForMemory()) return;
        var client = _client!;
        var hz = Frequency;
        var mode = _mode;
        var fm = ModeName is "FM" or "DV";
        var duplex = fm && Duplex?.Selected != null ? Duplex.Selected.Value - 0x10 : 0;
        var offsetHz = (long)((ParseKilohertz(OffsetText) ?? 0) * 1000);
        var toneType = !fm ? 0 : Dtcs is { IsOn: true } ? 3 : ToneSquelch.IsOn ? 2 : RepeaterTone.IsOn ? 1 : 0;
        var name = ChannelName.Trim();

        if (Profile.IsVhfUhf && Profile.MemoryGroups.ToList().FindIndex(g => g.Code == row.Group) != BandIndex(hz))
        {
            MemoryStatus = L.T("La frequenza attuale appartiene a un'altra banda: scegli il gruppo di memorie corrispondente.");
            return;
        }

        var draft = new MemoryRecord
        {
            Group = row.Group, Channel = row.Channel, FrequencyHz = hz, Mode = mode, Filter = (byte)_filter,
            DataValue = DataMode ? 1 : 0, ToneType = toneType, Duplex = duplex, OffsetHz = offsetHz,
            RepeaterTone = RepeaterToneFrequency.Selected.Hz, SquelchTone = ToneSquelchFrequency.Selected.Hz,
            DtcsCode = DtcsCode?.Selected.Code ?? 23, Name = name,
        };

        var current = row.HasData ? L.F($"Il canale contiene {row.FrequencyText} {row.Name} e verrà sovrascritto.")
            : row.Record == null ? L.T("Il contenuto attuale del canale non è stato letto: verrà sovrascritto.")
            : L.T("Il canale è vuoto.");
        if (!Confirm(L.F($"Scrivere il canale {row.Label}?"),
                L.F($"{Scales.FormatFrequency(hz)} {ModeBadge}  {name}\n(senza split)\n\n{current}"))) return;

        // La conferma lascia passare del tempo: la radio potrebbe essersi scollegata.
        if (!ReferenceEquals(client, _client) || !ReadyForMemory()) return;
        MemoryBusy = true;
        try
        {
            var existing = await ReadChannelAsync(client, row.Group, row.Channel)
                           ?? throw new InvalidOperationException(L.T("non riesco a leggere il canale"));
            // Se la radio usa una lunghezza diversa da quella prevista, non si scrive nulla.
            if (!existing.Empty && !existing.Complete)
                throw new InvalidOperationException(L.T("il canale ha un formato diverso da quello previsto per questo modello"));
            if (!existing.Empty)
            {
                // Si conservano i campi che qui non si modificano (D-STAR, DTCS, selezione di scansione).
                draft = draft with
                {
                    SplitSelect = (byte)(existing.SplitSelect & 0x0F), DigitalSquelch = existing.DigitalSquelch,
                    DtcsPolarity = existing.DtcsPolarity, DvCode = existing.DvCode,
                    UrCall = existing.UrCall, R1Call = existing.R1Call, R2Call = existing.R2Call,
                };
            }

            if (!await AcceptedAsync(client, draft.WriteCommand(Profile)))
                throw new InvalidOperationException(L.T("la radio ha rifiutato la scrittura"));

            var check = await ReadChannelAsync(client, row.Group, row.Channel);
            if (check != null) row.Record = check;
            MemoryStatus = check is { Empty: false } && check.FrequencyHz == hz && check.Mode == mode
                           && check.ToneType == toneType && check.Name == name
                ? L.F($"Canale {row.Label} scritto e verificato.")
                : L.F($"Canale {row.Label}: la rilettura non coincide. Controlla sulla radio.");
        }
        catch (InvalidOperationException ex)
        {
            MemoryStatus = L.F($"Scrittura non riuscita: {ex.Message}.");
        }
        finally { MemoryBusy = false; }
    }

    private int BandIndex(long hz) => hz >= 1_000_000_000 ? 2 : hz >= 400_000_000 ? 1 : 0;

    public async Task ClearRadioMemoryAsync(RadioMemoryRow? row)
    {
        if (row == null || !ReadyForMemory()) return;
        // Dal manuale dell'IC-705: i canali di chiamata non si possono cancellare.
        if (Profile.MemoryGroups.Any(g => g.Code == row.Group && g.Labels != null))
        {
            MemoryStatus = L.T("I canali di chiamata non si cancellano: si possono solo riscrivere.");
            return;
        }
        var client = _client!;
        if (!Confirm(L.F($"Cancellare il canale {row.Label}?"),
                L.F($"{row.FrequencyText} {row.Name}\n\nIl canale viene cancellato nella radio. L'operazione non si può annullare."))) return;
        if (!ReferenceEquals(client, _client) || !ReadyForMemory()) return;
        MemoryBusy = true;
        try
        {
            if (!await AcceptedAsync(client, MemoryRecord.EraseCommand(Profile, row.Group, row.Channel)))
                throw new InvalidOperationException(L.T("la radio ha rifiutato la cancellazione"));
            var check = await ReadChannelAsync(client, row.Group, row.Channel);
            if (check != null) row.Record = check;
            MemoryStatus = check is { Empty: true }
                ? L.F($"Canale {row.Label} cancellato.")
                : L.F($"Canale {row.Label}: cancellazione non confermata. Controlla sulla radio.");
        }
        catch (InvalidOperationException ex)
        {
            MemoryStatus = L.F($"Cancellazione non riuscita: {ex.Message}.");
        }
        finally { MemoryBusy = false; }
    }


    // ---------- Archivio sul PC ----------

    private PcMemory Capture(string name, string group, string notes)
    {
        var fm = ModeName is "FM" or "DV";
        var duplex = fm && Duplex?.Selected != null ? Duplex.Selected.Value - 0x10 : 0;
        var offsetHz = 0L;
        if (duplex != 0 && ParseKilohertz(OffsetText) is { } khz) offsetHz = (long)(khz * 1000);
        var toneType = !fm ? 0 : Dtcs is { IsOn: true } ? 3 : ToneSquelch.IsOn ? 2 : RepeaterTone.IsOn ? 1 : 0;
        return new PcMemory
        {
            Name = name, Group = group, Notes = notes, FrequencyHz = Frequency, Mode = _mode, Filter = _filter,
            DataMode = DataMode, Duplex = duplex, OffsetHz = offsetHz, ToneType = toneType,
            ToneHz = toneType == 2 ? ToneSquelchFrequency.Selected.Hz : RepeaterToneFrequency.Selected.Hz,
            Settings = CaptureSettings(toneType),
        };
    }

    private static decimal? ParseKilohertz(string text) =>
        decimal.TryParse((text ?? "").Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;

    private void AddCurrentMemory()
    {
        Search = "";
        var item = AddPcItem(Capture($"{ModeBadge} {Scales.FormatFrequency(Frequency)}", "", ""));
        SelectedPcMemory = item;
        MemoryStatus = L.T("Sintonia salvata sul PC. Doppio clic sul nome per cambiarlo.");
    }

    public void RecallPcMemory(PcMemoryItem? item)
    {
        if (item == null || _radioSequence) return;
        var m = item.Data;
        if (!Profile.CanReceive(m.FrequencyHz) || Profile.Mode((byte)m.Mode) == null)
        {
            MemoryStatus = L.F($"Questa memoria non è utilizzabile con {Profile.Name}.");
            return;
        }
        SetTransmit(false);
        if (MemoryMode) BackToVfo();
        Tune(m.FrequencyHz);
        SetMode((byte)m.Mode, Math.Clamp(m.Filter, 1, 3));
        DataMode = m.DataMode;
        if (ModeName is "FM" or "DV")
        {
            if (Duplex != null)
            {
                var option = Duplex.Options.FirstOrDefault(o => o.Value == 0x10 + m.Duplex) ?? Duplex.Options[0];
                Duplex.SetDefault(option.Value);
                Send(0x0F, option.Value);
                Raise(nameof(Duplex));
                if (m.Duplex != 0)
                {
                    OffsetText = (m.OffsetHz / 1000.0).ToString("0.###");
                    ApplyOffset();
                }
            }
            // Si invia sempre, anche se l'interfaccia crede già di essere allineata con la radio.
            if (m.ToneType == 1) RepeaterToneFrequency.Selected = ToneParam.Nearest(m.ToneHz);
            if (m.ToneType == 2) ToneSquelchFrequency.Selected = ToneParam.Nearest(m.ToneHz);
            if (m.ToneType is 1 or 2)
                SendCommand(new byte[] { 0x1B, (byte)(m.ToneType - 1) }.Concat(CivBcd.EncodeTone(m.ToneHz)).ToArray());
            if (m.ToneType == 3 && m.Settings?.TryGetValue(DtcsSetting, out var dtcs) == true) DtcsCode?.Restore(dtcs);
            if (Dtcs != null) Dtcs.IsOn = m.ToneType == 3;
            RepeaterTone.IsOn = m.ToneType == 1;
            ToneSquelch.IsOn = m.ToneType == 2;
            Send(0x16, 0x42, (byte)(m.ToneType == 1 ? 1 : 0));
            Send(0x16, 0x43, (byte)(m.ToneType == 2 ? 1 : 0));
        }
        ApplySettings(m);
        MemoryStatus = L.F($"Richiamata «{m.Name}».");
    }

    private void UpdatePcMemory()
    {
        var item = SelectedPcMemory;
        if (item == null) return;
        if (!Confirm(L.T("Aggiornare la memoria?"), L.F($"«{item.Name}» ({item.FrequencyText}) prenderà la sintonia attuale {Scales.FormatFrequency(Frequency)} {ModeBadge}."))) return;
        item.Replace(Capture(item.Name, item.Group, item.Notes));
    }

    private void DeletePcMemory()
    {
        var item = SelectedPcMemory;
        if (item == null || !Confirm(L.T("Eliminare la memoria?"), $"«{item.Name}»  {item.FrequencyText}")) return;
        PcMemories.Remove(item);
    }

    private void CopyRadioToPc()
    {
        var added = 0;
        foreach (var row in RowsFor(_memoryGroup).Where(row => row.Record is { Empty: false }))
        {
            var r = row.Record!;
            if (PcMemories.Any(m => m.Data.FrequencyHz == r.FrequencyHz && m.Data.Mode == r.Mode && m.Data.Name == r.Name)) continue;
            AddPcItem(new PcMemory
            {
                Name = r.Name.Length > 0 ? r.Name : L.F($"Canale {row.Label}"),
                Group = L.T("Dalla radio"), FrequencyHz = r.FrequencyHz, Mode = r.Mode, Filter = r.Filter,
                DataMode = r.DataMode, Duplex = r.Duplex, OffsetHz = r.OffsetHz, ToneType = r.ToneType,
                ToneHz = r.ToneType == 2 ? r.SquelchTone : r.RepeaterTone,
                Settings = r.ToneType == 3 ? new Dictionary<string, int> { [DtcsSetting] = r.DtcsCode } : null,
            });
            added++;
        }
        MemoryStatus = added == 0 ? L.T("Niente di nuovo da copiare (leggi prima i canali dalla radio).") : L.F($"Copiati {added} canali nell'archivio del PC.");
    }

    private void ExportCsv()
    {
        var dialog = new SaveFileDialog { Filter = L.T("File CSV|*.csv"), FileName = $"memorie-{Profile.Name}.csv" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            MemoryCsv.Export(dialog.FileName, PcMemories.Select(m => m.Data), ModeNameOf);
            MemoryStatus = L.F($"Esportate {PcMemories.Count} memorie.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MemoryStatus = L.T("Esportazione non riuscita: ") + ex.Message;
        }
    }

    private void ImportCsv()
    {
        var dialog = new OpenFileDialog { Filter = L.T("File CSV|*.csv|Tutti i file|*.*") };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var imported = MemoryCsv.Import(dialog.FileName, name => Profile.Modes.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Code);
            var usable = imported.Where(m => Profile.CanReceive(m.FrequencyHz)).ToList();
            foreach (var memory in usable) AddPcItem(memory);
            MemoryStatus = L.F($"Importate {usable.Count} memorie") +
                           (usable.Count < imported.Count ? L.F($" ({imported.Count - usable.Count} fuori copertura ignorate).") : ".");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MemoryStatus = L.T("Importazione non riuscita: ") + ex.Message;
        }
    }

    public ICommand ReadMemoriesCommand { get; private set; } = null!;
    public ICommand CancelMemoriesCommand { get; private set; } = null!;
    public ICommand RecallRadioMemoryCommand { get; private set; } = null!;
    public ICommand WriteRadioMemoryCommand { get; private set; } = null!;
    public ICommand ClearRadioMemoryCommand { get; private set; } = null!;
    public ICommand BackToVfoCommand { get; private set; } = null!;
    public ICommand MemoryToVfoCommand { get; private set; } = null!;
    public ICommand CopyRadioToPcCommand { get; private set; } = null!;
    public ICommand AddMemoryCommand { get; private set; } = null!;
    public ICommand RecallPcMemoryCommand { get; private set; } = null!;
    public ICommand UpdateMemoryCommand { get; private set; } = null!;
    public ICommand DeleteMemoryCommand { get; private set; } = null!;
    public ICommand ExportCommand { get; private set; } = null!;
    public ICommand ImportCommand { get; private set; } = null!;

    private void CreateMemoryCommands()
    {
        ReadMemoriesCommand = new RelayCommand(async _ => await ReadRadioMemoriesAsync(), _ => MemoryIdle);
        CancelMemoriesCommand = new RelayCommand(_ => CancelMemoryTask(), _ => MemoryBusy);
        RecallRadioMemoryCommand = new RelayCommand(async _ => await RecallRadioMemoryAsync(SelectedRadioMemory), _ => MemoryIdle);
        WriteRadioMemoryCommand = new RelayCommand(async _ => await WriteRadioMemoryAsync(SelectedRadioMemory), _ => MemoryIdle);
        ClearRadioMemoryCommand = new RelayCommand(async _ => await ClearRadioMemoryAsync(SelectedRadioMemory), _ => MemoryIdle);
        BackToVfoCommand = new RelayCommand(BackToVfo);
        MemoryToVfoCommand = new RelayCommand(async _ => await MemoryToVfoAsync(), _ => MemoryIdle);
        CopyRadioToPcCommand = new RelayCommand(CopyRadioToPc);
        AddMemoryCommand = new RelayCommand(AddCurrentMemory);
        RecallPcMemoryCommand = new RelayCommand(_ => RecallPcMemory(SelectedPcMemory), _ => SelectedPcMemory != null);
        UpdateMemoryCommand = new RelayCommand(_ => UpdatePcMemory(), _ => SelectedPcMemory != null);
        DeleteMemoryCommand = new RelayCommand(_ => DeletePcMemory(), _ => SelectedPcMemory != null);
        ExportCommand = new RelayCommand(ExportCsv);
        ImportCommand = new RelayCommand(ImportCsv);
    }
}
