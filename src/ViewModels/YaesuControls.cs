using DualRigControl.Common;
using DualRigControl.Remote;

namespace DualRigControl.ViewModels;

/// <summary>
/// Un comando della scheda FT-991A: mostra ciò che la radio ha detto e, per un momento dopo una modifica
/// fatta qui, non lo rilegge. Finché la radio non ha detto il valore è disattivato.
/// </summary>
public abstract class YaesuControl : ObservableObject
{
    private bool _isKnown;

    protected YaesuControl(string label, string hold)
    {
        Label = label;
        Hold = hold;
    }

    public string Label { get; }
    /// <summary>La chiave per non rileggere subito il valore appena cambiato.</summary>
    internal string Hold { get; }

    public bool IsKnown
    {
        get => _isKnown;
        protected set => Set(ref _isKnown, value);
    }

    internal abstract void Read(StationState state);
    internal virtual void Forget() => IsKnown = false;

    /// <summary>Il valore letto a rotazione dalla radio, se c'è.</summary>
    internal static int? Reading(StationState state, string key) =>
        state.Values != null && state.Values.TryGetValue(key, out var value) ? value : null;
}

/// <summary>Un cursore.</summary>
public sealed class YaesuLevel : YaesuControl
{
    private readonly Func<StationState, int?> _read;
    private readonly Action<int> _write;
    private readonly Func<int, string> _text;
    private int _value;

    public YaesuLevel(string label, string hold, int minimum, int maximum, int step, Func<StationState, int?> read,
        Action<int> write, Func<int, string>? text = null) : base(label, hold)
    {
        Minimum = minimum;
        Maximum = maximum;
        Step = step;
        _value = minimum;
        _read = read;
        _write = write;
        _text = text ?? (v => v.ToString());
    }

    public int Minimum { get; }
    public int Maximum { get; }
    public int Step { get; }

    public double Value
    {
        get => _value;
        set
        {
            var snapped = (int)Math.Clamp(Math.Round(value / Step) * Step, Minimum, Maximum);
            if (snapped == _value) return;
            _value = snapped;
            _write(snapped);
            Raise();
            Raise(nameof(Text));
        }
    }

    public string Text => IsKnown ? _text(_value) : "—";

    internal override void Read(StationState state)
    {
        if (_read(state) is not { } value) return;
        var changed = !IsKnown || value != _value;
        _value = Math.Clamp(value, Minimum, Maximum);
        IsKnown = true;
        if (!changed) return;
        Raise(nameof(Value));
        Raise(nameof(Text));
    }

    internal override void Forget()
    {
        base.Forget();
        Raise(nameof(Text));
    }
}

/// <summary>Un interruttore.</summary>
public sealed class YaesuSwitch : YaesuControl
{
    private readonly Func<StationState, bool?> _read;
    private readonly Func<bool, bool> _write;
    private bool _isOn;

    /// <param name="write">Manda il comando; falso se non è stato mandato (il pulsante torna com'era).</param>
    public YaesuSwitch(string label, string hold, Func<StationState, bool?> read, Func<bool, bool> write) : base(label, hold)
    {
        _read = read;
        _write = write;
    }

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (value != _isOn && _write(value)) _isOn = value;
            // Anche se rifiutato: il pulsante torna a mostrare lo stato vero.
            Raise();
        }
    }

    internal override void Read(StationState state)
    {
        if (_read(state) is not { } on) return;
        IsKnown = true;
        Set(ref _isOn, on, nameof(IsOn));
    }

    internal void Show(bool on) => Set(ref _isOn, on, nameof(IsOn));

    internal override void Forget()
    {
        base.Forget();
        Show(false);
    }
}

public sealed record YaesuOption(string Label, int Value)
{
    public override string ToString() => Label;
}

/// <summary>Una scelta da un elenco; l'elenco può cambiare con il modo.</summary>
public sealed class YaesuSelect : YaesuControl
{
    private readonly Func<StationState, int?> _read;
    private readonly Action<int> _write;
    private IReadOnlyList<YaesuOption> _options;
    private YaesuOption? _selected;

    public YaesuSelect(string label, string hold, IReadOnlyList<YaesuOption> options, Func<StationState, int?> read, Action<int> write)
        : base(label, hold)
    {
        _options = options;
        _read = read;
        _write = write;
    }

    public IReadOnlyList<YaesuOption> Options => _options;

    public YaesuOption? Selected
    {
        get => _selected;
        set
        {
            if (value == null || value == _selected) return;
            _selected = value;
            _write(value.Value);
            Raise();
        }
    }

    internal void SetOptions(IReadOnlyList<YaesuOption> options)
    {
        if (ReferenceEquals(options, _options)) return;
        _options = options;
        _selected = null;
        Raise(nameof(Options));
        Raise(nameof(Selected));
    }

    internal override void Read(StationState state)
    {
        if (_read(state) is not { } value) return;
        IsKnown = _options.Count > 0;
        Set(ref _selected, _options.FirstOrDefault(o => o.Value == value), nameof(Selected));
    }
}
