using System.Windows.Input;
using DualRigControl.Common;
using DualRigControl.Storage;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>
/// Una voce dell'elenco delle porte. <paramref name="Key"/> è il nome della COM per il programma,
/// oppure «app:COMx» per una porta creata con un altro strumento (si indica quella usata dall'app).
/// </summary>
public sealed record CatChoice(string Key, string Label);

/// <summary>Una riga della pagina «Porte CAT».</summary>
public sealed class CatPortViewModel : ObservableObject
{
    public const string AppKeyPrefix = "app:";

    private readonly CatPortManager _owner;
    private string _status = L.T("Spenta");
    private bool _isActive;
    private int _commands;

    public CatPortViewModel(CatPortManager owner, CatPortSettings settings, int number)
    {
        _owner = owner;
        Settings = settings;
        Number = number;
        DeletePortCommand = new RelayCommand(async () => await _owner.DeleteCatPortAsync(this));
    }

    public CatPortSettings Settings { get; }
    public int Number { get; }
    public ICommand DeletePortCommand { get; }
    internal ICatBridge? Bridge { get; set; }

    public int[] BaudRates { get; } = { 1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200 };

    public string Description
    {
        get => Settings.Program;
        set
        {
            Settings.Program = (value ?? "").Trim();
            Raise();
        }
    }

    public string ChoiceKey
    {
        get => Settings.ProgramPort.Length > 0 ? Settings.ProgramPort
            : Settings.Port.Length > 0 ? AppKeyPrefix + Settings.Port : "";
        set
        {
            // L'elenco che si ricarica passa per un istante da «niente»: si ignora.
            if (string.IsNullOrEmpty(value) || value == ChoiceKey) return;
            // Cambiando porta quella aperta si chiude: si riattiva con «Attiva».
            if (Settings.Enabled) IsEnabled = false;
            var manual = value.StartsWith(AppKeyPrefix, StringComparison.Ordinal);
            Settings.ProgramPort = manual ? "" : value;
            Settings.Port = manual ? value[AppKeyPrefix.Length..] : "";
            Raise();
            _owner.RefreshCatState(this);
        }
    }

    public int BaudRate
    {
        get => Settings.BaudRate;
        set
        {
            if (value == Settings.BaudRate) return;
            Settings.BaudRate = value;
            Raise();
            // La porta aperta si riapre con la nuova velocità.
            if (Bridge == null) return;
            _owner.StopCatPort(this);
            _owner.StartCatPort(this);
        }
    }

    public bool Echo
    {
        get => Settings.Echo;
        set
        {
            Settings.Echo = value;
            if (Bridge != null) Bridge.Echo = value;
            Raise();
        }
    }

    public bool IsEnabled
    {
        get => Settings.Enabled;
        set
        {
            if (value == Settings.Enabled) return;
            Settings.Enabled = value;
            Raise();
            if (value) _ = _owner.ActivateCatPortAsync(this);
            else _owner.StopCatPort(this);
        }
    }

    /// <summary>La porta è davvero aperta.</summary>
    public bool IsActive
    {
        get => _isActive;
        internal set => Set(ref _isActive, value);
    }

    public string Status
    {
        get => _status;
        internal set => Set(ref _status, value);
    }

    internal void RaiseSelection() => Raise(nameof(ChoiceKey));
    internal void RaiseEnabled() => Raise(nameof(IsEnabled));
    internal void RaiseDescription() => Raise(nameof(Description));

    internal void CountCommand()
    {
        _commands++;
        Status = L.F($"In uso: {_commands} comandi, ultimo {DateTime.Now:HH:mm:ss}");
    }

    internal void ResetCount() => _commands = 0;
}
