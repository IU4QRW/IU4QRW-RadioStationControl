using System.Globalization;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using DualRigControl.Antenna;
using DualRigControl.Geo;
using DualRigControl.Remote;
using DualRigControl.Storage;

namespace IU4QRW.Remoto;

/// <summary>La bussola: dove punta l'antenna (verde) e dove sta andando (rosa). Un tocco sceglie la direzione.</summary>
public sealed class CompassView : View
{
    private readonly Paint _paint = new(PaintFlags.AntiAlias);

    public CompassView(Context context) : base(context) { }

    public double Azimuth { get; set; } = double.NaN;
    public double Target { get; set; } = double.NaN;
    public event Action<int>? Chosen;

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        var size = Math.Min(MeasureSpec.GetSize(widthMeasureSpec), Ui.Dp(Context!, 320));
        SetMeasuredDimension(MeasureSpec.GetSize(widthMeasureSpec), size);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e?.ActionMasked != MotionEventActions.Up) return true;
        var degrees = Math.Atan2(e.GetX() - Width / 2.0, Height / 2.0 - e.GetY()) * 180 / Math.PI;
        Chosen?.Invoke(((int)Math.Round(degrees) + 360) % 360);
        return true;
    }

    protected override void OnDraw(Canvas canvas)
    {
        float cx = Width / 2f, cy = Height / 2f, radius = Math.Min(Width, Height) / 2f - Ui.Dp(Context!, 4);
        _paint.SetStyle(Paint.Style.Fill);
        _paint.Color = Ui.Card;
        canvas.DrawCircle(cx, cy, radius, _paint);
        _paint.Color = Ui.Muted;
        _paint.TextSize = Ui.Dp(Context!, 18);
        _paint.TextAlign = Paint.Align.Center;
        var labels = new[] { "N", "E", "S", "O" };
        for (var i = 0; i < 4; i++)
        {
            var angle = i * Math.PI / 2;
            var r = radius - Ui.Dp(Context!, 18);
            canvas.DrawText(labels[i], cx + (float)(r * Math.Sin(angle)), cy - (float)(r * Math.Cos(angle)) + Ui.Dp(Context!, 6), _paint);
        }
        void Needle(double degrees, Color color, float width)
        {
            if (double.IsNaN(degrees)) return;
            var angle = degrees * Math.PI / 180;
            _paint.Color = color;
            _paint.StrokeWidth = width;
            _paint.StrokeCap = Paint.Cap.Round;
            var r = radius - Ui.Dp(Context!, 36);
            canvas.DrawLine(cx, cy, cx + (float)(r * Math.Sin(angle)), cy - (float)(r * Math.Cos(angle)), _paint);
        }
        Needle(Target, Ui.Accent, Ui.Dp(Context!, 3));
        Needle(Azimuth, Ui.Ok, Ui.Dp(Context!, 7));
        _paint.Color = Ui.Text_;
        canvas.DrawCircle(cx, cy, Ui.Dp(Context!, 6), _paint);
    }
}

/// <summary>Rotore: STOP grande, bussola, direzioni pronte. Uscendo dalla schermata il rotore si ferma.</summary>
public sealed class RotorScreen : Screen
{
    private readonly SavedDevice _device;
    private RemoteStationLink? _link;
    private RotatorController? _network;
    private volatile StationState? _state;
    private string _message = "";
    private string _holding = "";
    private readonly Handler _handler = new(Looper.MainLooper!);
    private Java.Lang.Runnable _hold = null!;

    private TextView _azimuth = null!, _status = null!;
    private CompassView _compass = null!;

    public RotorScreen(MainActivity app, SavedDevice device) : base(app) => _device = device;

    private bool IsStation => _device.Via == Via.Station;
    private bool Ready => IsStation ? _state is { RotatorEnabled: true, RotatorOnline: true } : _network?.Online == true;
    private double Azimuth => !Ready ? double.NaN : IsStation ? _state!.Azimuth : _network!.Azimuth;
    private double Target => IsStation ? _state?.RotatorTarget ?? double.NaN : _network?.Target ?? double.NaN;
    private bool Moving => IsStation ? _state?.RotatorMoving == true : _network is { } n && (n.Motion != RotatorMotion.None || n.DeviceMoving);

