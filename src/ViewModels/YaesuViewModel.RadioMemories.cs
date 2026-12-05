using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Data;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Un canale della radio come è stato letto.</summary>
public sealed class YaesuRadioMemory : ObservableObject
{
    private YaesuChannel? _channel;
    private string _problem = L.N("da leggere");

    public YaesuRadioMemory(int number) => Number = number;

    public int Number { get; }
    public string Label => YaesuChannel.Label(Number);
    public YaesuChannel? Channel => _channel;
    public bool HasData => _channel != null;
    public bool IsRead => _problem.Length == 0 || _problem is "vuoto" or "senza risposta";

    public string Tag => _channel?.Tag ?? L.T(_problem);
    public string FrequencyText => _channel == null ? "" : (_channel.FrequencyHz / 1e6).ToString("0.000000", CultureInfo.CurrentCulture);
    public string ModeText => _channel == null ? "" : YaesuCat.ModeName(_channel.Mode);

    public string Extra => _channel == null ? "" : string.Join(" ", new[]
    {
        _channel.ToneMode switch { '1' => "TSQL", '2' => "TONE", '3' => "DCS", '4' => L.T("DCS out"), _ => "" },
        _channel.Shift switch { '1' => "+", '2' => "−", _ => "" },
        // A zero hertz il clarifier non cambia nulla (la radio vera lo segna acceso su ogni canale): non si mostra.
        (_channel.RxClarifier || _channel.TxClarifier) && _channel.ClarifierHz != 0
            ? "CLAR " + _channel.ClarifierHz.ToString("+0;-0", CultureInfo.CurrentCulture) : "",
    }.Where(t => t.Length > 0));

    public void Show(YaesuChannel? channel, string problem = "")
    {
        _channel = channel;
        _problem = channel != null ? "" : problem;
        foreach (var name in new[] { nameof(Channel), nameof(HasData), nameof(Tag), nameof(FrequencyText), nameof(ModeText), nameof(Extra) })
            Raise(name);
    }
}

/// <summary>Il contenuto precedente di un canale, messo da parte prima di scriverci sopra.</summary>
public sealed record YaesuMemoryBackup(DateTime Time, int Channel, string Previous);

public sealed partial class YaesuViewModel
{
    private YaesuRadioMemory? _selectedRadioMemory;
    private CancellationTokenSource? _memoryRead;
    private bool _showEmptyMemories;
    private bool _writingMemory;
    private string _memoryProgress = L.T("Premi «Leggi dalla radio» per vedere i canali.");
    private string _memoryName = "";

    public ObservableCollection<YaesuRadioMemory> RadioMemories { get; } = new();
    public ICollectionView RadioMemoryView { get; private set; } = null!;

    public ICommand ReadRadioMemoriesCommand { get; private set; } = null!;
    public ICommand CancelMemoryReadCommand { get; private set; } = null!;
    public ICommand RecallChannelCommand { get; private set; } = null!;
    public ICommand CopyChannelCommand { get; private set; } = null!;
    public ICommand WriteChannelCommand { get; private set; } = null!;

    private void CreateRadioMemories()
    {
        for (var number = YaesuChannel.First; number <= YaesuChannel.Last; number++) RadioMemories.Add(new YaesuRadioMemory(number));
        RadioMemoryView = new ListCollectionView(RadioMemories)
        {
            Filter = item => _showEmptyMemories || item is YaesuRadioMemory { HasData: true } or YaesuRadioMemory { IsRead: false },
        };
        ReadRadioMemoriesCommand = new RelayCommand(() => _ = ReadRadioMemoriesAsync());
        CancelMemoryReadCommand = new RelayCommand(CancelMemoryRead);
        RecallChannelCommand = new RelayCommand(() => RecallChannel(SelectedRadioMemory));
        CopyChannelCommand = new RelayCommand(() => CopyChannelToVfo(SelectedRadioMemory));
        WriteChannelCommand = new RelayCommand(() => _ = WriteRadioMemoryAsync(SelectedRadioMemory));
    }

    public YaesuRadioMemory? SelectedRadioMemory
    {
        get => _selectedRadioMemory;
        set
        {
            if (!Set(ref _selectedRadioMemory, value)) return;
            if (value?.Channel is { } channel) RadioMemoryName = channel.Tag;
        }
    }

