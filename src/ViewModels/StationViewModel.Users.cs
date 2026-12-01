using System.Collections.ObjectModel;
using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Localization;
using DualRigControl.Remote;
using DualRigControl.Storage;

namespace DualRigControl.ViewModels;

/// <summary>Un utente della stazione, come si vede nella finestra del PC remoto.</summary>
public sealed class StationUserViewModel : ObservableObject
{
    public StationUserViewModel(StationUserSettings settings) => Settings = settings;

    public StationUserSettings Settings { get; }

    public string Name
    {
        get => Settings.Name;
        set
        {
            var name = (value ?? "").Trim();
            if (name.Length is > 0 and <= 24 && !name.Any(char.IsControl)) Settings.Name = name;
            Raise();
            Raise(nameof(Summary));
        }
    }

    public bool FullAccess
    {
        get => Settings.FullAccess;
        set { Settings.FullAccess = value; Raise(); Raise(nameof(Summary)); }
    }

    public bool Enabled
    {
        get => Settings.Enabled;
        set { Settings.Enabled = value; Raise(); Raise(nameof(Summary)); }
    }

    public string Summary => $"{Name} — {(FullAccess ? L.T("accesso completo") : L.T("sola ricezione"))}" +
                             (Enabled ? "" : L.T(" (disattivato)"));

    public string GetPassword() => Secrets.Unprotect(Settings.Secret);
    public void SetPassword(string password) => Settings.Secret = Secrets.Protect(password);
}

/// <summary>Gli utenti della stazione e i loro livelli di accesso: si decidono solo qui, sul PC remoto.</summary>
public sealed partial class StationViewModel
{
    public const int MaximumUsers = 16;
    private StationUserViewModel? _selectedUser;
    private ICommand? _addUser, _removeUser;

    public ObservableCollection<StationUserViewModel> Users { get; } = new();

    public StationUserViewModel? SelectedUser
    {
        get => _selectedUser;
        set { if (Set(ref _selectedUser, value)) { Raise(nameof(HasUserSelection)); CommandManager.InvalidateRequerySuggested(); } }
    }

    public bool HasUserSelection => _selectedUser != null;

    public ICommand AddUserCommand => _addUser ??= new RelayCommand(_ => AddUser(), _ => !IsRunning && Users.Count < MaximumUsers);
    public ICommand RemoveUserCommand => _removeUser ??= new RelayCommand(_ => RemoveSelectedUser(),
        _ => !IsRunning && SelectedUser != null && Users.Count > 1);

    /// <summary>La password unica delle versioni fino alla 1.13 diventa quella di «operatore», con accesso completo.</summary>
    private void LoadUsers()
    {
        if (Settings.Users.Count == 0)
            Settings.Users.Add(new StationUserSettings { Name = RemoteProtocol.DefaultUser, Secret = Settings.Secret, FullAccess = true });
        Settings.Secret = "";
        foreach (var user in Settings.Users) Users.Add(new StationUserViewModel(user));
        _selectedUser = Users.FirstOrDefault();
    }

    /// <summary>Un utente nuovo nasce in sola ricezione: l'accesso completo va dato di proposito.</summary>
    public StationUserViewModel AddUser()
    {
        var number = 1;
        string name;
        do name = L.F($"utente{++number}");
        while (Users.Any(u => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        var settings = new StationUserSettings { Name = name };
        Settings.Users.Add(settings);
        var added = new StationUserViewModel(settings);
        Users.Add(added);
        SelectedUser = added;
        Save();
        return added;
    }

    public void RemoveSelectedUser()
    {
        if (IsRunning || SelectedUser is not { } user || Users.Count <= 1) return;
        if (!Confirm(L.T("Togliere l'utente?"), L.F($"«{user.Name}» non potrà più collegarsi."))) return;
        var index = Users.IndexOf(user);
        Users.Remove(user);
        Settings.Users.Remove(user.Settings);
        SelectedUser = Users[Math.Min(index, Users.Count - 1)];
        Save();
    }

    /// <summary>La password del primo utente (quello proposto, «operatore»).</summary>
    public string GetPassword() => Users.FirstOrDefault()?.GetPassword() ?? "";
    public void SetPassword(string password) => Users.FirstOrDefault()?.SetPassword(password);

    private string? UserProblem()
    {
        var enabled = Users.Where(u => u.Enabled).ToList();
        if (enabled.Count == 0) return L.T("Serve almeno un utente attivo.");
        var twice = Users.GroupBy(u => u.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (twice != null) return L.F($"Due utenti si chiamano «{twice.Key}»: ogni utente ha un nome diverso.");
        foreach (var user in enabled)
            if (user.GetPassword().Length < RemoteProtocol.MinimumPasswordLength)
                return L.F($"Utente «{user.Name}»: scegli una password di almeno {RemoteProtocol.MinimumPasswordLength} caratteri.");
        return null;
    }

    private List<StationAccount> Accounts() =>
        Users.Where(u => u.Enabled).Select(u => new StationAccount(u.Name, u.GetPassword(), u.FullAccess)).ToList();

    private string ConnectedText(IReadOnlyList<ConnectedUser> connected) => string.Join(", ",
        connected.Select(c => $"{c.User} ({(c.FullAccess ? L.T("accesso completo") : L.T("sola ricezione"))}, {c.Address})"));
}
