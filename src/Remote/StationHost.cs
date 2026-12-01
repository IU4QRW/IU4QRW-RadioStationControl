using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DualRigControl.Localization;

namespace DualRigControl.Remote;

public sealed class StationOptions
{
    /// <summary>Gli apparati condivisi.</summary>
    public required IReadOnlyList<StationShare> Shares { get; init; }
    /// <summary>Gli utenti che possono collegarsi. Se vuoto, c'è solo «operatore» con <see cref="Password"/>.</summary>
    public IReadOnlyList<StationAccount> Users { get; init; } = Array.Empty<StationAccount>();
    public string Password { get; init; } = "";
    /// <summary>Stazione interna: ascolta e accetta solo questo computer.</summary>
    public bool LoopbackOnly { get; init; }
    public int Port { get; init; } = RemoteProtocol.DefaultPort;
}

/// <summary>Chi è collegato alla stazione in questo momento.</summary>
public sealed record ConnectedUser(string User, string Address, bool FullAccess);

/// <summary>
/// La stazione remota: server per le stazioni base. Ogni apparato ha i suoi collegamenti e le sue protezioni,
/// che funzionano anche se la rete cade. Più utenti (fino a <see cref="MaximumBases"/> stazioni base) possono
/// ascoltare insieme; ogni apparato ha un solo comando alla volta, e chi è in sola ricezione non trasmette.
/// </summary>
public sealed class StationHost : IDisposable
{
    /// <summary>In trasmissione, se dalla base non arriva nulla per questo tempo si torna in ricezione.</summary>
    public const int PttSilenceLimitMs = 1500;
    /// <summary>La rotazione manuale continua solo finché arriva la conferma che il pulsante è premuto.</summary>
    public const int HoldLimitMs = 700;
    /// <summary>Un movimento «vai a» si ferma se dalla base non si sente più nulla.</summary>
    public const int GoToSilenceLimitMs = 3000;
    /// <summary>Quante stazioni base possono essere collegate insieme.</summary>
    public const int MaximumBases = 5;
    private const int AuthTimeoutMs = 10_000;
    private const int DeadClientMs = 5000;

    private readonly StationOptions _options;
    private readonly List<StationAccount> _users;
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _gate = new();
    private TcpListener? _listener;
    private Timer? _safety;
    private int _stateTick;
    private int _safetyBusy;
    private volatile bool _disposed;

    public StationHost(StationOptions options)
    {
        _users = options.Users.Count > 0 ? options.Users.ToList()
            : new() { new StationAccount(RemoteProtocol.DefaultUser, options.Password, true) };
        if (_users.Any(u => u.Password.Length < RemoteProtocol.MinimumPasswordLength))
            throw new ArgumentException(L.F($"La password deve avere almeno {RemoteProtocol.MinimumPasswordLength} caratteri."));
        _options = options;
        foreach (var share in options.Shares) share.Log += line => Log?.Invoke(line);
        if (options.LoopbackOnly) AllowAddress = address => IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
    }

    public event Action<string>? Log;

    public int Port { get; private set; }
    public IReadOnlyList<StationShare> Shares => _options.Shares;

    /// <summary>Per le prove: quali indirizzi possono collegarsi.</summary>
    public Func<IPAddress, bool> AllowAddress { get; set; } = RemoteProtocol.IsPrivate;

    /// <summary>L'indirizzo di una stazione base collegata, o null se non c'è nessuno.</summary>
    public string? ClientAddress => Shares.SelectMany(s => s.Sessions).Select(s => s.Address).FirstOrDefault();

    /// <summary>Gli utenti collegati, uno per stazione base.</summary>
    public IReadOnlyList<ConnectedUser> Connected => Shares.SelectMany(s => s.Sessions).GroupBy(s => s.BaseId)
        .Select(g => g.First()).Select(s => new ConnectedUser(s.User, s.Address, s.FullAccess)).ToList();

