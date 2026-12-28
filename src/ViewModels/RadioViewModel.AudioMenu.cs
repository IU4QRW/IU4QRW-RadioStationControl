using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>
/// Radio Icom: controlla il menu audio della radio (con il cavo USB, qui o nella stazione remota, ingresso di
/// modulazione USB e uscita «AF»; in rete ingresso di modulazione LAN) e, se la persona lo chiede con «Menu audio auto»,
/// lo imposta e alla fine rimette le voci com'erano.
/// </summary>
public sealed partial class RadioViewModel
{
    private IcomAudioMenu? _audioMenu;
    private bool _audioMenuChecked;
    private string _audioMenuStatus = "";

    /// <summary>Il menu per il collegamento scelto; finché ci sono voci da rimettere resta quello che le ha cambiate.</summary>
    private IcomAudioMenu? AudioMenu =>
        _audioMenu != null && (_audioMenu.HasSaved || _audioMenu.IsNetwork == IsLanSelected) ? _audioMenu
            : _audioMenu = IsLanSelected ? IcomAudioMenu.ForNetwork(Profile) : IcomAudioMenu.For(Profile);

    /// <summary>La radio è vera (cavo USB, rete o stazione remota) e il modello ha i codici del menu audio dal manuale.</summary>
    public bool HasAudioMenu => (IsComSelected || IsLanSelected || IsRemoteSelected) && AudioMenu != null;

    /// <summary>Esito dell'ultimo controllo del menu audio (vuoto se va tutto bene).</summary>
    public string AudioMenuStatus
    {
        get => _audioMenuStatus;
        private set => Set(ref _audioMenuStatus, value);
    }

    /// <summary>Ci sono voci del menu cambiate da rimettere com'erano (per le prove).</summary>
    public bool HasAudioMenuToRestore => _audioMenu?.HasSaved == true;

    /// <summary>Collegandosi imposta da solo il menu audio della radio e scollegandosi lo rimette com'era (di base no).</summary>
    public bool AutoMenuAudio
    {
        get => Settings.AutoMenuAudio;
        set
        {
            if (Settings.AutoMenuAudio == value) return;
            Settings.AutoMenuAudio = value;
            Raise();
            if (_client == null || LinkState != LinkState.Online) return;
            if (value) _ = CheckAudioMenuAsync();
            else RestoreAudioMenu();
        }
    }

    /// <summary>Dopo che la radio ha risposto: una sola volta per collegamento. Per le prove si può chiamare e attendere.</summary>
    public async Task CheckAudioMenuAsync()
    {
        var client = _client;
        var menu = AudioMenu;
        if (client == null || menu == null || !HasAudioMenu || LinkState != LinkState.Online) return;
        // Nella stazione remota chi non ha il comando legge soltanto.
        var apply = Settings.AutoMenuAudio && (_remote?.CanChangeMenus ?? true);
        menu.VoiceFromPc = !Settings.UseRadioAudio;
        var result = await menu.CheckAsync(client, apply, () => IsTransmitting, () => ReferenceEquals(client, _client));
        if (!ReferenceEquals(client, _client)) return;
        _audioMenuChecked = result.Answered;
        AudioMenuStatus = IcomAudioMenu.Summary(result, apply, menu.IsNetwork);
    }

    private void CheckAudioMenuOnce()
    {
        if (_audioMenuChecked || !HasAudioMenu) return;
        _ = CheckAudioMenuAsync();
    }

    /// <summary>
    /// Alla chiusura o scollegandosi (se «Mic radio alla chiusura» è acceso, di base sì): il menu della radio torna al
    /// microfono della radio (MOD Input > DATA OFF MOD = MIC), anche se prima era su LAN o USB per una sessione precedente.
    /// Va dopo il ripristino delle voci cambiate: vince l'ultimo valore. Nella stazione remota solo con il comando completo.
    /// </summary>
    private void RestoreRadioMicrophone()
    {
        var client = _client;
        if (client == null || !Settings.MicOnExit || LinkState != LinkState.Online || !HasAudioMenu) return;
        if (_remote is { CanChangeMenus: false }) return;
        if (AudioMenu?.RestoreRadioMicrophone(client) == true) AudioMenuStatus = L.T("Microfono della radio rimesso nel menu.");
    }

    /// <summary>«Mic radio alla chiusura»: chiudendo il programma (o scollegandosi) il microfono della radio torna a funzionare.</summary>
    public bool MicOnExit
    {
        get => Settings.MicOnExit;
        set
        {
            if (Settings.MicOnExit == value) return;
            Settings.MicOnExit = value;
            Raise();
        }
    }

    /// <summary>Rimette le voci del menu com'erano prima del cambio automatico (se ce ne sono).</summary>
    private void RestoreAudioMenu()
    {
        var client = _client;
        if (client == null || _audioMenu is not { HasSaved: true } menu) return;
        var count = menu.Restore(client);
        _audioMenuChecked = false;
        AudioMenuStatus = count > 0 ? L.T("Menu audio della radio rimesso com'era.") : "";
    }
}
