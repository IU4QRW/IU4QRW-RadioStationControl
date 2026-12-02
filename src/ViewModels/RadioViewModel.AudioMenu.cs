using DualRigControl.Civ;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>
/// Radio Icom con il cavo USB: controlla il menu audio della radio (ingresso modulazione USB, uscita audio USB «AF») e,
/// se la persona lo chiede con «Menu audio auto», lo imposta e alla fine rimette le voci com'erano.
/// </summary>
public sealed partial class RadioViewModel
{
    private IcomAudioMenu? _audioMenu;
    private bool _audioMenuChecked;
    private string _audioMenuStatus = "";

    private IcomAudioMenu? AudioMenu => _audioMenu ??= IcomAudioMenu.For(Profile);

    /// <summary>Questo modello ha i codici del menu audio dal manuale e la radio è collegata con il cavo USB.</summary>
    public bool HasAudioMenu => IsComSelected && AudioMenu != null;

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
        if (client == null || menu == null || !IsComSelected || LinkState != LinkState.Online) return;
        var apply = Settings.AutoMenuAudio;
        var result = await menu.CheckAsync(client, apply, () => IsTransmitting, () => ReferenceEquals(client, _client));
        if (!ReferenceEquals(client, _client)) return;
        _audioMenuChecked = result.Answered;
        AudioMenuStatus = IcomAudioMenu.Summary(result, apply);
    }

    private void CheckAudioMenuOnce()
    {
        if (_audioMenuChecked || !HasAudioMenu) return;
        _ = CheckAudioMenuAsync();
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
