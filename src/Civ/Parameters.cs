using DualRigControl.Common;

namespace DualRigControl.Civ;

/// <summary>
/// Un comando della radio con un valore (livello, interruttore o scelta).
/// L'utente lo modifica → viene inviato; la radio lo riporta → si aggiorna senza reinvio.
/// </summary>
public abstract class RadioParam : ObservableObject
{
    private long _userChangedAt = -10_000;

    protected RadioParam(string label, byte[] prefix)
    {
        Label = label;
        Prefix = prefix;
    }

    public string Label { get; set; }
    public string? Hint { get; init; }
    public byte[] Prefix { get; }

    /// <summary>False per i comandi che la radio non permette di rileggere.</summary>
    public bool Readable { get; init; } = true;

    public Action<byte[], string>? Sender { get; set; }

    /// <summary>Il valore è stato cambiato dall'utente in questa finestra (non letto dalla radio).</summary>
    public event Action? ChangedByUser;

    public string Key => CivBcd.Hex(Prefix);

    protected byte[] Compose(params byte[] data) => Prefix.Concat(data).ToArray();

    /// <summary>Vero se il valore è stato letto dalla radio o scelto qui (non è solo quello iniziale).</summary>
    public bool IsKnown { get; private set; }

    /// <summary>Il valore come numero, da salvare in una memoria; null se non è noto o non si salva.</summary>
    public int? Snapshot => IsKnown ? Number : null;
    protected virtual int? Number => null;

    /// <summary>Rimette un valore salvato e lo manda alla radio, anche se qui risulta già quello.</summary>
    public virtual void Restore(int value) { }

    /// <summary>Il valore scritto per esteso.</summary>
    public virtual string Format(int value) => value.ToString();

    protected void SendUser(params byte[] data)
    {
        IsKnown = true;
        _userChangedAt = Environment.TickCount64;
        Sender?.Invoke(Compose(data), Key);
        ChangedByUser?.Invoke();
    }

    public bool TryApply(ReadOnlySpan<byte> body)
    {
        if (body.Length <= Prefix.Length || !body.StartsWith(Prefix)) return false;
        // Mentre l'utente muove il controllo, le letture vecchie non devono farlo saltare.
        if (Environment.TickCount64 - _userChangedAt < 800) return true;
        Decode(body[Prefix.Length..]);
        // Una risposta «NG» o vuota non arriva qui: la radio ha detto il valore.
        IsKnown = true;
        return true;
    }

    protected abstract void Decode(ReadOnlySpan<byte> data);
}

/// <summary>Valore continuo 0000-0255 (comandi 14 xx).</summary>
public sealed class LevelParam : RadioParam
{
    private int _raw;
    private readonly Func<int, string> _format;

    public LevelParam(string label, byte[] prefix, int initial = 0, Func<int, string>? format = null)
        : base(label, prefix)
    {
        _raw = initial;
        _format = format ?? (raw => $"{Math.Round(raw * 100 / 255.0)}%");
    }

    public double Value
    {
        get => _raw;
        set
        {
            var raw = (int)Math.Round(Math.Clamp(value, 0, 255));
            if (raw == _raw) return;
            _raw = raw;
            SendUser(CivBcd.EncodeLevel(raw));
            Refresh();
        }
    }

    public int Raw => _raw;
    public string Display => _format(_raw);

    protected override int? Number => _raw;
    public override string Format(int value) => _format(value);

    public override void Restore(int value)
    {
        _raw = Math.Clamp(value, 0, 255);
        SendUser(CivBcd.EncodeLevel(_raw));
        Refresh();
    }

    public void Refresh()
    {
        Raise(nameof(Value));
        Raise(nameof(Display));
    }

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2) return;
        var raw = Math.Clamp(CivBcd.DecodeBigEndian(data[..2]), 0, 255);
        if (raw == _raw) return;
        _raw = raw;
        Refresh();
    }
}

/// <summary>Interruttore 00/01.</summary>
public sealed class ToggleParam : RadioParam
{
    private bool _isOn;

    public ToggleParam(string label, byte[] prefix) : base(label, prefix) { }

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (!Set(ref _isOn, value)) return;
            SendUser((byte)(value ? 1 : 0));
        }
    }

    protected override int? Number => _isOn ? 1 : 0;
    public override string Format(int value) => value != 0 ? "ON" : "OFF";

    public override void Restore(int value)
    {
        _isOn = value != 0;
        SendUser((byte)(_isOn ? 1 : 0));
        Raise(nameof(IsOn));
    }

    protected override void Decode(ReadOnlySpan<byte> data) => Set(ref _isOn, data[0] != 0, nameof(IsOn));
}

public sealed record Option(string Label, byte Value);

/// <summary>Scelta fra poche posizioni codificate in un byte.</summary>
public sealed class ChoiceParam : RadioParam
{
    private Option? _selected;

    public ChoiceParam(string label, byte[] prefix, params Option[] options) : base(label, prefix)
    {
        Options = options;
        _selected = options.FirstOrDefault();
    }

    public IReadOnlyList<Option> Options { get; }

    public Option? Selected
    {
        get => _selected;
        set
        {
            if (value == null || !Set(ref _selected, value)) return;
            SendUser(value.Value);
        }
    }

    protected override int? Number => _selected?.Value;
    public override string Format(int value) => Options.FirstOrDefault(o => o.Value == value)?.Label ?? value.ToString();

    public override void Restore(int value)
    {
        if (Options.FirstOrDefault(o => o.Value == value) is not { } option) return;
        _selected = option;
        SendUser(option.Value);
        Raise(nameof(Selected));
    }

    /// <summary>Imposta la scelta senza inviare nulla alla radio.</summary>
    public void SetDefault(byte value) =>
        Set(ref _selected, Options.FirstOrDefault(o => o.Value == value) ?? _selected, nameof(Selected));

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        var value = data[0];
        Set(ref _selected, Options.FirstOrDefault(o => o.Value == value), nameof(Selected));
    }
}

/// <summary>Indice a passi codificato in un byte BCD (larghezza filtro, costante AGC).</summary>
public sealed class StepParam : RadioParam
{
    private int _index;
    private int _maximum;
    private Func<int, string> _format;

    public StepParam(string label, byte[] prefix, int initial, int maximum, Func<int, string> format)
        : base(label, prefix)
    {
        _index = initial;
        _maximum = maximum;
        _format = format;
    }

    public double Value
    {
        get => _index;
        set
        {
            var index = (int)Math.Round(Math.Clamp(value, 0, _maximum));
            if (index == _index) return;
            _index = index;
            SendUser(CivBcd.ToByte(index));
            Refresh();
        }
    }

    public int Index => _index;
    public int Maximum => _maximum;
    public string Display => _format(_index);

    protected override int? Number => _index;
    public override string Format(int value) => _format(value);

    public override void Restore(int value)
    {
        _index = Math.Clamp(value, 0, _maximum);
        SendUser(CivBcd.ToByte(_index));
        Refresh();
    }

    public void Configure(int maximum, Func<int, string> format)
    {
        _maximum = maximum;
        _format = format;
        _index = Math.Min(_index, maximum);
        Raise(nameof(Maximum));
        Refresh();
    }

    private void Refresh()
    {
        Raise(nameof(Value));
        Raise(nameof(Display));
    }

    protected override void Decode(ReadOnlySpan<byte> data)
    {
        var index = Math.Clamp(CivBcd.FromByte(data[0]), 0, _maximum);
        if (index == _index) return;
        _index = index;
        Refresh();
    }
}
