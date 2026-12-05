using DualRigControl.Civ;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Un pulsante selezionabile (banda, modo, filtro, passo…).</summary>
public sealed class SelectableItem : ObservableObject
{
    private bool _isSelected;

    public SelectableItem(string label, object value)
    {
        Label = label;
        Value = value;
    }

    public string Label { get; }
    public object Value { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    /// <summary>Riporta il pulsante allo stato voluto anche se il clic lo ha già cambiato.</summary>
    public void Refresh(bool selected)
    {
        _isSelected = selected;
        Raise(nameof(IsSelected));
    }
}

public sealed record PortOption(string Label, string Port)
{
    public override string ToString() => Label;
}

public sealed record SpanOption(string Label, long Hz);

public sealed record ToneOption(string Label, double Hz);

public sealed record CodeOption(string Label, int Code);

/// <summary>Span dello scope in modalità Centro (± valore).</summary>
public sealed class SpanParam : RadioParam
{
    private SpanOption? _selected;

    public SpanParam(byte receiver) : base(L.T("Span"), new byte[] { 0x27, 0x15, receiver })
    {
        _selected = All[3];
    }

    public static readonly SpanOption[] All =
    {
        new("±2,5 k", 2_500), new("±5 k", 5_000), new("±10 k", 10_000), new("±25 k", 25_000),
        new("±50 k", 50_000), new("±100 k", 100_000), new("±250 k", 250_000), new("±500 k", 500_000),
    };

    public IReadOnlyList<SpanOption> Options => All;

    public SpanOption? Selected
    {
        get => _selected;
        set
        {
            if (value == null || !Set(ref _selected, value)) return;
            SendUser(CivBcd.EncodeFrequency(value.Hz));
        }
    }

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return;
        var hz = CivBcd.DecodeFrequency(data[..5]);
        Set(ref _selected, All.FirstOrDefault(o => o.Hz == hz), nameof(Selected));
    }
}

/// <summary>Livello di riferimento dello scope.</summary>
public sealed class ReferenceParam : RadioParam
{
    private double _value;

    public ReferenceParam(byte receiver) : base(L.T("Riferimento"), new byte[] { 0x27, 0x19, receiver }) { }

    public double Value
    {
        get => _value;
        set
        {
            var rounded = Math.Clamp(Math.Round(value * 2) / 2, -20, 20);
            if (!Set(ref _value, rounded)) return;
            SendUser(CivBcd.EncodeReference(rounded));
            Raise(nameof(Display));
        }
    }

    public string Display => $"{_value:+0.0;-0.0;0.0} dB";

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3) return;
        if (Set(ref _value, CivBcd.DecodeReference(data), nameof(Value))) Raise(nameof(Display));
    }
}

/// <summary>Impostazioni dello scope per un ricevitore.</summary>
public sealed class ScopeSettings
{
    public required ChoiceParam Mode { get; init; }
    public required SpanParam Span { get; init; }
    public required ChoiceParam Edge { get; init; }
    public required ReferenceParam Reference { get; init; }
    public required ChoiceParam Speed { get; init; }
    public required ToggleParam Hold { get; init; }

    public IEnumerable<RadioParam> All => new RadioParam[] { Mode, Span, Edge, Reference, Speed, Hold };
}

/// <summary>Tono CTCSS (1B 00 / 1B 01).</summary>
public sealed class ToneParam : RadioParam
{
    private ToneOption _selected;

    public ToneParam(string label, byte sub) : base(label, new byte[] { 0x1B, sub })
    {
        _selected = All[8];
    }

    public static readonly ToneOption[] All = ToneTables.Ctcss.Select(t => new ToneOption($"{t:0.0} Hz", t)).ToArray();

    public IReadOnlyList<ToneOption> Options => All;

    public ToneOption Selected
    {
        get => _selected;
        set
        {
            if (value == null || !Set(ref _selected, value)) return;
            SendUser(CivBcd.EncodeTone(value.Hz));
        }
    }

    public static ToneOption Nearest(double hz) => All.MinBy(o => Math.Abs(o.Hz - hz))!;

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3) return;
        Set(ref _selected, Nearest(CivBcd.DecodeTone(data)), nameof(Selected));
    }
}

/// <summary>Codice DTCS (1B 02).</summary>
public sealed class DtcsParam : RadioParam
{
    private CodeOption _selected;

    public DtcsParam() : base(L.T("Codice DTCS"), new byte[] { 0x1B, 0x02 })
    {
        _selected = All[0];
    }

    public static readonly CodeOption[] All = ToneTables.Dtcs.Select(c => new CodeOption(c.ToString("000"), c)).ToArray();

    public IReadOnlyList<CodeOption> Options => All;

    public CodeOption Selected
    {
        get => _selected;
        set
        {
            if (value == null || !Set(ref _selected, value)) return;
            SendUser(CivBcd.EncodeDtcs(value.Code));
        }
    }

    protected override int? Number => _selected.Code;

    public override void Restore(int value)
    {
        if (All.FirstOrDefault(o => o.Code == value) is not { } option) return;
        _selected = option;
        SendUser(CivBcd.EncodeDtcs(option.Code));
        Raise(nameof(Selected));
    }

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        var code = CivBcd.DecodeDtcs(data);
        var match = All.FirstOrDefault(o => o.Code == code);
        if (match != null) Set(ref _selected, match, nameof(Selected));
    }
}

