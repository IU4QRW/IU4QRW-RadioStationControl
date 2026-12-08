using System.Globalization;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using DualRigControl.Remote;
using DualRigControl.Storage;

namespace IU4QRW.Remoto;

/// <summary>Una radio: frequenza grande, sintonia, modi e bande, e in basso il pulsante per parlare.</summary>
public sealed class RadioScreen : Screen
{
    /// <summary>Per sicurezza la trasmissione si ferma comunque dopo questo tempo.</summary>
    private const int TransmitLimitMs = 180_000;
    private static readonly int[] Steps = { 10, 100, 500, 1000, 5000, 12500, 25000 };

    private readonly SavedDevice _device;
    private IRadioSession? _radio;
    private PhoneAudio? _audio;
    private long _transmitSince;
    private bool _talking, _muted;
    private string _state = "Collegamento…";

    private TextView _status = null!, _frequency = null!, _meterText = null!, _notice = null!;
    private ProgressBar _meter = null!;
    private Button _ptt = null!, _mute = null!, _step = null!, _usbAudio = null!, _power = null!;
    private LinearLayout _modes = null!, _bands = null!, _controls = null!;
    private readonly List<(int Value, Button Button)> _modeButtons = new();
    private readonly List<(RadioSwitch Switch, Button Button)> _switches = new();
    private readonly List<(RadioLevel Level, Action<int> Show)> _levels = new();

    public RadioScreen(MainActivity app, SavedDevice device) : base(app) => _device = device;

    public override View Build()
    {
        var root = Ui.Column(App);

        var header = new LinearLayout(App) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        header.SetPadding(Ui.Dp(App, 8), Ui.Dp(App, 4), Ui.Dp(App, 8), Ui.Dp(App, 4));
        header.AddView(Ui.Button(App, "‹", App.Home, 56, 26), new LinearLayout.LayoutParams(Ui.Dp(App, 64), ViewGroup.LayoutParams.WrapContent));
        var titles = Ui.Column(App);
        titles.SetPadding(Ui.Dp(App, 10), 0, 0, 0);
        titles.AddView(Ui.Label(App, _device.Name, 20));
        _status = Ui.Label(App, _state, 14, Ui.Muted);
        titles.AddView(_status);
        header.AddView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        // Accendi / Spegni, sempre in alto a destra.
        _power = Ui.Button(App, "Spegni", TogglePower, 56, 17);
        _power.Visibility = ViewStates.Gone;
        header.AddView(_power, new LinearLayout.LayoutParams(Ui.Dp(App, 120), ViewGroup.LayoutParams.WrapContent));
        root.AddView(header);

        var body = Ui.Column(App, 8);
        _frequency = Ui.Label(App, "—", 46);
        _frequency.Typeface = Typeface.Monospace;
        _frequency.Gravity = GravityFlags.Center;
        _frequency.Click += (_, _) => TypeFrequency();
        body.AddView(_frequency);
        var hint = Ui.Label(App, "Tocca la frequenza per scriverla", 13, Ui.Muted);
        hint.Gravity = GravityFlags.Center;
        body.AddView(hint);

        _meter = new ProgressBar(App, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
        _meter.ScaleY = 3;
        _meter.SetPadding(Ui.Dp(App, 8), Ui.Dp(App, 10), Ui.Dp(App, 8), Ui.Dp(App, 6));
        body.AddView(_meter);
        _meterText = Ui.Label(App, "", 18);
        _meterText.Gravity = GravityFlags.Center;
        body.AddView(_meterText);

        _notice = Ui.Label(App, "", 15, Ui.Warn);
        body.AddView(_notice);
        _usbAudio = Ui.Button(App, "Usa l'audio USB nella radio", () =>
            App.Ask("Cambiare il menu della radio?", "L'ingresso audio del modo in uso passa alla USB.", "Cambia",
                () => (_radio as YaesuSession)?.UseUsbAudio()));
        _usbAudio.Visibility = ViewStates.Gone;
        body.AddView(_usbAudio);

        _step = Ui.Button(App, "", NextStep, 76);
        ShowStep();
        body.AddView(Ui.Row(App, Repeating("−", -1, 76), _step, Repeating("+", 1, 76)));

        // Volume del telefono e muto.
        var (volume, showVolume) = Ui.Slider(App, "Volume del telefono", value =>
        {
            App.Data.Volume = value;
            if (_audio != null && !_muted) _audio.Volume = value / 100f;
        }, whileMoving: true);
        showVolume(App.Data.Volume);
        body.AddView(volume);
        _mute = Ui.Button(App, "Muto", () =>
        {
            _muted = !_muted;
            if (_audio != null) _audio.Volume = _muted ? 0 : App.Data.Volume / 100f;
            Ui.Paint(_mute, _muted ? Ui.Warn : Ui.Button_, _muted);
        });
        body.AddView(Ui.Row(App, _mute));

        body.AddView(Ui.Title(App, "Modo"));
        _modes = Ui.Column(App);
        body.AddView(_modes);
        body.AddView(Ui.Title(App, "Banda"));
        _bands = Ui.Column(App);
        body.AddView(_bands);
        _controls = Ui.Column(App);
        body.AddView(_controls);

        root.AddView(Ui.Scroll(App, body), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));

        // Il pulsante per parlare resta sempre in basso, grande.
        _ptt = Ui.Button(App, "TIENI PREMUTO PER PARLARE", null, 110, 22);
        _ptt.Touch += (_, e) =>
        {
            switch (e.Event!.ActionMasked)
            {
                case MotionEventActions.Down:
                    Talk(true);
                    break;
                case MotionEventActions.Up or MotionEventActions.Cancel:
                    Talk(false);
                    break;
            }
            e.Handled = true;
        };
        root.AddView(Ui.Row(App, _ptt));
        return root;
    }

