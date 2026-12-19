using Android.Text;
using Android.Views;
using Android.Widget;
using DualRigControl.Remote;
using DualRigControl.Storage;

namespace IU4QRW.Remoto;

/// <summary>La prima schermata: un grande pulsante per ogni apparato salvato.</summary>
public sealed class HomeScreen : Screen
{
    public HomeScreen(MainActivity app) : base(app) { }

    public static string Describe(SavedDevice device) => device.Via switch
    {
        Via.IcomLan => $"Radio in rete · {device.Host}",
        Via.RotorNetwork => $"Rotore in rete · {device.Host}",
        _ => $"Stazione remota · {device.Host}",
    };

    public override View Build()
    {
        App.KeepAwake(false);
        var column = Ui.Column(App, 12);
        column.AddView(Ui.Label(App, "IU4QRW Remoto", 26));
        column.AddView(Ui.Label(App, "Solo apparati remoti. Fuori casa attiva prima la VPN.", 15, Ui.Muted));

        if (App.Data.Devices.Count > 0) column.AddView(Ui.Title(App, "Apparati"));
        foreach (var device in App.Data.Devices)
        {
            var button = Ui.Button(App, $"{device.Name}\n{Describe(device)}", () => Open(device), 84, 19);
            button.LongClick += (_, _) => App.Ask("Togliere questo apparato?", device.Name, "Togli", () =>
            {
                App.Data.Devices.Remove(device);
                App.Save();
                App.Home();
            });
            column.AddView(Ui.Row(App, button));
        }
        if (App.Data.Devices.Count > 0)
            column.AddView(Ui.Label(App, "Tieni premuto un apparato per toglierlo.", 14, Ui.Muted));

        column.AddView(Ui.Title(App, "Aggiungi"));
        column.AddView(Ui.Row(App, Ui.Button(App, "Stazione remota", () => App.Show(new StationSetupScreen(App)), 64)));
        column.AddView(Ui.Row(App, Ui.Button(App, "Radio Icom in rete", () => App.Show(new LanSetupScreen(App)), 64)));
        column.AddView(Ui.Row(App, Ui.Button(App, "Rotore in rete", () => App.Show(new RotorSetupScreen(App)), 64)));
        var version = App.PackageManager!.GetPackageInfo(App.PackageName!, 0)?.VersionName;
        column.AddView(Ui.Label(App, $"Versione {version} · GPL 3.0", 13, Ui.Muted));
        return Ui.Scroll(App, column);
    }

    private void Open(SavedDevice device) => App.Show(device.Kind switch
    {
        DeviceKind.Rotator => new RotorScreen(App, device),
        DeviceKind.Ultrabeam => new AntennaScreen(App, device),
        _ => new RadioScreen(App, device),
    });
}

/// <summary>Una schermata di impostazione: titolo, tasto indietro e campi.</summary>
public abstract class SetupScreen : Screen
{
    protected SetupScreen(MainActivity app) : base(app) { }

    protected abstract string Heading { get; }
    protected abstract void Fill(LinearLayout column);

    public override View Build()
    {
        var column = Ui.Column(App, 12);
        var back = Ui.Button(App, "‹ Indietro", App.Home, 56);
        // «Space» e non «View»: un View vuoto si allargherebbe su tutto lo schermo.
        column.AddView(Ui.Row(App, back, new Space(App)));
        column.AddView(Ui.Label(App, Heading, 22));
        Fill(column);
        return Ui.Scroll(App, column);
    }

    protected static string Value(EditText field) => (field.Text ?? "").Trim();

    protected static int Number(EditText field, int fallback) =>
        int.TryParse(Value(field), out var number) && number is > 0 and <= 65535 ? number : fallback;
}

/// <summary>Indirizzo e accesso di una stazione remota: poi si aggiungono gli apparati che condivide.</summary>
public sealed class StationSetupScreen : SetupScreen
{
    private LinearLayout _found = null!;

    public StationSetupScreen(MainActivity app) : base(app) { }

    protected override string Heading => "Stazione remota";

