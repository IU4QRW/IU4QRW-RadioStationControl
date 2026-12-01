using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Remote;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Una memoria CW del manipolatore della radio.</summary>
public sealed class CwKeyerMemory : ObservableObject
{
    private string _text = "";
    private string _state = "";

    public CwKeyerMemory(int number) => Number = number;

    public int Number { get; }
    public string Label => "M" + Number;

    public string Text
    {
        get => _text;
        set => Set(ref _text, value ?? "");
    }

    /// <summary>Ciò che si sa del contenuto nella radio.</summary>
    public string State
    {
        get => _state;
        set => Set(ref _state, value);
    }
}

/// <summary>Tutti i comandi del pannello della FT-991A, oltre a frequenza, modo e trasmissione.</summary>
public sealed class YaesuControlSet
{
    public required YaesuSelect Width { get; init; }
    public required YaesuLevel Shift { get; init; }
    public required YaesuSwitch Narrow { get; init; }
    public required YaesuSwitch NoiseBlanker { get; init; }
    public required YaesuLevel NoiseBlankerLevel { get; init; }
    public required YaesuSwitch NoiseReduction { get; init; }
    public required YaesuLevel NoiseReductionLevel { get; init; }
    public required YaesuSwitch AutoNotch { get; init; }
    public required YaesuSwitch Notch { get; init; }
    public required YaesuLevel NotchFrequency { get; init; }
    public required YaesuSwitch Contour { get; init; }
    public required YaesuLevel ContourFrequency { get; init; }
    public required YaesuSwitch PeakFilter { get; init; }
    public required YaesuLevel PeakFilterPitch { get; init; }

    public required YaesuLevel MicGain { get; init; }
    public required YaesuSwitch Processor { get; init; }
    public required YaesuLevel ProcessorLevel { get; init; }
    public required YaesuSwitch Monitor { get; init; }
    public required YaesuLevel MonitorLevel { get; init; }
    public required YaesuSwitch Vox { get; init; }
    public required YaesuLevel VoxGain { get; init; }
    public required YaesuLevel VoxDelay { get; init; }
    public required YaesuSwitch Tuner { get; init; }

    public required YaesuSwitch Keyer { get; init; }
    public required YaesuLevel KeyerSpeed { get; init; }
    public required YaesuLevel KeyerPitch { get; init; }
    public required YaesuSwitch BreakIn { get; init; }
    public required YaesuLevel BreakInDelay { get; init; }
    public required YaesuSwitch Spot { get; init; }

    public required YaesuSelect RepeaterShift { get; init; }
    public required YaesuSelect ToneMode { get; init; }
    public required YaesuSelect CtcssTone { get; init; }
    public required YaesuSelect DcsCode { get; init; }

    public required YaesuSwitch Rit { get; init; }
    public required YaesuSwitch Xit { get; init; }

    public required YaesuSwitch Split { get; init; }
    public required YaesuSwitch Lock { get; init; }

    internal IReadOnlyList<YaesuControl> All => _all ??= GetType().GetProperties()
        .Where(p => p.PropertyType.IsSubclassOf(typeof(YaesuControl)))
        .Select(p => (YaesuControl)p.GetValue(this)!).ToList();
    private IReadOnlyList<YaesuControl>? _all;
}

public sealed partial class YaesuViewModel
{
    private static readonly YaesuOption[] NoWidths = Array.Empty<YaesuOption>();
    private static readonly YaesuOption[] SsbWidthOptions = WidthOptions(YaesuCat.SsbWidths, 1800);
    private static readonly YaesuOption[] NarrowWidthOptions = WidthOptions(YaesuCat.NarrowWidths, 500);

    private static YaesuOption[] WidthOptions(int[] widths, int narrowMaximum) =>
        widths.Select((hz, index) => new YaesuOption(index == 0 ? L.T("di serie") : $"{hz} Hz", index)).ToArray();

    private bool _voxFromHere;
    private long _keyerAt;
    private bool _memoryMode;
    private string _keyerHint = "";

    /// <summary>I comandi del pannello.</summary>
    public YaesuControlSet Controls { get; private set; } = null!;
    public ObservableCollection<CwKeyerMemory> KeyerMemories { get; } = new();