    private Button Repeating(string text, int direction, int height)
    {
        var button = Ui.Button(App, text, null, height, 34);
        var handler = new Handler(Looper.MainLooper!);
        Java.Lang.Runnable? repeat = null;
        repeat = new Java.Lang.Runnable(() =>
        {
            Tune(direction);
            if (button.Pressed) handler.PostDelayed(repeat!, 150);
        });
        button.Touch += (_, e) =>
        {
            if (e.Event!.ActionMasked == MotionEventActions.Down)
            {
                button.Pressed = true;
                Tune(direction);
                handler.PostDelayed(repeat, 500);
            }
            else if (e.Event.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
            {
                button.Pressed = false;
                handler.RemoveCallbacks(repeat);
            }
            e.Handled = true;
        };
        return button;
    }

    private void Tune(int direction)
    {
        if (_radio is not { Online: true } radio || radio.Transmitting || radio.Frequency <= 0) return;
        var step = Math.Max(1, App.Data.TuneStep);
        // Il primo scatto porta sul multiplo del passo.
        var now = radio.Frequency;
        var target = direction > 0 ? now / step * step + step : (now + step - 1) / step * step - step;
        radio.SetFrequency(target);
        Tick();
    }

    private void ShowStep()
    {
        var step = App.Data.TuneStep;
        _step.Text = "Passo\n" + (step >= 1000 ? (step / 1000.0).ToString("0.#", CultureInfo.CurrentCulture) + " kHz" : step + " Hz");
    }

    private void NextStep()
    {
        var index = Array.IndexOf(Steps, App.Data.TuneStep);
        App.Data.TuneStep = Steps[(index + 1) % Steps.Length];
        App.Save();
        ShowStep();
    }

    private void TypeFrequency()
    {
        if (_radio is not { Online: true } radio) return;
        var field = Ui.Field(App, "MHz, per esempio 14,200", "", InputTypes.ClassNumber | InputTypes.NumberFlagDecimal);
        // La tastiera dei numeri accetta anche la virgola.
        field.KeyListener = Android.Text.Method.DigitsKeyListener.GetInstance("0123456789.,");
        new Android.App.AlertDialog.Builder(App)
            .SetTitle("Frequenza in MHz")!.SetView(field)!
            .SetPositiveButton("Vai", (_, _) =>
            {
                if (double.TryParse((field.Text ?? "").Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz) && mhz > 0)
                    radio.SetFrequency((long)Math.Round(mhz * 1e6));
            })!
            .SetNegativeButton("Annulla", (_, _) => { })!
            .Show();
        field.RequestFocus();
    }

    private void Talk(bool on)
    {
        if (!on)
        {
            if (!_talking) return;
            _talking = false;
            _audio?.StopMicrophone();
            _radio?.SetTransmit(false);
            return;
        }
        if (_radio is not { } radio || _audio is not { } audio) return;
        if (radio.TransmitBlock.Length > 0)
        {
            App.Message(radio.TransmitBlock);
            return;
        }
        if (!App.HasMicrophone)
        {
            App.AskMicrophone(granted => App.Message(granted ? "Microfono pronto: tieni premuto per parlare." : "Senza microfono non si può parlare."));
            return;
        }
        audio.MicrophoneGain = App.Data.MicGain / 100f;
        radio.SetTransmit(true);
        if (!audio.StartMicrophone(radio.SendAudio))
        {
            radio.SetTransmit(false);
            App.Message("Il microfono del telefono non si apre.");
            return;
        }
        _talking = true;
        _transmitSince = Environment.TickCount64;
        _ptt.PerformHapticFeedback(FeedbackConstants.LongPress);
    }

    private void TogglePower()
    {
        if (_radio is not { } radio) return;
        if (radio.CanPowerOn)
        {
            radio.PowerOn();
            App.Message("Accensione richiesta: aspetta qualche secondo.");
            return;
        }
        if (!radio.CanPowerOff) return;
        App.Ask("Spegnere la radio?",
            $"{_device.Name} verrà spenta. Per riaccenderla serve che resti alimentata e raggiungibile.", "Spegni", () =>
            {
                if (!ReferenceEquals(radio, _radio)) return;
                Talk(false);
                radio.PowerOff();
            });
    }

    public override async void Shown()
    {
        if (_radio != null) return;
        App.KeepAwake(true);
        _state = "Collegamento…";
        var password = Archive.Reveal(_device.Secret);
        IRadioSession radio = _device.Kind == DeviceKind.Ft991a
            ? new YaesuSession(_device, App.Data.BaseId, password)
            : new IcomSession(_device, App.Data.BaseId, password);
        _radio = radio;
        radio.Lost += message => App.RunOnUiThread(() =>
        {
            if (!ReferenceEquals(radio, _radio)) return;
            Close();
            _state = message;
            Tick();
        });
        try
        {
            await radio.ConnectAsync();
            if (!ReferenceEquals(radio, _radio)) return;
            _audio = new PhoneAudio(radio.AudioRate) { Volume = _muted ? 0 : App.Data.Volume / 100f };
            var audio = _audio;
            radio.Audio += pcm => audio.Play(pcm);
            _state = "Collegato";
            Controls(radio);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(radio, _radio)) return;
            Close();
            _state = StationErrors.IsConnectionProblem(ex) ? StationErrors.Explain(ex, _device.Host, _device.Port) : ex.Message;
        }
        Tick();
    }