/// <summary>Spostamento RIT / ∂TX in Hz (21 00).</summary>
public sealed class RitParam : RadioParam
{
    private int _hz;

    public RitParam() : base(L.T("Spostamento"), new byte[] { 0x21, 0x00 }) { }

    public double Value
    {
        get => _hz;
        set
        {
            var hz = (int)Math.Clamp(Math.Round(value / 10) * 10, -9990, 9990);
            if (hz == _hz) return;
            _hz = hz;
            SendUser(CivBcd.EncodeRit(hz));
            Refresh();
        }
    }

    public string Display => $"{_hz:+0;-0;0} Hz";

    protected override int? Number => _hz;
    public override string Format(int value) => $"{value:+0;-0;0} Hz";

    public override void Restore(int value)
    {
        _hz = Math.Clamp(value, -9990, 9990);
        SendUser(CivBcd.EncodeRit(_hz));
        Refresh();
    }

    private void Refresh()
    {
        Raise(nameof(Value));
        Raise(nameof(Display));
    }

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3) return;
        var hz = CivBcd.DecodeRit(data);
        if (hz == _hz) return;
        _hz = hz;
        Refresh();
    }
}

/// <summary>Una riga dell'elenco delle memorie della radio.</summary>
public sealed class RadioMemoryRow : ObservableObject
{
    private MemoryRecord? _record;

    public required int Group { get; init; }
    public required int Channel { get; init; }
    public required string Label { get; init; }
    public required Func<byte, string> ModeName { get; init; }

    public MemoryRecord? Record
    {
        get => _record;
        set
        {
            _record = value;
            Raise(string.Empty);
        }
    }

    public bool HasData => _record is { Empty: false };
    public string FrequencyText => _record == null ? "—" : _record.Empty ? "(vuota)" : Scales.FormatFrequency(_record.FrequencyHz);
    public string ModeText => HasData ? ModeName(_record!.Mode) + (_record.DataMode ? "-D" : "") : "";
    public string FilterText => HasData ? $"FIL{_record!.Filter}" : "";
    public string Name => HasData ? _record!.Name : "";

    public string Extra
    {
        get
        {
            if (!HasData) return "";
            var parts = new List<string>();
            if (!_record!.Complete) parts.Add(L.T("formato inatteso"));
            if (_record.Split) parts.Add("SPLIT");
            if (_record.ToneType == 3) parts.Add($"DTCS {_record.DtcsCode:000}");
            if (_record.Duplex == 1) parts.Add("DUP−");
            if (_record.Duplex == 2) parts.Add("DUP+");
            if (_record.ToneType == 1) parts.Add($"TONE {_record.RepeaterTone:0.0}");
            if (_record.ToneType == 2) parts.Add($"TSQL {_record.SquelchTone:0.0}");
            return string.Join("  ", parts);
        }
    }
}

/// <summary>Una memoria salvata sul PC, modificabile nella tabella.</summary>
public sealed class PcMemoryItem : ObservableObject
{
    private readonly Func<int, string> _modeName;

    private readonly Func<PcMemory, string?>? _details;

    public PcMemoryItem(PcMemory data, Func<int, string> modeName, Func<PcMemory, string?>? details = null)
    {
        Data = data;
        _modeName = modeName;
        _details = details;
    }

    /// <summary>Le impostazioni salvate, da mostrare passando sul nome.</summary>
    public string? Details => _details?.Invoke(Data);

    public PcMemory Data { get; private set; }

    public event Action? Edited;

    public string Name
    {
        get => Data.Name;
        set { if (Data.Name != value) { Data.Name = value ?? ""; Raise(); Edited?.Invoke(); } }
    }

    public string Group
    {
        get => Data.Group;
        set { if (Data.Group != value) { Data.Group = value ?? ""; Raise(); Edited?.Invoke(); } }
    }

    public string Notes
    {
        get => Data.Notes;
        set { if (Data.Notes != value) { Data.Notes = value ?? ""; Raise(); Edited?.Invoke(); } }
    }

    public long FrequencyHz => Data.FrequencyHz;
    public string FrequencyText => Scales.FormatFrequency(Data.FrequencyHz);
    public string ModeText => _modeName(Data.Mode) + (Data.DataMode ? "-D" : "") + $"  FIL{Data.Filter}";

    public string Extra
    {
        get
        {
            var parts = new List<string>();
            if (Data.Duplex == 1) parts.Add($"DUP− {Data.OffsetHz / 1000.0:0.#} k");
            if (Data.Duplex == 2) parts.Add($"DUP+ {Data.OffsetHz / 1000.0:0.#} k");
            if (Data.ToneType == 1) parts.Add($"TONE {Data.ToneHz:0.0}");
            if (Data.ToneType == 2) parts.Add($"TSQL {Data.ToneHz:0.0}");
            if (Data.ToneType == 3) parts.Add("DTCS" + (Data.Settings?.TryGetValue("DTCS", out var code) == true ? $" {code:000}" : ""));
            return string.Join("  ", parts);
        }
    }

    public void Replace(PcMemory data)
    {
        Data = data;
        Raise(string.Empty);
        Edited?.Invoke();
    }
}