    public ICommand QuickCommand { get; private set; } = null!;
    public ICommand ClarifierStepCommand { get; private set; } = null!;
    public ICommand ShiftResetCommand { get; private set; } = null!;
    public ICommand ReadKeyerCommand { get; private set; } = null!;
    public ICommand WriteKeyerCommand { get; private set; } = null!;
    public ICommand PlayCwCommand { get; private set; } = null!;
    public ICommand PlayVoiceCommand { get; private set; } = null!;
    public ICommand StopKeyerCommand { get; private set; } = null!;

    private void CreatePanel()
    {
        YaesuLevel Level(string label, string key, int minimum, int maximum, int step = 1, Func<int, string>? text = null) =>
            new(label, key, minimum, maximum, step, s => YaesuControl.Reading(s, key),
                v => Later(key, YaesuCat.Setting(key).Command(v)), text);

        // Gli interruttori semplici: il comando è la chiave seguita da «acceso» o zero.
        YaesuSwitch Switch(string label, string key, int on = 1) =>
            new(label, key, s => YaesuControl.Reading(s, key) is { } v ? v != 0 : null,
                value => Send(key, YaesuCat.Setting(key).Command(value ? on : 0)));

        YaesuSelect Select(string label, string key, IReadOnlyList<YaesuOption> options) =>
            new(label, key, options, s => YaesuControl.Reading(s, key), v => Send(key, YaesuCat.Setting(key).Command(v)));

        Controls = new YaesuControlSet
        {
            // La larghezza vale insieme a «Stretto»: si mandano tutti e due, nell'ordine giusto.
            // I nomi sono quelli delle schede Icom, dove il comando è lo stesso (per esempio NR è il DNR della radio).
            Width = new YaesuSelect(L.T("Larghezza filtro"), "SH0", SsbWidthOptions, s => YaesuControl.Reading(s, "SH0"), SetWidth),
            Shift = Level(L.T("IF shift"), "IS0", -1200, 1200, 20, v => v.ToString("+0;-0;0", CultureInfo.CurrentCulture) + " Hz"),
            Narrow = Switch("NAR", "NA0"),
            NoiseBlanker = Switch("NB", "NB0"),
            NoiseBlankerLevel = Level(L.T("Livello NB"), "NL0", 0, 10),
            NoiseReduction = Switch("NR", "NR0"),
            NoiseReductionLevel = Level(L.T("Livello NR"), "RL0", 1, 15),
            AutoNotch = Switch(L.T("Auto notch"), "BC0"),
            Notch = Switch(L.T("Notch man."), "BP00"),
            NotchFrequency = Level(L.T("Posizione notch"), "BP01", 1, 320, 1, v => $"{v * 10} Hz"),
            Contour = Switch(L.T("Contour"), "CO00"),
            ContourFrequency = Level(L.T("Frequenza contour"), "CO01", 10, 3200, 10, v => $"{v} Hz"),
            PeakFilter = Switch("APF (CW)", "CO02"),
            PeakFilterPitch = Level(L.T("Tono APF"), "CO03", 0, 50, 1, v => (v * 10 - 250).ToString("+0;-0;0", CultureInfo.CurrentCulture) + " Hz"),

            MicGain = Level(L.T("Guadagno microfono"), "MG", 0, 100),
            Processor = Switch("COMP", "PR0"),
            ProcessorLevel = Level(L.T("Livello compressore"), "PL", 0, 100),
            Monitor = Switch(L.T("Monitor"), "ML0"),
            MonitorLevel = Level(L.T("Volume monitor"), "ML1", 0, 100),
            Vox = new YaesuSwitch("VOX", "VX", s => YaesuControl.Reading(s, "VX") is { } v ? v != 0 : null, SetVox),
            VoxGain = Level(L.T("Sensibilità VOX"), "VG", 0, 100),
            VoxDelay = Level(L.T("Ritardo VOX"), "VD", 30, 3000, 10, v => $"{v} ms"),
            Tuner = new YaesuSwitch(L.T("TUNER"), "AC",s => YaesuControl.Reading(s, "AC") is { } v ? v != 0 : null,
                value => Send("AC", YaesuCat.Setting("AC").Command(value ? 1 : 0))),

            Keyer = Switch(L.T("Manipolatore elettronico"), "KR"),
            KeyerSpeed = Level(L.T("Velocità keyer"), "KS", 4, 60, 1, v => $"{v} wpm"),
            KeyerPitch = Level(L.T("Nota CW"), "KP", 0, 75, 1, v => $"{300 + v * 10} Hz"),
            BreakIn = new YaesuSwitch("Break-in", "BI",s => YaesuControl.Reading(s, "BI") is { } v ? v != 0 : null, SetBreakIn),
            BreakInDelay = Level(L.T("Ritardo break-in"), "SD", 30, 3000, 10, v => $"{v} ms"),
            Spot = Switch(L.T("CW Spot"), "CS"),

            RepeaterShift = Select(L.T("Ripetitore"), "OS0", new YaesuOption[] { new(L.T("Simplex"), 0), new(L.T("+ (sopra)"), 1), new(L.T("− (sotto)"), 2) }),
            ToneMode = Select(L.T("Toni"), "CT0", new YaesuOption[]
            {
                new(L.T("Spenti"), 0), new(L.T("TSQL (CTCSS in e out)"), 1), new(L.T("TONE (CTCSS in uscita)"), 2), new(L.T("DCS in e out"), 3), new(L.T("DCS in uscita"), 4),
            }),
            CtcssTone = Select(L.T("Tono CTCSS"), "CN00",
                YaesuCat.CtcssTones.Select((t, i) => new YaesuOption(t.ToString("0.0", CultureInfo.CurrentCulture) + " Hz", i)).ToArray()),
            DcsCode = Select(L.T("Codice DCS"), "CN01",
                YaesuCat.DcsCodes.Select((c, i) => new YaesuOption(c.ToString("000", CultureInfo.InvariantCulture), i)).ToArray()),

            Rit = new YaesuSwitch("RIT", "RT", s => s.Values != null ? s.RxClarifier : null, value => Send("RT", value ? "RT1;" : "RT0;")),
            Xit = new YaesuSwitch("XIT (∂TX)", "XT",s => s.Values != null ? s.TxClarifier : null, value => Send("XT", value ? "XT1;" : "XT0;")),

            Split = new YaesuSwitch("SPLIT", "FT", s => YaesuControl.Reading(s, "FT") is { } v ? v == 1 : null,
                value => Send("FT", YaesuCat.Setting("FT").Command(value ? 1 : 0))),
            Lock = Switch(L.T("Blocco sintonia"), "LK"),
        };

        for (var number = 1; number <= YaesuCat.KeyerMemories; number++) KeyerMemories.Add(new CwKeyerMemory(number));

        // Comandi senza stato (A→B, VM, QMB, scansione…): solo quelli dell'elenco consentito.
        QuickCommand = new RelayCommand(p =>
        {
            if (p is not string command) return;
            if (!IsOnline) Status = L.T("La radio non è collegata.");
            else SendCat(command);
        });
        ClarifierStepCommand = new RelayCommand(p =>
        {
            if (p is string text && int.TryParse(text, CultureInfo.InvariantCulture, out var hz) && hz != 0)
                SendCat((hz > 0 ? "RU" : "RD") + Math.Abs(hz).ToString("D4", CultureInfo.InvariantCulture) + ";");
        });
        QuickSplitCommand = new RelayCommand(p =>
        {
            if (p is string text && int.TryParse(text, CultureInfo.InvariantCulture, out var hz)) QuickSplit(hz);
        });
        ShiftResetCommand = new RelayCommand(() => Controls.Shift.Value = 0);
        ReadKeyerCommand = new RelayCommand(() => _ = ReadKeyerCommandAsync());
        WriteKeyerCommand = new RelayCommand(p => { if (p is CwKeyerMemory memory) _ = WriteKeyerMemoryAsync(memory); });
        PlayCwCommand = new RelayCommand(p => { if (p is CwKeyerMemory memory) PlayCw(memory.Number); });
        PlayVoiceCommand = new RelayCommand(p => { if (int.TryParse(p as string, out var number)) PlayVoice(number); });
        StopKeyerCommand = new RelayCommand(StopKeyer);
        CreateRadioMemories();
    }