    /// <summary>I pulsanti dipendono dalla radio collegata.</summary>
    private void Controls(IRadioSession radio)
    {
        _modes.RemoveAllViews();
        _bands.RemoveAllViews();
        _controls.RemoveAllViews();
        _modeButtons.Clear();
        _switches.Clear();
        _levels.Clear();
        foreach (var mode in radio.Modes)
            _modeButtons.Add((mode.Value, Ui.Button(App, mode.Label, () => radio.SetMode(mode.Value))));
        _modes.AddView(Ui.Grid(App, 3, _modeButtons.Select(m => (View)m.Button).ToList()));
        _bands.AddView(Ui.Grid(App, 4, radio.Bands.Select(b => (View)Ui.Button(App, b.Name, () => radio.SetBand(b))).ToList()));

        _controls.AddView(Ui.Title(App, "Regolazioni"));
        foreach (var level in radio.Levels)
        {
            var (view, show) = Ui.Slider(App, level.Title, level.Set);
            _levels.Add((level, show));
            _controls.AddView(view);
        }
        var (microphone, showMicrophone) = Ui.Slider(App, "Microfono (%)", value => App.Data.MicGain = value * 2);
        showMicrophone(App.Data.MicGain / 2);
        _controls.AddView(microphone);
        foreach (var item in radio.Switches)
        {
            var button = Ui.Button(App, item.Title);
            button.Click += (_, _) =>
            {
                var index = Array.FindIndex(item.Choices, c => c.Value == item.Current());
                item.Set(item.Choices[(index + 1) % item.Choices.Length].Value);
            };
            _switches.Add((item, button));
        }
        _controls.AddView(Ui.Grid(App, 2, _switches.Select(s => (View)s.Button).ToList()));
        if (radio.HasTuner)
            _controls.AddView(Ui.Row(App, Ui.Button(App, "Accorda", () =>
                App.Ask("Avviare l'accordatore?", "La radio trasmette per qualche secondo.", "Accorda", radio.Tune))));
    }