    public override View Build()
    {
        var root = Ui.Column(App);
        var header = new LinearLayout(App) { Orientation = Orientation.Horizontal };
        header.SetPadding(Ui.Dp(App, 8), Ui.Dp(App, 4), Ui.Dp(App, 8), Ui.Dp(App, 4));
        header.AddView(Ui.Button(App, "‹", App.Home, 56, 26), new LinearLayout.LayoutParams(Ui.Dp(App, 64), ViewGroup.LayoutParams.WrapContent));
        var titles = Ui.Column(App);
        titles.SetPadding(Ui.Dp(App, 10), 0, 0, 0);
        titles.AddView(Ui.Label(App, _device.Name, 20));
        _status = Ui.Label(App, "Collegamento…", 14, Ui.Muted);
        titles.AddView(_status);
        header.AddView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        root.AddView(header);

        // STOP sempre visibile, in alto.
        var stop = Ui.Button(App, "STOP", Stop, 96, 30);
        Ui.Paint(stop, Ui.Danger);
        root.AddView(Ui.Row(App, stop));

        var body = Ui.Column(App, 8);
        _azimuth = Ui.Label(App, "—", 56);
        _azimuth.Gravity = GravityFlags.Center;
        body.AddView(_azimuth);
        _compass = new CompassView(App);
        _compass.Chosen += degrees => App.Ask("Girare l'antenna?", $"Vai a {degrees}°", "Gira", () => GoTo(degrees));
        body.AddView(_compass);

        body.AddView(Ui.Title(App, "Direzioni"));
        var presets = new (string, int)[] { ("N", 0), ("NE", 45), ("E", 90), ("SE", 135), ("S", 180), ("SO", 225), ("O", 270), ("NO", 315) };
        body.AddView(Ui.Grid(App, 4, presets.Select(p => (View)Ui.Button(App, $"{p.Item1}\n{p.Item2}°", () => GoTo(p.Item2), 68)).ToList()));

        if (IsStation)
        {
            _hold = new Java.Lang.Runnable(() =>
            {
                if (_holding.Length == 0) return;
                _link?.Send("rot-hold");
                _handler.PostDelayed(_hold, 200);
            });
            body.AddView(Ui.Title(App, "Gira finché tieni premuto"));
            body.AddView(Ui.Row(App, Manual("◀ Antiorario", "rot-ccw"), Manual("Orario ▶", "rot-cw")));
        }

        body.AddView(Ui.Title(App, "Gradi"));
        var degreesField = Ui.Field(App, "0 – 359", "", InputTypes.ClassNumber);
        body.AddView(Ui.Row(App, degreesField, Ui.Button(App, "Vai", () =>
        {
            if (int.TryParse(degreesField.Text, out var degrees) && degrees is >= 0 and <= 360) GoTo(degrees % 360);
            else App.Message("Scrivi una direzione fra 0 e 360.");
        })));

        body.AddView(Ui.Title(App, "Punta un locatore"));
        var mine = Ui.Field(App, "Il tuo locatore (JN54…)", App.Data.Position, InputTypes.ClassText | InputTypes.TextFlagCapCharacters);
        var other = Ui.Field(App, "Locatore da puntare", "", InputTypes.ClassText | InputTypes.TextFlagCapCharacters);
        body.AddView(mine);
        body.AddView(Ui.Row(App, other, Ui.Button(App, "Punta", () =>
        {
            if (Geodesy.ParsePosition(mine.Text ?? "") is not { } from || Geodesy.ParsePosition(other.Text ?? "") is not { } to)
            {
                App.Message("Scrivi i due locatori, per esempio JN54ii e JN61fv.");
                return;
            }
            App.Data.Position = (mine.Text ?? "").Trim();
            App.Save();
            var (bearing, _) = Geodesy.To(from, to);
            GoTo((int)Math.Round(bearing) % 360);
        })));
        body.AddView(Ui.Label(App, "Uscendo da questa schermata (o spegnendo lo schermo) il rotore si ferma.", 13, Ui.Muted));

        root.AddView(Ui.Scroll(App, body), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        return root;
    }

    private Button Manual(string text, string command)
    {
        var button = Ui.Button(App, text, null, 80, 20);
        button.Touch += (_, e) =>
        {
            if (e.Event!.ActionMasked == MotionEventActions.Down && Ready)
            {
                _holding = command;
                _link?.Send(command);
                _handler.PostDelayed(_hold, 200);
            }
            else if (e.Event.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel && _holding.Length > 0) Stop();
            e.Handled = true;
        };
        return button;
    }

    private void GoTo(int degrees)
    {
        if (!Ready)
        {
            App.Message("Il rotore non risponde.");
            return;
        }
        if (IsStation) _link!.Send("rot-goto", value: degrees);
        else _network!.GoTo(degrees);
    }

    private void Stop()
    {
        _holding = "";
        _link?.Send("rot-stop");
        _network?.Stop();
    }

    public override async void Shown()
    {
        if (_link != null || _network != null) return;
        App.KeepAwake(true);
        _message = "Collegamento…";
        if (!IsStation)
        {
            var controller = new RotatorController(new NetworkRotatorLink(_device.Host, _device.Port));
            controller.Notice += text => _message = text;
            _network = controller;
            await Task.Run(() => controller.Start());
            if (ReferenceEquals(controller, _network)) _message = "";
            return;
        }
        var link = RemoteStationLink.Open(_device.Host, _device.Port, Archive.Reveal(_device.Secret), _device.StationDevice,
            DeviceKind.Rotator, App.Data.BaseId, user: _device.User);
        var notices = 0;
        link.StateReceived += state =>
        {
            _state = state;
            if (state.NoticeNumber == notices) return;
            notices = state.NoticeNumber;
            _message = state.Notice;
        };
        link.Failed += message => App.RunOnUiThread(() =>
        {
            if (!ReferenceEquals(link, _link)) return;
            Close();
            _message = message;
        });
        _link = link;
        try
        {
            await link.Ready;
            if (ReferenceEquals(link, _link)) _message = "";
        }
        catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
        {
            if (!ReferenceEquals(link, _link)) return;
            Close();
            _message = StationErrors.Explain(ex, _device.Host, _device.Port);
        }
    }

    public override void Tick()
    {
        var azimuth = Azimuth;
        Ui.Set(_azimuth, double.IsNaN(azimuth) ? "—" : $"{azimuth}°");
        _compass.Azimuth = azimuth;
        _compass.Target = Target;
        _compass.Invalidate();
        Ui.Set(_status, _message.Length > 0 ? _message : !Ready ? "Il rotore non risponde" : Moving ? "In movimento" : "Fermo");
        _status.SetTextColor(Ready && _message.Length == 0 ? Ui.Ok : Ui.Warn);
    }

    private void Close()
    {
        _holding = "";
        var link = _link;
        _link = null;
        var network = _network;
        _network = null;
        _state = null;
        if (link != null)
        {
            link.Send("rot-stop");
            Task.Run(link.Dispose);
        }
        if (network != null) Task.Run(network.Dispose);
    }

    public override void Hidden()
    {
        Close();
        App.KeepAwake(false);
    }
}

/// <summary>Antenna Ultrabeam sulla stazione: ogni movimento chiede conferma.</summary>
public sealed class AntennaScreen : Screen
{
    private readonly SavedDevice _device;
    private UltrabeamClient? _client;
    private volatile AntennaStatus? _status;
    private long _statusAt;
    private string _message = "";
    private TextView _frequency = null!, _info = null!, _line = null!;
    private readonly List<(AntennaDirection Direction, Button Button)> _directions = new();