    public ICommand QuickSplitCommand { get; private set; } = null!;

    /// <summary>SPLIT con un clic: VFO B a una certa distanza da dove si ascolta, e trasmissione sul VFO B.</summary>
    public void QuickSplit(int offsetHz)
    {
        if (!IsOnline) Status = L.T("La radio non è collegata.");
        else if (IsTransmitting) Status = L.T("Prima torna in ricezione.");
        else if (InMemoryMode) Status = L.T("La radio è in memoria: torna al VFO (V/M) prima dello SPLIT.");
        else
        {
            var target = Math.Clamp(Frequency + offsetHz, YaesuCat.MinimumHz, YaesuCat.MaximumHz);
            SendCat(YaesuCat.Frequency(target, 'B'));
            Send("FT", YaesuCat.Setting("FT").Command(1));
            Controls.Split.Show(true);
            Status = L.F($"SPLIT: ascolti su {Grouped(Frequency)}, trasmetti su {Grouped(target)} (VFO B).");
        }
    }

    private bool Send(string key, string command)
    {
        if (Link == null) return false;
        _touched[key] = Environment.TickCount64;
        SendCat(command);
        return true;
    }

    private void SetWidth(int index)
    {
        if (YaesuCat.WidthTable(DisplayedMode) is not { } table || index < 0 || index >= table.Widths.Length) return;
        if (index > 0)
        {
            var narrow = table.Widths[index] <= table.NarrowMaximum;
            Send("NA0", narrow ? "NA01;" : "NA00;");
            Controls.Narrow.Show(narrow);
        }
        Send("SH0", YaesuCat.Setting("SH0").Command(index));
    }

