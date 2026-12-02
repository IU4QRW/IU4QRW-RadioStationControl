using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using DualRigControl.Localization;

namespace DualRigControl.Update;

/// <summary>Un installer avviato: se è terminato e come si chiude il controllo.</summary>
public interface IInstallerProcess : IDisposable
{
    bool HasExited { get; }
}

public enum InstallStart { Ready, Cancelled, Failed }

/// <summary>Dove è installato il programma: da questo dipende se l'aggiornamento chiede il consenso di Windows.</summary>
public enum InstallScope
{
    /// <summary>Altrove (per esempio la cartella di compilazione): non si sa.</summary>
    Unknown,
    /// <summary>Solo per l'utente (cartella dell'utente): si aggiorna in silenzio, senza amministratore.</summary>
    CurrentUser,
    /// <summary>Per tutti gli utenti (Programmi): l'aggiornamento chiede il consenso di Windows.</summary>
    AllUsers,
}

/// <summary>
/// Avvia l'installer scaricato in modo silenzioso. Il programma non si chiude finché l'installer, dopo il
/// consenso chiesto da Windows, non scrive il file di segnale: se si risponde «No», tutto resta com'era.
/// </summary>
public static class UpdateInstaller
{
    /// <summary>Il segno che il programma è aperto: l'installer aspetta che sparisca prima di sostituire i file.</summary>
    public const string RunningMutex = "IU4QRW-RadioStationControl-InEsecuzione";

    /// <summary>Capisce, dalla cartella del programma, se è installato solo per l'utente o per tutti.</summary>
    public static InstallScope ScopeOf(string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory)) return InstallScope.Unknown;
        bool Under(Environment.SpecialFolder folder)
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length == 0) return false;
            root = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            return Path.GetFullPath(baseDirectory).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        if (Under(Environment.SpecialFolder.ProgramFiles) || Under(Environment.SpecialFolder.ProgramFilesX86)) return InstallScope.AllUsers;
        return Under(Environment.SpecialFolder.LocalApplicationData) ? InstallScope.CurrentUser : InstallScope.Unknown;
    }

    /// <param name="signalFile">Il file che l'installer scrive quando è partito con i permessi.</param>
    /// <param name="relaunch">Le opzioni con cui riaprire il programma a installazione finita.</param>
    public static string Arguments(string signalFile, string relaunch) =>
        $"/SP- /SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /AGGIORNA=\"{signalFile}\" /RIAVVIA=\"{relaunch}\"";

    public static async Task<(InstallStart Result, string Problem)> StartAsync(string installer, string relaunch,
        Func<string, string, IInstallerProcess?>? start = null, TimeSpan? timeout = null)
    {
        var signal = installer + ".avviato";
        try
        {
            File.Delete(signal);
            // Tenuto aperto in sola lettura finché l'installer non è partito: nel frattempo non si può sostituire.
            using var locked = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var process = (start ?? Launch)(installer, Arguments(signal, relaunch));
            if (process == null) return (InstallStart.Failed, L.T("L'installer non è partito."));
            var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(5));
            while (DateTime.UtcNow < until)
            {
                if (File.Exists(signal)) return (InstallStart.Ready, "");
                if (process.HasExited)
                    return File.Exists(signal) ? (InstallStart.Ready, "")
                        : (InstallStart.Cancelled, L.T("Installazione annullata (forse il consenso di Windows è stato negato): nulla è cambiato."));
                await Task.Delay(200);
            }
            return (InstallStart.Failed, L.T("L'installer non ha dato risposta: il programma resta aperto."));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (InstallStart.Cancelled, L.T("Installazione annullata: nulla è cambiato."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return (InstallStart.Failed, L.T("Non riesco ad avviare l'installer: ") + ex.Message);
        }
    }

    private sealed class Started : IInstallerProcess
    {
        private readonly Process _process;
        public Started(Process process) => _process = process;
        public bool HasExited => _process.HasExited;
        public void Dispose() => _process.Dispose();
    }

    private static IInstallerProcess? Launch(string installer, string arguments)
    {
        // Senza «runas»: è l'installer stesso a chiedere il consenso, così alla fine può riaprire il programma
        // con l'utente normale e non come amministratore.
        var process = Process.Start(new ProcessStartInfo(installer, arguments) { UseShellExecute = true });
        return process == null ? null : new Started(process);
    }
}