    /// <summary>Il nome da dare al canale quando lo si salva (al massimo 12 caratteri).</summary>
    public string RadioMemoryName
    {
        get => _memoryName;
        set => Set(ref _memoryName, value ?? "");
    }

    public bool ShowEmptyMemories
    {
        get => _showEmptyMemories;
        set
        {
            if (Set(ref _showEmptyMemories, value)) RadioMemoryView.Refresh();
        }
    }

    public string MemoryProgress
    {
        get => _memoryProgress;
        private set => Set(ref _memoryProgress, value);
    }

    public bool IsReadingMemories => _memoryRead != null;

    private void CancelMemoryRead() => _memoryRead?.Cancel();

    public async Task ReadRadioMemoriesAsync()
    {
        if (_memoryRead != null || _writingMemory) return;
        if (Link is not { } link || !IsOnline)
        {
            Status = L.T("Collega la radio per leggere le sue memorie.");
            return;
        }
        var cancel = _memoryRead = new CancellationTokenSource();
        Raise(nameof(IsReadingMemories));
        foreach (var memory in RadioMemories) memory.Show(null, L.N("da leggere"));
        RadioMemoryView.Refresh();
        var found = 0;
        var unnamed = 0;
        var unread = 0;
        var quiet = 0;
        var silent = 0;
        var end = "";
        // Che cosa ha risposto la radio, per capire un canale letto male.
        var log = new StringBuilder($"{AppInfo.Version} - {DateTime.Now:yyyy-MM-dd HH:mm:ss} - FT-991A, lettura memorie\r\n");
        try
        {
            foreach (var memory in RadioMemories)
            {
                if (cancel.IsCancellationRequested || !ReferenceEquals(link, Link))
                {
                    end = L.T("Lettura interrotta.");
                    break;
                }
                MemoryProgress = L.F($"Lettura del canale {memory.Label} ({memory.Number} di {YaesuChannel.Last})…");
                // Dopo qualche canale muto anche a «MR» non lo si chiede più: la lettura sarebbe solo più lenta.
                var read = await ReadChannelAsync(link, memory.Number, log, insist: quiet < 3);
                if (!read.Answered)
                {
                    // Un canale muto non ferma la lettura: la si interrompe solo se la radio tace del tutto.
                    var alive = await link.CatRequestAsync("ID;");
                    log.Append($"ID; -> {alive ?? "-"}\r\n");
                    if (alive != null && alive != "?;")
                    {
                        memory.Show(null, L.N("senza risposta"));
                        quiet++;
                        silent = 0;
                        continue;
                    }
                    memory.Show(null, L.N("non risponde"));
                    unread++;
                    if (++silent < 3) continue;
                    end = L.F($"La radio non risponde al canale {memory.Label}: lettura interrotta.");
                    break;
                }
                silent = 0;
                memory.Show(read.Channel, read.Empty ? L.N("vuoto") : L.N("risposta non riconosciuta"));
                if (read.Channel == null)
                {
                    if (!read.Empty) unread++;
                    continue;
                }
                found++;
                if (read.WithoutName) unnamed++;
            }
        }
        finally
        {
            _memoryRead = null;
            cancel.Dispose();
            Raise(nameof(IsReadingMemories));
            RadioMemoryView.Refresh();
        }
        SaveMemoryLog(log.ToString());
        MemoryProgress = end.Length > 0 ? end : L.F($"{found} canali con dati su {YaesuChannel.Last}.") +
            (unnamed > 0 ? L.F($" Di {unnamed} la radio non ha dato il nome.") : "") +
            (unread > 0 ? L.F($" Non letti: {unread}.") : "") +
            (quiet > 0 ? L.F($" Senza risposta: {quiet} (si vedono con «Mostra i vuoti»).") : "");
    }

    /// <summary>Dove restano scritte le risposte della radio all'ultima lettura delle memorie.</summary>
    public static string MemoryLogPath => Path.Combine(Store.Folder, "memorie-ft991a-lettura.log");