    // ---------- Ciò che trasmette: VOX, break-in, memorie CW e vocali ----------

    /// <summary>Il VOX si usa solo con la radio su questo PC.</summary>
    public bool VoxAvailable => !IsStationLink;

    private bool MayTransmitNow()
    {
        if (!IsOnline) Status = L.T("Non posso trasmettere: la scheda non è collegata o la radio non risponde.");
        else if (TransmitBlock() is { } reason) Status = reason;
        else return true;
        return false;
    }

    private bool SetVox(bool on)
    {
        if (Link == null) return false;
        if (on && (!VoxAvailable || !MayTransmitNow())) return false;
        _touched["VX"] = Environment.TickCount64;
        Link.Send("vox", value: on ? 1 : 0);
        _voxFromHere = on;
        return true;
    }

    private bool SetBreakIn(bool on)
    {
        if (Link == null) return false;
        if (on && !MayTransmitNow()) return false;
        _touched["BI"] = Environment.TickCount64;
        Link.Send("break-in", value: on ? 1 : 0);
        return true;
    }

    /// <summary>Vero se una memoria CW o vocale avviata da qui può essere ancora in corso.</summary>
    private bool KeyerRecent => _keyerAt != 0 && Environment.TickCount64 - _keyerAt < YaesuShare.KeyerWindowMs;

    public string KeyerHint
    {
        get => _keyerHint;
        private set => Set(ref _keyerHint, value);
    }

    public void PlayCw(int number)
    {
        if (!MayTransmitNow()) return;
        Link!.Send("cw-play", value: number);
        _keyerAt = Environment.TickCount64;
        KeyerHint = Controls.BreakIn.IsOn
            ? L.F($"Memoria CW {number} in invio. «Ferma» la interrompe (spegne anche il BK-IN).")
            : L.T("Con il BK-IN spento la radio fa solo sentire la nota: non trasmette.");
    }

    public void PlayVoice(int number)
    {
        if (!MayTransmitNow()) return;
        Link!.Send("voice-play", value: number);
        _keyerAt = Environment.TickCount64;
        KeyerHint = L.F($"Messaggio vocale {number} in invio. «Ferma» lo interrompe.");
    }