    protected override void Fill(LinearLayout column)
    {
        column.AddView(Ui.Label(App, "Gli stessi dati che usi nel programma sul PC.", 15, Ui.Muted));
        var last = App.Data.Devices.LastOrDefault(d => d.Via == Via.Station);
        var host = Ui.Field(App, "Indirizzo della stazione (es. 192.168.1.10)", last?.Host ?? "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var port = Ui.Field(App, "Porta", (last?.Port ?? RemoteProtocol.DefaultPort).ToString(), InputTypes.ClassNumber);
        var user = Ui.Field(App, "Utente", last?.User ?? RemoteProtocol.DefaultUser, InputTypes.ClassText | InputTypes.TextFlagNoSuggestions);
        var password = Ui.PasswordField(App);
        column.AddView(host);
        column.AddView(port);
        column.AddView(user);
        column.AddView(password);
        var read = Ui.Button(App, "Leggi gli apparati", null, 64);
        read.Click += async (_, _) =>
        {
            if (Value(host).Length == 0 || (password.Text ?? "").Length == 0)
            {
                App.Message("Scrivi indirizzo e password della stazione.");
                return;
            }
            read.Enabled = false;
            _found.RemoveAllViews();
            _found.AddView(Ui.Label(App, "Collegamento…", 16, Ui.Muted));
            var address = Value(host);
            var tcp = Number(port, RemoteProtocol.DefaultPort);
            var name = Value(user);
            var secret = password.Text!;
            try
            {
                var shared = await Task.Run(() => StationClient.ListAsync(address, tcp, secret, name));
                Show(shared, address, tcp, name, secret);
            }
            catch (Exception ex) when (StationErrors.IsConnectionProblem(ex))
            {
                _found.RemoveAllViews();
                _found.AddView(Ui.Label(App, StationErrors.Explain(ex, address, tcp), 16, Ui.Warn));
            }
            read.Enabled = true;
        };
        column.AddView(Ui.Row(App, read));
        _found = Ui.Column(App);
        column.AddView(_found);
    }

    private void Show(List<SharedDeviceInfo> shared, string host, int port, string user, string password)
    {
        _found.RemoveAllViews();
        if (shared.Count == 0)
        {
            _found.AddView(Ui.Label(App, "La stazione non condivide nessun apparato.", 16, Ui.Warn));
            return;
        }
        _found.AddView(Ui.Title(App, "La stazione condivide"));
        foreach (var device in shared)
            _found.AddView(Ui.Label(App, $"•  {device.Name}  ({DeviceCatalog.Info(device.Kind).Title})", 18));
        _found.AddView(Ui.Row(App, Ui.Button(App, "Aggiungi questi apparati", () =>
        {
            var secret = Archive.Protect(password);
            foreach (var device in shared)
            {
                App.Data.Devices.RemoveAll(d => d.Via == Via.Station && d.Host == host && d.Port == port && d.StationDevice == device.Id);
                App.Data.Devices.Add(new SavedDevice
                {
                    Name = device.Name, Kind = device.Kind, Via = Via.Station, Host = host, Port = port,
                    User = user, Secret = secret, StationDevice = device.Id,
                });
            }
            App.Save();
            App.Home();
        }, 72, 20)));
    }
}

/// <summary>Una radio Icom con la presa di rete (o il Wi-Fi): gli stessi dati del programma sul PC.</summary>
public sealed class LanSetupScreen : SetupScreen
{
    private DeviceKind _kind = DeviceKind.Ic7300Mk2;

    public LanSetupScreen(MainActivity app) : base(app) { }

    protected override string Heading => "Radio Icom in rete";

    protected override void Fill(LinearLayout column)
    {
        column.AddView(Ui.Label(App, "La radio accetta un solo collegamento di rete: scollegala sul PC prima di usarla qui.", 15, Ui.Warn));
        var kinds = new[] { (DeviceKind.Ic7300Mk2, "IC-7300MK2"), (DeviceKind.Ic9700, "IC-9700"), (DeviceKind.Ic705, "IC-705"), (DeviceKind.Ic7760, "IC-7760") };
        var buttons = new List<Button>();
        void Choose(DeviceKind kind)
        {
            _kind = kind;
            for (var i = 0; i < buttons.Count; i++) Ui.Paint(buttons[i], kinds[i].Item1 == _kind ? Ui.Accent : Ui.Button_, kinds[i].Item1 == _kind);
        }
        foreach (var (kind, title) in kinds) buttons.Add(Ui.Button(App, title, () => Choose(kind), 60, 16));
        column.AddView(Ui.Row(App, buttons.ToArray()));
        Choose(_kind);

        var host = Ui.Field(App, "Indirizzo IP della radio", "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var port = Ui.Field(App, "Porta di controllo", "50001", InputTypes.ClassNumber);
        var user = Ui.Field(App, "Utente di rete", "", InputTypes.ClassText | InputTypes.TextFlagNoSuggestions);
        var password = Ui.PasswordField(App);
        column.AddView(host);
        column.AddView(port);
        column.AddView(user);
        column.AddView(password);
        column.AddView(Ui.Label(App, "Le porte CI-V e audio sono le due successive a quella di controllo.", 14, Ui.Muted));
        column.AddView(Ui.Row(App, Ui.Button(App, "Salva", () =>
        {
            if (Value(host).Length == 0 || Value(user).Length == 0 || (password.Text ?? "").Length == 0)
            {
                App.Message("Servono indirizzo, utente e password.");
                return;
            }
            App.Data.Devices.Add(new SavedDevice
            {
                Name = kinds.First(k => k.Item1 == _kind).Item2, Kind = _kind, Via = Via.IcomLan, Host = Value(host),
                Port = Number(port, 50001), User = Value(user), Secret = Archive.Protect(password.Text!),
            });
            App.Save();
            App.Home();
        }, 72, 20)));
    }
}

/// <summary>Il controller del rotore in rete (RemoteQTH).</summary>
public sealed class RotorSetupScreen : SetupScreen
{
    public RotorSetupScreen(MainActivity app) : base(app) { }

    protected override string Heading => "Rotore in rete";

    protected override void Fill(LinearLayout column)
    {
        column.AddView(Ui.Label(App, "Il controller non chiede password: usalo solo nella tua rete o VPN.", 15, Ui.Warn));
        var name = Ui.Field(App, "Nome (es. Rotore)", "Rotore");
        var host = Ui.Field(App, "Indirizzo del controller", "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var port = Ui.Field(App, "Porta", RotorWeb.DefaultPort.ToString(), InputTypes.ClassNumber);
        column.AddView(name);
        column.AddView(host);
        column.AddView(port);
        column.AddView(Ui.Row(App, Ui.Button(App, "Salva", () =>
        {
            if (Value(host).Length == 0)
            {
                App.Message("Scrivi l'indirizzo del controller.");
                return;
            }
            App.Data.Devices.Add(new SavedDevice
            {
                Name = Value(name).Length > 0 ? Value(name) : "Rotore", Kind = DeviceKind.Rotator, Via = Via.RotorNetwork,
                Host = Value(host), Port = Number(port, RotorWeb.DefaultPort),
            });
            App.Save();
            App.Home();
        }, 72, 20)));
    }
}