    private static void SaveMemoryLog(string text)
    {
        if (Store.ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Store.Folder);
            File.WriteAllText(MemoryLogPath, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Come la radio descrive un canale.</summary>
    private readonly record struct ChannelRead(bool Answered, YaesuChannel? Channel = null, bool Empty = false, bool WithoutName = false);

    /// <summary>
    /// Prima «MT» (con il nome). Se la radio lo rifiuta o non risponde si prova con «MR» (senza nome): così un
    /// canale pieno non passa per vuoto, nemmeno se la radio non desse i nomi. Poi ancora «MT» (un «?» può voler
    /// dire che in quel momento era occupata): con un «?» il canale è vuoto, senza risposte non è stato letto.
    /// </summary>
    private static async Task<ChannelRead> ReadChannelAsync(IStationLink link, int number, StringBuilder? log = null,
        bool insist = true)
    {
        async Task<string?> Ask(string command)
        {
            var answer = await link.CatRequestAsync(command);
            log?.Append($"{command} -> {answer ?? "-"}\r\n");
            return answer;
        }
        static bool Told(string? answer) => answer != null && answer != "?;";
        var reply = await Ask($"MT{number:000};");
        var refused = reply == "?;";
        var withoutName = false;
        if (!Told(reply) && (refused || insist))
        {
            var plain = await Ask($"MR{number:000};");
            refused |= plain == "?;";
            if (Told(plain)) (reply, withoutName) = (plain, true);
            else
            {
                reply = await Ask($"MT{number:000};");
                refused |= reply == "?;";
            }
        }
        if (!Told(reply)) return refused ? new ChannelRead(true, Empty: true) : new ChannelRead(false);
        // Il numero scritto nella risposta non conta: la FT-991A vera mette «001» per ogni canale, con frequenza e
        // nome di quello chiesto. Vale il numero che si è chiesto.
        var channel = YaesuChannel.Parse(reply!);
        return new ChannelRead(true, channel == null ? null : channel with { Number = number }, WithoutName: withoutName);
    }

    /// <summary>La radio passa in memoria su quel canale.</summary>
    public void RecallChannel(YaesuRadioMemory? memory)
    {
        if (memory?.Channel == null || !IsOnline)
        {
            Status = L.T("Scegli un canale con dati, con la radio collegata.");
            return;
        }
        _touched.Remove("VM");
        SendCat($"MC{memory.Number:000};");
    }

    /// <summary>Mette frequenza, modo, toni e ripetitore del canale nel VFO.</summary>
    public void CopyChannelToVfo(YaesuRadioMemory? memory)
    {
        if (memory?.Channel is not { } channel || !IsOnline)
        {
            Status = L.T("Scegli un canale con dati, con la radio collegata.");
            return;
        }
        LeaveMemory();
        SendCat(YaesuCat.Mode(channel.Mode));
        SetFrequency(channel.FrequencyHz);
        // Anche il clarifier è quello del canale.
        Send("RT", channel.RxClarifier ? "RT1;" : "RT0;");
        Send("XT", channel.TxClarifier ? "XT1;" : "XT0;");
        if (channel.RxClarifier || channel.TxClarifier)
        {
            SendCat("RC;");
            if (channel.ClarifierHz != 0)
                SendCat((channel.ClarifierHz > 0 ? "RU" : "RD") + Math.Abs(channel.ClarifierHz).ToString("D4", CultureInfo.InvariantCulture) + ";");
        }
        if (!YaesuCat.IsFm(channel.Mode)) return;
        Send("CT0", YaesuCat.Setting("CT0").Command(channel.ToneMode - '0'));
        Send("OS0", YaesuCat.Setting("OS0").Command(channel.Shift - '0'));
    }

    private string BackupFile => $"memorie-radio-copie-{Device.DataKey}.json";

    /// <summary>
    /// Salva nel canale ciò che la radio sta ricevendo. Prima si legge e si mette da parte il contenuto
    /// precedente, poi si chiede conferma, si scrive e si rilegge per controllare.
    /// </summary>
    public async Task WriteRadioMemoryAsync(YaesuRadioMemory? memory)
    {
        if (memory == null)
        {
            Status = L.T("Scegli il canale in cui salvare (con «Mostra i vuoti» si vedono anche quelli liberi).");
            return;
        }
        if (_memoryRead != null || _writingMemory) return;
        if (Link is not { } link || !IsOnline || IsTransmitting)
        {
            Status = L.T("Per salvare un canale la radio dev'essere collegata e in ricezione.");
            return;
        }
        if (InMemoryMode)
        {
            Status = L.T("La radio è in memoria: torna al VFO (V/M) e sintonizza ciò che vuoi salvare.");
            return;
        }
        _writingMemory = true;
        try
        {
            var before = await ReadChannelAsync(link, memory.Number);
            var previous = before.Channel;
            if (!before.Answered || previous == null && !before.Empty)
            {
                Status = L.T("Non riesco a leggere il canale: per prudenza non lo scrivo.");
                return;
            }
            // Con RIT o XIT accesi si salva anche il clarifier.
            var clarifier = State.RxClarifier || State.TxClarifier;
            var wanted = new YaesuChannel(memory.Number, Frequency, State.Mode, clarifier ? State.ClarifierHz : 0,
                State.RxClarifier, State.TxClarifier,
                (char)('0' + Math.Clamp(YaesuControl.Reading(State, "CT0") ?? 0, 0, 4)),
                (char)('0' + Math.Clamp(YaesuControl.Reading(State, "OS0") ?? 0, 0, 2)), YaesuChannel.CleanTag(RadioMemoryName));
            var question = (previous == null ? L.F($"Il canale {memory.Label} è vuoto.") : L.F($"Il canale {memory.Label} contiene: {Describe(previous)}.")) +
                           L.F($"\n\nSalvare: {Describe(wanted)}?\n\nIl contenuto precedente resta in una copia sul PC. ") +
                           L.T("Questa funzione non è ancora stata provata con una FT-991A vera: poi controlla il canale sulla radio.");
            if (!Confirm(L.T("Salva canale"), question)) return;
            if (!ReferenceEquals(link, Link)) return;
            if (previous != null && !Backup(new YaesuMemoryBackup(DateTime.Now, memory.Number, previous.Command())))
            {
                Status = L.T("Non riesco a fare la copia di sicurezza sul PC: canale non scritto.");
                return;
            }
            link.Send("mem-write", wanted.Command());
            await Task.Delay(400);
            var after = await ReadChannelAsync(link, memory.Number);
            var written = after.Channel;
            if (written != null) memory.Show(written);
            // Se la radio non dà i nomi, si confronta tutto il resto.
            var confirmed = written != null && written with { Tag = after.WithoutName ? wanted.Tag : written.Tag } == wanted;
            Status = !confirmed ? L.F($"ATTENZIONE: la radio non conferma il canale {memory.Label}. Controllalo sulla radio.")
                : after.WithoutName ? L.F($"Canale {memory.Label} salvato; il nome non si può rileggere: controllalo sulla radio.")
                : L.F($"Canale {memory.Label} salvato e riletto dalla radio.");
            MemoryProgress = Status;
            RadioMemoryView.Refresh();
            // Se scrivendo la radio è passata in memoria, si torna al VFO.
            if (await link.CatRequestAsync("IF;") is { } info && YaesuInfo.Parse(info) is { VfoState: not '0' }) SendCat("VM;");
        }
        finally
        {
            _writingMemory = false;
        }
    }

    private static string Describe(YaesuChannel channel) =>
        $"{(channel.FrequencyHz / 1e6).ToString("0.000000", CultureInfo.CurrentCulture)} MHz {YaesuCat.ModeName(channel.Mode)}" +
        (channel.RxClarifier || channel.TxClarifier
            ? L.F($", clarifier {channel.ClarifierHz.ToString("+0;-0;0", CultureInfo.CurrentCulture)} Hz") : "") +
        (channel.Tag.Length > 0 ? $" «{channel.Tag}»" : "");

    private bool Backup(YaesuMemoryBackup entry)
    {
        var list = Store.Load<List<YaesuMemoryBackup>>(BackupFile) ?? new();
        list.Add(entry);
        return Store.Save(BackupFile, list);
    }

    /// <summary>I canali letti, in un file CSV da tenere come copia.</summary>
    public bool ExportRadioMemories(string path)
    {
        var lines = new StringBuilder(L.T("Canale;Nome;MHz;Modo;Toni e ripetitore;Comando CAT\r\n"));
        foreach (var memory in RadioMemories.Where(m => m.HasData))
            lines.Append($"{memory.Label};\"{memory.Tag.Replace("\"", "\"\"")}\";{memory.FrequencyText};{memory.ModeText};{memory.Extra};\"{memory.Channel!.Command().Replace("\"", "\"\"")}\"\r\n");
        try
        {
            File.WriteAllText(path, lines.ToString(), new UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = L.T("Non riesco a scrivere il file: ") + ex.Message;
            return false;
        }
        MemoryProgress = L.F($"Salvati {RadioMemories.Count(m => m.HasData)} canali in {path}.");
        return true;
    }
}