    public AntennaScreen(MainActivity app, SavedDevice device) : base(app) => _device = device;

    private AntennaStatus? Current => Environment.TickCount64 - _statusAt < 4000 ? _status : null;

    public override View Build()
    {
        var root = Ui.Column(App);
        var header = new LinearLayout(App) { Orientation = Orientation.Horizontal };
        header.SetPadding(Ui.Dp(App, 8), Ui.Dp(App, 4), Ui.Dp(App, 8), Ui.Dp(App, 4));
        header.AddView(Ui.Button(App, "‹", App.Home, 56, 26), new LinearLayout.LayoutParams(Ui.Dp(App, 64), ViewGroup.LayoutParams.WrapContent));
        var titles = Ui.Column(App);
        titles.SetPadding(Ui.Dp(App, 10), 0, 0, 0);
        titles.AddView(Ui.Label(App, _device.Name, 20));
        _line = Ui.Label(App, "Collegamento…", 14, Ui.Muted);
        titles.AddView(_line);
        header.AddView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        root.AddView(header);

        var body = Ui.Column(App, 8);
        _frequency = Ui.Label(App, "—", 46);
        _frequency.Gravity = GravityFlags.Center;
        body.AddView(_frequency);
        _info = Ui.Label(App, "", 18, Ui.Muted);
        _info.Gravity = GravityFlags.Center;
        body.AddView(_info);

        body.AddView(Ui.Title(App, "Banda"));
        body.AddView(Ui.Grid(App, 4, UltrabeamProtocol.Bands.Select(b => (View)Ui.Button(App, b.Name, () => Move(b.KHz), 68)).ToList()));
        body.AddView(Ui.Row(App,
            Ui.Button(App, $"−{UltrabeamProtocol.ManualStepKHz} kHz", () => Step(-UltrabeamProtocol.ManualStepKHz), 68),
            Ui.Button(App, $"+{UltrabeamProtocol.ManualStepKHz} kHz", () => Step(UltrabeamProtocol.ManualStepKHz), 68)));

        body.AddView(Ui.Title(App, "Direzione"));
        _directions.Clear();
        foreach (var (direction, name) in new[]
                 {
                     (AntennaDirection.Normal, "Normale"), (AntennaDirection.Reverse, "180°"), (AntennaDirection.Bidirectional, "Bidirez."),
                 })
            _directions.Add((direction, Ui.Button(App, name, () => Turn(direction, name), 68)));
        body.AddView(Ui.Row(App, _directions.Select(d => (View)d.Button).ToArray()));

        var retract = Ui.Button(App, "Ritira gli elementi", () => Confirm("Ritirare gli elementi dell'antenna?", UltrabeamProtocol.CommandRetract, Array.Empty<byte>()), 72, 20);
        body.AddView(Ui.Title(App, "Chiusura"));
        body.AddView(Ui.Row(App, retract));

        root.AddView(Ui.Scroll(App, body), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        return root;
    }

    private static string Mhz(int kHz) => (kHz / 1000.0).ToString("0.000", CultureInfo.CurrentCulture);

    private void Move(int kHz) => Confirm($"Portare l'antenna su {Mhz(kHz)} MHz?", UltrabeamProtocol.CommandMove, UltrabeamProtocol.FrequencyData(kHz));

    private void Step(int delta)
    {
        if (Current is { Retracted: false } status) Move(status.FrequencyKHz + delta);
        else App.Message("Prima porta l'antenna su una banda.");
    }

    private void Turn(AntennaDirection direction, string name)
    {
        if (Current is { Retracted: false } status)
            Confirm($"Direzione {name}?", UltrabeamProtocol.CommandMove, UltrabeamProtocol.DirectionData(status.FrequencyKHz, direction));
        else App.Message("Prima porta l'antenna su una banda.");
    }

    private void Confirm(string question, byte command, byte[] data)
    {
        if (Current == null)
        {
            App.Message("La centralina non risponde.");
            return;
        }
        App.Ask(question, "Nessuna radio collegata all'antenna deve trasmettere mentre si muove.", "Muovi", async () =>
        {
            if (_client is not { } client) return;
            _message = "Comando inviato…";
            var confirmed = await client.SendAsync(command, data);
            _message = confirmed ? "" : "La centralina non ha confermato il comando: controlla l'antenna.";
        });
    }

    public override async void Shown()
    {
        if (_client != null) return;
        App.KeepAwake(true);
        _message = "Collegamento…";
        var transport = new RemoteStationTransport(_device.Host, _device.Port, Archive.Reveal(_device.Secret), _device.StationDevice,
            DeviceKind.Ultrabeam, App.Data.BaseId, _device.User);
        transport.Notice += text => _message = text;
        var client = new UltrabeamClient(transport, 1500);
        client.StatusReceived += status =>
        {
            _status = status;
            _statusAt = Environment.TickCount64;
        };
        client.Failed += message => App.RunOnUiThread(() =>
        {
            if (!ReferenceEquals(client, _client)) return;
            Close();
            _message = message;
        });
        _client = client;
        try
        {
            await Task.Run(client.Open);
            if (ReferenceEquals(client, _client)) _message = "";
        }
        catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
        {
            if (!ReferenceEquals(client, _client)) return;
            Close();
            _message = StationErrors.Explain(ex, _device.Host, _device.Port);
        }
    }

    public override void Tick()
    {
        var status = Current;
        Ui.Set(_frequency, status == null ? "—" : status.Retracted ? "Ritirata" : $"{Mhz(status.FrequencyKHz)} MHz");
        Ui.Set(_info, status == null ? "" : status.Moving ? "Elementi in movimento" : "Ferma");
        Ui.Set(_line, _message.Length > 0 ? _message : status == null ? "La centralina non risponde" : "Collegata");
        _line.SetTextColor(status != null && _message.Length == 0 ? Ui.Ok : Ui.Warn);
        foreach (var (direction, button) in _directions)
        {
            var chosen = status is { Retracted: false } && status.Direction == direction;
            Ui.Paint(button, chosen ? Ui.Accent : Ui.Button_, chosen);
        }
    }

    private void Close()
    {
        var client = _client;
        _client = null;
        _status = null;
        if (client != null) Task.Run(client.Dispose);
    }

    public override void Hidden()
    {
        Close();
        App.KeepAwake(false);
    }
}