    public override void Tick()
    {
        var radio = _radio;
        var online = radio?.Online == true;
        Ui.Set(_status, radio == null ? _state : online ? "Collegato"
            : radio is YaesuSession { PoweringOn: true } ? "Accensione in corso…"
            : _state != "Collegato" ? _state
            : radio.CanPowerOn ? "La radio non risponde (spenta?)" : "La radio non risponde");
        _status.SetTextColor(online ? Ui.Ok : Ui.Warn);
        var canOn = radio?.CanPowerOn == true;
        _power.Visibility = canOn || radio?.CanPowerOff == true ? ViewStates.Visible : ViewStates.Gone;
        Ui.Set(_power, canOn ? "Accendi" : "Spegni");
        Ui.Paint(_power, canOn ? Ui.Accent : Ui.Button_, canOn);
        if (radio == null)
        {
            _meter.Progress = 0;
            Ui.Set(_meterText, "");
            Ui.Paint(_ptt, Ui.Button_);
            Ui.Set(_ptt, "NON COLLEGATO");
            return;
        }
        var hz = radio.Frequency;
        Ui.Set(_frequency, online && hz > 0 ? $"{hz / 1_000_000}.{hz / 1000 % 1000:000}.{hz % 1000 / 10:00}" : "—");
        _meter.Progress = (int)(radio.Meter * 1000);
        _meter.ProgressTintList = ColorStateList.ValueOf(radio.Transmitting ? Ui.Danger : Ui.Ok);
        Ui.Set(_meterText, online ? $"{radio.MeterText}   {radio.SwrText}" : "");
        Ui.Set(_notice, radio.Notice);
        _notice.Visibility = radio.Notice.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        var yaesu = radio as YaesuSession;
        _usbAudio.Visibility = yaesu?.CanUseUsbAudio == true ? ViewStates.Visible : ViewStates.Gone;
        foreach (var (value, button) in _modeButtons) Ui.Paint(button, value == radio.Mode ? Ui.Accent : Ui.Button_, value == radio.Mode);
        foreach (var (item, button) in _switches)
        {
            var current = item.Current();
            Ui.Set(button, $"{item.Title}: {item.Choices.FirstOrDefault(c => c.Value == current)?.Label ?? "—"}");
            Ui.Paint(button, current != 0 ? Ui.Accent : Ui.Button_, current != 0);
        }
        foreach (var (level, show) in _levels) show(level.Current());

        if (_talking && (Environment.TickCount64 - _transmitSince > TransmitLimitMs || !radio.Transmitting && Environment.TickCount64 - _transmitSince > 2000))
        {
            Talk(false);
            App.Message("Trasmissione fermata per sicurezza o dalla stazione.");
        }
        Ui.Paint(_ptt, radio.Transmitting ? Ui.Danger : radio.TransmitBlock.Length == 0 ? Ui.Accent : Ui.Button_,
            !radio.Transmitting && radio.TransmitBlock.Length == 0);
        Ui.Set(_ptt, radio.Transmitting
            ? _talking ? $"● IN TRASMISSIONE  {(Environment.TickCount64 - _transmitSince) / 1000} s" : "● LA RADIO TRASMETTE"
            : "TIENI PREMUTO PER PARLARE");
    }

    private void Close()
    {
        Talk(false);
        var radio = _radio;
        _radio = null;
        radio?.Dispose();
        _audio?.Dispose();
        _audio = null;
    }

    public override void Hidden()
    {
        Close();
        App.KeepAwake(false);
        App.Save();
    }
}
