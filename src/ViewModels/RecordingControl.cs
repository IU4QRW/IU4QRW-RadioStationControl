using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using DualRigControl.Audio;
using DualRigControl.Common;
using DualRigControl.Localization;

namespace DualRigControl.ViewModels;

/// <summary>La registrazione automatica dell'audio ricevuto di una radio, per la barra sotto l'audio.</summary>
public sealed class RecordingControl : ObservableObject, IDisposable
{
    private readonly Func<bool> _isEnabled;
    private readonly Action<bool> _setEnabled;
    private readonly Func<int> _threshold;
    private readonly Action<int> _setThreshold;
    private readonly Dispatcher _dispatcher;

    public RecordingControl(Func<bool> isEnabled, Action<bool> setEnabled, Func<int> threshold, Action<int> setThreshold, Dispatcher dispatcher)
    {
        (_isEnabled, _setEnabled, _threshold, _setThreshold, _dispatcher) = (isEnabled, setEnabled, threshold, setThreshold, dispatcher);
        Recorder = new RxRecorder(() => Folder) { Threshold = threshold() };
        Recorder.Enabled = isEnabled();
        Recorder.Changed += () => _dispatcher.BeginInvoke(RaiseStatus);
        OpenFolderCommand = new RelayCommand(_ => OpenFolder());
    }

    public RxRecorder Recorder { get; }

    /// <summary>Dove si salvano i file (sostituibile nelle prove).</summary>
    public string Folder { get; set; } = RxRecorder.DefaultFolder;

    public ICommand OpenFolderCommand { get; }

    public bool IsEnabled
    {
        get => _isEnabled();
        set
        {
            if (value == _isEnabled() && value == Recorder.Enabled) return;
            _setEnabled(value);
            Recorder.Enabled = value;
            Raise();
            RaiseStatus();
        }
    }

    public double Threshold
    {
        get => _threshold();
        set
        {
            var level = (int)Math.Clamp(Math.Round(value), 0, 100);
            _setThreshold(level);
            Recorder.Threshold = level;
            Raise();
        }
    }

    public bool IsRecording => Recorder.IsRecording;

    public string Status => Recorder.Error.Length > 0 ? L.T("Registrazione non riuscita: ") + Recorder.Error
        : !IsEnabled ? ""
        : IsRecording ? L.T("● Registro: ") + Path.GetFileNameWithoutExtension(Recorder.LastFile) + ".mp3"
        : Recorder.Warning.Length > 0 ? L.T("MP3 non riuscito, il file resta in WAV: ") + Recorder.Warning
        : L.T("In attesa del segnale…");

    private void RaiseStatus()
    {
        // Un errore di scrittura spegne la registrazione.
        if (Recorder.Error.Length > 0 && !Recorder.Enabled && _isEnabled())
        {
            _setEnabled(false);
            Raise(nameof(IsEnabled));
        }
        Raise(nameof(IsRecording));
        Raise(nameof(Status));
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            Process.Start(new ProcessStartInfo(Folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose() => Recorder.Dispose();
}