    public void StopKeyer()
    {
        _keyerAt = 0;
        _touched.Remove("BI");
        Link?.Send("keyer-stop");
        KeyerHint = L.T("Invio fermato.");
    }

    public async Task ReadKeyerCommandAsync()
    {
        if (Link is not { } link || !IsOnline)
        {
            Status = L.T("Collega la radio per leggere le memorie CW.");
            return;
        }
        foreach (var memory in KeyerMemories)
        {
            var reply = await link.CatRequestAsync($"KM{memory.Number};");
            if (!ReferenceEquals(link, Link)) return;
            var text = reply == null ? null : YaesuCat.ReadCwMemory(reply, memory.Number);
            if (text != null) memory.Text = text;
            memory.State = text != null ? L.T("letta dalla radio") : L.T("non letta");
        }
    }

    private async Task WriteKeyerMemoryAsync(CwKeyerMemory memory)
    {
        if (Link is not { } link || !IsOnline)
        {
            Status = L.T("Collega la radio per scrivere le memorie CW.");
            return;
        }
        var text = YaesuCat.CleanCwText(memory.Text);
        memory.Text = text;
        if (text.Length == 0)
        {
            memory.State = L.T("scrivi il testo prima di salvare");
            return;
        }
        memory.State = L.T("salvo…");
        link.Send("km-write", YaesuCat.WriteCwMemory(memory.Number, text));
        await Task.Delay(300);
        var reply = await link.CatRequestAsync($"KM{memory.Number};");
        memory.State = reply != null && YaesuCat.ReadCwMemory(reply, memory.Number) == text ? L.T("salvata nella radio") : L.T("la radio non conferma: controllala");
    }

    // ---------- VFO o memoria ----------

    public bool InMemoryMode => HasState && _memoryMode;
    public string VfoText => !InMemoryMode ? "VFO" : "MEM " + YaesuChannel.Label(Math.Clamp(State.MemoryChannel, 1, YaesuChannel.Last));

    /// <summary>Il modo mostrato: in memoria è quello del canale.</summary>
    private char DisplayedMode => InMemoryMode ? State.ShownMode : State.Mode;

    /// <summary>Cambiare frequenza o modo mentre la radio è in memoria: prima si torna al VFO.</summary>
    private void LeaveMemory()
    {
        if (!InMemoryMode) return;
        Send("VM", "VM;");
        _memoryMode = false;
        Raise(nameof(InMemoryMode));
        Raise(nameof(VfoText));
    }

    public string ClarifierText => !HasState ? "—" : State.ClarifierHz.ToString("+0;-0;0", CultureInfo.CurrentCulture) + " Hz";
    public bool IsCwMode => HasState && YaesuCat.IsCw(DisplayedMode);
    public bool HasWidthChoice => HasState && YaesuCat.WidthTable(DisplayedMode) != null;
    public bool HasFixedWidth => HasState && !HasWidthChoice;
    public double Comp => State.Comp / 255.0;
    public string CompText => Percent(State.Comp);

    private void ReadPanel(StationState state)
    {
        if (!state.RadioOnline) return;
        if (Free("VM")) _memoryMode = state.VfoMemory != '0';
        var widths = YaesuCat.WidthTable(DisplayedMode) is not { } table ? NoWidths
            : ReferenceEquals(table.Widths, YaesuCat.SsbWidths) ? SsbWidthOptions : NarrowWidthOptions;
        Controls.Width.SetOptions(widths);
        foreach (var control in Controls.All)
            if (Free(control.Hold)) control.Read(state);
    }

    private void RaisePanel()
    {
        foreach (var name in new[]
                 {
                     nameof(InMemoryMode), nameof(VfoText), nameof(ClarifierText), nameof(IsCwMode), nameof(HasWidthChoice),
                     nameof(HasFixedWidth), nameof(Comp), nameof(CompText), nameof(VoxAvailable),
                 })
            Raise(name);
    }

    private void ForgetPanel()
    {
        _voxFromHere = false;
        _keyerAt = 0;
        _memoryMode = false;
        KeyerHint = "";
        foreach (var control in Controls.All) control.Forget();
        foreach (var memory in KeyerMemories) memory.State = "";
        CancelMemoryRead();
    }
}