    private StationAccount? Find(string user) =>
        _users.FirstOrDefault(u => u.Name.Equals(user.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Avvia apparati e server. Restituisce i problemi degli apparati che per ora non si aprono.</summary>
    public IReadOnlyList<string> Start()
    {
        var problems = new List<string>();
        try
        {
            foreach (var share in Shares)
                if (share.Start() is { } problem)
                    problems.Add($"{share.Name}: {problem}");
            if (_options.LoopbackOnly) _listener = new TcpListener(IPAddress.Loopback, _options.Port);
            else
            {
                _listener = new TcpListener(IPAddress.IPv6Any, _options.Port);
                _listener.Server.DualMode = true;
            }
            _listener.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _safety = new Timer(_ => Safety(), null, 100, 100);
        _ = AcceptLoopAsync();
        if (!_options.LoopbackOnly) Log?.Invoke(L.F($"Stazione avviata sulla porta TCP {Port}."));
        foreach (var problem in problems) Log?.Invoke(problem + L.T(" Si riprova da soli."));
        return problems;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cancel.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(_cancel.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        var name = address == null ? "?" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        StationShare? share = null;
        ShareSession? session = null;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            if (address == null || !AllowAddress(address))
            {
                Log?.Invoke(L.F($"Rifiutato {name}: si accettano solo reti private e VPN."));
                return;
            }
            OpenRequest? request;
            StationAccount account;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token))
            {
                limit.CancelAfter(AuthTimeoutMs);
                var (user, proof) = await RemoteProtocol.AcceptAsync(stream, u => Find(u)?.Password, limit.Token);
                if (proof == null)
                {
                    // Il nome dichiarato si scrive senza caratteri di controllo e accorciato.
                    var shown = new string(user.Where(c => !char.IsControl(c)).Take(24).ToArray());
                    Log?.Invoke(L.F($"Utente o password errati da {name} (utente «{shown}»)."));
                    // Un po' di attesa rallenta chi prova password a caso.
                    await Task.Delay(2000, _cancel.Token);
                    await stream.WriteAsync(RemoteProtocol.Frame(FrameType.Refused, Encoding.UTF8.GetBytes(L.T("Utente o password della stazione errati."))), limit.Token);
                    return;
                }
                account = Find(user)!;
                await stream.WriteAsync(RemoteProtocol.Frame(FrameType.Accepted, proof), limit.Token);
                var (type, body) = await RemoteProtocol.ReadFrameAsync(stream, limit.Token);
                request = type == FrameType.Open ? RemoteProtocol.FromJson<OpenRequest>(body) : null;
            }
            if (request == null) return;

            async Task Answer(OpenReply reply) =>
                await stream.WriteAsync(RemoteProtocol.Frame(FrameType.Opened, RemoteProtocol.Json(reply)), _cancel.Token);

            if (request.DeviceId.Length == 0)
            {
                await Answer(new OpenReply(true, Devices: Shares.Select(s => s.Info).ToList()));
                return;
            }
            share = Shares.FirstOrDefault(s => s.Id == request.DeviceId);
            if (share == null)
            {
                await Answer(new OpenReply(false, L.T("Questo apparato non è condiviso dalla stazione: rileggi l'elenco.")));
                return;
            }

            string? refusal = null;
            lock (_gate)
            {
                static bool Alive(ShareSession s) => Environment.TickCount64 - s.LastHeard < DeadClientMs;
                var bases = Shares.SelectMany(s => s.Sessions).Where(Alive).Select(s => s.BaseId).Distinct().ToList();
                var mine = share.Sessions.Where(s => s.BaseId == request.BaseId).ToList();
                if (mine.Any(Alive))
                    refusal = L.F($"«{share.Name}» è già in uso da un altro collegamento.");
                else if (!bases.Contains(request.BaseId) && bases.Count >= MaximumBases)
                    refusal = L.F($"La stazione ha già {MaximumBases} utenti collegati.");
                else
                {
                    foreach (var stale in mine) Drop(share, stale, L.T("collegamento precedente senza risposta"));
                    session = new ShareSession
                    {
                        Client = client, Sender = new FrameSender(stream, () => client.Close()), BaseId = request.BaseId, Address = name,
                        User = account.Name, FullAccess = account.FullAccess,
                    };
                    // La coda ha un solo scrittore: «Opened» parte prima di qualsiasi stato o dato.
                    session.Sender.Send(FrameType.Opened, RemoteProtocol.Json(new OpenReply(true, Device: share.Info)));
                    lock (share) share.Join(session);
                }
            }
            if (session == null)
            {
                await Answer(new OpenReply(false, refusal!));
                return;
            }
            if (!_options.LoopbackOnly)
                Log?.Invoke(session.FullAccess ? L.F($"{share.Name}: collegato {session.User} da {name} (accesso completo).")
                    : L.F($"{share.Name}: collegato {session.User} da {name} (sola ricezione)."));

            while (!_cancel.IsCancellationRequested)
            {
                var (type, body) = await RemoteProtocol.ReadFrameAsync(stream, _cancel.Token);
                if (!share.Sessions.Contains(session)) break;
                session.LastHeard = Environment.TickCount64;
                if (type != FrameType.Alive)
                    lock (share) share.Receive(session, type, body);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException
                                       or InvalidDataException or System.Text.Json.JsonException) { }
        finally
        {
            if (share != null && session != null)
                lock (_gate)
                    Drop(share, session, L.T("collegamento chiuso"));
            client.Close();
        }
    }

    /// <summary>Chiude un collegamento con un apparato, fermando ciò che quella base aveva avviato.</summary>
    private void Drop(StationShare share, ShareSession session, string reason)
    {
        if (!share.Sessions.Contains(session)) return;
        lock (share) share.Leave(session);
        session.Sender.Dispose();
        session.Client.Close();
        if (!_options.LoopbackOnly) Log?.Invoke(L.F($"{share.Name}: scollegato {session.User} ({reason})."));
    }

    /// <summary>Tutte le radio in ricezione e i rotori fermi.</summary>
    public void EmergencyStop()
    {
        foreach (var share in Shares)
            lock (share) share.EmergencyStop();
    }

    private void Safety()
    {
        if (_disposed || Interlocked.Exchange(ref _safetyBusy, 1) == 1) return;
        try
        {
            var sendState = ++_stateTick % 2 == 0;
            foreach (var share in Shares)
            {
                var now = Environment.TickCount64;
                var command = share.InCommand;
                var silence = command == null ? long.MaxValue : now - command.LastHeard;
                lock (share) share.Tick(silence);
                // Un collegamento che tace da troppo si chiude, così il comando passa a chi è ancora lì.
                foreach (var silent in share.Sessions.Where(s => now - s.LastHeard >= DeadClientMs))
                    lock (_gate) Drop(share, silent, L.T("collegamento precedente senza risposta"));
                if (!sendState || share.Sessions.Count == 0) continue;
                var state = share.State;
                foreach (var session in share.Sessions)
                    session.Sender.Send(FrameType.State, RemoteProtocol.Json(share.StateFor(session, state)));
            }
        }
        finally { Interlocked.Exchange(ref _safetyBusy, 0); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _safety?.Dispose();
        _cancel.Cancel();
        lock (_gate)
            foreach (var share in Shares)
                foreach (var session in share.Sessions)
                    Drop(share, session, L.T("stazione chiusa"));
        try { _listener?.Stop(); }
        catch (SocketException) { }
        foreach (var share in Shares) share.Dispose();
    }
}
