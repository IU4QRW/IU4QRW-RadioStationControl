using System.Collections.ObjectModel;
using System.Windows.Input;
using DualRigControl.Cat;
using DualRigControl.Civ;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>Porte CAT ausiliarie in CI-V: la gestione delle porte sta in <see cref="CatPortManager"/>.</summary>
public sealed partial class RadioViewModel : ICatRadio
{
    public const int StandardCatPorts = CatPortManager.StandardCatPorts;
    public const int MaxCatPorts = CatPortManager.MaxCatPorts;

    public CatPortManager Cat { get; private set; } = null!;

    // Scorciatoie sulla gestione delle porte.
    public ObservableCollection<CatPortViewModel> CatPorts => Cat.CatPorts;
    public ObservableCollection<CatChoice> CatChoices => Cat.CatChoices;
    public string CatMessage => Cat.CatMessage;
    public bool CatAllowPtt { get => Cat.CatAllowPtt; set => Cat.CatAllowPtt = value; }
    public bool IsCatPttSuspended => Cat.IsCatPttSuspended;
    public ICommand AddCatPortCommand => Cat.AddCatPortCommand;
    public ICommand RemoveCatRowCommand => Cat.RemoveCatRowCommand;
    public ICommand ActivateAllCatCommand => Cat.ActivateAllCatCommand;
    public ICommand ResumeCatPttCommand => Cat.ResumeCatPttCommand;
    public Func<string, bool> IsRadioPort { get => Cat.IsRadioPort; set => Cat.IsRadioPort = value; }
    public Func<IReadOnlyList<PairRequest>, Task<string?>> PairCreator { get => Cat.PairCreator; set => Cat.PairCreator = value; }
    public Func<int, Task<string?>> PairRemover { get => Cat.PairRemover; set => Cat.PairRemover = value; }
    public Func<bool> DriverInstalled { get => Cat.DriverInstalled; set => Cat.DriverInstalled = value; }
    public Func<CatPortSettings, ICivTransport> CatTransportFactory { get => Cat.CatTransportFactory; set => Cat.CatTransportFactory = value; }
    public void RefreshCatChoices() => Cat.RefreshCatChoices();
    public void StartCatPorts() => Cat.StartCatPorts();
    internal void StopCatPort(CatPortViewModel port) => Cat.StopCatPort(port);

    public int FirstSuggestedCom => Profile.HasDualReceiver ? 21 : 31;
    public bool ShowCatEcho => true;

    private void CreateCat()
    {
        Cat = new CatPortManager(this, Settings.CatPorts, () => Settings.CatAllowPtt, value => Settings.CatAllowPtt = value)
        {
            Confirm = (title, message) => Confirm(title, message),
        };
        Cat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CatPortManager.CatMessage) or nameof(CatPortManager.CatAllowPtt) or nameof(CatPortManager.IsCatPttSuspended))
                Raise(e.PropertyName);
        };
    }

    ICatBridge ICatRadio.CreateCatBridge(CatPortViewModel port, ICivTransport transport) =>
        new CatBridge(transport, (address, body) => OnUiAsync(() => HandleCatAsync(port, address, body)));

    void ICatRadio.ReleaseExternalPtt(CatPortViewModel? port) => ExternalPtt(port, false);

    // ---------- Comandi del programma esterno ----------

    private Task<T> OnUiAsync<T>(Func<Task<T>> action) => _dispatcher.InvokeAsync(action).Task.Unwrap();

    private async Task<byte[]?> HandleCatAsync(CatPortViewModel port, byte address, byte[] body)
    {
        if (port.Bridge == null || body.Length == 0) return null;

        // Mentre l'app legge o scrive le memorie si attende un momento.
        for (var waited = 0; _radioSequence && waited < 1500; waited += 50) await Task.Delay(50);

        var client = _client;
        // Radio scollegata: nessuna risposta, come una radio spenta.
        if (client == null || LinkState != LinkState.Online) return null;
        var refused = new[] { CivFrame.Ng };
        var accepted = new[] { CivFrame.Ok };

        // PTT (1C 00 01 / 00): passa dall'app, così valgono STOP TX, tempo massimo e audio di rete.
        if (body is [0x1C, 0x00, var state]) return ExternalPtt(port, state != 0) ? accepted : refused;
        if (_radioSequence) return refused;
        // Lo spegnimento dei dati dello scope fermerebbe la cascata dell'app: si risponde OK senza inoltrare.
        if (body is [0x27, 0x11, 0x00]) return accepted;
        // Anche CW, messaggi vocali e accordatore fanno trasmettere.
        var startsTransmission = body is [0x17, not 0xFF, ..] or [0x28, 0x00, not 0x00] or [0x1C, 0x01, 0x02];
        if (startsTransmission)
        {
            if (!Cat.MayKey || !MayTransmit()) return refused;
            Cat.NoteKeyed();
        }

        var reply = await client.RequestAsync(body);
        if (reply == null || !ReferenceEquals(client, _client)) return null;
        // L'identificativo (19 00) deve corrispondere all'indirizzo che il programma si aspetta.
        if (body is [0x19, 0x00] && reply.Body is [0x19, 0x00, _]) return new byte[] { 0x19, 0x00, address };
        if (reply.IsOk) AfterExternalWrite(body);
        return reply.Body;
    }

    private bool ExternalPtt(CatPortViewModel? port, bool transmit)
    {
        if (transmit)
        {
            if (!Cat.MayKey || LinkState != LinkState.Online || _radioSequence) return false;
            Cat.NoteKeyed();
            if (!IsTransmitting)
            {
                SetTransmit(true);
                if (IsTransmitting) Cat.PttOwner = port;
            }
            return IsTransmitting;
        }
        Cat.PttOwner = null;
        if (IsTransmitting) SetTransmit(false);
        else Send(0x1C, 0x00, 0x00);
        return true;
    }

    public void SuspendCatPtt()
    {
        if (Cat.Suspend()) Status = L.T("PTT dei programmi esterni sospeso da STOP TX: riattivalo nella pagina «Porte CAT».");
    }

    /// <summary>Dopo una modifica fatta dal programma esterno, l'app rilegge ciò che è cambiato.</summary>
    private void AfterExternalWrite(byte[] body)
    {
        _userTunedAt = _userModeAt = -10_000;
        switch (body[0])
        {
            case 0x00 or 0x01 or 0x05 or 0x06 or 0x25 or 0x26:
                Send(0x03);
                Send(0x04);
                Send(0x25, 0x01);
                Send(0x26, 0x01);
                Send(0x1A, 0x06);
                return;
            case 0x07:
                if (body is [0x07, 0x00 or 0x01])
                {
                    MemoryMode = false;
                    VfoLabel = body[1] == 0 ? "VFO A" : "VFO B";
                }
                if (Profile.HasDualReceiver) Send(0x07, 0xD2);
                RereadOperatingState();
                return;
            case 0x0F:
                Send(0x0F);
                return;
            case 0x1A when body.Length > 1 && body[1] == 0x06:
                Send(0x1A, 0x06);
                return;
        }
        var changed = ActiveParameters().FirstOrDefault(p => p.Readable && body.Length > p.Prefix.Length && body.AsSpan().StartsWith(p.Prefix));
        if (changed != null) _client?.Post(changed.Prefix);
    }
}
